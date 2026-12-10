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
        public bool IsSystem;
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

        public string Badge { get { return L.T("badge.system"); } }
        public Visibility BadgeVisibility { get { return IsSystem ? Visibility.Visible : Visibility.Collapsed; } }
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
            List<VolumeInfo> vols = ListVolumes();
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

                    byte[] query = new byte[12];
                    byte[] desc = new byte[1024];
                    int ret;
                    bool ok;
                    fixed (byte* pq = query, pd = desc)
                        ok = Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, pq, 12, pd, desc.Length, out ret, IntPtr.Zero);
                    if (ok)
                    {
                        string vendor = Ascii(desc, BitConverter.ToInt32(desc, 12));
                        string product = Ascii(desc, BitConverter.ToInt32(desc, 16));
                        d.Model = (vendor + " " + product).Trim();
                        d.Serial = Ascii(desc, BitConverter.ToInt32(desc, 24));
                        int bus = BitConverter.ToInt32(desc, 28);
                        if (bus > 0 && bus < BusNames.Length) d.Bus = BusNames[bus];
                    }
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
            return disks;
        }

        static string Ascii(byte[] b, int off)
        {
            if (off <= 0 || off >= b.Length) return "";
            int end = off;
            while (end < b.Length && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off).Trim();
        }

        static List<VolumeInfo> ListVolumes()
        {
            List<VolumeInfo> list = new List<VolumeInfo>();
            StringBuilder name = new StringBuilder(260);
            IntPtr find = Native.FindFirstVolumeW(name, name.Capacity);
            if (find == new IntPtr(-1)) return list;
            try
            {
                do
                {
                    string vol = name.ToString();
                    try { AddVolume(list, vol); } catch (Exception) { }
                }
                while (Native.FindNextVolumeW(find, name, name.Capacity));
            }
            finally { Native.FindVolumeClose(find); }
            return list;
        }

        static void AddVolume(List<VolumeInfo> list, string vol)
        {
            byte[] ext = new byte[8 + 24 * 16];
            using (SafeFileHandle h = Native.CreateFileW(vol.TrimEnd('\\'), 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return;
                if (!Native.IoctlOut(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, ext)) return;
            }
            int count = BitConverter.ToInt32(ext, 0);
            if (count < 1 || count > 16) return;

            string letters = "";
            char[] paths = new char[1024];
            int len;
            if (Native.GetVolumePathNamesForVolumeNameW(vol, paths, paths.Length, out len))
            {
                foreach (string p in new string(paths, 0, Math.Max(0, Math.Min(len, paths.Length))).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                    letters += (letters.Length > 0 ? " " : "") + p.TrimEnd('\\');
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
        }
    }

    /// <summary>Volume Shadow Copy snapshot created through WMI. Deleted on Dispose.</summary>
    internal sealed class ShadowCopy : IDisposable
    {
        public string Id;
        public string DevicePath;

        public static ShadowCopy Create(string volumeName)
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
                    using (ManagementObject mo = sc.Find())
                    {
                        if (mo == null) throw new IOException("VSS: snapshot not found");
                        sc.DevicePath = (string)mo["DeviceObject"];
                    }
                    return sc;
                }
            }
        }

        ManagementObject Find()
        {
            using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + Id + "'"))
                foreach (ManagementObject mo in q.Get()) return mo;
            return null;
        }

        public void Dispose()
        {
            if (Id == null) return;
            try
            {
                using (ManagementObject mo = Find())
                    if (mo != null) mo.Delete();
            }
            catch (Exception) { }
            Id = null;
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
            public VolumeInfo Vol;
            public SafeFileHandle Lock; // the volume is locked while it is read without a snapshot (its bitmap stays true)
        }

        RawDevice disk;
        readonly List<Region> regions = new List<Region>();
        readonly List<VolumeInfo> vols = new List<VolumeInfo>();
        public long Length;
        public int SectorSize = 512;
        public int DiskNumber = -1;
        public string Metadata = "";
        public string Style = "";       // partition style of a source disk: GPT, MBR or RAW
        public string Identity = "";    // stable identity for the rescue map (RescueSession)
        public string Description = ""; // model and serial (or size), for the rescue map header
        public bool RescueCapable;      // a physical disk (or, in test builds, a file with simulated faults): copied with the rescue strategy
        public bool Rescue;             // set by RescueJob: media errors are raised as MediaErrorException instead of being zero-filled
        public bool HasSerial;          // the identity names this very disk (a serial number, or a file path)
        public readonly List<string> Unlocked = new List<string>();    // volumes read live that could not be locked (see LockLive)
        public readonly List<string> Locked = new List<string>();      // volumes locked for the rest of the job
        public readonly List<string> Dropped = new List<string>();     // volumes whose snapshot was dropped during the job
        bool smart;
