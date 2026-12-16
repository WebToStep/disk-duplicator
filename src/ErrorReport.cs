using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DiskDuplicator
{
    /// <summary>
    /// Personal details met while a job runs, kept only to clean error reports: volume labels and the host name read from an image's
    /// metadata, the file name an image was made from, and the labels and serial numbers of the disks the job opened. Thread-safe.
    /// </summary>
    internal sealed class ReportSecrets
    {
        readonly object sync = new object();
        readonly List<string> labels = new List<string>(), hosts = new List<string>(), files = new List<string>(), serials = new List<string>();

        static void Add(List<string> l, string v)
        {
            if (v == null) return;
            v = v.Trim();
            if (v.Length > 0 && !l.Contains(v)) l.Add(v);
        }

        public void AddLabel(string v) { lock (sync) Add(labels, v); }
        public void AddHost(string v) { lock (sync) Add(hosts, v); }
        public void AddFile(string v) { lock (sync) Add(files, v); }
        public void AddSerial(string v) { lock (sync) Add(serials, v); }

        public void AddDisk(DiskInfo d)
        {
            if (d == null) return;
            AddSerial(d.Serial);
            if (d.Volumes != null)
                foreach (VolumeInfo v in d.Volumes)
                    if (v != null) AddLabel(v.Label);
        }

        public List<string> Labels { get { lock (sync) return new List<string>(labels); } }
        public List<string> Hosts { get { lock (sync) return new List<string>(hosts); } }
        public List<string> Files { get { lock (sync) return new List<string>(files); } }
        public List<string> Serials { get { lock (sync) return new List<string>(serials); } }
    }

    /// <summary>
    /// Removes personal details from text that goes into an error report: paths, volume labels, disk serial numbers, the user,
    /// domain and computer names, the host name of the computer an image was made on, e-mail and IPv4 addresses and GUIDs.
    /// Applied to the error message and to every log line. Two layers:
    /// 1. Lines made from the program's own log templates (Strings.cs, both languages) are recognised, and the template arguments
    ///    that hold a path, a volume label or a host name are replaced whatever their text is.
    /// 2. Everything else goes through exact replacement of the known values, then pattern rules.
    /// \\.\PhysicalDriveN is kept: it holds nothing personal and is needed to read the report.
    /// </summary>
    internal sealed class ReportScrubber
    {
        public const int MaxLine = 300;
        const RegexOptions Opt = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

        // One folder name: anything but separators and the characters Windows forbids; spaces allowed.
        const string Seg = @"[^\\/:*?""<>|\r\n]*";
        // A last name ending in one of the program's own extensions ends right there, so the text after it stays readable.
        const string Ext = @"[^\\/:*?""<>|\r\n]*?\.(?:ddup|img|vhdx?|iso|bin|raw)(?![\p{L}\p{N}])";
        // Any other last name: a name may contain spaces and need not have an extension, so it cannot be told from the words after it.
        // The safe rule: it runs to the end of the line, or to the first quote, < > |, ": ", ", ", "; ", " (" or " — ".
        // Over-scrubbing loses a few words of an error message; under-scrubbing would leak a file name.
        const string Tail = @"(?:[^\\/*?""<>|\r\n:]|:(?! ))*?(?=$|[\r\n""'<>|«»“”]|: |, |; | \(| [—–] )";
        const string Body = "(?:" + Seg + @"[\\/])*(?:" + Ext + "|" + Tail + ")";
        // Where a path may start inside quotes.
        const string QStart = @"(?:[A-Za-z]:[\\/]|\\|/|file:|%[A-Za-z_][\w()]*%|\.{1,2}[\\/]|~[\\/])";
        const string NoWordBefore = @"(?<![\p{L}\p{N}\\/.:%~$_<>-])";

        static readonly Regex VolumeDevice = new Regex(@"\\\\[.?]\\Volume\{[0-9a-f-]{36}\}\\?", Opt);
        // .NET and Windows quote paths in their messages: everything up to the closing quote is the path, spaces included.
        static readonly Regex[] Quoted = {
            new Regex(@"""(?:" + QStart + @"|(?=[^""\r\n]*\\))[^""\r\n]*""", Opt),
            new Regex(@"«(?:" + QStart + @"|(?=[^»\r\n]*\\))[^»\r\n]*»", Opt),
            new Regex(@"“(?:" + QStart + @"|(?=[^”\r\n]*\\))[^”\r\n]*”", Opt),
            new Regex(@"'" + QStart + @"[^'\r\n]*'", Opt) };
        static readonly string[] QuotedRepl = { "\"<path>\"", "«<path>»", "“<path>”", "'<path>'" };
        static readonly Regex FileUri = new Regex(@"file:/*[^\s'""<>|]*", Opt);
        static readonly Regex Email = new Regex(@"[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", Opt);
        static readonly Regex Ipv4 = new Regex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])", Opt);
        static readonly Regex Guid_ = new Regex(@"\{?[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\}?", Opt);
        static readonly Regex[] PathRules = {
            new Regex(@"\\\\\?\\(?:UNC\\|[A-Za-z]:\\)?" + Body, Opt),                               // \\?\C:\dir, \\?\UNC\server\share
            new Regex(@"\\\\(?![.?]\\)[^\\/:*?""<>|\s]+[\\/]" + Body, Opt),                         // \\server\share\dir (not \\.\ and not \\?\)
            new Regex(@"(?<![\p{L}\p{N}])[A-Za-z]:[\\/]" + Body, Opt),                              // C:\dir\file, C:/dir/file
            new Regex(@"%[A-Za-z_][\w()]*%[\\/]" + Body, Opt),                                      // %USERPROFILE%\dir
            new Regex(NoWordBefore + @"\\(?=[^\\\s])[^\\/:*?""<>|\r\n]+[\\/]" + Body, Opt),         // \Users\dir (rooted, no drive)
            new Regex(NoWordBefore + @"(?:\.{1,2}|[\p{L}\p{N}_$~()-][\p{L}\p{N}_.$~()-]*)\\" + Body, Opt) };  // dir\file, ..\dir\file, DOMAIN\name
        // A volume line of an image's description (ImageInfo.Describe) or of "list": letters, file system, size, label.
        static readonly Regex VolumeLine = new Regex(@"^(\s+(?:—|-{1,2}|[A-Za-z]:(?:[ ,;]+[A-Za-z]:)*)\s{2}\S*\s{2}[\d.,]+\s?\S{1,3}\s{2})\S.*$", Opt);
        static readonly Regex LettersOrSize = new Regex(@"^(?:[A-Za-z]:(?:[ ,;]+[A-Za-z]:)*|[\d.,]+\s?\S{1,3})$", Opt);
        static readonly Regex Device = new Regex(@"^(?:\\\\\.\\PhysicalDrive\d+|disk:\d+|<path>)$", Opt);
        static readonly Regex FileName = new Regex(@"\.\p{L}[\p{L}\p{N}]{0,7}$", Opt);

        sealed class Template { public Regex Rx; public string Roles; }

        // Roles of the arguments {0}, {1}, ...: p path, l volume label (kept when it is drive letters or a size), h host name,
        // m disk model (a file name for an image of a file), r a message (scrubbed again), - other (pattern rules only).
        static readonly string[][] TemplateRoles = {
            new string[] { "info.created", "-h" }, new string[] { "info.disk", "m--" },
            new string[] { "log.vss", "l" }, new string[] { "log.vssfail", "lr" }, new string[] { "log.used", "l--" },
            new string[] { "log.writing", "p" }, new string[] { "log.reading", "p" }, new string[] { "log.error", "r" },
            new string[] { "err.open", "pr" }, new string[] { "err.denied", "p" } };
        static List<Template> templates;

        static List<Template> Templates()
        {
            List<Template> t = templates;
            if (t != null) return t;
            t = new List<Template>();
            foreach (string[] sp in TemplateRoles)
                foreach (string text in L.All(sp[0]))
                {
                    StringBuilder rx = new StringBuilder("^");
                    int last = 0;
                    foreach (Match m in Regex.Matches(text, @"\{(\d)\}"))
                    {
                        rx.Append(Regex.Escape(text.Substring(last, m.Index - last)));
                        rx.Append("(?<a").Append(m.Groups[1].Value).Append(">.*?)");
                        last = m.Index + m.Length;
                    }
                    rx.Append(Regex.Escape(text.Substring(last))).Append('$');
                    Template x = new Template();
                    x.Rx = new Regex(rx.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
                    x.Roles = sp[1];
                    t.Add(x);
                }
            templates = t;
            return t;
        }

        readonly List<Regex> serials = new List<Regex>();
        readonly List<Regex> pathsFull = new List<Regex>(), pathsFile = new List<Regex>();
        readonly List<Regex> labels = new List<Regex>();
        readonly List<KeyValuePair<Regex, string>> accounts = new List<KeyValuePair<Regex, string>>();
        readonly List<KeyValuePair<Regex, string>> names = new List<KeyValuePair<Regex, string>>();

        public ReportScrubber(IEnumerable<string> volumeLabels, IEnumerable<string> diskSerials) : this(volumeLabels, diskSerials, null, null) { }

        public ReportScrubber(IEnumerable<string> volumeLabels, IEnumerable<string> diskSerials, IEnumerable<string> knownPaths) : this(volumeLabels, diskSerials, knownPaths, null) { }

        /// <summary>knownPaths: paths the program itself works with (image files, folders). Replaced exactly, before the pattern search.
        /// secrets (may be null): what the job met (labels and host name of an image, ...).</summary>
        public ReportScrubber(IEnumerable<string> volumeLabels, IEnumerable<string> diskSerials, IEnumerable<string> knownPaths, ReportSecrets secrets)
        {
            List<string> full = new List<string>(), files = new List<string>();
            if (knownPaths != null)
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
            if (secrets != null)
                foreach (string f in secrets.Files)
                    if (f.Length >= 3 && !files.Contains(f)) files.Add(f);
            full.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
            files.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
            foreach (string t in full) pathsFull.Add(new Regex(Regex.Escape(t), Opt));
            foreach (string t in files) pathsFile.Add(new Regex(Regex.Escape(t), Opt));

            List<string> ser = new List<string>();
            if (diskSerials != null) ser.AddRange(diskSerials);
            if (secrets != null) ser.AddRange(secrets.Serials);
            foreach (string s in ser)
            {
                if (s == null) continue;
                string t = s.Trim();
                AddSerial(t);
                AddSerial(t.TrimEnd('.'));
                AddSerial(Regex.Replace(t, @"\s+", ""));
                AddSerial(Regex.Replace(t, @"[\s\-_.:/]+", ""));        // WD-WX12 also as WDWX12
            }

            List<string> lab = new List<string>();
            if (volumeLabels != null) lab.AddRange(volumeLabels);
            if (secrets != null) lab.AddRange(secrets.Labels);
            lab.Sort(delegate(string a, string b) { return (b ?? "").Length.CompareTo((a ?? "").Length); });
            foreach (string s in lab)
                if (s != null && s.Trim().Length >= 2) labels.Add(Word(s.Trim()));

            string user = SafeUser(), pc = SafeMachine(), dom = SafeDomain();
            if (!string.IsNullOrEmpty(dom) && !string.IsNullOrEmpty(user))
                accounts.Add(new KeyValuePair<Regex, string>(new Regex(Regex.Escape(dom) + @"\\" + Regex.Escape(user), Opt), "<user>"));
            AddName(user, "<user>");
            AddName(pc, "<pc>");
            if (dom != null && !string.Equals(dom, pc, StringComparison.OrdinalIgnoreCase)) AddName(dom, "<domain>");
            if (secrets != null) foreach (string h in secrets.Hosts) AddName(h, "<pc>");
        }

        static string SafeUser() { try { return Environment.UserName; } catch (Exception) { return null; } }
        static string SafeMachine() { try { return Environment.MachineName; } catch (Exception) { return null; } }
        static string SafeDomain() { try { return Environment.UserDomainName; } catch (Exception) { return null; } }

        void AddSerial(string t)
        {
            if (t.Length < 3) return;
            Regex r = new Regex(Regex.Escape(t), Opt);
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
            return new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(s) + @"(?![\p{L}\p{N}])", Opt);
        }

        public string Scrub(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return Cut(ScrubLine(s, 0), MaxLine);
        }

        /// <summary>Layer 1: a line made from a known template has its personal arguments replaced; the rest goes to layer 2.</summary>
        string ScrubLine(string s, int depth)
        {
            if (string.IsNullOrEmpty(s)) return s;
            Match vl = VolumeLine.Match(s);
            if (vl.Success) return ScrubFree(vl.Groups[1].Value) + "<label>";
            if (depth < 3)
                foreach (Template t in Templates())
                {
                    Match m = t.Rx.Match(s);
                    if (!m.Success) continue;
                    List<KeyValuePair<Group, char>> args = new List<KeyValuePair<Group, char>>();
                    for (int i = 0; i < t.Roles.Length; i++)
                    {
                        Group g = m.Groups["a" + i];
                        if (g.Success) args.Add(new KeyValuePair<Group, char>(g, t.Roles[i]));
                    }
                    args.Sort(delegate(KeyValuePair<Group, char> a, KeyValuePair<Group, char> b) { return a.Key.Index.CompareTo(b.Key.Index); });
                    StringBuilder sb = new StringBuilder();
                    int pos = 0;
                    foreach (KeyValuePair<Group, char> a in args)
                    {
                        sb.Append(s, pos, a.Key.Index - pos);
                        sb.Append(Role(a.Key.Value, a.Value, depth));
                        pos = a.Key.Index + a.Key.Length;
                    }
                    sb.Append(s, pos, s.Length - pos);
                    return sb.ToString();
                }
            return ScrubFree(s);
        }

        string Role(string v, char role, int depth)
        {
            if (v.Length == 0) return v;
            switch (role)
            {
                case 'p': return Device.IsMatch(v.Trim()) ? v : "<path>";
                case 'l': return LettersOrSize.IsMatch(v.Trim()) || v == "<label>" ? v : "<label>";
                case 'h': return "<pc>";
                case 'm': return FileName.IsMatch(v.Trim()) ? "<file>" : ScrubFree(v);
                case 'r': return ScrubLine(v, depth + 1);
                default: return ScrubFree(v);
            }
        }

        /// <summary>Layer 2: exact replacement of known values, then pattern rules.</summary>
        string ScrubFree(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            foreach (Regex r in serials) s = r.Replace(s, "<serial>");
            foreach (Regex r in pathsFull) s = r.Replace(s, "<path>");
            foreach (Regex r in pathsFile) s = r.Replace(s, "<file>");
            foreach (KeyValuePair<Regex, string> a in accounts) s = a.Key.Replace(s, a.Value);
            s = Email.Replace(s, "<email>");
            s = VolumeDevice.Replace(s, "<volume>");
            for (int i = 0; i < Quoted.Length; i++) s = Quoted[i].Replace(s, QuotedRepl[i]);
            s = FileUri.Replace(s, "<path>");
            foreach (Regex r in PathRules) s = r.Replace(s, "<path>");
            s = Guid_.Replace(s, "<guid>");
            s = Ipv4.Replace(s, "<ip>");
            foreach (Regex r in labels) s = r.Replace(s, "<label>");
            foreach (KeyValuePair<Regex, string> n in names) s = n.Key.Replace(s, n.Value);
            return s;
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
            return Build("job", err, spec, src, dst, healthSrc, healthDst, logLines, phase, progress, null, null, null);
        }

        /// <summary>As above; knownDisks (all disks listed, may be null) and secrets (what the job met: an image's labels and host name; may be null)
        /// are only used for scrubbing.</summary>
        public static ErrorReport FromJob(Exception err, JobSpec spec, DiskInfo src, DiskInfo dst, HealthReport healthSrc, HealthReport healthDst,
                                          IList<string> logLines, int phase, double progress, IList<DiskInfo> knownDisks, ReportSecrets secrets)
        {
            return Build("job", err, spec, src, dst, healthSrc, healthDst, logLines, phase, progress, knownDisks, null, secrets);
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
            return Build("crash", err, null, null, null, null, null, null, -1, -1, knownDisks, knownPaths, null);
        }

        /// <summary>As above; secrets: what the running job met (may be null).</summary>
        public static ErrorReport FromCrash(Exception err, IList<DiskInfo> knownDisks, IList<string> knownPaths, ReportSecrets secrets)
        {
            return Build("crash", err, null, null, null, null, null, null, -1, -1, knownDisks, knownPaths, secrets);
        }

        /// <summary>Used when the report could not be built: 64 hex digits, so the server never sees an empty fingerprint.</summary>
        public const string FallbackFingerprint = "0000000000000000000000000000000000000000000000000000000000000000";

        static ErrorReport Build(string kind, Exception err, JobSpec spec, DiskInfo src, DiskInfo dst, HealthReport hs, HealthReport hd,
                                 IList<string> logLines, int phase, double progress, IList<DiskInfo> knownDisks, IList<string> knownPaths, ReportSecrets secrets)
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
                ReportScrubber sc = new ReportScrubber(labels, serials, paths, secrets);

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
                if (string.IsNullOrEmpty(r.Fingerprint)) r.Fingerprint = FallbackFingerprint;
                r.Json = "{\"schema\":1,\"kind\":\"" + kind + "\",\"app\":\"" + Program.Version + "\",\"expected\":false,\"log\":[],\"fingerprint\":\"" + r.Fingerprint + "\"}";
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
            "err.same", "err.small", "err.imageontarget", "err.imageonsource",
            "err.shrink.data", "err.shrink.move", "err.shrink.block", "err.shrink.table", "err.shrink.oldimage", "err.shrink.mismatch", "err.shrink.fix" };

        // Errors whose cause is what the user did: wrong or missing password, not an image, newer image version,
        // same disk, target too small / system disk / image on the target, access denied, file locked.
        static readonly string[] ExpectedKeys = {
            "err.password", "err.needpassword", "err.notimage", "err.version", "err.same", "err.small", "err.systemtarget",
            "err.imageontarget", "err.imageonsource", "err.denied", "err.admin",
            "err.shrink.data", "err.shrink.move", "err.shrink.block", "err.shrink.table", "err.shrink.oldimage" };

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

        /// <summary>Deletes the install id. Nothing new is made now: the next report that is sent or queued gets a new random id.</summary>
        public static void ResetInstallId()
        {
            string over = DirOverride;
            if (over != null) { try { File.Delete(Path.Combine(over, "install.id")); } catch (Exception) { } return; }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DiskDuplicator", true))
                if (k != null) k.DeleteValue("ReportId", false);
        }

        /// <summary>HKCU\Software\DiskDuplicator, SendReports: "ask" (default), "always" or "never".
        /// With DD_REPORTS_DIR (tests) the value lives in the file send-reports in that folder, so the registry is never touched.</summary>
        public static string SendReports
        {
            get
            {
                try
                {
                    string v;
                    string over = DirOverride;
                    if (over != null)
                    {
                        string f = Path.Combine(over, "send-reports");
                        v = File.Exists(f) ? File.ReadAllText(f) : null;
                    }
                    else
                        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DiskDuplicator"))
                            v = k != null ? k.GetValue("SendReports") as string : null;
                    if (v != null) { v = v.Trim().ToLowerInvariant(); if (v == "always" || v == "never") return v; }
                }
                catch (Exception) { }
                return "ask";
            }
            set
            {
                string v = (value ?? "").Trim().ToLowerInvariant();
                if (v != "always" && v != "never" && v != "ask") throw new ArgumentException("SendReports must be ask, always or never");
                string over = DirOverride;
                if (over != null) { Directory.CreateDirectory(over); File.WriteAllText(Path.Combine(over, "send-reports"), v); return; }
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
                return AllowedUrl(u, over) ? u : null;
            }
        }

        /// <summary>https to any host; plain http only for an override that points at this computer (loopback) without user info.</summary>
        static bool AllowedUrl(string u, bool over)
        {
            if (u.IndexOf("CHANGE-ME", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            Uri x;
            if (!Uri.TryCreate(u, UriKind.Absolute, out x)) return false;
            if (!string.IsNullOrEmpty(x.UserInfo)) return false;
            if (x.Scheme == Uri.UriSchemeHttps) return true;
            return over && x.Scheme == Uri.UriSchemeHttp && x.IsLoopback;
        }

        /// <summary>What happened to the last SendOrQueue: "sent", "queued" (waits in the outbox), "duplicate" (this error was already
        /// reported by this process; kept locally only) or "refused" (SendReports is never).</summary>
        public string Outcome;

        // M3: each fingerprint leaves this process at most once (sent or queued), for crashes and failed jobs alike.
        static readonly HashSet<string> claimed = new HashSet<string>();
        static int posts;       // number of network attempts made by this process (self-test)

        bool Claim()
        {
            string fp = string.IsNullOrEmpty(Fingerprint) ? FallbackFingerprint : Fingerprint;
            lock (claimed) return claimed.Add(fp);
        }

        /// <summary>Posts the report. Returns the report id (R-XXXXX) from the answer, or null on any failure. Never throws.</summary>
        public string Send() { return Send(10000); }

        public string Send(int timeoutMs)
        {
            string id;
            Post(timeoutMs, out id);
            return id;
        }

        /// <summary>Posts the report. Returns the HTTP status, 0 when there was no answer (offline, timeout), -1 when sending is not possible.
        /// The whole exchange, name lookup included, is cut off after about twice the timeout. Never throws.</summary>
        int Post(int timeoutMs, out string id)
        {
            id = null;
            string url = ReportUrl;
            if (url == null || Json == null) return -1;
            EnsureInstall();
            Interlocked.Increment(ref posts);
            HttpWebRequest req = null;
            int status = 0;
            string got = null;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Proxy = WebRequest.DefaultWebProxy;
                req.UserAgent = "DiskDuplicator/" + Program.Version;
                req.ContentType = "application/json";
                req.Headers["X-DD-App"] = AppKey;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.ServicePoint.Expect100Continue = false;
            }
            catch (Exception) { return 0; }
            byte[] body = new UTF8Encoding(false).GetBytes(Json);
            HttpWebRequest rq = req;
            // The request runs on its own thread: HttpWebRequest.Timeout does not cover a slow name lookup.
            Thread t = new Thread(delegate()
            {
                try
                {
                    rq.ContentLength = body.Length;
                    using (Stream rs = rq.GetRequestStream()) rs.Write(body, 0, body.Length);
                    using (HttpWebResponse resp = (HttpWebResponse)rq.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        int code = (int)resp.StatusCode;
                        if (code >= 200 && code <= 299)
                        {
                            Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(sr.ReadToEnd()) as Dictionary<string, object>;
                            string x = d != null && d.ContainsKey("id") ? d["id"] as string : null;
                            if (x != null && Regex.IsMatch(x, @"^R-[A-Za-z0-9]{3,16}$")) got = x;
                        }
                        status = code;
                    }
                }
                catch (WebException we)
                {
                    HttpWebResponse r = we.Response as HttpWebResponse;
                    status = r != null ? (int)r.StatusCode : 0;
                    if (r != null) try { r.Close(); } catch (Exception) { }
                }
                catch (Exception) { status = 0; }
            });
            t.IsBackground = true;
            t.Start();
            if (!t.Join(timeoutMs * 2 + 1000))
            {
                try { rq.Abort(); } catch (Exception) { }
                return 0;
            }
            id = got;
            return status;
        }

        /// <summary>For a report the user agreed to send: puts it into the outbox, tries to send it and removes it from the outbox when that worked.
        /// Returns the id, or null when it was not sent (see Outcome). Blocking. Sends nothing when SendReports is never,
        /// and nothing for an error this process has already reported.</summary>
        public string SendOrQueue(int timeoutMs)
        {
            if (SendReports == "never") { Outcome = "refused"; return null; }
            if (!Claim()) { Outcome = "duplicate"; return null; }
            Outcome = "queued";
            string path = Enqueue();
            string sending = path != null ? TakeOutbox(path) : null;
            if (path != null && sending == null) return null;      // another sender took it
            string id;
            Post(timeoutMs, out id);
            if (id != null) { Outcome = "sent"; DeleteOutbox(sending); }
            else if (sending != null) ReturnOutbox(sending);
            return id;
        }

        /// <summary>The crash path: no network now (the process may be dying). The report is queued and goes at the next start.
        /// Returns false when nothing was queued (never, or this error was already reported by this process).</summary>
        public bool QueueOnly()
        {
            if (SendReports == "never") { Outcome = "refused"; return false; }
            if (!Claim()) { Outcome = "duplicate"; return false; }
            Outcome = "queued";
            return Enqueue() != null;
        }

        /// <summary>At program start: sends the outbox once, on a background thread. With SendReports = never the outbox is deleted instead.</summary>
        public static void SendOutboxInBackground()
        {
            try
            {
                if (SendReports == "never") { ClearOutbox(); return; }
                Thread t = new Thread(delegate() { SendOutbox(); });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception) { }
        }

        /// <summary>Deletes every report waiting to be sent (consent withdrawn).</summary>
        public static void ClearOutbox()
        {
            try
            {
                if (!Directory.Exists(OutboxDir)) return;
                foreach (string f in Directory.GetFiles(OutboxDir, "*.json")) try { File.Delete(f); } catch (Exception) { }
                foreach (string f in Directory.GetFiles(OutboxDir, "*" + SendingExt)) try { File.Delete(f); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        const string SendingExt = ".sending";

        /// <summary>Claims a queued report for sending by renaming it (atomic): a second sender no longer sees it. Returns the new path, or null.</summary>
        static string TakeOutbox(string path)
        {
            try { string s = path + SendingExt; File.Move(path, s); return s; }
            catch (Exception) { return null; }
        }

        /// <summary>Sending failed: the report goes back to the queue.</summary>
        static void ReturnOutbox(string sending)
        {
            try
            {
                if (sending.EndsWith(SendingExt, StringComparison.OrdinalIgnoreCase))
                    File.Move(sending, sending.Substring(0, sending.Length - SendingExt.Length));
            }
            catch (Exception) { }
        }

        /// <summary>A report left half-sent by a program that stopped: back to the queue after 10 minutes.</summary>
        static void RecoverStale()
        {
            try
            {
                if (!Directory.Exists(OutboxDir)) return;
                foreach (string f in Directory.GetFiles(OutboxDir, "*" + SendingExt))
                    if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-10)) ReturnOutbox(f);
            }
            catch (Exception) { }
        }

        /// <summary>Sends the queued reports once (blocking; call from a background thread). A sent report leaves the outbox; one the server
        /// refuses for good (4xx other than 429) is deleted; on any other failure the rest waits for the next start. Returns how many were sent.</summary>
        public static int SendOutbox()
        {
            int sent = 0;
            try
            {
                if (SendReports == "never") { ClearOutbox(); return 0; }
                if (ReportUrl == null) return 0;
                RecoverStale();
                foreach (string path in ListOutbox())
                {
                    string sending = TakeOutbox(path);
                    if (sending == null) continue;      // another sender has it
                    ErrorReport r = new ErrorReport();
                    try { r.Json = File.ReadAllText(sending, Encoding.UTF8); r.Kind = "queued"; }
                    catch (Exception) { ReturnOutbox(sending); continue; }
                    string id;
                    int status = r.Post(10000, out id);
                    if (id != null) { DeleteOutbox(sending); sent++; continue; }
                    if (status >= 400 && status <= 499 && status != 429) { DeleteOutbox(sending); continue; }     // refused for good: retrying cannot help
                    ReturnOutbox(sending);
                    break;      // offline, server error or rate limit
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

            // the install id: stable; a reset deletes it and makes nothing new until the next report is sent or queued
            string id = InstallId();
            if (id.Length < 16 || InstallId() != id) return "install id is not stable";
            ResetInstallId();
            if (PeekInstallId() != null) return "install id is still there after a reset";
            if (InstallId() == id) return "install id was not reset";
            ResetInstallId();

            string f1 = ScrubberCases();
            if (f1 != null) return f1;
            log("case I2 paths, accounts, addresses, log lines: ok");
            string f2 = ImageSecretsCase();
            if (f2 != null) return f2;
            log("case C1 image host and labels, I1 disks met by the job: ok");
            string f3 = SendingCases();
            if (f3 != null) return f3;
            log("case M1 M3 M6 M12 sending: ok");

            log("fingerprint " + r1.Fingerprint);
            log("expected(key) " + r3.ErrorKey);
            return null;
        }

        /// <summary>I2: the leak strings of the T10 audit, and real log lines that must stay as they are.</summary>
        static string ScrubberCases()
        {
            ReportScrubber sc = new ReportScrubber(new string[] { "Family Photos", "X" }, new string[] { "WD-WX12345678" }, null);
            string user = Environment.UserName, dom = Environment.UserDomainName;
            // input, then strings that must not survive
            string[][] cases = {
                new string[] { @"Could not find file 'C:\Users\bob\My Documents\secret plan.docx'.", "secret", "plan.docx", "My Documents", "bob" },
                new string[] { @"Cannot open D:\My Backups\Old Laptop: access denied", "Laptop", "Backups" },
                new string[] { @"Cannot open C:/Users/bob/Secret Project/data.img", "Secret Project", "bob", "data.img" },
                new string[] { @"Loading file:///C:/Users/bob/Docs/tax%202024.pdf failed", "bob", "tax", "Docs" },
                new string[] { @"Path \Users\bob\Documents\diary.txt not found", "diary", "bob" },
                new string[] { @"Image: backups\Ivan Petrov\laptop.ddup", "Ivan", "Petrov", "laptop.ddup" },
                new string[] { @"Image: ..\..\Clients\ACME Corp\disk.ddup", "ACME", "Clients" },
                new string[] { @"copy backups\Ivan Petrov\laptop.ddup failed", "Ivan", "Petrov", "laptop" },
                new string[] { @"Write failed \\nas-home\Family Share\Vacation 2024\beach.raw", "nas-home", "Family Share", "Vacation", "beach" },
                new string[] { @"\\?\UNC\nas-home\share\Ivan Docs\x.bin", "nas-home", "Ivan" },
                new string[] { @"Snapshot of \\.\Volume{3f2504e0-4f89-11d3-9a0c-0305e82c3301}\ failed", "3f2504e0" },
                new string[] { @"Snapshot of \\?\Volume{3f2504e0-4f89-11d3-9a0c-0305e82c3301}\ failed", "3f2504e0" },
                new string[] { "\u041D\u0435 \u0443\u0434\u0430\u043B\u043E\u0441\u044C \u043E\u0442\u043A\u0440\u044B\u0442\u044C D:\\\u041C\u043E\u0438 \u0434\u043E\u043A\u0443\u043C\u0435\u043D\u0442\u044B\\\u041F\u0430\u0441\u043F\u043E\u0440\u0442 \u0418\u0432\u0430\u043D\u0430.pdf: \u043D\u0435\u0442 \u0434\u043E\u0441\u0442\u0443\u043F\u0430",
                                 "\u041F\u0430\u0441\u043F\u043E\u0440\u0442", "\u0418\u0432\u0430\u043D\u0430", "\u0434\u043E\u043A\u0443\u043C\u0435\u043D\u0442\u044B" },
                new string[] { "Cannot open \"E:\\Clients\\Smith & Sons\\contract final.docx\"", "Smith", "contract", "final" },
                new string[] { "\u0424\u0430\u0439\u043B \u00AB" + @"C:\Users\bob\scan of passport.pdf" + "\u00BB \u0443\u0436\u0435 \u0441\u0443\u0449\u0435\u0441\u0442\u0432\u0443\u0435\u0442.", "passport", "bob" },
                new string[] { @"C:\Users\bob\file.txt:Zone.Identifier", "bob", "file.txt", "Zone" },
                new string[] { "Volume Family Photos 100 GB", "Family Photos" },
                new string[] { "  D:  NTFS  1.8 TB  Ivan's Photos", "Ivan's Photos" },
                new string[] { "    --  NTFS  450 MB  Secret Projects", "Secret Projects" },
                new string[] { "Created 2026-01-02 10:11:12 on IVAN-LAPTOP", "IVAN-LAPTOP" },
                new string[] { "serial WD-WX12345678 ok", "WX12345678" },
                new string[] { "serial WDWX12345678 ok", "WX12345678" },
                new string[] { "bob@corp.example.com denied", "corp.example.com", "bob" },
                new string[] { @"Access denied for CORP\bob", "CORP", "bob" },
                new string[] { "contact ivan.petrov@mail.ru", "ivan.petrov" },
                new string[] { "connect to 192.168.1.17 failed", "192.168.1.17" },
                new string[] { @"%USERPROFILE%\Secret Stuff\x", "Secret Stuff" },
                new string[] { @"C:\Users\IVANPE~1\APPDATA\x.img", "IVANPE" },
                new string[] { "Error: Cannot open D:\\Old Laptop\\tax return.docx: access denied", "Laptop", "tax return" },
                new string[] { "logged on as " + dom + "\\" + user + " (" + user + "@" + dom + ".local)", dom + "\\" + user, user + "@" },
            };
            foreach (string[] c in cases)
            {
                string o = sc.Scrub(c[0]);
                for (int i = 1; i < c.Length; i++)
                    if (o.IndexOf(c[i], StringComparison.OrdinalIgnoreCase) >= 0) return "scrubber leaks '" + c[i] + "' in: " + o;
            }
            string keep = sc.Scrub(@"device \\.\PhysicalDrive3 offset 5");
            if (keep.IndexOf(@"\\.\PhysicalDrive3", StringComparison.Ordinal) < 0) return "scrubber removed \\\\.\\PhysicalDrive3: " + keep;
            string half = sc.Scrub(@"Write failed at D:\other\place.img offset 99999");
            if (!half.EndsWith("<path> offset 99999", StringComparison.Ordinal)) return "the text after an image path was lost: " + half;

            // real log lines of the program, in both languages, must come out unchanged
            bool ru = L.Ru;
            try
            {
                foreach (bool lang in new bool[] { false, true })
                {
                    L.Ru = lang;
                    string[] same = {
                        L.F("log.used", "C:", Fmt.Size(1L << 30), Fmt.Size(2L << 30)),
                        L.F("log.used", Fmt.Size(500L << 20), Fmt.Size(100L << 20), Fmt.Size(500L << 20)),
                        L.F("log.vss", "C: D:"),
                        L.F("log.source", L.T("disk") + " 0  \u00B7  Samsung SSD 870", Fmt.Size(931L << 30)),
                        L.F("log.target", L.T("disk") + " 2  \u00B7  WD Elements", Fmt.Size(1863L << 30)),
                        L.F("log.reading", "<path>"),
                        L.F("info.disk", "Samsung SSD 870 EVO 1.0", Fmt.Size(500L << 30), "GPT"),
                        L.T("info.enc") + ", " + L.T("info.comp"),
                        L.T("log.enc"), L.T("log.noenc"),
                        L.F("log.summary", Fmt.Size(931L << 30), Fmt.Size(120L << 30), Fmt.Size(700L << 30)),
                        L.F("log.clonesummary", Fmt.Size(931L << 30), Fmt.Size(700L << 30)),
                        L.F("log.bad", Fmt.Size(4096)), L.F("log.dismount", 2), L.F("log.grow.ok", Fmt.Size(1800L << 30)),
                        L.F("log.writeverified", Fmt.Size(931L << 30)), L.F("err.verifywrite", 5242880),
                        L.F("log.error", L.F("err.verifywrite", 5242880)), L.F("err.small", Fmt.Size(1L << 40), Fmt.Size(2L << 40)),
                        L.F("err.open", @"\\.\PhysicalDrive3", "5"),
                        L.T("log.restored"), L.T("log.verified"), L.T("log.cancelled"), L.T("err.password"), L.T("log.shutdown"),
                        "  C:  NTFS  450 GB", "OK  00:12" };
                    foreach (string s in same)
                    {
                        string o = sc.Scrub(s);
                        if (o != s) return "a log line was changed: '" + s + "' -> '" + o + "'";
                    }
                    // and these are cleaned by their template, whatever the text is
                    string[][] tpl = {
                        new string[] { L.F("log.writing", @"backups\Ivan Petrov\laptop.ddup"), L.F("log.writing", "<path>") },
                        new string[] { L.F("log.vss", "Secret Projects"), L.F("log.vss", "<label>") },
                        new string[] { L.F("log.used", "Secret Projects", "1 GB", "2 GB"), L.F("log.used", "<label>", "1 GB", "2 GB") },
                        new string[] { L.F("info.created", "2026-03-04 21:15:09", "IVAN-LAPTOP"), L.F("info.created", "2026-03-04 21:15:09", "<pc>") },
                        new string[] { L.F("info.disk", "laptop secret.img", "1 GB", ""), L.F("info.disk", "<file>", "1 GB", "") },
                        new string[] { L.F("log.error", L.F("err.open", "My Backups", "denied")), L.F("log.error", L.F("err.open", "<path>", "denied")) } };
                    foreach (string[] p in tpl)
                    {
                        string o = sc.Scrub(p[0]);
                        if (o != p[1]) return "template line '" + p[0] + "' gave '" + o + "', expected '" + p[1] + "'";
                    }
                }
            }
            finally { L.Ru = ru; }
            return null;
        }

        /// <summary>C1 and I1: a verify of an image made on another computer fails after the image was opened; its host name, volume labels
        /// and source file name were logged. The report must hold none of them, with the job's secrets (as Ui and Cli pass them) and even without.</summary>
        static string ImageSecretsCase()
        {
            string img = Path.Combine(ReportsDir, "selftest-image.ddup");
            string meta = "created=2026-03-04 21:15:09\nhost=IVAN-LAPTOP\nmodel=laptop secret.img\nsize=1048576\n" +
                          "volume=C:|NTFS|Ivan Personal|0|1000|raw\nvolume=|NTFS|Tax Docs 2025|1000|2000|raw\nvolume=|NTFS|Q7|2000|3000|raw\n";
            try
            {
                Directory.CreateDirectory(ReportsDir);
                using (FileStream fs = new FileStream(img, FileMode.Create, FileAccess.Write))
                using (ImageWriter w = new ImageWriter(fs, 1 << 20, 512, Engine.ChunkSize, false, null, meta)) { }      // no records, no end: truncated
                JobSpec spec = new JobSpec(); spec.Mode = JobMode.Verify; spec.Source = img;
                JobContext ctx = new JobContext();
                List<string> lines = new List<string>();
                ctx.Log = delegate(string l) { lines.Add(l); };
                ctx.Cancel = CancellationToken.None;
                // I1: a disk the CLI met, with a label that also shows up in a free-text log line
                DiskInfo cli = new DiskInfo(); cli.Number = 7; cli.Serial = "CLI-SERIAL-77";
                VolumeInfo cv = new VolumeInfo(); cv.Label = "Clients Archive"; cv.Letters = ""; cli.Volumes.Add(cv);
                ctx.Secrets.AddDisk(cli);
                Exception err = Catch(delegate { Jobs.Run(spec, ctx); });
                if (err == null) return "the damaged self-test image did not fail";
                lines.Add("Volume Clients Archive busy, serial CLI-SERIAL-77 / CLISERIAL77");
                lines.Add(L.F("log.error", err.Message));
                bool sawHost = false;
                foreach (string l in lines) if (l.Contains("IVAN-LAPTOP")) sawHost = true;
                if (!sawHost) return "the self-test image did not log its host name";
                ErrorReport a = FromJob(err, spec, null, null, null, null, lines, ctx.Phase, 0.5, null, ctx.Secrets);
                ErrorReport b = FromJob(err, spec, null, null, null, null, lines, ctx.Phase, 0.5);
                foreach (ErrorReport r in new ErrorReport[] { a, b })
                    foreach (string s in new string[] { "IVAN-LAPTOP", "Ivan Personal", "Tax Docs", "laptop secret", "selftest-image" })
                        if (r.Json.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return "image report " + (r == a ? "(with secrets)" : "(without secrets)") + " contains '" + s + "'";
                foreach (string s in new string[] { "Clients Archive", "CLI-SERIAL-77", "CLISERIAL77", "Q7" })
                    if (a.Json.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return "image report contains '" + s + "'";
                return null;
            }
            finally { try { File.Delete(img); } catch (Exception) { } }
        }

        /// <summary>M1, M3, M5, M6, M12: address checks, one report per error per process, the claim on an outbox file, and "never".</summary>
        static string SendingCases()
        {
            string[] bad = { "http://localhost:1@evil.example/", "http://127.0.0.1:80@evil.example/x", "http://localhost.evil.example/", "http://example.com/x",
                             "https://user:pw@example.com/x", "ftp://127.0.0.1/x", "not a url" };
            foreach (string u in bad) if (AllowedUrl(u, true)) return "address accepted: " + u;
            string[] good = { "https://example.com/v1/report", "http://127.0.0.1:5000/v1/report", "HTTP://LOCALHOST/x", "http://[::1]:8080/x" };
            foreach (string u in good) if (!AllowedUrl(u, true)) return "address refused: " + u;
            if (AllowedUrl("http://127.0.0.1/x", false)) return "plain http accepted without the override";
            if (!Regex.IsMatch(FallbackFingerprint, "^[0-9a-f]{64}$")) return "fallback fingerprint is not 64 hex digits";

            string oldUrl = Environment.GetEnvironmentVariable("DD_REPORT_URL");
            string old = SendReports;
            try
            {
                Environment.SetEnvironmentVariable("DD_REPORT_URL", "http://127.0.0.1:9/v1/report");      // nothing listens; any attempt is counted
                ClearOutbox();
                // M12: never sends nothing, queues nothing, and clears what was queued
                SendReports = "never";
                if (SendReports != "never") return "SendReports=never was not stored";
                Exception e = Catch(delegate { ThrowIo("never test " + Guid.NewGuid().ToString("N")); });
                ErrorReport r = FromCrash(e);
                int before = posts;
                if (r.SendOrQueue(500) != null || r.Outcome != "refused") return "SendReports=never: SendOrQueue did not refuse";
                if (r.QueueOnly()) return "SendReports=never: QueueOnly queued";
                SendReports = "ask";
                ErrorReport q = FromCrash(Catch(delegate { ThrowImage("queued " + Guid.NewGuid().ToString("N")); }));
                if (q.Enqueue() == null) return "Enqueue failed";
                SendReports = "never";
                SendOutbox();
                if (ListOutbox().Count != 0) return "SendReports=never: the outbox was not deleted";
                if (posts != before) return "SendReports=never: a network request was made";

                // M3: the second report of the same error is kept locally only
                SendReports = "ask";
                Action thrower = delegate { ThrowIo("dup"); };
                ErrorReport d1 = FromCrash(Catch(thrower)), d2 = FromCrash(Catch(thrower));
                if (d1.Fingerprint != d2.Fingerprint) return "same error, different fingerprints";
                if (!d1.QueueOnly()) return "first report was not queued";
                if (d2.QueueOnly() || d2.Outcome != "duplicate") return "a second report of the same error was queued";
                if (d2.SendOrQueue(500) != null || d2.Outcome != "duplicate") return "a second report of the same error was sent";
                if (posts != before) return "the crash path made a network request";

                // M6: a queued file can be taken once
                List<string> ob = ListOutbox();
                if (ob.Count != 1) return "expected 1 queued report, found " + ob.Count;
                string s1 = TakeOutbox(ob[0]), s2 = TakeOutbox(ob[0]);
                if (s1 == null || s2 != null) return "an outbox file was taken twice";
                if (ListOutbox().Count != 0) return "a file being sent is still listed";
                ReturnOutbox(s1);
                if (ListOutbox().Count != 1) return "a failed send did not return the file";
                ClearOutbox();
            }
            finally
            {
                Environment.SetEnvironmentVariable("DD_REPORT_URL", oldUrl);
                try { SendReports = old; } catch (Exception) { }
            }
            return null;
        }

        static Regex Word(string s)
        {
            return new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(s) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
