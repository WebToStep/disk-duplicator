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
        public const string Version = "2.3.3";
#endif
        public static bool Demo, DemoUpdate, DemoOptions, DemoDonate, DemoSpace, DemoParts, DemoPartsMore;
        public static bool DemoStage;           // screenshot of the run screen during stage 1 of a restore with a check first
        public static string DemoRun = "";      // screenshot of the run screen: "", "verifyok" or "verifyfail"

        public static bool IsAdmin()
        {
            using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetErrorMode(1);
            SnapshotRegistry.CleanupInBackground();       // T12: snapshots that an earlier run left behind (administrator only, quiet)

            // One existing .ddup file as the only argument ("Open with", or dropped on the exe) opens the window, not the command line.
            string openImage = null;
            if (args.Length == 1 && args[0].EndsWith(".ddup", StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(args[0])) openImage = Path.GetFullPath(args[0]); }
                catch (Exception) { }
            }
            if (openImage == null && args.Length > 0 && args[0] != "--screenshot") return Cli.Run(args);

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
            app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                MessageBox.Show(e.Exception.Message, "Disk Duplicator", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            // --screenshot <file.png> [backup|restore|clone|verify|run|health|partitions] [en|ru]
            if (openImage == null && args.Length > 3) L.Ru = args[3] == "ru";
            Demo = args.Length > 0 && openImage == null;
            DemoUpdate = Demo && args.Length > 4 && args[4] == "update";
            DemoOptions = Demo && args.Length > 4 && args[4] == "options";
            DemoDonate = Demo && args.Length > 4 && args[4] == "donate";
            DemoSpace = Demo && args.Length > 4 && args[4] == "space";
            DemoParts = Demo && args.Length > 2 && args[2] == "partitions";
            DemoPartsMore = DemoParts && args.Length > 4 && args[4] == "more";
            DemoStage = Demo && args.Length > 4 && args[4] == "stage1";
            if (Demo && args.Length > 4 && args[4].StartsWith("verify")) DemoRun = args[4];
            Updater.CleanupOld();
            MainUi ui = new MainUi();
            if (openImage != null) ui.OpenImage(openImage, false);
            else if (args.Length > 1)
            {
                string view = args.Length > 2 ? args[2] : "backup";
                JobMode m;
                if (view == "health") ui.SelectHealth();
                else if (view == "partitions") ui.SelectPartitions();
                else if (view != "run" && Enum.TryParse(view, true, out m)) ui.SelectMode(m);
                ui.ScreenshotAndExit(Path.GetFullPath(args[1]), view == "run");
            }
            app.Run(ui.Window);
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
    ///   clone   &lt;disk:N|file&gt; &lt;disk:N|file&gt; [--no-vss] [--no-smart] [--verify-write] --yes
    ///   verify  &lt;image.ddup&gt; [password]
    /// password: --password-env NAME (environment variable), --password-stdin (one line from standard input), or
    /// --password P (kept for compatibility; visible to other processes, so it prints a warning). Only one of them.
    /// Common: --log &lt;file&gt;, --lang en|ru. Exit code 0 on success, also when the job finished with warnings
    /// (they are listed at the end of the output); 1 on an error, 2 on wrong arguments.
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

        public static int Run(string[] args)
        {
            List<string> pos = new List<string>();
            string password = null, logPath = null, passwordEnv = null, argError = null;
            bool yes = false, compress = true, vss = true, smart = true, growDisk = true, shutdown = false, verifyWrite = false, checkFirst = false;
            bool passwordArg = false, passwordStdin = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--password" && i + 1 < args.Length) { password = args[++i]; passwordArg = true; }
                else if (a == "--password-env" && i + 1 < args.Length) passwordEnv = args[++i];
                else if (a == "--password-stdin") passwordStdin = true;
                else if (a == "--log" && i + 1 < args.Length) logPath = args[++i];
                else if (a == "--lang" && i + 1 < args.Length) L.Ru = args[++i] == "ru";
                else if (a == "--yes") yes = true;
                else if (a == "--no-compress") compress = false;
                else if (a == "--no-vss") vss = false;
                else if (a == "--no-smart") smart = false;
                else if (a == "--no-grow") growDisk = false;
                else if (a == "--shutdown") shutdown = true;
                else if (a == "--verify-write") verifyWrite = true;
                else if (a == "--check-first") checkFirst = true;      // T11
                else pos.Add(a);
            }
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
            Action<string> log = delegate(string line)
            {
                try { Console.WriteLine(line); } catch (Exception) { }
                if (logFile != null) lock (logFile) { logFile.WriteLine(line); logFile.Flush(); }
            };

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
                // T9, test builds only: disk identity rules, and the physical disks a path is stored on (read-only queries).
                if (cmd == "identity-selftest") return DiskIdentity.SelfTest(log);
                if (cmd == "snapreg-selftest") return T12SelfTest.Registry(log);       // T12
                if (cmd == "retry-selftest" && pos.Count == 2) return T12SelfTest.Retry(pos[1], log);
                if (cmd == "kdf-selftest") return Kdf.SelfTest(log);     // T13
                if (cmd == "part-selftest") return PartLayoutTests.Run(log);       // T15: partition layout parser on synthetic images
                if (cmd == "plan-selftest") return PartPlanTests.Run(log);         // T16: capabilities, planner, Dry Run, Safety on synthetic layouts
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

                JobSpec spec = new JobSpec();
                spec.Password = password; spec.Compress = compress; spec.Vss = vss; spec.Smart = smart; spec.Grow = growDisk; spec.VerifyWrite = verifyWrite;
                spec.CheckFirst = checkFirst;
                if (cmd == "backup" && pos.Count == 3) { spec.Mode = JobMode.Backup; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "restore" && pos.Count == 3) { spec.Mode = JobMode.Restore; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "clone" && pos.Count == 3) { spec.Mode = JobMode.Clone; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "verify" && pos.Count == 2) { spec.Mode = JobMode.Verify; spec.Source = pos[1]; }
                else
                {
                    log("Usage: list | health | update [check] | backup <disk:N|file> <image.ddup> | restore <image.ddup> <disk:N|file> --yes | clone <src> <dst> --yes | verify <image.ddup>");
                    log("Password: --password-env NAME (from an environment variable) | --password-stdin (one line from standard input) | --password P (visible to other programs)");
                    log("Options: --no-compress  --no-vss  --no-smart  --no-grow  --verify-write  --check-first  --shutdown  --log file  --lang en|ru");
                    log(L.T("cli.exitcodes"));
                    return 2;
                }
                if ((spec.Mode == JobMode.Restore || spec.Mode == JobMode.Clone) && Jobs.IsDisk(spec.Target) && !yes)
                {
                    log("Refusing to overwrite a disk without --yes.");
                    return 2;
                }

                JobContext ctx = new JobContext();
                ctx.Cancel = CancellationToken.None;
                ctx.Log = log;
                DateTime t0 = DateTime.UtcNow;
                using (new KeepAwake()) Jobs.Run(spec, ctx);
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
                log("OK  " + Fmt.Time(DateTime.UtcNow - t0));
                return 0;
            }
            catch (Exception ex)
            {
                Exception b = ex is AggregateException ? ((AggregateException)ex).GetBaseException() : ex;
                log(L.F("log.error", b.Message));
                return 1;
            }
            finally
            {
                if (logFile != null) logFile.Dispose();
            }
        }
    }
}
