using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    // Bootable USB module, stage 1 (T-U13): getting the system image of the boot stick onto this computer and checking it.
    // Nothing here writes to a disk other than the temporary folder. The pieces:
    //   UsbPin / UsbManifest   what the program trusts: a pinned release tag and the SHA-256 of its usb-manifest.json
    //   UsbTemp                %TEMP%\DiskDuplicator\usb-<id>\ with a lock file, safe removal, stale-folder cleanup
    //   IUsbTransport          "open a stream for a URL from an offset" (HTTPS in the program, a fake in the self-test)
    //   UsbFetch               manifest check, free space check, download with resume and verification, the offline variant,
    //                          and the stream that unpacks p1.img.gz while checking the raw size and SHA-256

    /// <summary>An error with a code the caller can act on. The message is already localized.</summary>
    internal sealed class UsbFetchException : IOException
    {
        /// <summary>pin, manifest, minapp, space, verify, net, url, offline.missing, offline.verify, raw, unsafe.</summary>
        public readonly string Code;
        /// <summary>For manifest: what is wrong (json, format, base, roles, name, size, hash, minapp).</summary>
        public readonly string Detail;
        /// <summary>For space: bytes needed and bytes free.</summary>
        public readonly long Need, Free;

        public UsbFetchException(string code, string detail, string message, long need, long free) : base(message)
        {
            Code = code; Detail = detail; Need = need; Free = free;
        }

        public static UsbFetchException Pin() { return new UsbFetchException("pin", null, L.T("usb.fetch.err.pin"), 0, 0); }
        public static UsbFetchException Bad(string detail)
        {
            return new UsbFetchException("manifest", detail, L.F("usb.fetch.err.manifest", L.T("usb.fetch.bad." + detail)), 0, 0);
        }
        public static UsbFetchException MinApp(string v) { return new UsbFetchException("minapp", "minapp", L.F("usb.fetch.err.minapp", v), 0, 0); }
        public static UsbFetchException Space(long need, long free)
        {
            return new UsbFetchException("space", null, L.F("usb.fetch.err.space", Fmt.Size(need), Fmt.Size(free)), need, free);
        }
        public static UsbFetchException Verify(string name) { return new UsbFetchException("verify", null, L.F("usb.fetch.err.verify", name), 0, 0); }
        public static UsbFetchException Net(string name, string why) { return new UsbFetchException("net", null, L.F("usb.fetch.err.net", name, why), 0, 0); }
        public static UsbFetchException Url() { return new UsbFetchException("url", null, L.T("usb.fetch.err.url"), 0, 0); }
        public static UsbFetchException Missing(string name) { return new UsbFetchException("offline.missing", null, L.F("usb.fetch.err.offline.missing", name), 0, 0); }
        public static UsbFetchException OfflineVerify(string name) { return new UsbFetchException("offline.verify", null, L.F("usb.fetch.err.offline.verify", name), 0, 0); }
        public static UsbFetchException Raw() { return new UsbFetchException("raw", null, L.T("usb.fetch.err.raw"), 0, 0); }
        public static UsbFetchException Unsafe(string path) { return new UsbFetchException("unsafe", null, L.F("usb.fetch.err.unsafe", path), 0, 0); }
    }

    /// <summary>The pinned system release. Newer systems come with a new program version that carries new values here.</summary>
    internal sealed class UsbPin
    {
        /// <summary>Release tag, for example base-1.</summary>
        public string Tag;
        /// <summary>SHA-256 (hex) of the usb-manifest.json of that release.</summary>
        public string ManifestSha256;
        /// <summary>Everything is downloaded from Prefix + Tag + "/" + file name.</summary>
        public string UrlPrefix = UsbFetch.DownloadPrefix;
        /// <summary>The version of the running program (compared with the minApp of the manifest). Null: Program.Version.</summary>
        public string AppVersion;

        public string ManifestUrl { get { return UrlPrefix + Tag + "/" + UsbFetch.ManifestName; } }
        public string FileUrl(string name) { return UrlPrefix + Tag + "/" + name; }
    }

    internal sealed class UsbFile
    {
        public string Role, Name, Sha256, RawSha256;
        public long Size, RawSize;
    }

    internal sealed class UsbManifest
    {
        public string Base, MinApp;
        public UsbFile Head, P1;
    }

    /// <summary>Opens a stream of the bytes of a URL that starts at the given offset. Throws on any error.</summary>
    internal interface IUsbTransport
    {
        Stream Open(string url, long offset, CancellationToken cancel);
    }

    internal sealed class UsbFetchOptions
    {
        public UsbPin Pin = UsbFetch.DefaultPin;
        public IUsbTransport Transport = new UsbHttpTransport();
        public CancellationToken Cancel;
        /// <summary>Bytes done, bytes in all, bytes per second. Called from the working thread, a few times a second.</summary>
        public Action<long, long, double> Progress;
        public Action<string> Log;
        /// <summary>Free bytes of the volume of a folder, or -1 when unknown.</summary>
        public Func<string, long> FreeSpace = UsbFetch.FreeBytes;
        /// <summary>The pause (ms) before the retry that follows the n-th failure in a row (1, 2, ...).</summary>
        public Func<int, int> RetryDelayMs = UsbFetch.DefaultDelay;
        /// <summary>Failures in a row (without a single new byte) after which the download is given up.</summary>
        public int MaxAttempts = 6;
    }

    /// <summary>The files of a system image that are ready to use. Disposing removes the temporary folder, if there is one.</summary>
    internal sealed class UsbImageSet : IDisposable
    {
        public UsbManifest Manifest;
        public string HeadPath, P1Path;
        /// <summary>True when the files are in a temporary folder of the program; false for the user's own files, which are never touched.</summary>
        public bool IsTemporary { get { return owned != null; } }
        internal UsbTemp owned;
        /// <summary>
        /// T-U19: head.bin and p1.img.gz held open from their check until the write ends (FileShare.Read: nobody can change, rename or
        /// delete them meanwhile). The checks hash the bytes through these handles, and the writer reads them from here.
        /// </summary>
        internal FileStream HeadFs, P1Fs;
        public bool Held { get { return HeadFs != null && P1Fs != null; } }

        internal void Release()
        {
            FileStream h = HeadFs, p = P1Fs;
            HeadFs = null; P1Fs = null;
            if (h != null) h.Dispose();
            if (p != null) p.Dispose();
        }

        public void Dispose()
        {
            Release();
            UsbTemp t = owned;
            if (t != null) t.Dispose();
        }
    }

    internal static partial class UsbFetch
    {
        public const string DownloadPrefix = "https://github.com/WebToStep/disk-duplicator/releases/download/";
        public const string ManifestName = "usb-manifest.json";
        public const long HeadSize = 1048576;
        public const long MaxP1Size = 1600000000L;
        public const long MaxRawSize = 4L << 30;
        public const long MaxManifestSize = 256 * 1024;
        /// <summary>Spare room on top of the sum of the file sizes.</summary>
        public const long SpaceMargin = 64L << 20;

        /// <summary>
        /// PLACEHOLDER. The base-1 release does not exist yet. When it is published, put its real usb-manifest.json SHA-256 here
        /// (the all-zero value never matches, so nothing can be downloaded or opened until then). A later system release is a new
        /// tag and hash here, shipped with a new version of the program.
        /// </summary>
        public static readonly UsbPin DefaultPin = new UsbPin
        {
            Tag = "base-1",
            ManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000"
        };

        static readonly Regex HexRe = new Regex("^[0-9a-fA-F]{64}$");
        static readonly Regex NameRe = new Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$");
        static readonly Regex ReservedRe = new Regex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\..*)?$", RegexOptions.IgnoreCase);

        public static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create()) return Hex(sha.ComputeHash(data));
        }

        public static int DefaultDelay(int failure) { return Math.Min(30000, 1000 << Math.Min(failure - 1, 5)); }

        public static long NeededBytes(UsbManifest m) { return m.Head.Size + m.P1.Size + SpaceMargin; }

        /// <summary>Free bytes of the volume that holds the folder; -1 when the system cannot tell.</summary>
        public static long FreeBytes(string dir)
        {
            long toCaller, total, free;
            if (!Native.GetDiskFreeSpaceExW(dir, out toCaller, out total, out free)) return -1;
            return toCaller;
        }

        /// <summary>Throws a "space" error (with Need and Free) when the volume of the folder cannot hold the download.</summary>
        public static void CheckSpace(string folder, UsbManifest m, Func<string, long> freeSpace)
        {
            long need = NeededBytes(m);
            long free = (freeSpace ?? FreeBytes)(folder);
            if (free >= 0 && free < need) throw UsbFetchException.Space(need, free);
        }

        public static bool UrlAllowed(string url)
        {
            return url != null && url.StartsWith(DownloadPrefix, StringComparison.Ordinal) && url.IndexOf("/..", StringComparison.Ordinal) < 0 &&
                   url.IndexOf('\\') < 0 && url.IndexOf('?') < 0 && url.IndexOf('#') < 0;
        }

        // ------------------------------------------------------------------------------------------ the manifest

        /// <summary>Checks the bytes of a usb-manifest.json against the pinned SHA-256, then parses them.</summary>
        public static UsbManifest VerifyManifest(byte[] data, UsbPin pin)
        {
            if (data == null || data.Length == 0 || data.Length > MaxManifestSize) throw UsbFetchException.Bad("json");
            if (!string.Equals(Sha256Hex(data), (pin.ManifestSha256 ?? "").ToLowerInvariant(), StringComparison.Ordinal)) throw UsbFetchException.Pin();
            string json = new UTF8Encoding(false).GetString(data).TrimStart('﻿');
            return ParseManifest(json, pin);
        }

        static bool ToLong(object o, out long v)
        {
            v = 0;
            if (o is int) { v = (int)o; return true; }
            if (o is long) { v = (long)o; return true; }
            if (o is decimal)
            {
                decimal d = (decimal)o;
                if (d != Math.Truncate(d) || d < long.MinValue || d > long.MaxValue) return false;
                v = (long)d; return true;
            }
            if (o is double)
            {
                double d = (double)o;
                if (d != Math.Floor(d) || double.IsInfinity(d) || Math.Abs(d) > 9e15) return false;
                v = (long)d; return true;
            }
            return false;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v as string : null;
        }

        static bool GoodName(string n)
        {
            return n != null && NameRe.IsMatch(n) && n.IndexOf("..", StringComparison.Ordinal) < 0 && !n.EndsWith(".", StringComparison.Ordinal) &&
                   !ReservedRe.IsMatch(n) && Path.GetFileName(n) == n;
        }

        /// <summary>Parses and checks a manifest (format 1). Throws a "manifest" error naming what is wrong, or "minapp".</summary>
        public static UsbManifest ParseManifest(string json, UsbPin pin)
        {
            Dictionary<string, object> root;
            try
            {
                JavaScriptSerializer js = new JavaScriptSerializer();
                js.MaxJsonLength = (int)MaxManifestSize * 2;
                js.RecursionLimit = 16;
                root = js.Deserialize<Dictionary<string, object>>(json);
            }
            catch (Exception) { throw UsbFetchException.Bad("json"); }
            if (root == null) throw UsbFetchException.Bad("json");

            long fmt;
            object o;
            if (!root.TryGetValue("format", out o) || !ToLong(o, out fmt) || fmt != 1) throw UsbFetchException.Bad("format");
            if (Str(root, "base") != pin.Tag) throw UsbFetchException.Bad("base");
            string minApp = Str(root, "minApp");
            Version minV;
            if (minApp == null || !Version.TryParse(minApp, out minV)) throw UsbFetchException.Bad("minapp");

            IEnumerable files = root.TryGetValue("files", out o) ? o as IEnumerable : null;
            if (files == null || o is string) throw UsbFetchException.Bad("roles");
            UsbManifest m = new UsbManifest();
            m.Base = pin.Tag; m.MinApp = minApp;
            foreach (object item in files)
            {
                Dictionary<string, object> f = item as Dictionary<string, object>;
                if (f == null) throw UsbFetchException.Bad("roles");
                string role = Str(f, "role");
                UsbFile uf = new UsbFile();
                uf.Role = role; uf.Name = Str(f, "name");
                if (role == "head") { if (m.Head != null) throw UsbFetchException.Bad("roles"); m.Head = uf; }
                else if (role == "p1") { if (m.P1 != null) throw UsbFetchException.Bad("roles"); m.P1 = uf; }
                else throw UsbFetchException.Bad("roles");

                if (!GoodName(uf.Name)) throw UsbFetchException.Bad("name");
                if (!f.TryGetValue("size", out o) || !ToLong(o, out uf.Size)) throw UsbFetchException.Bad("size");
                uf.Sha256 = Str(f, "sha256");
                if (uf.Sha256 == null || !HexRe.IsMatch(uf.Sha256)) throw UsbFetchException.Bad("hash");
                uf.Sha256 = uf.Sha256.ToLowerInvariant();
                if (role == "p1")
                {
                    if (!f.TryGetValue("rawSize", out o) || !ToLong(o, out uf.RawSize)) throw UsbFetchException.Bad("size");
                    uf.RawSha256 = Str(f, "rawSha256");
                    if (uf.RawSha256 == null || !HexRe.IsMatch(uf.RawSha256)) throw UsbFetchException.Bad("hash");
                    uf.RawSha256 = uf.RawSha256.ToLowerInvariant();
                }
            }
            if (m.Head == null || m.P1 == null) throw UsbFetchException.Bad("roles");
            if (string.Equals(m.Head.Name, m.P1.Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Head.Name, ManifestName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.P1.Name, ManifestName, StringComparison.OrdinalIgnoreCase)) throw UsbFetchException.Bad("name");
            if (m.Head.Size != HeadSize) throw UsbFetchException.Bad("size");
            if (m.P1.Size < 1 || m.P1.Size > MaxP1Size || m.P1.RawSize < 1 || m.P1.RawSize > MaxRawSize) throw UsbFetchException.Bad("size");

            Version app;
            if (!Version.TryParse(pin.AppVersion ?? Program.Version, out app)) app = new Version(0, 0);
            if (app < minV) throw UsbFetchException.MinApp(minApp);
            return m;
        }

        // ------------------------------------------------------------------------------------------ download

        sealed class Tracker
        {
            public long Total, Done;
            readonly Action<long, long, double> report;
            readonly Stopwatch clock = Stopwatch.StartNew();
            readonly Queue<long[]> samples = new Queue<long[]>();
            long lastReport = -1000;

            public Tracker(long total, Action<long, long, double> report)
            {
                Total = total; this.report = report;
            }

            public void Tick(bool force)
            {
                if (report == null) return;
                long now = clock.ElapsedMilliseconds;
                if (!force && now - lastReport < 100) return;
                lastReport = now;
                samples.Enqueue(new long[] { now, Done });
                while (samples.Count > 2 && now - samples.Peek()[0] > 5000) samples.Dequeue();
                long[] first = samples.Peek();
                double speed = now > first[0] ? (Done - first[1]) * 1000.0 / (now - first[0]) : 0;
                report(Done, Total, speed < 0 ? 0 : speed);
            }
        }

        static void Say(UsbFetchOptions o, string text) { if (o.Log != null) o.Log(text); }

        static void Wait(UsbFetchOptions o, int ms)
        {
            if (ms > 0 && o.Cancel.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(o.Cancel);
        }

        /// <summary>Repeats an attempt after failures with a growing pause. progress() tells how much has been got so far: new bytes reset the count.</summary>
        static void WithRetry(UsbFetchOptions o, string name, Func<long> progress, Action attempt)
        {
            int failures = 0;
            while (true)
            {
                o.Cancel.ThrowIfCancellationRequested();
                long before = progress();
                try { attempt(); return; }
                catch (UsbFetchException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (o.Cancel.IsCancellationRequested) throw new OperationCanceledException(o.Cancel);
                    if (progress() > before) failures = 0;
                    failures++;
                    if (failures >= o.MaxAttempts) throw UsbFetchException.Net(name, ex.Message);
                    int delay = o.RetryDelayMs != null ? o.RetryDelayMs(failures) : 0;
                    Say(o, L.F("usb.fetch.log.retry", name, Math.Max(1, (delay + 500) / 1000), failures + 1, o.MaxAttempts));
                    Wait(o, delay);
                }
            }
        }

        /// <summary>Downloads usb-manifest.json and checks it against the pinned hash.</summary>
        public static UsbManifest FetchManifest(UsbFetchOptions o)
        {
            string url = o.Pin.ManifestUrl;
            byte[] data = null;
            WithRetry(o, ManifestName, delegate { return 0; }, delegate
            {
                using (Stream s = o.Transport.Open(url, 0, o.Cancel))
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[16384];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        o.Cancel.ThrowIfCancellationRequested();
                        ms.Write(buf, 0, n);
                        if (ms.Length > MaxManifestSize) throw UsbFetchException.Bad("json");
                    }
                    data = ms.ToArray();
                }
            });
            return VerifyManifest(data, o.Pin);
        }

        static long LengthOf(string path)
        {
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
            catch (IOException) { return 0; }
        }

        static void DownloadFile(UsbFetchOptions o, UsbFile f, string folder, Tracker t)
        {
            string url = o.Pin.FileUrl(f.Name);
            string part = Path.Combine(folder, f.Name + ".part"), final = Path.Combine(folder, f.Name);
            long baseDone = t.Done;
            Say(o, L.F("usb.fetch.log.get", f.Name, Fmt.Size(f.Size)));
            try
            {
                WithRetry(o, f.Name, delegate { return LengthOf(part); }, delegate
                {
                    using (FileStream fs = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
                    using (SHA256 sha = SHA256.Create())
                    {
                        byte[] buf = new byte[65536];
                        long have = fs.Length;
                        if (have > f.Size) { fs.SetLength(0); have = 0; }
                        // Resuming: the part that is already there is hashed again before anything new is appended.
                        fs.Position = 0;
                        long left = have;
                        while (left > 0)
                        {
                            o.Cancel.ThrowIfCancellationRequested();
                            int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                            if (n <= 0) throw new EndOfStreamException();
                            sha.TransformBlock(buf, 0, n, null, 0);
                            left -= n;
                        }
                        t.Done = baseDone + have;
                        t.Tick(true);
                        if (have < f.Size)
                        {
                            if (have > 0) Say(o, L.F("usb.fetch.log.resume", f.Name, Fmt.Size(have)));
                            using (Stream net = o.Transport.Open(url, have, o.Cancel))
                            {
                                while (have < f.Size)
                                {
                                    o.Cancel.ThrowIfCancellationRequested();
                                    int n = net.Read(buf, 0, (int)Math.Min(buf.Length, f.Size - have));
                                    if (n <= 0) throw new EndOfStreamException(L.T("usb.fetch.err.early"));
                                    sha.TransformBlock(buf, 0, n, null, 0);
                                    fs.Write(buf, 0, n);
                                    have += n;
                                    t.Done = baseDone + have;
                                    t.Tick(false);
                                }
                            }
                        }
                        sha.TransformFinalBlock(buf, 0, 0);
                        fs.Flush(true);
                        if (!string.Equals(Hex(sha.Hash), f.Sha256, StringComparison.Ordinal)) throw UsbFetchException.Verify(f.Name);
                    }
                });
            }
            catch (UsbFetchException ex)
            {
                if (ex.Code == "verify") TryDelete(part);
                throw;
            }
            if (LengthOf(part) != f.Size) { TryDelete(part); throw UsbFetchException.Verify(f.Name); }
            if (File.Exists(final)) File.Delete(final);
            File.Move(part, final);
            t.Done = baseDone + f.Size;
            t.Tick(true);
            Say(o, L.F("usb.fetch.log.ok", f.Name));
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception) { }
        }

        /// <summary>Downloads and verifies both files into the temporary folder. The caller keeps the folder and disposes it.</summary>
        public static UsbImageSet DownloadFiles(UsbFetchOptions o, UsbManifest m, UsbTemp temp)
        {
            Tracker t = new Tracker(m.Head.Size + m.P1.Size, o.Progress);
            DownloadFile(o, m.Head, temp.Dir, t);
            DownloadFile(o, m.P1, temp.Dir, t);
            UsbImageSet s = new UsbImageSet();
            s.Manifest = m;
            s.HeadPath = Path.Combine(temp.Dir, m.Head.Name);
            s.P1Path = Path.Combine(temp.Dir, m.P1.Name);
            return s;
        }

        /// <summary>
        /// The whole online path: manifest, free space check, temporary folder, download, verification.
        /// baseDir is the folder that gets a DiskDuplicator\usb-&lt;id&gt; subfolder; null means %TEMP%. When the space is short a "space"
        /// error tells how much is needed, and the caller can call again with another folder.
        /// The folder is removed when this fails or is cancelled; on success the returned set removes it when disposed.
        /// </summary>
        public static UsbImageSet Download(UsbFetchOptions o, string baseDir)
        {
            UsbManifest m = FetchManifest(o);
            string root = UsbTemp.RootOf(baseDir);
            Directory.CreateDirectory(root);
            CheckSpace(root, m, o.FreeSpace);
            UsbTemp temp = UsbTemp.Create(baseDir);
            try
            {
                UsbImageSet s = DownloadFiles(o, m, temp);
                s.owned = temp;
                return s;
            }
            catch (Exception)
            {
                temp.Dispose();
                throw;
            }
        }

        // ------------------------------------------------------------------------------------------ offline

        /// <summary>
        /// The offline variant: the user's folder(s) or files hold usb-manifest.json, head.bin and p1.img.gz (the names the manifest gives).
        /// The same rules apply (pinned manifest hash, sizes, SHA-256). The files are used where they are and are never changed, moved or deleted.
        /// </summary>
        public static UsbImageSet OpenOffline(UsbFetchOptions o, params string[] paths)
        {
            Dictionary<string, string> found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (Directory.Exists(p))
                {
                    foreach (string f in Directory.GetFiles(p))
                        if (!found.ContainsKey(Path.GetFileName(f))) found[Path.GetFileName(f)] = Path.GetFullPath(f);
                }
                else if (File.Exists(p))
                {
                    if (!found.ContainsKey(Path.GetFileName(p))) found[Path.GetFileName(p)] = Path.GetFullPath(p);
                }
            }
            string mp;
            if (!found.TryGetValue(ManifestName, out mp)) throw UsbFetchException.Missing(ManifestName);
            if (new FileInfo(mp).Length > MaxManifestSize) throw UsbFetchException.Bad("json");
            UsbManifest m = VerifyManifest(File.ReadAllBytes(mp), o.Pin);

            UsbFile[] fl = new UsbFile[] { m.Head, m.P1 };
            string[] fp = new string[2];
            for (int i = 0; i < 2; i++)
                if (!found.TryGetValue(fl[i].Name, out fp[i])) throw UsbFetchException.Missing(fl[i].Name);
            UsbImageSet s = new UsbImageSet();
            s.Manifest = m; s.HeadPath = fp[0]; s.P1Path = fp[1];
            Hold(o, s, true);
            return s;
        }

        /// <summary>
        /// T-U19: opens head.bin and p1.img.gz of the set with FileShare.Read (nobody can write, rename or delete them while they are
        /// open) and checks their sizes and SHA-256 through these very handles, which the set keeps until it is disposed. The writer
        /// reads the files from these handles only, so what was checked is what is written. Throws "offline.verify" (offline) or
        /// "verify"; on any error nothing is kept open.
        /// </summary>
        public static void Hold(UsbFetchOptions o, UsbImageSet s, bool offline)
        {
            if (o == null) o = new UsbFetchOptions();
            s.Release();
            UsbFile[] fl = new UsbFile[] { s.Manifest.Head, s.Manifest.P1 };
            string[] fp = new string[] { s.HeadPath, s.P1Path };
            FileStream[] held = new FileStream[2];
            Tracker t = new Tracker(fl[0].Size + fl[1].Size, o.Progress);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    held[i] = new FileStream(fp[i], FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                    if (held[i].Length != fl[i].Size) throw offline ? UsbFetchException.OfflineVerify(fl[i].Name) : UsbFetchException.Verify(fl[i].Name);
                    Say(o, L.F("usb.fetch.log.check", fl[i].Name));
                    long baseDone = t.Done;
                    using (HashAlgorithm sha = UsbWriter.NewSha256())
                    {
                        byte[] buf = new byte[1 << 20];
                        int n;
                        while ((n = held[i].Read(buf, 0, buf.Length)) > 0)
                        {
                            o.Cancel.ThrowIfCancellationRequested();
                            sha.TransformBlock(buf, 0, n, null, 0);
                            t.Done += n;
                            t.Tick(false);
                        }
                        sha.TransformFinalBlock(buf, 0, 0);
                        if (!string.Equals(Hex(sha.Hash), fl[i].Sha256, StringComparison.Ordinal) || t.Done - baseDone != fl[i].Size)
                            throw offline ? UsbFetchException.OfflineVerify(fl[i].Name) : UsbFetchException.Verify(fl[i].Name);
                    }
                    t.Tick(true);
                }
            }
            catch
            {
                foreach (FileStream f in held) if (f != null) f.Dispose();
                throw;
            }
            s.HeadFs = held[0]; s.P1Fs = held[1];
        }

        /// <summary>A view of a held stream that reads from its start and leaves it open when disposed.</summary>
        sealed class Borrowed : Stream
        {
            readonly Stream inner;
            public Borrowed(Stream s) { inner = s; s.Position = 0; }
            public override int Read(byte[] b, int o, int c) { return inner.Read(b, o, c); }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
        }

        /// <summary>The unpacked p1 of a held set, read from its held handle (the set stays open).</summary>
        public static RawStream OpenRaw(UsbImageSet s)
        {
            if (!s.Held) throw new InvalidOperationException("the image files are not held");
            return new RawStream(new Borrowed(s.P1Fs), s.Manifest.P1.RawSize, s.Manifest.P1.RawSha256);
        }

        /// <summary>head.bin of a held set, read from its held handle: exactly Head.Size bytes, or null when the file is not that long.</summary>
        public static byte[] ReadHead(UsbImageSet s)
        {
            if (!s.Held) throw new InvalidOperationException("the image files are not held");
            FileStream f = s.HeadFs;
            if (f.Length != s.Manifest.Head.Size) return null;
            byte[] b = new byte[s.Manifest.Head.Size];
            f.Position = 0;
            int got = 0;
            while (got < b.Length)
            {
                int n = f.Read(b, got, b.Length - got);
                if (n <= 0) return null;
                got += n;
            }
            return b;
        }

        // ------------------------------------------------------------------------------------------ unpacking p1.img.gz

        /// <summary>
        /// The raw 2 GiB image of the first partition, unpacked from p1.img.gz while it is read. Read-only, not seekable. The SHA-256 of
        /// the raw bytes is computed on the way; when the end is reached the size and the hash are compared with the manifest, and
        /// a mismatch throws a "raw" error from the last Read. Verified is true only after a clean end.
        /// </summary>
        public sealed class RawStream : Stream
        {
            readonly Stream gz;
            readonly SHA256 sha = SHA256.Create();
            readonly long rawSize;
            readonly string rawSha;
            long pos;
            bool done;

            public bool Verified { get; private set; }
            public long RawSize { get { return rawSize; } }

            public RawStream(Stream packed, long rawSize, string rawSha256)
            {
                gz = new GZipStream(packed, CompressionMode.Decompress);
                this.rawSize = rawSize; rawSha = (rawSha256 ?? "").ToLowerInvariant();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count == 0) return 0;
                if (done) return 0;
                int n;
                try { n = gz.Read(buffer, offset, count); }
                catch (InvalidDataException) { throw UsbFetchException.Raw(); }
                if (n > 0)
                {
                    pos += n;
                    if (pos > rawSize) throw UsbFetchException.Raw();
                    sha.TransformBlock(buffer, offset, n, null, 0);
                    return n;
                }
                done = true;
                sha.TransformFinalBlock(new byte[0], 0, 0);
                if (pos != rawSize || !string.Equals(Hex(sha.Hash), rawSha, StringComparison.Ordinal)) throw UsbFetchException.Raw();
                Verified = true;
                return 0;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { return pos; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { gz.Dispose(); sha.Clear(); }
                base.Dispose(disposing);
            }
        }

        /// <summary>Opens p1.img.gz (a file already verified, or any file with the same layout) as the unpacked stream.</summary>
        public static RawStream OpenRaw(string p1Path, UsbFile p1)
        {
            FileStream fs = new FileStream(p1Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            try { return new RawStream(fs, p1.RawSize, p1.RawSha256); }
            catch (Exception) { fs.Dispose(); throw; }
        }
    }

    /// <summary>A Win32 error of UsbFs; Error is the system error code. The message names the call and the file (its name only, no folders).</summary>
    internal sealed class UsbFsException : IOException
    {
        public readonly int Error;
        public UsbFsException(int error, string operation, string name)
            : base(L.F("usb.fs.err", operation, name, new System.ComponentModel.Win32Exception(error).Message, error)) { Error = error; }
    }

    /// <summary>
    /// T-U19: file operations that never follow a link. Every path is opened with FILE_FLAG_OPEN_REPARSE_POINT, so a junction or a
    /// symbolic link is opened (and checked, or deleted) as itself. Paths may be ordinary (C:\x) or \\?\ paths, volume GUID paths
    /// included (\\?\Volume{guid}\x): .NET 4 path APIs reject those, so files are opened with CreateFileW and used through their handle.
    /// </summary>
    internal static unsafe class UsbFs
    {
        public const uint FILE_ATTRIBUTE_READONLY = 1, FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
        const uint FILE_SHARE_READ = 1;
        /// <summary>Bytes per read of the unbuffered read-back (a multiple of every sector size up to 4096).</summary>
        const int Block = 1 << 20;

        /// <summary>The \\?\ form of a path (left as it is when it already has one).</summary>
        public static string Long(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full.Substring(2);
            return @"\\?\" + full;
        }

        public static string Join(string dir, string name) { return dir.TrimEnd('\\') + "\\" + name; }

        public static string NameOf(string path) { string t = path.TrimEnd('\\'); return t.Substring(t.LastIndexOf('\\') + 1); }

        static bool Missing(int e) { return e == Native.ERROR_FILE_NOT_FOUND || e == Native.ERROR_PATH_NOT_FOUND; }

        /// <summary>CreateFileW with FILE_FLAG_OPEN_REPARSE_POINT; null when the file is missing and allowMissing; throws UsbFsException otherwise.</summary>
        public static SafeFileHandle OpenRaw(string path, uint access, uint share, uint disposition, uint flags, bool allowMissing)
        {
            SafeFileHandle h = Native.CreateFileW(Long(path), access, share, IntPtr.Zero, disposition, flags | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (!h.IsInvalid) return h;
            int e = Marshal.GetLastWin32Error();
            h.Dispose();
            if (allowMissing && Missing(e)) return null;
            throw new UsbFsException(e, "CreateFile", NameOf(path));
        }

        /// <summary>As OpenRaw, and refuses a reparse point (UsbWriteException "reparse").</summary>
        public static SafeFileHandle Open(string path, uint access, uint share, uint disposition, uint flags, bool allowMissing)
        {
            SafeFileHandle h = OpenRaw(path, access, share, disposition, flags, allowMissing);
            if (h == null) return null;
            try
            {
                if ((Attributes(h, NameOf(path)) & FILE_ATTRIBUTE_REPARSE_POINT) != 0) throw new UsbWriteException("reparse", L.F("usb.write.err.reparse", NameOf(path)));
                return h;
            }
            catch { h.Dispose(); throw; }
        }

        /// <summary>
        /// The attributes of an open file, the reparse point bit included (FileBasicInfo). Not FileAttributeTagInfo: the FAT and exFAT
        /// drivers do not implement it (ERROR_INVALID_PARAMETER), and p2 of the stick is exFAT. name is for the error message.
        /// </summary>
        public static uint Attributes(SafeFileHandle h, string name)
        {
            byte[] b = new byte[40];            // FILE_BASIC_INFO: four times, then the attributes
            fixed (byte* p = b)
                if (!Native.GetFileInformationByHandleEx(h, Native.FileBasicInfo, p, b.Length))
                    throw new UsbFsException(Marshal.GetLastWin32Error(), "GetFileInformationByHandleEx(FileBasicInfo)", name);
            return BitConverter.ToUInt32(b, 32);
        }

        /// <summary>The path of an open file as \\?\Volume{guid}\..., the same form for every handle (links in the path resolved).</summary>
        public static string FinalPath(SafeFileHandle h, string name)
        {
            StringBuilder sb = new StringBuilder(512);
            int n = Native.GetFinalPathNameByHandleW(h, sb, sb.Capacity, Native.VOLUME_NAME_GUID);
            if (n > sb.Capacity)
            {
                sb = new StringBuilder(n + 1);
                n = Native.GetFinalPathNameByHandleW(h, sb, sb.Capacity, Native.VOLUME_NAME_GUID);
            }
            if (n <= 0 || n > sb.Capacity) throw new UsbFsException(Marshal.GetLastWin32Error(), "GetFinalPathNameByHandle", name);
            return sb.ToString(0, n).TrimEnd('\\');
        }

        /// <summary>
        /// Marks an open file or folder for deletion (FileDispositionInfo); it goes when the last handle closes. The handle needs DELETE,
        /// FILE_READ_ATTRIBUTES and FILE_WRITE_ATTRIBUTES. A read-only file is made writable first. A folder that is not empty fails
        /// with ERROR_DIR_NOT_EMPTY. A link opened as itself (FILE_FLAG_OPEN_REPARSE_POINT) is deleted as a link.
        /// </summary>
        public static void SetDelete(SafeFileHandle h, string name)
        {
            ClearReadOnly(h);
            byte del = 1;
            if (!Native.SetFileInformationByHandle(h, Native.FileDispositionInfo, &del, 1))
                throw new UsbFsException(Marshal.GetLastWin32Error(), "SetFileInformationByHandle(FileDispositionInfo)", name);
        }

        /// <summary>Clears the read-only attribute of an open file (the handle needs FILE_READ_ATTRIBUTES and FILE_WRITE_ATTRIBUTES). Best effort.</summary>
        static void ClearReadOnly(SafeFileHandle h)
        {
            byte[] basic = new byte[40];
            fixed (byte* p = basic)
            {
                if (Native.GetFileInformationByHandleEx(h, Native.FileBasicInfo, p, basic.Length))
                {
                    uint a = BitConverter.ToUInt32(basic, 32);
                    if ((a & FILE_ATTRIBUTE_READONLY) != 0)
                    {
                        byte[] set = new byte[40];          // zero times: not changed
                        uint na = a & ~FILE_ATTRIBUTE_READONLY;
                        BitConverter.GetBytes(na == 0 ? FILE_ATTRIBUTE_NORMAL : na).CopyTo(set, 32);
                        fixed (byte* q = set) Native.SetFileInformationByHandle(h, Native.FileBasicInfo, q, set.Length);
                    }
                }
            }
        }

        /// <summary>Deletes a file (or an empty folder, or a link as a link) without following links. Nothing happens when it is missing.</summary>
        public static void Delete(string path)
        {
            using (SafeFileHandle h = OpenRaw(path, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.FILE_WRITE_ATTRIBUTES, Native.SHARE_ALL,
                                              Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, true))
                if (h != null) SetDelete(h, NameOf(path));
        }

        /// <summary>True when the path exists (as a file or a folder); throws "reparse" when it is a link.</summary>
        public static bool Exists(string path)
        {
            using (SafeFileHandle h = Open(path, Native.FILE_READ_ATTRIBUTES, Native.SHARE_ALL, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, true))
                return h != null;
        }

        /// <summary>Creates the folder when it is missing; refuses a link or a file in its place.</summary>
        public static void EnsureDir(string path)
        {
            if (!Native.CreateDirectoryW(Long(path), IntPtr.Zero))
            {
                int e = Marshal.GetLastWin32Error();
                if (e != Native.ERROR_ALREADY_EXISTS) throw new UsbFsException(e, "CreateDirectory", NameOf(path));
            }
            using (SafeFileHandle h = Open(path, Native.FILE_READ_ATTRIBUTES, Native.SHARE_ALL, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, false))
                if ((Attributes(h, NameOf(path)) & FILE_ATTRIBUTE_DIRECTORY) == 0)
                    throw new UsbFsException(Native.ERROR_ALREADY_EXISTS, "CreateDirectory", NameOf(path));
        }

        /// <summary>
        /// The bytes of a small file, read-only; null when it is missing. tooBig: the file is longer than cap (then null too).
        /// Refuses a link ("reparse").
        /// </summary>
        public static byte[] ReadSmall(string path, int cap, out bool tooBig)
        {
            tooBig = false;
            using (SafeFileHandle h = Open(path, Native.GENERIC_READ, FILE_SHARE_READ, Native.OPEN_EXISTING, 0, true))
            {
                if (h == null) return null;
                if ((Attributes(h, NameOf(path)) & FILE_ATTRIBUTE_DIRECTORY) != 0) throw new UsbFsException(Native.ERROR_FILE_NOT_FOUND, "CreateFile", NameOf(path));
                long size;
                if (!Native.GetFileSizeEx(h, out size)) throw new UsbFsException(Marshal.GetLastWin32Error(), "GetFileSizeEx", NameOf(path));
                if (size > cap) { tooBig = true; return null; }
                byte[] b = new byte[(int)size];
                using (FileStream fs = new FileStream(h, FileAccess.Read, 4096))
                {
                    int got = 0;
                    while (got < b.Length)
                    {
                        int n = fs.Read(b, got, b.Length - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got != b.Length) throw new EndOfStreamException();
                }
                return b;
            }
        }

        /// <summary>
        /// Writes data to path.tmp (any old path.tmp deleted first, as itself), flushes it to the device, reads it back from the device
        /// (FILE_FLAG_NO_BUFFERING: not from the Windows file cache) and compares, then puts it in place of path with
        /// MoveFileExW(MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH): path is either the old file or the new one, never missing
        /// (on NTFS; exFAT has no journal, so a stick pulled out right here is covered by the unfinished.txt marker only).
        /// Throws UsbWriteException "copy" (text usb.write.err.copyverify) when the read-back differs, "reparse" when path is a link.
        /// </summary>
        public static void WriteReplace(string path, byte[] data, CancellationToken cancel)
        {
            string name = NameOf(path), tmp = path + ".tmp";
            Delete(tmp);
            try
            {
                using (SafeFileHandle h = OpenRaw(tmp, Native.GENERIC_WRITE, 0, Native.CREATE_NEW, 0, false))
                using (FileStream fs = new FileStream(h, FileAccess.Write, 1 << 16))
                {
                    int off = 0;
                    while (off < data.Length)
                    {
                        cancel.ThrowIfCancellationRequested();
                        int n = Math.Min(1 << 20, data.Length - off);
                        fs.Write(data, off, n);
                        off += n;
                    }
                    fs.Flush(true);
                }
                if (!ReadBackEquals(tmp, data, cancel)) throw new UsbWriteException("copy", L.F("usb.write.err.copyverify", name));
                // The old file: refused when it is a link; made writable when it is read-only (MoveFileExW does not replace those).
                using (SafeFileHandle old = Open(path, Native.FILE_READ_ATTRIBUTES | Native.FILE_WRITE_ATTRIBUTES, Native.SHARE_ALL, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, true))
                    if (old != null) ClearReadOnly(old);
                if (!Native.MoveFileExW(Long(tmp), Long(path), Native.MOVEFILE_REPLACE_EXISTING | Native.MOVEFILE_WRITE_THROUGH))
                    throw new UsbFsException(Marshal.GetLastWin32Error(), "MoveFileEx", name);
            }
            catch
            {
                try { Delete(tmp); } catch (Exception) { }
                throw;
            }
        }

        /// <summary>Reads the file with FILE_FLAG_NO_BUFFERING (sector-aligned buffer and lengths) and compares it with data.</summary>
        public static bool ReadBackEquals(string path, byte[] data, CancellationToken cancel)
        {
            using (SafeFileHandle h = Open(path, Native.GENERIC_READ, FILE_SHARE_READ, Native.OPEN_EXISTING, Native.FILE_FLAG_NO_BUFFERING, false))
            {
                IntPtr mem = Marshal.AllocHGlobal(Block + 4096);
                try
                {
                    byte* p = (byte*)(((long)mem + 4095) & ~4095L);
                    long off = 0;
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        int got;
                        if (!Native.ReadFile(h, p, Block, out got, null)) throw new UsbFsException(Marshal.GetLastWin32Error(), "ReadFile", NameOf(path));
                        if (got <= 0) break;
                        if (off + got > data.Length) return false;
                        for (int i = 0; i < got; i++) if (p[i] != data[off + i]) return false;
                        off += got;
                        if (got < Block) break;         // the end of the file (the next offset would not be aligned)
                    }
                    return off == data.Length;
                }
                finally { Marshal.FreeHGlobal(mem); }
            }
        }

        /// <summary>The file system of a volume root such as \\?\Volume{guid}\ ("exFAT"); null when it has none or cannot be read (error: the code).</summary>
        public static string FileSystem(string root, out int error)
        {
            StringBuilder lb = new StringBuilder(261), fs = new StringBuilder(261);
            uint serial, maxComp, flags;
            error = 0;
            string r = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            if (Native.GetVolumeInformationW(r, lb, lb.Capacity, out serial, out maxComp, out flags, fs, fs.Capacity)) return fs.ToString();
            error = Marshal.GetLastWin32Error();
            return null;
        }
    }

    /// <summary>
    /// %TEMP%\DiskDuplicator\usb-&lt;id&gt;\ : the working folder of one run. The program keeps a lock file open in it (FileShare.None)
    /// for as long as it lives, so a cleanup in another run can tell a leftover from a folder in use. Nothing outside
    /// &lt;base&gt;\DiskDuplicator\usb-* is ever deleted, and reparse points (junctions, links) are removed as links, never followed.
    ///
    /// T-U19: the folders hold only files, so the removal never goes into a subfolder: a subfolder is removed only when it is empty,
    /// otherwise it is left (and logged). Every entry is opened by handle as itself (FILE_FLAG_OPEN_REPARSE_POINT), its final path is
    /// checked to lie directly in the folder, and it is deleted through that handle. The folder is held open (no delete sharing, so it
    /// cannot be renamed meanwhile), must not be a link and must have the final path &lt;root&gt;\usb-&lt;id&gt;.
    ///
    /// New folders get an explicit, protected DACL: BUILTIN\Administrators, SYSTEM and the current user have full control, and nothing
    /// is inherited from the parent (%TEMP% or a folder the user chose may be writable by others). The current user keeps access so
    /// that the user can see and remove the files; other accounts get none.
    /// </summary>
    internal sealed class UsbTemp : IDisposable
    {
        public const string RootName = "DiskDuplicator";
        public const string Prefix = "usb-";
        public const string LockName = "lock";

        public readonly string Root, Dir;
        readonly object gate = new object();
        FileStream lockFs;
        bool disposed;

#if VERIFYTEST
        /// <summary>Test builds only: called with the path of each entry right before it is opened for deletion (the tests swap things here).</summary>
        internal static Action<string> TestBeforeOpen;
        /// <summary>Test builds only: replaces the owner lookup of a stale folder.</summary>
        internal static Func<string, SecurityIdentifier> TestOwnerOf;
#endif

        UsbTemp(string root, string dir, FileStream lk) { Root = root; Dir = dir; lockFs = lk; }

        public static string DefaultBase() { return Path.GetTempPath(); }

        /// <summary>The DiskDuplicator folder under a base folder (null: %TEMP%).</summary>
        public static string RootOf(string baseDir)
        {
            return Path.Combine(Path.GetFullPath(string.IsNullOrEmpty(baseDir) ? DefaultBase() : baseDir), RootName);
        }

        static string NewId()
        {
            byte[] b = new byte[6];
            using (RNGCryptoServiceProvider r = new RNGCryptoServiceProvider()) r.GetBytes(b);
            return UsbFetch.Hex(b);
        }

        /// <summary>The protected DACL of a new usb-* folder (see the class comment), inherited by the files in it.</summary>
        internal static DirectorySecurity FolderSecurity()
        {
            DirectorySecurity ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(true, false);
            InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            List<SecurityIdentifier> sids = new List<SecurityIdentifier>();
            sids.Add(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            sids.Add(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            using (WindowsIdentity me = WindowsIdentity.GetCurrent())
                if (me.User != null && !sids.Contains(me.User)) sids.Add(me.User);
            foreach (SecurityIdentifier s in sids)
                ds.AddAccessRule(new FileSystemAccessRule(s, FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
            return ds;
        }

        /// <summary>CreateDirectoryW with the protected DACL. False when the folder already exists (it is never reused); throws on other errors.</summary>
        static bool CreateSecured(string dir)
        {
            byte[] sd = FolderSecurity().GetSecurityDescriptorBinaryForm();
            GCHandle pin = GCHandle.Alloc(sd, GCHandleType.Pinned);
            try
            {
                Native.SECURITY_ATTRIBUTES sa = new Native.SECURITY_ATTRIBUTES();
                sa.nLength = Marshal.SizeOf(typeof(Native.SECURITY_ATTRIBUTES));
                sa.lpSecurityDescriptor = pin.AddrOfPinnedObject();
                if (Native.CreateDirectorySecured(UsbFs.Long(dir), ref sa)) return true;
                int e = Marshal.GetLastWin32Error();
                if (e == Native.ERROR_ALREADY_EXISTS) return false;
                throw new UsbFsException(e, "CreateDirectory", UsbFs.NameOf(dir));
            }
            finally { pin.Free(); }
        }

        public static UsbTemp Create(string baseDir)
        {
            string root = RootOf(baseDir);
            Directory.CreateDirectory(root);
            if (IsReparse(root)) throw UsbFetchException.Unsafe(root);
            for (int i = 0; i < 8; i++)
            {
                string dir = Path.Combine(root, Prefix + NewId());
                if (!CreateSecured(dir)) continue;          // exists already (made by someone else): another name
                FileStream lk;
                try { lk = new FileStream(Path.Combine(dir, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
                catch (Exception)
                {
                    try { RemoveFolder(root, dir, null, null); } catch (Exception) { }
                    throw;
                }
                return new UsbTemp(root, dir, lk);
            }
            throw new IOException(root);
        }

        /// <summary>Removes the folder and the lock. Safe to call again and from several places; never throws for a folder it cannot remove (the next start cleans it).</summary>
        public void Dispose()
        {
            FileStream lk;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                lk = lockFs; lockFs = null;
            }
            try { RemoveFolder(Root, Dir, lk, null); }
            catch (Exception ex)
            {
                DiagLog.Warn("usb temp folder not removed: " + ex.Message);
                try { if (lk != null) lk.Dispose(); } catch (Exception) { }
            }
        }

        static bool IsReparse(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static string Trim(string p) { return p.TrimEnd('\\', '/'); }

        /// <summary>Throws "unsafe" unless folder is exactly &lt;root&gt;\usb-&lt;letters and digits&gt; and root is a real folder named DiskDuplicator.</summary>
        static void Guard(string root, string folder)
        {
            string r, d;
            try { r = Trim(Path.GetFullPath(root)); d = Trim(Path.GetFullPath(folder)); }
            catch (Exception) { throw UsbFetchException.Unsafe(folder); }
            string leaf = Path.GetFileName(d);
            if (!string.Equals(Path.GetFileName(r), RootName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Trim(Path.GetDirectoryName(d) ?? ""), r, StringComparison.OrdinalIgnoreCase) ||
                leaf.Length <= Prefix.Length || !leaf.StartsWith(Prefix, StringComparison.Ordinal) ||
                !Regex.IsMatch(leaf.Substring(Prefix.Length), "^[A-Za-z0-9]+$") ||
                IsReparse(r))
                throw UsbFetchException.Unsafe(folder);
        }

        /// <summary>The folder is not empty: something in it was left (a subfolder with content, or an entry that is not where it should be).</summary>
        sealed class LeftException : IOException { public LeftException(string m) : base(m) { } }

        /// <summary>
        /// Removes one usb-* folder of the root. A junction or link in its place, or inside it, is removed as a link and not followed;
        /// subfolders are not entered (an empty one is removed, one with content is left and logged). ownedLock is the lock file stream
        /// this process holds in it (closed here, after the other entries).
        /// </summary>
        internal static void RemoveFolder(string root, string folder, FileStream ownedLock, Action<string> log)
        {
            try { Guard(root, folder); }
            catch (Exception) { if (ownedLock != null) ownedLock.Dispose(); throw; }
            string dir = Trim(Path.GetFullPath(folder));
            Exception last = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    RemoveOnce(Trim(Path.GetFullPath(root)), dir, ref ownedLock, attempt == 4 ? log : null);
                    last = null;
                    break;
                }
                catch (UsbFetchException) { if (ownedLock != null) ownedLock.Dispose(); throw; }
                catch (Exception ex) { last = ex; Thread.Sleep(100); }
            }
            if (ownedLock != null) ownedLock.Dispose();
            if (last != null) throw last;
        }

        /// <summary>Removes a usb-* folder of the root that this process holds no lock in (fails if a running program owns it: its lock file cannot be deleted).</summary>
        public static void RemoveFolder(string root, string folder)
        {
            RemoveFolder(root, folder, null, null);
        }

        const uint DeleteAccess = Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.FILE_WRITE_ATTRIBUTES;

        static void RemoveOnce(string root, string dir, ref FileStream ownedLock, Action<string> log)
        {
            string leaf = Path.GetFileName(dir);
            // The root and the folder are held without delete sharing: neither can be renamed or replaced while this runs.
            using (SafeFileHandle rh = UsbFs.OpenRaw(root, Native.FILE_READ_ATTRIBUTES, Native.SHARE_RW, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, false))
            {
                if ((UsbFs.Attributes(rh, RootName) & UsbFs.FILE_ATTRIBUTE_REPARSE_POINT) != 0) throw UsbFetchException.Unsafe(root);
                string rootFinal = UsbFs.FinalPath(rh, RootName);
                SafeFileHandle dh = UsbFs.OpenRaw(dir, DeleteAccess, Native.SHARE_RW, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, true);
                if (dh == null) return;                                         // already gone
                using (dh)
                {
                    string dirFinal = UsbFs.FinalPath(dh, leaf);
                    if (!string.Equals(dirFinal, rootFinal + "\\" + leaf, StringComparison.OrdinalIgnoreCase)) throw UsbFetchException.Unsafe(dir);
                    uint a = UsbFs.Attributes(dh, leaf);
                    if ((a & UsbFs.FILE_ATTRIBUTE_REPARSE_POINT) != 0 || (a & UsbFs.FILE_ATTRIBUTE_DIRECTORY) == 0)
                    {
                        UsbFs.SetDelete(dh, leaf);                              // a link (or a file) in the place of the folder: only it goes
                        return;
                    }
                    string left = null;
                    foreach (string e in Directory.GetFileSystemEntries(dir))
                    {
                        string name = Path.GetFileName(e);
                        if (string.Equals(name, LockName, StringComparison.OrdinalIgnoreCase)) continue;
                        string why = DeleteEntry(dirFinal, dir, name);
                        if (why != null && left == null) left = why;
                    }
                    if (ownedLock != null) { ownedLock.Dispose(); ownedLock = null; }
                    string lw = DeleteEntry(dirFinal, dir, LockName);
                    if (lw != null && left == null) left = lw;
                    if (left != null)
                    {
                        if (log != null) log(L.F("usb.fetch.log.left", leaf, left));
                        DiagLog.Warn("usb temp folder " + leaf + " left: " + left);
                        throw new LeftException(left);
                    }
                    UsbFs.SetDelete(dh, leaf);
                }
            }
        }

        /// <summary>Deletes one entry of the folder as itself. Null when it is gone; otherwise why it was left.</summary>
        static string DeleteEntry(string dirFinal, string dir, string name)
        {
            string path = dir + "\\" + name;
#if VERIFYTEST
            if (TestBeforeOpen != null) TestBeforeOpen(path);
#endif
            using (SafeFileHandle h = UsbFs.OpenRaw(path, DeleteAccess, Native.SHARE_ALL, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, true))
            {
                if (h == null) return null;
                if (!string.Equals(UsbFs.FinalPath(h, name), dirFinal + "\\" + name, StringComparison.OrdinalIgnoreCase)) return L.F("usb.fetch.left.moved", name);
                try { UsbFs.SetDelete(h, name); }
                catch (UsbFsException ex)
                {
                    if (ex.Error == Native.ERROR_DIR_NOT_EMPTY) return L.F("usb.fetch.left.notempty", name);
                    throw;
                }
            }
            return null;
        }

        static readonly SecurityIdentifier Admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        static readonly SecurityIdentifier SystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        /// <summary>A stale folder is removed only when its owner is the current user, BUILTIN\Administrators or SYSTEM.</summary>
        internal static bool OwnerAllowed(SecurityIdentifier owner)
        {
            if (owner == null) return false;
            if (owner == Admins || owner == SystemSid) return true;
            using (WindowsIdentity me = WindowsIdentity.GetCurrent()) return me.User != null && owner == me.User;
        }

        static SecurityIdentifier OwnerOf(string dir)
        {
#if VERIFYTEST
            if (TestOwnerOf != null) return TestOwnerOf(dir);
#endif
            try { return (SecurityIdentifier)Directory.GetAccessControl(dir, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Startup cleanup: removes the usb-* folders of the root that no running program owns (their lock file can be opened).
        /// A folder without a lock file is removed only when it is older than ten minutes. A folder (not a link in its place) is removed
        /// only when its owner is the current user, Administrators or SYSTEM. Returns how many were removed.
        /// </summary>
        public static int CleanupStale(string baseDir, Action<string> log)
        {
            string root = RootOf(baseDir);
            int removed = 0;
            if (!Directory.Exists(root) || IsReparse(root)) return 0;
            string[] dirs;
            try { dirs = Directory.GetDirectories(root, Prefix + "*"); }
            catch (Exception) { return 0; }
            foreach (string d in dirs)
            {
                try
                {
                    Guard(root, d);
                    if (IsReparse(d))                                        // a link in the place of a folder: removed as a link
                    {
                        RemoveFolder(root, d, null, log);
                        removed++;
                        if (log != null) log(L.F("usb.fetch.log.stale", Path.GetFileName(d)));
                        continue;
                    }
                    if (!OwnerAllowed(OwnerOf(d)))
                    {
                        if (log != null) log(L.F("usb.fetch.log.foreign", Path.GetFileName(d)));
                        continue;
                    }
                    string lockPath = Path.Combine(d, LockName);
                    FileStream lk = null;
                    if (File.Exists(lockPath))
                    {
                        try { lk = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None); }
                        catch (IOException) { continue; }                      // another run owns it
                        catch (UnauthorizedAccessException) { continue; }
                    }
                    else if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) < TimeSpan.FromMinutes(10)) continue;
                    RemoveFolder(root, d, lk, log);
                    removed++;
                    if (log != null) log(L.F("usb.fetch.log.stale", Path.GetFileName(d)));
                }
                catch (Exception) { }
            }
            return removed;
        }
    }

    /// <summary>The real transport: HTTPS GET with a Range header, only from the project's release downloads.</summary>
    internal sealed class UsbHttpTransport : IUsbTransport
    {
        sealed class Owned : Stream
        {
            readonly Stream inner;
            readonly WebResponse resp;
            readonly CancellationTokenRegistration reg;

            public Owned(Stream inner, WebResponse resp, CancellationTokenRegistration reg) { this.inner = inner; this.resp = resp; this.reg = reg; }
            public override int Read(byte[] b, int o, int c) { return inner.Read(b, o, c); }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    reg.Dispose();
                    try { inner.Dispose(); } catch (Exception) { }
                    try { resp.Close(); } catch (Exception) { }
                }
                base.Dispose(disposing);
            }
        }

        public Stream Open(string url, long offset, CancellationToken cancel)
        {
            if (!UsbFetch.UrlAllowed(url)) throw UsbFetchException.Url();
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "DiskDuplicator/" + Program.Version;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            if (offset > 0) req.AddRange(offset);
            CancellationTokenRegistration reg = cancel.Register(delegate { try { req.Abort(); } catch (Exception) { } });
            HttpWebResponse resp = null;
            try
            {
                resp = (HttpWebResponse)req.GetResponse();
                if (resp.ResponseUri.Scheme != Uri.UriSchemeHttps) throw UsbFetchException.Url();
                Stream s = resp.GetResponseStream();
                if (offset > 0)
                {
                    if (resp.StatusCode == HttpStatusCode.PartialContent)
                    {
                        string cr = resp.Headers["Content-Range"] ?? "";
                        if (!cr.StartsWith("bytes " + offset + "-", StringComparison.Ordinal)) throw new IOException("Content-Range");
                    }
                    else
                    {
                        // The server ignored the range and sends the file from the start: skip what is already there.
                        byte[] skip = new byte[65536];
                        long left = offset;
                        while (left > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int n = s.Read(skip, 0, (int)Math.Min(skip.Length, left));
                            if (n <= 0) throw new EndOfStreamException();
                            left -= n;
                        }
                    }
                }
                return new Owned(s, resp, reg);
            }
            catch (Exception)
            {
                reg.Dispose();
                if (resp != null) resp.Close();
                throw;
            }
        }
    }
}
