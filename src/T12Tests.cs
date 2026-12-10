#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>Test builds only: self-tests of the snapshot registry and of the cancellable retry pause. No real snapshot is made or deleted.</summary>
    internal static class T12SelfTest
    {
        static string failed;

        static void Expect(Action<string> log, string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        static string Fake(int n) { return "{00000000-0000-0000-0000-0000000000" + n.ToString("x2") + "}"; }

        static string Content(string file) { return File.Exists(file) ? File.ReadAllText(file) : ""; }

        /// <summary>The file of recorded snapshot IDs (path from DDUP_TEST_SNAPFILE), the cleanup rules, and concurrent writers.</summary>
        public static int Registry(Action<string> log)
        {
            string file = TestHooks.SnapFile;
            if (string.IsNullOrEmpty(file)) { log("selftest FAILED: DDUP_TEST_SNAPFILE is not set"); return 1; }
            try { File.Delete(file); } catch (Exception) { }
            failed = null;

            SnapshotRegistry.Add(Fake(1));
            SnapshotRegistry.Add(Fake(2));
            SnapshotRegistry.Add(Fake(1));
            Expect(log, "two IDs recorded once each", Content(file) == Fake(1) + "\r\n" + Fake(2) + "\r\n");
            SnapshotRegistry.Add("not an id' OR '1'='1");
            Expect(log, "a text that is not an ID is not recorded", Content(file) == Fake(1) + "\r\n" + Fake(2) + "\r\n");
            SnapshotRegistry.Remove(Fake(1));
            Expect(log, "removed one", Content(file) == Fake(2) + "\r\n");
            SnapshotRegistry.Remove(Fake(9));
            Expect(log, "removing an unknown ID changes nothing", Content(file) == Fake(2) + "\r\n");
            File.AppendAllText(file, "garbage line\r\n" + Fake(3) + "\r\n");
            Expect(log, "garbage lines are ignored when reading", string.Join(",", SnapshotRegistry.ReadAll().ToArray()) == Fake(2) + "," + Fake(3));

            // Cleanup deletes only what is recorded, and keeps what could not be deleted.
            List<string> asked = new List<string>();
            int n = SnapshotRegistry.Cleanup(delegate(string id)
            {
                asked.Add(id);
                return id == Fake(2) ? 1 : -1;
            });
            Expect(log, "cleanup asks about the recorded IDs only", string.Join(",", asked.ToArray()) == Fake(2) + "," + Fake(3));
            Expect(log, "cleanup counts the deleted one, keeps the failed one", n == 1 && Content(file) == Fake(3) + "\r\n");
            n = SnapshotRegistry.Cleanup(delegate(string id) { return 0; });
            Expect(log, "an ID that no longer exists is forgotten, not counted", n == 0 && Content(file).Length == 0);
            SnapshotRegistry.TakeCleaned();

            // While a snapshot is in use (this process or another one holds the mutex), the cleanup does nothing.
            SnapshotRegistry.Add(Fake(4));
            Expect(log, "no instance in use at first", !SnapshotRegistry.AnyInUse());
            SnapshotRegistry.Enter();
            int calls = 0;
            n = SnapshotRegistry.Cleanup(delegate(string id) { calls++; return 1; });
            Expect(log, "snapshot in use: cleanup leaves everything", SnapshotRegistry.AnyInUse() && n == 0 && calls == 0 && Content(file) == Fake(4) + "\r\n");
            SnapshotRegistry.Leave();
            Expect(log, "released: no longer in use", !SnapshotRegistry.AnyInUse());
            n = SnapshotRegistry.Cleanup(delegate(string id) { return 1; });
            Expect(log, "released: cleanup deletes", n == 1 && Content(file).Length == 0 && SnapshotRegistry.TakeCleaned() == 1);

            // Several threads writing at once (as several instances would): nothing lost, nothing doubled.
            Thread[] ts = new Thread[8];
            for (int t = 0; t < ts.Length; t++)
            {
                int k = t;
                ts[t] = new Thread(delegate()
                {
                    for (int i = 0; i < 15; i++)
                    {
                        string id = Fake(16 + k * 16 + i);
                        SnapshotRegistry.Add(id);
                        if (i % 3 == 0) SnapshotRegistry.Remove(id);
                    }
                });
                ts[t].Start();
            }
            foreach (Thread t in ts) t.Join();
            List<string> all = SnapshotRegistry.ReadAll();
            int want = 8 * 10;      // 15 added, those with i % 3 == 0 (5) removed
            Expect(log, "concurrent writers: " + all.Count + " recorded, " + want + " expected", all.Count == want && new List<string>(new HashSet<string>(all)).Count == want);
            try { File.Delete(file); } catch (Exception) { }

            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        /// <summary>A request that fails with a transient error for ever, with a long pause between repeats, is stopped by cancelling the job.</summary>
        public static int Retry(string path, Action<string> log)
        {
            failed = null;
            // The pause alone.
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                RawDevice.CancelToken = cts.Token;
                cts.CancelAfter(300);
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                bool cancelled = false;
                try { RawDevice.PauseFor(30000); } catch (OperationCanceledException) { cancelled = true; }
                Expect(log, "a 30 s pause ends on cancellation (" + sw.ElapsedMilliseconds + " ms)", cancelled && sw.ElapsedMilliseconds < 5000);
            }
            // A read: the test hooks (DDUP_TEST_TRANSIENT_READ, ..._TIMES, DDUP_TEST_RETRY_MS) make it fail with error 1450 and wait.
            using (CancellationTokenSource cts = new CancellationTokenSource())
            using (RawDevice d = RawDevice.OpenRead(path))
            {
                RawDevice.CancelToken = cts.Token;
                cts.CancelAfter(300);
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                bool cancelled = false, other = false;
                try { d.ReadAt(0, new byte[4096], 0, 4096); }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception) { other = true; }
                Expect(log, "a read that keeps failing transiently stops on cancellation (" + sw.ElapsedMilliseconds + " ms)", cancelled && !other && sw.ElapsedMilliseconds < 5000);
            }
            RawDevice.CancelToken = CancellationToken.None;
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
    }
}
#endif
