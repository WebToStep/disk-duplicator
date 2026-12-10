using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    /// <summary>
    /// What the user saw of a disk when choosing it: serial number, size, model and bus. A disk number alone is not enough,
    /// because numbers shift when USB disks are swapped or a dock re-enumerates.
    /// </summary>
    internal sealed class DiskIdentity
    {
        public string Serial = "", Model = "", Bus = "";
        public long Size;

        public static DiskIdentity Of(DiskInfo d)
        {
            if (d == null) return null;
            DiskIdentity i = new DiskIdentity();
            i.Serial = Norm(d.Serial); i.Model = Norm(d.Model); i.Bus = Norm(d.Bus); i.Size = d.Size;
            return i;
        }

        static string Norm(string s) { return (s ?? "").Trim(); }

        /// <summary>
        /// True when <paramref name="actual"/> is the disk described by <paramref name="expected"/>. The size must be equal and the model
        /// too (ignoring case). The serial number decides when either side has one: one side without a serial is not a match.
        /// Disks that report no serial at all are matched by size and model only; this is weaker (two disks of the same model and
        /// size cannot be told apart), so the caller should also keep the disk number for them.
        /// The bus is compared only when both sides know it.
        /// </summary>
        public static bool Matches(DiskIdentity expected, DiskIdentity actual)
        {
            if (expected == null || actual == null) return false;
            if (expected.Size <= 0 || expected.Size != actual.Size) return false;
            string es = Norm(expected.Serial), a = Norm(actual.Serial);
            if ((es.Length > 0 || a.Length > 0) && !string.Equals(es, a, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(Norm(expected.Model), Norm(actual.Model), StringComparison.OrdinalIgnoreCase)) return false;
            string eb = Norm(expected.Bus), ab = Norm(actual.Bus);
            if (eb.Length > 0 && ab.Length > 0 && !string.Equals(eb, ab, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>
        /// The check on an opened disk handle. The size is taken from the drive geometry (as the disk list does) and, if that differs,
        /// from IOCTL_DISK_GET_LENGTH_INFO (<paramref name="lengthInfo"/>); either must equal the expected size.
        /// </summary>
        public static bool MatchesHandle(DiskIdentity expected, DiskInfo onHandle, long lengthInfo)
        {
            DiskIdentity a = Of(onHandle);
            if (Matches(expected, a)) return true;
            if (lengthInfo > 0 && lengthInfo != a.Size) { a.Size = lengthInfo; return Matches(expected, a); }
            return false;
        }

        /// <summary>Same physical disk, for keeping the selection in the list: identity match, and for disks without a serial also the same number.</summary>
        public static bool SameDisk(DiskInfo a, DiskInfo b)
        {
            if (a == null || b == null) return false;
            DiskIdentity x = Of(a);
            if (!Matches(x, Of(b))) return false;
            return x.Serial.Length > 0 || a.Number == b.Number;
        }

        public static string Describe(DiskInfo d)
        {
            string m = Norm(d.Model);
            return (m.Length > 0 ? m : "—") + ", " + Fmt.Size(d.Size);
        }

        /// <summary>The refusal when the disk under a number is not the one that was chosen; <paramref name="now"/> null: no disk there.</summary>
        public static string ChangedMessage(int number, DiskInfo now)
        {
            if (now == null || now.Size <= 0) return L.F("err.diskgone", number);
            return L.F("err.diskchanged", number, Describe(now));
        }

        /// <summary>
        /// Null when a target with <paramref name="target"/>-byte logical sectors can take data made with <paramref name="source"/>-byte
        /// sectors; otherwise the refusal. source 0: nothing to compare (a raw file source); below 0: unknown, refused.
        /// </summary>
        public static string SectorProblem(int source, int target)
        {
            if (source == 0) return null;
            if (source < 0 || target <= 0) return L.T("err.sector.unknown");
            if (source == target) return null;
            return L.F("err.sector", source, target);
        }

        /// <summary>Logical sector size stored in an image header; -1 when it cannot be read (the restore itself then reports why).</summary>
        public static int ImageSectorSize(string imagePath)
        {
            try
            {
                using (FileStream fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] b = new byte[ImageHeader.Size];
                    int got = 0;
                    while (got < b.Length)
                    {
                        int n = fs.Read(b, got, b.Length - got);
                        if (n <= 0) return -1;
                        got += n;
                    }
                    return ImageHeader.Parse(b).SectorSize;
                }
            }
            catch (Exception) { return -1; }
        }

#if VERIFYTEST
        /// <summary>Test builds only: a file target pretends to have this logical sector size (DDUP_TEST_TARGET_SECTOR), 0 = off.</summary>
        public static int TestTargetSector
        {
            get
            {
                int v;
                string s = Environment.GetEnvironmentVariable("DDUP_TEST_TARGET_SECTOR");
                return s != null && int.TryParse(s, out v) ? v : 0;
            }
        }

        static DiskIdentity Id(string serial, long size, string model, string bus)
        {
            DiskIdentity i = new DiskIdentity();
            i.Serial = serial; i.Size = size; i.Model = model; i.Bus = bus;
            return i;
        }

        /// <summary>Test builds only: the identity rules on made-up disks. Returns 0 when all pass.</summary>
        public static int SelfTest(Action<string> log)
        {
            const long G = 1L << 30;
            object[][] cases = new object[][]
            {
                new object[] { "same disk", Id("S123", 500 * G, "Samsung T7", "USB"), Id("S123", 500 * G, "Samsung T7", "USB"), true },
                new object[] { "serial case and spaces", Id(" s123 ", 500 * G, "samsung t7", "USB"), Id("S123", 500 * G, "Samsung T7", "USB"), true },
                new object[] { "other serial", Id("S123", 500 * G, "Samsung T7", "USB"), Id("S999", 500 * G, "Samsung T7", "USB"), false },
                new object[] { "other size", Id("S123", 500 * G, "Samsung T7", "USB"), Id("S123", 1000 * G, "Samsung T7", "USB"), false },
                new object[] { "other model", Id("S123", 500 * G, "Samsung T7", "USB"), Id("S123", 500 * G, "WD Elements", "USB"), false },
                new object[] { "other bus", Id("S123", 500 * G, "Samsung T7", "USB"), Id("S123", 500 * G, "Samsung T7", "SATA"), false },
                new object[] { "bus unknown on one side", Id("S123", 500 * G, "Samsung T7", ""), Id("S123", 500 * G, "Samsung T7", "USB"), true },
                new object[] { "no serial, same size and model", Id("", 32 * G, "Generic Flash", "USB"), Id("", 32 * G, "Generic Flash", "USB"), true },
                new object[] { "no serial, other size", Id("", 32 * G, "Generic Flash", "USB"), Id("", 64 * G, "Generic Flash", "USB"), false },
                new object[] { "no serial, other model", Id("", 32 * G, "Generic Flash", "USB"), Id("", 32 * G, "Kingston", "USB"), false },
                new object[] { "serial expected, none now", Id("S123", 500 * G, "Samsung T7", "USB"), Id("", 500 * G, "Samsung T7", "USB"), false },
                new object[] { "no serial expected, one now", Id("", 500 * G, "Samsung T7", "USB"), Id("S123", 500 * G, "Samsung T7", "USB"), false },
                new object[] { "expected size unknown", Id("S123", 0, "Samsung T7", "USB"), Id("S123", 0, "Samsung T7", "USB"), false },
                new object[] { "nothing expected", null, Id("S123", 500 * G, "Samsung T7", "USB"), false },
            };
            string failed = null;
            foreach (object[] c in cases)
            {
                bool got = Matches((DiskIdentity)c[1], (DiskIdentity)c[2]);
                log("identity " + c[0] + ": " + got);
                if (got != (bool)c[3] && failed == null) failed = "selftest FAILED: identity " + c[0] + " expected " + c[3];
            }

            DiskInfo onHandle = new DiskInfo();
            onHandle.Serial = "S123"; onHandle.Model = "Samsung T7"; onHandle.Bus = "USB"; onHandle.Size = 500 * G - 4096;
            bool viaLength = MatchesHandle(Id("S123", 500 * G, "Samsung T7", "USB"), onHandle, 500 * G);
            log("identity on handle, size from length info: " + viaLength);
            if (!viaLength && failed == null) failed = "selftest FAILED: identity on handle via length info";
            if (MatchesHandle(Id("S123", 500 * G, "Samsung T7", "USB"), onHandle, 0) && failed == null) failed = "selftest FAILED: identity on handle, wrong size accepted";

            DiskInfo a = new DiskInfo(), b = new DiskInfo();
            a.Number = 2; a.Size = 32 * G; a.Model = "Generic Flash";
            b.Number = 3; b.Size = 32 * G; b.Model = "Generic Flash";
            if (SameDisk(a, b) && failed == null) failed = "selftest FAILED: two disks without serial under different numbers kept as the same";
            b.Number = 2;
            if (!SameDisk(a, b) && failed == null) failed = "selftest FAILED: disk without serial under the same number not kept";

            int[][] sectors = new int[][] { new int[] { 512, 512, 1 }, new int[] { 4096, 4096, 1 }, new int[] { 512, 4096, 0 }, new int[] { 4096, 512, 0 },
                                            new int[] { 0, 4096, 1 }, new int[] { -1, 512, 0 }, new int[] { 512, 0, 0 } };
            foreach (int[] s in sectors)
            {
                bool ok = SectorProblem(s[0], s[1]) == null;
                log("sector " + s[0] + " -> " + s[1] + ": " + (ok ? "ok" : "refused"));
                if (ok != (s[2] == 1) && failed == null) failed = "selftest FAILED: sector " + s[0] + " -> " + s[1];
            }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
#endif
    }

    /// <summary>Which physical disks a file is stored on, seen through subst, folder mount points, loopback shares and VHDs.</summary>
    internal static class FileLocation
    {
        public sealed class Where
        {
            public readonly List<int> Disks = new List<int>();
            public bool Known;          // Disks is complete (empty for a remote share)
            public bool LocalShare;     // a share on this computer (\\localhost\e$, \\<own name>\...): the disk cannot be told
            public bool Remote;         // a share on another computer: on no local disk
            public string Detail = "";  // for messages: the path that could not be resolved
        }

        const int MaxDepth = 4;

        /// <summary>Never throws. Known = false when the disks of a local path could not be determined.</summary>
        public static Where DisksOf(string path)
        {
            Where w = new Where();
            w.Detail = path ?? "";
            try
            {
                w.Known = Resolve(path, w, 0);
                if (!w.Known) w.Disks.Clear();
            }
            catch (Exception) { w.Known = false; w.Disks.Clear(); }
            return w;
        }

        static bool Resolve(string path, Where w, int depth)
        {
            if (depth > MaxDepth || string.IsNullOrEmpty(path)) return false;
            string full = path;
            if (!full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal)) full = Path.GetFullPath(full);

            string server = UncServer(full);
            if (server != null) return Share(server, w);
            if (full.StartsWith(@"\\.\", StringComparison.Ordinal) || full.StartsWith(@"\\?\GLOBALROOT", StringComparison.OrdinalIgnoreCase)) return false;

            using (SafeFileHandle h = OpenNearest(full))
            {
                if (h == null) return false;
                string guidPath = FinalPath(h, Native.VOLUME_NAME_GUID);
                if (guidPath == null)
                {
                    // Not on a local volume: a mapped network drive, or subst to a share. The DOS name shows the server.
                    string dos = FinalPath(h, Native.VOLUME_NAME_DOS);
                    string srv = dos != null ? UncServer(dos) : null;
                    return srv != null && Share(srv, w);
                }
                int end = guidPath.IndexOf('}');
                if (!guidPath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || end < 0) return false;
                string volume = guidPath.Substring(0, end + 1);
                return AddVolume(volume, w, depth);
            }
        }

        /// <summary>The disks of a volume (\\?\Volume{guid}); for a disk that is a mounted VHD also the disks of its backing file.</summary>
        static bool AddVolume(string volume, Where w, int depth)
        {
            List<int> disks = VolumeDisks(volume);
            if (disks == null || disks.Count == 0) return false;
            bool virt = false, fileBacked = false;
            foreach (int n in disks)
            {
                if (!w.Disks.Contains(n)) w.Disks.Add(n);
                string bus = DiskBus(n);
                if (bus == null) return false;
                if (bus == "VHD") fileBacked = true;
                if (bus == "VHD" || bus == "Virtual") virt = true;
            }
            if (!virt) return true;
            List<string> backing = BackingFiles(volume);
            if (backing == null || backing.Count == 0) return !fileBacked;     // "Virtual" without a backing file: not a VHD
            foreach (string f in backing)
                if (!Resolve(f, w, depth + 1)) return false;
            return true;
        }

        static List<int> VolumeDisks(string volume)
        {
            byte[] ext = new byte[8 + 24 * 32];
            using (SafeFileHandle h = Native.CreateFileW(volume, 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                if (!Native.IoctlOut(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, ext)) return null;
            }
            int count = BitConverter.ToInt32(ext, 0);
            if (count < 1 || count > 32) return null;
            List<int> list = new List<int>();
            for (int i = 0; i < count; i++)
            {
                int n = BitConverter.ToInt32(ext, 8 + i * 24);
                if (!list.Contains(n)) list.Add(n);
            }
            return list;
        }

        /// <summary>Bus name of a disk ("" when the query gives none), null when the disk cannot be opened. Read-only query.</summary>
        static string DiskBus(int n)
        {
            using (SafeFileHandle h = Native.CreateFileW(@"\\.\PhysicalDrive" + n, 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                return DiskEnumerator.Query(h).Bus;
            }
        }

        /// <summary>Files that back the virtual disk under a volume (GetStorageDependencyInformation); null when it fails.</summary>
        static List<string> BackingFiles(string volume)
        {
            // The function takes a handle to the volume's root directory, which needs no administrator rights.
            using (SafeFileHandle h = Native.CreateFileW(volume + @"\", Native.FILE_READ_ATTRIBUTES, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                foreach (int flags in new int[] { 1, 0 })      // GET_STORAGE_DEPENDENCY_FLAG_HOST_VOLUMES, then none
                {
                    List<string> r = Dependencies(h, flags);
                    if (r != null) return r;
                }
                return null;
            }
        }

        static List<string> Dependencies(SafeFileHandle h, int flags)
        {
            int size = 64 * 1024;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    for (int i = 0; i < size; i += 4) Marshal.WriteInt32(buf, i, 0);
                    Marshal.WriteInt32(buf, 0, 2);      // STORAGE_DEPENDENCY_INFO_VERSION_2
                    int used;
                    int err = Native.GetStorageDependencyInformation(h, flags, size, buf, out used);
                    if (err == 122 && used > size) { size = used; continue; }       // ERROR_INSUFFICIENT_BUFFER
                    if (err != 0) return null;
                    // STORAGE_DEPENDENCY_INFO: Version, NumberEntries, then STORAGE_DEPENDENCY_INFO_TYPE_2 entries (64 bytes on x64):
                    // flags 0, provider flags 4, VIRTUAL_STORAGE_TYPE 8..28, AncestorLevel 28, then four string pointers at 32, 40, 48, 56:
                    // DependencyDeviceName, HostVolumeName, DependentVolumeName, DependentVolumeRelativePath.
                    int count = Marshal.ReadInt32(buf, 4);
                    List<string> files = new List<string>();
                    for (int i = 0; i < count && i < 64; i++)
                    {
                        int e = 8 + i * 64;
                        string host = Str(Marshal.ReadIntPtr(buf, e + 40));
                        string rel = Str(Marshal.ReadIntPtr(buf, e + 56));
                        if (host.Length == 0 || rel.Length == 0) return null;
                        string f = host.TrimEnd('\\') + @"\" + rel.TrimStart('\\');
                        if (!files.Contains(f)) files.Add(f);
                    }
                    return files;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }

        static string Str(IntPtr p) { return p == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(p) ?? ""); }

        /// <summary>Opens the file, or the nearest existing folder above it (a new image does not exist yet), for attribute reads only.</summary>
        static SafeFileHandle OpenNearest(string full)
        {
            string p = full;
            for (int i = 0; i < 64 && !string.IsNullOrEmpty(p); i++)
            {
                SafeFileHandle h = Native.CreateFileW(p, Native.FILE_READ_ATTRIBUTES, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
                if (!h.IsInvalid) return h;
                h.Dispose();
                string parent;
                try { parent = Path.GetDirectoryName(p.TrimEnd('\\')); }
                catch (Exception) { return null; }
                if (parent == null || parent.Length == 0 || parent == p) return null;
                if (parent.Length == 2 && parent[1] == ':') parent += @"\";
                p = parent;
            }
            return null;
        }

        static string FinalPath(SafeFileHandle h, uint flags)
        {
            StringBuilder sb = new StringBuilder(1024);
            int n = Native.GetFinalPathNameByHandleW(h, sb, sb.Capacity, flags);
            if (n > sb.Capacity) { sb = new StringBuilder(n + 1); n = Native.GetFinalPathNameByHandleW(h, sb, sb.Capacity, flags); }
            if (n <= 0 || n > sb.Capacity) return null;
            return sb.ToString();
        }

        /// <summary>Server name of a UNC path (\\server\share\..., \\?\UNC\server\...), null when the path is not UNC.</summary>
        public static string UncServer(string full)
        {
            string rest;
            if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) rest = full.Substring(8);
            else if (full.StartsWith(@"\\", StringComparison.Ordinal) && !full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal)) rest = full.Substring(2);
            else return null;
            int slash = rest.IndexOf('\\');
            string server = slash >= 0 ? rest.Substring(0, slash) : rest;
            return server.Length > 0 ? server : null;
        }

        static bool Share(string server, Where w)
        {
            if (IsThisMachine(server)) { w.LocalShare = true; return false; }
            w.Remote = true;
            return true;
        }

        /// <summary>True for names and addresses of this computer: localhost, 127.0.0.0/8, ::1, its own name and IP addresses, WSL.</summary>
        public static bool IsThisMachine(string server)
        {
            string s = server.Trim().TrimStart('[').TrimEnd(']');
            int at = s.IndexOf('@');                        // \\server@SSL@443\ (WebDAV)
            if (at > 0) s = s.Substring(0, at);
            if (s.Length == 0 || s == "." || s == "?") return true;
            string first = s.Split('.')[0];
            string[] own = { "localhost", "wsl$", "wsl", Environment.MachineName, SafeHostName() };
            foreach (string n in own)
                if (n.Length > 0 && (string.Equals(s, n, StringComparison.OrdinalIgnoreCase) || string.Equals(first, n, StringComparison.OrdinalIgnoreCase)))
                    return true;
            // IPv6 literal names: fe80--1.ipv6-literal.net
            string ip = s;
            if (ip.EndsWith(".ipv6-literal.net", StringComparison.OrdinalIgnoreCase)) ip = ip.Substring(0, ip.Length - 17).Replace('-', ':').Replace('s', '%');
            IPAddress addr;
            if (!IPAddress.TryParse(ip, out addr)) return false;
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any)) return true;
            if (addr.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(addr.MapToIPv4())) return true;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                        if (u.Address.Equals(addr) || (u.Address.AddressFamily == addr.AddressFamily && u.Address.ToString().Split('%')[0] == addr.ToString().Split('%')[0]))
                            return true;
            }
            catch (Exception) { return true; }      // cannot tell: the safe side
            return false;
        }

        static string SafeHostName()
        {
            try { return Dns.GetHostName() ?? ""; } catch (Exception) { return ""; }
        }
    }
}
