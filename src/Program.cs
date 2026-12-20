using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;

namespace DiskDuplicator
{
    internal static class Program
    {
#if OLDVERSION
        public const string Version = "1.9.0";      // test builds only: lets the updater be tried against a real release
#else
        public const string Version = "2.5.3";
#endif
        public static bool Demo, DemoUpdate, DemoUpdating, DemoOptions, DemoDonate, DemoSpace, DemoParts, DemoPartsMore;
        public static string DemoUsb;           // the bootable USB page in a screenshot: choose, confirm, run, done, failed, update (and space, cancelled); null elsewhere
        public static bool DemoStage;           // screenshot of the run screen during stage 1 of a restore with a check first
        public static string DemoFit = "";      // T-S01 screenshot of the size line of a smaller target: "shrink" or "shrinkmove"
        public static string DemoRun = "";      // screenshot of the run screen: "", "verifyok", "verifyfail", "report...", "rescue", "rescuedone", "resume" or "resumechanged"

        public static bool IsAdmin()
        {
            using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        static MainUi Ui;
        static string openedImage;
        static int crashDepth;

        /// <summary>
        /// An unhandled exception. A local copy is always written. Then, by SendReports: never = nothing more; always = send
        /// (on the window thread in the background; elsewhere the process may be dying, so the report goes to the outbox and is sent at the next start);
        /// ask = the error text with a Yes/No question.
        /// </summary>
        static void OnCrash(Exception ex, bool onUiThread)
        {
            if (Interlocked.Increment(ref crashDepth) > 3) return;      // a crash inside the crash handler
            try
            {
                Stats.Crash(ex);        // T27: the type only; a no-op unless statistics are on
                if (!onUiThread) Stats.Flush(2000);      // the process may be dying: up to 2 seconds
                ErrorReport r = null;
                string how = "never";
                try
                {
                    MainUi u = Ui;
                    List<string> paths = new List<string>();
                    if (openedImage != null) paths.Add(openedImage);
                    if (u != null) paths.AddRange(u.KnownPaths);
                    r = ErrorReport.FromCrash(ex, u != null ? u.KnownDisks : null, paths, u != null ? u.KnownSecrets : null);
                    r.SaveLocal();
                    how = ErrorReport.SendReports;
                }
                catch (Exception) { }

                bool send = r != null && how == "always";
                if (r != null && how == "ask")
                    send = MessageBox.Show(ex.Message + "\n\n" + L.T("rep.ask"), "Disk Duplicator", MessageBoxButton.YesNo, MessageBoxImage.Error,
                                           MessageBoxResult.No) == MessageBoxResult.Yes;       // No is the default: Enter does not send
                else if (onUiThread)
                    MessageBox.Show(ex.Message, "Disk Duplicator", MessageBoxButton.OK, MessageBoxImage.Error);
                if (!send) return;
                // No network on the crash path: the report is queued and goes at the next start (once per error per process).
                r.QueueOnly();
            }
            catch (Exception) { }
            finally { Interlocked.Decrement(ref crashDepth); }
        }

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetErrorMode(1);
            AppDomain.CurrentDomain.ProcessExit += delegate { DiagLog.Close(); };       // the window closed during a job: keep the tail
            SnapshotRegistry.CleanupInBackground();       // T12: snapshots that an earlier run left behind (administrator only, quiet)

            // One existing .ddup file as the only argument ("Open with", or dropped on the exe) opens the window, not the command line.
            string openImage = null;
            if (args.Length == 1 && args[0].EndsWith(".ddup", StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(args[0])) openImage = Path.GetFullPath(args[0]); }
                catch (Exception) { }
            }
            if (openImage == null && args.Length > 0 && args[0] != "--screenshot")
            {
                int rc = Cli.Run(args);
                Stats.FlushAtExit();        // T27: an event still on its way gets up to 2 seconds
                return rc;
            }

