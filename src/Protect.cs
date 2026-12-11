using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DiskDuplicator
{
    /// <summary>
    /// T11: the disks the running Windows depends on, besides the one with the Windows folder (DiskInfo.IsSystem). None of them
    /// may be a restore or clone target. Every query here only reads; a query that fails marks nothing, it never throws.
    /// T18: Mark reports whether all of its queries succeeded, so that a failure is not mistaken for "nothing to protect".
    /// </summary>
    internal static class Protect
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int QueryDosDeviceW(string device, [Out] char[] target, int max);

        const string MemoryKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

        /// <summary>
        /// Sets IsBoot, PageFiles and HoldsProgram on the listed disks (their Volumes must be filled in). Returns false when one of the
        /// queries failed, so the flags may be incomplete (the flags that were found are set all the same).
        /// </summary>
        public static bool Mark(List<DiskInfo> disks)
        {
            bool all = true;

            // 1. The system partition: the EFI system partition (GPT) or the active partition (MBR) holding the boot manager.
            List<string> boot = new List<string>();
            bool bootKnown = false;
            try { boot = SystemVolumes(disks, out bootKnown); } catch (Exception) { bootKnown = false; }
            if (!bootKnown) all = false;
            foreach (DiskInfo d in disks)
                foreach (VolumeInfo v in d.Volumes)
                    if (boot.Contains(Key(v.Name))) d.IsBoot = true;

            // 2. Page files in use or configured.
            try
            {
                List<string> mounted = MountedRoots();
                foreach (string p in PageFilePaths())
                {
                    FileLocation.Where w = FileLocation.DisksOf(p);
                    if (!w.Known)
                    {
                        // A configured page file on a drive that does not exist now is on no disk; anything else is a failure.
                        if (mounted == null || mounted.Contains(char.ToUpperInvariant(p[0]) + ":")) all = false;
                        continue;
                    }
                    foreach (DiskInfo d in disks)
                        if (w.Disks.Contains(d.Number) && !ContainsPath(d.PageFiles, p)) d.PageFiles.Add(p);
                }
            }
            catch (Exception) { all = false; }

            // 3. The disk this program runs from (through a mounted VHD also the disk of its backing file).
            try
            {
                FileLocation.Where w = FileLocation.DisksOf(ProgramPath);
                if (w.Known)
                {
                    foreach (DiskInfo d in disks)
                        if (w.Disks.Contains(d.Number)) d.HoldsProgram = true;
                }
                else all = false;
            }
            catch (Exception) { all = false; }
            return all;
        }

        /// <summary>The drive letters ("C:") that exist now; null when they cannot be listed.</summary>
        static List<string> MountedRoots()
        {
            try
            {
                List<string> r = new List<string>();
                foreach (DriveInfo di in DriveInfo.GetDrives())
                    if (di.Name.Length >= 2 && di.Name[1] == ':') r.Add(char.ToUpperInvariant(di.Name[0]) + ":");
                return r;
            }
            catch (Exception) { return null; }
        }

        public static string ProgramPath { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }

        /// <summary>Why the disk must not be overwritten (a full message for the log and the error line), or null when it may be.</summary>
        public static string Refusal(DiskInfo d)
        {
            if (d.IsSystem) return L.T("err.systemtarget");
            if (d.IsBoot) return L.F("err.boottarget", d.Number);
            if (d.PageFiles.Count > 0) return L.F("err.pagefiletarget", d.Number, string.Join(", ", d.PageFiles.ToArray()));
            if (d.HoldsProgram) return L.F("err.programtarget", d.Number, ProgramPath);
            return null;
        }

        static string Key(string volumeName)
        {
            return (volumeName ?? "").TrimEnd('\\').ToUpperInvariant();
        }

        static bool ContainsPath(List<string> list, string p)
        {
            foreach (string s in list) if (string.Equals(s, p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// The volumes (\\?\Volume{guid}, upper case, no trailing slash) holding the system partition of the running Windows.
        /// Two documented sources, either is enough:
        ///  - HKLM\SYSTEM\Setup, value SystemPartition: the NT device name (\Device\HarddiskVolumeN) of the partition Windows was
        ///    started from, written by the kernel at every boot; matched to a volume through QueryDosDevice.
        ///  - WMI Win32_Volume.SystemVolume = TRUE: "the volume contains system-specific files (boot files)".
        /// </summary>
        /// <remarks>known: the answer is complete. True when a volume was found, or when the WMI query ran to the end (it lists every
        /// volume with boot files, so an empty answer means there is none). False when nothing was found and WMI failed.</remarks>
        static List<string> SystemVolumes(List<DiskInfo> disks, out bool known)
        {
            known = false;
            bool wmiOk = false;
            List<string> found = new List<string>();
            string device = null;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup"))
                    if (k != null) device = k.GetValue("SystemPartition") as string;
            }
            catch (Exception) { }
            if (!string.IsNullOrEmpty(device))
            {
                char[] buf = new char[1024];
                foreach (DiskInfo d in disks)
                    foreach (VolumeInfo v in d.Volumes)
                    {
                        string key = Key(v.Name);
                        if (found.Contains(key) || !key.StartsWith(@"\\?\VOLUME{", StringComparison.Ordinal)) continue;
                        int n = QueryDosDeviceW(v.Name.TrimEnd('\\').Substring(4), buf, buf.Length);
                        if (n <= 0) continue;
                        string target = new string(buf, 0, n).Split('\0')[0];
                        if (string.Equals(target, device, StringComparison.OrdinalIgnoreCase)) found.Add(key);
                    }
            }
            try
            {
                EnumerationOptions o = new EnumerationOptions();
                o.Timeout = TimeSpan.FromSeconds(3);       // the registry value above is the main source
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\cimv2"),
                    new ObjectQuery("SELECT DeviceID FROM Win32_Volume WHERE SystemVolume = TRUE"), o))
                using (ManagementObjectCollection c = s.Get())
                    foreach (ManagementBaseObject m in c)
                    {
                        try
                        {
                            string id = Key(m["DeviceID"] as string);
                            if (id.Length > 0 && !found.Contains(id)) found.Add(id);
                        }
                        finally { m.Dispose(); }
                    }
                wmiOk = true;
            }
            catch (Exception) { }
            known = found.Count > 0 || wmiOk;
            return found;
        }

        /// <summary>
        /// Page files from HKLM\...\Memory Management: ExistingPageFiles (in use now, "\??\C:\pagefile.sys") and PagingFiles
        /// (configured, "c:\pagefile.sys 2048 4096"; "?:\pagefile.sys" means Windows picks the drive and is covered by the first).
        /// </summary>
        static List<string> PageFilePaths()
        {
            List<string> list = new List<string>();
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(MemoryKey))
            {
                if (k == null) return list;
                foreach (string name in new string[] { "ExistingPageFiles", "PagingFiles" })
                {
                    string[] vals = k.GetValue(name) as string[];
                    if (vals == null) continue;
                    foreach (string raw in vals)
                    {
                        string p = (raw ?? "").Trim();
                        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p.Substring(4);
                        if (name == "PagingFiles")
                            for (int i = 0; i < 2; i++)
                            {
                                int sp = p.LastIndexOf(' ');
                                if (sp <= 0 || !AllDigits(p.Substring(sp + 1))) break;
                                p = p.Substring(0, sp).TrimEnd();
                            }
                        if (p.Length < 3 || p[1] != ':' || p[2] != '\\' || !char.IsLetter(p[0])) continue;
                        p = char.ToUpperInvariant(p[0]) + p.Substring(1);
                        if (!ContainsPath(list, p)) list.Add(p);
                    }
                }
            }
            return list;
        }

        static bool AllDigits(string s)
        {
            if (s.Length == 0) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

#if VERIFYTEST
        /// <summary>
        /// Test builds only: prints the flags computed for the real disks of this machine (read-only queries) and checks that the
        /// disk with the Windows folder and the disk of the running exe are protected.
        /// </summary>
        public static int SelfTest(Action<string> log)
        {
            DateTime t0 = DateTime.UtcNow;
            List<DiskInfo> disks = DiskEnumerator.List();
            log("enumerated " + disks.Count + " disks in " + (int)(DateTime.UtcNow - t0).TotalMilliseconds + " ms");
            if (disks.Count == 0) { log("SKIP: no disks could be enumerated (may need elevation)"); return 0; }
            foreach (DiskInfo d in disks)
                log("disk " + d.Number + ": system=" + d.IsSystem + " boot=" + d.IsBoot + " pagefile=" + (d.PageFiles.Count > 0) +
                    " program=" + d.HoldsProgram + " protected=" + d.Protected + " badge=" + (d.Protected ? d.Badge : "-"));

            string failed = null;
            FileLocation.Where win = FileLocation.DisksOf(Environment.SystemDirectory);
            FileLocation.Where exe = FileLocation.DisksOf(ProgramPath);
            if (!win.Known || win.Disks.Count == 0) log("SKIP: disks of the Windows folder unknown");
            else
                foreach (DiskInfo d in disks)
                    if (win.Disks.Contains(d.Number) && (!d.IsSystem || Refusal(d) == null)) failed = "selftest FAILED: disk " + d.Number + " (Windows) not flagged";
            if (!exe.Known || exe.Disks.Count == 0) log("SKIP: disks of the exe unknown");
            else
                foreach (DiskInfo d in disks)
                    if (exe.Disks.Contains(d.Number) && (!d.HoldsProgram || Refusal(d) == null)) failed = "selftest FAILED: disk " + d.Number + " (exe) not flagged";
            bool anySystem = false;
            foreach (DiskInfo d in disks) if (d.IsSystem) anySystem = true;
            if (!anySystem && failed == null) failed = "selftest FAILED: no system disk";
            // Every message names what is on the disk; a disk with no reason is not refused.
            DiskInfo x = new DiskInfo(); x.Number = 99;
            if (failed == null && Refusal(x) != null) failed = "selftest FAILED: unprotected disk refused";
            x.HoldsProgram = true;
            if (failed == null && (Refusal(x) == null || Refusal(x).IndexOf("99", StringComparison.Ordinal) < 0)) failed = "selftest FAILED: program message";
            x.HoldsProgram = false; x.PageFiles.Add(@"Q:\pagefile.sys");
            if (failed == null && (Refusal(x) == null || Refusal(x).IndexOf(@"Q:\pagefile.sys", StringComparison.Ordinal) < 0)) failed = "selftest FAILED: page file message";
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
#endif
    }
}
