#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// T-U17, test builds only (build\test-usb.ps1): the bootable USB job on a real disk, normally a VHD the script made.
    ///   usb-run &lt;create|updatesystem|updateprogram|inspect&gt; &lt;diskNumber&gt; &lt;offlineFolder&gt; [--cancel-at &lt;step&gt;[:&lt;MiB&gt;]] --log &lt;file&gt;
    /// runs UsbJob exactly as the window does (same spec, same checks; the image comes from the offline folder). Exit code: 0 success,
    /// 1 failure, 2 cancelled (also 2 for bad arguments; the first line of the log says "usage").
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
            string mode = null, diskText = null, folder = null, cancelAt = null;
            for (int i = 1; i < pos.Count; i++)
            {
                if (pos[i] == "--cancel-at" && i + 1 < pos.Count) cancelAt = pos[++i];
                else if (mode == null) mode = pos[i].ToLowerInvariant();
                else if (diskText == null) diskText = pos[i];
                else if (folder == null) folder = pos[i];
                else { log("usage: extra argument " + pos[i]); return 2; }
            }
            int number;
            if (mode == null || diskText == null || !int.TryParse(diskText, NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
                (mode != "inspect" && folder == null && mode != "updateprogram"))
            {
                log("usage: usb-run <create|updatesystem|updateprogram|inspect> <diskNumber> <offlineFolder> [--cancel-at <step>[:<MiB>]] --log <file>");
                return 2;
            }
            int cancelStep = 0;
            long cancelBytes = 0;
            if (cancelAt != null && !ParseCancel(cancelAt, out cancelStep, out cancelBytes)) { log("usage: bad --cancel-at " + cancelAt); return 2; }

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
            job.Log = delegate(string s) { log("LOG " + s); };
            job.StepStarted = delegate(UsbJobStep s)
            {
                log("STEP " + (int)s + " " + s + " start");
                if (cancelStep == (int)s && cancelBytes == 0) { log("CANCEL at the start of step " + (int)s); cts.Cancel(); }
            };
            job.StepEnded = delegate(UsbJobStep s, UsbStepEnd how) { log("STEP " + (int)s + " " + s + " " + how); };
            job.Progress = delegate(UsbJobProgress p)
            {
                if (cancelStep == (int)p.Step && cancelBytes > 0 && p.Done >= cancelBytes && !cts.IsCancellationRequested)
                {
                    log("CANCEL in step " + (int)p.Step + " after " + (p.Done >> 20) + " MiB");
                    cts.Cancel();
                }
            };
            UsbJobResult r = job.Run(cts.Token);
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
            }
            finally { for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]); }
            if (failed != null) { log("selftest FAILED: " + failed); return 1; }
            log("selftest OK");
            return 0;
        }
    }
}
#endif
