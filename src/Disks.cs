using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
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

    public sealed class DiskInfo
    {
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
        }

        RawDevice disk;
        readonly List<Region> regions = new List<Region>();
        public long Length;
        public int SectorSize = 512;
        public int DiskNumber = -1;
        public string Metadata = "";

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
            s.Length = s.disk.Length;
            if (s.Length <= 0) { s.Dispose(); throw new IOException(L.T("err.empty")); }
            s.Metadata = "created=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\nhost=" + Environment.MachineName +
                         "\nmodel=" + Path.GetFileName(path) + "\nsize=" + s.Length + "\n";
            return s;
        }

        public static DiskSource OpenDisk(DiskInfo d, bool useVss, bool smart, Action<string> log)
        {
            DiskSource s = new DiskSource();
            try
            {
                s.DiskNumber = d.Number;
                s.disk = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);
                s.Length = s.disk.Length;
                s.SectorSize = s.disk.SectorSize;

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
                    if (useVss && v.SingleExtent && v.FileSystem == "NTFS" && v.Offset + v.Length <= s.Length)
                    {
                        Region r = new Region();
                        try
                        {
                            log(L.F("log.vss", VolLabel(v)));
                            r.Shadow = ShadowCopy.Create(v.Name);
                            r.Dev = RawDevice.OpenRead(r.Shadow.DevicePath);
                            // Lets reads reach the sectors after the last cluster (the NTFS backup boot sector).
                            Native.Ioctl(r.Dev.Handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO);
                            r.Start = v.Offset;
                            r.Length = Math.Min(v.Length, r.Dev.Length);
                            if (smart)
                            {
                                r.Bitmap = GetBitmap(r.Dev, out r.ClusterSize, out r.ClusterCount);
                                if (r.Bitmap != null)
                                {
                                    long used = 0;
                                    for (long c = 0; c < r.ClusterCount; c++)
                                        if ((r.Bitmap[c >> 3] & (1 << (int)(c & 7))) != 0) used++;
                                    log(L.F("log.used", VolLabel(v), Fmt.Size(used * r.ClusterSize), Fmt.Size(r.Length)));
                                }
                            }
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

        static byte[] GetBitmap(RawDevice dev, out long clusterSize, out long clusterCount)
        {
            clusterSize = 0; clusterCount = 0;
            byte[] nt = new byte[128];
            if (!Native.IoctlOut(dev.Handle, Native.FSCTL_GET_NTFS_VOLUME_DATA, nt)) return null;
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
                bool ok = Native.DeviceIoControl(dev.Handle, Native.FSCTL_GET_VOLUME_BITMAP, (byte*)&start, 8, (byte*)mem, (int)size, out ret, IntPtr.Zero);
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
                int bo = (int)(pos - offset);
                if (r == null)
                {
                    disk.ReadAtTolerant(pos, buf, bo, (int)(next - pos));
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
                    bo = (int)(pos - offset);
                    if (used) { ReadRegion(r, pos - r.Start, buf, bo, (int)run); any = true; }
                    else Array.Clear(buf, bo, (int)run);
                    pos += run;
                }
            }
            return any;
        }

        /// <summary>Reads from the snapshot; whatever the snapshot refuses to return is taken from the disk itself.</summary>
        void ReadRegion(Region r, long volOff, byte[] buf, int bo, int count)
        {
            try { r.Dev.ReadAt(volOff, buf, bo, count); return; }
            catch (Win32Exception) { }
            catch (EndOfStreamException) { }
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
            }
            regions.Clear();
            if (disk != null) { disk.Dispose(); disk = null; }
        }
    }

    /// <summary>A disk (or a raw file) as a write target. Disks are dismounted and their partition table is written last.</summary>
    internal sealed class DiskTarget : IDisposable
    {
        RawDevice dev;
        readonly List<SafeFileHandle> locks = new List<SafeFileHandle>();
        bool deferFirst;
        byte[] first;
        int firstLen;
        byte[] zeros;
        public long Length;

        public static DiskTarget OpenFile(string path, long length)
        {
            DiskTarget t = new DiskTarget();
            t.dev = RawDevice.OpenWrite(path, length);
            t.Length = length;
            return t;
        }

        public static DiskTarget OpenDisk(DiskInfo d, Action<string> log)
        {
            DiskTarget t = new DiskTarget();
            try
            {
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
                    t.locks.Add(h);
                }
                if (d.Volumes.Count > 0) log(L.F("log.dismount", d.Volumes.Count));
                t.dev = RawDevice.OpenWrite(@"\\.\PhysicalDrive" + d.Number, 0);
                t.Length = t.dev.Length;
                Native.Ioctl(t.dev.Handle, Native.IOCTL_DISK_DELETE_DRIVE_LAYOUT);
                Native.Ioctl(t.dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES);
                t.deferFirst = true;
                return t;
            }
            catch { t.Dispose(); throw; }
        }

        public void Write(long offset, byte[] buf, int len)
        {
            if (deferFirst && offset == 0)
            {
                // The chunk holding the partition table goes last, so Windows never sees a half-written disk as valid.
                first = new byte[len];
                Buffer.BlockCopy(buf, 0, first, 0, len);
                firstLen = len;
                return;
            }
            dev.WriteAt(offset, buf, 0, len);
        }

        public void WriteZeros(long offset, long len)
        {
            if (zeros == null) zeros = new byte[1 << 20];
            while (len > 0)
            {
                int n = (int)Math.Min(len, zeros.Length);
                dev.WriteAt(offset, zeros, 0, n);
                offset += n; len -= n;
            }
        }

        public void Complete()
        {
            if (first != null) dev.WriteAt(0, first, 0, firstLen);
            dev.Flush();
            if (dev.IsDevice) Native.Ioctl(dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES);
        }

        public void Dispose()
        {
            if (dev != null) { dev.Dispose(); dev = null; }
            foreach (SafeFileHandle h in locks) h.Dispose();
            locks.Clear();
        }
    }
}
