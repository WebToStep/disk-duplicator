#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>Test builds only (T-U13): the self-test and the decompression benchmark of UsbFetch. No network, no administrator rights.</summary>
    internal static partial class UsbFetch
    {
        static string failed;
        static Action<string> tlog;

        static void Expect(string name, bool ok)
        {
            tlog((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        /// <summary>Runs the action; true when it throws a UsbFetchException with the code (and the detail, when given).</summary>
        static bool Throws(Action a, string code, string detail)
        {
            try { a(); }
            catch (UsbFetchException ex) { return ex.Code == code && (detail == null || ex.Detail == detail) && !string.IsNullOrEmpty(ex.Message); }
            catch (Exception ex) { tlog("      unexpected " + ex.GetType().Name + ": " + ex.Message); return false; }
            return false;
        }

        static bool NoThrow(Action a)
        {
            try { a(); return true; }
            catch (Exception ex) { tlog("      unexpected " + ex.GetType().Name + ": " + ex.Message); return false; }
        }

        static bool ThrowsCancel(Action a)
        {
            try { a(); }
            catch (OperationCanceledException) { return true; }
            catch (Exception ex) { tlog("      unexpected " + ex.GetType().Name + ": " + ex.Message); }
            return false;
        }

        // ------------------------------------------------------------------ a fake transport

        sealed class Fake : IUsbTransport
        {
            public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
            public readonly List<string> Opens = new List<string>();
            public int DropAfter;           // bytes delivered per open before the connection breaks (0: never)
            public int DropOpens;           // the first so many opens break
            public int TruncateOpens;       // the first so many opens end cleanly, early
            public bool AlwaysFail;         // every open fails right away
            public int DelayMs;             // pause per read
            public Dictionary<string, long> FlipAt = new Dictionary<string, long>();      // file name -> index of a byte to damage
            public Action<string, long> OnBytes;                                          // file name, bytes delivered in all by this open

            public Stream Open(string url, long offset, CancellationToken ct)
            {
                string name = url.Substring(url.LastIndexOf('/') + 1);
                lock (Opens) Opens.Add(name + "@" + offset);
                if (AlwaysFail) throw new IOException("refused");
                byte[] data;
                if (!Files.TryGetValue(name, out data)) throw new IOException("404");
                if (offset > data.Length) throw new IOException("416");
                int dropAfter = 0;
                if (DropOpens > 0) { DropOpens--; dropAfter = DropAfter; }
                int limit = data.Length;
                if (TruncateOpens > 0) { TruncateOpens--; limit = (int)Math.Min(data.Length, offset + 250000); }
                return new FakeStream(this, name, data, (int)offset, limit, dropAfter, ct);
            }
        }

        sealed class FakeStream : Stream
        {
            readonly Fake owner; readonly string name; readonly byte[] data; readonly int limit, dropAfter; readonly CancellationToken ct;
            int pos; int delivered;

            public FakeStream(Fake f, string name, byte[] d, int pos, int limit, int dropAfter, CancellationToken ct)
            { owner = f; this.name = name; data = d; this.pos = pos; this.limit = limit; this.dropAfter = dropAfter; this.ct = ct; }

            public override int Read(byte[] b, int o, int c)
            {
                if (owner.DelayMs > 0) Thread.Sleep(owner.DelayMs);
                if (dropAfter > 0 && delivered >= dropAfter) throw new IOException("connection reset");
                int n = Math.Min(Math.Min(c, 16384), limit - pos);
                if (dropAfter > 0) n = Math.Min(n, dropAfter - delivered);
                if (n <= 0) return 0;
                Buffer.BlockCopy(data, pos, b, o, n);
                long flip;
                if (owner.FlipAt.TryGetValue(name, out flip) && flip >= pos && flip < pos + n) b[o + (int)(flip - pos)] ^= 0x5A;
                pos += n; delivered += n;
                if (owner.OnBytes != null) owner.OnBytes(name, pos);
                return n;
            }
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

        // ------------------------------------------------------------------ test data

        sealed class Data
        {
            public byte[] Head, Raw, Gz, ManifestBytes;
            public string Json;
            public UsbPin Pin;
            public string HeadSha, GzSha, RawSha;
        }

        static byte[] Gzip(byte[] raw)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionMode.Compress, true)) gz.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
        }

        static string ManifestJson(Data d)
        {
            return "{\"format\":1,\"base\":\"base-1\",\"minApp\":\"2.6.0\",\"files\":[" +
                   "{\"role\":\"head\",\"name\":\"head.bin\",\"size\":" + d.Head.Length + ",\"sha256\":\"" + d.HeadSha + "\"}," +
                   "{\"role\":\"p1\",\"name\":\"p1.img.gz\",\"size\":" + d.Gz.Length + ",\"sha256\":\"" + d.GzSha + "\",\"rawSize\":" + d.Raw.Length +
                   ",\"rawSha256\":\"" + d.RawSha + "\"}]}";
        }

        static Data MakeData()
        {
            Data d = new Data();
            Random r = new Random(1305);
            d.Head = new byte[(int)HeadSize]; r.NextBytes(d.Head);
            d.Raw = new byte[3 * 1024 * 1024 + 123];
            byte[] rnd = new byte[900000]; r.NextBytes(rnd);
            Buffer.BlockCopy(rnd, 0, d.Raw, 100000, rnd.Length);         // some data that does not pack, the rest is zeros
            d.Gz = Gzip(d.Raw);
            d.HeadSha = Sha256Hex(d.Head); d.GzSha = Sha256Hex(d.Gz); d.RawSha = Sha256Hex(d.Raw);
            d.Json = ManifestJson(d);
            d.ManifestBytes = Encoding.UTF8.GetBytes(d.Json);
            d.Pin = new UsbPin { Tag = "base-1", ManifestSha256 = Sha256Hex(d.ManifestBytes), UrlPrefix = DownloadPrefix, AppVersion = "2.6.0" };
            return d;
        }

        static Fake MakeFake(Data d)
        {
            Fake f = new Fake();
            f.Files[ManifestName] = d.ManifestBytes; f.Files["head.bin"] = d.Head; f.Files["p1.img.gz"] = d.Gz;
            return f;
        }

        static UsbFetchOptions Opts(Data d, Fake f)
        {
            UsbFetchOptions o = new UsbFetchOptions();
            o.Pin = d.Pin; o.Transport = f; o.RetryDelayMs = delegate { return 0; }; o.MaxAttempts = 6;
            return o;
        }

        static string[] UsbDirs(string baseDir)
        {
            string root = UsbTemp.RootOf(baseDir);
            return Directory.Exists(root) ? Directory.GetDirectories(root, "usb-*") : new string[0];
        }

        static string FileSha(string path) { using (FileStream fs = File.OpenRead(path)) using (SHA256 s = SHA256.Create()) return Hex(s.ComputeHash(fs)); }

        // ------------------------------------------------------------------ the self-test

        public static int SelfTest(string dir, Action<string> log)
        {
            tlog = log; failed = null;
            Stopwatch total = Stopwatch.StartNew();
            Directory.CreateDirectory(dir);
            string work = Path.Combine(dir, "w" + DateTime.Now.Ticks);
            Directory.CreateDirectory(work);
            Data d = MakeData();
            try
            {
                TManifest(d);
                TDownload(d, work);
                TCancel(d, work);
                TOffline(d, work);
                TTemp(work);
                TRaw(d, work);
                THttp();
            }
            catch (Exception ex)
            {
                Expect("no unexpected exception: " + ex.GetType().Name + " " + ex.Message + " " + ex.StackTrace, false);
            }
            log("usb-fetch-selftest: " + total.ElapsedMilliseconds + " ms");
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void TManifest(Data d)
        {
            UsbManifest m = null;
            Expect("manifest: good one parses", NoThrow(delegate { m = VerifyManifest(d.ManifestBytes, d.Pin); }) && m != null &&
                   m.Head.Name == "head.bin" && m.P1.Size == d.Gz.Length && m.P1.RawSize == d.Raw.Length && m.P1.RawSha256 == d.RawSha && m.MinApp == "2.6.0");
            Expect("manifest: pinned hash mismatch", Throws(delegate { VerifyManifest(Encoding.UTF8.GetBytes(d.Json + " "), d.Pin); }, "pin", null));
            UsbPin other = new UsbPin { Tag = "base-1", ManifestSha256 = new string('a', 64), AppVersion = "2.6.0" };
            Expect("manifest: a different pinned hash", Throws(delegate { VerifyManifest(d.ManifestBytes, other); }, "pin", null));
            Expect("manifest: the all-zero placeholder pin never matches", Throws(delegate { VerifyManifest(d.ManifestBytes, new UsbPin { Tag = "base-1", ManifestSha256 = DefaultPin.ManifestSha256, AppVersion = "9.9.9" }); }, "pin", null));
            Expect("manifest: empty or huge input", Throws(delegate { VerifyManifest(new byte[0], d.Pin); }, "manifest", "json") &&
                   Throws(delegate { VerifyManifest(new byte[(int)MaxManifestSize + 1], d.Pin); }, "manifest", "json"));

            string head = "\"sha256\":\"" + d.HeadSha + "\"", p1 = "\"size\":" + d.Gz.Length + ",";
            string[][] bad = new string[][]
            {
                new string[] { "not json", "xx", "json" },
                new string[] { "array at the top", "[]", "json" },
                new string[] { "format 2", "\"format\":1", "\"format\":2", "format" },
                new string[] { "format missing", "\"format\":1,", "", "format" },
                new string[] { "format is text", "\"format\":1", "\"format\":\"1\"", "format" },
                new string[] { "other base tag", "\"base\":\"base-1\"", "\"base\":\"base-2\"", "base" },
                new string[] { "minApp missing", "\"minApp\":\"2.6.0\",", "", "minapp" },
                new string[] { "minApp malformed", "\"minApp\":\"2.6.0\"", "\"minApp\":\"x.y\"", "minapp" },
                new string[] { "unknown role", "\"role\":\"p1\"", "\"role\":\"p2\"", "roles" },
                new string[] { "p1 missing (head twice)", "\"role\":\"p1\"", "\"role\":\"head\"", "roles" },
                new string[] { "head missing", "{\"role\":\"head\",\"name\":\"head.bin\",\"size\":" + d.Head.Length + ",\"sha256\":\"" + d.HeadSha + "\"},", "", "roles" },
                new string[] { "p1 missing", ",{\"role\":\"p1\",\"name\":\"p1.img.gz\",\"size\":" + d.Gz.Length + ",\"sha256\":\"" + d.GzSha + "\",\"rawSize\":" + d.Raw.Length + ",\"rawSha256\":\"" + d.RawSha + "\"}", "", "roles" },
                new string[] { "files is not a list", "{\"format\":1,\"base\":\"base-1\",\"minApp\":\"2.6.0\",\"files\":\"x\"}", "roles" },
                new string[] { "head size wrong", "\"size\":" + HeadSize, "\"size\":" + (HeadSize - 1), "size" },
                new string[] { "p1 size zero", p1, "\"size\":0,", "size" },
                new string[] { "p1 size over the cap", p1, "\"size\":" + (MaxP1Size + 1) + ",", "size" },
                new string[] { "p1 size negative", p1, "\"size\":-5,", "size" },
                new string[] { "p1 size is text", p1, "\"size\":\"12\",", "size" },
                new string[] { "p1 size has a fraction", p1, "\"size\":" + d.Gz.Length + ".5,", "size" },
                new string[] { "rawSize missing", ",\"rawSize\":" + d.Raw.Length, "", "size" },
                new string[] { "rawSize too big", "\"rawSize\":" + d.Raw.Length, "\"rawSize\":" + (MaxRawSize + 1), "size" },
                new string[] { "hash not hex", head, "\"sha256\":\"" + new string('z', 64) + "\"", "hash" },
                new string[] { "hash too short", head, "\"sha256\":\"" + d.HeadSha.Substring(1) + "\"", "hash" },
                new string[] { "hash too long", head, "\"sha256\":\"" + d.HeadSha + "0\"", "hash" },
                new string[] { "hash missing", ",\"sha256\":\"" + d.HeadSha + "\"", "", "hash" },
                new string[] { "rawSha256 missing", ",\"rawSha256\":\"" + d.RawSha + "\"", "", "hash" },
                new string[] { "name with parent dir", "\"head.bin\"", "\"..\\\\head.bin\"", "name" },
                new string[] { "name with a slash", "\"head.bin\"", "\"sub/head.bin\"", "name" },
                new string[] { "name with a drive", "\"head.bin\"", "\"C:head.bin\"", "name" },
                new string[] { "name is a device", "\"head.bin\"", "\"con\"", "name" },
                new string[] { "name is a device with extension", "\"head.bin\"", "\"nul.bin\"", "name" },
                new string[] { "name is empty", "\"head.bin\"", "\"\"", "name" },
                new string[] { "name starts with a dot", "\"head.bin\"", "\".head\"", "name" },
                new string[] { "name with dots only", "\"head.bin\"", "\"..\"", "name" },
                new string[] { "both files with one name", "\"p1.img.gz\"", "\"head.bin\"", "name" },
                new string[] { "a file named like the manifest", "\"p1.img.gz\"", "\"usb-manifest.json\"", "name" },
            };
            foreach (string[] c in bad)
            {
                string json, detail = c[c.Length - 1];
                if (c.Length == 3) json = c[1]; else json = d.Json.Replace(c[1], c[2]);
                if (c.Length == 4 && json == d.Json) { Expect("manifest rejected: " + c[0] + " (test case does not change anything)", false); continue; }
                string j = json;
                Expect("manifest rejected: " + c[0], Throws(delegate { ParseManifest(j, d.Pin); }, "manifest", detail));
            }
            UsbPin old = new UsbPin { Tag = "base-1", ManifestSha256 = d.Pin.ManifestSha256, AppVersion = "2.5.1" };
            Expect("manifest: the program is older than minApp", Throws(delegate { VerifyManifest(d.ManifestBytes, old); }, "minapp", null));
            Expect("manifest: unknown extra fields are ignored", NoThrow(delegate { ParseManifest(d.Json.Replace("\"format\":1,", "\"format\":1,\"note\":\"x\","), d.Pin); }));
            Expect("manifest: space needed = sizes + margin", NeededBytes(m) == HeadSize + d.Gz.Length + SpaceMargin);
        }

        static void TDownload(Data d, string work)
        {
            // success, and the folder goes away on Dispose (twice)
            Fake f = MakeFake(d);
            List<long[]> prog = new List<long[]>();
            double maxSpeed = 0;
            UsbFetchOptions o = Opts(d, f);
            o.Progress = delegate(long done, long tot, double sp) { prog.Add(new long[] { done, tot }); if (sp > maxSpeed) maxSpeed = sp; };
            string baseDir = Path.GetFullPath(Path.Combine(work, "ok"));
            UsbImageSet s = Download(o, baseDir);
            Expect("download: files in the temp folder, verified", s.IsTemporary && UsbDirs(baseDir).Length == 1 && FileSha(s.HeadPath) == d.HeadSha &&
                   FileSha(s.P1Path) == d.GzSha && s.Manifest.P1.RawSize == d.Raw.Length &&
                   s.HeadPath.StartsWith(Path.Combine(baseDir, "DiskDuplicator", "usb-"), StringComparison.OrdinalIgnoreCase));
            Expect("download: no .part left, lock file present while in use", Directory.GetFiles(Path.GetDirectoryName(s.P1Path), "*.part").Length == 0 &&
                   File.Exists(Path.Combine(Path.GetDirectoryName(s.P1Path), "lock")));
            bool mono = true; for (int i = 1; i < prog.Count; i++) if (prog[i][0] < prog[i - 1][0]) mono = false;
            Expect("download: progress is monotonic and ends at the total", prog.Count > 0 && mono && prog[prog.Count - 1][0] == HeadSize + d.Gz.Length && prog[prog.Count - 1][1] == HeadSize + d.Gz.Length);
            // T-U19 (F4): the downloaded files are checked again through handles that stay open; nobody can change them meanwhile.
            o.Progress = null;
            Expect("hold: the downloaded files are checked again through the held handles", NoThrow(delegate { Hold(o, s, false); }) && s.Held);
            Expect("hold: a held file cannot be written, renamed or deleted", WriteFails(s.HeadPath) && WriteFails(s.P1Path) &&
                   MoveFails(s.P1Path) && FileSha(s.P1Path) == d.GzSha);
            byte[] rh = ReadHead(s);
            Expect("hold: head.bin is read from its handle", rh != null && Sha256Hex(rh) == d.HeadSha);
            s.Release();
            using (FileStream fs = new FileStream(s.P1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { fs.Position = 10; fs.WriteByte(0x5A); }
            Expect("hold: a file changed after the download is refused (verify), nothing stays open", Throws(delegate { Hold(o, s, false); }, "verify", null) && !s.Held && !WriteFails(s.P1Path));
            s.Dispose(); s.Dispose();
            Expect("cleanup after success: nothing left, Dispose is idempotent", UsbDirs(baseDir).Length == 0);

            // resume across drops
            f = MakeFake(d); f.DropAfter = 300000; f.DropOpens = 100;
            o = Opts(d, f);
            baseDir = Path.Combine(work, "resume");
            List<string> logLines = new List<string>(); o.Log = logLines.Add;
            long lastDone = 0; bool back = false;
            o.Progress = delegate(long done, long tot, double sp) { if (done < lastDone) back = true; lastDone = done; };
            s = Download(o, baseDir);
            List<long> p1Offsets = new List<long>();
            foreach (string op in f.Opens) if (op.StartsWith("p1.img.gz@")) p1Offsets.Add(long.Parse(op.Substring(10)));
            bool rising = p1Offsets.Count >= 3; for (int i = 1; i < p1Offsets.Count; i++) if (p1Offsets[i] <= p1Offsets[i - 1]) rising = false;
            Expect("resume: drops are survived with Range offsets that grow, the result is exact", FileSha(s.P1Path) == d.GzSha && FileSha(s.HeadPath) == d.HeadSha && rising && p1Offsets[0] == 0 && !back);
            Expect("resume: the retries are logged", logLines.Count > 0 && f.Opens.Count >= 7);
            s.Dispose();
            Expect("cleanup after resumed success", UsbDirs(baseDir).Length == 0);

            // a connection that ends cleanly but early
            f = MakeFake(d); f.TruncateOpens = 3; o = Opts(d, f);
            s = Download(o, baseDir);
            Expect("truncated responses are resumed", FileSha(s.P1Path) == d.GzSha && f.Opens.Count > 3);
            s.Dispose();

            // slow responses: progress and speed
            f = MakeFake(d); f.DelayMs = 3; o = Opts(d, f); maxSpeed = 0;
            o.Progress = delegate(long done, long tot, double sp) { if (sp > maxSpeed) maxSpeed = sp; };
            s = Download(o, baseDir);
            Expect("slow transport: a speed is reported", maxSpeed > 0 && FileSha(s.P1Path) == d.GzSha);
            s.Dispose();

            // the network never works: bounded attempts, error, nothing left
            f = MakeFake(d); f.AlwaysFail = true; o = Opts(d, f); o.MaxAttempts = 3;
            baseDir = Path.Combine(work, "dead");
            Expect("no connection: gives up after the attempts, error is localized", Throws(delegate { Download(o, baseDir); }, "net", null) && f.Opens.Count == 3);
            Expect("cleanup after a network error", UsbDirs(baseDir).Length == 0);
            f = MakeFake(d); f.Files.Remove("head.bin"); o = Opts(d, f); o.MaxAttempts = 2;
            Expect("missing remote file is an error", Throws(delegate { Download(o, baseDir); }, "net", null) && UsbDirs(baseDir).Length == 0);

            // corrupted bytes
            f = MakeFake(d); f.FlipAt["p1.img.gz"] = 777777; o = Opts(d, f);
            baseDir = Path.Combine(work, "bad");
            Expect("damaged bytes are detected, error", Throws(delegate { Download(o, baseDir); }, "verify", null));
            Expect("cleanup after a verification error", UsbDirs(baseDir).Length == 0);
            UsbTemp t = UsbTemp.Create(baseDir);
            UsbManifest m = VerifyManifest(d.ManifestBytes, d.Pin);
            Expect("damaged file: it is deleted at once (no final file, no .part)", Throws(delegate { DownloadFiles(o, m, t); }, "verify", null) &&
                   !File.Exists(Path.Combine(t.Dir, "p1.img.gz")) && !File.Exists(Path.Combine(t.Dir, "p1.img.gz.part")) && File.Exists(Path.Combine(t.Dir, "head.bin")));
            t.Dispose();
            f = MakeFake(d); f.Files["head.bin"] = new byte[HeadSize]; o = Opts(d, f);
            Expect("wrong head bytes are detected", Throws(delegate { Download(o, baseDir); }, "verify", null) && UsbDirs(baseDir).Length == 0);
            byte[] longer = new byte[d.Gz.Length + 50]; Buffer.BlockCopy(d.Gz, 0, longer, 0, d.Gz.Length);
            f = MakeFake(d); f.Files["p1.img.gz"] = longer; o = Opts(d, f);
            UsbImageSet s3 = null;
            Expect("a server that sends more than announced: only the announced size is taken", NoThrow(delegate { s3 = Download(o, baseDir); }) && s3 != null && FileSha(s3.P1Path) == d.GzSha);
            if (s3 != null) s3.Dispose();
            f = MakeFake(d); f.Files["p1.img.gz"] = new byte[d.Gz.Length]; o = Opts(d, f);
            Expect("same size, other content is detected", Throws(delegate { Download(o, baseDir); }, "verify", null) && UsbDirs(baseDir).Length == 0);

            // the manifest itself
            f = MakeFake(d); f.Files[ManifestName] = Encoding.UTF8.GetBytes(d.Json.Replace("base-1", "base-9")); o = Opts(d, f);
            Expect("a downloaded manifest with another hash is refused (no file is downloaded)", Throws(delegate { Download(o, baseDir); }, "pin", null) &&
                   !f.Opens.Exists(delegate(string x) { return x.StartsWith("head"); }));

            // free space
            f = MakeFake(d); o = Opts(d, f); o.FreeSpace = delegate { return 1000; };
            baseDir = Path.Combine(work, "space");
            long need = 0, free = 0;
            try { Download(o, baseDir); }
            catch (UsbFetchException ex) { need = ex.Need; free = ex.Free; Expect("space: error code", ex.Code == "space"); }
            Expect("space: the error tells how much is needed, nothing is created", need == HeadSize + d.Gz.Length + SpaceMargin && free == 1000 && UsbDirs(baseDir).Length == 0);
            string other = Path.Combine(work, "other");
            o.FreeSpace = delegate(string p) { return p.StartsWith(Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase) ? long.MaxValue : 5; };
            s = Download(o, other);
            Expect("space: another folder can be given, same rules there", s.HeadPath.StartsWith(Path.Combine(Path.GetFullPath(other), "DiskDuplicator", "usb-"), StringComparison.OrdinalIgnoreCase) && FileSha(s.P1Path) == d.GzSha);
            s.Dispose();
            Expect("space: real free space of the volume is readable", FreeBytes(work) > 0);
        }

        static void TCancel(Data d, string work)
        {
            string baseDir = Path.Combine(work, "cancel");
            Fake f = MakeFake(d);
            CancellationTokenSource cts = new CancellationTokenSource();
            f.OnBytes = delegate(string name, long n) { if (name == "p1.img.gz" && n > 200000) cts.Cancel(); };
            UsbFetchOptions o = Opts(d, f); o.Cancel = cts.Token;
            Expect("cancel during the download: cancelled", ThrowsCancel(delegate { Download(o, baseDir); }));
            Expect("cleanup after cancel: no folder, no files", UsbDirs(baseDir).Length == 0);

            // cancelled while waiting before a retry
            f = MakeFake(d); f.DropAfter = 50000; f.DropOpens = 100;
            cts = new CancellationTokenSource();
            o = Opts(d, f); o.Cancel = cts.Token; o.RetryDelayMs = delegate { return 60000; };
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(300); cts.Cancel(); });
            Stopwatch sw = Stopwatch.StartNew();
            Expect("cancel in the pause before a retry: returns at once", ThrowsCancel(delegate { Download(o, baseDir); }) && sw.ElapsedMilliseconds < 10000);
            Expect("cleanup after cancel in a pause", UsbDirs(baseDir).Length == 0);

            // cancel before anything
            cts = new CancellationTokenSource(); cts.Cancel();
            o = Opts(d, MakeFake(d)); o.Cancel = cts.Token;
            Expect("already cancelled: nothing is created", ThrowsCancel(delegate { Download(o, baseDir); }) && UsbDirs(baseDir).Length == 0);
        }

        static void TOffline(Data d, string work)
        {
            string folder = Path.Combine(work, "offline");
            Directory.CreateDirectory(folder);
            string mp = Path.Combine(folder, ManifestName), hp = Path.Combine(folder, "head.bin"), pp = Path.Combine(folder, "p1.img.gz");
            File.WriteAllBytes(mp, d.ManifestBytes); File.WriteAllBytes(hp, d.Head); File.WriteAllBytes(pp, d.Gz);
            File.SetAttributes(pp, FileAttributes.ReadOnly);
            DateTime stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            foreach (string p in new string[] { mp, hp }) File.SetLastWriteTimeUtc(p, stamp);
            File.SetAttributes(pp, FileAttributes.Normal); File.SetLastWriteTimeUtc(pp, stamp); File.SetAttributes(pp, FileAttributes.ReadOnly);

            UsbFetchOptions o = new UsbFetchOptions();
            o.Pin = d.Pin; o.Transport = new Fake();         // an empty transport: any download attempt fails
            long done = 0;
            o.Progress = delegate(long dn, long tot, double sp) { done = dn; };
            UsbImageSet s = OpenOffline(o, folder);
            Expect("offline folder: used in place, verified, progress reaches the total", !s.IsTemporary && s.HeadPath == hp && s.P1Path == pp && done == HeadSize + d.Gz.Length);
            Expect("offline: the checked files stay held (deny write) until the set is disposed", s.Held && WriteFails(hp) && MoveFails(hp));
            MemoryStream rawOut = new MemoryStream();
            using (RawStream rs = OpenRaw(s))
            {
                byte[] buf = new byte[65536]; int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) rawOut.Write(buf, 0, n);
                Expect("offline: p1 is unpacked from the held handle and verified", rs.Verified && Sha256Hex(rawOut.ToArray()) == d.RawSha);
            }
            Expect("offline: reading p1 leaves the handle open", s.Held && MoveFails(pp));
            s.Dispose(); s.Dispose();
            Expect("offline: released after dispose", !s.Held);
            Expect("offline: the user's files are untouched after use", File.Exists(mp) && FileSha(hp) == d.HeadSha && FileSha(pp) == d.GzSha && FileSha(mp) == Sha256Hex(d.ManifestBytes) &&
                   File.GetLastWriteTimeUtc(hp) == stamp && File.GetLastWriteTimeUtc(pp) == stamp && File.GetLastWriteTimeUtc(mp) == stamp &&
                   (File.GetAttributes(pp) & FileAttributes.ReadOnly) != 0 && Directory.GetFiles(folder).Length == 3);
            s = OpenOffline(o, mp, hp, pp);
            Expect("offline: single files can be given", s.P1Path == pp && s.HeadPath == hp);
            s.Dispose();
            Expect("offline: files still there after the second use", File.Exists(hp) && File.Exists(pp) && File.Exists(mp));

            string folder2 = Path.Combine(work, "offline2");
            Directory.CreateDirectory(folder2);
            File.WriteAllBytes(Path.Combine(folder2, ManifestName), d.ManifestBytes);
            Expect("offline: missing files", Throws(delegate { OpenOffline(o, folder2); }, "offline.missing", null));
            Expect("offline: nothing found", Throws(delegate { OpenOffline(o, Path.Combine(work, "nope")); }, "offline.missing", null));
            File.WriteAllBytes(Path.Combine(folder2, "head.bin"), d.Head);
            byte[] bad = (byte[])d.Gz.Clone(); bad[bad.Length / 2] ^= 1;
            File.WriteAllBytes(Path.Combine(folder2, "p1.img.gz"), bad);
            Expect("offline: damaged file is refused and left alone", Throws(delegate { OpenOffline(o, folder2); }, "offline.verify", null) && File.Exists(Path.Combine(folder2, "p1.img.gz")));
            File.WriteAllBytes(Path.Combine(folder2, "p1.img.gz"), new byte[d.Gz.Length + 1]);
            Expect("offline: wrong size is refused", Throws(delegate { OpenOffline(o, folder2); }, "offline.verify", null));
            File.WriteAllBytes(Path.Combine(folder2, ManifestName), Encoding.UTF8.GetBytes(d.Json.Replace("base-1", "base-2")));
            Expect("offline: a manifest that is not the pinned one is refused", Throws(delegate { OpenOffline(o, folder2); }, "pin", null));
            File.SetAttributes(pp, FileAttributes.Normal);
        }

        static void MakeJunction(string link, string target)
        {
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"");
            psi.CreateNoWindow = true; psi.UseShellExecute = false; psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        }

        static void TTemp(string work)
        {
            Expect("temp: the default place is %TEMP%\\DiskDuplicator", UsbTemp.RootOf(null) == Path.Combine(Path.GetFullPath(Path.GetTempPath()), "DiskDuplicator"));
            string baseDir = Path.Combine(work, "tmp");
            string root = UsbTemp.RootOf(baseDir);
            UsbTemp live = UsbTemp.Create(baseDir);
            File.WriteAllText(Path.Combine(live.Dir, "keep.txt"), "x");
            Expect("temp: folder usb-<id> with an open lock file", Path.GetFileName(live.Dir).StartsWith("usb-") && Path.GetDirectoryName(live.Dir) == root && File.Exists(Path.Combine(live.Dir, "lock")));
            Expect("temp: lock cannot be opened by another handle", LockHeld(live));

            // T-U19: the folder has an explicit, protected DACL: Administrators, SYSTEM, the current user; nothing inherited.
            DirectorySecurity ds = Directory.GetAccessControl(live.Dir);
            SecurityIdentifier me = WindowsIdentity.GetCurrent().User;
            List<string> sids = new List<string>();
            bool inherited = false, full = true;
            foreach (FileSystemAccessRule r in ds.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.IsInherited) inherited = true;
                if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl) full = false;
                if (!sids.Contains(r.IdentityReference.Value)) sids.Add(r.IdentityReference.Value);
            }
            sids.Sort();
            List<string> want = new List<string> { "S-1-5-32-544", "S-1-5-18", me.Value };
            want.Sort();
            Expect("temp: the folder has a protected DACL: Administrators, SYSTEM and the current user, full control, nothing inherited",
                   ds.AreAccessRulesProtected && !inherited && full && string.Join(",", sids.ToArray()) == string.Join(",", want.ToArray()));
            Expect("temp: the owner check allows the current user, Administrators and SYSTEM only",
                   UsbTemp.OwnerAllowed(me) && UsbTemp.OwnerAllowed(new SecurityIdentifier("S-1-5-32-544")) && UsbTemp.OwnerAllowed(new SecurityIdentifier("S-1-5-18")) &&
                   !UsbTemp.OwnerAllowed(new SecurityIdentifier("S-1-5-32-545")) && !UsbTemp.OwnerAllowed(new SecurityIdentifier("S-1-1-0")) &&
                   !UsbTemp.OwnerAllowed(new SecurityIdentifier("S-1-5-21-1-2-3-1001")) && !UsbTemp.OwnerAllowed(null));

            // stale folders
            string outside = Path.Combine(work, "outside"); Directory.CreateDirectory(outside);
            string precious = Path.Combine(outside, "precious.txt"); File.WriteAllText(precious, "do not delete");
            string stale1 = Path.Combine(root, "usb-0stale1");              // files, a read-only file, a junction to the outside folder (present before the walk)
            Directory.CreateDirectory(stale1);
            File.WriteAllText(Path.Combine(stale1, "lock"), "");
            File.WriteAllText(Path.Combine(stale1, "x.bin"), "x");
            File.WriteAllText(Path.Combine(stale1, "ro.bin"), "x"); File.SetAttributes(Path.Combine(stale1, "ro.bin"), FileAttributes.ReadOnly);
            MakeJunction(Path.Combine(stale1, "link"), outside);
            bool junction = Directory.Exists(Path.Combine(stale1, "link")) && (File.GetAttributes(Path.Combine(stale1, "link")) & FileAttributes.ReparsePoint) != 0;
            Expect("temp: a junction for the test could be made", junction);
            Directory.CreateDirectory(Path.Combine(stale1, "empty"));                                    // an empty subfolder: removed
            string stale2 = Path.Combine(root, "usb-0stale2"); Directory.CreateDirectory(stale2);        // no lock file, old
            Directory.SetLastWriteTimeUtc(stale2, DateTime.UtcNow.AddHours(-2));
            string young = Path.Combine(root, "usb-0young"); Directory.CreateDirectory(young);          // no lock file, just made: maybe being created now
            string foreign = Path.Combine(root, "keep-me"); Directory.CreateDirectory(foreign); File.WriteAllText(Path.Combine(foreign, "f.txt"), "x");
            string notUsb = Path.Combine(root, "usbx"); Directory.CreateDirectory(notUsb);
            string linkDir = Path.Combine(root, "usb-0link");                                            // a junction in the place of a usb folder
            MakeJunction(linkDir, outside);
            string planted = Path.Combine(root, "usb-0planted");                                         // a subfolder with files planted in it
            Directory.CreateDirectory(Path.Combine(planted, "sub"));
            File.WriteAllText(Path.Combine(planted, "lock"), "");
            File.WriteAllText(Path.Combine(planted, "a.bin"), "a");
            File.WriteAllText(Path.Combine(planted, "sub", "inner.txt"), "planted");
            string swapped = Path.Combine(root, "usb-0swapped");                                         // a subfolder swapped for a junction during the walk
            Directory.CreateDirectory(Path.Combine(swapped, "s"));
            File.WriteAllText(Path.Combine(swapped, "lock"), "");
            File.WriteAllText(Path.Combine(swapped, "b.bin"), "b");
            string other = Path.Combine(root, "usb-0other");                                             // owned by another account (simulated)
            Directory.CreateDirectory(other); File.WriteAllText(Path.Combine(other, "lock"), ""); File.WriteAllText(Path.Combine(other, "o.bin"), "o");
            UsbTemp second = UsbTemp.Create(baseDir);                                                    // another live folder
            bool swappedOnce = false;
            UsbTemp.TestBeforeOpen = delegate(string path)
            {
                if (swappedOnce || !string.Equals(path, Path.Combine(swapped, "s"), StringComparison.OrdinalIgnoreCase)) return;
                swappedOnce = true;
                Directory.Delete(path, false);          // enumerated as a folder, now a junction to the outside folder
                MakeJunction(path, outside);
            };
            UsbTemp.TestOwnerOf = delegate(string d)
            {
                if (string.Equals(Path.GetFileName(d), "usb-0other", StringComparison.OrdinalIgnoreCase)) return new SecurityIdentifier("S-1-5-21-1-2-3-1001");
                return (SecurityIdentifier)Directory.GetAccessControl(d, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            };
            List<string> removedLog = new List<string>();
            int removed;
            try { removed = UsbTemp.CleanupStale(baseDir, removedLog.Add); }
            finally { UsbTemp.TestBeforeOpen = null; UsbTemp.TestOwnerOf = null; }
            Expect("stale cleanup: removes the abandoned folders (junction inside, read-only file, empty subfolder, junction in place, a junction swapped in)",
                   removed == 4 && !Directory.Exists(stale1) && !Directory.Exists(stale2) && !Directory.Exists(linkDir) && !Directory.Exists(swapped) && swappedOnce);
            Expect("stale cleanup: the target of the junctions is not touched (present before the walk, and swapped in between enumeration and delete)",
                   File.Exists(precious) && File.ReadAllText(precious) == "do not delete" && Directory.GetFileSystemEntries(outside).Length == 1);
            Expect("stale cleanup: a planted subfolder with files is not entered: its files stay, the folder is left and logged",
                   Directory.Exists(planted) && File.Exists(Path.Combine(planted, "sub", "inner.txt")) && !File.Exists(Path.Combine(planted, "a.bin")) &&
                   removedLog.Exists(delegate(string x) { return x.Contains("usb-0planted") && x.Contains("sub"); }));
            Expect("stale cleanup: a folder owned by another account is left alone and logged", Directory.Exists(other) && File.Exists(Path.Combine(other, "o.bin")) &&
                   removedLog.Exists(delegate(string x) { return x.Contains("usb-0other"); }));
            Expect("stale cleanup: spares folders that are locked, young, or not usb-*", Directory.Exists(live.Dir) && File.Exists(Path.Combine(live.Dir, "keep.txt")) && Directory.Exists(second.Dir) &&
                   Directory.Exists(young) && Directory.Exists(foreign) && Directory.Exists(notUsb));
            Directory.Delete(planted, true); Directory.Delete(other, true);

            // refusal to delete outside the root
            string victim = Path.Combine(work, "victim"); Directory.CreateDirectory(Path.Combine(victim, "usb-1")); File.WriteAllText(Path.Combine(victim, "usb-1", "f"), "x");
            Directory.CreateDirectory(Path.Combine(live.Dir, "sub"));
            Expect("refuse: a folder outside the root", Throws(delegate { UsbTemp.RemoveFolder(root, outside); }, "unsafe", null) && File.Exists(precious));
            Expect("refuse: the root itself", Throws(delegate { UsbTemp.RemoveFolder(root, root); }, "unsafe", null) && Directory.Exists(live.Dir));
            Expect("refuse: a subfolder of a usb folder", Throws(delegate { UsbTemp.RemoveFolder(root, Path.Combine(live.Dir, "sub")); }, "unsafe", null) && Directory.Exists(Path.Combine(live.Dir, "sub")));
            Expect("refuse: a name that is not usb-*", Throws(delegate { UsbTemp.RemoveFolder(root, notUsb); }, "unsafe", null) && Directory.Exists(notUsb));
            Expect("refuse: .. escaping the root", Throws(delegate { UsbTemp.RemoveFolder(root, Path.Combine(live.Dir, "..", "..", "..", "outside")); }, "unsafe", null) && File.Exists(precious));
            Expect("refuse: a root that is not named DiskDuplicator", Throws(delegate { UsbTemp.RemoveFolder(victim, Path.Combine(victim, "usb-1")); }, "unsafe", null) && File.Exists(Path.Combine(victim, "usb-1", "f")));
            Expect("refuse: a parent of the root", Throws(delegate { UsbTemp.RemoveFolder(root, baseDir); }, "unsafe", null) && Directory.Exists(root));
            string linkedBase = Path.Combine(work, "linkedbase");
            Directory.CreateDirectory(linkedBase);
            string realTarget = Path.Combine(work, "realroot"); Directory.CreateDirectory(Path.Combine(realTarget, "usb-0zz")); File.WriteAllText(Path.Combine(realTarget, "usb-0zz", "f"), "x");
            MakeJunction(Path.Combine(linkedBase, "DiskDuplicator"), realTarget);
            Expect("refuse: DiskDuplicator itself is a junction: nothing is cleaned or created through it",
                   UsbTemp.CleanupStale(linkedBase, null) == 0 && File.Exists(Path.Combine(realTarget, "usb-0zz", "f")) && Throws(delegate { UsbTemp.Create(linkedBase); }, "unsafe", null));
            Directory.Delete(Path.Combine(linkedBase, "DiskDuplicator"), false);

            // error path: removal on dispose with the files of a run (read-only, .part)
            File.WriteAllText(Path.Combine(second.Dir, "p1.img.gz.part"), "z"); File.WriteAllText(Path.Combine(second.Dir, "head.bin"), "h");
            File.SetAttributes(Path.Combine(second.Dir, "head.bin"), FileAttributes.ReadOnly);
            string sd = second.Dir;
            second.Dispose(); second.Dispose();
            Expect("dispose: removes the folder with its content, twice is fine", !Directory.Exists(sd));
            live.Dispose();
            Expect("dispose: the last folder is gone, other things in the root stay", !Directory.Exists(live.Dir) && Directory.Exists(foreign) && Directory.Exists(young));
            UsbTemp crashed = UsbTemp.Create(baseDir);
            string cd = crashed.Dir;
            File.WriteAllText(Path.Combine(cd, "p1.img.gz.part"), "half");
            Expect("a folder held by this run is not cleaned", UsbTemp.CleanupStale(baseDir, null) == 0 && Directory.Exists(cd));
            crashed.Dispose();
            Expect("after dispose it is gone", !Directory.Exists(cd));
        }

        static bool WriteFails(string path)
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { } return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static bool MoveFails(string path)
        {
            try { File.Move(path, path + ".moved"); }
            catch (IOException) { return true; }
            File.Move(path + ".moved", path);
            return false;
        }

        static bool LockHeld(UsbTemp t)
        {
            try { using (new FileStream(Path.Combine(t.Dir, "lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { } return false; }
            catch (IOException) { return true; }
        }

        static void TRaw(Data d, string work)
        {
            string p = Path.Combine(work, "raw.gz");
            File.WriteAllBytes(p, d.Gz);
            UsbFile good = new UsbFile { Name = "p1.img.gz", Size = d.Gz.Length, RawSize = d.Raw.Length, RawSha256 = d.RawSha };
            MemoryStream outMs = new MemoryStream();
            bool ok;
            using (RawStream rs = OpenRaw(p, good))
            {
                byte[] buf = new byte[100000]; int n;
                Expect("raw: not verified before the end", !rs.Verified);
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) outMs.Write(buf, 0, n);
                ok = rs.Verified && rs.Read(buf, 0, 10) == 0;
            }
            Expect("raw: the unpacked stream is exact, hash and size checked at the end", ok && FileShaBytes(outMs.ToArray()) == d.RawSha && outMs.Length == d.Raw.Length);
            UsbFile badSha = new UsbFile { RawSize = d.Raw.Length, RawSha256 = new string('0', 64) };
            UsbFile bigger = new UsbFile { RawSize = d.Raw.Length + 1, RawSha256 = d.RawSha };
            UsbFile smaller = new UsbFile { RawSize = d.Raw.Length - 1, RawSha256 = d.RawSha };
            Expect("raw: wrong raw hash", Throws(delegate { Drain(p, badSha); }, "raw", null));
            Expect("raw: raw size larger than announced is found at the end", Throws(delegate { Drain(p, bigger); }, "raw", null));
            Expect("raw: raw size smaller than announced is found while reading", Throws(delegate { Drain(p, smaller); }, "raw", null));
            string cut = Path.Combine(work, "cut.gz");
            byte[] half = new byte[d.Gz.Length / 2]; Buffer.BlockCopy(d.Gz, 0, half, 0, half.Length);
            File.WriteAllBytes(cut, half);
            Expect("raw: a cut-off archive is an error, not a short image", Throws(delegate { Drain(cut, good); }, "raw", null));
            string junk = Path.Combine(work, "junk.gz");
            File.WriteAllBytes(junk, new byte[5000]);
            Expect("raw: not gzip at all", Throws(delegate { Drain(junk, good); }, "raw", null));
        }

        static string FileShaBytes(byte[] b) { return Sha256Hex(b); }

        static void Drain(string path, UsbFile f)
        {
            using (RawStream rs = OpenRaw(path, f))
            {
                byte[] buf = new byte[65536];
                while (rs.Read(buf, 0, buf.Length) > 0) { }
            }
        }

        static void THttp()
        {
            UsbHttpTransport t = new UsbHttpTransport();
            string[] bad = new string[] { "http://github.com/WebToStep/disk-duplicator/releases/download/base-1/x", "https://example.com/x",
                "https://github.com/WebToStep/disk-duplicator/releases/download/../../x", "https://github.com.evil.example/WebToStep/disk-duplicator/releases/download/a",
                "https://github.com/WebToStep/disk-duplicator/releases/download/base-1/x?y=1", "file:///c:/x", null };
            bool all = true;
            foreach (string u in bad) { string uu = u; if (!Throws(delegate { t.Open(uu, 0, CancellationToken.None); }, "url", null)) all = false; }
            Expect("http transport: only the project's release downloads are accepted (checked before any request)", all);
            UsbPin pin = DefaultPin;
            Expect("pinned values are placeholders with a valid shape", pin.Tag == "base-1" && pin.ManifestSha256.Length == 64 && UrlAllowed(pin.ManifestUrl) && UrlAllowed(pin.FileUrl("p1.img.gz")));
        }

        // ------------------------------------------------------------------ the benchmark

        /// <summary>
        /// Unpacking speed of GZipStream on this machine: a 2 GiB stream of zeros with a few data blocks is packed into dir, then read back
        /// through RawStream (with the SHA-256 of the raw bytes). Prints the speeds.
        /// </summary>
        public static int Bench(string dir, Action<string> log)
        {
            Directory.CreateDirectory(dir);
            string gzPath = Path.Combine(dir, "bench.img.gz");
            const long raw = 2147483648L;
            byte[] block = new byte[1 << 20];
            Random r = new Random(7);
            string rawSha;
            Stopwatch sw = Stopwatch.StartNew();
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(gzPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Compress))
            {
                for (long done = 0; done < raw; done += block.Length)
                {
                    Array.Clear(block, 0, block.Length);
                    long idx = done / block.Length;
                    if (idx % 64 == 0) { byte[] some = new byte[4096]; r.NextBytes(some); Buffer.BlockCopy(some, 0, block, 1000, some.Length); }
                    gz.Write(block, 0, block.Length);
                    sha.TransformBlock(block, 0, block.Length, null, 0);
                }
                sha.TransformFinalBlock(block, 0, 0);
                rawSha = Hex(sha.Hash);
            }
            long gzSize = new FileInfo(gzPath).Length;
            log("packed 2 GiB into " + gzSize + " bytes in " + sw.ElapsedMilliseconds + " ms");
            UsbFile f = new UsbFile { Name = "bench", Size = gzSize, RawSize = raw, RawSha256 = rawSha };
            sw.Restart();
            long total = 0;
            bool verified;
            using (RawStream rs = OpenRaw(gzPath, f))
            {
                byte[] buf = new byte[1 << 20]; int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) total += n;
                verified = rs.Verified;
            }
            double sec = sw.ElapsedMilliseconds / 1000.0;
            log("unpacked " + total + " bytes through RawStream (GZipStream + SHA-256 of the raw bytes) in " + sw.ElapsedMilliseconds + " ms = " +
                (total / 1048576.0 / sec).ToString("F0") + " MiB/s, verified=" + verified);
            sw.Restart();
            total = 0;
            using (GZipStream g = new GZipStream(File.OpenRead(gzPath), CompressionMode.Decompress))
            {
                byte[] buf = new byte[1 << 20]; int n;
                while ((n = g.Read(buf, 0, buf.Length)) > 0) total += n;
            }
            sec = sw.ElapsedMilliseconds / 1000.0;
            log("unpacked " + total + " bytes through GZipStream alone in " + sw.ElapsedMilliseconds + " ms = " + (total / 1048576.0 / sec).ToString("F0") + " MiB/s");
            File.Delete(gzPath);
            log(verified && total == raw ? "bench OK" : "bench FAILED");
            return verified && total == raw ? 0 : 1;
        }
    }
}
#endif