#if VERIFYTEST
        public long TestCancelAt = -1;  // test builds only: the job is cancelled when the first pass reaches this offset
#endif

        public List<VolumeInfo> Volumes { get { return vols; } }

        public long BadBytes
        {
            get
            {
                return disk.BadBytes;
            }
        }

        public static DiskSource OpenFile(string path)
        {
            DiskSource s = new DiskSource();
            s.disk = RawDevice.OpenRead(path);
            s.disk.Role = "source";
            s.Length = s.disk.Length;
            if (s.Length <= 0) { s.Dispose(); throw new IOException(L.T("err.empty")); }
            s.Metadata = "created=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\nhost=" + Environment.MachineName +
                         "\nmodel=" + Path.GetFileName(path) + "\nsize=" + s.Length + "\n";
            string full = Path.GetFullPath(path);
            s.Identity = "file|" + full + "|" + s.Length;
            s.Description = "file " + DiagLog.Clean(full) + ", size " + s.Length;
            s.HasSerial = true;
#if VERIFYTEST
            // Test builds only: a file source with simulated faults goes through the same rescue code as a disk.
            s.ApplyTestHooks();
            if (s.disk.Faults != null) s.RescueCapable = true;
#endif
            return s;
        }

#if VERIFYTEST
        /// <summary>Test builds only (build\test-engine.ps1, build\test-disks.ps1 -Rescue): simulated faults and cancel point from the environment.</summary>
        void ApplyTestHooks()
        {
            disk.Faults = TestFaults.FromEnvironment();
            if (disk.Faults != null) DiagLog.Info("test hook: simulated faults on the source: " + disk.Faults);
            string ca = Environment.GetEnvironmentVariable("DDUP_TEST_CANCEL");
            if (!string.IsNullOrEmpty(ca)) { TestCancelAt = long.Parse(ca, System.Globalization.CultureInfo.InvariantCulture); DiagLog.Info("test hook: the job is cancelled at offset " + TestCancelAt); }
        }
