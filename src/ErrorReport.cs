using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DiskDuplicator
{
    /// <summary>
    /// Removes personal details from text that goes into an error report: paths, volume labels, disk serial numbers,
    /// the user name and the computer name. Applied to the error message and to every log line.
    /// \\.\PhysicalDriveN is kept: it holds nothing personal and is needed to read the report.
    /// </summary>
    internal sealed class ReportScrubber
    {
        public const int MaxLine = 300;

        const string Seg = @"[^\\/:*?""<>|\r\n]*";
        // A name that ends in one of these may contain spaces: the match reaches back over them (lazy, up to the first such extension).
        const string Ext = @"[^\\/:*?""<>|\r\n]*?\.(?:ddup|img|vhdx?|iso|bin)(?![\p{L}\p{N}])";
        // \\?\C:\dir\file, \\?\Volume{guid}\
        static readonly Regex ExtPath = new Regex(@"\\\\\?\\(?:[^\\/*?""<>|\r\n]*\\)*(?:[^\\/*?""<>|\r\n]*?\.(?:ddup|img|vhdx?|iso|bin)(?![\p{L}\p{N}])|[^\\/*?""<>|\s]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        // \\server\share\dir (not \\.\ and not \\?\)
        static readonly Regex UncPath = new Regex(@"\\\\(?![.?]\\)[^\\/:*?""<>|\s]+\\(?:" + Seg + @"\\)*(?:" + Ext + @"|[^\\/:*?""<>|\s]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        // C:\dir\file ; spaces are allowed inside folder names, the last name stops at whitespace
        static readonly Regex DrivePath = new Regex(@"[A-Za-z]:\\(?:" + Seg + @"\\)*(?:" + Ext + @"|[^\\/:*?""<>|\s]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        readonly List<Regex> serials = new List<Regex>();
        readonly List<Regex> pathsFull = new List<Regex>(), pathsFile = new List<Regex>();
        readonly List<Regex> labels = new List<Regex>();
        readonly List<KeyValuePair<Regex, string>> names = new List<KeyValuePair<Regex, string>>();

        public ReportScrubber(IEnumerable<string> volumeLabels, IEnumerable<string> diskSerials) : this(volumeLabels, diskSerials, null) { }

        /// <summary>knownPaths: paths the program itself works with (image files, folders). Replaced exactly, before the pattern search.</summary>
        public ReportScrubber(IEnumerable<string> volumeLabels, IEnumerable<string> diskSerials, IEnumerable<string> knownPaths)
        {
            if (knownPaths != null)
            {
                List<string> full = new List<string>(), files = new List<string>();
                foreach (string kp in knownPaths)
                {
                    if (string.IsNullOrEmpty(kp)) continue;
                    string t = kp.Trim();
                    if (t.Length < 3 || t.StartsWith("disk:", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!full.Contains(t)) full.Add(t);
                    string fn = null;
                    try { fn = Path.GetFileName(t); } catch (Exception) { }
                    if (fn != null && fn.Length >= 3 && !files.Contains(fn)) files.Add(fn);
                }
                full.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                files.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                foreach (string t in full) pathsFull.Add(new Regex(Regex.Escape(t), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                foreach (string t in files) pathsFile.Add(new Regex(Regex.Escape(t), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            if (diskSerials != null)
                foreach (string s in diskSerials)
                {
                    if (s == null) continue;
                    string t = s.Trim();
                    AddSerial(t);
                    AddSerial(t.TrimEnd('.'));
                    AddSerial(Regex.Replace(t, @"\s+", ""));
                }
            if (volumeLabels != null)
                foreach (string s in volumeLabels)
                    if (s != null && s.Trim().Length >= 2) labels.Add(Word(s.Trim()));
            AddName(SafeUser(), "<user>");
            AddName(SafeMachine(), "<pc>");
        }

        static string SafeUser() { try { return Environment.UserName; } catch (Exception) { return null; } }
        static string SafeMachine() { try { return Environment.MachineName; } catch (Exception) { return null; } }

        void AddSerial(string t)
        {
            if (t.Length < 3) return;
            Regex r = new Regex(Regex.Escape(t), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (Regex x in serials) if (x.ToString() == r.ToString()) return;
            serials.Add(r);
        }

        void AddName(string n, string repl)
        {
            if (n == null || n.Trim().Length < 2) return;
            names.Add(new KeyValuePair<Regex, string>(Word(n.Trim()), repl));
        }

        static Regex Word(string s)
        {
            return new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(s) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        public string Scrub(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            foreach (Regex r in serials) s = r.Replace(s, "<serial>");
            foreach (Regex r in pathsFull) s = r.Replace(s, "<path>");
            foreach (Regex r in pathsFile) s = r.Replace(s, "<file>");
            s = ExtPath.Replace(s, "<path>");
            s = UncPath.Replace(s, "<path>");
            s = DrivePath.Replace(s, "<path>");
            foreach (Regex r in labels) s = r.Replace(s, "<label>");
            foreach (KeyValuePair<Regex, string> n in names) s = n.Key.Replace(s, n.Value);
            return Cut(s, MaxLine);
        }

        public static string Cut(string s, int max)
        {
            if (s == null) return null;
            if (s.Length <= max) return s;
            int n = max;
            if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;
            return s.Substring(0, n);
        }
    }

    /// <summary>
    /// A client-side error report (schema 1): built from an exception and what was going on, cleaned of personal details,
    /// stored in a local copy and, later, queued for sending. Nothing here touches the network.
    /// Building never throws: whatever cannot be read becomes null.
    /// </summary>
    internal sealed class ErrorReport
    {
        public const int MaxJsonBytes = 64 * 1024;
        public const int KeepReports = 20, KeepOutbox = 20, OutboxDays = 14;
        const int LogLines = 40, MaxStack = 30;

        public string Kind;             // "job" or "crash"
        public string Json;
        public string Fingerprint;
        public string ErrorKey;         // key of the L message, null when it could not be matched
        public bool Expected;           // caused by what the user did (wrong password, not an image, ...)

        // ---------------------------------------------------------------- building

        /// <summary>Report for a failed operation. healthSrc/healthDst, log, src and dst may be null; phase and progress as in JobContext.</summary>
        public static ErrorReport FromJob(Exception err, JobSpec spec, DiskInfo src, DiskInfo dst, HealthReport healthSrc, HealthReport healthDst,
                                          IList<string> logLines, int phase, double progress)
        {
            return Build("job", err, spec, src, dst, healthSrc, healthDst, logLines, phase, progress, null, null);
        }

        /// <summary>Report for an unhandled exception.</summary>
        public static ErrorReport FromCrash(Exception err)
        {
            return FromCrash(err, null, null);
        }

        /// <summary>Report for an unhandled exception; knownDisks (may be null) are only used to scrub their labels and serial numbers.</summary>
        public static ErrorReport FromCrash(Exception err, IList<DiskInfo> knownDisks)
        {
            return FromCrash(err, knownDisks, null);
        }

        /// <summary>As above; knownPaths (image files, folders the program is working with) are replaced exactly, even when the name contains spaces.</summary>
        public static ErrorReport FromCrash(Exception err, IList<DiskInfo> knownDisks, IList<string> knownPaths)
        {
            return Build("crash", err, null, null, null, null, null, null, -1, -1, knownDisks, knownPaths);
        }

        static ErrorReport Build(string kind, Exception err, JobSpec spec, DiskInfo src, DiskInfo dst, HealthReport hs, HealthReport hd,
                                 IList<string> logLines, int phase, double progress, IList<DiskInfo> knownDisks, IList<string> knownPaths)
        {
            ErrorReport r = new ErrorReport();
            r.Kind = kind;
            try
            {
                List<string> labels = new List<string>(), serials = new List<string>();
                List<DiskInfo> scrubDisks = new List<DiskInfo>();
                scrubDisks.Add(src); scrubDisks.Add(dst);
                if (knownDisks != null) scrubDisks.AddRange(knownDisks);
                foreach (DiskInfo d in scrubDisks)
                {
                    if (d == null) continue;
                    if (!string.IsNullOrEmpty(d.Serial)) serials.Add(d.Serial);
                    if (d.Volumes != null)
                        foreach (VolumeInfo v in d.Volumes)
                            if (v != null && !string.IsNullOrEmpty(v.Label)) labels.Add(v.Label);
                }
                List<string> paths = new List<string>();
                if (spec != null) { paths.Add(spec.Source); paths.Add(spec.Target); }
                if (knownPaths != null) paths.AddRange(knownPaths);
                ReportScrubber sc = new ReportScrubber(labels, serials, paths);

                Dictionary<string, object> root = new Dictionary<string, object>();
                root["schema"] = 1;
                root["kind"] = kind;
                root["app"] = Program.Version;
                Dictionary<string, object> sys = Guard<Dictionary<string, object>>(delegate { return SystemInfo(sc); });
                root["os"] = Guard<string>(OsVersion);
                root["system"] = sys;
                root["net"] = Guard<string>(NetVersion);
                root["lang"] = L.Ru ? "ru" : "en";
                root["install"] = Guard<string>(PeekInstallId);       // created only when the report is sent or queued (EnsureInstall)
                root["mode"] = spec != null ? spec.Mode.ToString().ToLowerInvariant() : null;
                root["options"] = spec == null ? null : Options(spec);
                if (Demo)
                {
                    // screenshots: nothing of this machine
                    Dictionary<string, object> ds = new Dictionary<string, object>();
                    ds["edition"] = "Windows 11 Pro"; ds["arch"] = "x64"; ds["cpu"] = "AMD Ryzen 7 7700"; ds["cores"] = 16; ds["ramGB"] = 32; ds["uptimeH"] = 5;
                    root["system"] = ds; root["os"] = "10.0.26100"; root["net"] = "4.8.1"; root["install"] = DemoNoInstall ? null : "0123456789abcdef0123456789abcdef";
                }
                root["source"] = Guard<Dictionary<string, object>>(delegate { return Endpoint(src, hs, spec != null ? spec.Source : null, sc); });
                root["target"] = Guard<Dictionary<string, object>>(delegate { return Endpoint(dst, hd, spec != null ? spec.Target : null, sc); });

                string message = err != null ? err.Message : null;
                string key = MatchKey(message);
                r.ErrorKey = key;
                r.Expected = IsExpected(err, key);
                string[] frames = Frames(err);
                Dictionary<string, object> e = new Dictionary<string, object>();
                e["key"] = key;
                e["type"] = err != null ? err.GetType().Name : null;
                e["message"] = sc.Scrub(message);
                e["hresult"] = err != null ? "0x" + err.HResult.ToString("X8") : null;
                e["stack"] = new List<string>(frames);
                root["error"] = e;
                root["expected"] = r.Expected;
                root["phase"] = phase < 0 ? (object)null : phase;
                root["progress"] = progress < 0 || double.IsNaN(progress) ? (object)null : Math.Round(progress, 3);

                List<string> log = new List<string>();
                if (logLines != null)
                {
                    int from = Math.Max(0, logLines.Count - LogLines);
                    for (int i = from; i < logLines.Count; i++) log.Add(sc.Scrub(logLines[i] ?? ""));
                }
                root["log"] = log;
                r.Fingerprint = Fingerprint_(err, key);
                root["fingerprint"] = r.Fingerprint;

                r.Json = Serialize(root, log, e);
            }
            catch (Exception)
            {
                // last resort: a minimal report that cannot leak anything
                r.Json = "{\"schema\":1,\"kind\":\"" + kind + "\",\"app\":\"" + Program.Version + "\",\"expected\":false,\"log\":[],\"fingerprint\":\"" + (r.Fingerprint ?? "") + "\"}";
            }
            return r;
        }

        static string Serialize(Dictionary<string, object> root, List<string> log, Dictionary<string, object> e)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            string json = js.Serialize(root);
            while (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes && log.Count > 0)
            {
                log.RemoveAt(0);                        // the oldest lines go first
                json = js.Serialize(root);
            }
            if (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            {
                e["stack"] = new List<string>();
                json = js.Serialize(root);
            }
            return json;
        }

        delegate T Getter<T>();

        static T Guard<T>(Getter<T> g)
        {
            try { return g(); } catch (Exception) { return default(T); }
        }

        static Dictionary<string, object> Options(JobSpec s)
        {
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["vss"] = s.Vss;
            o["compress"] = s.Compress;
            o["grow"] = s.Grow;
            o["verifyWrite"] = s.VerifyWrite;
            o["encrypted"] = !string.IsNullOrEmpty(s.Password);
            return o;
        }

        // ---------------------------------------------------------------- the error

        /// <summary>Finds the L message the text came from (err.* keys, current language); null when none matches.</summary>
        public static string MatchKey(string message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            string best = null; int bestLen = -1;
            foreach (string k in ErrKeys)
            {
                try
                {
                    string t = L.F(k, "\u0001", "\u0001", "\u0001", "\u0001");
                    string[] parts = t.Split('\u0001');
                    StringBuilder rx = new StringBuilder("^");
                    int lit = 0;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (i > 0) rx.Append("(?:.*?)");
                        rx.Append(Regex.Escape(parts[i]));
                        lit += parts[i].Length;
                    }
                    rx.Append("$");
                    if (lit > bestLen && Regex.IsMatch(message, rx.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant))
                    { best = k; bestLen = lit; }
                }
                catch (Exception) { }
            }
            return best;
        }

        static readonly string[] ErrKeys = {
            "err.verifywrite", "err.verifyread", "err.open", "err.admin", "err.denied", "err.empty", "err.notimage", "err.version",
            "err.corrupt", "err.truncated", "err.password", "err.needpassword", "err.chunk", "err.nodisk", "err.systemtarget",
            "err.same", "err.small", "err.imageontarget", "err.imageonsource" };

        // Errors whose cause is what the user did: wrong or missing password, not an image, newer image version,
        // same disk, target too small / system disk / image on the target, access denied, file locked.
        static readonly string[] ExpectedKeys = {
            "err.password", "err.needpassword", "err.notimage", "err.version", "err.same", "err.small", "err.systemtarget",
            "err.imageontarget", "err.imageonsource", "err.denied", "err.admin" };

        static bool IsExpected(Exception err, string key)
        {
            if (key != null && Array.IndexOf(ExpectedKeys, key) >= 0) return true;
            if (err == null) return false;
            if (err is UnauthorizedAccessException) return true;
            // 0x80070020 sharing violation, 0x80070021 lock violation: another program holds the file
            int hr = err.HResult;
            return err is IOException && (hr == unchecked((int)0x80070020) || hr == unchecked((int)0x80070021));
        }

        static string[] Frames(Exception err)
        {
            List<string> r = new List<string>();
            try
            {
                if (err == null) return r.ToArray();
                StackFrame[] fr = new StackTrace(err, false).GetFrames();
                if (fr == null) return r.ToArray();
                foreach (StackFrame f in fr)
                {
                    System.Reflection.MethodBase m = f.GetMethod();
                    if (m == null) continue;
                    string t = m.DeclaringType != null ? m.DeclaringType.FullName : "?";
                    r.Add(t + "." + m.Name);
                    if (r.Count >= MaxStack) break;
                }
            }
            catch (Exception) { }
            return r.ToArray();
        }

        /// <summary>SHA-256 of exception type, message key and the first three frames inside DiskDuplicator, digits removed.</summary>
        static string Fingerprint_(Exception err, string key)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(err != null ? err.GetType().Name : "").Append('|').Append(key ?? "");
            int n = 0;
            foreach (string f in Frames(err))
            {
                if (!f.StartsWith("DiskDuplicator.", StringComparison.Ordinal)) continue;
                sb.Append('|').Append(f);
                if (++n >= 3) break;
            }
            string input = Regex.Replace(sb.ToString(), @"\d", "");
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                StringBuilder hex = new StringBuilder();
                foreach (byte b in h) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        // ---------------------------------------------------------------- system and disks

        [StructLayout(LayoutKind.Sequential)]
        struct MemStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus s);
        [DllImport("kernel32.dll")] static extern ulong GetTickCount64();

        static object RegValue(string path, string name)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(path))
                    return k != null ? k.GetValue(name) : null;
            }
            catch (Exception) { return null; }
        }

        const string NtKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

        static string OsVersion()
        {
            object build = RegValue(NtKey, "CurrentBuildNumber");
            object major = RegValue(NtKey, "CurrentMajorVersionNumber"), minor = RegValue(NtKey, "CurrentMinorVersionNumber");
            if (build != null && major != null) return major + "." + (minor ?? 0) + "." + build;
            return Environment.OSVersion.Version.ToString();
        }

        static string NetVersion()
        {
            object o = RegValue(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release");
            if (o == null) return Environment.Version.ToString();
            int rel = Convert.ToInt32(o);
            int[] min = { 533320, 528040, 461808, 461308, 460798, 394802, 394254, 393295, 379893, 378675, 378389 };
            string[] ver = { "4.8.1", "4.8", "4.7.2", "4.7.1", "4.7", "4.6.2", "4.6.1", "4.6", "4.5.2", "4.5.1", "4.5" };
            for (int i = 0; i < min.Length; i++) if (rel >= min[i]) return ver[i];
            return Environment.Version.ToString();
        }

        static Dictionary<string, object> SystemInfo(ReportScrubber sc)
        {
            Dictionary<string, object> s = new Dictionary<string, object>();
            string edition = null;
            try
            {
                edition = RegValue(NtKey, "ProductName") as string;
                object b = RegValue(NtKey, "CurrentBuildNumber");
                int build; if (b != null && int.TryParse(b.ToString(), out build) && build >= 22000 && edition != null)
                    edition = edition.Replace("Windows 10", "Windows 11");     // the registry keeps the old name on Windows 11
            }
            catch (Exception) { }
            s["edition"] = sc.Scrub(edition);

            string arch = null;
            try
            {
                string w = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
                if (w != null && w.ToUpperInvariant() == "ARM64") arch = "arm64";
                else arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
            }
            catch (Exception) { }
            s["arch"] = arch;

            string cpu = null;
            try
            {
                object c = RegValue(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
                if (c != null) cpu = Regex.Replace(c.ToString().Trim(), @"\s+", " ");
            }
            catch (Exception) { }
            s["cpu"] = sc.Scrub(cpu);
            s["cores"] = Guard<object>(delegate { return Environment.ProcessorCount; });
            s["ramGB"] = Guard<object>(delegate
            {
                MemStatus m = new MemStatus(); m.Length = (uint)Marshal.SizeOf(typeof(MemStatus));
                return GlobalMemoryStatusEx(ref m) ? (object)(long)Math.Round(m.TotalPhys / 1073741824.0) : null;
            });
            s["uptimeH"] = Guard<object>(delegate { return (long)(GetTickCount64() / 3600000UL); });
            return s;
        }

        static double Gb(long bytes) { return Math.Round(bytes / 1073741824.0, bytes >= 10737418240L ? 0 : 1); }

        static Dictionary<string, object> Endpoint(DiskInfo d, HealthReport h, string endpoint, ReportScrubber sc)
        {
            if (d == null)
            {
                if (string.IsNullOrEmpty(endpoint)) return null;
                Dictionary<string, object> f = new Dictionary<string, object>();
                f["type"] = Jobs.IsDisk(endpoint) ? "disk" : "file";
                if (!Jobs.IsDisk(endpoint))
                    try { if (File.Exists(endpoint)) f["sizeGB"] = Gb(new FileInfo(endpoint).Length); } catch (Exception) { }
                return f;
            }
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["type"] = "disk";
            o["bus"] = string.IsNullOrEmpty(d.Bus) ? null : sc.Scrub(d.Bus);
            o["style"] = Guard<string>(delegate { return d.Number >= 0 && d.Size > 0 ? Style(d) : null; });
            o["sizeGB"] = Gb(d.Size);
            o["model"] = string.IsNullOrEmpty(d.Model) ? null : sc.Scrub(d.Model.Trim());
            string fw = h != null && !string.IsNullOrEmpty(h.Firmware) ? h.Firmware.Trim() : null;
            o["firmware"] = sc.Scrub(fw);
            o["sector"] = d.SectorSize;
            if (h == null) o["health"] = null;
            else
            {
                Dictionary<string, object> hh = new Dictionary<string, object>();
                hh["percent"] = h.Score >= 0 ? (object)h.Score : null;
                hh["tempC"] = h.Temp >= 0 ? (object)h.Temp : null;
                hh["mediaErrors"] = h.NvmeMedia;
                hh["reallocated"] = h.Realloc;
                o["health"] = hh;
            }
            List<object> parts = new List<object>();
            if (d.Volumes != null)
                foreach (VolumeInfo v in d.Volumes)
                {
                    if (v == null) continue;
                    Dictionary<string, object> p = new Dictionary<string, object>();
                    p["fs"] = string.IsNullOrEmpty(v.FileSystem) ? null : v.FileSystem;
                    p["sizeGB"] = Gb(v.Length);
                    p["usedGB"] = UsedGb(v);
                    parts.Add(p);
                }
            o["partitions"] = parts;
            return o;
        }

        static object UsedGb(VolumeInfo v)
        {
            try
            {
                if (string.IsNullOrEmpty(v.Letters)) return null;
                DriveInfo di = new DriveInfo(v.Letters.Substring(0, 1));
                if (!di.IsReady) return null;
                return Gb(di.TotalSize - di.TotalFreeSpace);
            }
            catch (Exception) { return null; }
        }

        /// <summary>"GPT", "MBR" or "RAW": reads the first sectors of the disk (read only).</summary>
        static string Style(DiskInfo d)
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle h = Native.CreateFileW(@"\\.\PhysicalDrive" + d.Number, Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                int ss = d.SectorSize > 0 ? d.SectorSize : 512;
                int n = Math.Max(ss * 2, 4096);
                byte[] b = new byte[n];
                using (FileStream fs = new FileStream(h, FileAccess.Read, 1, false))
                    if (fs.Read(b, 0, n) < n) return null;
                if (Encoding.ASCII.GetString(b, ss, 8) == "EFI PART") return "GPT";
                if (b[510] == 0x55 && b[511] == 0xAA) return "MBR";
                return "RAW";
            }
        }

        // ---------------------------------------------------------------- settings and install id

        /// <summary>For tests: DD_REPORTS_DIR moves the reports folder (and keeps the install id out of the registry).</summary>
        static string DirOverride { get { string d = Environment.GetEnvironmentVariable("DD_REPORTS_DIR"); return string.IsNullOrEmpty(d) ? null : d; } }

        /// <summary>The install id if one already exists; creates nothing (building a report must leave no trace before the user agrees).</summary>
        public static string PeekInstallId()
        {
            string over = DirOverride;
            if (over != null)
            {
                string f = Path.Combine(over, "install.id");
                return File.Exists(f) ? File.ReadAllText(f).Trim() : null;
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DiskDuplicator"))
            {
                string id = k != null ? k.GetValue("ReportId") as string : null;
                return string.IsNullOrEmpty(id) ? null : id;
            }
        }

        const string NoInstall = "\"install\":null";

        /// <summary>Called when the user has agreed (Send, Enqueue): a report built without an id gets the real one now, created if needed.</summary>
        void EnsureInstall()
        {
            try
            {
                int i = Json != null ? Json.IndexOf(NoInstall, StringComparison.Ordinal) : -1;
                if (i >= 0) Json = Json.Substring(0, i) + "\"install\":\"" + InstallId() + "\"" + Json.Substring(i + NoInstall.Length);
            }
            catch (Exception) { }
        }

        /// <summary>The text for the "what will be sent" card: without an id yet, the line says one will be made when sending.</summary>
        public string PreviewJson()
        {
            string j = Json ?? "";
            int i = j.IndexOf(NoInstall, StringComparison.Ordinal);
            if (i >= 0) j = j.Substring(0, i) + "\"install\":\"" + L.T("rep.install") + "\"" + j.Substring(i + NoInstall.Length);
            return j;
        }

        public static string InstallId()
        {
            string over = DirOverride;
            if (over != null)
            {
                Directory.CreateDirectory(over);
                string f = Path.Combine(over, "install.id");
                if (File.Exists(f)) return File.ReadAllText(f).Trim();
                string g = Guid.NewGuid().ToString("N");
                File.WriteAllText(f, g);
                return g;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\DiskDuplicator"))
            {
                string id = k.GetValue("ReportId") as string;
                if (string.IsNullOrEmpty(id)) { id = Guid.NewGuid().ToString("N"); k.SetValue("ReportId", id); }
                return id;
            }
        }

        /// <summary>Deletes the install id; the next report gets a new random one. Returns the new id.</summary>
        public static string ResetInstallId()
        {
            string over = DirOverride;
            if (over != null) { try { File.Delete(Path.Combine(over, "install.id")); } catch (Exception) { } return InstallId(); }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\DiskDuplicator"))
                k.DeleteValue("ReportId", false);
            return InstallId();
        }

        /// <summary>HKCU\Software\DiskDuplicator, SendReports: "ask" (default), "always" or "never".</summary>
        public static string SendReports
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DiskDuplicator"))
                    {
                        string v = k != null ? k.GetValue("SendReports") as string : null;
                        if (v != null) { v = v.Trim().ToLowerInvariant(); if (v == "always" || v == "never") return v; }
                    }
                }
                catch (Exception) { }
                return "ask";
            }
            set
            {
                string v = (value ?? "").Trim().ToLowerInvariant();
                if (v != "always" && v != "never" && v != "ask") throw new ArgumentException("SendReports must be ask, always or never");
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\DiskDuplicator"))
                    k.SetValue("SendReports", v);
            }
        }

        // ---------------------------------------------------------------- sending

        /// <summary>Demo (screenshots): the system and install fields are fixed values, not read from this machine.</summary>
        public static bool Demo, DemoNoInstall;     // DemoNoInstall: the state before the first send, no install id yet

        // TODO(owner): CHANGE-ME is a placeholder. The real address is known only after the Worker is deployed (docs/ERROR-REPORTS.md, question 2).
        // While it contains CHANGE-ME nothing is sent: reports count as offline and go to the outbox.
        public const string ReportEndpoint = "https://dd-reports.CHANGE-ME.workers.dev/v1/report";
        /// <summary>Public application key, must equal APP_KEY in server/reports/wrangler.toml. Not a secret.</summary>
        public const string AppKey = "dd-public-app-key-1";

        /// <summary>The address to post to, or null when sending is not possible (placeholder address, or a DD_REPORT_URL that is not allowed).</summary>
        public static string ReportUrl
        {
            get
            {
                string u = Environment.GetEnvironmentVariable("DD_REPORT_URL");
                bool over = !string.IsNullOrEmpty(u);
                if (!over) u = ReportEndpoint;
                if (u.IndexOf("CHANGE-ME", StringComparison.OrdinalIgnoreCase) >= 0) return null;
                if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return u;
                if (over && (IsLocalHttp(u, "http://127.0.0.1") || IsLocalHttp(u, "http://localhost"))) return u;
                return null;
            }
        }

        static bool IsLocalHttp(string u, string prefix)
        {
            if (!u.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return u.Length == prefix.Length || u[prefix.Length] == ':' || u[prefix.Length] == '/';
        }

        /// <summary>Posts the report. Returns the report id (R-XXXXX) from the answer, or null on any failure. Never throws.</summary>
        public string Send() { return Send(10000); }

        public string Send(int timeoutMs)
        {
            try
            {
                string url = ReportUrl;
                if (url == null || Json == null) return null;
                EnsureInstall();
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.UserAgent = "DiskDuplicator/" + Program.Version;
                req.ContentType = "application/json";
                req.Headers["X-DD-App"] = AppKey;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.ServicePoint.Expect100Continue = false;
                byte[] body = new UTF8Encoding(false).GetBytes(Json);
                req.ContentLength = body.Length;
                using (Stream rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    if ((int)resp.StatusCode < 200 || (int)resp.StatusCode > 299) return null;
                    Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(sr.ReadToEnd()) as Dictionary<string, object>;
                    string id = d != null && d.ContainsKey("id") ? d["id"] as string : null;
                    return id != null && Regex.IsMatch(id, @"^R-[A-Za-z0-9]{3,16}$") ? id : null;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>For a report the user agreed to send: puts it into the outbox, tries to send it and removes it from the outbox when that worked.
        /// Returns the id, or null when it stays queued. Blocking.</summary>
        public string SendOrQueue(int timeoutMs)
        {
            string path = Enqueue();
            string id = Send(timeoutMs);
            if (id != null) DeleteOutbox(path);
            return id;
        }

        /// <summary>At program start: sends the outbox once, on a background thread.</summary>
        public static void SendOutboxInBackground()
        {
            try
            {
                System.Threading.Thread t = new System.Threading.Thread(delegate() { SendOutbox(); });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception) { }
        }

        /// <summary>Sends the queued reports once (blocking; call from a background thread). A sent report leaves the outbox. Returns how many were sent.</summary>
        public static int SendOutbox()
        {
            int sent = 0;
            try
            {
                if (ReportUrl == null) return 0;
                foreach (string path in ListOutbox())
                {
                    ErrorReport r = new ErrorReport();
                    try { r.Json = File.ReadAllText(path, Encoding.UTF8); r.Kind = "queued"; } catch (Exception) { continue; }
                    if (r.Send() == null) break;        // offline or refused: the rest waits for the next start
                    DeleteOutbox(path);
                    sent++;
                }
            }
            catch (Exception) { }
            return sent;
        }

        /// <summary>The same JSON with line breaks and indentation, for the "what will be sent" card.</summary>
        public static string Pretty(string json)
        {
            if (json == null) return "";
            StringBuilder sb = new StringBuilder();
            int depth = 0; bool inStr = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inStr)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                    else if (c == '"') inStr = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inStr = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        if (i + 1 < json.Length && (json[i + 1] == '}' || json[i + 1] == ']')) { sb.Append(c).Append(json[++i]); break; }
                        depth++; sb.Append(c).Append("\r\n").Append(' ', depth * 2); break;
                    case '}':
                    case ']': depth = Math.Max(0, depth - 1); sb.Append("\r\n").Append(' ', depth * 2).Append(c); break;
                    case ',': sb.Append(c).Append("\r\n").Append(' ', depth * 2); break;
                    case ':': sb.Append(": "); break;
                    default: if (!char.IsWhiteSpace(c)) sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------- local copies and the outbox

        public static string ReportsDir
        {
            get
            {
                string over = DirOverride;
                if (over != null) return over;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"DiskDuplicator\reports");
            }
        }

        public static string OutboxDir { get { return Path.Combine(ReportsDir, "outbox"); } }

        /// <summary>Writes the local copy (reports\&lt;UTC timestamp&gt;-&lt;kind&gt;.json), keeps the last 20. Returns the path, or null on failure.</summary>
        public string SaveLocal()
        {
            try { return Store(ReportsDir, KeepReports, 0); }
            catch (Exception) { return null; }
        }

        /// <summary>Puts the report into reports\outbox for sending later. Keeps at most 20 files younger than 14 days. Returns the path, or null.</summary>
        public string Enqueue()
        {
            try { EnsureInstall(); return Store(OutboxDir, KeepOutbox, OutboxDays); }
            catch (Exception) { return null; }
        }

        /// <summary>Paths of the queued reports, oldest first (after dropping the expired and the surplus ones).</summary>
        public static List<string> ListOutbox()
        {
            List<string> r = new List<string>();
            try { Prune(OutboxDir, KeepOutbox, OutboxDays); r.AddRange(Files(OutboxDir)); } catch (Exception) { }
            return r;
        }

        public static void DeleteOutbox(string path)
        {
            try
            {
                if (path != null && string.Equals(Path.GetFullPath(Path.GetDirectoryName(path)), Path.GetFullPath(OutboxDir), StringComparison.OrdinalIgnoreCase))
                    File.Delete(path);
            }
            catch (Exception) { }
        }

        static List<string> Files(string dir)
        {
            List<string> f = new List<string>();
            if (Directory.Exists(dir)) f.AddRange(Directory.GetFiles(dir, "*.json"));
            f.Sort(StringComparer.Ordinal);
            return f;
        }

        string Store(string dir, int keep, int maxDays)
        {
            Directory.CreateDirectory(dir);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'");
            string path = Path.Combine(dir, stamp + "-" + Kind + ".json");
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, stamp + "-" + Kind + "-" + i + ".json");
            File.WriteAllText(path, Json, new UTF8Encoding(false));
            Prune(dir, keep, maxDays);
            return path;
        }

        static void Prune(string dir, int keep, int maxDays)
        {
            List<string> f = Files(dir);
            if (maxDays > 0)
                for (int i = f.Count - 1; i >= 0; i--)
                    if (File.GetLastWriteTimeUtc(f[i]) < DateTime.UtcNow.AddDays(-maxDays))
                    { try { File.Delete(f[i]); } catch (Exception) { } f.RemoveAt(i); }
            for (int i = 0; i < f.Count - keep; i++)
                try { File.Delete(f[i]); } catch (Exception) { }
        }

        // ---------------------------------------------------------------- self-test (hidden CLI command report-selftest)

        const string PlantPath = @"C:\Users\Planted\Secret Stuff\data.img", PlantLabel = "PLANTEDLABEL", PlantSerial = "SN-PLANTED-12345";

        static void ThrowIo(string text) { throw new IOException(text); }
        static void ThrowImage(string text) { throw new ImageException(text); }

        static Exception Catch(Action a)
        {
            try { a(); } catch (Exception e) { return e; }
            return null;
        }

        public static int SelfTest(Action<string> log)
        {
            string fail = null;
            try { fail = RunSelfTest(log); }
            catch (Exception ex) { fail = "unexpected " + ex.GetType().Name + ": " + ex.Message; }
            log(fail == null ? "report selftest OK" : "report selftest FAILED: " + fail);
            return fail == null ? 0 : 1;
        }

        static string RunSelfTest(Action<string> log)
        {
            if (DirOverride == null) return "DD_REPORTS_DIR is not set";
            string user = Environment.UserName, pc = Environment.MachineName;

            DiskInfo src = new DiskInfo();
            src.Number = -1; src.Model = "Fake SSD 1TB"; src.Serial = PlantSerial; src.Bus = "NVMe"; src.Size = 1000L * 1000 * 1000 * 1000;
            VolumeInfo vol = new VolumeInfo(); vol.Label = PlantLabel; vol.Letters = ""; vol.FileSystem = "NTFS"; vol.Length = src.Size / 2;
            src.Volumes.Add(vol);
            DiskInfo dst = new DiskInfo(); dst.Number = -1; dst.Model = "Fake USB"; dst.Serial = "TARGETSERIAL99"; dst.Bus = "USB"; dst.Size = 2000L * 1000 * 1000 * 1000;
            HealthReport hs = new HealthReport(); hs.Score = 97; hs.Temp = 41; hs.Firmware = "FW1";

            JobSpec spec = new JobSpec(); spec.Mode = JobMode.Clone; spec.Source = PlantPath; spec.Target = "disk:9"; spec.Password = "x";

            Func<string, int, List<string>> mkLog = delegate(string tag, int n)
            {
                List<string> l = new List<string>();
                for (int i = 0; i < 100; i++) l.Add("old line " + i);
                l.Add("Reading " + PlantPath + " on " + pc + " as " + user + " from \\\\fileserver\\share\\dir\\x.img");
                l.Add("Volume " + PlantLabel + " serial " + PlantSerial + " device \\\\.\\PhysicalDrive3 offset " + n + " " + tag);
                l.Add(new string('z', 1000));
                return l;
            };

            string text1 = "Write failed at " + PlantPath + " offset 111 user " + user + " on " + pc + " label " + PlantLabel + " serial " + PlantSerial;
            string text2 = "Write failed at D:\\other\\place.img offset 99999 user " + user + " on " + pc + " label " + PlantLabel + " serial " + PlantSerial;
            Exception e1 = Catch(delegate { ThrowIo(text1); });
            Exception e2 = Catch(delegate { ThrowIo(text2); });
            Exception e3 = Catch(delegate { ThrowImage(L.T("err.password")); });

            ErrorReport r1 = FromJob(e1, spec, src, dst, hs, null, mkLog("a", 5), 1, 0.43);
            ErrorReport r2 = FromJob(e2, spec, src, dst, hs, null, mkLog("b", 77777), 1, 0.9);
            ErrorReport r3 = FromJob(e3, spec, src, dst, null, null, mkLog("c", 1), 0, 0.0);
            ErrorReport r4 = FromCrash(e1, new DiskInfo[] { src, dst });

            // a Cyrillic file name with spaces in a folder with spaces ("Мои образы\Фото Маши.ddup"): once as a known path, once only in the log text
            string cyrPath = "D:\\" + "\u041C\u043E\u0438 \u043E\u0431\u0440\u0430\u0437\u044B" + "\\" + "\u0424\u043E\u0442\u043E \u041C\u0430\u0448\u0438.ddup";
            JobSpec spec2 = new JobSpec(); spec2.Mode = JobMode.Backup; spec2.Source = "disk:1"; spec2.Target = cyrPath;
            List<string> cl = new List<string>(); cl.Add("Image: " + cyrPath); cl.Add("saved as " + cyrPath.ToUpperInvariant() + " done");
            Exception e5 = Catch(delegate { ThrowIo("Cannot write " + cyrPath + ": disk full"); });
            ErrorReport r5 = FromJob(e5, spec2, null, null, null, null, cl, 0, 0.1);
            ErrorReport r6 = FromJob(e5, null, null, null, null, null, cl, 0, 0.1);
            ErrorReport[] all = { r1, r2, r3, r4, r5, r6 };
            JavaScriptSerializer js = new JavaScriptSerializer();
            for (int i = 0; i < all.Length; i++)
            {
                string j = all[i].Json;
                Dictionary<string, object> d;
                try { d = (Dictionary<string, object>)js.DeserializeObject(j); } catch (Exception) { return "report " + (i + 1) + " is not valid JSON"; }
                if (Convert.ToInt32(d["schema"]) != 1) return "report " + (i + 1) + " schema is not 1";
                if (Encoding.UTF8.GetByteCount(j) > MaxJsonBytes) return "report " + (i + 1) + " is larger than 64 KB";
                foreach (string secret in new string[] { PlantPath, "Secret Stuff", "Planted", PlantLabel, PlantSerial, "TARGETSERIAL99", "fileserver", "other\\\\place", "\u0424\u043E\u0442\u043E", "\u041C\u0430\u0448\u0438", "\u041C\u043E\u0438", "\u043E\u0431\u0440\u0430\u0437\u044B" })
                    if (j.IndexOf(secret, StringComparison.OrdinalIgnoreCase) >= 0) return "report " + (i + 1) + " contains '" + secret + "'";
                if (user != null && user.Length >= 2 && Word(user).IsMatch(j)) return "report " + (i + 1) + " contains the user name";
                if (pc != null && pc.Length >= 2 && Word(pc).IsMatch(j)) return "report " + (i + 1) + " contains the computer name";
                if (d["log"] is object[] && ((object[])d["log"]).Length > 0)
                {
                    object[] lg = (object[])d["log"];
                    if (lg.Length > LogLines) return "report " + (i + 1) + " has more than 40 log lines";
                    foreach (object o in lg) if (o.ToString().Length > ReportScrubber.MaxLine) return "report " + (i + 1) + " has a log line over 300 characters";
                }
            }
            if (r1.Json.IndexOf("PhysicalDrive3", StringComparison.Ordinal) < 0) return "\\\\.\\PhysicalDrive3 was removed";
            if (r1.Json.IndexOf("<path>", StringComparison.Ordinal) < 0 && r1.Json.IndexOf("\\u003cpath\\u003e", StringComparison.Ordinal) < 0) return "no <path> placeholder";
            if (r1.Fingerprint != r2.Fingerprint) return "same error with different offsets and paths gives different fingerprints";
            if (r1.Fingerprint == r3.Fingerprint) return "different errors give the same fingerprint";
            if (!r3.Expected || r3.ErrorKey != "err.password") return "wrong password is not classified as expected (key " + r3.ErrorKey + ")";
            if (r1.Expected) return "a write failure is classified as expected";
            if (new ReportScrubber(null, null).Scrub(new string('q', 1000)).Length != ReportScrubber.MaxLine) return "line is not cut to 300 characters";

            // the 64 KB limit: many large log lines are dropped oldest first
            List<string> big = new List<string>();
            for (int i = 0; i < 5000; i++) big.Add(new string('x', 280) + i);
            ErrorReport rb = FromJob(e1, spec, src, dst, hs, null, big, 1, 0.5);
            if (Encoding.UTF8.GetByteCount(rb.Json) > MaxJsonBytes) return "large report is over 64 KB";

            // local copies: more than 20 are written, 20 stay; the outbox is a separate folder
            string dir = ReportsDir;
            foreach (string f in Files(dir)) File.Delete(f);
            for (int i = 0; i < 25; i++)
                if (all[i % all.Length].SaveLocal() == null) return "SaveLocal failed";
            if (Files(dir).Count != KeepReports) return "expected " + KeepReports + " local copies, found " + Files(dir).Count;
            foreach (string f in ListOutbox()) DeleteOutbox(f);
            string q1 = r1.Enqueue(), q2 = r3.Enqueue();
            if (q1 == null || q2 == null || ListOutbox().Count != 2) return "outbox does not hold 2 reports";
            DeleteOutbox(q1);
            if (ListOutbox().Count != 1) return "DeleteOutbox did not delete";
            File.SetLastWriteTimeUtc(q2, DateTime.UtcNow.AddDays(-OutboxDays - 1));
            if (ListOutbox().Count != 0) return "an outbox report older than 14 days was kept";
            for (int i = 0; i < 25; i++) r2.Enqueue();
            if (ListOutbox().Count != KeepOutbox) return "outbox is not capped at " + KeepOutbox;
            foreach (string f in ListOutbox()) DeleteOutbox(f);

            string id = InstallId();
            if (id.Length < 16 || InstallId() != id) return "install id is not stable";
            if (ResetInstallId() == id) return "install id was not reset";

            log("fingerprint " + r1.Fingerprint);
            log("expected(key) " + r3.ErrorKey);
            return null;
        }

        static Regex Word(string s)
        {
            return new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(s) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
