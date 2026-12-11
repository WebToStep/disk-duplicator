using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DiskDuplicator
{
    /// <summary>
    /// T27: anonymous usage statistics. Separate from error reports (ErrorReport): much smaller, on by default after a one-time notice,
    /// its own random installation id, its own server routes (/v1/ping, /v1/event; /v1/report is not used here).
    ///
    /// WHAT LEAVES THE COMPUTER (and nothing else):
    ///   ping  (once per program start)  {"id", "v", "os", "lang"}
    ///   event (once at the end of a job, or on a crash)  {"id", "v", "kind", "mode", "code", "detail"}
    ///   id    32 lowercase hex digits from a cryptographic random generator, made once, kept in HKCU\Software\DiskDuplicator\StatsId;
    ///         "Reset installation number" deletes it (the next ping or event makes a new one).
    ///   v     the program version, x.y.z.
    ///   os    Windows product name and build, e.g. "Windows 11 Pro 10.0.26100.4351" (at most 80 characters, letters, digits and . - ( ) only).
    ///   lang  the interface language, "en" or "ru".
    ///   kind  job_ok | job_partial (data lost, or the copy may be inconsistent) | job_failed | job_cancelled |
    ///         device_lost (the source or the target disk vanished) | crash.
    ///   mode  backup | restore | clone | verify, or null.
    ///   code  the Win32 error code of the failure, or null.
    ///   detail  at most 300 characters, comma separated tokens, only from this fixed vocabulary, all lower case, characters [a-z0-9_.:&lt;&gt;=,+ -]:
    ///         type:&lt;name&gt;       the .NET type name of the exception (e.g. type:diskioexception); never its message
    ///         key:&lt;key&gt;        the key of the program's own error text it matched (e.g. key:err.verifywrite); never the text
    ///         rescue  resume  vss  verifywrite      the options of the job that were on
    ///         pass:&lt;n&gt;        pass of rescue mode (1..4) the job was in
    ///         phase:readback     the target was being read back
    ///         src:&lt;x&gt;  dst:&lt;x&gt;  where x is file, disk (bus not known) or the bus type of the disk: usb, sata, nvme, scsi, sas, ata, raid, 1394, ...
    ///         lost&lt;1mb | lost&lt;1gb | lost&gt;=1gb   the order of magnitude of the data that could not be read (rescue mode)
    ///         inconsistent       the copy may be inconsistent
    ///   Anything outside this vocabulary is dropped before sending (CleanDetail).
    ///
    /// NEVER SENT: serial numbers, user name, computer name, file paths, volume labels, disk models, sizes, IP-related data, the text of messages.
    /// Sending: a background thread, HttpWebRequest, 5 seconds at most, no retries, no queue, never throws, never shows anything.
    /// The command line (and the window) give an event that is still on its way up to 2 seconds at exit, then leave (FlushAtExit).
    ///
    /// Switches: the setting in Options (StatsOn, default on); nothing is sent before the first-run notice was acknowledged in the window
    /// (StatsNotice); --no-stats (one run); DISKDUPLICATOR_NO_STATS=1 (always). Test builds (VERIFYTEST) send only to a loopback address
    /// given in DDUP_TEST_STATS_URL and keep their settings in DDUP_TEST_STATS_DIR (or in memory), never in the registry.
    /// </summary>
    internal static class Stats
    {
        public const string Endpoint = "https://disk-duplicator-stats.webstep-677.workers.dev";
        const string RegPath = @"Software\DiskDuplicator";
        const int SendMs = 5000;        // connect + send + answer, all together
        const int ExitMs = 2000;        // what an event still on its way may delay the end of the process

        // ---------------------------------------------------------------- settings (HKCU\Software\DiskDuplicator: StatsId, StatsOn, StatsNotice)

#if VERIFYTEST
        static readonly Dictionary<string, string> memStore = new Dictionary<string, string>();
        static string TestDir { get { string d = Environment.GetEnvironmentVariable("DDUP_TEST_STATS_DIR"); return string.IsNullOrEmpty(d) ? null : d; } }
#endif

        static string StoreGet(string name)
        {
#if VERIFYTEST
            string dir = TestDir;
            if (dir != null) { string f = Path.Combine(dir, name); return File.Exists(f) ? File.ReadAllText(f).Trim() : null; }
            lock (memStore) { string v; return memStore.TryGetValue(name, out v) ? v : null; }
#else
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
                return k != null ? k.GetValue(name) as string : null;
#endif
        }

        static void StoreSet(string name, string value)
        {
#if VERIFYTEST
            string dir = TestDir;
            if (dir != null) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, name), value); return; }
            lock (memStore) memStore[name] = value;
#else
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
                k.SetValue(name, value);
