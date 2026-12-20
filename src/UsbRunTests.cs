#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// T-U33, test builds only: console output that can never block the caller. Lines are queued and written by a background thread;
    /// when the console is paused (QuickEdit selection, Ctrl+S, a full pipe) only that thread waits. Past MaxQueued lines new ones are
    /// dropped for the console (the log file has them all) and a count of the dropped lines is written once the console moves again.
    /// </summary>
    internal sealed class ConsoleQueue
    {
        public const int MaxQueued = 10000;
        readonly Queue<string> q = new Queue<string>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly ManualResetEvent idle = new ManualResetEvent(true);
        int dropped;

        public ConsoleQueue()
        {
            Thread t = new Thread(Pump);
            t.IsBackground = true;
            t.Name = "console";
            t.Start();
        }

        /// <summary>Queues the line and returns at once.</summary>
        public void Post(string line)
        {
            lock (q)
            {
                if (q.Count >= MaxQueued) { dropped++; return; }
                q.Enqueue(line);
                idle.Reset();
            }
            wake.Set();
        }

        /// <summary>Waits at most ms for the queued lines to reach the console. True when they did.</summary>
        public bool Drain(int ms) { return idle.WaitOne(ms); }

        void Pump()
        {
            while (true)
            {
                string line = null;
                int lost = 0;
                lock (q)
                {
                    if (q.Count > 0) line = q.Dequeue();
                    else if (dropped > 0) { lost = dropped; dropped = 0; }
                    else { idle.Set(); }
                }
                if (line == null && lost == 0) { wake.WaitOne(); continue; }
                try { Console.WriteLine(line ?? "(" + lost + " lines not shown here; they are in the log file)"); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// T-U17, test builds only (build\test-usb.ps1): the bootable USB job on a real disk, normally a VHD the script made.
    ///   usb-run &lt;create|updatesystem|updateprogram|inspect&gt; &lt;diskNumber&gt; &lt;offlineFolder&gt; [--cancel-at &lt;step&gt;[:&lt;MiB&gt;]] [--stall &lt;s&gt;] --log &lt;file&gt;
    /// runs UsbJob exactly as the window does (same spec, same checks; the image comes from the offline folder). Exit code: 0 success,
    /// 1 failure, 2 cancelled (also 2 for bad arguments; the first line of the log says "usage"), 4 stalled (T-U32, see below).
    /// T-U32, the no-progress watchdog: every 5 s a line "WATCH ..." (step, bytes of the step, bytes read and written on the disk, the
    /// last disk or file operation). When nothing moves for --stall seconds (default 120; 0 turns it off) the log gets "STALL ..." lines
    /// (the step, the last log line, the last operation with its offset and whether it is still running, the managed stack of the job
    /// thread, every thread of the process with its wait reason), then CancelSynchronousIo is tried on the job thread (is the stuck
    /// request cancellable at all?), then "RESULT Outcome=Stalled" and the process exits with code 4, so the test script goes on.
    /// Cancel rule: --cancel-at 5 cancels the job when step 5 (WriteSystem) has written 256 MiB, which is inside the 2 GiB write of p1,
    /// after sector 0 was zeroed (create) or the marker was written (update); --cancel-at 5:700 after 700 MiB. For every other step
    /// the job is cancelled when the step starts. inspect prints UsbStick.Inspect of the disk (the folder is not used; pass any text).
    /// Environment (read here, never in the release exe):
    ///   DDUP_TEST_USB_PIN_TAG, DDUP_TEST_USB_PIN_SHA256   the pin of the release to use (the tag and the SHA-256 of its usb-manifest.json)
    ///   DDUP_TEST_USB_APPVERSION                          the version of the program as the pin and stick.json see it
    ///   DDUP_TEST_USB_ALLOW_VHD=1                         UsbPlan.Check accepts the bus "VHD" as well as "USB" (every other rule stays)
    /// Output lines: "STEP n Name start|Done|Skipped|Failed|Cancelled", "INSPECT State=..", "RESULT Outcome=.. Code=.. Left=..".
    /// </summary>
    internal static class UsbRunTests
    {
        public static int Run(List<string> pos, Action<string> log)
        {
            // pos[0] = usb-run; the rest: mode, disk, folder, and --cancel-at with its value (unknown options stay in the list)
            string mode = null, diskText = null, folder = null, cancelAt = null, stallText = null;
            for (int i = 1; i < pos.Count; i++)
            {
                if (pos[i] == "--cancel-at" && i + 1 < pos.Count) cancelAt = pos[++i];
                else if (pos[i] == "--stall" && i + 1 < pos.Count) stallText = pos[++i];
                else if (mode == null) mode = pos[i].ToLowerInvariant();
                else if (diskText == null) diskText = pos[i];
                else if (folder == null) folder = pos[i];
                else { log("usage: extra argument " + pos[i]); return 2; }
            }
            int number;
            if (mode == null || diskText == null || !int.TryParse(diskText, NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
                (mode != "inspect" && folder == null && mode != "updateprogram"))
            {
                log("usage: usb-run <create|updatesystem|updateprogram|inspect> <diskNumber> <offlineFolder> [--cancel-at <step>[:<MiB>]] [--stall <seconds>] --log <file>");
                return 2;
            }
            int cancelStep = 0;
            long cancelBytes = 0;
            if (cancelAt != null && !ParseCancel(cancelAt, out cancelStep, out cancelBytes)) { log("usage: bad --cancel-at " + cancelAt); return 2; }
            int stallSeconds = 120;
            if (stallText != null && !ParseStall(stallText, out stallSeconds)) { log("usage: bad --stall " + stallText); return 2; }

            DiskInfo disk = null;
            foreach (DiskInfo d in DiskEnumerator.List()) if (d.Number == number) disk = d;
            if (disk == null) { log("disk " + number + " not found"); return 1; }

            if (mode == "inspect")
            {
                UsbStickInfo si = UsbStick.Inspect(disk);
                log("INSPECT State=" + si.State + " Base=" + (si.Base ?? "-") + " App=" + (si.App ?? "-") + " Lang=" + (si.Lang ?? "-") +
                    " Created=" + (si.Created ?? "-") + " CanUpdate=" + si.CanUpdate + " CanUpdateProgram=" + si.CanUpdateProgram);
                return 0;
            }

            UsbJobMode m;
            if (mode == "create") m = UsbJobMode.Create;
            else if (mode == "updatesystem") m = UsbJobMode.UpdateSystem;
            else if (mode == "updateprogram") m = UsbJobMode.UpdateProgram;
            else { log("usage: unknown mode " + mode); return 2; }

            UsbJobSpec spec = new UsbJobSpec();
            spec.Mode = m; spec.Disk = disk; spec.Identity = DiskIdentity.Of(disk);
            // as the window: the offline source is not used by the update of the program files
            if (m != UsbJobMode.UpdateProgram && !string.IsNullOrEmpty(folder)) spec.OfflinePaths = new string[] { folder };
            string ver = Environment.GetEnvironmentVariable("DDUP_TEST_USB_APPVERSION");
            if (!string.IsNullOrEmpty(ver)) spec.AppVersion = ver;
            UsbFetchOptions fo = PinOptions();
            if (fo != null) spec.Fetch = fo;

            CancellationTokenSource cts = new CancellationTokenSource();
            UsbJob job = new UsbJob(spec);
            Watch w = new Watch();
            job.Log = delegate(string s) { w.LastLog = s; Interlocked.Increment(ref w.Lines); log("LOG " + s); };
            job.StepStarted = delegate(UsbJobStep s)
            {
                w.Step = (int)s;
                Interlocked.Exchange(ref w.Done, 0);
                log("STEP " + (int)s + " " + s + " start");
                if (cancelStep == (int)s && cancelBytes == 0) { log("CANCEL at the start of step " + (int)s); cts.Cancel(); }
            };
            job.StepEnded = delegate(UsbJobStep s, UsbStepEnd how) { log("STEP " + (int)s + " " + s + " " + how); };
            job.Progress = delegate(UsbJobProgress p)
            {
                Interlocked.Exchange(ref w.Done, p.Done);
                Interlocked.Exchange(ref w.Total, p.Total);
                if (cancelStep == (int)p.Step && cancelBytes > 0 && p.Done >= cancelBytes && !cts.IsCancellationRequested)
                {
                    log("CANCEL in step " + (int)p.Step + " after " + (p.Done >> 20) + " MiB");
                    cts.Cancel();
                }
            };
            w.JobThread = Thread.CurrentThread;
            w.JobThreadId = GetCurrentThreadId();
            Thread dog = null;
            if (stallSeconds > 0)
            {
                dog = new Thread(delegate() { Watchdog(w, stallSeconds, log); });
                dog.IsBackground = true;
                dog.Start();
            }
            UsbJobResult r = job.Run(cts.Token);
            w.Stop.Set();
            if (dog != null) dog.Join(3000);
            log("RESULT Outcome=" + r.Outcome + " Code=" + (r.Code ?? "-") + " Left=" + r.Left + " FailedStep=" + (int)r.FailedStep +
                " Elapsed=" + (int)r.Elapsed.TotalSeconds + "s");
            if (r.Error != null) log("ERROR " + r.Error);
            return r.Outcome == UsbJobOutcome.Success ? 0 : r.Outcome == UsbJobOutcome.Cancelled ? 2 : 1;
        }

        /// <summary>"5" or "5:256": the step, and the MiB of that step after which the job is cancelled (default for step 5: 256; others: at the start).</summary>
        internal static bool ParseCancel(string s, out int step, out long bytes)
        {
            step = 0; bytes = 0;
            string[] p = s.Split(':');
            if (p.Length > 2 || !int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1 || step > 9) return false;
            long mib;
            if (p.Length == 2)
            {
                if (!long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out mib) || mib < 1) return false;
                bytes = mib << 20;
            }
            else if (step == (int)UsbJobStep.WriteSystem) bytes = 256L << 20;
            return true;
        }

        /// <summary>"120": seconds without any progress before the watchdog stops the run; 0 turns it off; at most a day.</summary>
        internal static bool ParseStall(string s, out int seconds)
        {
            return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds >= 0 && seconds <= 86400;
        }

        // ------------------------------------------------------------------------------------------ T-U32: the watchdog

        /// <summary>The exit code of a run the watchdog stopped.</summary>
        public const int StalledExit = 4;

        sealed class Watch
        {
            public volatile int Step;
            public long Done, Total, Lines;
            public volatile string LastLog;
            public Thread JobThread;
            public uint JobThreadId;
            public readonly ManualResetEvent Stop = new ManualResetEvent(false);
        }

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelSynchronousIo(IntPtr thread);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        const uint THREAD_TERMINATE = 0x0001;

        static string MiB(long b) { return (b >> 20) + " MiB"; }

        /// <summary>
        /// Once a second: has anything moved (an operation started or ended, bytes read or written, progress of the step, a new step,
        /// a log line)? A "WATCH" line every 5 s. Nothing for stallSeconds: Stalled (never returns).
        /// </summary>
        static void Watchdog(Watch w, int stallSeconds, Action<string> log)
        {
            Stopwatch clock = Stopwatch.StartNew();
            string last = null;
            long moved = 0, nextWatch = 5000;
            while (!w.Stop.WaitOne(1000))
            {
                UsbIoTrace.Snap io = UsbIoTrace.Take();
                long now = clock.ElapsedMilliseconds;
                string sig = io.Ops + "/" + io.Bytes + "/" + Interlocked.Read(ref w.Done) + "/" + w.Step + "/" + Interlocked.Read(ref w.Lines);
                if (sig != last) { last = sig; moved = now; }
                if (now >= nextWatch)
                {
                    nextWatch += 5000;
                    log("WATCH " + now / 1000 + " s, step " + w.Step + ", " + MiB(Interlocked.Read(ref w.Done)) + " of " + MiB(Interlocked.Read(ref w.Total)) +
                        ", disk " + MiB(io.Bytes) + " in " + (io.Ops + 1) / 2 + " operations, last: " + io + (now - moved >= 10000 ? ", nothing moved for " + (now - moved) / 1000 + " s" : ""));
                }
                if (now - moved >= stallSeconds * 1000L)
                {
                    if (w.Stop.WaitOne(0)) return;
                    Stalled(w, stallSeconds, clock, log);
                }
            }
        }

        static void Stalled(Watch w, int stallSeconds, Stopwatch clock, Action<string> log)
        {
            UsbIoTrace.Snap io = UsbIoTrace.Take();
            log("STALL nothing moved for " + stallSeconds + " s (no-progress watchdog of the test build)");
            log("STALL step " + w.Step + " " + (UsbJobStep)w.Step + ", " + Interlocked.Read(ref w.Done) + " of " + Interlocked.Read(ref w.Total) + " bytes of the step");
            log("STALL last log line: " + (w.LastLog ?? "-"));
            log("STALL last disk or file operation: " + io + "; " + (io.Ops + 1) / 2 + " operations and " + io.Bytes + " bytes read or written so far");
            log("STALL managed stack of the job thread (native id " + w.JobThreadId + "):");
            foreach (string line in StackOf(w.JobThread)) if (line.Trim().Length > 0) log("STALL   " + line.Trim());
            try
            {
                foreach (ProcessThread t in Process.GetCurrentProcess().Threads)
                {
                    string wait = "-";
                    try { if (t.ThreadState == System.Diagnostics.ThreadState.Wait) wait = t.WaitReason.ToString(); } catch (Exception) { }
                    string cpu = "?";
                    try { cpu = ((long)t.TotalProcessorTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture); } catch (Exception) { }
                    log("STALL thread " + t.Id + ((uint)t.Id == w.JobThreadId ? " (job)" : "") + ": " + t.ThreadState + ", wait " + wait + ", cpu " + cpu + " ms");
                }
            }
            catch (Exception ex) { log("STALL threads could not be listed: " + ex.Message); }
            // Can the stuck request be cancelled at all? (Tells whether a Cancel button could get the product out of it.)
            IntPtr h = OpenThread(THREAD_TERMINATE, false, w.JobThreadId);
            if (h == IntPtr.Zero) log("STALL OpenThread failed: error " + Marshal.GetLastWin32Error());
            else
            {
                bool ok = CancelSynchronousIo(h);
                int err = ok ? 0 : Marshal.GetLastWin32Error();
                CloseHandle(h);
                log("STALL CancelSynchronousIo on the job thread: " + (ok ? "a pending request was cancelled" : "error " + err + (err == 1168 ? " (no synchronous request pending)" : "")));
                long ops = io.Ops;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 10000 && UsbIoTrace.Take().Ops == ops) Thread.Sleep(200);
                UsbIoTrace.Snap after = UsbIoTrace.Take();
                log("STALL after the cancel (10 s at most): " + (after.Ops != ops ? "the job moved on, last: " + after : "still stuck, last: " + after));
            }
            log("RESULT Outcome=Stalled Code=stall Left=Unknown FailedStep=" + w.Step + " Elapsed=" + (int)clock.Elapsed.TotalSeconds + "s");
            log("ERROR no progress for " + stallSeconds + " s; the run was stopped by the watchdog");
            Environment.Exit(StalledExit);
        }

/// <summary>
        /// usb-run-stalltest: the watchdog itself, without a disk. The calling thread blocks in a read of a pipe nobody writes to (a
        /// synchronous request that can be cancelled); after 3 s the watchdog must write its STALL lines, cancel the read and end the
        /// process with code 4. Any other ending is a failure.
        /// </summary>
        public static int StallTest(Action<string> log)
        {
            Watch w = new Watch();
            w.JobThread = Thread.CurrentThread;
            w.JobThreadId = GetCurrentThreadId();
            w.Step = (int)UsbJobStep.WriteSystem;
            Thread dog = new Thread(delegate() { Watchdog(w, 3, log); });
            dog.IsBackground = true;
            dog.Start();
            using (System.IO.Pipes.AnonymousPipeServerStream srv = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In))
            using (System.IO.Pipes.AnonymousPipeClientStream cli = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, srv.ClientSafePipeHandle))
            {
                UsbIoTrace.Begin("stalltest: read of a pipe nobody writes to", 0, 1);
                try { srv.Read(new byte[1], 0, 1); log("stalltest: the read returned"); }
                catch (Exception ex) { log("stalltest: the read ended with " + ex.GetType().Name); }
                finally { UsbIoTrace.End(0); }
            }
            Thread.Sleep(30000);
            log("stalltest FAILED: the watchdog did not end the process");
            return 1;
        }

#pragma warning disable 618     // Thread.Suspend and StackTrace(Thread, bool): the only way to see another thread's stack on .NET 4
        /// <summary>The managed stack of a thread that is not the caller, taken on a helper thread (5 s at most).</summary>
        static string[] StackOf(Thread t)
        {
            string[] result = null;
            Thread helper = new Thread(delegate()
            {
                bool suspended = false;
                try
                {
                    t.Suspend();
                    suspended = true;
                    result = new StackTrace(t, false).ToString().Split('\n');
                }
                catch (Exception ex) { result = new string[] { "(no stack: " + ex.GetType().Name + ": " + ex.Message + ")" }; }
                finally { if (suspended) { try { t.Resume(); } catch (Exception) { } } }
            });
            helper.IsBackground = true;
            helper.Start();
            if (!helper.Join(5000)) return new string[] { "(the stack could not be taken within 5 s)" };
            return result ?? new string[0];
        }
#pragma warning restore 618

        /// <summary>The pin from the environment, or null when no variable is set (the default pin stays).</summary>
        internal static UsbFetchOptions PinOptions()
        {
            string tag = Environment.GetEnvironmentVariable("DDUP_TEST_USB_PIN_TAG");
            string sha = Environment.GetEnvironmentVariable("DDUP_TEST_USB_PIN_SHA256");
            string ver = Environment.GetEnvironmentVariable("DDUP_TEST_USB_APPVERSION");
            if (string.IsNullOrEmpty(tag) && string.IsNullOrEmpty(sha) && string.IsNullOrEmpty(ver)) return null;
            UsbFetchOptions fo = new UsbFetchOptions();
            UsbPin pin = new UsbPin();
            pin.Tag = !string.IsNullOrEmpty(tag) ? tag : UsbFetch.DefaultPin.Tag;
            pin.ManifestSha256 = !string.IsNullOrEmpty(sha) ? sha.Trim().ToLowerInvariant() : UsbFetch.DefaultPin.ManifestSha256;
            pin.UrlPrefix = UsbFetch.DefaultPin.UrlPrefix;
            pin.AppVersion = !string.IsNullOrEmpty(ver) ? ver : null;
            fo.Pin = pin;
            return fo;
        }

        static DiskInfo Disk(string bus, long size, int sector)
        {
            DiskInfo d = new DiskInfo();
            d.Number = 9; d.Model = "Test"; d.Serial = "T1"; d.Bus = bus; d.Size = size; d.SectorSize = sector; d.ProtectionKnown = true;
            return d;
        }

        /// <summary>usb-run-selftest: the hooks themselves (no disk is opened).</summary>
        public static int SelfTest(Action<string> log)
        {
            string failed = null;
            Action<string, bool> check = delegate(string name, bool ok) { if (!ok && failed == null) failed = name; };
            string[] names = { "DDUP_TEST_USB_ALLOW_VHD", "DDUP_TEST_USB_PIN_TAG", "DDUP_TEST_USB_PIN_SHA256", "DDUP_TEST_USB_APPVERSION" };
            string[] saved = new string[names.Length];
            for (int i = 0; i < names.Length; i++) { saved[i] = Environment.GetEnvironmentVariable(names[i]); Environment.SetEnvironmentVariable(names[i], null); }
            try
            {
                long gb8 = 8L << 30;
                UsbPlan.Context ctx = new UsbPlan.Context();
                check("VHD refused without the switch", UsbPlan.Check(Disk("VHD", gb8, 512), ctx).Codes.Contains("bus"));
                check("USB accepted", UsbPlan.Check(Disk("USB", gb8, 512), ctx).Ok);
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_ALLOW_VHD", "1");
                check("VHD accepted with the switch", UsbPlan.Check(Disk("VHD", gb8, 512), ctx).Ok);
                check("SATA still refused with the switch", UsbPlan.Check(Disk("SATA", gb8, 512), ctx).Codes.Contains("bus"));
                check("4 GiB VHD still too small", UsbPlan.Check(Disk("VHD", 4L << 30, 512), ctx).Codes.Contains("small"));
                check("4096-byte sectors still refused", UsbPlan.Check(Disk("VHD", gb8, 4096), ctx).Codes.Contains("sector"));
                DiskInfo sys = Disk("VHD", gb8, 512); sys.IsSystem = true;
                check("system disk still refused", UsbPlan.Check(sys, ctx).Codes.Contains("system"));
                DiskInfo unk = Disk("VHD", gb8, 512); unk.ProtectionKnown = false;
                check("unknown protection still refused", UsbPlan.Check(unk, ctx).Codes.Contains("protection-unknown"));
                UsbPlan.Context tmp = new UsbPlan.Context(); tmp.TempDisks.Add(9);
                check("temp disk still refused", UsbPlan.Check(Disk("VHD", gb8, 512), tmp).Codes.Contains("temp"));
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_ALLOW_VHD", "0");
                check("switch value 0 is off", UsbPlan.Check(Disk("VHD", gb8, 512), ctx).Codes.Contains("bus"));
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_ALLOW_VHD", null);

                check("no pin variables: default pin", PinOptions() == null);
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_PIN_TAG", "base-9");
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_PIN_SHA256", new string('A', 64));
                Environment.SetEnvironmentVariable("DDUP_TEST_USB_APPVERSION", "9.9.9");
                UsbFetchOptions fo = PinOptions();
                check("pin from the environment", fo != null && fo.Pin.Tag == "base-9" && fo.Pin.ManifestSha256 == new string('a', 64) && fo.Pin.AppVersion == "9.9.9");
                check("the default pin itself is not changed", UsbFetch.DefaultPin.Tag != "base-9" && UsbFetch.DefaultPin.AppVersion == null);

                int s; long b;
                check("cancel 5", ParseCancel("5", out s, out b) && s == 5 && b == (256L << 20));
                check("cancel 5:700", ParseCancel("5:700", out s, out b) && s == 5 && b == (700L << 20));
                check("cancel 3 at the start", ParseCancel("3", out s, out b) && s == 3 && b == 0);
                check("cancel 0 refused", !ParseCancel("0", out s, out b));
                check("cancel x refused", !ParseCancel("x", out s, out b));
                check("cancel 5:0 refused", !ParseCancel("5:0", out s, out b));
                int st;
                check("stall 120", ParseStall("120", out st) && st == 120);
                check("stall 0 turns the watchdog off", ParseStall("0", out st) && st == 0);
                check("stall -1 and x refused", !ParseStall("-1", out st) && !ParseStall("x", out st) && !ParseStall("86401", out st));
            }
            finally { for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]); }
            if (failed != null) { log("selftest FAILED: " + failed); return 1; }
            log("selftest OK");
            return 0;
        }
    }
}
#endif