#endif

        /// <summary>
        /// Opens a disk as a source. useVss: NTFS volumes are read from snapshots (smart: their free clusters are skipped).
        /// live (no snapshots because the disk's health is bad): every NTFS volume is locked if Windows allows it, so it cannot
        /// change during the copy (smart: its free clusters are then skipped); a volume that cannot be locked is copied whole.
        /// </summary>
        public static DiskSource OpenDisk(DiskInfo d, bool useVss, bool smart, Action<string> log, bool live)
        {
            DiskSource s = new DiskSource();
            try
            {
                s.smart = smart;
                s.HasSerial = d.Serial.Length > 0;
                s.DiskNumber = d.Number;
                s.disk = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);
                s.disk.Role = "source";
                s.disk.WatchLoss = true;
#if VERIFYTEST
                s.ApplyTestHooks();
#endif
                s.Length = s.disk.Length;
                s.SectorSize = s.disk.SectorSize;
                s.RescueCapable = true;
                s.Identity = RescueSession.DiskIdentity(d);
                s.Description = RescueSession.DiskText(d);
                s.vols.AddRange(d.Volumes);
                // Before this job creates snapshots or takes locks (both write to the volumes): what a stopped copy is compared with.
                s.openMarkers = SourceMarkers.Query(d.Volumes, null);

                StringBuilder meta = new StringBuilder();
                meta.Append("created=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');
                meta.Append("host=").Append(Environment.MachineName).Append('\n');
                meta.Append("model=").Append(d.Model).Append('\n');
                meta.Append("serial=").Append(d.Serial).Append('\n');
                meta.Append("size=").Append(s.Length).Append('\n');
                s.Style = DetectStyle(s.disk, s.SectorSize);
                meta.Append("style=").Append(s.Style).Append('\n');

                foreach (VolumeInfo v in d.Volumes)
                {
                    bool snap = false;
                    if (useVss && v.SingleExtent && v.FileSystem == "NTFS" && v.Offset + v.Length <= s.Length)
                    {
                        Region r = new Region();
                        try
                        {
                            log(L.F("log.vss", VolLabel(v)));
                            r.Shadow = ShadowCopy.Create(v.Name);
                            r.Dev = RawDevice.OpenRead(r.Shadow.DevicePath);
                            r.Dev.Role = "source snapshot of " + VolLabel(v);
#if VERIFYTEST
                            if (s.disk.Faults != null) r.Dev.Faults = s.disk.Faults.View(v.Offset);    // a failed snapshot read falls back to the disk, where the fault is judged
#endif
                            // Lets reads reach the sectors after the last cluster (the NTFS backup boot sector).
                            Native.Ioctl(r.Dev.Handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO);
                            r.Start = v.Offset;
                            r.Length = Math.Min(v.Length, r.Dev.Length);
                            r.Vol = v;
                            if (smart) LoadBitmap(r, r.Dev.Handle, v, log);
                            s.regions.Add(r);
                            snap = true;
                        }
                        catch (Exception ex)
                        {
                            if (r.Dev != null) r.Dev.Dispose();
                            if (r.Shadow != null) r.Shadow.Dispose();
                            log(L.F("log.vssfail", VolLabel(v), ex.Message));
                        }
                    }
                    else if (live && v.SingleExtent && v.FileSystem == "NTFS" && v.Offset + v.Length <= s.Length)
                    {
                        // No snapshot (bad health): the disk is read directly. Only a locked volume stays as it is, so only then
                        // its allocation map can be trusted for the whole job.
                        Region r = new Region();
                        r.Start = v.Offset;
                        r.Length = v.Length;
                        r.Vol = v;
                        if (s.LockLive(r, smart, log)) { s.regions.Add(r); s.Locked.Add(VolLabel(v)); }
                        else s.Unlocked.Add(VolLabel(v));
                    }
                    meta.Append("volume=").Append(v.Letters).Append('|').Append(v.FileSystem).Append('|').Append(v.Label.Replace('|', ' ').Replace('\n', ' '))
                        .Append('|').Append(v.Offset).Append('|').Append(v.Length).Append('|').Append(snap ? "vss" : "raw").Append('\n');
                }
                s.regions.Sort(delegate(Region a, Region b) { return a.Start.CompareTo(b.Start); });
                if (s.Locked.Count > 0) log(L.F("log.rescue.locked", string.Join(", ", s.Locked.ToArray())));
                if (s.Unlocked.Count > 0) log(L.F("log.rescue.inuse", string.Join(", ", s.Unlocked.ToArray())));
                s.Metadata = meta.ToString();
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        /// <summary>Reads the volume's allocation bitmap into the region. Without it (any error, a damaged $Bitmap included) the volume counts as all in use.</summary>
        static bool LoadBitmap(Region r, SafeFileHandle dev, VolumeInfo v, Action<string> log)
        {
            r.Bitmap = null;
            try { r.Bitmap = GetBitmap(dev, out r.ClusterSize, out r.ClusterCount); }
            catch (Exception) { r.Bitmap = null; }
            if (r.Bitmap == null)
            {
                DiagLog.Warn("source volume " + VolLabel(v) + ": the allocation bitmap could not be read; the whole volume is treated as in use and copied");
                return false;
            }
            long used = 0;
            for (long c = 0; c < r.ClusterCount; c++)
                if ((r.Bitmap[c >> 3] & (1 << (int)(c & 7))) != 0) used++;
            log(L.F("log.used", VolLabel(v), Fmt.Size(used * r.ClusterSize), Fmt.Size(r.Length)));
            return true;
        }

        /// <summary>Volume holding a disk offset, for the list of unreadable areas: letter (or label) and file system; "" outside volumes.</summary>
        public string Where(long offset)
        {
            foreach (VolumeInfo v in vols)
                if (offset >= v.Offset && offset < v.Offset + v.Length) return VolLabel(v) + (v.FileSystem.Length > 0 ? " " + v.FileSystem : "");
            return "";
        }

#if VERIFYTEST
        /// <summary>Test builds only: the read counters of the "test hook: source reads" line start from here.</summary>
        public void ResetTestCounters() { if (disk.Faults != null) disk.Faults.ResetCounters(); }
#endif

        /// <summary>
        /// A stopped job: deletes its snapshots now (nothing is read any more), so the change markers saved with the map are
        /// taken after the snapshot store on the volumes has been cleaned up. Never throws.
        /// </summary>
        public void ReleaseSnapshots()
        {
            foreach (Region r in regions)
            {
                try { if (r.Dev != null) r.Dev.Dispose(); } catch (Exception) { }
                try { if (r.Shadow != null) r.Shadow.Dispose(); } catch (Exception) { }
                r.Dev = null; r.Shadow = null;
            }
        }

        string openMarkers = "";

        /// <summary>The change markers as the source was opened, before this job's snapshots and locks.</summary>
        public string OpenMarkers
        {
            get
            {
#if VERIFYTEST
                string t = SourceMarkers.TestMarker();
                if (t != null && DiskNumber < 0) return t;
#endif
                return openMarkers;
            }
        }

        /// <summary>Change markers of this source's NTFS volumes now (see SourceMarkers); a locked volume is queried through its lock.</summary>
        public string ChangeMarkers()
        {
#if VERIFYTEST
            string t = SourceMarkers.TestMarker();
            if (t != null && DiskNumber < 0) return t;
#endif
            return SourceMarkers.Query(vols, delegate(VolumeInfo v)
            {
                foreach (Region r in regions) if (r.Vol != null && r.Lock != null && r.Vol.Name == v.Name) return r.Lock;
                return null;
            });
        }

        /// <summary>True when the path lies on a volume of this source disk (never for a file source).</summary>
        public bool Holds(string path) { return RescueSession.OnDisk(vols, path); }

        /// <summary>Free bytes (per the allocation bitmaps) in [from, to).</summary>
        public long FreeBytes(long from, long to)
        {
            long free = 0;
            foreach (Region r in regions)
            {
                if (r.Bitmap == null) continue;
                long pos = Math.Max(from, r.Start), b = Math.Min(to, r.Start + r.Length);
                while (pos < b)
                {
                    bool used;
                    long run = Run(r, pos - r.Start, b - pos, out used);
                    if (!used) free += run;
                    pos += run;
                }
            }
            return free;
        }

        /// <summary>Bytes in whole, aligned 64 KiB blocks that are free per the allocation bitmaps, in [from, to).</summary>
        public long FreeBlocks(long from, long to)
        {
            const long B = 65536;
            long free = 0;
            foreach (Region r in regions)
            {
                if (r.Bitmap == null) continue;
                long pos = Math.Max(from, r.Start), b = Math.Min(to, r.Start + r.Length);
                while (pos < b)
                {
                    bool used;
                    long run = Run(r, pos - r.Start, b - pos, out used);
                    if (!used)
                    {
                        long a0 = (pos + B - 1) / B * B, a1 = (pos + run) / B * B;
                        if (a1 > a0) free += a1 - a0;
                    }
                    pos += run;
                }
            }
            return free;
        }

        /// <summary>
        /// The parts of [from, to) that may hold data now: { start, end }, merged. Everything outside a volume with a current
        /// allocation bitmap counts as in use.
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
                long a = pos, b;
                bool used = true;
                if (r == null) b = next;
                else if (r.Bitmap == null) b = Math.Min(to, r.Start + r.Length);
                else b = pos + Run(r, pos - r.Start, Math.Min(to, r.Start + r.Length) - pos, out used);
                if (used)
                {
                    if (res.Count > 0 && res[res.Count - 1][1] == a) res[res.Count - 1][1] = b;
                    else res.Add(new long[] { a, b });
                }
                pos = b;
            }
            return res;
        }

        /// <summary>
        /// After the first media error: snapshots are deleted (copy-on-write would keep writing to the failing disk) and the
        /// disk is read directly. Each such volume is then locked if Windows allows it (its bitmap is read again and stays
        /// true); a volume that cannot be locked loses its bitmap (everything in it is copied from now on) and is listed in
        /// Unlocked. Returns whether any snapshot was in use.
        /// </summary>
        public bool DropSnapshots()
        {
            bool any = false;
            foreach (Region r in regions)
            {
                if (r.Dev == null && r.Shadow == null) continue;
                any = true;
                try { if (r.Dev != null) r.Dev.Dispose(); } catch (Exception) { }
                try { if (r.Shadow != null) r.Shadow.Dispose(); } catch (Exception) { }
                r.Dev = null; r.Shadow = null;
                if (r.Vol == null) continue;
                Dropped.Add(VolLabel(r.Vol));
                if (LockLive(r, r.Bitmap != null, delegate(string s) { DiagLog.Info(s); })) Locked.Add(VolLabel(r.Vol));
                else
                {
                    r.Bitmap = null;
                    Unlocked.Add(VolLabel(r.Vol));
                }
            }
            if (any) DiagLog.Warn("source: media error on the disk: snapshots deleted (they write to the disk being copied); from now on the disk is read directly" +
                                  (Unlocked.Count > 0 ? "; not lockable, copied whole from now on: " + string.Join(", ", Unlocked.ToArray()) : ""));
            return any;
        }

        /// <summary>
        /// Locks a volume that is read without a snapshot, so it cannot change during the job (the lock is held until Dispose).
        /// Fails, as it should, for the system volume and any volume with open files (page file, logs, the image). With
        /// smart, the allocation bitmap is read again through the locked handle. Never throws.
        /// </summary>
        bool LockLive(Region r, bool withBitmap, Action<string> log)
        {
            SafeFileHandle h = null;
            try
            {
                h = Native.CreateFileW(r.Vol.Name.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { DiagLog.Warn("source volume " + VolLabel(r.Vol) + ": cannot be opened for locking (error " + Marshal.GetLastWin32Error() + ")"); h.Dispose(); return false; }
                if (!Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME))
                {
                    DiagLog.Warn("source volume " + VolLabel(r.Vol) + ": cannot be locked (error " + Marshal.GetLastWin32Error() + "), it is in use");
                    h.Dispose();
                    return false;
                }
                r.Lock = h;
                DiagLog.Info("source volume " + VolLabel(r.Vol) + ": locked for the rest of the job (read without a snapshot)");
                if (withBitmap) LoadBitmap(r, h, r.Vol, log);
                else r.Bitmap = null;
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Warn("source volume " + VolLabel(r.Vol) + ": lock failed: " + ex.Message);
                if (h != null && r.Lock != h) h.Dispose();
                return r.Lock != null;
            }
        }

        static string VolLabel(VolumeInfo v)
        {
            return v.Letters.Length > 0 ? v.Letters : (v.Label.Length > 0 ? v.Label : Fmt.Size(v.Length));
        }

        /// <summary>GPT, MBR or RAW, from the first sectors of a disk. Never throws.</summary>
        internal static string DetectStyle(RawDevice disk, int sectorSize)
        {
            try
            {
                int n = Math.Max(sectorSize * 2, 4096);
                byte[] b = new byte[n];
                disk.ReadAt(0, b, 0, n);
                if (Encoding.ASCII.GetString(b, sectorSize, 8) == "EFI PART") return "GPT";
                if (b[510] == 0x55 && b[511] == 0xAA) return "MBR";
            }
            catch (Exception) { }
            return "RAW";
        }

        static byte[] GetBitmap(SafeFileHandle dev, out long clusterSize, out long clusterCount)
        {
            clusterSize = 0; clusterCount = 0;
            byte[] nt = new byte[128];
            if (!Native.IoctlOut(dev, Native.FSCTL_GET_NTFS_VOLUME_DATA, nt)) return null;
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
                bool ok = Native.DeviceIoControl(dev, Native.FSCTL_GET_VOLUME_BITMAP, (byte*)&start, 8, (byte*)mem, (int)size, out ret, IntPtr.Zero);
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

        /// <summary>Fills buf with len bytes from the given disk offset. Returns false (and reads nothing) when the whole range is free space.</summary>
        public bool ReadChunk(long offset, byte[] buf, int len)
        {
            return ReadSpan(offset, buf, 0, len);
        }

        /// <summary>ReadChunk into buf at bufOffset. In rescue mode a media error throws MediaErrorException (buf is then undefined).</summary>
        public bool ReadSpan(long offset, byte[] buf, int bufOffset, int len)
        {
            long pos = offset, end = offset + len;
            bool any = false;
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

        void DiskRead(long pos, byte[] buf, int bo, int n)
        {
            if (Rescue) disk.ReadAtStrict(pos, buf, bo, n);
            else disk.ReadAtTolerant(pos, buf, bo, n);
        }

        /// <summary>Reads from the snapshot; whatever the snapshot refuses to return is taken from the disk itself.</summary>
        void ReadRegion(Region r, long volOff, byte[] buf, int bo, int count)
        {
            if (r.Dev == null) { DiskRead(r.Start + volOff, buf, bo, count); return; }      // no snapshot (any more)
            try { r.Dev.ReadAt(volOff, buf, bo, count); return; }
            catch (Win32Exception) { }
            catch (EndOfStreamException) { }
            if (Rescue)
            {
                // The disk itself decides: a media error there is left for later by the rescue copy (which then drops the snapshots).
                DiagLog.Warn(r.Dev.Role + ": read of " + count + " bytes at volume offset " + volOff + " failed; reading the disk itself");
                DiskRead(r.Start + volOff, buf, bo, count);
                return;
            }
            DiagLog.Warn(r.Dev.Role + ": read of " + count + " bytes at volume offset " + volOff + " failed; retrying in 64 KiB pieces, failed pieces are read from the disk itself");
            const int Piece = 65536;
            for (int o = 0; o < count; o += Piece)
            {
                int n = Math.Min(Piece, count - o);
                try { r.Dev.ReadAt(volOff + o, buf, bo + o, n); }
                catch (Exception) { disk.ReadAtTolerant(r.Start + volOff + o, buf, bo + o, n); }
            }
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
                if (r.Lock != null) { try { r.Lock.Dispose(); } catch (Exception) { } r.Lock = null; }      // closing the handle unlocks the volume
            }
            regions.Clear();
            if (disk != null) { disk.Dispose(); disk = null; }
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

        static byte[] MakeGpt(byte[] first, int len, int S, byte[] ent, byte[] diskGuid, long T, int entSectors, long lastUsable, int headerSize, out byte[] backup)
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
        bool deferFirst, grow, plain;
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

        public static DiskTarget OpenFile(string path, long length)
        {
            DiskTarget t = new DiskTarget();
            t.dev = RawDevice.OpenWrite(path, length);
            t.dev.Role = "target";
            t.Length = length;
#if VERIFYTEST
            t.dev.TFaults = TestTargetFaults.FromEnvironment();
            if (t.dev.TFaults != null) DiagLog.Info("test hook: simulated target faults: " + t.dev.TFaults);
#endif
            return t;
        }

        public int SectorSize { get { return dev.SectorSize; } }

        /// <summary>
        /// Rescue copy to a file: the first chunk is held back and written last, as on a disk, so a stopped copy never holds
        /// the source's partition table (and a resume check can rely on the start of the target).
        /// </summary>
        public void DeferFirst()
        {
            if (deferFirst) return;
            deferFirst = true;
            if (sourceSize == 0) sourceSize = Length;
            if (log == null) log = delegate(string s) { DiagLog.Info(s); };
        }

        /// <summary>Set when Complete starts: from here on sector 0 (the rescue token) is being replaced by the real table.</summary>
        public bool Completing;

        /// <summary>
        /// Rescue copy: marks the target as a copy in progress by writing a sector at offset 0 (the first chunk, with the real
        /// partition table, replaces it at the very end). The sector has no boot signature and no table, so neither Windows
        /// nor firmware takes a stopped copy for a valid disk. The caller confirms it with Flush (RescueSession.TryConfirm).
        /// </summary>
        public void WriteToken(byte[] sector)
        {
            dev.WriteAt(0, sector, 0, sector.Length);
        }

        /// <summary>Makes everything written so far durable; throws when the target cannot confirm it.</summary>
        public void Flush() { dev.FlushStrict(); }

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
            dev.ReadAt(at, b, 0, len);
            return b;
        }

        public static DiskTarget OpenDisk(DiskInfo d, long sourceSize, bool grow, Action<string> log)
        {
            DiskTarget t = new DiskTarget();
            try
            {
                t.log = log; t.diskNumber = d.Number; t.sourceSize = sourceSize; t.grow = grow;
                int n = t.LockVolumes(d);
                if (n > 0) log(L.F("log.dismount", n));
                t.dev = RawDevice.OpenWrite(@"\\.\PhysicalDrive" + d.Number, 0);
                t.dev.Role = "target";
                t.dev.WatchLoss = true;
                t.Length = t.dev.Length;
                DiagLog.Info("target partition style before the job: " + DiskSource.DetectStyle(t.dev, t.dev.SectorSize) + ", sector " + t.dev.SectorSize + " bytes");
                t.dev.Ioctl(Native.IOCTL_DISK_DELETE_DRIVE_LAYOUT, "IOCTL_DISK_DELETE_DRIVE_LAYOUT");
                t.dev.Ioctl(Native.IOCTL_DISK_UPDATE_PROPERTIES, "IOCTL_DISK_UPDATE_PROPERTIES");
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
                for (int i = 0; i < 5; i++)
                {
                    if (Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME)) break;
                    Thread.Sleep(300);
                }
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
            if (deferFirst && offset == 0)
            {
                // The chunk holding the partition table goes last, so Windows never sees a half-written disk as valid.
                first = new byte[len];
                Buffer.BlockCopy(buf, 0, first, 0, len);
                firstLen = len;
                headLen = len;
                if (Length > sourceSize && !plain)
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
        /// Rescue copy, the start of the source could not be read in the first pass: the disk is written sector for sector,
        /// without a partition plan (no growing, the backup GPT stays where the source had it). Must be called before any
        /// write except the first chunk, which is then handed over last, as usual.
        /// </summary>
        public void PlainCopy()
        {
            if (!plain) DiagLog.Warn("target: plain sector copy (the source's partition table area was unreadable in the first pass): no partition plan, no growing");
            plain = true;
        }

        /// <summary>Rescue copy: a piece of the source at any offset after the first chunk (shifted or dropped as the plan says).</summary>
        public void WriteRange(long offset, byte[] buf, int bufOff, int len)
        {
            Put(offset, buf, bufOff, len, false);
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
                dev.WriteAt(t, first, t, firstLen - t);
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

        /// <summary>Turns on read-back verification. Must be called before the first write.</summary>
        public void EnableVerify()
        {
            if (check == null) check = new WriteCheck();
        }

        /// <summary>Writes a piece of the source layout, shifted or dropped where the partition plan says so.</summary>
        void Put(long offset, byte[] buf, int bufOff, int len, bool zero)
        {
            while (len > 0)
            {
                long delta = 0, stop = offset + len;
                bool drop = false;
                if (plan != null)
                {
                    if (plan.DropFrom >= 0)
                    {
                        if (offset >= plan.DropFrom) drop = true;
                        else if (stop > plan.DropFrom) stop = plan.DropFrom;
                    }
                    // Each step ends at the drop point and at every boundary of a move, so a step lies wholly inside one move
                    // or outside all of them, whatever the order of the moves; a move overrides the drop.
                    foreach (long[] m in plan.Moves)
                    {
                        if (offset >= m[0] && offset < m[1]) { delta = m[2]; drop = false; if (stop > m[1]) stop = m[1]; break; }
                        if (m[0] > offset && m[0] < stop) stop = m[0];
                    }
                }
                int n = (int)(stop - offset);
                if (!drop)
                {
                    dev.WriteAt(offset + delta, zero ? zeros : buf, zero ? 0 : bufOff, n);
                    if (check != null) check.Add(offset + delta, zero ? null : buf, bufOff, n);
                }
                offset += n; bufOff += n; len -= n;
            }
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
            if (backup != null) dev.WriteAt(plan.BackupOffset, backup, 0, backup.Length);
            dev.WriteAt(0, firstChunk, 0, len);
            dev.Flush();
            if (dev.IsDevice) dev.Ioctl(Native.IOCTL_DISK_UPDATE_PROPERTIES, "IOCTL_DISK_UPDATE_PROPERTIES");
        }

        public void Complete()
        {
            Completing = true;
            // headLen is the whole first chunk, except with verification, where the part after the table is already written.
            if (first == null || plan == null)
            {
                if (first != null) dev.WriteAt(0, first, 0, headLen);
                dev.Flush();
                if (dev.IsDevice) dev.Ioctl(Native.IOCTL_DISK_UPDATE_PROPERTIES, "IOCTL_DISK_UPDATE_PROPERTIES");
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
            DiagLog.Info("reading the target back: " + total + " bytes");
            long done = check.Verify(dev, ctx, total);
            Complete();
            if (headBytes > 0) { WriteCheck.Compare(dev, 0, head, headBytes); done += headBytes; ctx.Report(done, total); }
            if (backup != null) { WriteCheck.Compare(dev, plan.BackupOffset, backup, backup.Length); done += backup.Length; }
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
                if (ex is Win32Exception || ex is EndOfStreamException) throw new IOException(L.F("err.verifyread", off, ex.Message));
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
}
