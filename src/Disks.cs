using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    public sealed class VolumeInfo
    {
        public string Name;          // \\?\Volume{guid}\
        public string Letters = "";  // "C:" or "C: D:"
        public string FileSystem = "";
        public string Label = "";
        public int DiskNumber;
        public long Offset;
        public long Length;
        public bool SingleExtent;
    }

    public sealed class DiskInfo : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        // Health arrives later than the list, so the card is told to redraw its percentage.
        int healthScore = -1;
        string healthTip = "";
        static readonly System.Windows.Media.Brush GoodBrush = Frozen(0x8D, 0xBF, 0x8B), WarnBrush = Frozen(0xE2, 0xB4, 0x55), DangerBrush = Frozen(0xE5, 0x60, 0x4D);

        static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
        {
            System.Windows.Media.SolidColorBrush br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        /// <summary>Called on the UI thread with the drive's health score (0..100, -1 unknown) and the tooltip text.</summary>
        public void SetHealth(int score, string tip)
        {
            healthScore = score; healthTip = tip ?? "";
            if (PropertyChanged == null) return;
            foreach (string n in new string[] { "HealthText", "HealthVisibility", "HealthBrush", "HealthTip" })
                PropertyChanged(this, new PropertyChangedEventArgs(n));
        }

        public string HealthText { get { return healthScore >= 0 ? healthScore + "%" : ""; } }
        public Visibility HealthVisibility { get { return healthScore >= 0 ? Visibility.Visible : Visibility.Collapsed; } }
        public System.Windows.Media.Brush HealthBrush { get { int b = Health.Band(healthScore); return b == 2 ? DangerBrush : b == 1 ? WarnBrush : GoodBrush; } }
        public string HealthTip { get { return healthTip; } }

        public int Number;
        public string Model = "";
        public string Serial = "";
        public string Bus = "";
        public long Size;
        public int SectorSize = 512;
        public bool IsSystem;           // holds the Windows folder
        // T11: other reasons why the running Windows needs this disk (Protect.Mark); none of them can be a restore or clone target.
        public bool IsBoot;             // holds the system partition: EFI system partition or active partition with the boot manager
        public List<string> PageFiles = new List<string>();     // page files on it, in use or configured
        public bool HoldsProgram;       // this program runs from it
        public bool Protected { get { return IsSystem || IsBoot || PageFiles.Count > 0 || HoldsProgram; } }
        /// <summary>T18: true only when every query behind the flags above succeeded for this disk (Protect.Mark and the volume list).
        /// False: what the running Windows needs on it is not known, and the partition manager treats all of it as protected.</summary>
        public bool ProtectionKnown;
        public List<VolumeInfo> Volumes = new List<VolumeInfo>();

        public string LettersText
        {
            get
            {
                StringBuilder sb = new StringBuilder();
                foreach (VolumeInfo v in Volumes)
                    if (v.Letters.Length > 0) sb.Append(sb.Length > 0 ? " " : "").Append(v.Letters);
                return sb.ToString();
            }
        }

        public string Title { get { return L.T("disk") + " " + Number + "  ·  " + (Model.Length > 0 ? Model : "—"); } }

        public string Subtitle
        {
            get
            {
                string s = Fmt.Size(Size);
                if (Bus.Length > 0) s += "  ·  " + Bus;
                string l = LettersText;
                if (l.Length > 0) s += "  ·  " + l;
                return s;
            }
        }

        /// <summary>The most important reason (system, boot, page file, program); the tooltip lists them all.</summary>
        public string Badge { get { List<string> b = Badges(); return b.Count > 0 ? b[0] : L.T("badge.system"); } }
        public Visibility BadgeVisibility { get { return Protected ? Visibility.Visible : Visibility.Collapsed; } }
        public string BadgeTip { get { return Protected ? string.Join(", ", Badges().ToArray()) + "\n" + L.T("badge.tip") : null; } }

        List<string> Badges()
        {
            List<string> b = new List<string>();
            if (IsSystem) b.Add(L.T("badge.system"));
            if (IsBoot) b.Add(L.T("badge.boot"));
            if (PageFiles.Count > 0) b.Add(L.T("badge.pagefile"));
            if (HoldsProgram) b.Add(L.T("badge.program"));
            return b;
        }
    }

    internal static class Fmt
    {
        public static string Size(long bytes)
        {
            string[] u = L.Ru ? new string[] { "Б", "КБ", "МБ", "ГБ", "ТБ" } : new string[] { "B", "KB", "MB", "GB", "TB" };
            double v = bytes; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : v >= 100 ? "0" : "0.0") + " " + u[i];
        }

        public static string Time(TimeSpan t)
        {
            if (t.TotalHours >= 1) return ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
            return t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }
    }

    internal static unsafe class DiskEnumerator
    {
        static readonly string[] BusNames = { "", "SCSI", "ATAPI", "ATA", "1394", "SSA", "FC", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC", "Virtual", "VHD", "Spaces", "NVMe" };

        public static List<DiskInfo> List()
        {
            List<int> volumeFailed = new List<int>();
            bool volumesKnown;
            List<VolumeInfo> vols = ListVolumes(volumeFailed, out volumesKnown);
            string sysLetter = Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\').ToUpperInvariant();
            List<DiskInfo> disks = new List<DiskInfo>();
            for (int n = 0; n < 64; n++)
            {
                using (SafeFileHandle h = Native.CreateFileW(@"\\.\PhysicalDrive" + n, 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    DiskInfo d = new DiskInfo();
                    d.Number = n;
                    byte[] geo = new byte[64];
                    if (!Native.IoctlOut(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, geo)) continue;
                    d.SectorSize = BitConverter.ToInt32(geo, 20);
                    d.Size = BitConverter.ToInt64(geo, 24);
                    if (d.Size <= 0) continue;
                    Describe(h, d);
                    foreach (VolumeInfo v in vols)
                    {
                        if (v.DiskNumber != n) continue;
                        d.Volumes.Add(v);
                        if ((" " + v.Letters.ToUpperInvariant() + " ").Contains(" " + sysLetter + " ")) d.IsSystem = true;
                    }
                    d.Volumes.Sort(delegate(VolumeInfo a, VolumeInfo b) { return a.Offset.CompareTo(b.Offset); });
                    disks.Add(d);
                }
            }
            bool marked = Protect.Mark(disks);
            foreach (DiskInfo d in disks) d.ProtectionKnown = marked && volumesKnown && !volumeFailed.Contains(d.Number);
            return disks;
        }

        /// <summary>Model, serial number and bus of an open disk (IOCTL_STORAGE_QUERY_PROPERTY). Left empty when the query fails.</summary>
        static void Describe(SafeFileHandle h, DiskInfo d)
        {
            byte[] query = new byte[12];
            byte[] desc = new byte[1024];
            int ret;
            bool ok;
            fixed (byte* pq = query, pd = desc)
                ok = Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, pq, 12, pd, desc.Length, out ret, IntPtr.Zero);
            if (!ok) return;
            string vendor = Ascii(desc, BitConverter.ToInt32(desc, 12));
            string product = Ascii(desc, BitConverter.ToInt32(desc, 16));
            d.Model = (vendor + " " + product).Trim();
            d.Serial = Ascii(desc, BitConverter.ToInt32(desc, 24));
            int bus = BitConverter.ToInt32(desc, 28);
            if (bus > 0 && bus < BusNames.Length) d.Bus = BusNames[bus];
        }

        /// <summary>Serial number of an open disk, read the same way as List does; "" when unknown.</summary>
        public static string Serial(SafeFileHandle h)
        {
            DiskInfo d = new DiskInfo();
            Describe(h, d);
            return d.Serial;
        }

        /// <summary>Model, serial, bus, size and logical sector size of an open disk, read the same way as List does. Size 0 / sector 0 when unknown.</summary>
        public static DiskInfo Query(SafeFileHandle h)
        {
            DiskInfo d = new DiskInfo();
            d.Size = 0; d.SectorSize = 0;
            byte[] geo = new byte[64];
            if (Native.IoctlOut(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, geo))
            {
                d.SectorSize = BitConverter.ToInt32(geo, 20);
                d.Size = BitConverter.ToInt64(geo, 24);
            }
            Describe(h, d);
            return d;
        }

        static string Ascii(byte[] b, int off)
        {
            if (off <= 0 || off >= b.Length) return "";
            int end = off;
            while (end < b.Length && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off).Trim();
        }

        /// <summary>
        /// Every volume with its disk extents and mount points. T18: failures are tracked instead of being dropped silently. A volume
        /// whose letters or extents could not be read marks its disk in <paramref name="failedDisks"/> (the disk is found through
        /// IOCTL_STORAGE_GET_DEVICE_NUMBER); when even that is impossible, <paramref name="known"/> is false and no disk's protection is known.
        /// Optical drives are not disks and are ignored.
        /// </summary>
        static List<VolumeInfo> ListVolumes(List<int> failedDisks, out bool known)
        {
            List<VolumeInfo> list = new List<VolumeInfo>();
            known = true;
            StringBuilder name = new StringBuilder(260);
            IntPtr find = Native.FindFirstVolumeW(name, name.Capacity);
            if (find == new IntPtr(-1)) { known = false; return list; }
            try
            {
                do
                {
                    string vol = name.ToString();
                    bool ok;
                    try { ok = AddVolume(list, vol, failedDisks); } catch (Exception) { ok = false; }
                    if (!ok) known = false;
                }
                while (Native.FindNextVolumeW(find, name, name.Capacity));
            }
            finally { Native.FindVolumeClose(find); }
            return list;
        }

        const int FILE_DEVICE_CD_ROM = 2, FILE_DEVICE_DISK = 7, FILE_DEVICE_DVD = 0x33;

        /// <summary>The disk a volume is on, for blaming a failed query on it: true and the number (or -1 for an optical drive, nothing
        /// to blame) when known; false when the volume cannot be placed at all.</summary>
        static bool DeviceOf(string vol, out int disk)
        {
            disk = -1;
            try
            {
                using (SafeFileHandle h = Native.CreateFileW(vol.TrimEnd('\\'), 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    byte[] dn = new byte[12];
                    if (!Native.IoctlOut(h, Native.IOCTL_STORAGE_GET_DEVICE_NUMBER, dn)) return false;
                    int type = BitConverter.ToInt32(dn, 0);
                    if (type == FILE_DEVICE_CD_ROM || type == FILE_DEVICE_DVD) return true;
                    if (type != FILE_DEVICE_DISK) return false;
                    disk = BitConverter.ToInt32(dn, 4);
                    return disk >= 0;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Adds the volume's extents to the list. False only when a failure cannot be blamed on one disk (see ListVolumes).</summary>
        static bool AddVolume(List<VolumeInfo> list, string vol, List<int> failedDisks)
        {
            byte[] ext = new byte[8 + 24 * 16];
            bool extOk;
            using (SafeFileHandle h = Native.CreateFileW(vol.TrimEnd('\\'), 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                extOk = !h.IsInvalid && Native.IoctlOut(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, ext);
            int count = extOk ? BitConverter.ToInt32(ext, 0) : 0;
            if (!extOk || count < 1 || count > 16)
            {
                int d;
                if (!DeviceOf(vol, out d)) return false;
                if (d >= 0 && !failedDisks.Contains(d)) failedDisks.Add(d);
                return true;
            }

            string letters = "";
            char[] paths = new char[1024];
            int len;
            if (Native.GetVolumePathNamesForVolumeNameW(vol, paths, paths.Length, out len))
            {
                foreach (string p in new string(paths, 0, Math.Max(0, Math.Min(len, paths.Length))).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                    letters += (letters.Length > 0 ? " " : "") + p.TrimEnd('\\');
            }
            else
            {
                // The mount points (letters) of this volume are not known: neither are the protection flags of its disks.
                for (int i = 0; i < count; i++)
                {
                    int d = BitConverter.ToInt32(ext, 8 + i * 24);
                    if (!failedDisks.Contains(d)) failedDisks.Add(d);
                }
            }
            StringBuilder label = new StringBuilder(261), fs = new StringBuilder(261);
            uint serial, maxComp, flags;
            Native.GetVolumeInformationW(vol, label, label.Capacity, out serial, out maxComp, out flags, fs, fs.Capacity);

            for (int i = 0; i < count; i++)
            {
                VolumeInfo v = new VolumeInfo();
                v.Name = vol;
                v.Letters = letters;
                v.Label = label.ToString();
                v.FileSystem = fs.ToString();
                v.DiskNumber = BitConverter.ToInt32(ext, 8 + i * 24);
                v.Offset = BitConverter.ToInt64(ext, 8 + i * 24 + 8);
                v.Length = BitConverter.ToInt64(ext, 8 + i * 24 + 16);
                v.SingleExtent = count == 1;
                list.Add(v);
            }
            return true;
        }
    }

    /// <summary>
    /// The IDs of the snapshots this program has made and not yet deleted, kept in a small file so that a crash, a killed process,
    /// a logoff or an update restart cannot leave them behind for good: the next start deletes them. Only IDs in this file are
    /// ever touched, so snapshots of Windows, backup software or the user are never deleted.
    /// </summary>
    internal static class SnapshotRegistry
    {
        const string FileName = "snapshots.txt";
        const string MutexName = "DiskDuplicator.ActiveSnapshots";
        static int cleaned;

        /// <summary>The places the file may be in, best first: C:\ProgramData\DiskDuplicator, then the user's profile.</summary>
        static string[] Candidates()
        {
#if VERIFYTEST
            if (!string.IsNullOrEmpty(TestHooks.SnapFile)) return new string[] { TestHooks.SnapFile };
#endif
            List<string> l = new List<string>();
            try { l.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DiskDuplicator", FileName)); } catch (Exception) { }
            try { l.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskDuplicator", FileName)); } catch (Exception) { }
            return l.ToArray();
        }

        // A snapshot ID is a GUID in braces. Anything else in the file is ignored, so the file cannot inject a WMI query.
        internal static bool ValidId(string id)
        {
            return id != null && System.Text.RegularExpressions.Regex.IsMatch(id, @"^\{[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}$");
        }

        /// <summary>Read-modify-write of one file under an exclusive open, repeated for a few seconds while another instance has it.</summary>
        static bool Update(string path, Func<List<string>, bool> change, bool create)
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        if (!create) return true;
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    }
                    using (FileStream fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        List<string> ids = new List<string>();
                        string text = new StreamReader(fs, Encoding.ASCII).ReadToEnd();
                        foreach (string line in text.Split('\r', '\n'))
                        {
                            string t = line.Trim();
                            if (ValidId(t) && !ids.Contains(t)) ids.Add(t);
                        }
                        if (!change(ids)) return true;
                        byte[] data = Encoding.ASCII.GetBytes(string.Join("\r\n", ids.ToArray()) + (ids.Count > 0 ? "\r\n" : ""));
                        fs.SetLength(0);
                        fs.Write(data, 0, data.Length);
                        fs.Flush();
                    }
                    return true;
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch (IOException) { Thread.Sleep(100); }
            }
            return false;
        }

        /// <summary>Records a snapshot that was just made. Never throws; the first place that can be written to is used.</summary>
        public static void Add(string id)
        {
            if (!ValidId(id)) return;
            foreach (string path in Candidates())
                if (Update(path, delegate(List<string> ids) { if (ids.Contains(id)) return false; ids.Add(id); return true; }, true)) return;
        }

        /// <summary>Forgets a snapshot that has been deleted (or is not there any more).</summary>
        public static void Remove(string id)
        {
            if (!ValidId(id)) return;
            foreach (string path in Candidates())
                Update(path, delegate(List<string> ids) { return ids.Remove(id); }, false);
        }

        /// <summary>Every recorded ID.</summary>
        public static List<string> ReadAll()
        {
            List<string> all = new List<string>();
            foreach (string path in Candidates())
                Update(path, delegate(List<string> ids)
                {
                    foreach (string id in ids) if (!all.Contains(id)) all.Add(id);
                    return false;
                }, false);
            return all;
        }

        // While this process holds a snapshot it keeps a handle to a named mutex (never owned, only open). The object exists for as
        // long as some process holds a handle, so a crashed instance cannot block the cleanup for ever.
        static Mutex held;
        static int refs;
        static readonly object gate = new object();

        public static void Enter()
        {
            lock (gate)
            {
                if (refs++ > 0) return;
                try { held = new Mutex(false, @"Global\" + MutexName); }
                catch (Exception)
                {
                    try { held = new Mutex(false, MutexName); } catch (Exception) { held = null; }
                }
            }
        }

        public static void Leave()
        {
            lock (gate)
            {
                if (refs == 0 || --refs > 0) return;
                if (held != null) { try { held.Close(); } catch (Exception) { } held = null; }
            }
        }

        /// <summary>Whether a snapshot of this program may be in use right now: by this process or by another instance.</summary>
        public static bool AnyInUse()
        {
            foreach (string name in new string[] { @"Global\" + MutexName, MutexName })
            {
                Mutex m;
                try
                {
                    if (Mutex.TryOpenExisting(name, out m)) { m.Close(); return true; }
                }
                catch (UnauthorizedAccessException) { return true; }       // it exists, but cannot be opened
                catch (Exception) { }
            }
            return false;
        }

        /// <summary>
        /// Deletes the recorded snapshots that still exist. <paramref name="delete"/> returns 1 deleted, 0 not there, -1 failed
        /// (the ID stays recorded). Stops at once when a job is making or reading snapshots. Returns how many were deleted.
        /// </summary>
        public static int Cleanup(Func<string, int> delete)
        {
            int count = 0;
            List<string> ids = ReadAll();            // read before looking for a running job: what is in the file now is not from a job that starts later
            foreach (string id in ids)
            {
                if (AnyInUse()) break;
                int r;
                try { r = delete(id); } catch (Exception) { r = -1; }
                if (r < 0) continue;
                Remove(id);
                if (r > 0) count++;
            }
            if (count > 0) { Interlocked.Add(ref cleaned, count); DiagLog.Early("snapshot cleanup: " + count + " snapshot(s) left by an earlier run deleted (of " + ids.Count + " recorded)"); }
            return count;
        }

        /// <summary>At program start: cleans up in the background. Needs administrator rights (without them WMI would say nothing useful), silent otherwise.</summary>
        public static void CleanupInBackground()
        {
            try
            {
                if (!Program.IsAdmin()) return;
#if VERIFYTEST
                if (!string.IsNullOrEmpty(TestHooks.SnapFile)) return;      // a self-test works on its own file with made-up IDs
#endif
                Thread t = new Thread(delegate() { try { Cleanup(ShadowCopy.DeleteById); } catch (Exception) { } });
                t.IsBackground = true;
                t.Priority = ThreadPriority.BelowNormal;
                t.Start();
            }
            catch (Exception) { }
        }

        /// <summary>How many leftover snapshots were deleted since the last call (0 mostly).</summary>
        public static int TakeCleaned() { return Interlocked.Exchange(ref cleaned, 0); }
    }

    /// <summary>Volume Shadow Copy snapshot created through WMI. Deleted on Dispose.</summary>
    internal sealed class ShadowCopy : IDisposable
    {
        public string Id;
        public string DevicePath;
        bool entered;

        // The snapshots alive in this process, so that a logoff or shutdown can remove them quickly.
        static readonly List<ShadowCopy> live = new List<ShadowCopy>();

        public static ShadowCopy Create(string volumeName)
        {
            SnapshotRegistry.Enter();       // from here on, other instances leave the recorded snapshots alone
            try
            {
                ShadowCopy sc = CreateCore(volumeName);
                sc.entered = true;
                lock (live) live.Add(sc);
                return sc;
            }
            catch { SnapshotRegistry.Leave(); throw; }
        }

        static ShadowCopy CreateCore(string volumeName)
        {
            ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();
            using (ManagementClass mc = new ManagementClass(scope, new ManagementPath("Win32_ShadowCopy"), null))
            using (ManagementBaseObject inp = mc.GetMethodParameters("Create"))
            {
                inp["Volume"] = volumeName;
                inp["Context"] = "ClientAccessible";
                using (ManagementBaseObject outp = mc.InvokeMethod("Create", inp, null))
                {
                    uint rv = Convert.ToUInt32(outp["ReturnValue"]);
                    if (rv != 0) throw new IOException("VSS error " + rv);
                    ShadowCopy sc = new ShadowCopy();
                    sc.Id = (string)outp["ShadowID"];
                    SnapshotRegistry.Add(sc.Id);        // at once: from now on a crash cannot lose track of it
                    try
                    {
                        using (ManagementObject mo = sc.Find())
                        {
                            if (mo == null) throw new IOException("VSS: snapshot not found");
                            sc.DevicePath = (string)mo["DeviceObject"];
                        }
                        if (string.IsNullOrEmpty(sc.DevicePath)) throw new IOException("VSS: snapshot has no device");
                    }
                    catch
                    {
                        // The snapshot exists but cannot be used: it must not stay behind and take up shadow storage.
                        sc.DisposeCore();
                        throw;
                    }
                    return sc;
                }
            }
        }

        /// <summary>
        /// Deletes the snapshot with this ID if it is one of ours (a client-accessible one, which is what this program makes).
        /// Returns 1 deleted, 0 not there (or not ours), -1 could not be done.
        /// </summary>
        public static int DeleteById(string id)
        {
            if (!SnapshotRegistry.ValidId(id)) return 0;
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + id + "'"))
                    foreach (ManagementObject mo in q.Get())
                        using (mo)
                        {
                            object ca = mo["ClientAccessible"];
                            if (!(ca is bool) || !(bool)ca) return 0;
                            mo.Delete();
                            return 1;
                        }
                return 0;
            }
            catch (Exception) { return -1; }
        }

        /// <summary>Deletes every snapshot of this process, quickly (the session is ending). Best effort.</summary>
        public static void DisposeAll()
        {
            ShadowCopy[] all;
            lock (live) all = live.ToArray();
            foreach (ShadowCopy sc in all) sc.Dispose();
        }

        /// <summary>
        /// Whether Windows still keeps this snapshot. Windows deletes snapshots by itself, for example when the room for shadow copies
        /// runs out while the volume is busy. False also when the question cannot be answered: a snapshot that cannot be confirmed is not trusted.
        /// </summary>
        public bool Exists()
        {
            string id = Id;
            if (id == null) return false;
            try
            {
                using (ManagementObject mo = Find()) return mo != null;
            }
            catch (Exception) { return false; }
        }

        ManagementObject Find()
        {
            using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + Id + "'"))
                foreach (ManagementObject mo in q.Get()) return mo;
            return null;
        }

        public void Dispose()
        {
            DisposeCore();
            lock (live) live.Remove(this);
            if (entered) { entered = false; SnapshotRegistry.Leave(); }
        }

        void DisposeCore()
        {
            string id;
            lock (live) { id = Id; Id = null; }
            if (id == null) return;
            bool gone = false;
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + id + "'"))
                    foreach (ManagementObject mo in q.Get()) using (mo) mo.Delete();
                gone = true;        // deleted, or it was not there any more
            }
            catch (Exception) { }
            if (gone) SnapshotRegistry.Remove(id);      // not deleted: it stays recorded and the next start deletes it
        }
    }

    /// <summary>The snapshot a volume was being read from disappeared during the copy; the copy is stopped instead of mixing in live data.</summary>
    internal sealed class SnapshotLostException : IOException
    {
        public SnapshotLostException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// T23: a source volume held locked (FSCTL_LOCK_VOLUME, no dismount) so that nothing writes to it while it is read directly.
    /// Other programs cannot open files on it until the lock is released (Dispose, which every end of a job reaches). The handle
    /// also serves the bitmap and change-marker queries, which cannot open the locked volume a second time.
    /// </summary>
    internal sealed class VolumeLock : IDisposable
    {
        public SafeFileHandle Handle;       // null when the volume could not be opened at all
        public bool Locked;
        public string VolumeName = "";      // \\?\Volume{guid}\
        public string Title = "";           // letter or label, for messages

        /// <summary>Opens the volume and tries to lock it (a few times: a program may be closing its files). Never throws; check Locked.</summary>
        public static VolumeLock Take(string volumeName, string title, string testPath)
        {
            VolumeLock v = new VolumeLock();
            v.VolumeName = volumeName; v.Title = title;
#if VERIFYTEST
            if (testPath != null)
            {
                // A file stands for the volume: an extra handle on it that is closed again when the "lock" is released.
                v.Handle = Native.CreateFileW(testPath, Native.GENERIC_READ, 1, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                v.Locked = !v.Handle.IsInvalid && Environment.GetEnvironmentVariable("DDUP_TEST_VSS_LOCK") != "fail";
                DiagLog.Info("test hook: volume " + title + " - " + (v.Locked ? "locked" : "not locked (pretend: in use)"));
                return v;
            }
#endif
            try
            {
                string path = volumeName.TrimEnd('\\');
                SafeFileHandle h = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); h = Native.CreateFileW(path, Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero); }
                if (h.IsInvalid)
                {
                    DiagLog.Warn("volume " + title + ": cannot be opened for the lock (Windows error " + Marshal.GetLastWin32Error() + ")");
                    h.Dispose();
                    return v;
                }
                v.Handle = h;
                int err = 0;
                for (int i = 0; i < 3 && !v.Locked; i++)
                {
                    v.Locked = Native.LockVolume(h);
                    if (!v.Locked) { err = Marshal.GetLastWin32Error(); Thread.Sleep(300); }
                }
                if (!v.Locked) DiagLog.Warn("volume " + title + ": FSCTL_LOCK_VOLUME failed (Windows error " + err + "): the volume is in use");
            }
            catch (Exception ex) { DiagLog.Warn("volume " + title + ": the lock failed: " + ex.Message); }
            return v;
        }

        public void Dispose()
        {
            SafeFileHandle h = Handle;
            Handle = null;
            if (h == null) return;
            try { if (Locked) Native.UnlockVolume(h); } catch (Exception) { }
            try { h.Dispose(); } catch (Exception) { }
            if (Locked) DiagLog.Info("volume " + Title + " - unlocked");
            Locked = false;
        }
    }

    /// <summary>
    /// T23, rule D (T26: refined, see the comment block at the top of Rescue.cs): how a job treats snapshots of this source.
    /// Avoid: each NTFS volume is locked instead of getting a snapshot (a failing disk is not written to, and a snapshot
    /// writes); Lock: always set with Avoid; Fallback: a volume that cannot be locked gets a snapshot as in 2.3.3 (bad health,
    /// clone and backup), otherwise it is read live with a warning and the result may be inconsistent (resume); Why: the log
    /// line that tells the user.
    /// </summary>
    internal sealed class SnapshotPlan
    {
        public bool Avoid, Lock, Fallback;
        public string Why = "";
        /// <summary>
        /// T31: snapshots are on (spec.Vss). Off (--no-vss, the box unticked) means no snapshot is ever made, not no protection:
        /// a resumed clone still locks its volumes (Avoid), and a clone that enters rescue mode locks them then (LockAtRescue).
        /// </summary>
        public bool Vss = true, LockAtRescue;
        /// <summary>
        /// T29: volumes (\\?\Volume{guid}\) that are never locked, neither when the job opens them nor when rescue mode starts:
        /// the image of this backup (with its .partial and temporary file, all in the image's folder) is written to them.
        /// </summary>
        public readonly List<string> NoLock = new List<string>();

        public bool Keeps(string volumeName)
        {
            foreach (string v in NoLock) if (string.Equals(v, volumeName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathNameW(string fileName, StringBuilder volumePathName, int bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, StringBuilder volumeName, int bufferLength);

        /// <summary>The volume (\\?\Volume{guid}\) of the folder of a path, or null when Windows does not say.</summary>
        static string VolumeOf(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string dir = Path.GetDirectoryName(full) ?? full;
                StringBuilder root = new StringBuilder(1024);
                if (!GetVolumePathNameW(dir, root, root.Capacity)) return null;
                string r = root.ToString();
                if (!r.EndsWith("\\", StringComparison.Ordinal)) r += "\\";
                StringBuilder name = new StringBuilder(128);
                if (!GetVolumeNameForVolumeMountPointW(r, name, name.Capacity)) return null;
                return name.ToString();
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// T29: a backup whose image is stored on the source disk itself: the volume that holds it is never locked (a lock would
        /// make creating the image fail). Found by the volume of the image's folder, else by its drive letter; when neither tells
        /// which volume it is, no volume of the source is locked (each gets a snapshot, as in 2.3.3). Other jobs: nothing.
        /// </summary>
        public void KeepImageVolume(JobSpec spec, DiskInfo d)
        {
            if (spec == null || spec.Mode != JobMode.Backup || !spec.Vss || string.IsNullOrEmpty(spec.Target)) return;
#if VERIFYTEST
            // DDUP_TEST_VSS_TARGETVOL=1: the image counts as stored on the pretend volume "T:" of a file source.
            if (d == null)
            {
                if (Environment.GetEnvironmentVariable("DDUP_TEST_VSS_TARGETVOL") == "1")
                {
                    NoLock.Add(DiskSource.TestVolumeName);
                    DiagLog.Info("snapshots: the image of this backup is on volume T: of the source (test hook): that volume is never locked");
                }
                return;
            }
#endif
            if (d == null || !Space.IsOnDisk(d, spec.Target)) return;
            string vol = VolumeOf(spec.Target);
            string how = "its folder";
            VolumeInfo hit = null;
            if (vol != null)
                foreach (VolumeInfo v in d.Volumes) if (string.Equals(v.Name, vol, StringComparison.OrdinalIgnoreCase)) hit = v;
            if (hit == null)
            {
                how = "its drive letter";
                try
                {
                    string root = Path.GetPathRoot(Path.GetFullPath(spec.Target)).TrimEnd('\\').ToUpperInvariant();
                    if (root.Length > 0)
                        foreach (VolumeInfo v in d.Volumes)
                            if ((" " + v.Letters.ToUpperInvariant() + " ").Contains(" " + root + " ")) hit = v;
                }
                catch (Exception) { }
            }
            if (hit != null)
            {
                NoLock.Add(hit.Name);
                DiagLog.Info("snapshots: the image of this backup is on volume " + DiskSource.VolLogName(hit) + " of the source (found by " + how + "): that volume is never locked");
                return;
            }
            foreach (VolumeInfo v in d.Volumes) NoLock.Add(v.Name);
            DiagLog.Warn("snapshots: the image of this backup is on the source disk, but not known on which of its volumes: no volume of the source is locked");
        }

        /// <summary>Whether the health of a disk is bad: status bad, or a score in the red band. Unknown health is not bad.</summary>
        internal static bool HealthBad(int status, int score)
        {
            return status == 2 || (score >= 0 && Health.Band(score) == 2);
        }

        /// <summary>The plan for a job on this source disk (diskNumber -1: a file). Health is only what the window read in this session.</summary>
        public static SnapshotPlan For(JobSpec spec, int diskNumber)
        {
            SnapshotPlan p = new SnapshotPlan();
            if (spec == null) return p;
            bool clone = spec.Mode == JobMode.Clone;
            if (!spec.Vss)
            {
                // T31: snapshots off. A lock writes nothing to the disk, so a resumed clone (rescue mode from its first read) locks
                // its NTFS volumes as with snapshots on; a volume that cannot be locked is read live (warning, may be inconsistent).
                // An ordinary clone stays as in 2.3.3 (no locks) until rescue mode starts; backups are not changed.
                p.Vss = false;
                if (clone && spec.Resume)
                {
                    p.Avoid = true; p.Lock = true; p.Why = "log.vss.resume";
                    DiagLog.Info("snapshots are off (--no-vss), but this is a resumed copy of a failing disk: its NTFS volumes are locked all the same " +
                                 "(a lock writes nothing to the disk; no snapshot is made); a volume that cannot be locked is read live");
                }
                else if (clone) p.LockAtRescue = true;
                return p;
            }
            int st = -1, sc = -1;
            bool known = diskNumber >= 0 && DiagLog.HealthStatus(diskNumber, out st, out sc);
            // T24: what the command line read before the job (for a disk it is also noted in DiagLog; test builds: a file too).
            if (!known && spec.HealthRead) { known = true; st = spec.HealthStatus; sc = spec.HealthScore; }
#if VERIFYTEST
            string t = Environment.GetEnvironmentVariable("DDUP_TEST_HEALTH");
            if (diskNumber < 0 && !string.IsNullOrEmpty(t)) { known = true; st = t == "bad" ? 2 : t == "caution" ? 1 : 0; sc = t == "bad" ? 20 : t == "caution" ? 60 : 95; }
#endif
            if (clone && spec.Resume)
            {
                // A resumed copy is rescue mode from its first read: no snapshot is worth the writes to the failing disk. A volume
                // that cannot be locked is read live (warning, may be inconsistent).
                p.Avoid = true; p.Lock = true; p.Why = "log.vss.resume";
            }
            else if (known && HealthBad(st, sc))
            {
                // T26: clone and backup alike: a lock instead of a snapshot; a volume that cannot be locked gets its snapshot.
                p.Avoid = true; p.Lock = true; p.Fallback = true; p.Why = "log.vss.bad";
            }
            if (p.Avoid) DiagLog.Warn("snapshots: the volumes of this source are locked instead (" + (known && !(clone && spec.Resume) ? "health status " + st + ", score " + sc : "resume") + "); " +
                                      (p.Fallback ? "a volume that cannot be locked gets a snapshot" : "a volume that cannot be locked is read live"));
            return p;
        }
    }

#if VERIFYTEST
    /// <summary>
    /// Test builds only (T23): a plain-file source with DDUP_TEST_VSS=1 stands in for a disk with one NTFS volume "T:".
    ///   DDUP_TEST_VSS_SNAPFILE = path   the "snapshot" of the volume is this file (same size); without it, a second handle on the source
    ///   DDUP_TEST_VSS_OLDFREE / _NEWFREE = offset:length[,...]   free areas of the cluster bitmap taken from the snapshot / read from
    ///                                    the live volume later (unset: no bitmap, everything in use)
    ///   DDUP_TEST_VSS_LOCK = fail       the volume cannot be locked (in use)
    ///   DDUP_TEST_HEALTH = bad|caution|ok   the health of the source disk
    /// </summary>
    internal static class VssTestHooks
    {
        public static bool Enabled { get { return Environment.GetEnvironmentVariable("DDUP_TEST_VSS") == "1"; } }

        /// <summary>A bitmap of 4096-byte clusters, all in use except the listed areas; null when the variable is not set.</summary>
        public static byte[] Bitmap(string variable, long length, out long clusterSize, out long clusterCount)
        {
            clusterSize = 0; clusterCount = 0;
            string spec = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(spec)) return null;
            clusterSize = 4096; clusterCount = length / clusterSize;
            byte[] bm = new byte[(clusterCount + 7) / 8];
            for (long c = 0; c < clusterCount; c++) bm[c >> 3] |= (byte)(1 << (int)(c & 7));
            foreach (string part in spec.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = part.Split(':');
                long a = long.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture) / clusterSize, e = (long.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture) + long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)) / clusterSize;
                for (long c = a; c < e && c < clusterCount; c++) bm[c >> 3] &= (byte)~(1 << (int)(c & 7));
            }
            return bm;
        }
    }

    /// <summary>Test builds only: a plain-file source read as one snapshotted volume, with faults of the snapshot.</summary>
    internal static class SnapshotTestHooks
    {
        public static readonly bool Snapshot = Env("DDUP_TEST_SNAPSHOT", 0) != 0;      // the file source has a "snapshot" (a second handle to it)
        public static readonly long FailAt = Env("DDUP_TEST_SNAP_FAIL", -1);           // every snapshot read covering this byte fails...
        public static readonly int FailCode = (int)Env("DDUP_TEST_SNAP_FAIL_CODE", 31); // ...with this error (0: end of stream)
        public static readonly bool Gone = Env("DDUP_TEST_SNAP_GONE", 0) != 0;          // the snapshot no longer exists when asked

        static long Env(string name, long def)
        {
            long v;
            string s = Environment.GetEnvironmentVariable(name);
            return s != null && long.TryParse(s, out v) ? v : def;
        }
    }
#endif

    /// <summary>
    /// T29: a volume of the source as the rescue map keeps it: its extent on the source DISK (what identifies it across runs,
    /// whatever its letter or the language) and a name for messages only. Map text: "start+length:name" (bytes, invariant
    /// culture; the name without '|' and line breaks).
    /// </summary>
    internal sealed class VolExtent
    {
        public readonly long Start, Length;
        public readonly string Name;

        public VolExtent(long start, long length, string name)
        {
            Start = start; Length = length;
            Name = (name ?? "").Replace('|', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        public override string ToString()
        {
            return Start.ToString(System.Globalization.CultureInfo.InvariantCulture) + "+" + Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + Name;
        }

        /// <summary>One entry of the map text; null when it is not "start+length:name" with start >= 0 and length > 0.</summary>
        public static VolExtent Parse(string s)
        {
            if (s == null) return null;
            int colon = s.IndexOf(':'), plus = s.IndexOf('+');
            if (colon < 0 || plus <= 0 || plus > colon) return null;
            long a, n;
            System.Globalization.NumberStyles ns = System.Globalization.NumberStyles.None;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!long.TryParse(s.Substring(0, plus), ns, inv, out a) || !long.TryParse(s.Substring(plus + 1, colon - plus - 1), ns, inv, out n)) return null;
            if (a < 0 || n <= 0 || a > long.MaxValue - n) return null;
            return new VolExtent(a, n, s.Substring(colon + 1));
        }

        /// <summary>Adds e unless the list holds the same extent already.</summary>
        public static void AddTo(List<VolExtent> list, VolExtent e)
        {
            foreach (VolExtent x in list) if (x.Start == e.Start && x.Length == e.Length) return;
            list.Add(e);
        }
    }

    /// <summary>
    /// A disk (or a raw file) as a readable source. Mounted NTFS volumes are read from VSS snapshots,
    /// and their free clusters are reported as free space instead of being read.
    /// </summary>
    internal sealed unsafe class DiskSource : IDisposable
    {
        sealed class Region
        {
            public long Start, Length;
            public RawDevice Dev;       // snapshot device
            public ShadowCopy Shadow;
            public byte[] Bitmap;       // null = everything in use
            public long ClusterSize, ClusterCount;
            public string Name = "";    // volume, for messages
            public long LiveBytes;      // read from the disk itself because the snapshot refused them (a warning)
            public long TailBytes;      // the same at the very end of the volume, which snapshots often do not return (only logged)
            // Every piece counted into LiveBytes or TailBytes: { disk offset, length, 1 = tail }. Rewind uses it to take back what a re-read would count twice.
            public readonly List<long[]> Fallbacks = new List<long[]>();
            public DateTime AliveUntil; // the snapshot was confirmed to exist a moment ago; checked again after this time
            // T23
            public string VolName = ""; // \\?\Volume{guid}\ (for the lock)
            public bool WasSnapshot;    // read from a snapshot at first (Dev == null afterwards: the program removed it and the volume is read directly)
            public VolumeLock Lock;     // held until the source is disposed; null when not locked
            public long SnapBytes;      // read from the snapshot
            public long DirectBytes;    // read directly from the disk after the snapshot was removed
            // T26: names. Label: as in the messages of 2.3.3 (letter, else label, else size); Name: letter, else the offset on the
            // disk (messages of rescue mode, the map file); LogName: the same in English for the diagnostic log (never a label).
            public string Label = "", LogName = "";
        }

        RawDevice disk;
        readonly List<Region> regions = new List<Region>();
        public long Length;
        public int SectorSize = 512;
        public int DiskNumber = -1;
        public string Metadata = "";
        public string Title = "";       // disk title or file path, for messages
        /// <summary>Warnings logged while the source was opened (snapshot not made, volume read live); the job adds them to its summary.</summary>
        public readonly List<string> OpenWarnings = new List<string>();
        // T22: rescue mode.
        /// <summary>A physical disk (or, in test builds, a file standing in for one): a clone switches to rescue mode at its first media error.</summary>
        public bool RescueCapable;
        /// <summary>Set by a clone of a RescueCapable source: a media error is thrown as MediaErrorException instead of being zero-filled.</summary>
        public bool StopAtMedia;
        List<VolumeInfo> vols = new List<VolumeInfo>();     // the volumes of the source disk (for the list of lost areas and the change markers)
        // T23: locked volumes (released in Dispose), and whether cluster bitmaps are wanted (a bitmap read again after the snapshot is dropped).
        readonly List<VolumeLock> locks = new List<VolumeLock>();
        bool smartBitmaps;
        string testVolumePath;      // test builds: the file that stands for the volume
        // T26: volumes read live with neither a lock nor a snapshot (diagnostic names). unguarded: always "may be inconsistent"
        // (a lock that failed where it was to replace the snapshot, a snapshot that failed on a disk in bad health);
        // unguardedPlain: the 2.3.3 case (a snapshot that failed on a healthy disk), which makes the result "may be inconsistent"
        // only in rescue mode. A mounted non-NTFS volume is in neither list: it keeps its 2.3.3 warning only.
        readonly List<string> unguarded = new List<string>(), unguardedPlain = new List<string>();
        // T29: every NTFS volume the job guarded (or tried to): its extent, whether it is read unguarded, and the bytes of it
        // read in this run by any means (snapshot, lock, live). Kept after ReleaseSnapshots, for the map file of a stopped copy.
        sealed class VolRead
        {
            public string Name = "", LogName = "";
            public long Start, Length, Bytes;
            public bool Unguarded;
            public Region R;
            public string VolName = "";     // T31: \\?\Volume{guid}\ of a volume read live with snapshots off (for the lock in rescue mode)
            public bool Locked;             // T31: that volume was locked when rescue mode started
        }
        readonly List<VolRead> volReads = new List<VolRead>();
        SnapshotPlan plan;          // T29: the plan the volumes were opened with (its volumes that hold the image are never locked)
        // T31: snapshots off, a clone that is not resumed: its NTFS volumes are read live as in 2.3.3 (no region, no lock). When rescue
        // mode starts they are locked (LeaveSnapshots); what was read of a volume before its lock held, or all of it when the lock
        // fails, was read unguarded, and in rescue mode that makes the copy of the volume "may be inconsistent" (rule F).
        readonly List<VolRead> liveVols = new List<VolRead>();

        void AddLiveVolume(string name, string logName, string volName, long start, long length)
        {
            VolRead vr = new VolRead();
            vr.Name = name; vr.LogName = logName; vr.VolName = volName; vr.Start = start; vr.Length = length; vr.Unguarded = true;
            volReads.Add(vr);
            liveVols.Add(vr);
        }

        void OpenWarn(Action<string> log, string line)
        {
            log(line);
            OpenWarnings.Add(line);
        }

        /// <summary>
        /// T26: why the copy may be inconsistent because a volume was read live with neither a lock nor a snapshot; null when
        /// none was. rescue: the job is in rescue mode (then the 2.3.3 cases count too).
        /// </summary>
        public string UnguardedWhy(bool rescue)
        {
            List<string> v = new List<string>(unguarded);
            if (rescue) foreach (string x in unguardedPlain) if (!v.Contains(x)) v.Add(x);
            // T31: snapshots off: a volume of which anything was read live before a lock held it (rescue mode only, as above).
            if (rescue) foreach (VolRead x in liveVols) if (x.Unguarded && Interlocked.Read(ref x.Bytes) > 0 && !v.Contains(x.LogName)) v.Add(x.LogName);
            if (v.Count == 0) return null;
            return (v.Count == 1 ? "volume " : "volumes ") + string.Join(", ", v.ToArray()) + " read live with neither a lock nor a snapshot";
        }

        /// <summary>
        /// T29: counts a read of [pos, pos + n) of the disk into the volumes and watched extents it overlaps. Called by the two
        /// places every read of the job ends in (DiskRead: the disk itself; SnapRead: a snapshot), so it counts every read,
        /// whether or not the volume has a region, a lock or a snapshot.
        /// </summary>
        void Touch(long pos, long n)
        {
            foreach (VolRead v in volReads) Add(v, pos, n);
            TouchWatched(pos, n);
        }

        /// <summary>T30: counts [pos, pos + n) into the watched extents only (Read calls it for every span it decides about).</summary>
        void TouchWatched(long pos, long n)
        {
            VolRead[] w = watched;
            foreach (VolRead v in w) Add(v, pos, n);
        }

        static void Add(VolRead v, long pos, long n)
        {
            long a = Math.Max(pos, v.Start), e = Math.Min(pos + n, v.Start + v.Length);
            if (e > a) Interlocked.Add(ref v.Bytes, e - a);
        }

        // T29: extents of the source disk (volumes an earlier run of a resumed copy read from a snapshot or unguarded) whose reads
        // are counted, independent of Guard. Replaced as a whole (copy on write), so reads can walk it without a lock.
        VolRead[] watched = new VolRead[0];

        /// <summary>T29: what was read so far no longer counts as read by this run (a resume after its checks read the start of the source).</summary>
        public void ForgetReads()
        {
            foreach (VolRead v in volReads) Interlocked.Exchange(ref v.Bytes, 0);
            foreach (VolRead v in watched) Interlocked.Exchange(ref v.Bytes, 0);
        }

        /// <summary>T29: from now on the reads of [start, start + length) of the disk are counted (ReadFrom).</summary>
        public void Watch(long start, long length)
        {
            VolRead v = new VolRead();
            v.Start = start; v.Length = length;
            List<VolRead> l = new List<VolRead>(watched);
            l.Add(v);
            watched = l.ToArray();
        }

        /// <summary>T29: the bytes of [start, start + length) read since Watch was called for it (0 when it was not watched).</summary>
        public long ReadFrom(long start, long length)
        {
            long n = 0;
            foreach (VolRead v in watched) if (v.Start == start && v.Length == length) n += Interlocked.Read(ref v.Bytes);
            return n;
        }

        /// <summary>T29: the volumes of which this run read at least one byte from a snapshot (extent on the disk, name for messages).</summary>
        public List<VolExtent> SnapshotReadVolumes()
        {
            List<VolExtent> res = new List<VolExtent>();
            foreach (VolRead v in volReads)
                if (v.R != null && v.R.WasSnapshot && v.R.SnapBytes > 0) VolExtent.AddTo(res, new VolExtent(v.Start, v.Length, v.Name));
            return res;
        }

        /// <summary>T29: the volumes of which this run read at least one byte live with neither a lock nor a snapshot.</summary>
        public List<VolExtent> UnguardedReadVolumes()
        {
            List<VolExtent> res = new List<VolExtent>();
            foreach (VolRead v in volReads)
                if (v.Unguarded && Interlocked.Read(ref v.Bytes) > 0) VolExtent.AddTo(res, new VolExtent(v.Start, v.Length, v.Name));
            return res;
        }

        public long BadBytes
        {
            get
            {
                return disk.BadBytes;
            }
        }

        /// <summary>Where the BadBytes are: { disk offset, length } of every area replaced with zeros, ascending.</summary>
        public List<long[]> BadRanges { get { return disk.BadRanges; } }

        public static DiskSource OpenFile(string path) { return OpenFile(path, null, null); }

        /// <summary>plan and log are used by test builds only (a file that stands in for a disk with snapshots and locks).</summary>
        public static DiskSource OpenFile(string path, SnapshotPlan plan, Action<string> log)
        {
            DiskSource s = new DiskSource();
            s.disk = RawDevice.OpenRead(path);
            s.Title = path;
            s.Length = s.disk.Length;
            if (s.Length <= 0) { s.Dispose(); throw new IOException(L.T("err.empty")); }
#if VERIFYTEST
            s.Length += TestHooks.SourceExtra;      // a file that is shorter than it says
#endif
            s.Metadata = "created=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\nhost=" + Environment.MachineName +
                         "\nmodel=" + Path.GetFileName(path) + "\nsize=" + s.Length + "\n";
#if VERIFYTEST
            if (SnapshotTestHooks.Snapshot)
            {
                // The whole file stands in for one snapshotted volume: the "snapshot" is a second handle to the same file.
                Region r = new Region();
                r.Dev = RawDevice.OpenRead(path);
                r.Start = 0; r.Length = s.Length; r.Name = r.Label = r.LogName = "T:";
                s.regions.Add(r);
            }
            if (VssTestHooks.Enabled) s.TestVolume(plan ?? new SnapshotPlan(), log ?? delegate(string line) { });
            // T22: DDUP_TEST_RESCUE=1 makes the file stand in for a physical disk (rescue mode), with the faults of DDUP_TEST_BAD /
            // DDUP_TEST_LOST and, with DDUP_TEST_FRAGMENTS, an allocation bitmap of alternating used and free pieces.
            if (Environment.GetEnvironmentVariable("DDUP_TEST_RESCUE") == "1")
            {
                s.RescueCapable = true;
                s.disk.Faults = RescueTestFaults.FromEnvironment();
                RescueTestFaults.AddFragments(s);
            }
#endif
            return s;
        }

#if VERIFYTEST
        /// <summary>Test builds only (T23): the whole file is one NTFS volume "T:" with a snapshot, or with a lock when the plan avoids snapshots.</summary>
        void TestVolume(SnapshotPlan plan, Action<string> log)
        {
            smartBitmaps = true;
            testVolumePath = Title;
            Region r = new Region();
            // T26: DDUP_TEST_VSS_LABEL = text: the volume has no letter but this label (the diagnostic log must not show it).
            string label = Environment.GetEnvironmentVariable("DDUP_TEST_VSS_LABEL");
            if (string.IsNullOrEmpty(label)) r.Name = r.Label = r.LogName = "T:";
            else { r.Label = label; r.Name = L.F("vol.at", Fmt.Size(0)); r.LogName = "at disk offset 0"; }
            r.VolName = TestVolumeName;
            r.Start = 0; r.Length = Length;
            // T29: DDUP_TEST_VSS_VOLLEN = bytes: the volume covers only the start of the file; the rest lies outside any volume.
            long vl = SnapshotTestHooksEnv("DDUP_TEST_VSS_VOLLEN");
            if (vl > 0 && vl < Length) r.Length = vl;
            // T30: DDUP_TEST_VSS_VOLSTART = bytes: the volume starts there (DDUP_TEST_VSS_SNAPFILE then holds the volume only).
            long vs = SnapshotTestHooksEnv("DDUP_TEST_VSS_VOLSTART");
            if (vs > 0 && vs < Length) { r.Start = vs; r.Length = Math.Min(r.Length, Length - vs); }
            // T31: snapshots off, as OpenDisk: an ordinary clone reads the volume live (noted for rescue mode), a resume locks it.
            if (!plan.Vss && !plan.Avoid)
            {
                if (plan.LockAtRescue) AddLiveVolume(r.Name, r.LogName, r.VolName, r.Start, r.Length);
                return;
            }
            Guard(r, plan, log, delegate(Region x)
            {
                if (!plan.Vss) throw new InvalidOperationException("snapshots are off");
                log(L.F("log.vss", x.Label));
                // T26: DDUP_TEST_VSS_SNAPFAIL=1: the snapshot cannot be made.
                if (Environment.GetEnvironmentVariable("DDUP_TEST_VSS_SNAPFAIL") == "1") throw new IOException("VSS error 0x8004230F (test hook)");
                string snap = Environment.GetEnvironmentVariable("DDUP_TEST_VSS_SNAPFILE");
                x.Dev = RawDevice.OpenRead(string.IsNullOrEmpty(snap) ? Title : snap);
                x.Bitmap = VssTestHooks.Bitmap("DDUP_TEST_VSS_OLDFREE", x.Length, out x.ClusterSize, out x.ClusterCount);
                DiagLog.Info("test hook: snapshot of volume " + x.LogName + " created");
            });
        }

        /// <summary>Test builds only (T29): the volume GUID name of the pretend volume "T:".</summary>
        internal const string TestVolumeName = @"\\?\Volume{00000000-0000-0000-0000-000000000023}\";

        static long SnapshotTestHooksEnv(string name)
        {
            long v;
            string s = Environment.GetEnvironmentVariable(name);
            return s != null && long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : -1;
        }

        /// <summary>Test builds only: the whole file becomes one volume whose clusters alternate between used and free.</summary>
        internal void TestBitmap(long clusterSize, int usedRun, int freeRun)
        {
            Region r = new Region();
            r.Start = 0; r.Length = Length; r.Name = r.Label = r.LogName = "T:";
            r.ClusterSize = clusterSize; r.ClusterCount = Length / clusterSize;
            r.Bitmap = new byte[(r.ClusterCount + 7) / 8];
            for (long c = 0; c < r.ClusterCount; c++)
                if (c % (usedRun + freeRun) < usedRun) r.Bitmap[c >> 3] |= (byte)(1 << (int)(c & 7));
            regions.Clear();
            regions.Add(r);
        }

        /// <summary>Test builds only: the read counters of the "test hook: source reads" line start from here.</summary>
        public void ResetTestCounters() { if (disk.Faults != null) disk.Faults.ResetCounters(); }
        public string TestCounters { get { return disk.Faults != null ? disk.Faults.Counters() : ""; } }
#endif

        public static DiskSource OpenDisk(DiskInfo d, bool useVss, bool smart, Action<string> log)
        {
            return OpenDisk(d, useVss, smart, log, null);
        }

        /// <summary>plan (T23, rule D; T26): null or not Avoid = as before; Avoid = the NTFS volumes are locked instead (see Guard).</summary>
        public static DiskSource OpenDisk(DiskInfo d, bool useVss, bool smart, Action<string> log, SnapshotPlan plan)
        {
            DiskSource s = new DiskSource();
            s.smartBitmaps = smart;
            try
            {
                s.DiskNumber = d.Number;
                s.Title = d.Title;
                s.disk = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);
                s.Length = s.disk.Length;
                s.SectorSize = s.disk.SectorSize;
                s.RescueCapable = true;         // T22: a clone of it switches to rescue mode at its first media error
                s.vols = new List<VolumeInfo>(d.Volumes);

                StringBuilder meta = new StringBuilder();
                meta.Append("created=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');
                meta.Append("host=").Append(Environment.MachineName).Append('\n');
                meta.Append("model=").Append(d.Model).Append('\n');
                meta.Append("serial=").Append(d.Serial).Append('\n');
                meta.Append("size=").Append(s.Length).Append('\n');
                meta.Append("style=").Append(s.DetectStyle()).Append('\n');

                foreach (VolumeInfo v in d.Volumes)
                {
                    bool snap = false;
                    // Snapshots are made of NTFS volumes only; a mounted volume of another file system is read while it may be changing.
                    if (useVss && v.Letters.Length > 0 && v.FileSystem.Length > 0 && v.FileSystem != "NTFS")
                    {
                        // T26: as in 2.3.3 (a warning only), also in rescue mode: this volume never had a snapshot to lose.
                        s.OpenWarn(log, L.F("warn.nonntfs", VolLabel(v), v.FileSystem));
                    }
                    bool ntfs = v.SingleExtent && v.FileSystem == "NTFS" && v.Offset + v.Length <= s.Length;
                    // T31: snapshots off: a resumed clone still guards (locks) its volumes; an ordinary clone notes them for rescue mode.
                    if (ntfs && !useVss && !(plan != null && plan.Avoid))
                    {
                        if (plan != null && plan.LockAtRescue) s.AddLiveVolume(VolName(v), VolLogName(v), v.Name, v.Offset, v.Length);
                    }
                    else if (ntfs)
                    {
                        Region r = new Region();
                        r.Name = VolName(v); r.Label = VolLabel(v); r.LogName = VolLogName(v); r.VolName = v.Name;
                        r.Start = v.Offset; r.Length = v.Length;
                        VolumeInfo vol = v;
                        snap = s.Guard(r, plan, log, delegate(Region x)
                        {
                            if (!useVss) throw new InvalidOperationException("snapshots are off");     // T31: never reached (no fallback without snapshots)
                            log(L.F("log.vss", VolLabel(vol)));
                            x.Shadow = ShadowCopy.Create(vol.Name);
                            x.Dev = RawDevice.OpenRead(x.Shadow.DevicePath);
                            // Lets reads reach the sectors after the last cluster (the NTFS backup boot sector).
                            Native.Ioctl(x.Dev.Handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO);
                            x.Start = vol.Offset;
                            x.Length = Math.Min(vol.Length, x.Dev.Length);
                            if (smart)
                            {
                                x.Bitmap = GetBitmap(x.Dev, out x.ClusterSize, out x.ClusterCount);
                                if (x.Bitmap != null)
                                {
                                    long used = 0;
                                    for (long c = 0; c < x.ClusterCount; c++)
                                        if ((x.Bitmap[c >> 3] & (1 << (int)(c & 7))) != 0) used++;
                                    log(L.F("log.used", VolLabel(vol), Fmt.Size(used * x.ClusterSize), Fmt.Size(x.Length)));
                                }
                            }
                        });
                    }
                    meta.Append("volume=").Append(v.Letters).Append('|').Append(v.FileSystem).Append('|').Append(v.Label.Replace('|', ' ').Replace('\n', ' '))
                        .Append('|').Append(v.Offset).Append('|').Append(v.Length).Append('|').Append(snap ? "vss" : "raw").Append('\n');
                }
                s.regions.Sort(delegate(Region a, Region b) { return a.Start.CompareTo(b.Start); });
                s.Metadata = meta.ToString();
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        static string VolLabel(VolumeInfo v)
        {
            return v.Letters.Length > 0 ? v.Letters : (v.Label.Length > 0 ? v.Label : Fmt.Size(v.Length));
        }

        /// <summary>T26: a volume in the messages of rescue mode and in the map file: its letter, else its offset on the disk (never its label).</summary>
        static string VolName(VolumeInfo v)
        {
            return v.Letters.Length > 0 ? v.Letters : L.F("vol.at", Fmt.Size(v.Offset));
        }

        /// <summary>T26: a volume in the diagnostic log: its letter, else its offset on the disk in bytes.</summary>
        internal static string VolLogName(VolumeInfo v)
        {
            return v.Letters.Length > 0 ? v.Letters : "at disk offset " + v.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// T26: one NTFS volume of the source when the job opens it. With a plan that avoids snapshots the volume is locked first
        /// (rule D); a volume that cannot be locked gets a snapshot when the plan falls back to one (bad health), otherwise it is
        /// read live with a warning and the result may be inconsistent (resume). Without such a plan: a snapshot, as in 2.3.3.
        /// A snapshot that cannot be made: the 2.3.3 warning, and the volume is read live in full (no region); on a disk in bad
        /// health the result may be inconsistent. snapshot: makes the snapshot of the region (throws on failure). Returns whether
        /// the volume is read from a snapshot.
        /// </summary>
        bool Guard(Region r, SnapshotPlan plan, Action<string> log, Action<Region> snapshot)
        {
            this.plan = plan;
            VolRead vr = new VolRead();
            vr.Name = r.Name; vr.LogName = r.LogName; vr.Start = r.Start; vr.Length = r.Length; vr.R = r;
            volReads.Add(vr);
            bool avoid = plan != null && plan.Avoid;
            bool tryLock = avoid;
            if (avoid && plan.Keeps(r.VolName))
            {
                // T29: the image of this backup is written to this volume; a lock would make that fail. A snapshot instead.
                tryLock = false;
                log(L.F("log.vss.targetsnap", r.Name));
                DiagLog.Info("volume " + r.LogName + " - holds the image of this backup: not locked (the image could not be written), a snapshot is made of it instead");
            }
            if (tryLock)
            {
                VolumeLock l = VolumeLock.Take(r.VolName, r.LogName, testVolumePath);
                if (l.Locked) { AdoptLock(r, l, log); regions.Add(r); return false; }
                if (!plan.Fallback)
                {
                    OpenWarn(log, L.F("warn.vss.nolock", r.Name));
                    DiagLog.Warn("volume " + r.LogName + " - not locked; it is read while Windows may be writing to it");
                    LiveBitmap(r, l);
                    l.Dispose();
                    unguarded.Add(r.LogName);
                    vr.Unguarded = true;
                    regions.Add(r);
                    return false;
                }
                l.Dispose();
                log(L.F("log.vss.nolocksnap", r.Name));
                DiagLog.Warn("volume " + r.LogName + " - not locked (in use): a snapshot is made of it instead, as on a healthy disk");
            }
            try
            {
                snapshot(r);
                r.WasSnapshot = true;
                regions.Add(r);
                return true;
            }
            catch (Exception ex)
            {
                if (r.Dev != null) { r.Dev.Dispose(); r.Dev = null; }
                if (r.Shadow != null) { r.Shadow.Dispose(); r.Shadow = null; }
                r.Bitmap = null;
                OpenWarn(log, L.F("log.vssfail", r.Label, ex.Message));
                vr.Unguarded = true;
                if (avoid)
                {
                    unguarded.Add(r.LogName);
                    DiagLog.Warn("volume " + r.LogName + " - neither locked nor in a snapshot: it is read live in full; the copy of this volume may be inconsistent");
                }
                else unguardedPlain.Add(r.LogName);
                return false;
            }
        }

        string DetectStyle()
        {
            try
            {
                int n = Math.Max(SectorSize * 2, 4096);
                byte[] b = new byte[n];
                disk.ReadAt(0, b, 0, n);
                if (Encoding.ASCII.GetString(b, SectorSize, 8) == "EFI PART") return "GPT";
                if (b[510] == 0x55 && b[511] == 0xAA) return "MBR";
            }
            catch (Exception) { }
            return "RAW";
        }

        internal static byte[] GetBitmap(RawDevice dev, out long clusterSize, out long clusterCount)
        {
            return GetBitmap(dev.Handle, out clusterSize, out clusterCount);
        }

        /// <summary>The allocation bitmap of the volume behind this handle (a snapshot device, or a live volume - T23: a locked one).</summary>
        internal static byte[] GetBitmap(SafeFileHandle handle, out long clusterSize, out long clusterCount)
        {
            clusterSize = 0; clusterCount = 0;
            if (handle == null || handle.IsInvalid || handle.IsClosed) return null;
            byte[] nt = new byte[128];
            if (!Native.IoctlOut(handle, Native.FSCTL_GET_NTFS_VOLUME_DATA, nt)) return null;
            long total = BitConverter.ToInt64(nt, 16);
            clusterSize = BitConverter.ToInt32(nt, 44);
            if (total <= 0 || clusterSize < 512) return null;
            long size = 16 + (total + 7) / 8 + 8;
            if (size > int.MaxValue) return null;
            IntPtr mem = Marshal.AllocHGlobal((IntPtr)size);
            try
            {
                long start = 0;
                int ret;
                bool ok = Native.DeviceIoControl(handle, Native.FSCTL_GET_VOLUME_BITMAP, (byte*)&start, 8, (byte*)mem, (int)size, out ret, IntPtr.Zero);
                if (!ok && Marshal.GetLastWin32Error() != Native.ERROR_MORE_DATA) return null;
                long* head = (long*)mem;
                if (head[0] != 0) return null;
                clusterCount = Math.Min(total, head[1]);
                long avail = ((long)ret - 16) * 8;
                if (clusterCount > avail) clusterCount = avail;
                if (clusterCount <= 0) return null;
                byte[] bm = new byte[(clusterCount + 7) / 8];
                Marshal.Copy(new IntPtr((byte*)mem + 16), bm, 0, bm.Length);
                return bm;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        /// <summary>
        /// Fills buf with len bytes from the given disk offset. Returns false (and reads nothing) when the whole range is free space.
        /// Bad sectors become zeros; a source that cannot be read at all (a file, or a disk that is gone) throws DiskIOException.
        /// </summary>
        public bool ReadChunk(long offset, byte[] buf, int len)
        {
            return ReadSpan(offset, buf, 0, len);
        }

        /// <summary>
        /// ReadChunk into buf at bufOffset. With StopAtMedia a media error throws MediaErrorException (buf is then undefined)
        /// instead of becoming zeros; nothing is counted as unreadable then.
        /// </summary>
        public bool ReadSpan(long offset, byte[] buf, int bufOffset, int len)
        {
            try { return Read(offset, buf, bufOffset, len); }
            catch (Win32Exception ex) { throw DiskIOException.Make(false, Title, offset, ex); }
            catch (EndOfStreamException ex)
            {
                // The source gave nothing more: a source-side error, not a failure to write the image.
                throw new SourceEndedException(L.F("err.srcend", Title, Fmt.Size(offset), Fmt.Size(Length)), ex);
            }
        }

        /// <summary>A read of the disk itself: zero-filling as before, or, with StopAtMedia (T22), a MediaErrorException.</summary>
        void DiskRead(long pos, byte[] buf, int bo, int n)
        {
            Touch(pos, n);          // T29: every read of the disk itself (with or without regions, locked or live)
            if (StopAtMedia) disk.ReadAtStrict(pos, buf, bo, n);
            else disk.ReadAtTolerant(pos, buf, bo, n);
        }

        /// <summary>A clone goes back to read from this offset again: unreadable areas counted from there on are counted again.</summary>
        public void Rewind(long offset)
        {
            if (disk != null) disk.ForgetBadFrom(offset);
            // The same for the pieces read from the disk instead of the snapshot: whatever lies at or after the offset is taken out of
            // the counters now, and the re-read counts it again, so every byte is counted once.
            foreach (Region r in regions)
            {
                for (int i = r.Fallbacks.Count - 1; i >= 0; i--)
                {
                    long[] f = r.Fallbacks[i];
                    long end = f[0] + f[1];
                    if (end <= offset) continue;
                    long drop = end - Math.Max(f[0], offset);
                    if (f[2] == 1) r.TailBytes -= drop; else r.LiveBytes -= drop;
                    if (f[0] >= offset) r.Fallbacks.RemoveAt(i); else f[1] -= drop;
                }
            }
        }

        bool Read(long offset, byte[] buf, int bufOffset, int len)
        {
            long pos = offset, end = offset + len;
            bool any = false;
            // T30: whatever this read decides about a watched extent counts, also "free, nothing to read" (the copy then keeps
            // an earlier run's view of that area). Watched extents only: the volume counters stay real reads.
            TouchWatched(offset, len);
            // First pass decides whether anything has to be read at all.
            if (regions.Count > 0 && IsAllFree(offset, len)) return false;
            while (pos < end)
            {
                Region r = null;
                long next = end;
                foreach (Region x in regions)
                {
                    if (pos >= x.Start && pos < x.Start + x.Length) { r = x; break; }
                    if (x.Start > pos && x.Start < next) next = x.Start;
                }
                int bo = bufOffset + (int)(pos - offset);
                if (r == null)
                {
                    DiskRead(pos, buf, bo, (int)(next - pos));
                    pos = next; any = true;
                    continue;
                }
                long stop = Math.Min(end, r.Start + r.Length);
                if (r.Bitmap == null)
                {
                    ReadRegion(r, pos - r.Start, buf, bo, (int)(stop - pos));
                    pos = stop; any = true;
                    continue;
                }
                while (pos < stop)
                {
                    bool used;
                    long run = Run(r, pos - r.Start, stop - pos, out used);
                    bo = bufOffset + (int)(pos - offset);
                    if (used) { ReadRegion(r, pos - r.Start, buf, bo, (int)run); any = true; }
                    else Array.Clear(buf, bo, (int)run);
                    pos += run;
                }
            }
            return any;
        }

        /// <summary>
        /// Reads from the snapshot. A piece the snapshot refuses because of damaged sectors (or the very end of the volume) is taken
        /// from the disk itself and counted. Any other refusal is first checked against the snapshot: if Windows has deleted it,
        /// the copy is stopped, because from then on it would mix data of two moments in time while the free/used map still
        /// comes from the snapshot. If the snapshot is still there, the piece is taken from the disk and becomes a warning.
        /// </summary>
        void ReadRegion(Region r, long volOff, byte[] buf, int bo, int count)
        {
            if (r.Dev == null)
            {
                // No snapshot: a volume that never had one (T22 test bitmap, a locked volume) or whose snapshot the program removed (T23).
                DiskRead(r.Start + volOff, buf, bo, count);
                if (r.WasSnapshot) r.DirectBytes += count;
                return;
            }
            Exception first;
            try { SnapRead(r, volOff, buf, bo, count); r.SnapBytes += count; return; }
            catch (Win32Exception ex) { first = ex; }
            catch (EndOfStreamException ex) { first = ex; }
            Decide(r, first, volOff + count);
            const int Piece = 65536;
            for (int o = 0; o < count; o += Piece)
            {
                int n = Math.Min(Piece, count - o);
                Exception err;
                try { SnapRead(r, volOff + o, buf, bo + o, n); r.SnapBytes += n; continue; }
                catch (Win32Exception ex) { err = ex; }
                catch (EndOfStreamException ex) { err = ex; }
                SnapshotError kind = Decide(r, err, volOff + o + n);
                // T22: with StopAtMedia a media error of the disk itself is thrown here; the piece is then not counted as read live.
                DiskRead(r.Start + volOff + o, buf, bo + o, n);
                if (kind == SnapshotError.Tail) r.TailBytes += n; else r.LiveBytes += n;
                r.Fallbacks.Add(new long[] { r.Start + volOff + o, n, kind == SnapshotError.Tail ? 1 : 0 });
            }
        }

        void SnapRead(Region r, long volOff, byte[] buf, int bo, int n)
        {
            Touch(r.Start + volOff, n);     // T29: every read of a snapshot, at its offset on the disk
#if VERIFYTEST
            long at = SnapshotTestHooks.FailAt - r.Start;
            if (SnapshotTestHooks.FailAt >= 0 && at >= volOff && at < volOff + n)
            {
                if (SnapshotTestHooks.FailCode == 0) throw new EndOfStreamException();
                throw new RawIOException(SnapshotTestHooks.FailCode, r.Start + volOff);
            }
#endif
            r.Dev.ReadAt(volOff, buf, bo, n);
        }

        /// <summary>What a failed snapshot read means. Tail and Medium may fall back to the disk; Other only while the snapshot still exists; Lost never.</summary>
        internal enum SnapshotError { Tail, Medium, Other, Lost }

        /// <summary>
        /// Sorts a failed snapshot read. reachesEnd: the read went up to the end of the volume. No side effects, so a test can call it.
        /// </summary>
        internal static SnapshotError Classify(Exception ex, bool reachesEnd)
        {
            if (ex is EndOfStreamException) return reachesEnd ? SnapshotError.Tail : SnapshotError.Other;
            Win32Exception w = ex as Win32Exception;
            if (w == null) return SnapshotError.Other;
            // The shared table (DeviceErrors.Classify): a media error is a damaged place of the disk, the same under the snapshot and
            // on the disk. 31 / 121 / 995 are Unknown there, so Other: read from the disk only while the snapshot still exists.
            IoClass k = DeviceErrors.Classify(w.NativeErrorCode);
            if (k == IoClass.Gone) return SnapshotError.Lost;
            if (k == IoClass.Media) return SnapshotError.Medium;
            return SnapshotError.Other;
        }

        /// <summary>Classifies the error and throws SnapshotLostException when the copy cannot go on.</summary>
        SnapshotError Decide(Region r, Exception ex, long readEnd)
        {
            SnapshotError kind = Classify(ex, readEnd >= r.Length);
            if (kind == SnapshotError.Other && SnapshotAlive(r)) return kind;
            if (kind != SnapshotError.Lost && kind != SnapshotError.Other) return kind;
            DiagLog.Error("SnapshotLost: the snapshot of volume " + r.LogName + " is gone (error kind " + kind + ": " + ex.GetType().Name + ": " + ex.Message + ")");
            throw new SnapshotLostException(L.F("err.snapgone", r.Label), ex);
        }

        static bool SnapshotAlive(Region r)
        {
            DateTime now = DateTime.UtcNow;
            if (now < r.AliveUntil) return true;
            bool alive;
#if VERIFYTEST
            if (r.Shadow == null) alive = !SnapshotTestHooks.Gone;
            else
#endif
            alive = r.Shadow != null && r.Shadow.Exists();
            // A WMI query per failed piece would slow a long run of failures down; a confirmation holds for two seconds.
            if (alive) r.AliveUntil = now.AddSeconds(2);
            return alive;
        }

        /// <summary>Logs, once per volume, how much was read from the disk itself instead of the snapshot. Call after a successful copy.</summary>
        public void ReportFallbacks(JobContext ctx)
        {
            foreach (Region r in regions)
            {
                if (r.TailBytes > 0) ctx.Log(L.F("log.snaptail", r.Label, Fmt.Size(r.TailBytes)));
                if (r.LiveBytes > 0) ctx.Warn(L.F("warn.snaplive", r.Label, Fmt.Size(r.LiveBytes)));
            }
        }

        // ---- T22: what the rescue copy asks of the source ----

        /// <summary>
        /// The parts of [from, to) that may hold data per the allocation bitmaps: { start, end }, merged and ascending. Everything
        /// outside a volume with a bitmap counts as in use. Bitmap queries only, no disk reads.
        /// </summary>
        public List<long[]> UsedRuns(long from, long to)
        {
            List<long[]> res = new List<long[]>();
            long pos = from;
            while (pos < to)
            {
                Region r = null;
                long next = to;
                foreach (Region x in regions)
                {
                    if (pos >= x.Start && pos < x.Start + x.Length) { r = x; break; }
                    if (x.Start > pos && x.Start < next) next = x.Start;
                }
                long b;
                bool used = true;
                if (r == null) b = next;
                else if (r.Bitmap == null) b = Math.Min(to, r.Start + r.Length);
                else b = pos + Run(r, pos - r.Start, Math.Min(to, r.Start + r.Length) - pos, out used);
                if (used)
                {
                    if (res.Count > 0 && res[res.Count - 1][1] == pos) res[res.Count - 1][1] = b;
                    else res.Add(new long[] { pos, b });
                }
                pos = b;
            }
            return res;
        }

        /// <summary>The volume holding a disk offset, for the list of lost areas: letter (or label) and file system; "" outside volumes.</summary>
        public string Where(long offset)
        {
            foreach (VolumeInfo v in vols)
                if (offset >= v.Offset && offset < v.Offset + v.Length) return VolName(v) + (v.FileSystem.Length > 0 ? " " + v.FileSystem : "");     // T26: never the label
            return "";
        }

        /// <summary>The volumes of the source disk as it was opened (none for a file).</summary>
        public List<VolumeInfo> Volumes { get { return new List<VolumeInfo>(vols); } }

        /// <summary>T-S01: whole sectors of the disk itself (never a snapshot): the partition table and the first sector of a partition.</summary>
        public byte[] ReadRaw(long offset, int count)
        {
            byte[] b = new byte[count];
            disk.ReadAt(offset, b, 0, count);
            return b;
        }

        /// <summary>T-S01: the volume that starts here is read from a snapshot or under a lock (a file source: always).</summary>
        public bool Guarded(long start)
        {
            if (DiskNumber < 0) return true;
            foreach (Region r in regions)
                if (r.Start == start && (r.Dev != null || r.Lock != null)) return true;
            return false;
        }

        /// <summary>
        /// A stopped rescue copy: deletes the snapshots now (nothing is read any more), so the change markers saved with the map
        /// are taken after the snapshots stopped writing to the volumes. Never throws.
        /// </summary>
        public void ReleaseSnapshots()
        {
            foreach (Region r in regions)
            {
                try { if (r.Dev != null) r.Dev.Dispose(); } catch (Exception) { }
                try { if (r.Shadow != null) r.Shadow.Dispose(); } catch (Exception) { }
                r.Dev = null; r.Shadow = null;
            }
            regions.Clear();
        }

        // ---- T23: snapshots and locks of a failing source (the rules are in the comment block at the top of Rescue.cs) ----

        /// <summary>Some volume of this source was read from a snapshot (also after the program removed it).</summary>
        public bool UsedSnapshots
        {
            get
            {
                foreach (Region r in regions) if (r.WasSnapshot) return true;
                return false;
            }
        }

        /// <summary>
        /// Rule B (T26: refined): rescue mode starts. Each volume read from a snapshot is locked first, while its snapshot still
        /// exists; once the lock holds, the program deletes the snapshot (it would keep writing to the failing disk), the lock stays
        /// until the source is disposed, and the cluster bitmap is read again from the live volume. A volume that cannot be locked
        /// (in use, the system volume) keeps its snapshot and is still read from it, as in 2.3.3 (consistent; a media error under
        /// it goes through the snapshot-to-disk fallback); one log line says so. This order never leaves a volume with neither.
        /// Returns whether any snapshot was removed; the caller then sends the areas that the old bitmaps called free back through
        /// the map (RescueRun.Requeue). Never throws.
        /// </summary>
        public bool LeaveSnapshots(JobContext ctx)
        {
            bool any = false;
            foreach (Region r in regions)
            {
                if (!r.WasSnapshot || r.Dev == null) continue;
                if (plan != null && plan.Keeps(r.VolName))
                {
                    // T29: the image of this backup is written to this volume: never locked, its snapshot stays.
                    ctx.Log(L.F("log.vss.kept.target", r.Name));
                    DiagLog.Info("rescue: volume " + r.LogName + " holds the image of this backup: not locked, its snapshot is kept and the volume is still read from it (" + r.SnapBytes + " bytes so far)");
                    continue;
                }
                VolumeLock l = VolumeLock.Take(r.VolName, r.LogName, testVolumePath);
                if (!l.Locked)
                {
                    l.Dispose();
                    ctx.Log(L.F("log.vss.kept", r.Name));
                    DiagLog.Warn("rescue: volume " + r.LogName + " cannot be locked (in use): its snapshot is kept and the volume is still read from it (" + r.SnapBytes +
                                 " bytes so far); the snapshot keeps writing to the disk");
                    continue;
                }
                any = true;
                DiagLog.Info("rescue: the program removes the snapshot of volume " + r.LogName + " itself, now that the volume is locked (" + r.SnapBytes + " bytes were read from it); the volume is read directly from now on");
                try { r.Dev.Dispose(); } catch (Exception) { }
                ShadowCopy sh = r.Shadow;
                r.Dev = null; r.Shadow = null;
                try { if (sh != null) sh.Dispose(); } catch (Exception) { }
                ctx.Log(L.F("log.vss.dropped", r.Name));
                AdoptLock(r, l, ctx.Log);
            }
            LockLiveVolumes(ctx);
            return any;
        }

        /// <summary>
        /// T31: rescue mode starts in a clone with snapshots off. Its NTFS volumes, read live until now as in 2.3.3, are locked (a
        /// lock writes nothing to the disk; no snapshot is made). A volume nothing was read of yet is guarded from here on; one
        /// that was partly read live already, or that cannot be locked, stays unguarded (rule F: may be inconsistent, in the map).
        /// No bitmap is read: with snapshots off every volume is read in full, as before. Never throws.
        /// </summary>
        void LockLiveVolumes(JobContext ctx)
        {
            if (liveVols.Count == 0) return;
            DiagLog.Info("rescue: snapshots are off (--no-vss), but the NTFS volumes of the source are locked now all the same (a lock writes nothing to the disk; " +
                         "a volume read while Windows writes to it makes the copy inconsistent)");
            foreach (VolRead v in liveVols)
            {
                if (v.Locked) continue;
                VolumeLock l;
                try { l = VolumeLock.Take(v.VolName, v.LogName, testVolumePath); }
                catch (Exception ex) { DiagLog.Warn("rescue: volume " + v.LogName + " - lock failed: " + ex.Message); l = null; }
                if (l == null || !l.Locked)
                {
                    if (l != null) l.Dispose();
                    ctx.Warn(L.F("warn.vss.nolock", v.Name));
                    DiagLog.Warn("rescue: volume " + v.LogName + " - not locked; it is read while Windows may be writing to it");
                    continue;
                }
                locks.Add(l); v.Locked = true;
                ctx.Log(L.F("log.vss.locked", v.Name));
                long before = Interlocked.Read(ref v.Bytes);
                if (before == 0)
                {
                    v.Unguarded = false;
                    DiagLog.Info("rescue: volume " + v.LogName + " - locked until the job ends; nothing of it was read before");
                }
                else
                {
                    ctx.Warn(L.F("warn.vss.novss.before", v.Name));
                    DiagLog.Warn("rescue: volume " + v.LogName + " - locked until the job ends, but " + before.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                                 " bytes of it were read live before; the copy of this volume may be inconsistent");
                }
            }
        }

        /// <summary>A lock that was taken (rule B and D) is kept until the source is disposed; the bitmap is read again from the locked live volume.</summary>
        void AdoptLock(Region r, VolumeLock l, Action<string> info)
        {
            locks.Add(l); r.Lock = l;
            info(L.F("log.vss.locked", r.Name));
            DiagLog.Info("volume " + r.LogName + " - locked until the job ends (other programs cannot use it)");
            LiveBitmap(r, l);
        }

        /// <summary>The cluster bitmap of the region, read again from the live volume (through the lock handle when there is one).</summary>
        void LiveBitmap(Region r, VolumeLock l)
        {
            if (!smartBitmaps) return;
            long cs = 0, cc = 0;
            byte[] bm;
#if VERIFYTEST
            if (testVolumePath != null) bm = VssTestHooks.Bitmap("DDUP_TEST_VSS_NEWFREE", r.Length, out cs, out cc);
            else
#endif
            bm = GetBitmap(l.Handle, out cs, out cc);
            r.Bitmap = bm;
            if (bm != null) { r.ClusterSize = cs; r.ClusterCount = cc; }
            DiagLog.Info("volume " + r.LogName + " - cluster bitmap read from the live volume: " + (bm != null ? cc + " clusters of " + cs + " bytes" : "not available, the volume is read in full"));
        }

        /// <summary>Rule C: the volumes read partly from a snapshot and partly directly (names, once each).</summary>
        public List<string> MixedVolumes()
        {
            List<string> res = new List<string>();
            foreach (Region r in regions)
                if (r.WasSnapshot && r.SnapBytes > 0 && r.DirectBytes > 0 && !res.Contains(r.Name)) res.Add(r.Name);
            return res;
        }

        SafeFileHandle HeldHandle(string volumeName)
        {
            foreach (VolumeLock l in locks)
                if (l.Locked && l.Handle != null && string.Equals(l.VolumeName, volumeName, StringComparison.OrdinalIgnoreCase)) return l.Handle;
            return null;
        }

        /// <summary>Change markers of the source's NTFS volumes now (SourceMarkers); read-only queries (through the lock handle of a locked volume).</summary>
        public string ChangeMarkers()
        {
#if VERIFYTEST
            string t = SourceMarkers.TestMarker();
            if (t != null && DiskNumber < 0) return t;
#endif
            return SourceMarkers.Query(vols, HeldHandle);
        }

        bool IsAllFree(long offset, int len)
        {
            foreach (Region r in regions)
            {
                if (offset < r.Start || offset + len > r.Start + r.Length) continue;
                if (r.Bitmap == null) return false;
                bool used;
                long run = Run(r, offset - r.Start, len, out used);
                return !used && run == len;
            }
            return false;
        }

        /// <summary>Length of the run starting at volOff that has one allocation state, at most max bytes.</summary>
        static long Run(Region r, long volOff, long max, out bool used)
        {
            long c = volOff / r.ClusterSize;
            if (c >= r.ClusterCount) { used = true; return max; }
            used = (r.Bitmap[c >> 3] & (1 << (int)(c & 7))) != 0;
            long e = c + 1;
            long lastNeeded = (volOff + max - 1) / r.ClusterSize;
            while (e <= lastNeeded && e < r.ClusterCount && ((r.Bitmap[e >> 3] & (1 << (int)(e & 7))) != 0) == used) e++;
            return Math.Min(max, e * r.ClusterSize - volOff);
        }

        public void Dispose()
        {
            foreach (Region r in regions)
            {
                if (r.Dev != null) r.Dev.Dispose();
                if (r.Shadow != null) r.Shadow.Dispose();
            }
            regions.Clear();
            if (disk != null) { disk.Dispose(); disk = null; }
            // T23: the locks go last, on every way a job ends.
            foreach (VolumeLock l in locks) { try { l.Dispose(); } catch (Exception) { } }
            locks.Clear();
        }
    }

    /// <summary>
    /// What has to change in the partition table when a disk is written to a larger one:
    /// the backup GPT moves to the new end of the disk and, when asked, the main data partition grows into the new space.
    /// On GPT disks the partitions that follow it (usually the small recovery partition) are moved to the end of the disk.
    /// </summary>
    internal sealed class PartitionPlan
    {
        public byte[] FinalFirst, TempFirst;        // the first chunk with the final table, and with temporary identifiers
        public byte[] FinalBackup, TempBackup;      // backup GPT (entries + header); null on MBR disks
        public long BackupOffset;
        public int TableLength;                     // bytes at the start of the disk that hold the partition table
        public long GrowOffset = -1, GrowLength;    // partition to extend, in bytes
        public List<long[]> Moves = new List<long[]>();     // { start, end, delta } in bytes of the source layout
        public long DropFrom = -1;                  // source bytes from here on are not written, except those inside a move
        public bool NothingToGrow;

        /// <summary>
        /// One step of writing source bytes from offset (below stop): returns where the step ends; delta: the shift of the step,
        /// drop: the step is not written. Each step ends at the drop point and at every boundary of a move, so a step lies wholly
        /// inside one move or outside all of them, whatever the order of the moves; a move overrides the drop.
        /// </summary>
        public long Step(long offset, long stop, out long delta, out bool drop)
        {
            delta = 0; drop = false;
            if (DropFrom >= 0)
            {
                if (offset >= DropFrom) drop = true;
                else if (stop > DropFrom) stop = DropFrom;
            }
            foreach (long[] m in Moves)
            {
                if (offset >= m[0] && offset < m[1]) { delta = m[2]; drop = false; if (stop > m[1]) stop = m[1]; break; }
                if (m[0] > offset && m[0] < stop) stop = m[0];
            }
            return stop;
        }

        static readonly byte[] BasicData = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").ToByteArray();
        static readonly uint[] CrcTable = MakeCrcTable();

        static uint[] MakeCrcTable()
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        static uint Crc32(byte[] b, int off, int len)
        {
            uint c = 0xFFFFFFFF;
            for (int i = 0; i < len; i++) c = CrcTable[(c ^ b[off + i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFF;
        }

        static void Put(byte[] b, int off, long v) { Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 8); }
        static void Put32(byte[] b, int off, uint v) { Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 4); }

        public static PartitionPlan Build(byte[] first, int len, int sector, long sourceSize, long targetSize, bool grow)
        {
            if (targetSize <= sourceSize || len < sector * 3 || first[510] != 0x55 || first[511] != 0xAA) return null;
            bool gpt = false;
            for (int i = 0; i < 4; i++) if (first[446 + i * 16 + 4] == 0xEE) gpt = true;
            if (gpt && System.Text.Encoding.ASCII.GetString(first, sector, 8) == "EFI PART")
                return Gpt(first, len, sector, targetSize, grow);
            return gpt || !grow ? null : Mbr(first, len, sector, targetSize);
        }

        sealed class Part { public int Index; public long First, Last; public bool Data; }

        static PartitionPlan Gpt(byte[] first, int len, int S, long targetSize, bool grow)
        {
            int h = S;
            int headerSize = BitConverter.ToInt32(first, h + 12);
            long entLba = BitConverter.ToInt64(first, h + 72);
            int count = BitConverter.ToInt32(first, h + 80), size = BitConverter.ToInt32(first, h + 84);
            if (headerSize < 92 || headerSize > S || size < 128 || size > 1024 || count <= 0 || count > 1024 || entLba < 2) return null;
            long entOff = entLba * S;
            int entBytes = count * size;
            if (entOff + entBytes > len) return null;
            long T = targetSize / S;
            int entSectors = (entBytes + S - 1) / S;
            long newLastUsable = T - 2 - entSectors;
            long oldLastUsable = BitConverter.ToInt64(first, h + 48);
            long align = Math.Max(1, (1 << 20) / S);

            byte[] ent = new byte[entBytes];
            Buffer.BlockCopy(first, (int)entOff, ent, 0, entBytes);
            List<Part> parts = new List<Part>();
            for (int i = 0; i < count; i++)
            {
                int o = i * size;
                bool used = false, data = true;
                for (int k = 0; k < 16; k++) { if (ent[o + k] != 0) used = true; if (ent[o + k] != BasicData[k]) data = false; }
                if (!used) continue;
                Part p = new Part();
                p.Index = i; p.Data = data;
                p.First = BitConverter.ToInt64(ent, o + 32); p.Last = BitConverter.ToInt64(ent, o + 40);
                if (p.First < 1 || p.Last < p.First || p.Last > oldLastUsable) return null;
                parts.Add(p);
            }
            parts.Sort(delegate(Part a, Part b) { return a.First.CompareTo(b.First); });

            PartitionPlan plan = new PartitionPlan();
            if (grow)
            {
                Part target = null;
                long maxLast = 0;
                foreach (Part p in parts) { if (p.Data) target = p; if (p.Last > maxLast) maxLast = p.Last; }
                long delta = target == null ? 0 : (newLastUsable - maxLast) / align * align;
                if (delta > 0)
                {
                    foreach (Part p in parts)
                    {
                        if (p.First <= target.First) continue;
                        plan.Moves.Add(new long[] { p.First * S, (p.Last + 1) * S, delta * S });
                        Put(ent, p.Index * size + 32, p.First + delta);
                        Put(ent, p.Index * size + 40, p.Last + delta);
                    }
                    Put(ent, target.Index * size + 40, target.Last + delta);
                    plan.GrowOffset = target.First * S;
                    plan.GrowLength = (target.Last + delta - target.First + 1) * S;
                    // Everything after the old end of the grown partition is either a moved partition or unallocated space
                    // (gaps, the old backup GPT). Written unshifted, the unallocated bytes would land in the new space or,
                    // when the shift is small, on top of a moved partition; so only the moves are written there.
                    plan.DropFrom = (target.Last + 1) * S;
                }
                else plan.NothingToGrow = true;
            }

            byte[] guid = new byte[16];
            Buffer.BlockCopy(first, h + 56, guid, 0, 16);
            plan.BackupOffset = (T - 1 - entSectors) * S;
            plan.TableLength = (int)((entOff + entBytes + S - 1) / S * S);
            plan.FinalFirst = MakeGpt(first, len, S, ent, guid, T, entSectors, newLastUsable, headerSize, out plan.FinalBackup);
            if (plan.GrowOffset >= 0)
            {
                // Temporary identifiers keep Windows from taking the disk offline as a duplicate of the source
                // while the file system is being extended. The real ones are written back at the end.
                byte[] tmp = (byte[])ent.Clone();
                foreach (Part p in parts) Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, tmp, p.Index * size + 16, 16);
                plan.TempFirst = MakeGpt(first, len, S, tmp, Guid.NewGuid().ToByteArray(), T, entSectors, newLastUsable, headerSize, out plan.TempBackup);
            }
            return plan;
        }

        internal static byte[] MakeGpt(byte[] first, int len, int S, byte[] ent, byte[] diskGuid, long T, int entSectors, long lastUsable, int headerSize, out byte[] backup)
        {
            byte[] f = new byte[len];
            Buffer.BlockCopy(first, 0, f, 0, len);
            int h = S;
            long entLba = BitConverter.ToInt64(f, h + 72);
            Buffer.BlockCopy(ent, 0, f, (int)(entLba * S), ent.Length);
            for (int i = 0; i < 4; i++)
                if (f[446 + i * 16 + 4] == 0xEE) Put32(f, 446 + i * 16 + 12, (uint)Math.Min(T - 1, 0xFFFFFFFFL));

            Put(f, h + 24, 1); Put(f, h + 32, T - 1); Put(f, h + 48, lastUsable);
            Buffer.BlockCopy(diskGuid, 0, f, h + 56, 16);
            Put32(f, h + 88, Crc32(ent, 0, ent.Length));
            Put32(f, h + 16, 0);
            Put32(f, h + 16, Crc32(f, h, headerSize));

            backup = new byte[(entSectors + 1) * S];
            Buffer.BlockCopy(ent, 0, backup, 0, ent.Length);
            int b = entSectors * S;
            Buffer.BlockCopy(f, h, backup, b, S);
            Put(backup, b + 24, T - 1); Put(backup, b + 32, 1); Put(backup, b + 72, T - 1 - entSectors);
            Put32(backup, b + 16, 0);
            Put32(backup, b + 16, Crc32(backup, b, headerSize));
            return f;
        }

        static PartitionPlan Mbr(byte[] first, int len, int S, long targetSize)
        {
            PartitionPlan plan = new PartitionPlan();
            int last = -1;
            uint lastStart = 0;
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                byte type = first[o + 4];
                if (type == 0) continue;
                if (type == 0x05 || type == 0x0F || type == 0x85) { plan.NothingToGrow = true; return plan; }
                uint start = BitConverter.ToUInt32(first, o + 8);
                if (last < 0 || start > lastStart) { last = i; lastStart = start; }
            }
            long align = Math.Max(1, (1 << 20) / S);
            long T = Math.Min(targetSize / S, 0xFFFFFFFFL);
            if (last < 0 || first[446 + last * 16 + 4] != 0x07) { plan.NothingToGrow = true; return plan; }
            int e = 446 + last * 16;
            long newCount = (T - lastStart) / align * align;
            if (newCount <= BitConverter.ToUInt32(first, e + 12)) { plan.NothingToGrow = true; return plan; }

            plan.FinalFirst = new byte[len];
            Buffer.BlockCopy(first, 0, plan.FinalFirst, 0, len);
            Put32(plan.FinalFirst, e + 12, (uint)newCount);
            plan.TempFirst = (byte[])plan.FinalFirst.Clone();
            Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, plan.TempFirst, 0x1B8, 4);
            plan.TableLength = S;
            plan.GrowOffset = (long)lastStart * S;
            plan.GrowLength = newCount * S;
            return plan;
        }
    }

    /// <summary>A disk (or a raw file) as a write target. Disks are dismounted and their partition table is written last.</summary>
    internal sealed unsafe class DiskTarget : IDisposable
    {
        const uint FSCTL_EXTEND_VOLUME = 0x000900F0;

        RawDevice dev;
        readonly List<SafeFileHandle> locks = new List<SafeFileHandle>();
        bool deferFirst, grow;
        byte[] first;
        int firstLen;
        int headLen;                // bytes of the first chunk that Complete writes (all of it unless verifying)
        int headCheck;              // bytes at the start of the disk read back after the table is live
        WriteCheck check;           // null unless the write is verified
        byte[] zeros;
        long sourceSize;
        int diskNumber = -1;
        Action<string> log;
        PartitionPlan plan;
        public long Length;
        string title = "", path, serial = "";      // serial: to recognise the disk after it reconnects
        long written;                               // bytes passed to Write
        // Per Write call, oldest first: { source offset, written before it, WriteCheck mark (3 values) }. Covers the last RewindBytes.
        readonly List<long[]> marks = new List<long[]>();

        public const int MaxReconnects = 3;
        const long RewindBytes = 256L << 20;        // written again after a reconnect: the drive may have lost its write cache

        // T22: rescue mode.
        DiskIdentity expectedId;    // the disk the user chose (disks only), checked again when it comes back in rescue mode
        bool rescue;                // rescue mode: writes in any order, never through Mark
        bool noPlan;                // the first chunk was not readable when rescue mode began: sector for sector, no partition plan
        /// <summary>Set when Complete starts: from here on sector 0 (the rescue marker) is being replaced by the real table.</summary>
        public bool Completing;

        public static DiskTarget OpenFile(string path, long length)
        {
            return OpenFile(path, length, true, null);
        }

        /// <summary>
        /// A file target. keep: the file holds an unfinished rescue copy (resume), nothing is changed; otherwise (T26, F4) its
        /// first sector is zeroed at once, like the first sector of a disk target. beforeErase: called before that (may be null)
        /// with sector 0 as it is now (T29; null when it cannot be read).
        /// </summary>
        public static DiskTarget OpenFile(string path, long length, bool keep, Action<byte[]> beforeErase)
        {
            DiskTarget t = new DiskTarget();
            try
            {
                t.dev = RawDevice.OpenWrite(path, length);
                t.Length = length;
                t.title = t.path = path;
#if VERIFYTEST
                t.dev.TargetFaults = RescueTestTargetFaults.ForDevice(false);
#endif
                if (!keep)
                {
                    if (beforeErase != null) beforeErase(t.FirstSector());
                    t.ZeroFirstSector();
                }
                return t;
            }
            catch { t.Dispose(); throw; }
        }

        /// <summary>
        /// T26 (F4): a target opened for a new job loses its first sector at once (before any data is written; the first chunk
        /// still goes last). A rescue marker or a partition table from an earlier job can then never outlive that job. Through
        /// the same checked handle as every write; a whole logical sector.
        /// </summary>
        /// <summary>T29: sector 0 as it is now, read through the opened (and checked) handle; null when it cannot be read.</summary>
        byte[] FirstSector()
        {
            try
            {
                int n = Math.Max(512, dev.SectorSize);
                if (Length < n) return null;
                byte[] b = new byte[n];
                dev.ReadAt(0, b, 0, n);
                return b;
            }
            catch (Exception ex) { DiagLog.Warn("target: sector 0 could not be read before it is zeroed: " + ex.Message); return null; }
        }

        void ZeroFirstSector()
        {
            int n = Math.Max(512, dev.SectorSize);
            if (Length < n) return;
            WriteDev(0, new byte[n], 0, n);
            DiagLog.Info("target: sector 0 zeroed before the first write (" + n + " bytes)");
        }

        /// <summary>
        /// Opens a disk as the target. Order matters: the disk handle is opened first and the disk behind it is checked against
        /// <paramref name="expected"/> (the disk the user chose) and <paramref name="sectorSize"/> (the source's logical sector
        /// size, 0 = no check, below 0 = unknown, refused). Only then are its volumes locked and dismounted and the layout deleted.
        /// </summary>
        public static DiskTarget OpenDisk(DiskInfo d, DiskIdentity expected, int sectorSize, long sourceSize, bool grow, Action<string> log)
        {
            return OpenDisk(d, expected, sectorSize, sourceSize, grow, false, log);
        }

        /// <summary>
        /// As above. keepLayout (T22, resuming a rescue copy): the disk holds an unfinished copy (the rescue marker in sector 0,
        /// no partition table) whose data must stay, so its layout is not deleted. The checks before are the same.
        /// </summary>
        public static DiskTarget OpenDisk(DiskInfo d, DiskIdentity expected, int sectorSize, long sourceSize, bool grow, bool keepLayout, Action<string> log)
        {
            return OpenDisk(d, expected, sectorSize, sourceSize, grow, keepLayout, log, null);
        }

        /// <summary>
        /// As above. beforeErase (T26): called after every check, before the layout is deleted (may be null), with sector 0 as
        /// it is now, read through the checked handle (T29; null when it cannot be read).
        /// </summary>
        public static DiskTarget OpenDisk(DiskInfo d, DiskIdentity expected, int sectorSize, long sourceSize, bool grow, bool keepLayout, Action<string> log, Action<byte[]> beforeErase)
        {
            DiskTarget t = new DiskTarget();
            try
            {
                t.log = log; t.diskNumber = d.Number; t.sourceSize = sourceSize; t.grow = grow;
                t.title = d.Title; t.serial = d.Serial; t.expectedId = expected;
                t.path = @"\\.\PhysicalDrive" + d.Number;
                // 1. Open the disk. Opening changes nothing on it.
                t.dev = RawDevice.OpenWrite(t.path, 0);
                t.dev.Title = t.title;
                t.Length = t.dev.Length;
                // 2. The disk behind this very handle must be the one the user confirmed: the number may now belong to another disk.
                DiskInfo now = DiskEnumerator.Query(t.dev.Handle);
                now.Number = d.Number;
                if (!DiskIdentity.MatchesHandle(expected, now, t.dev.Length))
                {
                    DiagLog.Warn("disk identity mismatch on the opened target handle: " + DiskIdentity.ChangedMessage(d.Number, now));
                    throw new IOException(DiskIdentity.ChangedMessage(d.Number, now));
                }
                // 3. Partitions keep their LBAs: a disk with another logical sector size would get an unreadable table.
                string bad = DiskIdentity.SectorProblem(sectorSize, now.SectorSize);
                if (bad != null) throw new IOException(bad);
                // 4. Only now: lock and dismount its volumes, then delete the layout and (T26) zero sector 0: a new job leaves no
                // rescue marker of an earlier copy behind, even when it is interrupted before its first chunk is written.
                if (!keepLayout && beforeErase != null) beforeErase(t.FirstSector());
                int n = t.LockVolumes(d);
                if (n > 0) log(L.F("log.dismount", n));
                if (!keepLayout)
                {
                    Native.Ioctl(t.dev.Handle, Native.IOCTL_DISK_DELETE_DRIVE_LAYOUT);
                    t.ZeroFirstSector();
                }
                Native.Ioctl(t.dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES);
                t.deferFirst = true;
                return t;
            }
            catch { t.Dispose(); throw; }
        }

        int LockVolumes(DiskInfo d)
        {
            int n = 0;
            foreach (VolumeInfo v in d.Volumes)
            {
                SafeFileHandle h = Native.CreateFileW(v.Name.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                bool locked = false;
                for (int i = 0; i < 5 && !locked; i++)
                {
                    locked = Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME);
                    if (!locked) Thread.Sleep(300);
                }
                // T11: dismounted anyway (the disk is being overwritten), but not silently: programs with files open there lose them.
                if (!locked && log != null) log(L.F("log.lockfailed", v.Letters.Length > 0 ? v.Letters : v.Name.TrimEnd('\\'), d.Number));
                Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME);
                locks.Add(h);
                n++;
            }
            return n;
        }

        void Unlock()
        {
            foreach (SafeFileHandle h in locks) h.Dispose();
            locks.Clear();
        }

        public void Write(long offset, byte[] buf, int len)
        {
            Mark(offset);
            written += len;
            if (deferFirst && offset == 0)
            {
                // The chunk holding the partition table goes last, so Windows never sees a half-written disk as valid.
                // After a reconnect it may come again: the plan made the first time stays, as data was already written by it.
                bool again = first != null;
                first = new byte[len];
                Buffer.BlockCopy(buf, 0, first, 0, len);
                firstLen = len;
                headLen = len;
                if (!again && shrink != null) plan = ShrinkTable.Build(first, len, dev.SectorSize, shrink, Length);
                else if (!again && Length > sourceSize && !noPlan)
                {
                    plan = PartitionPlan.Build(first, len, dev.SectorSize, sourceSize, Length, grow);
                    if (plan != null && plan.FinalFirst == null) { if (grow) log(L.T("log.grow.none")); plan = null; }
                    else if (plan != null && plan.NothingToGrow) log(L.T("log.grow.none"));
                    else if (plan == null && grow) log(L.T("log.grow.none"));
                }
                if (check != null) SplitFirst();
                return;
            }
            Put(offset, buf, 0, len, false);
        }

        /// <summary>
        /// Verified writes only. Once the table is live, Windows may mount the volumes and change their sectors, so only the
        /// table itself is read back afterwards. Whatever follows the table in the first chunk (on small disks the start of the
        /// first partition) is written now, with the rest of the data, and read back before the table goes live.
        /// The bytes are the same as Complete would write there; without a table nothing on the disk is valid yet.
        /// </summary>
        void SplitFirst()
        {
            int t = plan != null ? plan.TableLength : TableBytes(first, firstLen, dev.SectorSize);
            if (t < 0) { headCheck = 0; return; }       // a file system starts at sector 0: nothing here is safe to read back late
            if (t < firstLen)
            {
                WriteDev(t, first, t, firstLen - t);
                check.Add(t, first, t, firstLen - t);
                headLen = t;
            }
            headCheck = headLen;
        }

        /// <summary>Length of the partition table at the start of a chunk: the whole chunk if there is none, -1 if a file system starts there.</summary>
        static int TableBytes(byte[] b, int len, int S)
        {
            if (len < 512 || b[510] != 0x55 || b[511] != 0xAA) return len;
            string oem = Encoding.ASCII.GetString(b, 3, 8);
            if (oem == "NTFS    " || oem == "EXFAT   " || Encoding.ASCII.GetString(b, 54, 3) == "FAT" || Encoding.ASCII.GetString(b, 82, 3) == "FAT") return -1;
            if (S > len) return len;
            bool gpt = false;
            for (int i = 0; i < 4; i++) if (b[446 + i * 16 + 4] == 0xEE) gpt = true;
            if (!gpt || len < S * 2 || Encoding.ASCII.GetString(b, S, 8) != "EFI PART") return S;
            long end = BitConverter.ToInt64(b, S + 72) * S + (long)BitConverter.ToInt32(b, S + 80) * BitConverter.ToInt32(b, S + 84);
            if (end <= S * 2 || end >= len) return len;
            return (int)((end + S - 1) / S * S);
        }

        // T-S01: the target is smaller than the source; the plan says where the partitions go and which NTFS volumes shrink.
        ShrinkPlan shrink;
        List<VolPatch> fixes;       // the NTFS changes written after the data (disk offsets), read back when verifying

        /// <summary>T-S01: the target gets the layout of this plan (a target smaller than its source). Before the first write.</summary>
        public void SetShrink(ShrinkPlan p) { shrink = p; deferFirst = true; if (log == null) log = delegate(string s) { DiagLog.Info(s); }; }

        /// <summary>T-S01: a smaller target: no rescue mode (its writes in any order are not planned for a moved layout).</summary>
        public bool Shrinking { get { return shrink != null; } }

        /// <summary>Reads target bytes at any offset (whole sectors are read around it).</summary>
        byte[] ReadAny(long off, int len)
        {
            int A = Math.Max(512, dev.SectorSize);
            long a = off / A * A, e = (off + len + A - 1) / A * A;
            byte[] b = new byte[e - a];
            try { dev.ReadAt(a, b, 0, b.Length); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, a, ex); }
            if (a == off && b.Length == len) return b;
            byte[] r = new byte[len];
            Buffer.BlockCopy(b, (int)(off - a), r, 0, len);
            return r;
        }

        /// <summary>Writes target bytes at any offset (whole sectors: read, changed, written back).</summary>
        void WriteAny(long off, byte[] data)
        {
            int A = Math.Max(512, dev.SectorSize);
            long a = off / A * A, e = (off + data.Length + A - 1) / A * A;
            byte[] b = a == off && e - a == data.Length ? (byte[])data.Clone() : ReadAny(a, (int)(e - a));
            Buffer.BlockCopy(data, 0, b, (int)(off - a), data.Length);
            WriteDev(a, b, 0, b.Length);
        }

        /// <summary>T-S01: the NTFS changes of the shrunk (and moved) volumes, once every chunk is written and before the table goes live.</summary>
        void ApplyShrinkFixes()
        {
            fixes = ShrinkFix.Patches(shrink, ReadAny, dev.SectorSize, log);
            foreach (VolPatch x in fixes)
            {
                WriteAny(x.Offset, x.Data);
                // The held-back first chunk is written after this: what lies in it must carry the change as well.
                if (plan != null && plan.FinalFirst != null && x.Offset < plan.FinalFirst.Length)
                {
                    int n = (int)Math.Min(x.Data.Length, plan.FinalFirst.Length - x.Offset);
                    Buffer.BlockCopy(x.Data, 0, plan.FinalFirst, (int)x.Offset, n);
                }
            }
            dev.Flush();
            DiagLog.Info("shrink: " + fixes.Count + " NTFS changes written");
        }

        /// <summary>Turns on read-back verification. Must be called before the first write.</summary>
        public void EnableVerify()
        {
            if (check == null) check = new WriteCheck();
        }

        public bool Verified { get { return check != null; } }

        /// <summary>Writes a piece of the source layout, shifted or dropped where the partition plan says so.</summary>
        void Put(long offset, byte[] buf, int bufOff, int len, bool zero)
        {
            while (len > 0)
            {
                long delta = 0, stop = offset + len;
                bool drop = false;
                if (plan != null) stop = plan.Step(offset, stop, out delta, out drop);
                int n = (int)(stop - offset);
                if (!drop)
                {
                    WriteDev(offset + delta, zero ? zeros : buf, zero ? 0 : bufOff, n);
                    if (check != null) check.Add(offset + delta, zero ? null : buf, bufOff, n);
                }
                offset += n; bufOff += n; len -= n;
            }
        }

        void WriteDev(long offset, byte[] buf, int bufOff, int len)
        {
            try { dev.WriteAt(offset, buf, bufOff, len); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, offset, ex); }
        }

        void Mark(long offset)
        {
            long[] w = check != null ? check.Mark() : new long[3];
            marks.Add(new long[] { offset, written, w[0], w[1], w[2] });
            while (marks.Count > 1 && written - marks[1][1] >= RewindBytes) marks.RemoveAt(0);
        }

        /// <summary>Whether Reconnect may be tried: disks (it still refuses one without a serial number), and file targets in tests.</summary>
        public bool CanReconnect
        {
            get
            {
#if VERIFYTEST
                if (diskNumber < 0) return TestHooks.FailWriteAt >= 0 || RescueTestTargetFaults.Configured;
#endif
                return diskNumber >= 0;
            }
        }

        /// <summary>
        /// Clone only, after a write failed because the disk dropped off the bus (typically a USB dock resetting). Waits for the
        /// disk to come back and makes sure it is the same disk: Windows may give its number to another disk after a reset.
        /// Returns the source offset to go on from: the last RewindBytes before the failed write are written again, because the
        /// drive may have lost them from its cache. Throws err, with the reason, if the disk does not come back or is not the same.
        /// </summary>
        public long Reconnect(DiskIOException err, int attempt, JobContext ctx)
        {
            WaitForReturn(err, attempt, ctx);

            // The newest write at least RewindBytes before the failed one (the failed one is the last mark), else the oldest kept.
            long failed = marks[marks.Count - 1][1];
            int k = 0;
            for (int i = marks.Count - 1; i >= 0; i--)
                if (failed - marks[i][1] >= RewindBytes) { k = i; break; }
            long[] m = marks[k];
            marks.RemoveRange(k, marks.Count - k);
            long again = written - m[1];
            written = m[1];
            // What the verification recorded from there on is forgotten; it is recorded again as it is written again.
            if (check != null) check.Truncate(new long[] { m[2], m[3], m[4] });
            ctx.Log(L.F("log.gone.back", Fmt.Size(again)));
            return m[0];
        }

        /// <summary>
        /// The wait of Reconnect, shared with the rescue copy (T22): waits for the disk to come back as the same disk (serial
        /// number, size, not needed by Windows) and reopens it. Throws err, with the reason, if it does not come back or is not the same.
        /// </summary>
        public void WaitForReturn(DiskIOException err, int attempt, JobContext ctx)
        {
            if (diskNumber >= 0 && serial.Length == 0) throw err.With(L.T("err.gone.noserial"));
            int interval = 2000;
#if VERIFYTEST
            interval = TestHooks.WaitMs;
#endif
            long limit = interval * 30L;
            DiagLog.Warn("Reconnect: the target is gone at offset " + err.Offset + " (Win32 error " + DiagLog.Win32Code(err) + "); waiting up to " + (limit + 999) / 1000 + " s, attempt " + attempt + " of " + MaxReconnects);
            ctx.Log(L.F("log.gone.wait", Fmt.Size(err.Offset), (limit + 999) / 1000, attempt, MaxReconnects));
            if (dev != null) { dev.Dispose(); dev = null; }
            Unlock();
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            long noted = 0;
            RawDevice d;
            while (true)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                bool same;
                d = TryReopen(out same);
                if (d != null && !same) { d.Dispose(); DiagLog.Error("Reconnect: a device came back under the number of the target but it is not the same disk (serial, size or protection differ)"); throw err.With(L.T("err.gone.other")); }
                if (d != null) break;
                if (sw.ElapsedMilliseconds >= limit) { DiagLog.Error("Reconnect: timeout, the target did not come back in " + sw.ElapsedMilliseconds + " ms"); throw err.With(L.F("err.gone.timeout", (limit + 999) / 1000)); }
                if (sw.ElapsedMilliseconds - noted >= 20000)
                {
                    noted = sw.ElapsedMilliseconds;
                    ctx.Log(L.F("log.gone.still", noted / 1000));
                }
                ctx.Cancel.WaitHandle.WaitOne(interval);
            }
            dev = d;
            dev.Title = title;
#if VERIFYTEST
            dev.TargetFaults = RescueTestTargetFaults.ForDevice(true);     // T22: the test hooks belong to the new device object
#endif
            DiagLog.Warn("Reconnect: the target is back and is the same disk after " + sw.ElapsedMilliseconds + " ms");
        }

        /// <summary>Opens the target again. Null while it is not back; same = false if what came back is another disk.</summary>
        RawDevice TryReopen(out bool same)
        {
            same = false;
#if VERIFYTEST
            if (diskNumber < 0)
            {
                // A file target in a test stands in for a disk: it is recognised by its path and length.
                if (TestHooks.FailReopen) return null;
                RawDevice f = RawDevice.OpenExistingFile(path);
                f.Length += TestHooks.ReopenLengthDelta;
                same = f.Length == Length;
                return f;
            }
#endif
            RawDevice d;
            try { d = RawDevice.OpenWrite(path, 0); }
            catch (Exception ex) { DiagLog.Info("TryReopen: the target cannot be opened yet (" + ex.Message + ")"); return null; }
            try
            {
                // The serial number is read from the very handle that will be written to; the list adds the system disk check.
                string s = DiskEnumerator.Serial(d.Handle);
                DiskInfo info = null;
                if (s.Length > 0)
                    foreach (DiskInfo x in DiskEnumerator.List())
                        if (x.Number == diskNumber) info = x;
                if (s.Length == 0 || info == null || d.Length <= 0) { DiagLog.Info("TryReopen: the target opens but is still coming up"); d.Dispose(); return null; }       // still coming up
                same = s == serial && info.Serial == serial && d.Length == Length && !info.Protected;
                if (same)
                {
                    int n = LockVolumes(info);
                    if (n > 0) log(L.F("log.dismount", n));
                }
                return d;
            }
            catch (Exception) { d.Dispose(); throw; }
        }

        public void WriteZeros(long offset, long len)
        {
            if (zeros == null) zeros = new byte[1 << 20];
            while (len > 0)
            {
                int n = (int)Math.Min(len, zeros.Length);
                Put(offset, null, 0, n, true);
                offset += n; len -= n;
            }
        }

        void WriteTable(byte[] firstChunk, byte[] backup, int len)
        {
            if (backup != null) WriteDev(plan.BackupOffset, backup, 0, backup.Length);
            WriteDev(0, firstChunk, 0, len);
            dev.Flush();
            if (dev.IsDevice) Native.Ioctl(dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES);
        }

        public void Complete()
        {
            Completing = true;
#if VERIFYTEST
            // T22: the target drops out while the partition table is written at the end.
            if (Environment.GetEnvironmentVariable("DDUP_TEST_FAIL_TABLE") == "1")
                throw DiskIOException.Make(true, title, 0, new RawIOException(433, 0));
#endif
            // headLen is the whole first chunk, except with verification, where the part after the table is already written.
            if (first == null || plan == null)
            {
                if (first != null) WriteDev(0, first, 0, headLen);
                dev.Flush();
                if (dev.IsDevice) Native.Ioctl(dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES);
                return;
            }
            Unlock();
            if (plan.TempFirst != null)
            {
                WriteTable(plan.TempFirst, plan.TempBackup, headLen);
                bool ok = false;
                try { ok = ExtendFileSystem(); } catch (Exception) { }
                log(L.F(ok ? "log.grow.ok" : "log.grow.fsfail", Fmt.Size(plan.GrowLength)));
                foreach (DiskInfo d in DiskEnumerator.List())
                    if (d.Number == diskNumber) LockVolumes(d);
            }
            if (shrink != null) ApplyShrinkFixes();
            // After the file system was extended only the table itself is rewritten: on small disks the first chunk
            // also holds the start of the first partition, whose boot sector has just been updated.
            WriteTable(plan.FinalFirst, plan.FinalBackup, plan.TempFirst != null ? plan.TableLength : headLen);
        }

        /// <summary>
        /// Completes the disk; with verification turned on, reads back what was written. Coverage:
        ///  - before the table goes live: every piece written through Put (data at its final, shifted offset; zeros as zeros)
        ///    and the part of the first chunk after the table (see SplitFirst);
        ///  - after: the table bytes at the start of the disk and the backup GPT, against the final bytes.
        /// Not read: skipped free space, the dropped old backup GPT, the temporary table of the grow step, and the first chunk
        /// when a file system starts at sector 0 (no partition table). After the table is live the volumes may legitimately change.
        /// </summary>
        public void Finish(JobContext ctx)
        {
            if (check == null) { Complete(); return; }
            dev.Flush();
#if VERIFYTEST
            // Test builds only: damages one byte of a file target between writing and reading back.
            string hook = Environment.GetEnvironmentVariable("DDUP_TEST_CORRUPT");
            long at;
            if (hook != null && !dev.IsDevice && long.TryParse(hook, out at) && at >= 0 && at < Length)
            {
                byte[] b = new byte[1];
                dev.ReadAt(at, b, 0, 1);
                b[0] ^= 0x5A;
                dev.WriteAt(at, b, 0, 1);
                dev.Flush();
            }
#endif
            byte[] head = first == null ? null : plan != null ? plan.FinalFirst : first;
            byte[] backup = first != null && plan != null ? plan.FinalBackup : null;
            int headBytes = head != null ? headCheck : 0;
            long total = check.Bytes + headBytes + (backup != null ? backup.Length : 0);
            ctx.Phase = 1;
            ctx.Report(0, total);
            long done = check.Verify(dev, ctx, total);
            Complete();
            if (headBytes > 0) { WriteCheck.Compare(dev, 0, head, headBytes); done += headBytes; ctx.Report(done, total); }
            if (backup != null) { WriteCheck.Compare(dev, plan.BackupOffset, backup, backup.Length); done += backup.Length; }
            if (fixes != null)
                foreach (VolPatch x in fixes)
                {
                    // T-S01: the NTFS changes, as written after the data was read back.
                    byte[] got = ReadAny(x.Offset, x.Data.Length);
                    for (int k = 0; k < got.Length; k++)
                        if (got[k] != x.Data[k]) throw new IOException(L.F("err.verifywrite", x.Offset + k));
                    done += got.Length;
                }
            ctx.Report(done, total);
            ctx.Log(L.F("log.writeverified", Fmt.Size(done)));
        }

        /// <summary>Waits for Windows to mount the grown partition, then asks NTFS to take the new space.</summary>
        bool ExtendFileSystem()
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                Thread.Sleep(500);
                VolumeInfo vol = null;
                foreach (DiskInfo d in DiskEnumerator.List())
                    if (d.Number == diskNumber)
                        foreach (VolumeInfo v in d.Volumes)
                            if (v.Offset == plan.GrowOffset && v.Length == plan.GrowLength) vol = v;
                if (vol == null) continue;
                using (SafeFileHandle h = Native.CreateFileW(vol.Name.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    byte[] nt = new byte[128];
                    if (!Native.IoctlOut(h, Native.FSCTL_GET_NTFS_VOLUME_DATA, nt)) { if (attempt < 10) continue; return false; }
                    int bps = BitConverter.ToInt32(nt, 40);
                    if (bps < 512) return false;
                    long sectors = plan.GrowLength / bps;
                    if (sectors - 1 <= BitConverter.ToInt64(nt, 8)) return true;        // already this size
                    int ret;
                    for (int k = 0; k < 2; k++)
                    {
                        long want = sectors - k;
                        if (Native.DeviceIoControl(h, FSCTL_EXTEND_VOLUME, (byte*)&want, 8, null, 0, out ret, IntPtr.Zero))
                        {
                            Native.FlushFileBuffers(h);
                            return true;
                        }
                    }
                    return false;
                }
            }
            return false;
        }

        // ---- T22: rescue mode. None of these goes through Mark: rescue writes come in any order and are never rewound. ----

        public int SectorSize { get { return dev != null ? dev.SectorSize : 512; } }
        public string Title { get { return title; } }

        /// <summary>
        /// Switches to rescue mode; writes nothing. head: the first chunk of the source as read (zeros when it was free space), or
        /// null when it could not be read: the disk is then copied sector for sector without a partition plan, and the first chunk,
        /// put together piece by piece, is handed over at the end (SetHead). A file target, which got the first chunk at once,
        /// now holds it back like a disk, so that the rescue marker can take sector 0 until the end.
        /// </summary>
        public void EnterRescue(byte[] head, int len)
        {
            if (rescue) return;
            rescue = true;
            if (log == null) log = delegate(string s) { DiagLog.Info(s); };
            if (sourceSize == 0) sourceSize = Length;
            if (!deferFirst)
            {
                deferFirst = true;
                // The first chunk may already be on the file and recorded for the read-back: it is read back after Complete instead.
                if (check != null) check.ExcludeStart(len);
            }
            if (head == null)
            {
                noPlan = true;
                DiagLog.Warn("target: sector for sector copy (the first chunk of the source could not be read when rescue mode began): no partition plan, no growing");
            }
            else if (first == null) SetHead(head, len);
        }

        /// <summary>The first chunk, held back until Complete (rescue: at the end, or before the passes of a resumed copy).</summary>
        public void SetHead(byte[] head, int len)
        {
            bool again = first != null;
            first = new byte[len];
            Buffer.BlockCopy(head, 0, first, 0, len);
            firstLen = len;
            headLen = len;
            if (!again && shrink != null) plan = ShrinkTable.Build(first, len, dev.SectorSize, shrink, Length);
            else if (!again && Length > sourceSize && !noPlan)
            {
                plan = PartitionPlan.Build(first, len, dev.SectorSize, sourceSize, Length, grow);
                if (plan != null && plan.FinalFirst == null) { if (grow) log(L.T("log.grow.none")); plan = null; }
                else if (plan != null && plan.NothingToGrow) log(L.T("log.grow.none"));
                else if (plan == null && grow) log(L.T("log.grow.none"));
            }
            if (check != null) SplitFirst();
        }

        /// <summary>The copy is resumed without a readable first chunk: sector for sector, as the earlier run did.</summary>
        public void PlainCopy() { noPlan = true; if (log == null) log = delegate(string s) { DiagLog.Info(s); }; if (sourceSize == 0) sourceSize = Length; deferFirst = true; rescue = true; }

        /// <summary>Resuming: the target is in rescue mode from the start (the first chunk is held back, nothing goes through Mark).</summary>
        public void BeginResume()
        {
            rescue = true;
            deferFirst = true;
            if (log == null) log = delegate(string s) { DiagLog.Info(s); };
            if (sourceSize == 0) sourceSize = Length;
        }

        /// <summary>Writes the rescue marker to sector 0 as it is (never shifted, never recorded for the read-back).</summary>
        public void WriteToken(byte[] sector)
        {
            WriteDev(0, sector, 0, sector.Length);
        }

        /// <summary>A piece of the source after the first chunk, at any offset (shifted or dropped as the partition plan says).</summary>
        public void WriteRange(long offset, byte[] buf, int bufOff, int len)
        {
            Put(offset, buf, bufOff, len, false);
        }

        /// <summary>Flushes the target's write cache: 0 when the target confirms it, otherwise the Windows error.</summary>
        public int FlushConfirm()
        {
            if (dev == null) return 1167;
            try { dev.FlushStrict(); return 0; }
            catch (RawIOException e) { return e.NativeErrorCode; }
        }

        /// <summary>Whether the target still answers (after a failed flush).</summary>
        public bool Answers() { return dev != null && dev.Answers(); }

        /// <summary>The state of the read-back record, to go back to when the target comes back (null without verification).</summary>
        public long[] CheckMark() { return check != null ? check.Mark() : null; }
        public void CheckTruncate(long[] mark) { if (check != null && mark != null) check.Truncate(mark); }

        /// <summary>Where a span of the source layout lies on the target (false: dropped, or split by the partition plan).</summary>
        public bool Locate(long offset, int len, out long at)
        {
            at = offset;
            if (plan == null) return true;
            long end = offset + len;
            foreach (long[] m in plan.Moves)
            {
                if (offset >= m[0] && end <= m[1]) { at = offset + m[2]; return true; }
                if (offset < m[1] && end > m[0]) return false;
            }
            if (plan.DropFrom >= 0 && end > plan.DropFrom) return false;
            return true;
        }

        /// <summary>Reads len bytes of the target at a target offset.</summary>
        public byte[] ReadBack(long at, int len)
        {
            byte[] b = new byte[len];
            try { dev.ReadAt(at, b, 0, len); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, at, ex); }
            return b;
        }

        /// <summary>
        /// After the target came back in rescue mode, before anything more is written to it: the disk behind the new handle must
        /// still be the one the user chose (identity on the handle and in the disk list), must not be needed by Windows (Protect),
        /// and sector 0 must still hold this copy's marker. Null when all holds, otherwise the reason (for the diagnostic log).
        /// </summary>
        public string RecheckAfterReturn(byte[] marker)
        {
            if (dev == null) return "the target is not open";
            if (diskNumber >= 0)
            {
                DiskInfo now = DiskEnumerator.Query(dev.Handle);
                now.Number = diskNumber;
                if (expectedId == null || !DiskIdentity.MatchesHandle(expectedId, now, dev.Length)) return "the disk behind the handle is not the disk that was chosen";
                DiskInfo info = null;
                foreach (DiskInfo x in DiskEnumerator.List()) if (x.Number == diskNumber) info = x;
                if (info == null) return "the disk is not in the disk list";
                if (!DiskIdentity.Matches(expectedId, DiskIdentity.Of(info))) return "the disk under this number is not the disk that was chosen";
                string refusal = Protect.Refusal(info);
                if (refusal != null) return "refused by the protection rules: " + refusal;
            }
            byte[] got;
            try { got = ReadBack(0, marker.Length); }
            catch (Exception ex) { return "sector 0 could not be read: " + ex.Message; }
            for (int i = 0; i < marker.Length; i++) if (got[i] != marker[i]) return "sector 0 no longer holds this copy's marker";
            return null;
        }

        public void Dispose()
        {
            if (dev != null) { dev.Dispose(); dev = null; }
            if (check != null) { check.Dispose(); check = null; }
            Unlock();
        }
    }

    /// <summary>
    /// Record of what was written to a target, kept for reading it back: per written piece its offset, length and
    /// SHA-256 (first 128 bits), or just the range for zeros. 32 bytes per piece of up to a chunk; zero ranges are merged.
    /// SHA-256 rather than a CRC because the check has to catch any damage, including whole misplaced or stale sectors.
    /// </summary>
    internal sealed unsafe class WriteCheck : IDisposable
    {
        struct Piece
        {
            public long Off;
            public int Len;
            public bool Zero;
            public ulong H0, H1;
        }

        const int SegBits = 16;                     // 65536 pieces (2 MiB) per segment: no huge reallocations on big disks
        const int Block = 16 << 20;                 // read-back size
        readonly List<Piece[]> segs = new List<Piece[]>();
        int count, maxLen;
        readonly SHA256 sha = new SHA256Cng();
        public long Bytes;

        public void Add(long off, byte[] buf, int bufOff, int len)
        {
            if (len <= 0) return;
            Bytes += len;
            bool zero = buf == null || IsZero(buf, bufOff, len);
            if (zero && count > 0)
            {
                Piece[] s = segs[(count - 1) >> SegBits];
                int k = (count - 1) & ((1 << SegBits) - 1);
                if (s[k].Zero && s[k].Off + s[k].Len == off && (long)s[k].Len + len <= 1 << 30) { s[k].Len += len; return; }
            }
            Piece p = new Piece();
            p.Off = off; p.Len = len; p.Zero = zero;
            if (!zero)
            {
                byte[] h = sha.ComputeHash(buf, bufOff, len);
                p.H0 = BitConverter.ToUInt64(h, 0); p.H1 = BitConverter.ToUInt64(h, 8);
                if (len > maxLen) maxLen = len;
            }
            if ((count >> SegBits) == segs.Count) segs.Add(new Piece[1 << SegBits]);
            segs[count >> SegBits][count & ((1 << SegBits) - 1)] = p;
            count++;
        }

        Piece At(int i) { return segs[i >> SegBits][i & ((1 << SegBits) - 1)]; }

        /// <summary>The state Truncate goes back to: { pieces, length of the last piece (zero runs grow by merging), bytes }.</summary>
        public long[] Mark()
        {
            return new long[] { count, count > 0 ? At(count - 1).Len : 0, Bytes };
        }

        /// <summary>
        /// Forgets what was recorded after Mark. After a reconnect the same range is written again, possibly with other bytes
        /// where the source is not a snapshot; recording it twice would then report a false mismatch, and count its bytes twice.
        /// </summary>
        public void Truncate(long[] mark)
        {
            count = (int)mark[0];
            if (count > 0) segs[(count - 1) >> SegBits][(count - 1) & ((1 << SegBits) - 1)].Len = (int)mark[1];
            Bytes = mark[2];
        }

        /// <summary>
        /// T22: forgets what was recorded for [0, len): the first chunk of a file target that switched to rescue mode after it had
        /// been written in place. It is the first piece written (alone, or the start of a zero run), and it is read back after Complete.
        /// </summary>
        public void ExcludeStart(int len)
        {
            if (count == 0) return;
            Piece[] s = segs[0];
            if (s[0].Off >= len || s[0].Len <= 0) return;
            long cut = Math.Min(s[0].Len, len - s[0].Off);
            if (s[0].Zero && cut < s[0].Len) { s[0].Off += cut; s[0].Len -= (int)cut; }
            else { cut = s[0].Len; s[0].Zero = true; s[0].Len = 0; }
            Bytes -= cut;
        }

        static bool IsZero(byte[] buf, int off, int len)
        {
            fixed (byte* b = buf)
            {
                byte* p = b + off;
                int i = 0;
                for (; i + 8 <= len; i += 8)
                    if (*(ulong*)(p + i) != 0) return false;
                for (; i < len; i++)
                    if (p[i] != 0) return false;
            }
            return true;
        }

        static void Read(RawDevice dev, long off, byte[] buf, int len)
        {
            try { dev.ReadAt(off, buf, 0, len); }
            catch (Exception ex)
            {
                if (ex is Win32Exception || ex is EndOfStreamException)
                {
                    string msg = L.F("err.verifyread", off, ex.Message.Trim(), dev.Title ?? dev.Path);
                    if (DeviceErrors.IsGone(ex)) msg += " " + L.T("err.gone.hint");
                    throw new IOException(msg, ex);
                }
                throw;
            }
        }

        static IOException Mismatch(long off) { return new IOException(L.F("err.verifywrite", off)); }

        /// <summary>
        /// Reads every recorded piece back, in the order written (sequential apart from moved partitions), and compares it.
        /// The offset in a mismatch is the first wrong byte for zeros, otherwise the start of the piece. Returns the bytes checked.
        /// </summary>
        public long Verify(RawDevice dev, JobContext ctx, long total)
        {
            byte[] buf = new byte[Math.Max(Block, maxLen)];
            long done = 0;
            int i = 0;
            while (i < count)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                Piece p = At(i);
                if (p.Zero)
                {
                    for (long o = 0; o < p.Len; o += Block)
                    {
                        ctx.Cancel.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(Block, p.Len - o);
                        Read(dev, p.Off + o, buf, n);
                        if (!IsZero(buf, 0, n))
                        {
                            int k = 0;
                            while (buf[k] == 0) k++;
                            throw Mismatch(p.Off + o + k);
                        }
                        done += n;
                        ctx.Report(done, total);
                    }
                    i++;
                    continue;
                }
                // Adjacent hashed pieces are read together and hashed in parallel.
                int j = i, fill = 0;
                while (j < count)
                {
                    Piece q = At(j);
                    if (q.Zero || q.Off != p.Off + fill || fill + q.Len > buf.Length) break;
                    fill += q.Len; j++;
                }
                Read(dev, p.Off, buf, fill);
                int first = i, bad = -1;
                Engine.Each(j - i, delegate(int x)
                {
                    Piece q = At(first + x);
                    byte[] h;
                    using (SHA256 s = new SHA256Cng()) h = s.ComputeHash(buf, (int)(q.Off - p.Off), q.Len);
                    if (BitConverter.ToUInt64(h, 0) != q.H0 || BitConverter.ToUInt64(h, 8) != q.H1)
                        lock (buf) { if (bad < 0 || x < bad) bad = x; }
                });
                if (bad >= 0) throw Mismatch(At(first + bad).Off);
                done += fill;
                ctx.Report(done, total);
                i = j;
            }
            return done;
        }

        /// <summary>Reads len bytes at off and compares them with want, byte for byte.</summary>
        public static void Compare(RawDevice dev, long off, byte[] want, int len)
        {
            byte[] got = new byte[len];
            Read(dev, off, got, len);
            for (int k = 0; k < len; k++)
                if (got[k] != want[k]) throw Mismatch(off + k);
        }

        public void Dispose() { sha.Dispose(); }
    }

    /// <summary>How big a backup image can get and how much room the target has. Cheap: no snapshot, no disk reads.</summary>
    internal static class Space
    {
        /// <summary>Safety margin on top of the estimate: image headers and index, and the used bytes drifting a little.</summary>
        public static long WithMargin(long bytes) { return bytes + bytes / 100 + (16L << 20); }

        /// <summary>Used bytes of a mounted volume (total minus free), or -1 when Windows does not say.</summary>
        public static long UsedBytes(VolumeInfo v)
        {
            if (v.Name == null) return -1;
            long toCaller, total, free;
            try
            {
                if (!Native.GetDiskFreeSpaceExW(v.Name, out toCaller, out total, out free)) return -1;
            }
            catch (Exception) { return -1; }
            long used = total - free;
            return used < 0 ? -1 : Math.Min(used, v.Length);
        }

        /// <summary>
        /// Upper bound of the image size before compression. A volume that will be read smart (NTFS, one extent, VSS and Smart on)
        /// counts as its used bytes, everything else, including the gaps between volumes, in full.
        /// Not exact: when the snapshot cannot be made the volume is read in full after all, and unused-but-allocated clusters count as used.
        /// </summary>
        public static long BackupUpperBound(DiskInfo d, bool useVss, bool smart)
        {
            long total = d.Size, volumes = 0, saved = 0;
            foreach (VolumeInfo v in d.Volumes)
            {
                if (v.Length <= 0) continue;
                volumes += v.Length;
                if (useVss && smart && v.SingleExtent && v.FileSystem == "NTFS" && v.Offset + v.Length <= d.Size)
                {
                    long used = UsedBytes(v);
                    if (used >= 0) saved += v.Length - used;
                }
            }
            if (volumes > d.Size) saved = Math.Min(saved, d.Size);       // overlapping volumes cannot be trusted
            return WithMargin(Math.Max(0, total - saved));
        }

        /// <summary>Result of Estimate. Used: the data that will be read, with a margin. Compressed: the expected image size, -1 if it could not be sampled.</summary>
        public sealed class SizeEstimate
        {
            public long Used;
            public long Compressed = -1;
            public int Samples;

            /// <summary>What the image is expected to take: the sampled size with compression, otherwise all the data.</summary>
            public long Expected(bool compress) { return compress && Compressed >= 0 ? Math.Min(Compressed, Used) : Used; }
        }

        /// <summary>
        /// T24: the room the temporary file of a backup in rescue mode may need besides the image, for the estimate before the
        /// job: only for a source whose health is known to be bad (diskNumber: the window's or the command line's reading; spec:
        /// what the command line read, may be null). Worst case: the first damaged area at the very start, so the file holds all
        /// the data the backup reads (e.Used, from the allocation bitmaps where they can be read). 0 otherwise, so the estimate of
        /// a healthy (or unknown) source does not change.
        /// </summary>
        public static long RescueSide(SizeEstimate e, int diskNumber, JobSpec spec)
        {
            if (e == null) return 0;
            int st = -1, sc = -1;
            bool known = diskNumber >= 0 && DiagLog.HealthStatus(diskNumber, out st, out sc);
            if (!known && spec != null && spec.HealthRead) { known = true; st = spec.HealthStatus; sc = spec.HealthScore; }
            return known && SnapshotPlan.HealthBad(st, sc) ? e.Used : 0;
        }

        const int SampleCount = 96, SampleBytes = 1 << 20;

        /// <summary>
        /// The data of a disk that a backup will read (used clusters of NTFS volumes read smart, everything else in full) and, by
        /// compressing about 96 pieces of 1 MiB spread evenly over that data, the expected size of the image. Reads the disk only;
        /// stops sampling after limitMs. Never throws: what cannot be found out stays at its cheap upper bound.
        /// </summary>
        public static SizeEstimate Estimate(DiskInfo d, bool useVss, bool smart, int limitMs)
        {
            SizeEstimate r = new SizeEstimate();
            r.Used = BackupUpperBound(d, useVss, smart);
            try
            {
                List<long[]> runs = new List<long[]>();
                long weight = 0, pos = 0;
                List<VolumeInfo> vols = new List<VolumeInfo>(d.Volumes);
                vols.Sort(delegate(VolumeInfo a, VolumeInfo b) { return a.Offset.CompareTo(b.Offset); });
                foreach (VolumeInfo v in vols)
                {
                    if (v.Length <= 0) continue;
                    if (v.Offset < pos || v.Offset + v.Length > d.Size) return r;        // overlapping or odd layout: keep the cheap bound
                    if (v.Offset > pos) { runs.Add(new long[] { pos, v.Offset - pos }); weight += v.Offset - pos; }
                    pos = v.Offset + v.Length;
                    long before = weight;
                    if (useVss && smart && v.SingleExtent && v.FileSystem == "NTFS" && VolumeRuns(v, runs, ref weight)) continue;
                    long used = useVss && smart && v.SingleExtent && v.FileSystem == "NTFS" ? UsedBytes(v) : -1;
                    runs.Add(new long[] { v.Offset, v.Length });
                    weight = before + (used >= 0 ? used : v.Length);      // not readable as a bitmap: sampled over the whole volume
                }
                if (pos < d.Size) { runs.Add(new long[] { pos, d.Size - pos }); weight += d.Size - pos; }
                r.Used = WithMargin(weight);
                using (RawDevice dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number))
                    Sample(dev, runs, weight, limitMs, r);
            }
            catch (Exception) { }
            return r;
        }

        /// <summary>The same for a plain file source: the whole file is data.</summary>
        public static SizeEstimate EstimateFile(string path, int limitMs)
        {
            SizeEstimate r = new SizeEstimate();
            try
            {
                using (RawDevice dev = RawDevice.OpenRead(path))
                {
                    r.Used = WithMargin(dev.Length);
                    List<long[]> runs = new List<long[]>();
                    runs.Add(new long[] { 0, dev.Length });
                    Sample(dev, runs, dev.Length, limitMs, r);
                }
            }
            catch (Exception) { }
            return r;
        }

        /// <summary>Estimate for a job source ("disk:N" or a file); null when the source cannot be found.</summary>
        public static SizeEstimate Estimate(string source, bool useVss, bool smart, int limitMs)
        {
            try
            {
                if (!Jobs.IsDisk(source)) return EstimateFile(source, limitMs);
                int n;
                if (!int.TryParse(source.Substring(5), out n)) return null;
                foreach (DiskInfo d in DiskEnumerator.List())
                    if (d.Number == n) return Estimate(d, useVss, smart, limitMs);
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>The used clusters of a live NTFS volume as disk byte ranges. False when its bitmap cannot be read.</summary>
        static bool VolumeRuns(VolumeInfo v, List<long[]> runs, ref long weight)
        {
            if (v.Name == null) return false;
            try
            {
                using (RawDevice vd = RawDevice.OpenRead(v.Name.TrimEnd('\\')))
                {
                    long cs, count;
                    byte[] bm = DiskSource.GetBitmap(vd, out cs, out count);
                    if (bm == null || cs <= 0) return false;
                    long maxClusters = v.Length / cs;
                    if (count > maxClusters) count = maxClusters;
                    long c = 0;
                    while (c < count)
                    {
                        if ((c & 7) == 0 && bm[c >> 3] == 0) { c += 8; continue; }
                        if ((bm[c >> 3] & (1 << (int)(c & 7))) == 0) { c++; continue; }
                        long start = c;
                        while (c < count && (bm[c >> 3] & (1 << (int)(c & 7))) != 0)
                        {
                            if ((c & 7) == 0 && bm[c >> 3] == 0xFF) c += 8; else c++;
                        }
                        if (c > count) c = count;
                        runs.Add(new long[] { v.Offset + start * cs, (c - start) * cs });
                        weight += (c - start) * cs;
                    }
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Compresses evenly spread pieces of the given byte ranges the way the image does and extrapolates to the weight.</summary>
        static void Sample(RawDevice dev, List<long[]> runs, long weight, int limitMs, SizeEstimate r)
        {
            long total = 0;
            long[] cum = new long[runs.Count];
            for (int i = 0; i < runs.Count; i++) { cum[i] = total; total += runs[i][1]; }
            if (total <= 0) return;
            int sector = Math.Max(512, dev.SectorSize);
            byte[] buf = new byte[SampleBytes];
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            long sampled = 0, stored = 0;
            int n = 0;
            for (int k = 0; k < SampleCount; k++)
            {
                if (sw.ElapsedMilliseconds > limitMs) break;
                long target = (long)((k + 0.5) * total / SampleCount);
                int idx = Array.BinarySearch(cum, target);
                if (idx < 0) idx = ~idx - 1;
                long start = runs[idx][0] + (target - cum[idx]) / 4096 * 4096;
                long end = runs[idx][0] + runs[idx][1];
                long len = Math.Min(SampleBytes, end - start) / sector * sector;
                if (len < sector) continue;
                try { dev.ReadAt(start, buf, 0, (int)len); }
                catch (Exception) { continue; }
                // An all-zero piece costs nothing in an image: the backup stores it as a run, not as data.
                if (!Engine.IsZero(buf, (int)len)) stored += ImageWriter.StoredSize(buf, (int)len, true);
                sampled += len;
                n++;
            }
            r.Samples = n;
            if (n == 0 || sampled == 0) return;
            double ratio = (double)stored / sampled;
            r.Compressed = (long)(weight * ratio * 1.002) + (4L << 20);
        }

        /// <summary>
        /// Free bytes for a new image at the given path, on the nearest existing folder of the path. An image that already has this
        /// name is not counted as free: it is kept until the new one is complete (see Engine.Backup). A leftover .partial file is,
        /// because the backup deletes it first. Returns false when Windows does not say (an unusual path, a network error).
        /// </summary>
        public static bool FreeFor(string imagePath, out long free, out string drive)
        {
            free = 0; drive = "";
            try
            {
                string full = Path.GetFullPath(imagePath);
                string root = Path.GetPathRoot(full);
                drive = root.TrimEnd('\\');
                string dir = Path.GetDirectoryName(full);
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) dir = root;
                long toCaller, total, totalFree;
                if (!Native.GetDiskFreeSpaceExW(dir, out toCaller, out total, out totalFree)) return false;
                free = toCaller;
                string partial = Engine.PartialPath(full);
                if (File.Exists(partial)) free += new FileInfo(partial).Length;
                // T24: so is a temporary file of rescue mode left behind by a crash (sparse: only what it really takes).
                string side = Engine.SidePath(full);
                if (File.Exists(side)) free += Math.Min(new FileInfo(side).Length, Native.AllocatedSize(side));
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// True when the image path is on the disk that is being backed up: by the physical disks under the path (this sees through
        /// subst, folder mount points and VHDs), and by drive letter as a fallback. When the disks cannot be told, only the letters count.
        /// </summary>
        public static bool IsOnDisk(DiskInfo d, string imagePath)
        {
            try
            {
                FileLocation.Where w = FileLocation.DisksOf(imagePath);
                if (w.Known && w.Disks.Contains(d.Number)) return true;
            }
            catch (Exception) { }
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(imagePath)).TrimEnd('\\').ToUpperInvariant();
                if (root.Length == 0) return false;
                foreach (VolumeInfo v in d.Volumes)
                    if ((" " + v.Letters.ToUpperInvariant() + " ").Contains(" " + root + " ")) return true;
            }
            catch (Exception) { }
            return false;
        }
    }
}
