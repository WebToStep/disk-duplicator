#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Web.Script.Serialization;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only: anonymous usage statistics (T27). The installation id, JSON escaping, the detail whitelist, the mapping of a job's
    /// end to an event kind, the code, the detail of an event built from a job (no serial number, path or message text), and the on/off rules.
    /// Nothing is sent; the settings live in memory (or in DDUP_TEST_STATS_DIR), never in the registry.
    /// </summary>
    internal static class T27SelfTest
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        public static int Run(Action<string> logger)
        {
            log = logger;
            failed = null;
            JavaScriptSerializer js = new JavaScriptSerializer();

            // installation id
            string a = Stats.NewId(), b = Stats.NewId();
            Expect("id: 32 lowercase hex digits", Stats.IsValidId(a) && Stats.IsValidId(b));
            Expect("id: two random ids differ", a != b);
            Expect("id: wrong ones refused", !Stats.IsValidId(null) && !Stats.IsValidId("") && !Stats.IsValidId(a.ToUpperInvariant()) && !Stats.IsValidId(a + "0") && !Stats.IsValidId(a.Substring(0, 31) + "g"));
            string i1 = Stats.InstallId(), i2 = Stats.InstallId();
            Expect("id: made once and kept", Stats.IsValidId(i1) && i1 == i2);
            Stats.ResetId();
            string i3 = Stats.InstallId();
            Expect("id: reset gives a new one", Stats.IsValidId(i3) && i3 != i1);

            // JSON text
            string nasty = "quote\" back\\slash\nline\ttab \u0001 \u00e9 \u0416 \ud83d\ude00 </script>";
            string q = Stats.Q(nasty);
            bool ascii = true;
            foreach (char c in q) if (c < 0x20 || c > 0x7E) ascii = false;
            object back = null;
            try { back = js.DeserializeObject("{\"x\":" + q + "}"); } catch (Exception) { }
            Dictionary<string, object> bd = back as Dictionary<string, object>;
            Expect("json: escaped text is plain ASCII and reads back unchanged", ascii && bd != null && (string)bd["x"] == nasty);
            Expect("json: null", Stats.Q(null) == "null");
            string ping = Stats.PingJson(a, "2.5.0", "Windows 11 Pro 10.0.26100.1", "en");
            Dictionary<string, object> pd = js.DeserializeObject(ping) as Dictionary<string, object>;
            Expect("ping: id, v, os, lang", pd != null && (string)pd["id"] == a && (string)pd["v"] == "2.5.0" && (string)pd["os"] == "Windows 11 Pro 10.0.26100.1" && (string)pd["lang"] == "en" && pd.Count == 4);
            Expect("os: only letters, digits and . - ( ) space, at most 80", Stats.CleanOs("Win\\dows <b>\u0416</b> 11 (x)") == "Windows bb 11 (x)" && Stats.CleanOs(new string('a', 200)).Length == 80);

            // detail whitelist
            Expect("detail: allowed text passes", Stats.CleanDetail("type:ioexception,key:err.verifywrite,vss,pass:2,src:usb,dst:file,lost<1mb,lost>=1gb,a=b,c+d e-f") != "");
            Expect("detail: upper case dropped", Stats.CleanDetail("type:IOException") == "");
            Expect("detail: path dropped", Stats.CleanDetail("c:\\users\\bob\\x.img") == "" && Stats.CleanDetail("a/b") == "");
            Expect("detail: other characters dropped", Stats.CleanDetail("a;b") == "" && Stats.CleanDetail("a\"b") == "" && Stats.CleanDetail("a\u0416") == "" && Stats.CleanDetail("a\nb") == "");
            string longText = string.Join(",", new List<string>(new string[] { new string('a', 90), new string('b', 90), new string('c', 90), new string('d', 90) }).ToArray());
            string cut = Stats.CleanDetail(longText);
            Expect("detail: at most 300 characters, cut between tokens", cut.Length <= 300 && cut.Length > 200 && cut.EndsWith("ccccc") && !cut.EndsWith(","));

            // kind and code
            Win32Exception gone = new Win32Exception(433);
            DiskIOException lostDisk = DiskIOException.Make(false, "x", 0, gone);
            DiskIOException busy = DiskIOException.Make(true, "x", 0, new Win32Exception(1450));
            Expect("kind: ok", Stats.KindOf(false, null, false) == "job_ok");
            Expect("kind: data lost", Stats.KindOf(false, null, true) == "job_partial");
            Expect("kind: failed", Stats.KindOf(false, new IOException("x"), false) == "job_failed" && Stats.KindOf(false, busy, false) == "job_failed");
            Expect("kind: cancelled (flag, or the exception)", Stats.KindOf(true, null, false) == "job_cancelled" && Stats.KindOf(false, new OperationCanceledException(), false) == "job_cancelled");
            Expect("kind: device lost", Stats.KindOf(false, lostDisk, false) == "device_lost" && Stats.KindOf(false, new InvalidOperationException("x", lostDisk), false) == "device_lost");
            Expect("code: win32 code of the failure", Stats.CodeOf(busy) == 1450 && Stats.CodeOf(lostDisk) == 433);
            Expect("code: none for a plain exception", Stats.CodeOf(new IOException("x")) == null && Stats.CodeOf(null) == null);

            // an event built from a job: nothing but the vocabulary
            JobSpec spec = new JobSpec();
            spec.Mode = JobMode.Clone; spec.Source = "disk:3"; spec.Target = @"C:\Users\Secret Person\backup folder\target.img";
            spec.SourceId = new DiskIdentity(); spec.SourceId.Bus = "USB"; spec.SourceId.Serial = "SN-SECRET-123"; spec.SourceId.Model = "Secret Model 9000"; spec.SourceId.Size = 123456789;
            spec.Vss = true; spec.VerifyWrite = true; spec.Resume = true;
            JobContext ctx = new JobContext();
            ctx.Rescue = new RescueResult(); ctx.Rescue.BadBytes = 5000; ctx.Rescue.Areas = 2;
            Stats.Ev e = Stats.Build(spec, ctx, null, false);
            Expect("event: data loss is job_partial with a lost-bytes order of magnitude", e.Kind == "job_partial" && e.Mode == "clone" && e.Code == null && e.Detail.Contains("lost<1mb"));
            Expect("event: bus of the source, file for the target, options", e.Detail.Contains("src:usb") && e.Detail.Contains("dst:file") && e.Detail.Contains("vss") && e.Detail.Contains("verifywrite") && e.Detail.Contains("resume") && e.Detail.Contains("rescue"));
            ctx.Rescue.BadBytes = 3L << 29;
            Expect("event: lost 1.5 GiB", Stats.Build(spec, ctx, null, false).Detail.Contains("lost>=1gb"));
            ctx.Rescue.BadBytes = 5 << 20;
            Expect("event: lost 5 MiB", Stats.Build(spec, ctx, null, false).Detail.Contains("lost<1gb"));
            Exception err = new IOException(@"Could not read C:\Users\Secret Person\disk.img of Secret Model 9000 SN-SECRET-123");
            Stats.Ev f = Stats.Build(spec, new JobContext(), err, false);
            string all = f.Json(a, "2.5.0");
            Expect("event: failure has the exception type, the code is null", f.Kind == "job_failed" && f.Detail.Contains("type:ioexception") && f.Code == null);
            Expect("event: no path, serial, model, size or message text anywhere",
                   all.IndexOf("Secret", StringComparison.OrdinalIgnoreCase) < 0 && all.IndexOf("SN-", StringComparison.Ordinal) < 0 && all.IndexOf("123456789", StringComparison.Ordinal) < 0 &&
                   all.IndexOf("Users", StringComparison.OrdinalIgnoreCase) < 0 && all.IndexOf("img", StringComparison.OrdinalIgnoreCase) < 0);
            Dictionary<string, object> ed = js.DeserializeObject(all) as Dictionary<string, object>;
            Expect("event: JSON has the six fields", ed != null && ed.Count == 6 && (string)ed["kind"] == "job_failed" && (string)ed["mode"] == "clone" && ed["code"] == null && Stats.DetailChars((string)ed["detail"]));
            Stats.Ev g = Stats.Build(spec, new JobContext(), lostDisk, false);
            Expect("event: lost disk has its code", g.Kind == "device_lost" && g.Code == 433 && g.Detail.Contains("type:diskioexception"));
            JobSpec v = new JobSpec(); v.Mode = JobMode.Verify; v.Source = @"D:\x\image.ddup";
            Stats.Ev h = Stats.Build(v, new JobContext(), null, false);
            Expect("event: verify of a file", h.Kind == "job_ok" && h.Mode == "verify" && h.Detail == "src:file");
            Expect("event: cancelled has no error detail", Stats.Build(spec, new JobContext(), new OperationCanceledException(), true).Detail.IndexOf("type:", StringComparison.Ordinal) < 0);

            // when anything may be sent
            string oldEnv = Environment.GetEnvironmentVariable("DISKDUPLICATOR_NO_STATS");
            try
            {
                Environment.SetEnvironmentVariable("DISKDUPLICATOR_NO_STATS", null);
                Stats.Configure(false);
                Expect("rules: the notice was not acknowledged: nothing is sent", !Stats.NoticeAcknowledged && !Stats.Active);
                Stats.AcknowledgeNotice();
                Expect("rules: acknowledged and on by default", Stats.Enabled && Stats.Active);
                Stats.Enabled = false;
                Expect("rules: the setting off", !Stats.Active);
                Stats.Enabled = true;
                Stats.Configure(true);
                Expect("rules: --no-stats", !Stats.Active);
                Stats.Configure(false);
                Environment.SetEnvironmentVariable("DISKDUPLICATOR_NO_STATS", "1");
                Expect("rules: DISKDUPLICATOR_NO_STATS=1", !Stats.Active);
                Environment.SetEnvironmentVariable("DISKDUPLICATOR_NO_STATS", "0");
                Expect("rules: DISKDUPLICATOR_NO_STATS=0 does not turn it off", Stats.Active);
            }
            finally { Environment.SetEnvironmentVariable("DISKDUPLICATOR_NO_STATS", oldEnv); }

            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
    }
}
#endif
