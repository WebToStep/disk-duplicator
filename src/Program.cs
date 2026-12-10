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
        public const string Version = "2.4.0";
#endif
        public static bool Demo, DemoUpdate, DemoOptions, DemoDonate;
        public static string DemoRun = "";      // screenshot variant: "", "verifyok", "verifyfail", "rescue", "rescuedone" (run screen), "resume" or "resumechanged" (the resume question)

        public static bool IsAdmin()
        {
            using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetErrorMode(1);
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { DiagLog.Crash(e.ExceptionObject, "AppDomain"); };
            AppDomain.CurrentDomain.ProcessExit += delegate { DiagLog.Close(); };       // the window closed during a job: keep the tail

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
                DiagLog.Crash(e.Exception, "Dispatcher");
                MessageBox.Show(e.Exception.Message, "Disk Duplicator", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            // --screenshot <file.png> [backup|restore|clone|verify|run] [en|ru]
            if (openImage == null && args.Length > 3) L.Ru = args[3] == "ru";
            Demo = args.Length > 0 && openImage == null;
            DemoUpdate = Demo && args.Length > 4 && args[4] == "update";
            DemoOptions = Demo && args.Length > 4 && args[4] == "options";
            DemoDonate = Demo && args.Length > 4 && args[4] == "donate";
            if (Demo && args.Length > 4 && (args[4].StartsWith("verify") || args[4].StartsWith("rescue") || args[4].StartsWith("resume"))) DemoRun = args[4];
            Updater.CleanupOld();
            MainUi ui = new MainUi();
            if (openImage != null) ui.OpenImage(openImage, false);
            else if (args.Length > 1)
            {
                string view = args.Length > 2 ? args[2] : "backup";
                JobMode m;
                if (view == "health") ui.SelectHealth();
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
    ///   backup  &lt;disk:N|file&gt; &lt;image.ddup&gt; [--password P] [--no-compress] [--no-vss] [--no-smart]
    ///   restore &lt;image.ddup&gt; &lt;disk:N|file&gt; [--password P] [--verify-write] --yes
    ///   clone   &lt;disk:N|file&gt; &lt;disk:N|file&gt; [--no-vss] [--no-smart] [--verify-write] [--resume [--resume-changed]] --yes
    ///   verify  &lt;image.ddup&gt; [--password P]
    /// Backup and clone of a disk: [--rescue-budget MINUTES] (default 30; 0 = no second look at damaged areas).
    /// Common: --log &lt;file&gt;, --lang en|ru. Exit code 0 on success, 1 on failure, 2 for a command line that was not accepted,
    /// 3 when the job finished but unreadable areas of the source are zeros in the copy, or the copy may be inconsistent
    /// (a copy continued with --resume-changed, or volumes read partly from snapshots and partly live).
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

        /// <summary>A simulated source disk for the I/O self-test: no hardware, errors and slowness on demand.</summary>
        sealed class FakeDisk
        {
            public int Sector = 512;
            public Func<long, int> ErrorAt = delegate(long s) { return 0; };     // Win32 code for a sector, 0 = readable
            public int FailMs;                                                  // reported duration of a failed read
            public bool Alive = true;
            public int Reads;
            public readonly BadStats Bad = new BadStats();

            public static byte Pattern(long pos) { return (byte)(1 + pos % 251); }

            public void Read(long off, byte[] buf, int bo, int n)
            {
                Reads++;
                for (long s = off / Sector; s * Sector < off + n; s++)
                {
                    int code = ErrorAt(s);
                    if (code != 0) throw new RawIoException(code, IoErrors.SystemMessage(code), "read", off, n, FailMs);
                }
                for (int i = 0; i < n; i++) buf[bo + i] = Pattern(off + i);
            }

            public bool Probe(out int code) { code = Alive ? 0 : 1167; return Alive; }

            /// <summary>Reads 1 MiB at off; returns the exception, or null.</summary>
            public Exception Run(byte[] buf, long off)
            {
                try { TolerantRead.Read(Read, Probe, "source", Sector, off, buf, 0, buf.Length, Bad); return null; }
                catch (Exception ex) { return ex; }
            }

            /// <summary>True when buf holds zeros exactly in [zeroFrom, zeroTo) and the device's data everywhere else.</summary>
            public static bool Content(byte[] buf, long off, int zeroFrom, int zeroTo)
            {
                for (int i = 0; i < buf.Length; i++)
                {
                    byte want = i >= zeroFrom && i < zeroTo ? (byte)0 : Pattern(off + i);
                    if (buf[i] != want) return false;
                }
                return true;
            }
        }

        /// <summary>Hidden command: the error classifier and the tolerant-read rules on a simulated disk (no hardware needed).</summary>
        static int IoSelfTest(Action<string> log)
        {
            string failed = null;
            Action<string, bool> check = delegate(string name, bool ok)
            {
                log((ok ? "ok    " : "FAIL  ") + name);
                if (!ok && failed == null) failed = "selftest FAILED: " + name;
            };

            bool all = true;
            foreach (int c in new int[] { 23, 25, 27, 30, 1117, 1127 }) all &= IoErrors.Classify(c) == IoClass.Media;
            check("classify: media errors", all);
            all = true;
            foreach (int c in new int[] { 6, 20, 21, 22, 31, 55, 121, 433, 995, 1006, 1110, 1112, 1167, 1617 }) all &= IoErrors.Classify(c) == IoClass.Lost;
            check("classify: device gone", all);
            all = true;
            foreach (int c in new int[] { 0, 1, 5, 87, 112, 1784 }) all &= IoErrors.Classify(c) == IoClass.Unknown;
            check("classify: unknown", all);

            const int MiB = 1 << 20;
            byte[] buf = new byte[MiB];
            long at = 7L * MiB;
            long s0 = at / 512;

            FakeDisk d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 + 10 && s <= s0 + 12 ? 23 : 0; };
            Exception ex = d.Run(buf, at);
            check("media error: no exception", ex == null);
            check("media error: exactly the 3 bad sectors zero-filled and counted", d.Bad.Bytes == 1536 && FakeDisk.Content(buf, at, 5120, 6656));
            check("media error: 1 + 16 + 128 reads", d.Reads == 145);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 1167 : 0; };
            ex = d.Run(buf, at);
            DeviceLostException lost = ex as DeviceLostException;
            check("device gone: DeviceLostException with role, offset and code", lost != null && lost.Role == "source" && lost.Code == 1167 && lost.Offset == at);
            check("device gone: nothing zero-filled", d.Bad.Bytes == 0 && d.Reads == 1);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 23 : 0; };
            d.Alive = false;
            ex = d.Run(buf, at);
            check("media error on a device that no longer answers: DeviceLostException", ex is DeviceLostException && d.Bad.Bytes == 0);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 87 : 0; };
            ex = d.Run(buf, at);
            check("unknown error: job fails, not a device loss, nothing zero-filled", ex is IOException && !(ex is DeviceLostException) && d.Bad.Bytes == 0);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 && s < s0 + 40 ? 27 : 0; };
            ex = d.Run(buf, at);
            check("16 failed sectors in a row: no exception", ex == null);
            check("16 failed sectors in a row: rest of the 64 KiB piece zero-filled unread", d.Bad.Bytes == 65536 && FakeDisk.Content(buf, at, 0, 65536));
            check("16 failed sectors in a row: 1 + 16 + 16 reads", d.Reads == 33);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 23 : 0; };
            d.FailMs = 12000;
            ex = d.Run(buf, at);
            check("slow failed read: whole 64 KiB piece zero-filled, no sector reads", ex == null && d.Bad.Bytes == 65536 && d.Reads == 17 && FakeDisk.Content(buf, at, 0, 65536));

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return 23; };
            d.FailMs = 12000;
            bool okAll = true;
            for (int i = 0; i < 70; i++) okAll &= d.Run(buf, (long)i * MiB) == null;
            check("over 64 MiB zero-filled: goes on, warns once, counts exactly", okAll && d.Bad.Warned && d.Bad.Bytes == 70L * MiB && d.Reads == 70 * 17);

            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        public static int Run(string[] args)
        {
            List<string> pos = new List<string>();
            string password = null, logPath = null;
            bool yes = false, compress = true, vss = true, smart = true, growDisk = true, shutdown = false, verifyWrite = false, resume = false, resumeChanged = false;
            int budget = 30;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--password" && i + 1 < args.Length) password = args[++i];
                else if (a == "--log" && i + 1 < args.Length) logPath = args[++i];
                else if (a == "--lang" && i + 1 < args.Length) L.Ru = args[++i] == "ru";
                else if (a == "--yes") yes = true;
                else if (a == "--no-compress") compress = false;
                else if (a == "--no-vss") vss = false;
                else if (a == "--no-smart") smart = false;
                else if (a == "--no-grow") growDisk = false;
                else if (a == "--shutdown") shutdown = true;
                else if (a == "--verify-write") verifyWrite = true;
                else if (a == "--resume") resume = true;
                else if (a == "--resume-changed") resumeChanged = true;
                else if (a == "--rescue-budget" && i + 1 < args.Length && int.TryParse(args[i + 1], out budget) && budget >= 0) i++;
                else pos.Add(a);
            }

            Native.AttachConsole(-1);
            StreamWriter logFile = logPath != null ? new StreamWriter(logPath, false, new System.Text.UTF8Encoding(false)) : null;
            Action<string> log = delegate(string line)
            {
                try { Console.WriteLine(line); } catch (Exception) { }
                if (logFile != null) lock (logFile) { logFile.WriteLine(line); logFile.Flush(); }
            };
            bool jobStarted = false;

            try
            {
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
                if (cmd == "io-selftest") return IoSelfTest(log);

                JobSpec spec = new JobSpec();
                spec.Password = password; spec.Compress = compress; spec.Vss = vss; spec.Smart = smart; spec.Grow = growDisk; spec.VerifyWrite = verifyWrite;
                spec.Resume = resume || resumeChanged; spec.ResumeChanged = resumeChanged; spec.RescueBudget = budget;
                if (cmd == "backup" && pos.Count == 3) { spec.Mode = JobMode.Backup; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "restore" && pos.Count == 3) { spec.Mode = JobMode.Restore; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "clone" && pos.Count == 3) { spec.Mode = JobMode.Clone; spec.Source = pos[1]; spec.Target = pos[2]; }
                else if (cmd == "verify" && pos.Count == 2) { spec.Mode = JobMode.Verify; spec.Source = pos[1]; }
                else
                {
                    log("Usage: list | health | update [check] | backup <disk:N|file> <image.ddup> | restore <image.ddup> <disk:N|file> --yes | clone <src> <dst> --yes | verify <image.ddup>");
                    log("Options: --password P  --no-compress  --no-vss  --no-smart  --no-grow  --verify-write  --resume  --resume-changed  --rescue-budget MINUTES  --shutdown  --log file  --lang en|ru");
                    log("Exit code: 0 success, 1 failure, 2 command line not accepted, 3 completed with unreadable areas of the source (zeros in the copy) or with a warning that the copy may be inconsistent");
                    return 2;
                }
                if ((spec.Mode == JobMode.Restore || spec.Mode == JobMode.Clone) && Jobs.IsDisk(spec.Target) && !yes)
                {
                    log("Refusing to overwrite a disk without --yes.");
                    return 2;
                }

                JobContext ctx = new JobContext();
                ctx.Cancel = CancellationToken.None;
                ctx.Log = DiagLog.Tee(log);
                DiagLog.BeginJob(spec, ctx, shutdown);
                jobStarted = true;
                DateTime t0 = DateTime.UtcNow;
                using (new KeepAwake()) Jobs.Run(spec, ctx);
                if (shutdown && spec.Mode != JobMode.Verify)
                {
                    log(L.T("log.shutdown"));
                    System.Diagnostics.ProcessStartInfo off = new System.Diagnostics.ProcessStartInfo("shutdown.exe", "/s /t 60");
                    off.UseShellExecute = false; off.CreateNoWindow = true;
                    System.Diagnostics.Process.Start(off);
                }
                RescueResult rescue = ctx.Rescue;
                DiagLog.EndJob(null, false, rescue);
                if (rescue != null && rescue.Warn) { log(L.T(rescue.HasLoss ? "run.donedamaged" : "run.donewarn") + "  " + Fmt.Time(DateTime.UtcNow - t0)); return 3; }
                log("OK  " + Fmt.Time(DateTime.UtcNow - t0));
                return 0;
            }
            catch (Exception ex)
            {
                Exception b = ex is AggregateException ? ((AggregateException)ex).GetBaseException() : ex;
                log(L.F("log.error", b.Message));
                if (jobStarted)
                {
                    DiagLog.EndJob(b, false);
                    string diag = DiagLog.LastPath;
                    if (diag != null) log(L.F("log.diagfile", diag));
                }
                return 1;
            }
            finally
            {
                if (logFile != null) logFile.Dispose();
            }
        }
    }
}