            // The window always runs elevated: without administrator rights Windows refuses raw disk access.
            if ((args.Length == 0 || openImage != null) && !IsAdmin())
            {
                try
                {
                    System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location);
                    if (openImage != null) psi.Arguments = "\"" + openImage + "\"";     // the full path, so the elevated copy finds it
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception)
                {
                    MessageBox.Show(L.T("err.admin"), "Disk Duplicator", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return 0;
            }

            Application app = new Application();
            openedImage = openImage;
            app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                DiagLog.Crash(e.Exception, "Dispatcher", false);
                OnCrash(e.Exception, true);
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                DiagLog.Crash(e.ExceptionObject, "AppDomain", true);
                Exception ex = e.ExceptionObject as Exception;
                if (ex != null) OnCrash(ex, false);
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += delegate(object s, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
            {
                e.SetObserved();
                Exception ex = e.Exception != null ? e.Exception.GetBaseException() : null;
                // not on the finalizer thread: the question may wait for the user
                if (ex != null) DiagLog.Crash(ex, "UnobservedTask", false);
                if (ex != null) { Thread t = new Thread(delegate() { OnCrash(ex, false); }); t.IsBackground = true; t.Start(); }
            };
            // --screenshot <file.png> [backup|restore|clone|verify|run|health|partitions|usb] [en|ru]
            if (openImage == null && args.Length > 3) L.Ru = args[3] == "ru";
            Demo = args.Length > 0 && openImage == null;
            DemoUpdate = Demo && args.Length > 4 && args[4] == "update" && args[2] != "usb";
            DemoUpdating = Demo && args.Length > 4 && args[4] == "updating";
            DemoOptions = Demo && args.Length > 4 && args[4] == "options";
            DemoDonate = Demo && args.Length > 4 && args[4] == "donate";
            DemoSpace = Demo && args.Length > 4 && args[4] == "space";
            DemoParts = Demo && args.Length > 2 && args[2] == "partitions";
            DemoUsb = Demo && args.Length > 2 && args[2] == "usb" ? (args.Length > 4 ? args[4] : "choose") : null;
            DemoPartsMore = DemoParts && args.Length > 4 && args[4] == "more";
            DemoStage = Demo && args.Length > 4 && args[4] == "stage1";
            if (Demo && args.Length > 4 && args[4].StartsWith("shrink")) DemoFit = args[4];
            if (Demo && args.Length > 4 && (args[4].StartsWith("verify") || args[4].StartsWith("report") || args[4].StartsWith("rescue") || args[4].StartsWith("resume"))) DemoRun = args[4];
            Updater.CleanupOld();
            if (!Demo) ErrorReport.SendOutboxInBackground();        // reports that could not be sent last time
            if (!Demo) UsbStartup.Run();        // T-U19: the running exe held for the boot stick; leftover temporary folders removed in the background
            MainUi ui = new MainUi();
            Ui = ui;
            if (!Demo) ui.StartStats();         // T27: the start ping
            if (openImage != null) ui.OpenImage(openImage, false);
            else if (args.Length > 1)
            {
                string view = args.Length > 2 ? args[2] : "backup";
                JobMode m;
                if (view == "health") ui.SelectHealth();
                else if (view == "partitions") ui.SelectPartitions();
                else if (view == "usb") ui.SelectUsb();
                else if (view != "run" && Enum.TryParse(view, true, out m)) ui.SelectMode(m);
                ui.ScreenshotAndExit(Path.GetFullPath(args[1]), view == "run");
            }
            app.Run(ui.Window);
            Stats.FlushAtExit();
            return 0;
        }
    }

