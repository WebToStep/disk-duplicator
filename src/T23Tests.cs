#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only: snapshots and locks of a failing source (T23). Unit checks of the grading, the plan, the lock, the
    /// re-queue of free space, and the volume bookkeeping of DiskSource with a file standing in for a volume with a snapshot.
    /// </summary>
    internal static class T23SelfTest
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        sealed class Lines
        {
            public readonly List<string> Log = new List<string>(), Warnings = new List<string>();
            public bool Has(string s) { foreach (string l in Log) if (l.Contains(s)) return true; return false; }
            public JobContext Ctx()
            {
                JobContext c = new JobContext();
                c.Cancel = CancellationToken.None;
                c.Log = delegate(string s) { Log.Add(s); };
                return c;
            }
        }

        static readonly string[] Hooks = { "DDUP_TEST_VSS", "DDUP_TEST_VSS_SNAPFILE", "DDUP_TEST_VSS_OLDFREE", "DDUP_TEST_VSS_NEWFREE", "DDUP_TEST_VSS_LOCK", "DDUP_TEST_HEALTH" };

        public static int Run(string dir, Action<string> output)
        {
            log = output; failed = null;
            L.Ru = false;       // the checks look for English text
            try
            {
                Grades();
                Plans();
                Requeue();
                LockRelease(dir);
                Bookkeeping(dir);
            }
            catch (Exception ex) { Expect("no exception: " + ex, false); }
            finally { foreach (string h in Hooks) Environment.SetEnvironmentVariable(h, null); }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        /// <summary>Rule D: which health counts as bad. Status bad, or a score below 40 (the window's red band); caution and unknown are not bad.</summary>
        static void Grades()
        {
            Expect("grade: status bad is bad", SnapshotPlan.HealthBad(2, 20) && SnapshotPlan.HealthBad(2, -1));
            Expect("grade: score below 40 is bad, whatever the status", SnapshotPlan.HealthBad(1, 39) && SnapshotPlan.HealthBad(0, 10));
            Expect("grade: score 40 and above with status ok or caution is not bad", !SnapshotPlan.HealthBad(1, 40) && !SnapshotPlan.HealthBad(1, 75) && !SnapshotPlan.HealthBad(0, 95));
            Expect("grade: unknown is not bad", !SnapshotPlan.HealthBad(-1, -1) && !SnapshotPlan.HealthBad(0, -1));
        }

        static JobSpec Spec(JobMode mode, bool resume)
        {
            JobSpec s = new JobSpec();
            s.Mode = mode; s.Source = "disk:90"; s.Target = "x"; s.Resume = resume;
            return s;
        }

        static void Plans()
        {
            DiagLog.NoteHealth(91, 2, 20);      // bad
            DiagLog.NoteHealth(92, 1, 60);      // caution
            DiagLog.NoteHealth(93, 0, 95);      // good
            DiagLog.NoteHealth(94, 1, 30);      // caution by status, red by score
            SnapshotPlan p = SnapshotPlan.For(Spec(JobMode.Clone, false), 91);
            // T26: one rule for clone and backup: a lock instead of a snapshot, a snapshot where the lock fails.
            Expect("plan: bad health, clone: locks, snapshot as the fallback, one line to the user", p.Avoid && p.Lock && p.Fallback && p.Why == "log.vss.bad");
            p = SnapshotPlan.For(Spec(JobMode.Backup, false), 91);
            Expect("plan: bad health, backup: locks too, snapshot as the fallback (T26)", p.Avoid && p.Lock && p.Fallback && p.Why == "log.vss.bad");
            p = SnapshotPlan.For(Spec(JobMode.Clone, false), 94);
            Expect("plan: a score in the red band counts as bad", p.Avoid);
            p = SnapshotPlan.For(Spec(JobMode.Clone, false), 92);
            Expect("plan: caution: as before (snapshots)", !p.Avoid && !p.Lock && p.Why == "");
            p = SnapshotPlan.For(Spec(JobMode.Clone, false), 93);
            Expect("plan: good: as before", !p.Avoid && !p.Lock && p.Why == "");
            p = SnapshotPlan.For(Spec(JobMode.Clone, false), 95);
            Expect("plan: health not read in this session: as before", !p.Avoid && !p.Lock && p.Why == "");
            JobSpec off = Spec(JobMode.Clone, false); off.Vss = false;
            p = SnapshotPlan.For(off, 91);
            Expect("plan: snapshots switched off by the user: nothing to avoid, no locks", !p.Avoid && !p.Lock);
            p = SnapshotPlan.For(Spec(JobMode.Clone, true), 95);
            Expect("plan: a resumed clone is rescue mode at once: no snapshots, locks", p.Avoid && p.Lock && !p.Fallback && p.Why == "log.vss.resume");
            p = SnapshotPlan.For(Spec(JobMode.Backup, true), 95);
            Expect("plan: resume applies to clones only", !p.Avoid);
        }

        /// <summary>Rule B: free space of the old bitmap that the new one calls used goes back to untried, each range looked up once.</summary>
        static void Requeue()
        {
            const long MiB = 1L << 20;
            RescueMap m = new RescueMap(100 * MiB);
            m.Set(0, 100 * MiB, RState.Copied);
            m.Set(10 * MiB, 10 * MiB, RState.Free);
            m.Set(40 * MiB, 5 * MiB, RState.Free);
            m.Set(60 * MiB, 1 * MiB, RState.Free);
            // "New bitmap": [15, 17) MiB and [40, 42) MiB and [60, 61) MiB are used, the rest of the free ranges stays free.
            List<long[]> used = new List<long[]>();
            used.Add(new long[] { 15 * MiB, 17 * MiB }); used.Add(new long[] { 40 * MiB, 42 * MiB }); used.Add(new long[] { 60 * MiB, 61 * MiB });
            int calls = 0;
            long n = RescueRun.Requeue(m, MiB, delegate(long a, long b)
            {
                calls++;
                List<long[]> r = new List<long[]>();
                foreach (long[] u in used) if (u[0] < b && u[1] > a) r.Add(new long[] { Math.Max(a, u[0]), Math.Min(b, u[1]) });
                return r;
            });
            Expect("requeue: bytes set back (5 MiB), one lookup per free range (3)", n == 5 * MiB && calls == 3);
            Expect("requeue: untried exactly where the new bitmap says used", m.Bytes(RState.Untried) == 5 * MiB && m.Bytes(RState.Free) == 11 * MiB && m.Count(RState.Untried) == 3);
            Expect("requeue: nothing used: nothing changes", RescueRun.Requeue(m, MiB, delegate(long a, long b) { return new List<long[]>(); }) == 0);

            // Thousands of fragments: the work grows with their number (a rescan from the start per range would be quadratic).
            long ms1, ms4, calls1, calls4;
            RequeueRun(5000, out ms1, out calls1);
            RequeueRun(20000, out ms4, out calls4);
            log("      requeue: 5000 free ranges: " + calls1 + " lookups, " + ms1 + " ms; 20000: " + calls4 + " lookups, " + ms4 + " ms");
            Expect("requeue: one lookup per free range at any size", calls1 == 5000 && calls4 == 20000);
            Expect("requeue: time grows linearly", ms4 <= 8 * ms1 + 1000);
        }

        static void RequeueRun(int n, out long ms, out long calls)
        {
            const long MiB = 1L << 20;
            RescueMap m = new RescueMap(n * 4 * MiB);
            for (long i = 0; i < n; i++)
            {
                m.Set(i * 4 * MiB, 2 * MiB, RState.Copied);
                m.Set(i * 4 * MiB + 2 * MiB, 2 * MiB, RState.Free);
            }
            long c = 0;
            Stopwatch sw = Stopwatch.StartNew();
            long back = RescueRun.Requeue(m, 0, delegate(long a, long b)
            {
                c++;
                List<long[]> r = new List<long[]>();
                r.Add(new long[] { a + MiB / 2, a + MiB });        // 0.5 MiB of each free range is used now
                return r;
            });
            sw.Stop();
            ms = sw.ElapsedMilliseconds; calls = c;
            if (back != n * (MiB / 2) || m.Bytes(RState.Untried) != back) throw new InvalidOperationException("requeue sizes differ: " + back);
        }

        static string MakeFile(string dir, string name, int mib, byte fill)
        {
            string path = Path.Combine(dir, name);
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                byte[] b = new byte[1 << 20];
                for (int i = 0; i < mib; i++)
                {
                    for (int j = 0; j < b.Length; j++) b[j] = (byte)(fill + j * 7 + i);
                    fs.Write(b, 0, b.Length);
                }
            }
            return path;
        }

        static bool OpensExclusively(string path)
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch (IOException) { return false; }
        }

        /// <summary>Rule E: the lock is released on every way a source ends, and a lock that failed holds nothing.</summary>
        static void LockRelease(string dir)
        {
            string f = MakeFile(dir, "t23lock.img", 4, 1);
            try
            {
                VolumeLock l = VolumeLock.Take(@"\\?\Volume{x}\", "T:", f);
                Expect("lock: taken on the stand-in volume, which is open meanwhile", l.Locked && !OpensExclusively(f));
                l.Dispose();
                Expect("lock: released: the file opens exclusively again", OpensExclusively(f));
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_LOCK", "fail");
                l = VolumeLock.Take(@"\\?\Volume{x}\", "T:", f);
                Expect("lock: failure reported", !l.Locked);
                l.Dispose();
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_LOCK", null);
                Expect("lock: failed lock released too", OpensExclusively(f));
            }
            finally { try { File.Delete(f); } catch (Exception) { } }
        }

        /// <summary>The bookkeeping of a volume with a snapshot that the program removes: bitmaps, mixed reading, locks, disposal.</summary>
        static void Bookkeeping(string dir)
        {
            const int Chunk = 1 << 20;
            string f = MakeFile(dir, "t23src.img", 8, 3), snap = MakeFile(dir, "t23snap.img", 8, 77);
            try
            {
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS", "1");
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_SNAPFILE", snap);
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_OLDFREE", (2 * Chunk) + ":" + (2 * Chunk));       // [2, 4) MiB free in the snapshot
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_NEWFREE", (2 * Chunk) + ":" + Chunk);            // only [2, 3) MiB free in the live volume
                byte[] a = new byte[Chunk], b = new byte[Chunk];

                // Read before and after the snapshot is removed: the volume is mixed, the data come from the right place.
                Lines lines = new Lines();
                JobSpec spec = Spec(JobMode.Clone, false);
                SnapshotPlan plan = SnapshotPlan.For(spec, -1);
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                {
                    Expect("volume: the snapshot is created and logged", lines.Has("T:") && s.UsedSnapshots && s.MixedVolumes().Count == 0);
                    Expect("volume: old bitmap: [2, 4) MiB are free, [0, 2) and [4, 8) are used",
                           s.UsedRuns(0, 8L * Chunk).Count == 2 && s.UsedRuns(0, 8L * Chunk)[0][1] == 2L * Chunk && s.UsedRuns(0, 8L * Chunk)[1][0] == 4L * Chunk);
                    Expect("volume: nothing is read from a free area", !s.ReadChunk(2L * Chunk, a, Chunk));
                    Expect("volume: read from the snapshot", s.ReadChunk(0, a, Chunk) && SameAs(snap, 0, a));
                    JobContext ctx = lines.Ctx();
                    Expect("leave: the snapshot is removed", s.LeaveSnapshots(ctx) && ctx.Warnings.Count == 0);
                    Expect("leave: a second call has nothing to do", !s.LeaveSnapshots(ctx));
                    Expect("leave: the volume is locked (log line), the file is held", lines.Has("locked until the end") && !OpensExclusively(f));
                    List<long[]> used = s.UsedRuns(0, 8L * Chunk);
                    Expect("leave: new bitmap: only [2, 3) MiB are free now", used.Count == 2 && used[0][1] == 2L * Chunk && used[1][0] == 3L * Chunk);
                    Expect("volume: read directly after removal", s.ReadChunk(4L * Chunk, b, Chunk) && SameAs(f, 4L * Chunk, b));
                    List<string> mixed = s.MixedVolumes();
                    Expect("volume: read both ways is mixed (once, by name)", mixed.Count == 1 && mixed[0] == "T:");
                }
                Expect("dispose: the lock is released with the source", OpensExclusively(f));

                // A volume read entirely one way is not mixed: only from the snapshot, and only directly.
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                {
                    s.ReadChunk(0, a, Chunk);
                    Expect("not mixed: snapshot only", s.MixedVolumes().Count == 0);
                }
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                {
                    s.LeaveSnapshots(lines.Ctx());
                    s.ReadChunk(0, a, Chunk);
                    Expect("not mixed: directly only (the snapshot was removed before the first read)", s.MixedVolumes().Count == 0 && SameAs(f, 0, a));
                }

                // Lock failure (T26: lock first): the snapshot is kept and still read, no warning, one log line, the old bitmap stays.
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_LOCK", "fail");
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                {
                    JobContext ctx = lines.Ctx();
                    s.ReadChunk(0, a, Chunk);
                    Expect("lock failure: nothing removed, no warning, one line that the snapshot is kept",
                           !s.LeaveSnapshots(ctx) && ctx.Warnings.Count == 0 && lines.Has("snapshot is kept"));
                    Expect("lock failure: the old bitmap stays", s.UsedRuns(0, 8L * Chunk)[1][0] == 4L * Chunk);
                    Expect("lock failure: still read from the snapshot, never mixed", s.ReadChunk(4L * Chunk, b, Chunk) && SameAs(snap, 4L * Chunk, b) && s.MixedVolumes().Count == 0);
                    Expect("lock failure: nothing read live without a guard", s.UnguardedWhy(true) == null);
                }
                Expect("lock failure: nothing stays open after disposal", OpensExclusively(f));

                // T26, rule D: bad health and the lock fails: a snapshot is made instead (consistent), one log line.
                Environment.SetEnvironmentVariable("DDUP_TEST_HEALTH", "bad");
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, SnapshotPlan.For(spec, -1), lines.Ctx().Log))
                {
                    Expect("health bad, lock fails: a snapshot instead, said in one line", s.UsedSnapshots && lines.Has("a snapshot of it is made instead") && s.OpenWarnings.Count == 0);
                    Expect("health bad, lock fails: read from the snapshot", s.ReadChunk(0, a, Chunk) && SameAs(snap, 0, a) && s.UnguardedWhy(true) == null);
                }
                // ... and the snapshot fails too: the 2.3.3 warning, and the volume counts as read without a guard.
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_SNAPFAIL", "1");
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, SnapshotPlan.For(spec, -1), lines.Ctx().Log))
                {
                    Expect("health bad, lock and snapshot fail: warned, read live", !s.UsedSnapshots && s.OpenWarnings.Count == 1 && s.ReadChunk(0, a, Chunk) && SameAs(f, 0, a));
                    Expect("health bad, lock and snapshot fail: may be inconsistent (also without rescue mode)", s.UnguardedWhy(false) != null && s.UnguardedWhy(false).Contains("T:"));
                }
                Environment.SetEnvironmentVariable("DDUP_TEST_HEALTH", null);
                // A healthy disk whose snapshot fails: the 2.3.3 outcome (warning only) unless the job enters rescue mode.
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                    Expect("healthy, snapshot fails: as 2.3.3 without rescue mode, counted in rescue mode", s.OpenWarnings.Count == 1 && s.UnguardedWhy(false) == null && s.UnguardedWhy(true) != null);
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_SNAPFAIL", null);
                // A resumed clone whose lock fails: warned, read live, may be inconsistent.
                lines = new Lines();
                using (DiskSource s = DiskSource.OpenFile(f, SnapshotPlan.For(Spec(JobMode.Clone, true), -1), lines.Ctx().Log))
                {
                    Expect("resume, lock fails: warned, no snapshot", !s.UsedSnapshots && s.OpenWarnings.Count == 1 && s.OpenWarnings[0].Contains("could not be locked"));
                    Expect("resume, lock fails: the live bitmap, may be inconsistent", s.UsedRuns(0, 8L * Chunk)[1][0] == 3L * Chunk && s.UnguardedWhy(false) != null);
                }
                Environment.SetEnvironmentVariable("DDUP_TEST_VSS_LOCK", null);

                // Rule D: the plan avoids snapshots: none is made, the volume is locked, its bitmap is the live one.
                Environment.SetEnvironmentVariable("DDUP_TEST_HEALTH", "bad");
                lines = new Lines();
                plan = SnapshotPlan.For(spec, -1);
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                {
                    Expect("health bad: no snapshot is made", !s.UsedSnapshots && !lines.Has("Creating a snapshot"));
                    Expect("health bad: the volume is locked instead", lines.Has("locked until the end"));
                    Expect("health bad: the live bitmap is used", s.UsedRuns(0, 8L * Chunk)[1][0] == 3L * Chunk);
                    Expect("health bad: read directly, never mixed", s.ReadChunk(0, a, Chunk) && SameAs(f, 0, a) && s.MixedVolumes().Count == 0);
                    Expect("health bad: nothing to remove in rescue mode", !s.LeaveSnapshots(lines.Ctx()));
                }
                Expect("health bad: locks released at the end", OpensExclusively(f));
                spec.Mode = JobMode.Backup;
                lines = new Lines();
                plan = SnapshotPlan.For(spec, -1);
                using (DiskSource s = DiskSource.OpenFile(f, plan, lines.Ctx().Log))
                    Expect("health bad, backup (T26): no snapshot, locked, the live bitmap", !s.UsedSnapshots && lines.Has("locked until the end") && s.UsedRuns(0, 8L * Chunk)[1][0] == 3L * Chunk && s.UnguardedWhy(false) == null);
                Expect("health bad, backup: lock released at the end", OpensExclusively(f));
            }
            finally
            {
                try { File.Delete(f); File.Delete(snap); } catch (Exception) { }
            }
        }

        static bool SameAs(string path, long offset, byte[] data)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Position = offset;
                byte[] x = new byte[data.Length];
                int got = 0;
                while (got < x.Length) { int n = fs.Read(x, got, x.Length - got); if (n <= 0) break; got += n; }
                for (int i = 0; i < x.Length; i++) if (x[i] != data[i]) return false;
                return true;
            }
        }
    }
}
#endif
