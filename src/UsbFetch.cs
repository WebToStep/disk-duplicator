using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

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

        public void Dispose()
        {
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
            Tracker t = new Tracker(m.Head.Size + m.P1.Size, o.Progress);
            for (int i = 0; i < 2; i++)
            {
                if (new FileInfo(fp[i]).Length != fl[i].Size) throw UsbFetchException.OfflineVerify(fl[i].Name);
                Say(o, L.F("usb.fetch.log.check", fl[i].Name));
                long baseDone = t.Done;
                using (FileStream fs = new FileStream(fp[i], FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] buf = new byte[1 << 20];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        o.Cancel.ThrowIfCancellationRequested();
                        sha.TransformBlock(buf, 0, n, null, 0);
                        t.Done += n;
                        t.Tick(false);
                    }
                    sha.TransformFinalBlock(buf, 0, 0);
                    if (!string.Equals(Hex(sha.Hash), fl[i].Sha256, StringComparison.Ordinal) || t.Done - baseDone != fl[i].Size)
                        throw UsbFetchException.OfflineVerify(fl[i].Name);
                }
                t.Tick(true);
            }
            UsbImageSet s = new UsbImageSet();
            s.Manifest = m; s.HeadPath = fp[0]; s.P1Path = fp[1];
            return s;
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

    /// <summary>
    /// %TEMP%\DiskDuplicator\usb-&lt;id&gt;\ : the working folder of one run. The program keeps a lock file open in it (FileShare.None)
    /// for as long as it lives, so a cleanup in another run can tell a leftover from a folder in use. Nothing outside
    /// &lt;base&gt;\DiskDuplicator\usb-* is ever deleted, and reparse points (junctions, links) are removed as links, never followed.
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

        public static UsbTemp Create(string baseDir)
        {
            string root = RootOf(baseDir);
            Directory.CreateDirectory(root);
            if (IsReparse(root)) throw UsbFetchException.Unsafe(root);
            for (int i = 0; i < 8; i++)
            {
                string dir = Path.Combine(root, Prefix + NewId());
                if (Directory.Exists(dir)) continue;
                Directory.CreateDirectory(dir);
                FileStream lk;
                try { lk = new FileStream(Path.Combine(dir, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
                catch (Exception)
                {
                    try { Directory.Delete(dir, true); } catch (Exception) { }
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
            try { RemoveFolder(Root, Dir, lk); }
            catch (Exception)
            {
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

        /// <summary>
        /// Removes one usb-* folder of the root. A junction or link in its place, or inside it, is removed as a link and not followed.
        /// ownedLock is the lock file stream this process holds in it (closed here, last).
        /// </summary>
        internal static void RemoveFolder(string root, string folder, FileStream ownedLock)
        {
            try { Guard(root, folder); }
            catch (Exception) { if (ownedLock != null) ownedLock.Dispose(); throw; }
            string dir = Trim(Path.GetFullPath(folder));
            string lockPath = Path.Combine(dir, LockName);
            Exception last = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (IsReparse(dir)) { Unlink(dir); break; }
                    if (Directory.Exists(dir)) DeleteContents(dir, lockPath);
                    if (ownedLock != null) { ownedLock.Dispose(); ownedLock = null; }
                    if (Directory.Exists(dir))
                    {
                        TryClearAttrs(lockPath);
                        if (File.Exists(lockPath)) File.Delete(lockPath);
                        Directory.Delete(dir, false);
                    }
                    last = null;
                    break;
                }
                catch (Exception ex) { last = ex; Thread.Sleep(100); }
            }
            if (ownedLock != null) ownedLock.Dispose();
            if (last != null) throw last;
        }

        /// <summary>Removes a usb-* folder of the root that this process holds no lock in (fails if a running program owns it: its lock file cannot be deleted).</summary>
        public static void RemoveFolder(string root, string folder)
        {
            RemoveFolder(root, folder, null);
        }

        static void TryClearAttrs(string path)
        {
            try { File.SetAttributes(path, FileAttributes.Normal); } catch (Exception) { }
        }

        static void Unlink(string path)
        {
            FileAttributes a = File.GetAttributes(path);
            if ((a & FileAttributes.Directory) != 0) Directory.Delete(path, false);        // a junction or directory link: the link only
            else { TryClearAttrs(path); File.Delete(path); }
        }

        static void DeleteContents(string dir, string keep)
        {
            DirectoryInfo di = new DirectoryInfo(dir);
            foreach (FileSystemInfo e in di.GetFileSystemInfos())
            {
                if (string.Equals(e.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) { Unlink(e.FullName); continue; }
                if ((e.Attributes & FileAttributes.Directory) != 0)
                {
                    DeleteContents(e.FullName, null);
                    Directory.Delete(e.FullName, false);
                }
                else
                {
                    if ((e.Attributes & FileAttributes.ReadOnly) != 0) TryClearAttrs(e.FullName);
                    File.Delete(e.FullName);
                }
            }
        }

        /// <summary>
        /// Startup cleanup: removes the usb-* folders of the root that no running program owns (their lock file can be opened).
        /// A folder without a lock file is removed only when it is older than ten minutes. Returns how many were removed.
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
                        RemoveFolder(root, d, null);
                        removed++;
                        if (log != null) log(L.F("usb.fetch.log.stale", Path.GetFileName(d)));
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
                    RemoveFolder(root, d, lk);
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