    /// <summary>
    /// Command line, for scripting and tests:
    ///   list
    ///   health
    ///   update [check]
    ///   backup  &lt;disk:N|file&gt; &lt;image.ddup&gt; [password] [--no-compress] [--no-vss] [--no-smart]
    ///   restore &lt;image.ddup&gt; &lt;disk:N|file&gt; [password] [--verify-write] --yes
    ///   clone   &lt;disk:N|file&gt; &lt;disk:N|file&gt; [--no-vss] [--no-smart] [--verify-write] [--resume | --resume-changed] --yes
    ///   verify  &lt;image.ddup&gt; [password]
    /// password: --password-env NAME (environment variable), --password-stdin (one line from standard input), or
    /// --password P (kept for compatibility; visible to other processes, so it prints a warning). Only one of them.
    /// Common: --log &lt;file&gt;, --lang en|ru, --send-report (send an error report if the command fails). --no-stats (no anonymous usage statistics in this run;
    /// DISKDUPLICATOR_NO_STATS=1 turns them off always; the Options setting applies to the command line too).
    /// Rescue mode (clone and backup of a disk that has read errors; automatic): --rescue-budget N = minutes for reading damaged areas again, all
    /// passes together (default 30, 0 = one pass only). Clone only: --resume continues an interrupted rescue copy of the same source to the same
    /// target (nothing is written unless every check passes; do not open the volumes of the target disk before that); --resume-changed does so
    /// also when the source was written to since (the copy may then be inconsistent).
    /// Exit code 0 on success, also when the job finished with warnings (they are listed at the end of the output); 1 on an error; 2 on wrong
    /// arguments; 3 when the job finished but data could not be read or the copy may be inconsistent (the output says "Finished with data loss"
    /// instead of "OK", and the areas are listed).
    /// </summary>
    internal static class Cli
    {
        /// <summary>Hidden command: checks the health score formula on synthetic reports (no hardware needed).</summary>
        static int HealthSelfTest(Action<string> log)
        {
            string[] names = new string[9];
            int[] want = new int[9];
            HealthReport[] reps = new HealthReport[9];
            for (int i = 0; i < reps.Length; i++) reps[i] = new HealthReport();

            names[0] = "good disk, no counters"; want[0] = 100; reps[0].Status = 0;
            names[1] = "hdd 2 pending, caution"; want[1] = 75; reps[1].Status = 1; reps[1].Pending = 2;
            names[2] = "nvme 1 media error, caution"; want[2] = 75; reps[2].Status = 1; reps[2].NvmeMedia = 1;
            names[3] = "ssd life 55, good"; want[3] = 55; reps[3].Status = 0; reps[3].Life = 55;
            names[4] = "100 reallocated, bad"; want[4] = 35; reps[4].Status = 2; reps[4].Realloc = 100;
            names[5] = "unknown status"; want[5] = -1; reps[5].Status = -1; reps[5].Life = 50;
            names[6] = "1 reallocated, good"; want[6] = 95; reps[6].Status = 0; reps[6].Realloc = 1;
            names[7] = "bad, nothing else"; want[7] = 35; reps[7].Status = 2;
            names[8] = "ssd life 0"; want[8] = 0; reps[8].Status = 1; reps[8].Life = 0;

            string failed = null;
            for (int i = 0; i < reps.Length; i++)
            {
                Health.ComputeScore(reps[i]);
                log(names[i] + ": " + reps[i].Score);
                if (reps[i].Score != want[i] && failed == null) failed = "selftest FAILED: " + names[i] + " expected " + want[i] + " got " + reps[i].Score;
            }
            // colour bands
            if (failed == null && (Health.Band(80) != 0 || Health.Band(79) != 1 || Health.Band(40) != 1 || Health.Band(39) != 2 || Health.Band(-1) != -1))
                failed = "selftest FAILED: colour bands expected 0/1/1/2/-1";
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        /// <summary>A failed command: the report is always saved locally and sent only with --send-report (then it goes to the outbox if sending fails),
        /// never when SendReports is never.</summary>
        static void ReportFailure(Exception err, JobSpec spec, JobContext ctx, List<string> logLines, bool send, Action<string> log)
        {
            try
            {
                List<string> lines;
                lock (logLines) lines = new List<string>(logLines);
                double progress = ctx != null && ctx.Total > 0 ? (double)ctx.Done / ctx.Total : -1;
                // the disks of disk:N endpoints, and every other disk listed, only to scrub their labels and serial numbers
                List<DiskInfo> disks = null;
                if (Jobs.IsDisk(spec.Source) || Jobs.IsDisk(spec.Target))
                    try { disks = DiskEnumerator.List(); } catch (Exception) { }
                ErrorReport r = ErrorReport.FromJob(err, spec, null, null, null, null, lines, ctx != null ? ctx.Phase : -1, progress,
                                                    disks, ctx != null ? ctx.Secrets : null);
                r.SaveLocal();
                if (!send) return;
                string id = r.SendOrQueue(10000);
                if (r.Outcome == "refused" || r.Outcome == "duplicate") return;
                log(id != null ? L.F("rep.sent", id) : L.T("rep.queued"));
            }
            catch (Exception) { }
        }

        /// <summary>The longest the command line waits for the health of the source disk before a job; after that the job goes on without it.</summary>
        const int HealthWaitMs = 5000;

        /// <summary>
        /// T24: the window reads the health of every disk when it shows the list; a command-line job did not, so the rule "bad
        /// health: no snapshots" (T23, rule D) and the space needed by rescue mode could not apply there. Before a backup or a clone
        /// of a physical disk the health is now read once, as the window reads it (Health.ReadAll), for at most a few seconds; a
        /// failure or a timeout only means it stays unknown (behaviour as before). Never throws.
        /// T26 (F11): read only when it can change the job: snapshots are on and would be made (not --no-vss, not a resumed clone,
        /// which never makes them), and the source is a physical disk. Health.ReadAll is the only public way to read it (it reads
        /// every disk; Health has no call for one disk). It runs on a thread of its own; after the 5 s cap that thread is aborted
        /// instead of waited for: waiting could hang the job behind a drive that does not answer, while an abort takes effect at the
        /// latest when the pending request returns, so no further SMART query is started while the job runs.
        /// </summary>
        static void ReadSourceHealth(JobSpec spec)
        {
            if (spec.Mode != JobMode.Backup && spec.Mode != JobMode.Clone) return;
            if (!spec.Vss || (spec.Mode == JobMode.Clone && spec.Resume))
            {
                DiagLog.Info("health of the source disk: not read for the command line (" + (!spec.Vss ? "snapshots are off" : "a resumed clone makes no snapshots") + ")");
                return;
            }
            try
            {
#if VERIFYTEST
                // Test builds: DDUP_TEST_CLI_HEALTH=bad|caution|ok|none is what the command line "reads" for any source (none: nothing).
                string t = Environment.GetEnvironmentVariable("DDUP_TEST_CLI_HEALTH");
                if (!string.IsNullOrEmpty(t))
                {
                    if (t != "none")
                    {
                        spec.HealthRead = true;
                        spec.HealthStatus = t == "bad" ? 2 : t == "caution" ? 1 : 0;
                        spec.HealthScore = t == "bad" ? 20 : t == "caution" ? 60 : 95;
                        DiagLog.Info("test hook: the command line read the health of the source: " + t);
                    }
                    else DiagLog.Info("test hook: the health of the source cannot be read");
                    return;
                }
#endif
                if (!Jobs.IsDisk(spec.Source)) return;
                int n;
                if (!int.TryParse(spec.Source.Substring(5), out n)) return;
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                List<HealthReport> result = null;
                Exception error = null;
                Thread reader = new Thread(delegate()
                {
                    try { result = Health.ReadAll(); }
                    catch (ThreadAbortException) { }
                    catch (Exception ex) { error = ex; }
                });
                reader.IsBackground = true;
                reader.Start();
                if (!reader.Join(HealthWaitMs))
                {
                    try { reader.Abort(); } catch (Exception) { }
                    DiagLog.Warn("health of the source disk: no answer within " + HealthWaitMs + " ms; the reading is stopped and the job goes on with health unknown");
                    return;
                }
                if (error != null) { DiagLog.Warn("health of the source disk could not be read: " + error.Message + "; it stays unknown"); return; }
                if (result == null) return;
                foreach (HealthReport r in result)
                {
                    if (r.Disk == null || r.Disk.Number != n) continue;
                    DiagLog.NoteHealth(n, r.Status, r.Score);
                    spec.HealthRead = true; spec.HealthStatus = r.Status; spec.HealthScore = r.Score;
                    DiagLog.Info("health of the source disk " + n + " read for the command line in " + sw.ElapsedMilliseconds + " ms: status " + r.Status + ", score " + r.Score);
                    return;
                }
                DiagLog.Info("health of the source disk " + n + ": the disk is not in the health list; it stays unknown");
            }
            catch (Exception ex) { DiagLog.Warn("health of the source disk could not be read: " + ex.Message + "; it stays unknown"); }
        }

        public static int Run(string[] args)
        {
            List<string> pos = new List<string>();
            string password = null, logPath = null, passwordEnv = null, argError = null;
            bool sendReport = false, yes = false, compress = true, vss = true, smart = true, growDisk = true, shutdown = false, verifyWrite = false, checkFirst = false;
            bool passwordArg = false, passwordStdin = false;
            bool diagOpen = false;
            string passwordFrom = null;
            bool resume = false, resumeChanged = false;     // T22
            bool noStats = false;       // T27
            int rescueBudget = 30;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--password" && i + 1 < args.Length) { password = args[++i]; passwordArg = true; }
                else if (a == "--password-env" && i + 1 < args.Length) passwordEnv = args[++i];
                else if (a == "--password-stdin") passwordStdin = true;
                else if (a == "--log" && i + 1 < args.Length) logPath = args[++i];
                else if (a == "--lang" && i + 1 < args.Length) L.Ru = args[++i] == "ru";
                else if (a == "--yes") yes = true;
                else if (a == "--send-report") sendReport = true;
                else if (a == "--no-stats") noStats = true;        // T27
                else if (a == "--no-compress") compress = false;
                else if (a == "--no-vss") vss = false;
                else if (a == "--no-smart") smart = false;
                else if (a == "--no-grow") growDisk = false;
                else if (a == "--shutdown") shutdown = true;
                else if (a == "--verify-write") verifyWrite = true;
                else if (a == "--check-first") checkFirst = true;      // T11
                else if (a == "--resume") resume = true;                // T22
                else if (a == "--resume-changed") { resume = true; resumeChanged = true; }
                else if (a == "--rescue-budget")
                {
                    int m;
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out m) && m <= 100000) { rescueBudget = m; i++; }
                    else argError = "--rescue-budget: " + L.T("cli.rescue");
                }
                else pos.Add(a);
            }
            Stats.Configure(noStats);
            passwordFrom = passwordArg ? "argument" : passwordEnv != null ? "environment" : passwordStdin ? "stdin" : null;
            // T13: the password from an environment variable or from standard input, so it is not on the command line.
            // Standard input is read before the console is attached, while it is still the pipe or file the caller gave.
            if ((passwordArg ? 1 : 0) + (passwordEnv != null ? 1 : 0) + (passwordStdin ? 1 : 0) > 1) argError = L.T("cli.pwdmany");
            else if (passwordEnv != null)
            {
                password = Environment.GetEnvironmentVariable(passwordEnv);
                if (string.IsNullOrEmpty(password)) argError = L.F("cli.pwdenv", passwordEnv);
            }
            else if (passwordStdin)
            {
                try { password = Console.In.ReadLine(); } catch (Exception) { password = null; }
                if (password != null) password = password.TrimEnd('\r', '\n');
                if (string.IsNullOrEmpty(password)) argError = L.T("cli.pwdstdin");
            }

