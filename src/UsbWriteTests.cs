#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only (T-U14): a stick that is a sparse file. Every operation is recorded in Ops (in order). The partition locks and
    /// the properties update are only recorded; FormatP2 records itself and empties the folder that stands for p2 (what a format does
    /// to the files); the "p2 root" is that folder. Nothing is ever written into the p2 region of the file.
    /// </summary>
    internal sealed class UsbFileDevice : IUsbDevice
    {
        public sealed class Op
        {
            public string Kind;
            public long Offset, Length;
            public bool NonZero;
            public override string ToString() { return Kind + " " + Offset + "+" + Length + (NonZero ? " data" : ""); }
        }

        public readonly List<Op> Ops = new List<Op>();
        public readonly string FilePath, P2Dir;
        public DiskIdentity Expected, Actual;
        /// <summary>An all-zero write to 1 MiB blocks that were never written is skipped (the sparse file reads zeros there anyway).</summary>
        public bool SkipZero = true;
        /// <summary>Called with each operation before it runs (the tests cancel or change things here).</summary>
        public Action<Op> OnOp;
        /// <summary>The file system the "p2 root" reports (a real stick made by this program: exFAT).</summary>
        public string P2FileSystem = "exFAT";
        FileStream fs;
        readonly long length;
        readonly HashSet<long> used = new HashSet<long>();
        readonly bool reopened;

        public Action<string> Log { get; set; }
        public string Title { get { return "test stick"; } }
        public long Length { get { return length; } }
        public int SectorSize { get { return 512; } }

        UsbFileDevice(string path, string p2Dir, DiskIdentity id, FileStream fs, bool reopened)
        {
            FilePath = path; P2Dir = p2Dir; Expected = id; Actual = id; this.fs = fs; length = fs.Length; this.reopened = reopened;
        }

        /// <summary>A new sparse file of the given length.</summary>
        public static UsbFileDevice Create(string path, long length, string p2Dir, DiskIdentity id)
        {
            FileStream f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4096);
            if (!Native.Ioctl(f.SafeFileHandle, Native.FSCTL_SET_SPARSE)) { f.Dispose(); throw new IOException("FSCTL_SET_SPARSE failed"); }
            f.SetLength(length);
            return new UsbFileDevice(path, p2Dir, id, f, false);
        }

        /// <summary>The file of an earlier device, as it is (every block counts as written).</summary>
        public static UsbFileDevice Reopen(string path, string p2Dir, DiskIdentity id)
        {
            return new UsbFileDevice(path, p2Dir, id, new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096), true);
        }

        Op Record(string kind, long offset, long len, bool nonZero)
        {
            Op o = new Op();
            o.Kind = kind; o.Offset = offset; o.Length = len; o.NonZero = nonZero;
            lock (Ops) Ops.Add(o);
            if (OnOp != null) OnOp(o);
            return o;
        }

        public void CheckIdentity()
        {
            Record("identity", 0, 0, false);
            if (!DiskIdentity.Matches(Expected, Actual))
            {
                DiskInfo now = new DiskInfo();
                now.Number = 99; now.Size = Actual.Size; now.Model = Actual.Model; now.Serial = Actual.Serial; now.Bus = Actual.Bus;
                throw UsbWriter.IdentityError(99, now);
            }
        }

        public void ReadAt(long offset, byte[] buf, int bufOffset, int count)
        {
            if (offset < 0 || offset + count > length) throw new IOException("read beyond the end");
            Record("read", offset, count, false);
            fs.Position = offset;
            int got = 0;
            while (got < count)
            {
                int n = fs.Read(buf, bufOffset + got, count - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
            if (offset < 0 || offset + count > length || offset % 512 != 0 || count % 512 != 0) throw new IOException("unaligned or out-of-range write");
            bool nz = false;
            for (int i = 0; i < count; i++) if (buf[bufOffset + i] != 0) { nz = true; break; }
            Record("write", offset, count, nz);
            long first = offset >> 20, last = (offset + count - 1) >> 20;
            if (!nz && SkipZero && !reopened)
            {
                bool any = false;
                for (long b = first; b <= last; b++) if (used.Contains(b)) { any = true; break; }
                if (!any) return;
            }
            fs.Position = offset;
            fs.Write(buf, bufOffset, count);
            for (long b = first; b <= last; b++) used.Add(b);
        }

        public void Flush() { Record("flush", 0, 0, false); fs.Flush(true); }
        /// <summary>T-U33: how many of the volumes LockDismount finds are dismounted without a lock (in use).</summary>
        public int LockFails;
        public int LockDismount(long offset, long len, out int notLocked) { Record("lock", offset, len, false); notLocked = LockFails; return 1; }
        public bool HoldVolume(long offset, long len, int waitMs, CancellationToken cancel) { Record("hold", offset, len, false); return true; }
        public void ReleaseLocks() { Record("release", 0, 0, false); }
        public void UpdateProperties() { Record("props", 0, 0, false); }

        public void FormatP2(long offset, long len, string label, CancellationToken cancel)
        {
            Record("format", offset, len, false);
            if (Directory.Exists(P2Dir)) Directory.Delete(P2Dir, true);
            Directory.CreateDirectory(P2Dir);
        }

        public UsbP2Root OpenP2Root(long offset, long len, CancellationToken cancel)
        {
            Record("p2root", offset, len, false);
            if (!Directory.Exists(P2Dir)) throw new UsbWriteException("nop2", L.T("usb.write.err.nop2"));
            // T-U19: as on a real stick, the root is a volume path (\\?\Volume{guid}\...), so the job uses it through UsbFs only.
            return new UsbP2Root(UsbWriteTests.VolumePath(P2Dir), P2FileSystem);
        }

        public void Dispose()
        {
            if (fs != null) { fs.Dispose(); fs = null; }
        }
    }

    /// <summary>Test builds only (T-U14): the self-test and the benchmark of UsbWriter and UsbJob. No administrator rights, no disks.</summary>
    internal static class UsbWriteTests
    {
        const long G = 1L << 30, M = 1L << 20;
        const long StickBytes = 8 * G;                  // 16,777,216 sectors: p2 = 12,580,864 sectors (FINDINGS Q4 example)
        const long SmallP1 = 8 * M;

        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok) { Expect(name, ok, null); }

        static void Expect(string name, bool ok, string detail)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok)
            {
                if (!string.IsNullOrEmpty(detail)) log("      " + detail);
                if (failed == null) failed = "selftest FAILED: " + name;
            }
        }

        // ------------------------------------------------------------------ test images

        sealed class Image
        {
            public string Dir, RawSha, Tag;
            public byte[] Head;
            public UsbPin Pin;
            public long RawSize;
        }

        /// <summary>
        /// One 1 MiB block of a raw image made from a seed: zeros, with 4 KiB of random bytes in every dataEvery-th block (and always in
        /// block 0, where a real p1 has its boot sector).
        /// </summary>
        static void Block(long index, byte[] buf, int seed, int dataEvery)
        {
            Array.Clear(buf, 0, buf.Length);
            if (index == 0 || index % dataEvery == 0)
            {
                byte[] some = new byte[4096];
                new Random(seed * 7919 + (int)index).NextBytes(some);
                Buffer.BlockCopy(some, 0, buf, (int)(index * 1000 % 900000), some.Length);
            }
        }

        /// <summary>Writes head.bin, p1.img.gz (the raw image packed on the fly) and usb-manifest.json into dir; the pin matches.</summary>
        static Image MakeImage(string dir, byte[] head, long rawSize, int seed, int dataEvery, string tag)
        {
            return MakeImage(dir, head, rawSize, seed, dataEvery, tag, false);
        }

        /// <summary>badRaw: the manifest names a wrong rawSha256 (the packed file itself matches it): the unpacked p1 fails its check at its end.</summary>
        static Image MakeImage(string dir, byte[] head, long rawSize, int seed, int dataEvery, string tag, bool badRaw)
        {
            Directory.CreateDirectory(dir);
            Image im = new Image();
            im.Dir = dir; im.Head = head; im.RawSize = rawSize; im.Tag = tag;
            File.WriteAllBytes(Path.Combine(dir, "head.bin"), head);
            string gz = Path.Combine(dir, "p1.img.gz");
            byte[] buf = new byte[M];
            using (HashAlgorithm sha = UsbWriter.NewSha256())
            {
                using (FileStream fs = new FileStream(gz, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                using (GZipStream z = new GZipStream(fs, CompressionMode.Compress))
                {
                    for (long i = 0; i * M < rawSize; i++)
                    {
                        Block(i, buf, seed, dataEvery);
                        z.Write(buf, 0, buf.Length);
                        sha.TransformBlock(buf, 0, buf.Length, null, 0);
                    }
                }
                sha.TransformFinalBlock(buf, 0, 0);
                im.RawSha = UsbFetch.Hex(sha.Hash);
            }
            string json = "{\"format\":1,\"base\":\"" + tag + "\",\"minApp\":\"2.6.0\",\"files\":[" +
                          "{\"role\":\"head\",\"name\":\"head.bin\",\"size\":" + head.Length + ",\"sha256\":\"" + UsbFetch.Sha256Hex(head) + "\"}," +
                          "{\"role\":\"p1\",\"name\":\"p1.img.gz\",\"size\":" + new FileInfo(gz).Length + ",\"sha256\":\"" + FileSha(gz) + "\",\"rawSize\":" + rawSize +
                          ",\"rawSha256\":\"" + (badRaw ? new string('0', 64) : im.RawSha) + "\"}]}";
            byte[] mb = Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(Path.Combine(dir, UsbFetch.ManifestName), mb);
            im.Pin = new UsbPin { Tag = tag, ManifestSha256 = UsbFetch.Sha256Hex(mb), UrlPrefix = UsbFetch.DownloadPrefix, AppVersion = "9.9.9" };
            return im;
        }

        static string FileSha(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (HashAlgorithm s = UsbWriter.NewSha256()) return UsbFetch.Hex(s.ComputeHash(fs));
        }

        /// <summary>SHA-256 of [offset, offset + len) of a file.</summary>
        static string RangeSha(string path, long offset, long len)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
            using (HashAlgorithm s = UsbWriter.NewSha256())
            {
                byte[] buf = new byte[M];
                fs.Position = offset;
                while (len > 0)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, len));
                    if (n <= 0) throw new EndOfStreamException();
                    s.TransformBlock(buf, 0, n, null, 0);
                    len -= n;
                }
                s.TransformFinalBlock(buf, 0, 0);
                return UsbFetch.Hex(s.Hash);
            }
        }

        static byte[] ReadFile(string path, long offset, int len)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] b = new byte[len];
                fs.Position = offset;
                int got = 0;
                while (got < len) { int n = fs.Read(b, got, len - got); if (n <= 0) throw new EndOfStreamException(); got += n; }
                return b;
            }
        }

        static void WriteFileAt(string path, long offset, byte[] data)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.Position = offset;
                fs.Write(data, 0, data.Length);
            }
        }

        static void FlipFileByte(string path, long at)
        {
            byte[] b = ReadFile(path, at, 1);
            b[0] ^= 0x5A;
            WriteFileAt(path, at, b);
        }

        static bool Same(byte[] a, int ao, byte[] b, int bo, int n)
        {
            for (int i = 0; i < n; i++) if (a[ao + i] != b[bo + i]) return false;
            return true;
        }

        static bool AllZero(byte[] b) { foreach (byte x in b) if (x != 0) return false; return true; }

        // ------------------------------------------------------------------ stick, disk, transport

        static DiskIdentity Id(string serial)
        {
            DiskIdentity i = new DiskIdentity();
            i.Serial = serial; i.Model = "Test Stick"; i.Bus = "USB"; i.Size = StickBytes;
            return i;
        }

        static DiskInfo Disk(string bus)
        {
            DiskInfo d = new DiskInfo();
            d.Number = 99; d.Model = "Test Stick"; d.Serial = "USBTEST1"; d.Bus = bus; d.Size = StickBytes; d.SectorSize = 512; d.ProtectionKnown = true;
            return d;
        }

        sealed class Transport : IUsbTransport
        {
            public readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
            public readonly List<string> Opens = new List<string>();
            public int FailP1;              // so many requests for p1 fail first
            public Stream Open(string url, long offset, CancellationToken ct)
            {
                string name = url.Substring(url.LastIndexOf('/') + 1);
                if (name == "p1.img.gz" && FailP1 > 0) { FailP1--; throw new IOException("cannot resolve"); }
                Opens.Add(name);
                byte[] d;
                if (!Files.TryGetValue(name, out d)) throw new IOException("404");
                return new MemoryStream(d, (int)offset, d.Length - (int)offset, false);
            }
        }

        static Transport TransportOf(Image im)
        {
            Transport t = new Transport();
            foreach (string n in new string[] { UsbFetch.ManifestName, "head.bin", "p1.img.gz" }) t.Files[n] = File.ReadAllBytes(Path.Combine(im.Dir, n));
            return t;
        }

        static string work, tempBase, prog, prog2;
        static IUsbTransport lastTransport;

        static void Scrap() { UsbTemp.CleanupStale(tempBase, null, null); }

        /// <summary>The \\?\Volume{guid}\... path of a folder (what OpenP2Root of a real stick gives).</summary>
        internal static string VolumePath(string dir)
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle h = UsbFs.OpenRaw(dir, Native.FILE_READ_ATTRIBUTES, Native.SHARE_ALL, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, false))
                return UsbFs.FinalPath(h, "test") + "\\";
        }

        sealed class Recorder
        {
            public readonly List<string> Events = new List<string>();
            public readonly List<UsbJobProgress> Progress = new List<UsbJobProgress>();
            public Action<UsbJobStep, UsbStepEnd> AfterEnd;

            public void Attach(UsbJob j)
            {
                j.StepStarted = delegate(UsbJobStep s) { Events.Add("start " + (int)s); };
                j.StepEnded = delegate(UsbJobStep s, UsbStepEnd e) { Events.Add("end " + (int)s + " " + e); if (AfterEnd != null) AfterEnd(s, e); };
                j.Progress = delegate(UsbJobProgress p) { Progress.Add(p); };
                j.Log = delegate(string s) { Events.Add("log " + s); };
            }

            public string Steps()
            {
                StringBuilder sb = new StringBuilder();
                foreach (string e in Events) if (!e.StartsWith("log ", StringComparison.Ordinal)) sb.Append(sb.Length > 0 ? ", " : "").Append(e);
                return sb.ToString();
            }
        }

        /// <summary>A job on a test device. offline: the image folder; null: downloaded through the fake transport of online.</summary>
        static UsbJob Job(UsbJobMode mode, UsbFileDevice dev, Image offline, Image online, string program, string app, Recorder rec, Func<DiskInfo> refresh)
        {
            UsbJobSpec s = new UsbJobSpec();
            s.Mode = mode;
            s.Disk = Disk("USB");
            s.Identity = Id("USBTEST1");
            s.TempBase = tempBase;
            s.ProgramPath = program;
            s.AppVersion = app;
            Image im = offline ?? online;
            s.Fetch = new UsbFetchOptions();
            if (im != null) s.Fetch.Pin = im.Pin;
            s.Fetch.RetryDelayMs = delegate { return 0; };
            if (offline != null) s.OfflinePaths = new string[] { offline.Dir };
            else if (online != null) s.Fetch.Transport = lastTransport = TransportOf(online);
            s.OpenDevice = delegate(DiskInfo d, DiskIdentity id) { dev.Expected = id; return dev; };
            s.RefreshDisk = refresh ?? delegate { return Disk("USB"); };
            s.Context = delegate(UsbImageSet set) { return new UsbPlan.Context(); };
            UsbJob j = new UsbJob(s);
            if (rec != null) rec.Attach(j);
            return j;
        }

        static int UsbDirs()
        {
            string root = UsbTemp.RootOf(tempBase);
            return Directory.Exists(root) ? Directory.GetDirectories(root, "usb-*").Length : 0;
        }

        static int Writes(UsbFileDevice d)
        {
            int n = 0;
            foreach (UsbFileDevice.Op o in d.Ops) if (o.Kind == "write") n++;
            return n;
        }

        static int Count(UsbFileDevice d, string kind)
        {
            int n = 0;
            foreach (UsbFileDevice.Op o in d.Ops) if (o.Kind == kind) n++;
            return n;
        }

        static string Snapshot(string dir)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string f in Directory.GetFiles(dir))
                sb.Append(Path.GetFileName(f)).Append(' ').Append(new FileInfo(f).Length).Append(' ').Append(File.GetLastWriteTimeUtc(f).Ticks).Append(' ').Append(FileSha(f)).Append('\n');
            return sb.ToString();
        }

        static UsbStickInfo InspectFile(string img, string p2, bool? formatted)
        {
            return UsbStick.Inspect(ReadFile(img, 0, 512), StickBytes / 512, p2, formatted);
        }

        static string Res(UsbJobResult r) { return r.Outcome + " code=" + r.Code + " step=" + r.FailedStep + " left=" + r.Left + " error=" + r.Error; }

        // ------------------------------------------------------------------ the self-test

        public static int Run(string dir, Action<string> logger)
        {
            log = logger; failed = null;
            bool ru = L.Ru;
            Stopwatch total = Stopwatch.StartNew();
            work = Path.Combine(Path.GetFullPath(dir), "uw" + DateTime.Now.Ticks);
            tempBase = Path.Combine(work, "tmp");
            try
            {
                L.Ru = false;
                Directory.CreateDirectory(tempBase);
                prog = Path.Combine(work, "prog.exe"); prog2 = Path.Combine(work, "prog2.exe");
                byte[] pb = new byte[300000]; new Random(5).NextBytes(pb); File.WriteAllBytes(prog, pb);
                new Random(6).NextBytes(pb); File.WriteAllBytes(prog2, pb);

                byte[] head = UsbPlanTests.TestHead();
                byte[] head2 = UsbPlanTests.TestHead();
                for (int i = 0; i < 0x50; i++) head2[i] ^= 0x33;        // other boot code, the GRUB fields at 0x5C.. kept
                head2[512 + 100] ^= 0x44;                                 // and another core.img
                Stopwatch sw = Stopwatch.StartNew();
                Image big = MakeImage(Path.Combine(work, "big"), head, UsbPlan.P1Bytes, 11, 64, "base-1");
                log("made the 2 GiB test image in " + sw.ElapsedMilliseconds + " ms (" + new FileInfo(Path.Combine(big.Dir, "p1.img.gz")).Length + " bytes packed)");
                Image small = MakeImage(Path.Combine(work, "small"), head, SmallP1, 12, 1, "base-1");
                Image small2 = MakeImage(Path.Combine(work, "small2"), head2, SmallP1, 13, 1, "base-2");

                TInspect();
                string img = Path.Combine(work, "stick.img"), p2 = Path.Combine(work, "p2");
                TCreate(big, head, img, p2);
                // From here on p1 is 8 MiB (UsbWriter.TestP1Bytes): the same code paths, a shorter loop.
                UsbWriter.TestP1Bytes = SmallP1;
                TUpdate(small2, head2, img, p2);
                TUpdateProgram(img, p2);
                TLockRefused(small, img, p2);
                TProgramRefusals(small, img, p2);
                TUpdateBadP1(head, img, p2);
                TForeign(small);
                TCancel(small, small2, img, p2);
                THeadChanged(small);
                TDamagedP1(small);
                TVerifyFlip(small);
                TIdentity(small);
                TEligibility(small);
                TProgramFile();
                TFs();
            }
            catch (Exception ex)
            {
                Expect("no unexpected exception", false, ex.ToString());
            }
            finally
            {
                UsbWriter.TestP1Bytes = 0;
                L.Ru = ru;
                try { Directory.Delete(work, true); } catch (Exception ex) { log("could not remove " + work + ": " + ex.Message); }
            }
            log("usb-write-selftest: " + total.ElapsedMilliseconds + " ms");
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void TInspect()
        {
            byte[] s0 = UsbPlan.BuildSector0(UsbPlanTests.TestHead(), 0x12345678, StickBytes / 512);
            Expect("inspect: zero sector 0 is blank", UsbStick.Inspect(new byte[512], StickBytes / 512, null, null).State == UsbStickState.Blank);
            UsbStickInfo nv = UsbStick.Inspect(s0, StickBytes / 512, null, null);
            Expect("inspect: our table, p2 not visible: unchecked (never ours), Finish offered", nv.State == UsbStickState.OursUnchecked && nv.CanUpdate && !nv.CanUpdateProgram && nv.Text.Length > 0);
            Expect("inspect: our table, p2 without a file system: no data", UsbStick.Inspect(s0, StickBytes / 512, null, false).State == UsbStickState.OursNoData);
            byte[] f = (byte[])s0.Clone();
            f[446 + 4] = 0x07;
            Expect("inspect: another table: foreign", UsbStick.Inspect(f, StickBytes / 512, null, null).State == UsbStickState.Foreign);
            Expect("inspect: short read: unknown", UsbStick.Inspect(new byte[10], StickBytes / 512, null, null).State == UsbStickState.Unknown);
            string root = Path.Combine(work, "inspect");
            string dd = Path.Combine(root, UsbStick.Folder);
            Directory.CreateDirectory(dd);
            Expect("inspect: p2 without stick.json: incomplete", UsbStick.Inspect(s0, StickBytes / 512, root, true).State == UsbStickState.OursIncomplete);
            File.WriteAllText(Path.Combine(dd, UsbStick.StickJson), UsbJob.StickJson("ru", "base-\"7\\", "2.6.0", "2026-12-15T00:00:00Z"));
            UsbStickInfo i = UsbStick.Inspect(s0, StickBytes / 512, root, true);
            Expect("inspect: stick.json read back (escaping)", i.State == UsbStickState.Ours && i.Base == "base-\"7\\" && i.Lang == "ru" && i.App == "2.6.0", i.State + " " + i.Base);
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "update\r\n");
            Expect("inspect: marker update: update interrupted", UsbStick.Inspect(s0, StickBytes / 512, root, true).State == UsbStickState.OursUpdateInterrupted);
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "create\r\n");
            UsbStickInfo c = UsbStick.Inspect(s0, StickBytes / 512, root, true);
            Expect("inspect: marker create: incomplete, update offered", c.State == UsbStickState.OursIncomplete && c.CanUpdate && c.Text.Length > 0);

            // T-U19 (F2, F8): the same through a volume path, read-only, capped, no links.
            string vroot = VolumePath(root);
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "update\r\n");
            Expect("inspect: through the volume path \\\\?\\Volume{guid}\\: marker update seen", vroot.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) &&
                   UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.OursUpdateInterrupted, vroot);
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "program\r\n");
            UsbStickInfo pi = UsbStick.Inspect(s0, StickBytes / 512, vroot, true);
            Expect("inspect: marker program: program update incomplete, the program may be updated again", pi.State == UsbStickState.OursProgramIncomplete && pi.CanUpdateProgram && pi.Text.Length > 0);
            File.Delete(Path.Combine(dd, UsbStick.Marker));
            Expect("inspect: through the volume path, no marker: ours", UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.Ours);
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "update" + new string(' ', 5000) + "\r\n");
            Expect("inspect: a marker over 4 KB counts as an unfinished create", UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.OursIncomplete);
            File.Delete(Path.Combine(dd, UsbStick.Marker));
            string sj = Path.Combine(dd, UsbStick.StickJson);
            File.WriteAllText(sj, "{\"format\":1,\"base\":\"base-1\",\"pad\":\"" + new string('x', 5000) + "\"}");
            Expect("inspect: a stick.json over 4 KB is not used: incomplete", UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.OursIncomplete);
            File.Delete(sj);
            string elsewhere = Path.Combine(work, "inspect-elsewhere");
            Directory.CreateDirectory(elsewhere);
            Directory.CreateDirectory(Path.Combine(elsewhere, "j"));
            Expect("inspect: a link (junction) in the place of stick.json is refused: unchecked", MakeJunction(sj, Path.Combine(elsewhere, "j")) &&
                   UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.OursUnchecked);
            Directory.Delete(sj, false);
            Directory.Delete(dd, true);
            Directory.CreateDirectory(Path.Combine(elsewhere, "dd"));
            File.WriteAllText(Path.Combine(elsewhere, "dd", UsbStick.StickJson), UsbJob.StickJson("en", "base-1", "2.6.0", "2026-12-15T00:00:00Z"));
            Expect("inspect: a junction in the place of the DiskDuplicator folder is refused: unchecked", MakeJunction(dd, Path.Combine(elsewhere, "dd")) &&
                   UsbStick.Inspect(s0, StickBytes / 512, vroot, true).State == UsbStickState.OursUnchecked);
            Directory.Delete(dd, false);
        }

        /// <summary>A junction at link to the folder target (no administrator rights needed). True when it was made.</summary>
        static bool MakeJunction(string link, string target)
        {
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"");
            psi.CreateNoWindow = true; psi.UseShellExecute = false; psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
            return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }

        /// <summary>The one full 2 GiB pass: a new stick through the whole job, offline, then every byte that matters checked.</summary>
        static void TCreate(Image big, byte[] head, string img, string p2)
        {
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            string before = Snapshot(big.Dir);
            Recorder rec = new Recorder();
            UsbJob job = Job(UsbJobMode.Create, dev, big, null, prog, "7.7.7", rec, null);
            Stopwatch sw = Stopwatch.StartNew();
            UsbJobResult r = job.Run(CancellationToken.None);
            log("create (2 GiB p1) took " + sw.ElapsedMilliseconds + " ms");
            Expect("create: the job succeeds", r.Outcome == UsbJobOutcome.Success && r.Left == UsbStickState.Ours && r.Error == null, Res(r));
            string steps = rec.Steps();
            Expect("create: the steps in order (2 skipped offline, 8 and 9 at the end)",
                   steps == "start 1, end 1 Done, end 2 Skipped, start 3, end 3 Done, start 4, end 4 Done, start 5, end 5 Done, start 6, end 6 Done, start 7, end 7 Done, start 8, end 8 Done, start 9, end 9 Done", steps);
            bool mono = true, speed = false;
            double last = 0;
            foreach (UsbJobProgress p in rec.Progress)
            {
                if (p.Overall + 1e-9 < last) mono = false;
                last = p.Overall;
                if (p.Step == UsbJobStep.WriteSystem && p.BytesPerSecond > 0 && p.Total == UsbPlan.P1Bytes) speed = true;
            }
            Expect("create: overall progress never goes back and ends at 1; speed known while writing", mono && Math.Abs(last - 1) < 1e-9 && speed, "last " + last + " speed " + speed);

            byte[] s0 = ReadFile(img, 0, 512);
            uint sig = BitConverter.ToUInt32(s0, 440);
            byte[] want = sig != 0 ? UsbPlan.BuildSector0(head, sig, StickBytes / 512) : null;
            Expect("create: sector 0 equals UsbPlan.BuildSector0 (head boot code, random non-zero signature, our table)", want != null && Same(s0, 0, want, 0, 512));
            Expect("create: LBA 1..2047 equal head[512..]", Same(ReadFile(img, 512, UsbPlan.HeadBytes - 512), 0, head, 512, UsbPlan.HeadBytes - 512));
            Expect("create: the SHA-256 of p1 on the stick equals rawSha256", RangeSha(img, UsbPlan.P1Offset, UsbPlan.P1Bytes) == big.RawSha);
            Expect("create: the p2 region of the file is untouched (zeros)", AllZero(ReadFile(img, UsbPlan.P2Offset, (int)M)) && AllZero(ReadFile(img, StickBytes - M, (int)M)));

            // The order of the operations.
            List<UsbFileDevice.Op> ops = dev.Ops;
            int firstWrite = -1, lastSector0 = -1, lastP1 = -1, gap = -1, props = -1, format = -1, hold = -1, beyond = 0, formats = 0, lockAt = -1, idAt = -1;
            int firstP1Read = -1, lastP1Read = -1, gapRead = -1, p1ReadAfterTable = 0;
            long p1ReadBytes = 0;
            for (int i = 0; i < ops.Count; i++)
            {
                UsbFileDevice.Op o = ops[i];
                if (o.Kind == "identity" && idAt < 0) idAt = i;
                if (o.Kind == "lock" && lockAt < 0) lockAt = i;
                if (o.Kind == "props" && props < 0) props = i;
                if (o.Kind == "hold") hold = i;
                if (o.Kind == "format") { format = i; formats++; if (o.Offset != UsbPlan.P2Offset || o.Length != 12580864L * 512) beyond++; }
                if (o.Kind == "read" && o.Offset >= UsbPlan.P1Offset && o.Offset < UsbPlan.P2Offset)
                {
                    if (firstP1Read < 0) firstP1Read = i;
                    lastP1Read = i;
                    p1ReadBytes += o.Length;
                    if (lastSector0 >= 0 && ops[lastSector0].NonZero) p1ReadAfterTable++;
                }
                if (o.Kind == "read" && o.Offset == 512 && o.Length == UsbPlan.HeadBytes - 512) gapRead = i;
                if (o.Kind != "write") continue;
                if (firstWrite < 0) firstWrite = i;
                if (o.Offset + o.Length > UsbPlan.P2Offset) beyond++;
                if (o.Offset == 0) lastSector0 = i;
                if (o.Offset >= UsbPlan.P1Offset) lastP1 = i;
                if (o.Offset == 512) gap = i;
            }
            UsbFileDevice.Op fw = firstWrite >= 0 ? ops[firstWrite] : null;
            Expect("create: identity checked, then the lock, then LBA 0 zeroed as the first write", idAt >= 0 && idAt < lockAt && lockAt < firstWrite &&
                   fw.Offset == 0 && fw.Length == 512 && !fw.NonZero, fw == null ? "no write" : fw.ToString());
            Expect("create: sector 0 written last (after p1 and the gap), then the properties update, the p1 hold and the format",
                   lastSector0 > lastP1 && lastSector0 > gap && gap > lastP1 && ops[lastSector0].NonZero && props > lastSector0 && hold > props && format > hold);
            // T-U33: the whole of p1 and the gap are read back after they were written and before the table: no partition exists
            // then, so Windows cannot have mounted p1 and written to it. Nothing of p1 is read after the table.
            Expect("create: p1 (all of it) and LBA 1..2047 read back after the gap and before sector 0 is written (T-U33)",
                   firstP1Read > gap && lastP1Read < lastSector0 && gapRead > gap && gapRead < lastSector0 && p1ReadBytes == UsbPlan.P1Bytes && p1ReadAfterTable == 0,
                   "gap " + gap + " p1 reads " + firstP1Read + ".." + lastP1Read + " (" + p1ReadBytes + " bytes) gap read " + gapRead + " table " + lastSector0 + " after " + p1ReadAfterTable);
            Expect("create: no write reaches p2; one format of exactly p2", beyond == 0 && formats == 1);

            string dd = Path.Combine(p2, UsbStick.Folder);
            UsbStickInfo si = new UsbStickInfo();
            UsbStick.ReadStickJson(Path.Combine(dd, UsbStick.StickJson), si);
            string json = File.Exists(Path.Combine(dd, UsbStick.StickJson)) ? File.ReadAllText(Path.Combine(dd, UsbStick.StickJson)) : "";
            Expect("create: DiskDuplicator.exe on p2 is the program", File.Exists(Path.Combine(dd, "DiskDuplicator.exe")) && FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == FileSha(prog));
            Expect("create: stick.json has format, lang, base, app, created", json.StartsWith("{\"format\":1,\"lang\":\"en\",\"base\":\"base-1\",\"app\":\"7.7.7\",\"created\":\"", StringComparison.Ordinal) &&
                   si.Created != null && Regex.IsMatch(si.Created, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$"), json);
            Expect("create: drivers\\firmware, logs and drivers\\README.txt (both languages)", Directory.Exists(Path.Combine(dd, @"drivers\firmware")) && Directory.Exists(Path.Combine(dd, "logs")) &&
                   File.ReadAllText(Path.Combine(dd, @"drivers\README.txt")).Contains("Drivers for") && File.ReadAllText(Path.Combine(dd, @"drivers\README.txt")).Contains("Драйверы"));
            Expect("create: no marker and no temporary file left on p2", !File.Exists(Path.Combine(dd, UsbStick.Marker)) && Directory.GetFiles(p2, "*.tmp", SearchOption.AllDirectories).Length == 0);
            Expect("create: the stick is recognised as ours", InspectFile(img, p2, true).State == UsbStickState.Ours);
            Expect("create: the offline files are untouched and kept", Snapshot(big.Dir) == before);
            Expect("create: no temporary folder left", UsbDirs() == 0);
        }

        /// <summary>Update of the system on the stick made by TCreate: other head and p1 (8 MiB), table and p2 kept.</summary>
        static void TUpdate(Image small2, byte[] head2, string img, string p2)
        {
            string dd = Path.Combine(p2, UsbStick.Folder);
            Directory.CreateDirectory(Path.Combine(p2, "keep"));
            File.WriteAllText(Path.Combine(p2, @"keep\photo.txt"), "user data");
            File.WriteAllText(Path.Combine(dd, @"drivers\firmware\fw.bin"), "firmware");
            File.WriteAllText(Path.Combine(dd, @"logs\run.log"), "log");
            byte[] s0Before = ReadFile(img, 0, 512);
            UsbStickInfo old = new UsbStickInfo();
            UsbStick.ReadStickJson(Path.Combine(dd, UsbStick.StickJson), old);
            string restBefore = RangeSha(img, UsbPlan.P1Offset + SmallP1, 16 * M);

            UsbFileDevice dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            Recorder rec = new Recorder();
            UsbJobResult r = Job(UsbJobMode.UpdateSystem, dev, small2, null, prog, "7.7.8", rec, null).Run(CancellationToken.None);
            Expect("update: the job succeeds", r.Outcome == UsbJobOutcome.Success && r.Left == UsbStickState.Ours, Res(r));
            byte[] s0 = ReadFile(img, 0, 512);
            Expect("update: bytes 0..439 are the new boot code", Same(s0, 0, head2, 0, 440));
            Expect("update: bytes 440..511 (signature, table, 55 AA) unchanged", Same(s0, 440, s0Before, 440, 72));
            Expect("update: LBA 1..2047 are the new head", Same(ReadFile(img, 512, UsbPlan.HeadBytes - 512), 0, head2, 512, UsbPlan.HeadBytes - 512));
            Expect("update: p1 is the new image", RangeSha(img, UsbPlan.P1Offset, SmallP1) == small2.RawSha && RangeSha(img, UsbPlan.P1Offset + SmallP1, 16 * M) == restBefore);
            int beyond = 0, idBefore = -1, firstWrite = -1, lastWrite = -1, props = -1, lockOk = 0;
            for (int i = 0; i < dev.Ops.Count; i++)
            {
                UsbFileDevice.Op o = dev.Ops[i];
                if (o.Kind == "identity" && firstWrite < 0) idBefore = i;
                if (o.Kind == "lock" && o.Offset == UsbPlan.P1Offset && o.Length == UsbPlan.P1Bytes) lockOk++;
                if (o.Kind == "props") props = i;
                if (o.Kind == "format") beyond++;
                if (o.Kind != "write") continue;
                if (firstWrite < 0) firstWrite = i;
                lastWrite = i;
                if (o.Offset + o.Length > UsbPlan.P2Offset) beyond++;
            }
            Expect("update: identity checked before the first write, p1 locked, properties updated after the last write", idBefore >= 0 && idBefore < firstWrite && lockOk == 1 && props > lastWrite);
            int lastP1 = -1, gapAt = -1, bootAt = -1;
            for (int i = 0; i < dev.Ops.Count; i++)
            {
                UsbFileDevice.Op o = dev.Ops[i];
                if (o.Kind != "write") continue;
                if (o.Offset >= UsbPlan.P1Offset) lastP1 = i;
                if (o.Offset == 512) gapAt = i;
                if (o.Offset == 0) bootAt = i;
            }
            Expect("update: p1 is written first, then the gap, then the boot code (T-U19)", lastP1 >= 0 && lastP1 < gapAt && gapAt < bootAt && firstWrite == dev.Ops.FindIndex(delegate(UsbFileDevice.Op x) { return x.Kind == "write"; }) &&
                   dev.Ops[firstWrite].Offset == UsbPlan.P1Offset);
            Expect("update: no format, no write into p2", beyond == 0);
            int p1ReadFirst = -1, lockAtU = -1, releaseAt = -1;
            for (int i = 0; i < dev.Ops.Count; i++)
            {
                UsbFileDevice.Op o = dev.Ops[i];
                if (o.Kind == "lock" && lockAtU < 0) lockAtU = i;
                if (o.Kind == "release") releaseAt = i;
                if (o.Kind == "read" && o.Offset >= UsbPlan.P1Offset && o.Offset < UsbPlan.P2Offset && p1ReadFirst < 0 && i > bootAt) p1ReadFirst = i;
            }
            Expect("update: p1 read back after the boot code, before the properties update, with p1 locked and no release in between (T-U33)",
                   p1ReadFirst > bootAt && p1ReadFirst < props && lockAtU < firstWrite && releaseAt < 0, "boot " + bootAt + " read " + p1ReadFirst + " props " + props + " release " + releaseAt);
            string usteps = rec.Steps();
            Expect("update: steps 5, 6 (the check), 7 (the program) in this order", usteps.Contains("start 5, end 5 Done, start 6, end 6 Done, start 7, end 7 Done, start 8"), usteps);
            Expect("update: user files, firmware and logs survive", File.Exists(Path.Combine(p2, @"keep\photo.txt")) && File.Exists(Path.Combine(dd, @"drivers\firmware\fw.bin")) && File.Exists(Path.Combine(dd, @"logs\run.log")));
            UsbStickInfo si = InspectFile(img, p2, true);
            Expect("update: stick.json has the new base and version, the creation date kept; no marker",
                   si.State == UsbStickState.Ours && si.Base == "base-2" && si.App == "7.7.8" && si.Created == old.Created && old.Created != null, si.State + " " + si.Base + " " + si.App + " " + si.Created);
            Expect("update: no temporary folder left", UsbDirs() == 0);
        }

        static void TUpdateProgram(string img, string p2)
        {
            string dd = Path.Combine(p2, UsbStick.Folder);
            UsbStickInfo old = new UsbStickInfo();
            UsbStick.ReadStickJson(Path.Combine(dd, UsbStick.StickJson), old);
            string readme = FileSha(Path.Combine(dd, @"drivers\README.txt"));
            UsbFileDevice dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            Recorder rec = new Recorder();
            UsbJobResult r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog2, "7.7.9", rec, null).Run(CancellationToken.None);
            Expect("program update: the job succeeds without any raw write", r.Outcome == UsbJobOutcome.Success && Writes(dev) == 0 && Count(dev, "lock") == 0, Res(r));
            string steps = rec.Steps();
            Expect("program update: steps 2, 3, 5 and 6 skipped", steps.Contains("end 2 Skipped") && steps.Contains("end 3 Skipped") && steps.Contains("end 5 Skipped") &&
                   steps.Contains("end 6 Skipped") && steps.Contains("start 7, end 7 Done"), steps);
            UsbStickInfo si = InspectFile(img, p2, true);
            Expect("program update: the program replaced, stick.json app new, base and date kept",
                   FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == FileSha(prog2) && si.App == "7.7.9" && si.Base == old.Base && si.Created == old.Created, si.App + " " + si.Base);
            Expect("program update: drivers, logs, README and user files kept", File.Exists(Path.Combine(dd, @"drivers\firmware\fw.bin")) && File.Exists(Path.Combine(dd, @"logs\run.log")) &&
                   FileSha(Path.Combine(dd, @"drivers\README.txt")) == readme && File.Exists(Path.Combine(p2, @"keep\photo.txt")));
            Expect("program update: no marker and no temporary file left, the stick is ours", !File.Exists(Path.Combine(dd, UsbStick.Marker)) &&
                   Directory.GetFiles(p2, "*.tmp", SearchOption.AllDirectories).Length == 0 && si.State == UsbStickState.Ours && r.Left == UsbStickState.Ours);
        }

        /// <summary>T-U19 (F2, F7, F8, F9): when only the program may be updated, p2 checks, links on p2, and what a half-way failure leaves.</summary>
        static void TProgramRefusals(Image small, string img, string p2)
        {
            string dd = Path.Combine(p2, UsbStick.Folder);
            string exeSha = FileSha(Path.Combine(dd, "DiskDuplicator.exe"));

            // An unfinished update of the system: only Finish may continue it.
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "update\r\n");
            UsbFileDevice dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            UsbJobResult r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog, "7.7.10", null, null).Run(CancellationToken.None);
            Expect("program update refused when the marker shows an unfinished update: nothing changed", r.Outcome == UsbJobOutcome.Failed && r.Code == "unfinished" &&
                   r.Left == UsbStickState.Unchanged && FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == exeSha && File.ReadAllText(Path.Combine(dd, UsbStick.Marker)).StartsWith("update"), Res(r));
            File.WriteAllText(Path.Combine(dd, UsbStick.Marker), "create\r\n");
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog, "7.7.10", null, null).Run(CancellationToken.None);
            Expect("program update refused when the marker shows an unfinished create", r.Outcome == UsbJobOutcome.Failed && r.Code == "unfinished" && FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == exeSha, Res(r));
            File.Delete(Path.Combine(dd, UsbStick.Marker));

            // p2 that is not exFAT: both update modes refuse before anything changes.
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            dev.P2FileSystem = "NTFS";
            r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog, "7.7.10", null, null).Run(CancellationToken.None);
            Expect("program update refused on a p2 that is not exFAT", r.Outcome == UsbJobOutcome.Failed && r.Code == "p2fs" && r.Left == UsbStickState.Unchanged &&
                   FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == exeSha, Res(r));
            byte[] s0 = ReadFile(img, 0, 512);
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            dev.P2FileSystem = "FAT32";
            r = Job(UsbJobMode.UpdateSystem, dev, small, null, prog, "7.7.10", null, null).Run(CancellationToken.None);
            Expect("system update refused on a p2 that is not exFAT, before any raw write or marker", r.Outcome == UsbJobOutcome.Failed && r.Code == "p2fs" &&
                   Writes(dev) == 0 && r.Left == UsbStickState.Unchanged && !File.Exists(Path.Combine(dd, UsbStick.Marker)) && Same(ReadFile(img, 0, 512), 0, s0, 0, 512), Res(r));

            // A link on p2 is refused (the job uses the volume path, never follows a link).
            string outside = Path.Combine(work, "p2-outside");
            Directory.CreateDirectory(outside);
            Directory.Move(Path.Combine(dd, "logs"), Path.Combine(work, "logs-saved"));
            MakeJunction(Path.Combine(dd, "logs"), outside);
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog, "7.7.11", null, null).Run(CancellationToken.None);
            Expect("program update: a junction on p2 is refused (reparse), nothing written through it; the half-way state is told, not unchanged",
                   r.Outcome == UsbJobOutcome.Failed && r.Code == "reparse" && r.Left == UsbStickState.OursProgramIncomplete && Directory.GetFileSystemEntries(outside).Length == 0 &&
                   InspectFile(img, p2, true).State == UsbStickState.OursProgramIncomplete, Res(r));
            Directory.Delete(Path.Combine(dd, "logs"), false);
            Directory.Move(Path.Combine(work, "logs-saved"), Path.Combine(dd, "logs"));

            // A failure half way: DiskDuplicator.exe cannot be put in place (a folder with content blocks its temporary name).
            string block = Path.Combine(dd, "DiskDuplicator.exe.tmp");
            Directory.CreateDirectory(block); File.WriteAllText(Path.Combine(block, "x"), "x");
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog, "7.7.12", null, null).Run(CancellationToken.None);
            Expect("program update failing half way: left = program update incomplete (not unchanged), marker program",
                   r.Outcome == UsbJobOutcome.Failed && r.Code == "copy" && r.Left == UsbStickState.OursProgramIncomplete &&
                   File.ReadAllText(Path.Combine(dd, UsbStick.Marker)).StartsWith("program") && InspectFile(img, p2, true).CanUpdateProgram, Res(r));
            Directory.Delete(block, true);
            dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            r = Job(UsbJobMode.UpdateProgram, dev, null, null, prog2, "7.7.13", null, null).Run(CancellationToken.None);
            Expect("program update again after a half-way failure: ours, marker gone", r.Outcome == UsbJobOutcome.Success && InspectFile(img, p2, true).State == UsbStickState.Ours &&
                   FileSha(Path.Combine(dd, "DiskDuplicator.exe")) == FileSha(prog2), Res(r));
        }

        /// <summary>T-U19 (F4): an update whose p1 fails its check is stopped before the gap and the boot code change.</summary>
        static void TUpdateBadP1(byte[] head, string img, string p2)
        {
            byte[] head3 = UsbPlanTests.TestHead();
            for (int i = 0; i < 0x50; i++) head3[i] ^= 0x5C;
            head3[512 + 100] ^= 0x21;
            Image bad = MakeImage(Path.Combine(work, "badraw"), head3, SmallP1, 14, 1, "base-3", true);
            byte[] s0Before = ReadFile(img, 0, 512), gapBefore = ReadFile(img, 512, UsbPlan.HeadBytes - 512);
            UsbFileDevice dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            UsbJobResult r = Job(UsbJobMode.UpdateSystem, dev, bad, null, prog, "7.9.0", null, null).Run(CancellationToken.None);
            UsbStickInfo si = InspectFile(img, p2, true);
            Expect("update with a bad p1: refused at the end of p1, boot code and gap unchanged, marker still says update",
                   r.Outcome == UsbJobOutcome.Failed && (r.Code == "raw" || r.Code == "p1") && r.FailedStep == UsbJobStep.WriteSystem &&
                   Same(ReadFile(img, 0, 512), 0, s0Before, 0, 512) && Same(ReadFile(img, 512, UsbPlan.HeadBytes - 512), 0, gapBefore, 0, gapBefore.Length) &&
                   r.Left == UsbStickState.OursUpdateInterrupted && si.State == UsbStickState.OursUpdateInterrupted, Res(r) + " inspect " + si.State);
        }

        static byte[] ForeignMbr()
        {
            byte[] s = new byte[512];
            for (int i = 0; i < 440; i++) s[i] = (byte)(i * 7);
            s[440] = 0x11; s[441] = 0x22; s[442] = 0x33; s[443] = 0x44;
            s[446 + 4] = 0x07;
            BitConverter.GetBytes(2048u).CopyTo(s, 446 + 8);
            BitConverter.GetBytes(16000000u).CopyTo(s, 446 + 12);
            s[510] = 0x55; s[511] = 0xAA;
            return s;
        }

        static void TForeign(Image small)
        {
            string img = Path.Combine(work, "foreign.img"), p2 = Path.Combine(work, "p2f");
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            dev.WriteAt(0, ForeignMbr(), 0, 512);
            dev.Ops.Clear();
            Expect("foreign: recognised as foreign", UsbStick.Inspect(dev, null, null).State == UsbStickState.Foreign);
            UsbJobResult r = Job(UsbJobMode.UpdateSystem, dev, small, null, prog, "7.7.7", null, null).Run(CancellationToken.None);
            Expect("foreign: update refused in step 1, nothing written", r.Outcome == UsbJobOutcome.Failed && r.Code == "ours" && r.FailedStep == UsbJobStep.Check &&
                   Writes(dev) == 0 && r.Left == UsbStickState.Unchanged, Res(r));

            // The executor's own CheckOurs re-reads sector 0 from the device: a plan made for "our" stick is refused on a foreign one.
            UsbFileDevice d2 = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            UsbPlan.StickInfo fake = new UsbPlan.StickInfo();
            fake.Ours = true; fake.P2Lba = UsbPlan.P2Lba; fake.P2Sectors = 12580864;
            UsbFetchOptions fo = new UsbFetchOptions(); fo.Pin = small.Pin;
            string code = null;
            using (UsbImageSet set = UsbFetch.OpenOffline(fo, small.Dir))
            {
                try { UsbWriter.Execute(d2, UsbPlan.UpdatePlan(fake), set, 0, new UsbWriteOptions()); }
                catch (UsbWriteException ex) { code = ex.Code; }
            }
            d2.Dispose();
            Expect("foreign: CheckOurs refuses an update plan on a foreign MBR before any write", code == "ours" && Writes(d2) == 0 && Count(d2, "lock") == 0, code);
            Expect("foreign: sector 0 unchanged", Same(ReadFile(img, 0, 512), 0, ForeignMbr(), 0, 512));
            File.Delete(img);
        }

        static UsbJobResult CancelCreate(Image offline, Image online, string name, Func<UsbFileDevice.Op, bool> when, out UsbFileDevice dev, out string img, out string p2)
        {
            img = Path.Combine(work, name + ".img"); p2 = Path.Combine(work, name + "-p2");
            dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            CancellationTokenSource cts = new CancellationTokenSource();
            if (when == null) cts.Cancel();
            else dev.OnOp = delegate(UsbFileDevice.Op o) { if (when(o)) cts.Cancel(); };
            return Job(UsbJobMode.Create, dev, offline, online, prog, "7.7.7", null, null).Run(cts.Token);
        }

        static void TCancel(Image small, Image small2, string mainImg, string mainP2)
        {
            UsbFileDevice dev; string img, p2;

            UsbJobResult r = CancelCreate(small, null, "c0", null, out dev, out img, out p2);
            Expect("cancel before the start: cancelled, nothing written", r.Outcome == UsbJobOutcome.Cancelled && Writes(dev) == 0 && r.Left == UsbStickState.Unchanged && r.Error == null, Res(r));
            File.Delete(img);

            r = CancelCreate(null, small, "c1", delegate(UsbFileDevice.Op o) { return o.Kind == "write" && o.Offset >= UsbPlan.P1Offset + 2 * M; }, out dev, out img, out p2);
            UsbStickInfo si = InspectFile(img, null, null);
            Expect("cancel while writing p1 (downloaded): LBA 0 is zero, blank, left = blank", r.Outcome == UsbJobOutcome.Cancelled && r.FailedStep == UsbJobStep.WriteSystem &&
                   r.Left == UsbStickState.Blank && si.State == UsbStickState.Blank && AllZero(ReadFile(img, 0, 512)) && r.LeftText == UsbStick.StateText(UsbStickState.Blank), Res(r));
            Expect("cancel while writing p1: the download is kept for the next attempt, and the result says so", UsbDirs() == 1 && r.KeptDownload, Res(r));
            File.Delete(img);

            // the next attempt: nothing of the image is downloaded again; a short outage shows as waiting; after success nothing stays
            Recorder rec = new Recorder();
            string img1 = Path.Combine(work, "c1b.img");
            UsbFileDevice dev1 = UsbFileDevice.Create(img1, StickBytes, Path.Combine(work, "c1b-p2"), Id("USBTEST1"));
            UsbJob next = Job(UsbJobMode.Create, dev1, null, small, prog, "7.7.7", rec, null);
            ((Transport)lastTransport).FailP1 = 2;
            Scrap();
            UsbJobResult r1 = next.Run(CancellationToken.None);
            Expect("after a scrapped download the job waits out a short outage and succeeds", r1.Outcome == UsbJobOutcome.Success && !r1.KeptDownload, Res(r1));
            int on = rec.Progress.FindIndex(delegate(UsbJobProgress p) { return p.WaitingForNetwork; });
            Expect("the progress says that the job waits for the network, then that it goes on",
                   on >= 0 && rec.Progress.FindIndex(on, delegate(UsbJobProgress p) { return !p.WaitingForNetwork && p.Step == UsbJobStep.Download; }) > on);
            Expect("after success the temporary folder is gone", UsbDirs() == 0);
            File.Delete(img1);

            r = CancelCreate(null, small, "c1c", delegate(UsbFileDevice.Op o) { return o.Kind == "write" && o.Offset >= UsbPlan.P1Offset + 2 * M; }, out dev, out img, out p2);
            File.Delete(img);
            img1 = Path.Combine(work, "c1d.img");
            dev1 = UsbFileDevice.Create(img1, StickBytes, Path.Combine(work, "c1d-p2"), Id("USBTEST1"));
            next = Job(UsbJobMode.Create, dev1, null, small, prog, "7.7.7", null, null);
            r1 = next.Run(CancellationToken.None);
            Transport t1 = (Transport)lastTransport;
            Expect("the attempt after a failed job takes the kept image: only the manifest is requested",
                   r1.Outcome == UsbJobOutcome.Success && t1.Opens.Count == 1 && t1.Opens[0] == UsbFetch.ManifestName && UsbDirs() == 0, Res(r1) + " " + string.Join(",", t1.Opens.ToArray()));
            File.Delete(img1);

            r = CancelCreate(small, null, "c2", delegate(UsbFileDevice.Op o) { return o.Kind == "write" && o.Offset == 0 && o.NonZero; }, out dev, out img, out p2);
            Expect("cancel right after the table: ours without data, nothing formatted", r.Outcome == UsbJobOutcome.Cancelled && r.Left == UsbStickState.OursNoData &&
                   Count(dev, "format") == 0 && InspectFile(img, null, false).State == UsbStickState.OursNoData, Res(r));
            File.Delete(img);

            r = CancelCreate(small, null, "c3", delegate(UsbFileDevice.Op o) { return o.Kind == "format"; }, out dev, out img, out p2);
            Expect("cancel after the format: incomplete (no stick.json)", r.Outcome == UsbJobOutcome.Cancelled && r.Left == UsbStickState.OursIncomplete &&
                   InspectFile(img, p2, true).State == UsbStickState.OursIncomplete && Count(dev, "format") == 1, Res(r));
            File.Delete(img);

            r = CancelCreate(small, null, "c4", delegate(UsbFileDevice.Op o) { return o.Kind == "p2root"; }, out dev, out img, out p2);
            Expect("cancel while adding the program: no stick.json, incomplete",
                   r.Outcome == UsbJobOutcome.Cancelled && r.FailedStep == UsbJobStep.AddProgram && r.Left == UsbStickState.OursIncomplete &&
                   !File.Exists(Path.Combine(p2, UsbStick.Folder + "\\" + UsbStick.StickJson)) && InspectFile(img, p2, true).State == UsbStickState.OursIncomplete, Res(r));
            File.Delete(img);

            // T-U33: the read-back comes before the table, so a create stopped there leaves a blank disk (nothing Windows could mount).
            r = CancelCreate(small, null, "c5", delegate(UsbFileDevice.Op o) { return o.Kind == "read" && o.Offset >= UsbPlan.P1Offset + 2 * M; }, out dev, out img, out p2);
            Expect("cancel during the read-back of a create: blank (LBA 0 zero), nothing formatted, no marker",
                   r.Outcome == UsbJobOutcome.Cancelled && r.FailedStep == UsbJobStep.VerifyWrite && r.Left == UsbStickState.Blank && AllZero(ReadFile(img, 0, 512)) &&
                   Count(dev, "format") == 0 && InspectFile(img, null, null).State == UsbStickState.Blank && !File.Exists(Path.Combine(p2, UsbStick.Folder + "\\" + UsbStick.Marker)), Res(r));
            File.Delete(img);


            // An update stopped while p1 is written: still ours, the marker tells; the next update finishes it.
            byte[] tail = ReadFile(mainImg, 440, 72);
            dev = UsbFileDevice.Reopen(mainImg, mainP2, Id("USBTEST1"));
            CancellationTokenSource cts = new CancellationTokenSource();
            dev.OnOp = delegate(UsbFileDevice.Op o) { if (o.Kind == "write" && o.Offset >= UsbPlan.P1Offset + 2 * M) cts.Cancel(); };
            r = Job(UsbJobMode.UpdateSystem, dev, small, null, prog, "7.8.0", null, null).Run(cts.Token);
            UsbStickInfo ui = InspectFile(mainImg, mainP2, true);
            Expect("cancel during an update: update interrupted, table unchanged, still offered an update", r.Outcome == UsbJobOutcome.Cancelled &&
                   r.Left == UsbStickState.OursUpdateInterrupted && ui.State == UsbStickState.OursUpdateInterrupted && ui.CanUpdate && Same(ReadFile(mainImg, 440, 72), 0, tail, 0, 72), Res(r) + " inspect " + ui.State);
            dev = UsbFileDevice.Reopen(mainImg, mainP2, Id("USBTEST1"));
            r = Job(UsbJobMode.UpdateSystem, dev, small2, null, prog, "7.8.1", null, null).Run(CancellationToken.None);
            Expect("update again after the interruption: ours, marker gone", r.Outcome == UsbJobOutcome.Success && InspectFile(mainImg, mainP2, true).State == UsbStickState.Ours &&
                   RangeSha(mainImg, UsbPlan.P1Offset, SmallP1) == small2.RawSha, Res(r));
        }

        static bool TryFlip(string path, long at)
        {
            try { FlipFileByte(path, at); return true; }
            catch (IOException) { return false; }
        }

        static void THeadChanged(Image small)
        {
            // T-U19 (F4): from the check on, head.bin is held deny-write, so it cannot be changed; the job writes what was checked.
            string img = Path.Combine(work, "h.img"), p2 = Path.Combine(work, "h-p2");
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            Recorder rec = new Recorder();
            int tried = 0, changed = 0;
            rec.AfterEnd = delegate(UsbJobStep s, UsbStepEnd e)
            {
                if (s != UsbJobStep.CheckImage || e != UsbStepEnd.Done) return;
                foreach (string d in Directory.GetDirectories(UsbTemp.RootOf(tempBase), "usb-*"))
                {
                    tried++;
                    if (TryFlip(Path.Combine(d, "head.bin"), 1000)) changed++;
                    if (TryFlip(Path.Combine(d, "p1.img.gz"), 100)) changed++;
                }
            };
            UsbJobResult r = Job(UsbJobMode.Create, dev, null, small, prog, "7.7.7", rec, null).Run(CancellationToken.None);
            Expect("head.bin and p1.img.gz cannot be changed after the check (held deny-write); the job writes the checked bytes",
                   tried == 1 && changed == 0 && r.Outcome == UsbJobOutcome.Success && Same(ReadFile(img, 512, UsbPlan.HeadBytes - 512), 0, small.Head, 512, UsbPlan.HeadBytes - 512) &&
                   RangeSha(img, UsbPlan.P1Offset, SmallP1) == small.RawSha, Res(r) + " tried " + tried + " changed " + changed);
            Expect("head.bin held: the download folder is removed at the end", UsbDirs() == 0);
            File.Delete(img);

            // A set that is not held yet is held and hashed again when the writer loads it: a head.bin changed before that is refused.
            string copy = Path.Combine(work, "hc");
            Directory.CreateDirectory(copy);
            foreach (string f in Directory.GetFiles(small.Dir)) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)));
            UsbFetchOptions fo = new UsbFetchOptions(); fo.Pin = small.Pin;
            string code = null;
            using (UsbImageSet set = UsbFetch.OpenOffline(fo, copy))
            {
                set.Release();
                FlipFileByte(Path.Combine(copy, "head.bin"), 1000);
                try { UsbSource.Load(set); }
                catch (UsbWriteException ex) { code = ex.Code; }
                Expect("head.bin changed while not held: refused by the writer (head), nothing held", code == "head" && !set.Held, code);
            }
        }

        static void TDamagedP1(Image small)
        {
            // The packed file matches the manifest, but the unpacked p1 does not match its rawSha256: found at the end of the p1 stream.
            Image im = MakeImage(Path.Combine(work, "dmg"), small.Head, SmallP1, 15, 1, "base-1", true);
            string img = Path.Combine(work, "d.img");
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, Path.Combine(work, "d-p2"), Id("USBTEST1"));
            UsbJobResult r = Job(UsbJobMode.Create, dev, im, null, prog, "7.7.7", null, null).Run(CancellationToken.None);
            Expect("damaged p1 stream: the write fails (raw), LBA 0 left zero, no table, nothing formatted", r.Outcome == UsbJobOutcome.Failed && (r.Code == "raw" || r.Code == "p1") &&
                   r.Left == UsbStickState.Blank && AllZero(ReadFile(img, 0, 512)) && Count(dev, "format") == 0, Res(r));
            Expect("damaged p1 stream: the offline files are kept", File.Exists(Path.Combine(im.Dir, "p1.img.gz")) && File.Exists(Path.Combine(im.Dir, "head.bin")) && File.Exists(Path.Combine(im.Dir, UsbFetch.ManifestName)));
            File.Delete(img);
        }

        /// <summary>T-U33: an update refuses to write p1 when its volume could only be dismounted, not locked; a create goes on.</summary>
        static void TLockRefused(Image small, string img, string p2)
        {
            string dd = Path.Combine(p2, UsbStick.Folder);
            byte[] s0 = ReadFile(img, 0, 512);
            string p1Sha = RangeSha(img, UsbPlan.P1Offset, SmallP1);
            UsbFileDevice dev = UsbFileDevice.Reopen(img, p2, Id("USBTEST1"));
            dev.LockFails = 1;
            UsbJobResult r = Job(UsbJobMode.UpdateSystem, dev, small, null, prog, "7.7.20", null, null).Run(CancellationToken.None);
            Expect("update: p1 in use (dismounted without a lock): refused (lock) before any write or marker, nothing changed",
                   r.Outcome == UsbJobOutcome.Failed && r.Code == "lock" && r.FailedStep == UsbJobStep.Prepare && Writes(dev) == 0 && r.Left == UsbStickState.Unchanged &&
                   !File.Exists(Path.Combine(dd, UsbStick.Marker)) && Same(ReadFile(img, 0, 512), 0, s0, 0, 512) && RangeSha(img, UsbPlan.P1Offset, SmallP1) == p1Sha &&
                   InspectFile(img, p2, true).State == UsbStickState.Ours && r.Error == L.T("usb.write.err.p1lock"), Res(r));

            string ci = Path.Combine(work, "l.img");
            UsbFileDevice cd = UsbFileDevice.Create(ci, StickBytes, Path.Combine(work, "l-p2"), Id("USBTEST1"));
            cd.LockFails = 1;
            r = Job(UsbJobMode.Create, cd, small, null, prog, "7.7.20", null, null).Run(CancellationToken.None);
            Expect("create: an old volume dismounted without a lock does not stop it (the table is zeroed first, p1 is checked before the new one)",
                   r.Outcome == UsbJobOutcome.Success && r.Left == UsbStickState.Ours, Res(r));
            File.Delete(ci);
        }

        static void TVerifyFlip(Image small)
        {
            string img = Path.Combine(work, "v.img"), p2 = Path.Combine(work, "v-p2");
            Expect("read-back: a changed byte of the gap (core.img) is caught (verify), and a create stops with no partition table (T-U33)",
                   VerifyFlipAt(small, img, p2, 512 + 7000) == "verify" && AllZero(ReadFile(img, 0, 512)));
            File.Delete(img);
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            UsbFetchOptions fo = new UsbFetchOptions(); fo.Pin = small.Pin;
            string code = null;
            using (UsbImageSet set = UsbFetch.OpenOffline(fo, small.Dir))
            {
                UsbWriteOptions o = new UsbWriteOptions();
                o.BeforeVerify = delegate
                {
                    // The stick "loses" one bit of p1 after it was written.
                    byte[] sec = new byte[512];
                    dev.ReadAt(UsbPlan.P1Offset + 12288, sec, 0, 512);
                    sec[57] ^= 0x01;
                    dev.WriteAt(UsbPlan.P1Offset + 12288, sec, 0, 512);
                };
                try { UsbWriter.Execute(dev, UsbPlan.CreatePlan(StickBytes / 512), set, UsbPlan.NewDiskSignature(), o); }
                catch (UsbWriteException ex) { code = ex.Code; }
            }
            dev.Dispose();
            Expect("read-back: a flipped bit in p1 on the stick is caught (verify); LBA 0 still zero (no table written)", code == "verify" && AllZero(ReadFile(img, 0, 512)), code);
            File.Delete(img);
        }

        /// <summary>A create (plan executed directly) whose stick loses one bit at the byte offset at, right before the read-back. The error code.</summary>
        static string VerifyFlipAt(Image small, string img, string p2, long at)
        {
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, p2, Id("USBTEST1"));
            UsbFetchOptions fo = new UsbFetchOptions(); fo.Pin = small.Pin;
            string code = null;
            using (UsbImageSet set = UsbFetch.OpenOffline(fo, small.Dir))
            {
                UsbWriteOptions o = new UsbWriteOptions();
                o.BeforeVerify = delegate
                {
                    long sec = at / 512 * 512;
                    byte[] b = new byte[512];
                    dev.ReadAt(sec, b, 0, 512);
                    b[at - sec] ^= 0x01;
                    dev.WriteAt(sec, b, 0, 512);
                };
                try { UsbWriter.Execute(dev, UsbPlan.CreatePlan(StickBytes / 512), set, UsbPlan.NewDiskSignature(), o); }
                catch (UsbWriteException ex) { code = ex.Code; }
            }
            dev.Dispose();
            return code;
        }

        static void TIdentity(Image small)
        {
            string img = Path.Combine(work, "i.img");
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, Path.Combine(work, "i-p2"), Id("USBTEST1"));
            dev.Actual = Id("OTHER");
            UsbJobResult r = Job(UsbJobMode.Create, dev, small, null, prog, "7.7.7", null, null).Run(CancellationToken.None);
            Expect("identity: another stick behind the handle is refused in step 1", r.Outcome == UsbJobOutcome.Failed && r.Code == "identity" && r.FailedStep == UsbJobStep.Check &&
                   Writes(dev) == 0 && r.Error != null && r.Error.Contains("99"), Res(r));
            File.Delete(img);

            dev = UsbFileDevice.Create(img, StickBytes, Path.Combine(work, "i-p2"), Id("USBTEST1"));
            Recorder rec = new Recorder();
            UsbFileDevice d = dev;
            rec.AfterEnd = delegate(UsbJobStep s, UsbStepEnd e) { if (s == UsbJobStep.CheckImage) d.Actual = Id("SWAPPED"); };
            r = Job(UsbJobMode.Create, dev, small, null, prog, "7.7.7", rec, null).Run(CancellationToken.None);
            Expect("identity: the stick swapped after the image check is refused before the lock and the first write", r.Outcome == UsbJobOutcome.Failed && r.Code == "identity" &&
                   Writes(dev) == 0 && Count(dev, "lock") == 0, Res(r));
            File.Delete(img);
        }

        static void TEligibility(Image small)
        {
            string img = Path.Combine(work, "e.img");
            UsbFileDevice dev = UsbFileDevice.Create(img, StickBytes, Path.Combine(work, "e-p2"), Id("USBTEST1"));
            int calls = 0;
            UsbJobResult r = Job(UsbJobMode.Create, dev, small, null, prog, "7.7.7", null, delegate
            {
                calls++;
                DiskInfo d = Disk("USB");
                if (calls > 1) d.PageFiles.Add("E:\\pagefile.sys");     // Windows started to use the disk meanwhile
                return d;
            }).Run(CancellationToken.None);
            Expect("eligibility: checked again right before writing (a page file appeared): refused, nothing written", calls == 2 && r.Outcome == UsbJobOutcome.Failed &&
                   r.Code == "eligibility" && r.FailedStep == UsbJobStep.Prepare && Writes(dev) == 0 && Count(dev, "lock") == 0 && r.Error.Contains("pagefile"), Res(r));
            File.Delete(img);
        }

        /// <summary>T-U19 (F6): the program copied to the stick is read from a handle held since the start, or checked against its first hash.</summary>
        static void TProgramFile()
        {
            string exe = Path.Combine(work, "held.exe");
            byte[] a = new byte[70000]; new Random(8).NextBytes(a);
            File.WriteAllBytes(exe, a);
            using (UsbProgramFile pf = UsbProgramFile.Open(exe, true))
            {
                bool writeRefused = false;
                try { File.WriteAllBytes(exe, new byte[10]); }
                catch (IOException) { writeRefused = true; }
                Expect("program file: held, nobody can write it", pf.IsHeld && writeRefused);
                // The updater renames the running exe: allowed; the handle still reads the program that was started.
                File.Move(exe, exe + ".old");
                File.WriteAllBytes(exe, new byte[10]);
                byte[] got = pf.ReadAll();
                Expect("program file: renamed and replaced at its path: the held bytes are copied", got.Length == a.Length && Same(got, 0, a, 0, a.Length));
            }
            File.Delete(exe); File.Delete(exe + ".old");
            File.WriteAllBytes(exe, a);
            UsbProgramFile un = UsbProgramFile.Open(exe, false);
            Expect("program file not held: the same bytes pass the hash taken at the start", !un.IsHeld && un.ReadAll().Length == a.Length);
            a[5] ^= 1; File.WriteAllBytes(exe, a);
            string code = null;
            try { un.ReadAll(); }
            catch (UsbWriteException ex) { code = ex.Code; }
            Expect("program file not held and changed since the start: refused (program)", code == "program", code);
            un.Dispose();
            File.Delete(exe);
        }

        /// <summary>T-U19 (F7, F9): p2 files through UsbFs: unbuffered read-back, atomic replace, no links.</summary>
        static void TFs()
        {
            string d = Path.Combine(work, "fs");
            Directory.CreateDirectory(d);
            string vd = VolumePath(d);
            bool ok = true;
            foreach (int n in new int[] { 0, 1, 511, 4095, 4096, 4097, (1 << 20) - 1, 1 << 20, (1 << 20) + 3, 3 * (1 << 20) + 5 })
            {
                byte[] b = new byte[n]; new Random(n).NextBytes(b);
                string f = UsbFs.Join(vd, "f" + n + ".bin");
                UsbFs.WriteReplace(f, b, CancellationToken.None);
                byte[] back = File.ReadAllBytes(Path.Combine(d, "f" + n + ".bin"));
                if (back.Length != n || !Same(back, 0, b, 0, n) || !UsbFs.ReadBackEquals(f, b, CancellationToken.None)) ok = false;
                if (n > 0)
                {
                    byte[] other = (byte[])b.Clone(); other[n - 1] ^= 1;
                    if (UsbFs.ReadBackEquals(f, other, CancellationToken.None)) ok = false;
                }
                byte[] longer = new byte[n + 1]; Buffer.BlockCopy(b, 0, longer, 0, n);
                if (UsbFs.ReadBackEquals(f, longer, CancellationToken.None)) ok = false;
            }
            Expect("fs: files written through the volume path, read back unbuffered and compared (sizes 0 .. 3 MiB + 5, aligned and not)", ok);
            string t = UsbFs.Join(vd, "t.bin");
            UsbFs.WriteReplace(t, new byte[] { 1, 2, 3 }, CancellationToken.None);
            File.SetAttributes(Path.Combine(d, "t.bin"), FileAttributes.ReadOnly);
            File.WriteAllText(Path.Combine(d, "t.bin.tmp"), "stale");
            UsbFs.WriteReplace(t, new byte[] { 4, 5 }, CancellationToken.None);
            byte[] tb = File.ReadAllBytes(Path.Combine(d, "t.bin"));
            Expect("fs: replace over an existing (read-only) file, a stale .tmp removed first, no .tmp left", tb.Length == 2 && tb[0] == 4 && !File.Exists(Path.Combine(d, "t.bin.tmp")));
            string outside = Path.Combine(work, "fs-outside");
            Directory.CreateDirectory(outside);
            MakeJunction(Path.Combine(d, "j"), outside);
            string code = null;
            try { UsbFs.EnsureDir(UsbFs.Join(vd, "j")); }
            catch (UsbWriteException ex) { code = ex.Code; }
            string code2 = null;
            try { UsbFs.WriteReplace(UsbFs.Join(vd, "j"), new byte[] { 1 }, CancellationToken.None); }
            catch (UsbWriteException ex) { code2 = ex.Code; }
            catch (Exception ex) { code2 = ex.GetType().Name; }
            Expect("fs: a junction is refused as a folder (reparse) and is not replaced; its target stays empty",
                   code == "reparse" && code2 == "reparse" && Directory.Exists(Path.Combine(d, "j")) && Directory.GetFileSystemEntries(outside).Length == 0, code + " " + code2);
            UsbFs.Delete(UsbFs.Join(vd, "j"));
            Expect("fs: deleting a junction removes the link only", !Directory.Exists(Path.Combine(d, "j")) && Directory.Exists(outside));
            bool tooBig;
            File.WriteAllBytes(Path.Combine(d, "big.json"), new byte[UsbStick.MaxSmallFile + 1]);
            Expect("fs: small reads are capped", UsbFs.ReadSmall(UsbFs.Join(vd, "big.json"), UsbStick.MaxSmallFile, out tooBig) == null && tooBig &&
                   UsbFs.ReadSmall(UsbFs.Join(vd, "none.json"), UsbStick.MaxSmallFile, out tooBig) == null && !tooBig);
            // A failure says which call and which file; the folders of the path stay out of the message.
            string msg = "";
            int err = 0;
            try { UsbFs.WriteReplace(UsbFs.Join(UsbFs.Join(vd, "no-such-folder"), "y.bin"), new byte[] { 1 }, CancellationToken.None); }
            catch (UsbFsException ex) { msg = ex.Message; err = ex.Error; }
            Expect("fs: an error names the call, the file and the Windows code, without folders",
                   err == 3 && msg.Contains("CreateFile") && msg.Contains("y.bin.tmp") && msg.Contains("3") && !msg.Contains("\\") && !msg.Contains("no-such-folder"), msg);
        }

        // ------------------------------------------------------------------ the benchmark

        /// <summary>
        /// One real create on a sparse file (every byte written, no zero skipping): p1 unpacked, hashed and written, then read back and
        /// hashed. source: a folder with usb-manifest.json, head.bin and p1.img.gz (a real release); null: a 2 GiB test image is made.
        /// </summary>
        public static int Bench(string dir, string source, Action<string> logger)
        {
            log = logger; failed = null;
            string w = Path.Combine(Path.GetFullPath(dir), "uwb" + DateTime.Now.Ticks);
            Directory.CreateDirectory(w);
            int rc = 1;
            try
            {
                UsbFetchOptions fo = new UsbFetchOptions();
                string from;
                Stopwatch sw = Stopwatch.StartNew();
                if (source != null)
                {
                    byte[] mb = File.ReadAllBytes(Path.Combine(source, UsbFetch.ManifestName));
                    Dictionary<string, object> m = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(mb));
                    fo.Pin = new UsbPin { Tag = (string)m["base"], ManifestSha256 = UsbFetch.Sha256Hex(mb), UrlPrefix = UsbFetch.DownloadPrefix, AppVersion = "99.0" };
                    from = source;
                }
                else
                {
                    Image im = MakeImage(Path.Combine(w, "img"), UsbPlanTests.TestHead(), UsbPlan.P1Bytes, 21, 64, "base-1");
                    log("made a 2 GiB test image in " + sw.ElapsedMilliseconds + " ms");
                    fo.Pin = im.Pin;
                    from = im.Dir;
                }
                sw.Restart();
                using (UsbImageSet set = UsbFetch.OpenOffline(fo, from))
                {
                    log("offline check of " + from + ": " + sw.ElapsedMilliseconds + " ms (" + Mibs(set.Manifest.P1.Size + set.Manifest.Head.Size, sw.ElapsedMilliseconds) + " MiB/s of packed files)");
                    UsbFileDevice dev = UsbFileDevice.Create(Path.Combine(w, "stick.img"), StickBytes, Path.Combine(w, "p2"), Id("BENCH"));
                    dev.SkipZero = false;
                    Dictionary<UsbPlan.StepKind, long> ms = new Dictionary<UsbPlan.StepKind, long>();
                    Stopwatch step = new Stopwatch();
                    UsbWriteOptions o = new UsbWriteOptions();
                    o.StepStarted = delegate(UsbPlan.Step s) { step.Restart(); };
                    o.StepDone = delegate(UsbPlan.Step s) { ms[s.Kind] = step.ElapsedMilliseconds; };
                    Stopwatch all = Stopwatch.StartNew();
                    try { UsbWriter.Execute(dev, UsbPlan.CreatePlan(StickBytes / 512), set, UsbPlan.NewDiskSignature(), o); }
                    finally { dev.Dispose(); }
                    long tw = ms[UsbPlan.StepKind.WriteP1], tv = ms[UsbPlan.StepKind.VerifyP1];
                    log("write p1 (gunzip + SHA-256 + write, 2 GiB): " + tw + " ms = " + Mibs(UsbPlan.P1Bytes, tw) + " MiB/s");
                    log("read back p1 (read + SHA-256, 2 GiB): " + tv + " ms = " + Mibs(UsbPlan.P1Bytes, tv) + " MiB/s");
                    log("whole plan: " + all.ElapsedMilliseconds + " ms");
                }
                rc = 0;
            }
            catch (Exception ex) { log("bench error: " + ex); }
            finally
            {
                try { Directory.Delete(w, true); } catch (Exception ex) { log("could not remove " + w + ": " + ex.Message); }
            }
            log(rc == 0 ? "bench OK" : "bench FAILED");
            return rc;
        }

        static string Mibs(long bytes, long ms) { return ms > 0 ? (bytes / 1048576.0 / (ms / 1000.0)).ToString("F0") : "-"; }
    }
}
#endif
