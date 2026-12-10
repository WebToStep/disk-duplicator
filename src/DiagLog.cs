using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Diagnostic log of a job, for the developer: English, local only (nothing is sent anywhere).
    /// One file per job in "DiskDuplicator-logs" next to the exe, or in %LOCALAPPDATA%\DiskDuplicator\logs when that folder
    /// is not writable; the newest 20 are kept. Every call is a no-op while no log is open, and nothing here ever throws.
    /// INFO lines are flushed at least once a second, WARN and ERROR lines at once, so a vanished disk or a crash keeps the tail.
    /// </summary>
    internal static class DiagLog
    {
        public const string FolderName = "DiskDuplicator-logs";
        const int Keep = 20;
        static readonly Regex NamePattern = new Regex(@"^\d{8}-\d{6}-[a-z]+(-\d{1,2})?\.log$", RegexOptions.CultureInvariant);
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static readonly object sync = new object();
        static StreamWriter w;
        static string last;
        static Timer timer;
        static bool dirty;
        static int ticks;
        static JobContext watch;
        static long beatDone;
        static int beatPhase;
        static DateTime beatTime, jobStart;
        static readonly Dictionary<int, string> health = new Dictionary<int, string>();
        static readonly Dictionary<int, int> healthStatus = new Dictionary<int, int>();

        /// <summary>The file of the last job (still set after it was closed), or null.</summary>
        public static string LastPath { get { lock (sync) return last; } }

        public static void Info(string text) { Write("INFO", text); }
        public static void Warn(string text) { Write("WARN", text); }
        public static void Error(string text) { Write("ERROR", text); }

        static List<string> Folders()
        {
            List<string> dirs = new List<string>();
#if VERIFYTEST
            // Test builds only: lets build\test-engine.ps1 keep the logs in its own folder.
            string t = Environment.GetEnvironmentVariable("DDUP_TEST_LOGDIR");
            if (!string.IsNullOrEmpty(t)) dirs.Add(t);
#endif
            try { dirs.Add(Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), FolderName)); }
            catch (Exception) { }
            try { dirs.Add(Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskDuplicator"), "logs")); }
            catch (Exception) { }
            return dirs;
        }

        /// <summary>The first writable folder of the same list the logs use (rescue maps are kept there too), or null.</summary>
        public static string DataFolder()
        {
            bool dummy;
            return DataFolder(null, null, out dummy);
        }

        /// <summary>
        /// Like DataFolder, skipping folders for which reject is true (rescue maps: folders on the source disk); extra is tried
        /// last. allRejected: no folder was usable only because each one was rejected.
        /// </summary>
        public static string DataFolder(Func<string, bool> reject, string extra, out bool allRejected)
        {
            List<string> dirs = Folders();
            if (!string.IsNullOrEmpty(extra)) dirs.Add(extra);
            allRejected = false;
            int rejected = 0;
            foreach (string dir in dirs)
            {
                if (reject != null && reject(dir)) { rejected++; continue; }
                try
                {
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, "write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                    File.WriteAllBytes(probe, new byte[0]);
                    File.Delete(probe);
                    return dir;
                }
                catch (Exception) { }
            }
            allRejected = rejected > 0;
            return null;
        }

        /// <summary>Opens a new log file (closing any open one). Returns its path, or null when no folder is writable.</summary>
        public static string Open(string mode)
        {
            lock (sync)
            {
                CloseLocked();
                last = null;
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv);
                foreach (string dir in Folders())
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                        for (int k = 1; k < 100; k++)
                        {
                            string p = Path.Combine(dir, stamp + "-" + mode + (k > 1 ? "-" + k : "") + ".log");
                            if (File.Exists(p)) continue;
                            FileStream fs = new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                            w = new StreamWriter(fs, new UTF8Encoding(false));
                            last = p;
                            dirty = false; ticks = 0;
                            Rotate(dir, p);
                            timer = new Timer(OnTimer, null, 1000, 1000);
                            return p;
                        }
                    }
                    catch (Exception) { w = null; }
                }
                return null;
            }
        }

        /// <summary>Keeps the newest files; only names this class writes are ever deleted.</summary>
        static void Rotate(string dir, string keep)
        {
            try
            {
                List<string> mine = new List<string>();
                foreach (string f in Directory.GetFiles(dir, "*.log"))
                    if (NamePattern.IsMatch(Path.GetFileName(f))) mine.Add(f);
                mine.Sort(delegate(string a, string b) { return string.CompareOrdinal(Path.GetFileName(b), Path.GetFileName(a)); });   // newest first
                int kept = 1;       // the new file
                foreach (string f in mine)
                {
                    if (string.Equals(f, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    if (kept < Keep) { kept++; continue; }
                    try { File.Delete(f); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        static void Write(string level, string text)
        {
            lock (sync)
            {
                if (w == null) return;
                try
                {
                    string t = DateTime.Now.ToString("HH:mm:ss.fff", Inv);
                    foreach (string line in Clean(text ?? "").Split('\n'))
                    {
                        w.Write(t); w.Write(' '); w.Write(level.PadRight(5)); w.Write(' ');
                        w.WriteLine(line.TrimEnd('\r'));
                    }
                    if (level == "INFO") dirty = true;
                    else { w.Flush(); dirty = false; }
                }
                catch (Exception) { }
            }
        }

        /// <summary>Replaces the user-profile folder and the computer name in a UNC path, so the log names neither.</summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            try
            {
                string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(prof) && prof.Length > 3)
                    s = Regex.Replace(s, Regex.Escape(prof.TrimEnd('\\')), "%USERPROFILE%", RegexOptions.IgnoreCase);
                string host = Environment.MachineName;
                if (!string.IsNullOrEmpty(host))
                    s = Regex.Replace(s, @"\\\\" + Regex.Escape(host) + @"(?=\\|$)", @"\\%COMPUTERNAME%", RegexOptions.IgnoreCase);
            }
            catch (Exception) { }
            return s;
        }

        static void OnTimer(object state)
        {
            lock (sync)
            {
                if (w == null) return;
                try
                {
                    ticks++;
                    if (watch != null && ticks % 30 == 0) Beat();
                    if (dirty) { w.Flush(); dirty = false; }
                }
                catch (Exception) { }
            }
        }

        /// <summary>Progress line: bytes done and total, phase, speed since the previous line.</summary>
        static void Beat()
        {
            JobContext c = watch;
            if (c == null) return;
            long done = c.Done, total = c.Total;
            int phase = c.Phase;
            DateTime now = DateTime.UtcNow;
            double secs = (now - beatTime).TotalSeconds;
            string speed = phase == beatPhase && secs > 0.5 && done >= beatDone ? Size((long)((done - beatDone) / secs)) + "/s" : "n/a";
            Write("INFO", "progress: " + (phase == 1 ? "reading the target back" : "copying") + ", " + done + " of " + total + " bytes (" +
                  (total > 0 ? (100.0 * done / total).ToString("0.0", Inv) : "0") + "%), speed " + speed);
            beatDone = done; beatPhase = phase; beatTime = now;
        }

        static string Size(long bytes)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.0", Inv) + " " + u[i];
        }

        static string YesNo(bool b) { return b ? "yes" : "no"; }

        static void Header()
        {
            Info("Disk Duplicator " + Program.Version + " diagnostic log (a local file; nothing is sent anywhere)");
            Info("started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", Inv));
            Info("os: " + OsText() + "; 64-bit os: " + YesNo(Environment.Is64BitOperatingSystem) + ", 64-bit process: " + YesNo(Environment.Is64BitProcess) +
                 "; cpus: " + Environment.ProcessorCount + "; clr: " + Environment.Version);
            bool admin = false;
            try { admin = Program.IsAdmin(); } catch (Exception) { }
            Info("elevated: " + YesNo(admin) + "; ui language: " + (L.Ru ? "ru" : "en") + " (system: " + CultureInfo.CurrentUICulture.Name + ")");
        }

        static string OsText()
        {
            string s = Environment.OSVersion.VersionString;
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k == null) return s;
                    object name = k.GetValue("ProductName"), disp = k.GetValue("DisplayVersion") ?? k.GetValue("ReleaseId"), build = k.GetValue("CurrentBuildNumber"), ubr = k.GetValue("UBR");
                    return name + (disp != null ? " " + disp : "") + ", build " + build + (ubr != null ? "." + ubr : "") + " (" + s + ")";
                }
            }
            catch (Exception) { return s; }
        }

        /// <summary>Starts the log of a job: header, command and options (never the password itself), files involved.</summary>
        public static void BeginJob(JobSpec spec, JobContext ctx, bool shutdown)
        {
            try
            {
                if (Open(spec.Mode.ToString().ToLowerInvariant()) == null) return;
                Header();
                Info("command: " + spec.Mode.ToString().ToLowerInvariant());
                Info("source: " + (spec.Source ?? "-"));
                if (spec.Mode != JobMode.Verify) Info("target: " + (spec.Target ?? "-"));
                Info("options: compress " + YesNo(spec.Compress) + ", vss " + YesNo(spec.Vss) + ", smart " + YesNo(spec.Smart) + ", grow " + YesNo(spec.Grow) +
                     ", verify-write " + YesNo(spec.VerifyWrite) + ", shutdown " + YesNo(shutdown) + ", password: " + YesNo(!string.IsNullOrEmpty(spec.Password)) +
                     ", resume " + YesNo(spec.Resume) + ", rescue budget " + spec.RescueBudget + " min");
                FileLine("source", spec.Source, false);
                if (spec.Mode != JobMode.Verify) FileLine("target", spec.Target, true);
                lock (sync)
                {
                    watch = ctx;
                    jobStart = beatTime = DateTime.UtcNow;
                    beatDone = 0; beatPhase = 0;
                }
            }
            catch (Exception) { }
        }

        static void FileLine(string role, string path, bool target)
        {
            if (string.IsNullOrEmpty(path) || Jobs.IsDisk(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                FileInfo fi = new FileInfo(full);
                string line = role + " file: " + full + (fi.Exists ? ", " + fi.Length + " bytes" : ", does not exist yet");
                if (target)
                {
                    try { line += "; free space on its volume: " + Size(new DriveInfo(Path.GetPathRoot(full)).AvailableFreeSpace); }
                    catch (Exception) { line += "; free space unknown"; }
                }
                Info(line);
            }
            catch (Exception ex) { Info(role + " file: " + path + " (" + ex.Message + ")"); }
        }

        /// <summary>Remembers a disk's health as shown in the window, for the log of a later job.</summary>
        public static void NoteHealth(int disk, int status, int score)
        {
            string s = status == 0 ? "good" : status == 1 ? "caution" : status == 2 ? "bad" : "unknown";
            lock (sync) { health[disk] = s + (score >= 0 ? ", score " + score : ", no score"); healthStatus[disk] = status; }
        }

        /// <summary>The health status (0 good, 1 caution, 2 bad) shown for a disk in this session, or -1 when not known.</summary>
        public static int HealthStatus(int disk)
        {
            int s;
            lock (sync) return healthStatus.TryGetValue(disk, out s) ? s : -1;
        }

        public static void Disk(string role, DiskInfo d)
        {
            if (d == null) return;
            try
            {
                string h;
                lock (sync) { if (!health.TryGetValue(d.Number, out h)) h = "not read in this session"; }
                Info(role + " disk: number " + d.Number + ", model " + (d.Model.Length > 0 ? d.Model : "-") + ", bus " + (d.Bus.Length > 0 ? d.Bus : "-") +
                     ", size " + d.Size + " bytes (" + Size(d.Size) + "), sector " + d.SectorSize + " bytes, system disk " + YesNo(d.IsSystem) + ", health " + h);
                foreach (VolumeInfo v in d.Volumes)
                    Info(role + " volume: " + (v.Letters.Length > 0 ? v.Letters : "-") + " " + (v.FileSystem.Length > 0 ? v.FileSystem : "-") + ", offset " + v.Offset +
                         ", " + v.Length + " bytes" + (v.SingleExtent ? "" : ", spans several disks"));
            }
            catch (Exception) { }
        }

        /// <summary>Wraps the user-visible log so every line also lands here, marked as such.</summary>
        public static Action<string> Tee(Action<string> inner)
        {
            return delegate(string line)
            {
                Write("INFO", "[shown] " + line);
                inner(line);
            };
        }

        /// <summary>Writes the final line and closes the log: success, cancelled, or failed with the exception in full.</summary>
        public static void EndJob(Exception err, bool cancelled)
        {
            EndJob(err, cancelled, null);
        }

        /// <summary>
        /// As EndJob, for a job that may have used the rescue strategy: unreadable areas of the source (zeros in the copy) or
        /// a note that the copy may be inconsistent end it with a warning.
        /// </summary>
        public static void EndJob(Exception err, bool cancelled, RescueResult rescue)
        {
            bool damaged = rescue != null && rescue.HasLoss, noted = rescue != null && rescue.Notes.Count > 0;
            lock (sync)
            {
                if (w == null) return;
                try
                {
                    if (watch != null) Beat();
                    TimeSpan t = DateTime.UtcNow - jobStart;
                    string time = ((int)t.TotalHours).ToString(Inv) + ":" + t.Minutes.ToString("00", Inv) + ":" + t.Seconds.ToString("00", Inv) + "." + t.Milliseconds.ToString("000", Inv);
                    if (cancelled) Write("INFO", "RESULT: cancelled by the user; total time " + time);
                    else if (err != null)
                    {
                        Write("ERROR", "exception: " + err.ToString());
                        Write("ERROR", "RESULT: failed: " + err.GetType().FullName + ": " + err.Message + "; total time " + time);
                    }
                    else if (damaged) Write("WARN", "RESULT: completed with unreadable areas (zeros in the copy)" + (noted ? "; the copy may also be inconsistent (see the result lines above)" : "") + "; total time " + time);
                    else if (noted) Write("WARN", "RESULT: completed with a warning: the copy may be inconsistent (see the result lines above); total time " + time);
                    else Write("INFO", "RESULT: success; total time " + time);
                }
                catch (Exception) { }
                CloseLocked();
            }
        }

        /// <summary>An unhandled exception: into the open log, or into a new "-crash" log.</summary>
        public static void Crash(object ex, string where)
        {
            lock (sync)
            {
                try
                {
                    string text = "unhandled exception (" + where + "): " + (ex != null ? ex.ToString() : "(null)");
                    if (w != null) { Write("ERROR", text); return; }
                    if (Open("crash") == null) return;
                    Header();
                    Write("ERROR", text);
                    CloseLocked();
                }
                catch (Exception) { }
            }
        }

        public static void Close() { lock (sync) CloseLocked(); }

        static void CloseLocked()
        {
            watch = null;
            if (timer != null) { try { timer.Dispose(); } catch (Exception) { } timer = null; }
            if (w == null) return;
            try { w.Flush(); w.Dispose(); } catch (Exception) { }
            w = null;
        }
    }
}