            Native.AttachConsole(-1);
            StreamWriter logFile = logPath != null ? new StreamWriter(logPath, false, new System.Text.UTF8Encoding(false)) : null;
            List<string> logLines = new List<string>();     // for the error report
            JobSpec failedSpec = null;
            JobContext failedCtx = null;
            Action<string> log = delegate(string line)
            {
                try { Console.WriteLine(line); } catch (Exception) { }
                lock (logLines) logLines.Add(line);
                if (logFile != null) lock (logFile) { logFile.WriteLine(line); logFile.Flush(); }
            };
#if VERIFYTEST
            // T-U33: usb-run (build\test-usb.ps1 reads its --log file). A console with text selected (QuickEdit) blocks WriteConsole until
            // the selection ends; with the console first, the job thread (holding the stick's volume locks) and the watchdog both
            // stopped inside Console.WriteLine. Here the file is written first and the console gets the line from a background thread.
            ConsoleQueue usbConsole = null;
            if (pos.Count > 0 && string.Equals(pos[0], "usb-run", StringComparison.OrdinalIgnoreCase))
            {
                usbConsole = new ConsoleQueue();
                log = delegate(string line)
                {
                    lock (logLines) logLines.Add(line);
                    if (logFile != null) lock (logFile) { logFile.WriteLine(line); logFile.Flush(); }
                    usbConsole.Post(line);
                };
            }
#endif