#endif
        }

        static void StoreDelete(string name)
        {
#if VERIFYTEST
            string dir = TestDir;
            if (dir != null) { try { File.Delete(Path.Combine(dir, name)); } catch (Exception) { } return; }
            lock (memStore) memStore.Remove(name);
#else
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, true))
                if (k != null) k.DeleteValue(name, false);
#endif
        }

        /// <summary>The one-time notice in the window has been answered (OK or Turn off).</summary>
        public static bool NoticeAcknowledged
        {
            get { try { return StoreGet("StatsNotice") == "1"; } catch (Exception) { return false; } }
        }

        public static void AcknowledgeNotice() { try { StoreSet("StatsNotice", "1"); } catch (Exception) { } }

        /// <summary>The setting in Options. On unless the user turned it off.</summary>
        public static bool Enabled
        {
            get { try { return StoreGet("StatsOn") != "off"; } catch (Exception) { return true; } }
            set { try { StoreSet("StatsOn", value ? "on" : "off"); } catch (Exception) { } }
        }

        /// <summary>The installation number for statistics: made when first needed, 32 lowercase hex digits.</summary>
        public static string InstallId()
        {
            string id = StoreGet("StatsId");
            if (!IsValidId(id)) { id = NewId(); StoreSet("StatsId", id); }
            return id;
        }

        /// <summary>"Reset installation number": the id is deleted; the next ping or event gets a new one.</summary>
        public static void ResetId() { try { StoreDelete("StatsId"); } catch (Exception) { } }

        public static string NewId()
        {
            byte[] b = new byte[16];
            using (RNGCryptoServiceProvider r = new RNGCryptoServiceProvider()) r.GetBytes(b);
            StringBuilder sb = new StringBuilder(32);
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        public static bool IsValidId(string s)
        {
            if (s == null || s.Length != 32) return false;
            foreach (char c in s) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        // ---------------------------------------------------------------- may anything be sent?

        static bool offForRun;

        /// <summary>--no-stats: no statistics in this run.</summary>
        public static void Configure(bool noStatsFlag) { offForRun = noStatsFlag; }

        static bool EnvOff
        {
            get
            {
                string v = Environment.GetEnvironmentVariable("DISKDUPLICATOR_NO_STATS");
                if (string.IsNullOrEmpty(v)) return false;
                v = v.Trim().ToLowerInvariant();
                return v == "1" || v == "true" || v == "yes";
            }
        }

        /// <summary>
        /// True when statistics may be sent now: not a screenshot, not --no-stats, no DISKDUPLICATOR_NO_STATS, the setting is on and the
        /// first-run notice was acknowledged (the command line has no notice of its own: it follows the window's).
        /// </summary>
        public static bool Active
        {
            get
            {
                try
                {
                    if (Program.Demo || offForRun || EnvOff) return false;
                    return Enabled && NoticeAcknowledged;
                }
                catch (Exception) { return false; }
            }
        }

        // ---------------------------------------------------------------- the messages

        /// <summary>Escapes a string as a JSON string. Everything outside printable ASCII becomes \uXXXX, so a body is plain ASCII.</summary>
        internal static string Q(string s)
        {
            if (s == null) return "null";
            StringBuilder sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
            return sb.ToString();
        }

        internal static string PingJson(string id, string version, string os, string lang)
        {
            return "{\"id\":" + Q(id) + ",\"v\":" + Q(version) + ",\"os\":" + Q(CleanOs(os)) + ",\"lang\":" + Q(lang) + "}";
        }

        internal sealed class Ev
        {
            public string Kind, Mode, Detail;
            public int? Code;

            public string Json(string id, string version)
            {
                return "{\"id\":" + Q(id) + ",\"v\":" + Q(version) + ",\"kind\":" + Q(Kind) + ",\"mode\":" + Q(Mode) + ",\"code\":" +
                       (Code.HasValue ? Code.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null") + ",\"detail\":" + Q(Detail ?? "") + "}";
            }
        }

        /// <summary>The Windows product name and build only; characters other than letters, digits, space . - ( ) are dropped; 80 at most.</summary>
        internal static string CleanOs(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char c in s)
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == ' ' || c == '.' || c == '-' || c == '(' || c == ')') sb.Append(c);
            string r = sb.ToString().Trim();
            return r.Length > 80 ? r.Substring(0, 80) : r;
        }

        const string NtKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

        static object Reg(string name)
        {
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(NtKey)) return k != null ? k.GetValue(name) : null; }
            catch (Exception) { return null; }
        }

        static string OsText()
        {
            try
            {
                string edition = Reg("ProductName") as string;
                object b = Reg("CurrentBuildNumber"), u = Reg("UBR");
                string build = b != null ? b.ToString() : null;
                int n;
                if (edition != null && build != null && int.TryParse(build, out n) && n >= 22000) edition = edition.Replace("Windows 10", "Windows 11");
                string s = (edition ?? "Windows") + " 10.0." + (build ?? Environment.OSVersion.Version.Build.ToString());
                if (u != null) s += "." + u;
                return CleanOs(s);
            }
            catch (Exception) { return "Windows"; }
        }

        /// <summary>Whether a detail text uses only the allowed characters (lower case letters, digits, _ . : &lt; &gt; = , + space -).</summary>
        internal static bool DetailChars(string s)
        {
            foreach (char c in s)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == ':' || c == '<' || c == '>' || c == '=' || c == ',' || c == '+' || c == ' ' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>The whitelist: a detail with any other character is dropped as a whole (empty text), and it is cut at 300 characters.</summary>
        internal static string CleanDetail(string s)
        {
            if (string.IsNullOrEmpty(s) || !DetailChars(s)) return "";
            if (s.Length <= 300) return s;
            int cut = s.LastIndexOf(',', 299);
            return cut > 0 ? s.Substring(0, cut) : s.Substring(0, 300);
        }

        /// <summary>One token of the detail: lower case, and only the allowed characters, otherwise null (the token is left out).</summary>
        static string Tok(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            s = s.ToLowerInvariant();
            return DetailChars(s) && s.IndexOf(',') < 0 ? s : null;
        }

        static void Add(List<string> l, string t) { t = Tok(t); if (t != null) l.Add(t); }

        internal static string KindOf(bool cancelled, Exception err, bool dataLost)
        {
            if (cancelled || (err is OperationCanceledException)) return "job_cancelled";
            if (err != null)
            {
                for (Exception e = err; e != null; e = e.InnerException)
                {
                    DiskIOException d = e as DiskIOException;
                    if (d != null && d.Gone) return "device_lost";
                }
                return "job_failed";
            }
            return dataLost ? "job_partial" : "job_ok";
        }

        /// <summary>The Win32 error code behind a failure, or null.</summary>
        internal static int? CodeOf(Exception err)
        {
            for (Exception e = err; e != null; e = e.InnerException)
            {
                Win32Exception w = e as Win32Exception;
                if (w != null && w.NativeErrorCode != 0) return w.NativeErrorCode;
            }
            if (err != null && (err.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)) return err.HResult & 0xFFFF;
            return null;
        }

        static string Endpoint2(string endpoint, DiskIdentity id)
        {
            if (!Jobs.IsDisk(endpoint)) return "file";
            string bus = id != null ? Tok((id.Bus ?? "").Trim()) : null;
            return bus ?? "disk";
        }

        static string LostToken(long bytes)
        {
            if (bytes < (1L << 20)) return "lost<1mb";
            if (bytes < (1L << 30)) return "lost<1gb";
            return "lost>=1gb";
        }

        internal static Ev Build(JobSpec spec, JobContext ctx, Exception err, bool cancelled)
        {
            Ev e = new Ev();
            bool lost = ctx != null && ctx.DataLost;
            e.Kind = KindOf(cancelled, err, lost && err == null && !cancelled);
            e.Mode = spec != null ? spec.Mode.ToString().ToLowerInvariant() : null;
            e.Code = err != null && e.Kind != "job_cancelled" ? CodeOf(err) : null;
            List<string> t = new List<string>();
            if (err != null && e.Kind != "job_cancelled")
            {
                Add(t, "type:" + err.GetType().Name);
                string key = null;
                try { key = ErrorReport.MatchKey(err.Message); } catch (Exception) { }
                if (key != null) Add(t, "key:" + key);
            }
            if (spec != null)
            {
                if (spec.Mode == JobMode.Clone && spec.Resume) Add(t, "resume");
                if ((spec.Mode == JobMode.Backup || spec.Mode == JobMode.Clone) && spec.Vss) Add(t, "vss");
                if ((spec.Mode == JobMode.Restore || spec.Mode == JobMode.Clone) && spec.VerifyWrite) Add(t, "verifywrite");
            }
            if (ctx != null)
            {
                if (ctx.Rescue != null || ctx.RescueStep > 0) Add(t, "rescue");
                int step = ctx.RescueStep;
                if (step >= 1 && step <= 4) Add(t, "pass:" + step);
                if (ctx.Phase == 1) Add(t, "phase:readback");
            }
            if (spec != null)
            {
                if (spec.Source != null) Add(t, "src:" + Endpoint2(spec.Source, spec.SourceId));
                if (spec.Target != null) Add(t, "dst:" + Endpoint2(spec.Target, spec.TargetId));
            }
            if (ctx != null && ctx.Rescue != null)
            {
                if (ctx.Rescue.HasLoss) Add(t, LostToken(ctx.Rescue.Lost));
                if (ctx.Rescue.Inconsistent) Add(t, "inconsistent");
            }
            e.Detail = CleanDetail(string.Join(",", t.ToArray()));
            return e;
        }

        // ---------------------------------------------------------------- hooks

        static int pinged, crashes;

        /// <summary>The program started (window, or a command-line job). Once per process. Never blocks, never throws.</summary>
        public static void Ping()
        {
            try
            {
                if (!Active) return;
                if (Interlocked.CompareExchange(ref pinged, 1, 0) != 0) return;
                string os = OsText(), lang = L.Ru ? "ru" : "en";
                Post("/v1/ping", delegate(string id) { return PingJson(id, Program.Version, os, lang); });
            }
            catch (Exception) { }
        }

        /// <summary>A job ended (any way). Never blocks, never throws.</summary>
        public static void JobEnded(JobSpec spec, JobContext ctx, Exception err, bool cancelled)
        {
            try
            {
                if (!Active) return;
                Ev e = Build(spec, ctx, err, cancelled);
                Post("/v1/event", delegate(string id) { return e.Json(id, Program.Version); });
            }
            catch (Exception) { }
        }

        /// <summary>An unhandled exception: the type only. At most 3 per process. Never throws.</summary>
        public static void Crash(Exception ex)
        {
            try
            {
                if (!Active || ex == null) return;
                if (Interlocked.Increment(ref crashes) > 3) return;
                Ev e = new Ev();
                e.Kind = "crash";
                List<string> t = new List<string>();
                Add(t, "type:" + ex.GetType().Name);
                e.Detail = CleanDetail(string.Join(",", t.ToArray()));
                Post("/v1/event", delegate(string id) { return e.Json(id, Program.Version); });
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------- sending

        static int inflight;
        static readonly object gate = new object();

        /// <summary>Waits for what is still on its way, at most <paramref name="ms"/> milliseconds in all.</summary>
        public static void Flush(int ms)
        {
            try
            {
                DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
                lock (gate)
                {
                    while (Volatile.Read(ref inflight) > 0)
                    {
                        int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                        if (left <= 0) break;
                        Monitor.Wait(gate, left);
                    }
                }
            }
            catch (Exception) { }
        }

        /// <summary>At the end of the process: an event still on its way gets up to 2 seconds, then the process ends anyway.</summary>
        public static void FlushAtExit() { Flush(ExitMs); }

        static string UrlFor(string route)
        {
#if VERIFYTEST
            // Test builds never talk to the real server: only to the loopback address in DDUP_TEST_STATS_URL (http://127.0.0.1:port).
            string o = Environment.GetEnvironmentVariable("DDUP_TEST_STATS_URL");
            if (string.IsNullOrEmpty(o)) return null;
            Uri x;
            if (!Uri.TryCreate(o, UriKind.Absolute, out x) || !x.IsLoopback || !string.IsNullOrEmpty(x.UserInfo) || x.Scheme != Uri.UriSchemeHttp) return null;
            return o.TrimEnd('/') + route;
#else
            return Endpoint + route;
#endif
        }

        static void Post(string route, Func<string, string> body)
        {
            string url = UrlFor(route);
            if (url == null) return;
            Interlocked.Increment(ref inflight);
            try
            {
                Thread t = new Thread(delegate()
                {
                    try { Send(url, body); }
                    catch (Exception) { }
                    finally
                    {
                        if (Interlocked.Decrement(ref inflight) == 0) lock (gate) Monitor.PulseAll(gate);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception)
            {
                if (Interlocked.Decrement(ref inflight) == 0) lock (gate) Monitor.PulseAll(gate);
            }
        }

        /// <summary>One POST. The answer is not looked at: a refusal (429 and others) is not repeated.</summary>
        static void Send(string url, Func<string, string> make)
        {
            string json = make(InstallId());
            if (json == null) return;
            byte[] data = new UTF8Encoding(false).GetBytes(json);
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Proxy = WebRequest.DefaultWebProxy;     // no credentials are given to a proxy: no prompts
            req.Credentials = null;
            req.UserAgent = "DiskDuplicator/" + Program.Version;
            req.ContentType = "application/json";
            req.Timeout = SendMs;
            req.ReadWriteTimeout = SendMs;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            req.ServicePoint.Expect100Continue = false;
            req.ContentLength = data.Length;
            // HttpWebRequest.Timeout does not cover everything (name lookup, a peer that accepts and stays silent): a timer ends the request.
            using (Timer watchdog = new Timer(delegate { try { req.Abort(); } catch (Exception) { } }, null, SendMs, Timeout.Infinite))
            {
                try
                {
                    using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                    using (HttpWebResponse r = (HttpWebResponse)req.GetResponse()) { }
                }
                catch (WebException we)
                {
                    if (we.Response != null) try { we.Response.Close(); } catch (Exception) { }
                }
            }
        }
    }
}
