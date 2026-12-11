#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>Test builds only: the rescue copy (T22). Passes, skip sizes, budget, the cursor, the map file, markers, map folder.</summary>
    internal static class T22SelfTest
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        /// <summary>A source in memory: bytes are (offset * 7) &amp; 255, bad ranges fail with error 23 and a chosen duration.</summary>
        sealed class FakeSource : IRescueSource
        {
            public readonly List<long[]> Bad = new List<long[]>();     // { start, end, ms }
            public readonly List<long[]> Reads = new List<long[]>();   // { offset, length }
            public long Free0 = -1, Free1 = -1;                         // a free span (reads return false when wholly inside)
            public bool Record = true;
            public int AnswerMs;                                        // T26: how long the question after each failure "takes"
            public bool Read(long off, byte[] buf, int bo, int n)
            {
                if (Record) Reads.Add(new long[] { off, n });
                foreach (long[] b in Bad)
                    if (off < b[1] && off + n > b[0]) throw new MediaErrorException(23, off, (int)b[2], AnswerMs, null);
                if (off >= Free0 && off + n <= Free1) return false;
                for (int i = 0; i < n; i++) buf[bo + i] = (byte)((off + i) * 7);
                return true;
            }
            public int SectorSize { get { return 512; } }
        }

        static JobContext Ctx()
        {
            JobContext c = new JobContext();
            c.Cancel = CancellationToken.None;
            c.Log = delegate(string s) { };
            return c;
        }

        public static int Run(string dir, Action<string> output)
        {
            log = output; failed = null;
            try
            {
                MapBasics();
                Passes();
                BudgetZero();
                SlowSectors();
                Cursor();
                MapFile();
                Token();
                Markers();
                Folder(dir);
                T29SelfTest.Run(Expect);        // T29: audit A3
                T30SelfTest.Run(Expect);        // T30: audit A4
            }
            catch (Exception ex) { Expect("no exception: " + ex, false); }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void MapBasics()
        {
            RescueMap m = new RescueMap(100);
            m.Set(10, 10, RState.Copied); m.Set(20, 10, RState.Copied); m.Set(50, 5, RState.Bad);
            Expect("map: neighbours merge", m.RangeCount == 5 && m.Bytes(RState.Copied) == 20 && m.Count(RState.Copied) == 1);
            m.Set(0, 100, RState.Free);
            Expect("map: overwrite all", m.RangeCount == 1 && m.Bytes(RState.Free) == 100 && m.Bytes(RState.Bad) == 0 && m.Count(RState.Bad) == 0);
            m.Set(30, 5, RState.Bad); m.Set(35, 5, RState.Unread);
            List<long[]> l = m.Losses();
            Expect("map: losses merged", l.Count == 1 && l[0][0] == 30 && l[0][1] == 10);
            long a, b;
            Expect("map: next", m.Next(RState.Unread, 0, out a, out b) && a == 35 && b == 40);
        }

        static void Passes()
        {
            const long MiB = 1L << 20;
            long size = 64 * MiB;
            FakeSource s = new FakeSource();
            s.Bad.Add(new long[] { 10 * MiB + 100 * 1024, 10 * MiB + 132 * 1024, 5 });       // 32 KiB bad, quick failures
            RescueMap map = new RescueMap(size);
            Dictionary<long, byte[]> got = new Dictionary<long, byte[]>();
            long written = 0;
            RescueSink sink = delegate(long o, byte[] buf, int bo, int n) { written += n; byte[] c = new byte[n]; Buffer.BlockCopy(buf, bo, c, 0, n); got[o] = c; };
            RescueJob rj = new RescueJob(s, map, Ctx(), 60000);
            rj.Pass1(sink, new byte[Engine.ChunkSize]);
            // chunk 10 MiB.. fails; skip 1 MiB follows; the rest is read.
            Expect("pass 1: failed chunk and 1 MiB skip unread", map.Bytes(RState.Unread) == Engine.ChunkSize + MiB && map.Count(RState.Unread) == 1);
            Expect("pass 1: never reads the skipped area", !s.Reads.Exists(delegate(long[] r) { return r[0] >= 10 * MiB + Engine.ChunkSize && r[0] < 10 * MiB + Engine.ChunkSize + MiB; }));
            s.Reads.Clear();
            rj.Pass2(sink);
            Expect("pass 2: trims both edges", map.Bytes(RState.Unread) <= 2 * RescueJob.Piece && map.Bytes(RState.Unread) > 0);
            rj.Pass3(sink);
            Expect("pass 3: exactly the bad sectors are bad", map.Bytes(RState.Bad) == 32 * 1024 && map.Bytes(RState.Unread) == 0 && map.Bytes(RState.Untried) == 0);
            Expect("pass 3: everything else copied", map.Bytes(RState.Copied) == size - 32 * 1024);

            // Skip size doubles and resets (T26: while time is left; budget 0 skips 64 MiB at once, see BudgetZero).
            FakeSource s2 = new FakeSource();
            RescueMap m2 = new RescueMap(2048 * MiB);
            RescueJob j2 = new RescueJob(s2, m2, Ctx(), 600000);
            StringBuilder seq = new StringBuilder();
            for (int i = 0; i < 9; i++) seq.Append(j2.SkipAfter(i * 100 * MiB) / MiB).Append(' ');
            Expect("skip: 1 MiB doubling to 64 MiB (" + seq.ToString().Trim() + ")", seq.ToString() == "1 2 4 8 16 32 64 64 64 ");
            FakeSource s3 = new FakeSource();
            s3.Bad.Add(new long[] { 0, 1, 1 }); s3.Bad.Add(new long[] { 4 * MiB + 1, 4 * MiB + 2, 1 }); s3.Bad.Add(new long[] { 20 * MiB, 20 * MiB + 1, 1 });
            RescueMap m3 = new RescueMap(40 * MiB);
            RescueJob j3 = new RescueJob(s3, m3, Ctx(), 600000);
            j3.Pass1(delegate(long o, byte[] b, int bo, int n) { }, new byte[Engine.ChunkSize]);
            // failure at 0 -> skip 1 MiB (1..2); failure at 4 MiB -> skip 2 MiB (5..7); 8 MiB good from 7 to 15+ resets; failure at 20 -> skip 1 MiB.
            List<long[]> u = m3.Ranges(RState.Unread, 0, m3.Size);
            Expect("skip: reset after 8 MiB without errors", u.Count == 3 && u[2][0] == 20 * MiB && u[2][1] - u[2][0] == 2 * MiB);
        }

        static void BudgetZero()
        {
            FakeSource s = new FakeSource();
            s.Bad.Add(new long[] { 3L << 20, (3L << 20) + 512, 5 });
            RescueMap m = new RescueMap(8L << 20);
            RescueJob j = new RescueJob(s, m, Ctx(), 0);
            RescueSink sink = delegate(long o, byte[] b, int bo, int n) { };
            j.Pass1(sink, new byte[Engine.ChunkSize]);
            int reads = s.Reads.Count;
            j.Pass2(sink); j.Pass3(sink);
            Expect("budget 0: passes 2 and 3 read nothing", s.Reads.Count == reads && m.Bytes(RState.Unread) > 0);
            RescueResult r = j.Result();
            Expect("budget 0: unread counted as time-limit loss", r.BudgetBytes == m.Bytes(RState.Unread) && r.BadBytes == 0 && r.HasLoss);

            // A small budget runs out in pass 2.
            FakeSource s2 = new FakeSource();
            s2.Bad.Add(new long[] { 1L << 20, 3L << 20, 400 });
            RescueMap m2 = new RescueMap(8L << 20);
            RescueJob j2 = new RescueJob(s2, m2, Ctx(), 1000);
            j2.Pass1(sink, new byte[Engine.ChunkSize]); j2.Pass2(sink); j2.Pass3(sink);
            Expect("budget: stops once used up", j2.SpentMs >= 1000 && j2.SpentMs < 3000 && m2.Bytes(RState.Unread) > 0);

            // T26 (F7): budget 0: every failure of pass 1 skips 64 MiB at once.
            const long MiB = 1L << 20;
            FakeSource s3 = new FakeSource();
            RescueMap m3 = new RescueMap(2048 * MiB);
            RescueJob j3 = new RescueJob(s3, m3, Ctx(), 0);
            StringBuilder seq = new StringBuilder();
            for (int i = 0; i < 4; i++) seq.Append(j3.SkipAfter(i * 100 * MiB) / MiB).Append(' ');
            Expect("budget 0: every skip is 64 MiB (" + seq.ToString().Trim() + ")", seq.ToString() == "64 64 64 64 ");

            // The time to ask the device after a failure counts: failures of 10 ms that take 500 ms to ask about use up 1.5 s.
            FakeSource s4 = new FakeSource();
            s4.AnswerMs = 490;
            s4.Bad.Add(new long[] { 0, 1L << 30, 10 });         // every read fails
            RescueMap m4 = new RescueMap(1024 * MiB);
            RescueJob j4 = new RescueJob(s4, m4, Ctx(), 1500);
            j4.Pass1(sink, new byte[Engine.ChunkSize]);
            // 1st failure at 0 (spent 500): skip 1 MiB; 2nd (1000): skip 2; 3rd (1500, used up): from here every skip is 64 MiB.
            List<long[]> u = m4.Ranges(RState.Unread, 0, m4.Size);
            Expect("answer time counted: " + j4.SpentMs + " ms after " + s4.Reads.Count + " failures", j4.SpentMs == 500L * s4.Reads.Count);
            Expect("budget used up in pass 1: later failures skip 64 MiB (" + s4.Reads.Count + " reads for 1 GiB)", s4.Reads.Count <= 3 + 1024 / 64 + 1 && m4.Bytes(RState.Untried) == 0);
            Expect("budget used up: passes 2 and 3 read nothing more", Pass23Reads(j4, s4) == 0);
            // Without the answer time the same budget lasts for 150 failures.
            FakeSource s5 = new FakeSource();
            s5.Bad.Add(new long[] { 0, 1L << 30, 10 });
            RescueJob j5 = new RescueJob(s5, new RescueMap(1024 * MiB), Ctx(), 1500);
            j5.Pass1(sink, new byte[Engine.ChunkSize]);
            Expect("answer time 0: the budget lasts longer (" + s5.Reads.Count + " reads)", s5.Reads.Count > s4.Reads.Count);
        }

        static int Pass23Reads(RescueJob j, FakeSource s)
        {
            int before = s.Reads.Count;
            RescueSink sink = delegate(long o, byte[] b, int bo, int n) { };
            j.Pass2(sink); j.Pass3(sink);
            return s.Reads.Count - before;
        }

        static void SlowSectors()
        {
            FakeSource s = new FakeSource();
            s.Bad.Add(new long[] { 1L << 20, (1L << 20) + 4096, 3500 });      // failures take 3.5 s: no sector reads
            RescueMap m = new RescueMap(2L << 20);
            m.Set(0, 2L << 20, RState.Copied);
            m.Set(1L << 20, RescueJob.Piece, RState.Unread);
            RescueJob j = new RescueJob(s, m, Ctx(), 600000);
            j.Pass3(delegate(long o, byte[] b, int bo, int n) { });
            Expect("pass 3: slow failure marks the piece bad without sector reads", s.Reads.Count == 1 && m.Bytes(RState.Bad) == RescueJob.Piece);
        }

        static void Cursor()
        {
            // Thousands of fragments (copied, free, untried) with every read failing: pass 1 must not rescan the map from its start.
            // The work for 4x the fragments must grow about 4x (quadratic: 16x).
            long ms1, ms4, steps1, steps4, ranges1, ranges4;
            bool left1 = CursorRun(5000, out ms1, out steps1, out ranges1), left4 = CursorRun(20000, out ms4, out steps4, out ranges4);
            log("      cursor: " + ranges1 + " ranges: " + steps1 + " scan steps, " + ms1 + " ms; " + ranges4 + " ranges: " + steps4 + " scan steps, " + ms4 + " ms");
            Expect("cursor: scan steps grow linearly", steps4 <= 5 * steps1 && steps4 <= 3 * ranges4);
            Expect("cursor: time grows linearly", ms4 <= 8 * ms1 + 1000);
            Expect("cursor: nothing left untried", !left1 && !left4);
        }

        static bool CursorRun(int n, out long ms, out long steps, out long ranges)
        {
            const long MiB = 1L << 20;
            FakeSource s = new FakeSource();
            s.Record = false;
            long size = n * 4 * MiB;
            RescueMap m = new RescueMap(size);
            for (long i = 0; i < n; i++)
            {
                m.Set(i * 4 * MiB + MiB, MiB, RState.Copied);
                m.Set(i * 4 * MiB + 3 * MiB, 512, RState.Free);
            }
            s.Bad.Add(new long[] { 0, size, 1 });       // every read fails
            RescueJob j = new RescueJob(s, m, Ctx(), 0);
            m.ScanSteps = 0;
            Stopwatch sw = Stopwatch.StartNew();
            j.Pass1(delegate(long o, byte[] b, int bo, int k) { }, new byte[Engine.ChunkSize]);
            sw.Stop();
            ms = sw.ElapsedMilliseconds; steps = m.ScanSteps; ranges = m.RangeCount;
            return m.Bytes(RState.Untried) != 0;
        }

        static void MapFile()
        {
            RescueSession s = new RescueSession();
            s.Size = 10L << 20; s.Token = RescueSession.NewToken();
            s.SourceKey = "disk|S1|M|1"; s.TargetKey = "disk|S2|M|2";
            RescueMap m = new RescueMap(s.Size);
            m.Set(0, 1L << 20, RState.Copied); m.Set(2L << 20, 4096, RState.Bad); m.Set(3L << 20, 1L << 20, RState.Free); m.Set(5L << 20, 100, RState.Unread);
            byte[] head = new byte[s.Size < Engine.ChunkSize ? s.Size : Engine.ChunkSize];
            string text = s.MapText("stopped", m, head, 1, "4096:abc;");
            string path = Path.Combine(Path.GetTempPath(), "ddup-t22-" + Guid.NewGuid().ToString("N") + ".map");
            try
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
                string st, prob;
                RescueSession r = RescueSession.Load(path, out st, out prob);
                Expect("map file: parsed", r != null && st == "stopped" && prob == null);
                StringBuilder a = new StringBuilder(), b = new StringBuilder();
                m.Write(a); if (r != null) r.Map.Write(b);
                Expect("map file: ranges round trip", a.ToString() == b.ToString());
                Expect("map file: header round trip", r != null && r.Token == s.Token && r.SourceKey == s.SourceKey && r.TargetKey == s.TargetKey && r.HeadMode == 1 && r.Samples == "4096:abc;");
                // T26 (F3): the mixed volumes round trip; a map without the key whose first run used snapshots counts as mixed.
                Expect("map file: no mixed volumes", r != null && r.Mixed.Count == 0);
                s.Mixed.Add("T:"); s.Mixed.Add("at offset 1 MB");
                File.WriteAllText(path, s.MapText("stopped", m, head, 1, ""), new UTF8Encoding(false));
                r = RescueSession.Load(path, out st, out prob);
                Expect("map file: mixed volumes round trip", r != null && r.Mixed.Count == 2 && r.Mixed[0] == "T:" && r.Mixed[1] == "at offset 1 MB");
                s.Mixed.Clear(); s.Snapshots = true;
                string old = s.MapText("stopped", m, head, 1, "");
                old = old.Replace("source-mixed=\n", "");
                File.WriteAllText(path, old, new UTF8Encoding(false));
                r = RescueSession.Load(path, out st, out prob);
                Expect("map file: an older map that used snapshots counts as mixed", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown);
                s.Snapshots = false;
                File.WriteAllText(path, s.MapText("stopped", m, head, 1, "").Replace("source-mixed=\n", ""), new UTF8Encoding(false));
                r = RescueSession.Load(path, out st, out prob);
                Expect("map file: an older map without snapshots is not mixed", r != null && r.Mixed.Count == 0);
                File.WriteAllText(path, text.Replace("100 unread", "99 unread"), new UTF8Encoding(false));
                Expect("map file: damaged ranges refused", RescueSession.Load(path, out st, out prob) == null && prob != null);
            }
            finally { try { File.Delete(path); } catch (Exception) { } }
        }

        static void Token()
        {
            string t = RescueSession.NewToken();
            byte[] sec = RescueSession.TokenSector(t, 4096);
            Expect("token: random 64 hex", t.Length == 64 && t != RescueSession.NewToken());
            Expect("token: no boot signature", sec.Length == 4096 && sec[510] == 0 && sec[511] == 0);
            bool parts = true;
            for (int i = 446; i < 510; i++) if (sec[i] != 0) parts = false;
            Expect("token: no partition entries", parts);
        }

        static void Markers()
        {
            string a = "C:=usn:1:100:x|D:=ntfs:y:5:6";
            Expect("markers: same", SourceMarkers.Diff(a, a) == null);
            Expect("markers: usn moved", SourceMarkers.Diff(a, "C:=usn:1:200:x|D:=ntfs:y:5:6") != null);
            Expect("markers: journal recreated", SourceMarkers.Diff(a, "C:=usn:2:100:x|D:=ntfs:y:5:6") != null);
            Expect("markers: volume gone", SourceMarkers.Diff(a, "C:=usn:1:100:x") != null);
            Expect("markers: unknown before is not compared", SourceMarkers.Diff("C:=?", "C:=usn:1:1:x") == null);
            // T26 (F10): what the diagnostic log gets holds no marker values and no volume GUID names.
            string g = @"\\?\Volume{12345678-aaaa-bbbb-cccc-1234567890ab}\";
            string d = SourceMarkers.Diff(g + "=usn:77AA:7771234:SER1|D:=ntfs:SER2:5:6", g + "=usn:77AA:8881234:SER1|D:=ntfs:SER2:5:6");
            Expect("markers: the diff names no values, no GUID (" + d + ")", d != null && !d.Contains("77AA") && !d.Contains("SER1") && !d.Contains("12345678") && !d.Contains("7771234") && !d.Contains("8881234"));
            d = SourceMarkers.Diff("D:=ntfs:SER2:5:6", "D:=ntfs:SER2:5:7");
            Expect("markers: a letter stays readable (" + d + ")", d != null && d.Contains("D:") && !d.Contains("SER2"));
            string sum = SourceMarkers.Summary(g + "=usn:77AA:100:SER1|D:=ntfs:SER2:5:6");
            Expect("markers: summary is a count and a hash (" + sum + ")", sum.StartsWith("2 volumes, hash ") && !sum.Contains("SER") && !sum.Contains("77AA"));
            Expect("markers: merge keeps known on ?", SourceMarkers.Merge(a, "C:=?|D:=ntfs:y:5:7") == "C:=usn:1:100:x|D:=ntfs:y:5:7");
        }

        static void Folder(string dir)
        {
            Expect("map folder: file source rejects nothing", DiagLog.RejectOnDisk(-1) == null);
            if (string.IsNullOrEmpty(dir)) return;
            FileLocation.Where w = FileLocation.DisksOf(dir);
            if (!w.Known || w.Disks.Count == 0) { log("      map folder: disks of " + dir + " not known; skipped"); return; }
            Func<string, bool> rej = DiagLog.RejectOnDisk(w.Disks[0]);
            Expect("map folder: a folder on the source disk is rejected", rej(dir));
            Expect("map folder: a folder not yet created on the source disk is rejected", rej(Path.Combine(dir, "not-there\\deeper")));
            Expect("map folder: a folder on another disk is kept", !DiagLog.RejectOnDisk(9999)(dir));
        }
    }
}
#endif
