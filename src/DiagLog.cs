using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Diagnostic log of a job, for the developer: English, a local file (nothing is sent anywhere; the error report is a separate thing).
    /// One file per job in "DiskDuplicator-logs" next to the exe, or in %LOCALAPPDATA%\DiskDuplicator\logs when that folder is not
    /// writable or when the exe is on the job's source disk; the newest 20 files are kept. Every call is a no-op while no log is
    /// open, and nothing here ever throws. INFO lines may wait up to a second in memory, WARN and ERROR lines are flushed at once,
    /// so a vanished disk or a crash keeps the tail. The user profile folder and user name are cut out of every line, and the
    /// password is never written (only yes/no and where it came from).
    /// </summary>
    internal static class DiagLog
    {
        public const string FolderName = "DiskDuplicator-logs";
        const int Keep = 20;
        const int BeatSeconds = 30;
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
        static bool lastExeOnSource;
        static readonly List<string> secrets = new List<string>();
        static readonly List<string> early = new List<string>();        // events before a job opened the log (the cleanup at program start)
        static readonly Dictionary<int, string> health = new Dictionary<int, string>();
        static readonly Dictionary<int, int[]> healthRaw = new Dictionary<int, int[]>();     // T23: { status, score } as given to NoteHealth

        /// <summary>The file of the last job (still set after it was closed), or null.</summary>
        public static string LastPath { get { lock (sync) return last; } }

        /// <summary>The folder of the log files, or null when no log was written in this run.</summary>
        public static string LastFolder
        {
            get
            {
                string p = LastPath;
                try { return p != null ? Path.GetDirectoryName(p) : null; } catch (Exception) { return null; }
            }
        }

        public static void Info(string text) { Write("INFO", text); }
        public static void Warn(string text) { Write("WARN", text); }
        public static void Error(string text) { Write("ERROR", text); }

        /// <summary>A line for the log of the next job when no log is open now (the snapshot cleanup runs before any job).</summary>
        public static void Early(string text)
        {
            lock (sync)
            {
                if (w != null) { Write("INFO", text); return; }
                if (early.Count < 20) early.Add(DateTime.Now.ToString("HH:mm:ss.fff", Inv) + " " + (text ?? ""));
            }
        }

        // ---- where the files go ----

        static string ExeDir()
        {
            try { return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location); }
            catch (Exception) { return null; }
        }

        static string LocalDir()
        {
            try { return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskDuplicator"), "logs"); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The folders to try, best first: next to the exe, then %LOCALAPPDATA%. When the exe is on the source disk the folder next to
        /// it is left out: a log written there would be part of what is being copied (and would change the source while it is read).
        /// </summary>
        public static List<string> Candidates(string exeDir, string localDir, bool exeOnSource)
        {
            List<string> dirs = new List<string>();
            if (!exeOnSource && !string.IsNullOrEmpty(exeDir)) dirs.Add(Path.Combine(exeDir, FolderName));
            if (!string.IsNullOrEmpty(localDir)) dirs.Add(localDir);
            return dirs;
        }

        /// <summary>The first folder of the list that is not rejected and can be written to (a test file is created and deleted), or null.</summary>
        public static string PickFolder(IList<string> dirs, Func<string, bool> reject)
        {
            foreach (string dir in dirs)
            {
                if (reject != null && reject(dir)) continue;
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
            return null;
        }

        /// <summary>The folder the logs of a job go to. exeOnSource: the program runs from the job's source disk.</summary>
        public static string DataFolder(Func<string, bool> reject, bool exeOnSource)
        {
            return PickFolder(AllFolders(exeOnSource), reject);
        }

        static List<string> AllFolders(bool exeOnSource)
        {
            List<string> dirs = new List<string>();
#if VERIFYTEST
            // Test builds only: lets build\test-engine.ps1 keep the logs in its own folder.
            string t = Environment.GetEnvironmentVariable("DDUP_TEST_LOGDIR");
            if (!string.IsNullOrEmpty(t)) dirs.Add(t);
#endif
            dirs.AddRange(Candidates(ExeDir(), LocalDir(), exeOnSource));
            return dirs;
        }

        /// <summary>
        /// T22: the folder for the maps of rescue copies: next to the exe (DiskDuplicator-rescue), else %LOCALAPPDATA%\DiskDuplicator\rescue.
        /// Never on the source disk: a folder whose disks are not known, or include the source disk, is skipped (same rule as the logs).
        /// sourceDisk -1: the source is a file (test builds), nothing is skipped. Null when no folder can be written.
        /// </summary>
        public static string RescueFolder(int sourceDisk)
        {
            return PickFolder(RescueFolders(), RejectOnDisk(sourceDisk));
        }

        /// <summary>
        /// T29: the folders that may hold a map of a rescue copy of this source, best first: those of RescueFolders that already
        /// exist and are not on the source disk (same rule as RescueFolder). Read-only: creates and writes nothing (the resume
        /// probe of the window and --resume use it; a folder is created only when a map is first written).
        /// </summary>
        public static List<string> ExistingRescueFolders(int sourceDisk)
        {
            List<string> res = new List<string>();
            Func<string, bool> reject = RejectOnDisk(sourceDisk);
            foreach (string dir in RescueFolders())
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    if (reject != null && reject(dir)) continue;
                    res.Add(dir);
                }
                catch (Exception) { }
            }
            return res;
        }

        /// <summary>T26: every folder RescueFolder may choose (for any source), whether or not it exists.</summary>
        public static List<string> RescueFolders()
        {
            List<string> dirs = new List<string>();
#if VERIFYTEST
            string t = Environment.GetEnvironmentVariable("DDUP_TEST_MAPDIR");
            if (!string.IsNullOrEmpty(t)) dirs.Add(t);
#endif
            string exe = ExeDir();
            if (!string.IsNullOrEmpty(exe)) dirs.Add(Path.Combine(exe, "DiskDuplicator-rescue"));
            try { dirs.Add(Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskDuplicator"), "rescue")); }
            catch (Exception) { }
            return dirs;
        }

        /// <summary>A reject rule for PickFolder: the folder is on the given disk, or its disks are not known. -1: rejects nothing.</summary>
        public static Func<string, bool> RejectOnDisk(int disk)
        {
            if (disk < 0) return null;
            return delegate(string dir)
            {
                try
                {
                    string probe = dir;
                    while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe)) probe = Path.GetDirectoryName(probe);
                    if (string.IsNullOrEmpty(probe)) return true;
                    return OnDisk(FileLocation.DisksOf(probe), disk);
                }
                catch (Exception) { return true; }
            };
        }

        /// <summary>
        /// Whether the program's folder is on the source disk of the job: its disks include the source, or they are not known
        /// (then it is assumed, the safe side).
        /// </summary>
        public static bool OnDisk(FileLocation.Where exe, int sourceDisk)
        {
            if (exe == null || !exe.Known) return true;
            return exe.Disks.Contains(sourceDisk);
        }

        static bool ExeOnSource(JobSpec spec)
        {
            if (spec == null || !Jobs.IsDisk(spec.Source)) return false;
            try
            {
                int n;
                if (!int.TryParse(spec.Source.Substring(5), out n)) return true;
                string dir = ExeDir();
                if (string.IsNullOrEmpty(dir)) return true;
                return OnDisk(FileLocation.DisksOf(dir), n);
            }
            catch (Exception) { return true; }
        }

        // ---- opening, rotation, writing ----

        /// <summary>Opens a new log file (closing any open one) in the first usable folder. Returns its path, or null when none is usable.</summary>
        public static string Open(string mode, bool exeOnSource)
        {
            return Open(mode, AllFolders(exeOnSource), exeOnSource);
        }

        /// <summary>T-S02: a log for work that is not a job (a volume resize): opened with the usual header. Close() ends it.</summary>
        public static string OpenOperation(string mode, bool exeOnSource)
        {
            string path = Open(mode, exeOnSource);
            if (path != null) Header(mode);
            return path;
        }

        /// <summary>As above, in these folders only (the self-test uses folders of its own).</summary>
        public static string Open(string mode, IList<string> dirs, bool exeOnSource)
        {
            lock (sync)
            {
                CloseLocked();
                last = null;
                lastExeOnSource = exeOnSource;
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv);
                foreach (string dir in dirs)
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

        /// <summary>Registers the job's password: any line that contains it anyway (an exception message, say) has it replaced.</summary>
        static void AddSecret(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            lock (sync) if (!secrets.Contains(s)) secrets.Add(s);
        }

        /// <summary>
        /// Cuts the personal parts out of a line: the user profile folder becomes %USERPROFILE%, the user name inside a path
        /// becomes %USERNAME%, the computer name in a UNC path becomes %COMPUTERNAME%, and a registered password becomes ***.
        /// (Disk models and sizes stay: the log is a local file, and ReportScrubber, made for what leaves the computer,
        /// would also remove the paths that are the point of a log.)
        /// </summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            try
            {
                string[] pw;
                lock (sync) pw = secrets.ToArray();
                foreach (string p in pw) s = s.Replace(p, "***");
                foreach (string prof in new string[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable("USERPROFILE") })
                    if (!string.IsNullOrEmpty(prof) && prof.TrimEnd('\\').Length > 3)
                        s = Regex.Replace(s, Regex.Escape(prof.TrimEnd('\\')), "%USERPROFILE%", RegexOptions.IgnoreCase);
                string user = Environment.UserName;
                if (!string.IsNullOrEmpty(user))
                    s = Regex.Replace(s, @"(?<=[\\/])" + Regex.Escape(user) + @"(?=[\\/]|$|[\s""'])", "%USERNAME%", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                string host = Environment.MachineName;
                if (!string.IsNullOrEmpty(host))
                    s = Regex.Replace(s, @"\\\\" + Regex.Escape(host) + @"(?=\\|$)", @"\\%COMPUTERNAME%", RegexOptions.IgnoreCase | RegexOptions.Multiline);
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
                    if (watch != null && ticks % BeatSeconds == 0) Beat();
                    if (dirty) { w.Flush(); dirty = false; }
                }
                catch (Exception) { }
            }
        }

        /// <summary>Progress line: bytes done and total, stage and phase, speed since the previous line.</summary>
        static void Beat()
        {
            JobContext c = watch;
            if (c == null) return;
            long done = c.Done, total = c.Total;
            int phase = c.Phase, stage = c.Stage;
            DateTime now = DateTime.UtcNow;
            double secs = (now - beatTime).TotalSeconds;
            string speed = phase == beatPhase && secs > 0.5 && done >= beatDone ? Size((long)((done - beatDone) / secs)) + "/s" : "n/a";
            Write("INFO", "progress: " + (stage > 0 ? "stage " + stage + " of 2, " : "") + (phase == 1 ? "reading the target back" : "copying") + ", " + done + " of " + total +
                  " bytes (" + (total > 0 ? (100.0 * done / total).ToString("0.0", Inv) : "0") + "%), speed " + speed);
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

        static void Header(string mode)
        {
            Info("Disk Duplicator " + Program.Version + " diagnostic log (a local file; nothing is sent anywhere)");
            Info("started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", Inv));
            Info("os: " + OsText() + "; 64-bit os: " + YesNo(Environment.Is64BitOperatingSystem) + ", 64-bit process: " + YesNo(Environment.Is64BitProcess) +
                 "; cpus: " + Environment.ProcessorCount + "; clr: " + Environment.Version);
            bool admin = false;
            try { admin = Program.IsAdmin(); } catch (Exception) { }
            Info("elevated: " + YesNo(admin) + "; ui language: " + (L.Ru ? "ru" : "en") + " (system: " + CultureInfo.CurrentUICulture.Name + ")");
            Info("mode: " + mode);
            if (lastExeOnSource) Info("the program is on the source disk (or its disk is not known): this log is kept outside the program's folder");
            lock (sync)
            {
                foreach (string e in early) Info("before the job: " + e);
                early.Clear();
            }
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

        /// <summary>
        /// Starts the log of a job: header, options (never the password itself: only whether there is one and where it came from:
        /// "argument", "environment", "stdin" or "window"), the files involved. Returns the path, or null when no log could be opened.
        /// </summary>
        public static string BeginJob(JobSpec spec, JobContext ctx, bool shutdown, string passwordFrom)
        {
            try
            {
                AddSecret(spec.Password);
                string mode = spec.Mode.ToString().ToLowerInvariant();
                if (Open(mode, ExeOnSource(spec)) == null) return null;
                Header(mode);
                Info("source: " + (spec.Source ?? "-"));
                if (spec.Mode != JobMode.Verify) Info("target: " + (spec.Target ?? "-"));
                bool pw = !string.IsNullOrEmpty(spec.Password);
                Info("options: compress " + YesNo(spec.Compress) + ", vss " + YesNo(spec.Vss) + ", smart " + YesNo(spec.Smart) + ", grow " + YesNo(spec.Grow) +
                     ", verify-write " + YesNo(spec.VerifyWrite) + ", check-first " + YesNo(spec.CheckFirst) + ", shutdown " + YesNo(shutdown) +
                     ", password: " + (pw ? "yes (from " + (passwordFrom ?? "unknown") + ")" : "no"));
                FileLine("source", spec.Source, false);
                if (spec.Mode != JobMode.Verify) FileLine("target", spec.Target, true);
                lock (sync)
                {
                    watch = ctx;
                    jobStart = beatTime = DateTime.UtcNow;
                    beatDone = 0; beatPhase = 0;
                }
                return last;
            }
            catch (Exception) { return null; }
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
            lock (sync)
            {
                health[disk] = s + (score >= 0 ? ", score " + score : ", no score");
                healthRaw[disk] = new int[] { status, score };
            }
        }

        /// <summary>
        /// T23: the health of a disk as the window last read it in this session: status (-1 unknown, 0 good, 1 caution, 2 bad) and
        /// score (-1 unknown). False when the disk's health was not read in this session (a command-line job never reads it).
        /// </summary>
        public static bool HealthStatus(int disk, out int status, out int score)
        {
            status = -1; score = -1;
            int[] v;
            lock (sync) { if (!healthRaw.TryGetValue(disk, out v)) return false; }
            status = v[0]; score = v[1];
            return true;
        }

        /// <summary>A disk of the job: model, bus, size, sector size, health if known. No serial number.</summary>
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

        /// <summary>Wraps the user-visible log so every line also lands here, marked [shown].</summary>
        public static Action<string> Tee(Action<string> inner)
        {
            return delegate(string line)
            {
                Write("INFO", "[shown] " + line);
                inner(line);
            };
        }

        // ---- the end ----

        /// <summary>The Windows error code behind an exception (Win32Exception or an HRESULT of the 0x8007xxxx kind), or -1.</summary>
        public static int Win32Code(Exception ex)
        {
            for (Exception x = ex; x != null; x = x.InnerException)
            {
                Win32Exception we = x as Win32Exception;
                if (we != null) return we.NativeErrorCode;
                uint hr = unchecked((uint)x.HResult);
                if ((hr & 0xFFFF0000u) == 0x80070000u) return (int)(hr & 0xFFFFu);
            }
            return -1;
        }

        /// <summary>The text after "RESULT: " for a failed job: exception type, Win32 code if any, message on one line.</summary>
        public static string FailedText(Exception err)
        {
            int code = Win32Code(err);
            string msg = (err.Message ?? "").Replace("\r", " ").Replace("\n", " ");
            return "failed: " + err.GetType().FullName + (code >= 0 ? ", Win32 error " + code : "") + ", " + msg;
        }

        /// <summary>Writes the final RESULT line and closes the log. ctx (may be null) gives the warnings of the job.</summary>
        public static void EndJob(Exception err, bool cancelled, JobContext ctx)
        {
            lock (sync)
            {
                if (w == null) return;
                try
                {
                    if (watch != null) Beat();
                    TimeSpan t = DateTime.UtcNow - jobStart;
                    string time = ((int)t.TotalHours).ToString(Inv) + ":" + t.Minutes.ToString("00", Inv) + ":" + t.Seconds.ToString("00", Inv) + "." + t.Milliseconds.ToString("000", Inv);
                    int warnings = ctx != null ? ctx.Warnings.Count : 0;
                    RescueResult rr = ctx != null ? ctx.Rescue : null;      // T22
                    if (!cancelled && err == null && rr != null && (rr.HasLoss || rr.Inconsistent))
                        Write("WARN", "RESULT: partial: " + rr.Lost.ToString(Inv) + " bytes lost in " + rr.Areas.ToString(Inv) + " areas" +
                                      (rr.Inconsistent ? ", the copy may be inconsistent (" + rr.InconsistentWhy + ")" : "") +
                                      "; warnings " + warnings.ToString(Inv) + "; total time " + time);
                    else if (cancelled) Write("INFO", "RESULT: cancelled; total time " + time);
                    else if (err != null)
                    {
                        Write("ERROR", "exception: " + err.ToString());
                        Write("ERROR", "RESULT: " + FailedText(err) + "; total time " + time);
                    }
                    else if (warnings > 0) Write("WARN", "RESULT: ok with warnings (" + warnings + "); total time " + time);
                    else Write("INFO", "RESULT: ok; total time " + time);
                }
                catch (Exception) { }
                CloseLocked();
            }
        }

        /// <summary>
        /// An unhandled exception: into the open log, or into a new "-crash" log. fatal: the process is going down, so an open
        /// job log gets its RESULT line and is closed.
        /// </summary>
        public static void Crash(object ex, string where, bool fatal)
        {
            lock (sync)
            {
                try
                {
                    Exception e = ex as Exception;
                    string text = "unhandled exception (" + where + "): " + (ex != null ? ex.ToString() : "(null)");
                    if (w != null)
                    {
                        Write("ERROR", text);
                        if (fatal) { Write("ERROR", "RESULT: failed: the program crashed" + (e != null ? " (" + e.GetType().FullName + ")" : "")); CloseLocked(); }
                        return;
                    }
                    if (Open("crash", lastExeOnSource) == null) return;
                    Header("crash");
                    Write("ERROR", text);
                    Write("ERROR", "RESULT: failed: the program crashed" + (e != null ? " (" + e.GetType().FullName + ")" : ""));
                    CloseLocked();
                }
                catch (Exception) { }
            }
        }

        /// <summary>The program ends while a job log is still open (the window was closed): the tail is kept, with a RESULT line.</summary>
        public static void Close()
        {
            lock (sync)
            {
                if (w != null) { try { Write("WARN", "RESULT: cancelled: the program was closed before the job ended"); } catch (Exception) { } }
                CloseLocked();
            }
        }

        static void CloseLocked()
        {
            watch = null;
            if (timer != null) { try { timer.Dispose(); } catch (Exception) { } timer = null; }
            if (w == null) return;
            try { w.Flush(); w.Dispose(); } catch (Exception) { }
            w = null;
        }

#if VERIFYTEST
        static string failed;

        static void Expect(Action<string> log, string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        /// <summary>Test builds only: the folder rules (injected reject rule, exe on the source disk, unwritable folder), cleaning, rotation. Works in folder dir.</summary>
        public static int SelfTest(string dir, Action<string> log)
        {
            failed = null;
            string exe = Path.Combine(dir, "exe"), loc = Path.Combine(dir, "local");

            List<string> c1 = Candidates(exe, loc, false), c2 = Candidates(exe, loc, true);
            Expect(log, "candidates: next to the exe first, then local", c1.Count == 2 && c1[0] == Path.Combine(exe, FolderName) && c1[1] == loc);
            Expect(log, "candidates: exe on the source disk: local only", c2.Count == 1 && c2[0] == loc);

            string pick = PickFolder(c1, null);
            Expect(log, "pick: the exe folder when it is writable", pick == c1[0] && Directory.Exists(c1[0]));
            Expect(log, "pick: reject rule skips the exe folder", PickFolder(c1, delegate(string d) { return d == c1[0]; }) == loc);
            Expect(log, "pick: everything rejected gives null", PickFolder(c1, delegate(string d) { return true; }) == null);
            string blocker = Path.Combine(dir, "blocker");
            File.WriteAllText(blocker, "x");
            List<string> c3 = new List<string>();
            c3.Add(Path.Combine(blocker, "logs"));     // a folder under a file cannot be created
            c3.Add(loc);
            Expect(log, "pick: an unwritable folder falls back to the next", PickFolder(c3, null) == loc);

            FileLocation.Where unknown = new FileLocation.Where(), known = new FileLocation.Where();
            known.Known = true; known.Disks.Add(3);
            Expect(log, "exe on source: disk unknown counts as on the source", OnDisk(unknown, 1));
            Expect(log, "exe on source: same disk", OnDisk(known, 3));
            Expect(log, "exe on source: another disk", !OnDisk(known, 1));
            Expect(log, "exe on source: a remote or empty answer is not 'known disk 1'", !OnDisk(known, 0));

            string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddSecret("Zq-pass-9");
            string cleaned = Clean("file " + prof + @"\Docs\a.ddup and Zq-pass-9 and \\" + Environment.MachineName + @"\share");
            Expect(log, "clean: profile folder, password and computer name removed",
                   cleaned.IndexOf(prof, StringComparison.OrdinalIgnoreCase) < 0 && cleaned.IndexOf("Zq-pass-9", StringComparison.Ordinal) < 0 &&
                   cleaned.Contains("%USERPROFILE%") && cleaned.Contains("%COMPUTERNAME%"));
            Expect(log, "clean: user name inside a path", !Clean(@"D:\Users\" + Environment.UserName + @"\x").Contains(Environment.UserName) || Environment.UserName.Length == 0);
            lock (sync) secrets.Clear();

            Expect(log, "win32 code: Win32Exception", Win32Code(new Win32Exception(5)) == 5);
            Expect(log, "win32 code: HRESULT 0x80070020", Win32Code(new IOException("x", unchecked((int)0x80070020))) == 32);
            Expect(log, "win32 code: none", Win32Code(new InvalidOperationException("x")) == -1);

            // a real log in the local folder, closed with a result
            string p = Open("verify", new List<string>(new string[] { loc }), true);
            Info("hello");
            EndJob(null, false, null);
            string text = p != null && File.Exists(p) ? File.ReadAllText(p) : "";
            Expect(log, "log file: written in the chosen folder, ends with RESULT", p != null && Path.GetDirectoryName(p) == loc && text.TrimEnd().Split('\n')[text.TrimEnd().Split('\n').Length - 1].Contains("RESULT: ok"));
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
#endif
    }
}