            try
            {
                if (argError != null) { log(argError); return 2; }
                if (passwordArg) log(L.T("cli.pwdvisible"));
                string cmd = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                if (cmd == "list")
                {
                    foreach (DiskInfo d in DiskEnumerator.List())
                    {
                        log(d.Title + "  |  " + d.Subtitle + (d.IsSystem ? "  |  " + d.Badge : ""));
                        foreach (VolumeInfo v in d.Volumes)
                            log("    " + (v.Letters.Length > 0 ? v.Letters : "--") + "  " + v.FileSystem + "  " + Fmt.Size(v.Length) + "  " + v.Label);
                    }
                    return 0;
                }

                if (cmd == "update")
                {
                    UpdateInfo u = Updater.Check();
                    if (u == null) { log(L.F("upd.uptodate", Program.Version)); return 0; }
                    log(L.F("upd.available", u.Version));
                    if (pos.Count > 1 && pos[1] == "check") return 0;
                    Updater.Apply(u, null);
                    log(L.F("upd.installed", u.Version));
                    return 0;
                }
                if (cmd == "health")
                {
                    foreach (HealthReport r in Health.ReadAll())
                    {
                        log(r.Disk.Title + "  |  " + Health.StatusText(r.Status) + "  |  " + r.Kind + "  " + r.Disk.Bus + "  FW " + r.Firmware);
                        log("    " + L.T("m.temp") + ": " + (r.Temp >= 0 ? r.Temp + " C" : "-") + "   " + L.T("m.hours") + ": " + Health.HoursText(r.Hours) +
                            "   " + L.T("m.cycles") + ": " + (r.Cycles >= 0 ? r.Cycles.ToString() : "-") +
                            (r.Life >= 0 ? "   " + L.T("m.life") + ": " + r.Life + "%" : "") + (r.Written >= 0 ? "   " + L.T("m.written") + ": " + Fmt.Size(r.Written) : ""));
                        foreach (string n in r.Notes) log("    ! " + n);
                        foreach (HealthAttr a in r.Attrs) log("    " + (a.State > 0 ? "*" : " ") + " " + string.Join("  |  ", a.Cells));
                    }
                    return 0;
                }

                if (cmd == "health-selftest") return HealthSelfTest(log);
#if VERIFYTEST
                if (cmd == "stats-selftest") return T27SelfTest.Run(log);       // T27
                if (cmd == "diaglog-selftest" && pos.Count == 2) return DiagLog.SelfTest(pos[1], log);       // T20
                // T9, test builds only: disk identity rules, and the physical disks a path is stored on (read-only queries).
                if (cmd == "identity-selftest") return DiskIdentity.SelfTest(log);
                if (cmd == "snapreg-selftest") return T12SelfTest.Registry(log);       // T12
                if (cmd == "retry-selftest" && pos.Count == 2) return T12SelfTest.Retry(pos[1], log);
                if (cmd == "kdf-selftest") return Kdf.SelfTest(log);     // T13
                if (cmd == "io-selftest") return T21SelfTest.Run(pos.Count == 2 ? pos[1] : null, log);     // T21
                if (cmd == "rescue-selftest") return T22SelfTest.Run(pos.Count == 2 ? pos[1] : null, log);     // T22
                if (cmd == "vss-selftest" && pos.Count == 2) return T23SelfTest.Run(pos[1], log);     // T23
                if (cmd == "backuprescue-selftest" && pos.Count == 2) return T24SelfTest.Run(pos[1], log);     // T24
                if (cmd == "part-selftest") return PartLayoutTests.Run(log);       // T15: partition layout parser on synthetic images
                if (cmd == "plan-selftest") return PartPlanTests.Run(log);         // T16: capabilities, planner, Dry Run, Safety on synthetic layouts
                if (cmd == "usb-selftest") return UsbPlan.SelfTest(log);           // T-U12: boot stick eligibility, sector 0, write plans
                if (cmd == "pipeline-selftest" && pos.Count == 2) return P2SelfTest.Run(pos[1], log);     // P2
                if (cmd == "usb-fetch-selftest" && pos.Count == 2) return UsbFetch.SelfTest(pos[1], log);     // T-U13
                if (cmd == "usb-fetch-bench" && pos.Count == 2) return UsbFetch.Bench(pos[1], log);          // T-U13: gzip decompression speed
                if (cmd == "usb-write-selftest" && pos.Count == 2) return UsbWriteTests.Run(pos[1], log);     // T-U14: writer and job on a sparse file
                if (cmd == "usb-run") return UsbRunTests.Run(pos, log);                // T-U17: the job on a real disk (VHD), for build\test-usb.ps1
                if (cmd == "usb-run-selftest") return UsbRunTests.SelfTest(log);       // T-U17: the hooks of usb-run
                if (cmd == "usb-run-stalltest") return UsbRunTests.StallTest(log);     // T-U32: the no-progress watchdog of usb-run (exit 4)
                if (cmd == "usb-write-bench" &&(pos.Count == 2 || pos.Count == 3)) return UsbWriteTests.Bench(pos[1], pos.Count == 3 ? pos[2] : null, log);     // T-U14
                if (cmd == "shrink-selftest") return ShrinkTests.Run(log);         // T-S01: planner, tables, runlists, metadata
                if (cmd == "volume-shrink" && pos.Count == 3) return VolumeShrink.TestCommand(pos[1], long.Parse(pos[2]), yes, log);     // T-S02: test VHD only
                if (cmd == "shrink-info" && pos.Count >= 2) return ShrinkTests.Info(pos[1], pos.Count >= 3 ? long.Parse(pos[2]) : 0, log);     // T-S01
                if (cmd == "where" && pos.Count == 2)
                {
                    FileLocation.Where w = FileLocation.DisksOf(pos[1]);
                    w.Disks.Sort();
                    log("known=" + w.Known + " share=" + w.LocalShare + " remote=" + w.Remote + " disks=" + string.Join(",", w.Disks));
                    return 0;
                }
                // T11: protection flags of the real disks of this machine (read-only queries).
                if (cmd == "protect-selftest") return Protect.SelfTest(log);
#endif
                if (cmd == "estimate" && pos.Count == 2)
                {
                    // Upper bound of the image size of a disk or file, as the backup screen shows it. Not mentioned in the usage line on purpose.
                    Space.SizeEstimate e = Space.Estimate(pos[1], vss, smart && vss, 4000);
                    if (e == null) { log(L.F("err.nodisk", pos[1])); return 1; }
                    log(L.F("log.estimate", Fmt.Size(e.Used), Fmt.Size(e.Expected(compress))));
                    log("data=" + e.Used + " expected=" + e.Expected(compress) + " samples=" + e.Samples);
                    return 0;
                }
                if (cmd == "report-selftest") return ErrorReport.SelfTest(log);
                if (cmd == "report-url") { log("report url: " + (ErrorReport.ReportUrl != null ? "ok" : "none")); return 0; }        // hidden: for the tests, prints nothing of the address

                JobSpec spec = new JobSpec();
                spec.Password = password; spec.Compress = compress; spec.Vss = vss; spec.Smart = smart; spec.Grow = growDisk; spec.VerifyWrite = verifyWrite;
                spec.CheckFirst = checkFirst;
                spec.Resume = resume; spec.ResumeChanged = resumeChanged; spec.RescueBudget = rescueBudget;
                spec.FromCli = true;        // T26
                if (cmd == "backup" && pos.Count == 3) { spec.Mode = JobMode.Backup; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "restore" && pos.Count == 3) { spec.Mode = JobMode.Restore; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "clone" && pos.Count == 3) { spec.Mode = JobMode.Clone; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "verify" && pos.Count == 2) { spec.Mode = JobMode.Verify; spec.Source = pos[1]; }
                else
                {
                    log("Usage: list | health | update [check] | backup <disk:N|file> <image.ddup> | restore <image.ddup> <disk:N|file> --yes | clone <src> <dst> --yes | verify <image.ddup>");
                    log("Password: --password-env NAME (from an environment variable) | --password-stdin (one line from standard input) | --password P (visible to other programs)");
                    log("Options: --no-compress  --no-vss  --no-smart  --no-grow  --verify-write  --check-first  --shutdown  --send-report  --no-stats  --log file  --lang en|ru");
                    log("Rescue mode: --rescue-budget N  (clone and backup)   --resume  --resume-changed  (clone only)");
                    log(L.T("cli.rescue"));
                    log(L.T("cli.exitcodes"));
                    log(L.T("cli.exitcode3"));
                    return 2;
                }
                failedSpec = spec;
                if (spec.Resume && spec.Mode != JobMode.Clone) { log("--resume: " + L.T("cli.rescue")); return 2; }
                if ((spec.Mode == JobMode.Restore || spec.Mode == JobMode.Clone) && Jobs.IsDisk(spec.Target) && !yes)
                {
                    log("Refusing to overwrite a disk without --yes.");
                    return 2;
                }

                Stats.Ping();       // T27: once per run that does a job (not for list, health, update or wrong arguments)
                JobContext ctx = new JobContext();
                ctx.Cancel = CancellationToken.None;
                ctx.Log = DiagLog.Tee(log);         // every line shown to the user also goes into the diagnostic log, marked [shown]
                failedCtx = ctx;
                diagOpen = DiagLog.BeginJob(spec, ctx, shutdown, passwordFrom) != null;
                ReadSourceHealth(spec);
                DateTime t0 = DateTime.UtcNow;
                using (new KeepAwake()) Jobs.Run(spec, ctx);
                Stats.JobEnded(spec, ctx, null, false);       // T27: one event at the end of the job
                // T25: data lost or a possibly inconsistent copy is not a plain success: no "OK" line, its own line before the warnings that list the areas
                if (ctx.DataLost) log(L.T(ctx.Rescue.HasLoss ? "cli.dataloss" : "cli.inconsistent") + "  " + Fmt.Time(DateTime.UtcNow - t0));
                foreach (string line in ctx.WarningSummary()) log(line);       // success with warnings still exits with 0
                if (shutdown && spec.Mode != JobMode.Verify && ctx.Warnings.Count > 0)
                    log(L.T("log.noshutdown.warn"));        // as in the window: the result has to be read first; the exit code stays 0
                else if (shutdown && spec.Mode != JobMode.Verify)
                {
                    log(L.T("log.shutdown"));
                    System.Diagnostics.ProcessStartInfo off = new System.Diagnostics.ProcessStartInfo("shutdown.exe", "/s /t 60");
                    off.UseShellExecute = false; off.CreateNoWindow = true;
                    System.Diagnostics.Process.Start(off);
                }
                if (!ctx.DataLost) log("OK  " + Fmt.Time(DateTime.UtcNow - t0));        // T25: data lost has its own line, printed before the warnings
                if (diagOpen) { DiagLog.EndJob(null, false, ctx); log(L.F("cli.diaglog", DiagLog.LastPath)); }
                return ctx.DataLost ? 3 : 0;        // T22: 3 only when data was lost or the copy may be inconsistent
            }
            catch (Exception ex)
            {
                Exception b = ex is AggregateException ? ((AggregateException)ex).GetBaseException() : ex;
                log(L.F("log.error", b.Message));
                if (failedSpec != null && failedCtx != null) Stats.JobEnded(failedSpec, failedCtx, b, b is OperationCanceledException);       // T27
                if (failedSpec != null && !(b is OperationCanceledException)) ReportFailure(b, failedSpec, failedCtx, logLines, sendReport, log);
                if (diagOpen)
                {
                    bool canceled = b is OperationCanceledException;
                    DiagLog.EndJob(canceled ? null : b, canceled, failedCtx);
                    log(L.F("cli.diaglog", DiagLog.LastPath));
                }
                return 1;
            }
            finally
            {
                if (logFile != null) logFile.Dispose();
#if VERIFYTEST
                if (usbConsole != null) usbConsole.Drain(2000);     // the last lines to the console too, but never wait on it for long
#endif
            }
        }
    }
}
