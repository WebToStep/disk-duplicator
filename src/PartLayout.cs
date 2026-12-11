using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    // Partition manager, stage 1 (T15): a read-only model of a disk's partition table, built from raw bytes and checked.
    // Nothing here writes to a disk. The planner, the safety checks and the UI are built on top of this model.

    /// <summary>How the disk is partitioned.</summary>
    internal enum TableStyle
    {
        Unknown,    // could not be read or not understood (see the issues)
        Raw,        // no partition table (empty disk, or a file system on the whole disk: DiskLayout.WholeDiskFs)
        Mbr,
        Gpt
    }

    /// <summary>What a partition is for, from its MBR type byte or GPT type GUID (not from its contents).</summary>
    internal enum PartKind
    {
        Unknown,
        Efi,            // EFI system partition
        Msr,            // Microsoft reserved
        Recovery,       // Windows RE (GPT DE94BBA4..., MBR 0x27)
        Oem,            // OEM / vendor utility (MBR 0x12, 0xDE; GPT entry with the "platform required" attribute)
        BasicData,      // Windows basic data (NTFS, FAT, exFAT, ReFS)
        LinuxData,      // Linux file system data, root, home, srv
        LinuxSwap,
        LinuxLvm,
        LinuxRaid,
        BiosBoot,       // GRUB BIOS boot partition on GPT
        Extended,       // MBR extended container (0x05, 0x0F, 0x85)
        Dynamic,        // Windows dynamic disk (LDM): MBR 0x42, GPT LDM metadata / data
        StorageSpaces,  // Storage Spaces pool member
        Apple,          // HFS+, APFS
        GptProtective   // 0xEE seen outside a GPT context
    }

    /// <summary>File system or container found in the first sectors of a partition.</summary>
    internal enum FsKind
    {
        Unknown,    // not probed (extended container, unreadable, outside the disk)
        Raw,        // read, every probed byte is zero: blank, never formatted
        Ntfs, Fat12, Fat16, Fat32, ExFat, ReFS,
        Ext2, Ext3, Ext4, Xfs, Btrfs, Swap,
        BitLocker, Luks,
        UnknownData // read, holds data (some probed byte is not zero), but no known signature: unknown contents, NOT blank
    }

    internal enum IssueSeverity { Info, Warning, Error }

    /// <summary>A problem found in the table. Code is stable (the UI translates by code later); Text is English for logs.</summary>
    internal sealed class LayoutIssue
    {
        public string Code;
        public IssueSeverity Severity;
        public string Text;
        public int PartIndex = -1;      // PartEntry.Index it is about, -1 for the whole disk
        internal LayoutIssue Clone() { return (LayoutIssue)MemberwiseClone(); }

        public override string ToString()
        {
            return Severity.ToString().ToLowerInvariant() + " " + Code + (PartIndex >= 0 ? " #" + PartIndex : "") + ": " + Text;
        }
    }

    /// <summary>One partition (or the MBR extended container) as the table describes it.</summary>
    internal sealed class PartEntry
    {
        public int Index;               // GPT: entry slot + 1. MBR: primaries 1..4 by slot, logicals 5, 6, ... in chain order (Linux numbering)
        public int Slot;                // GPT: entry index in the array. MBR primary: 0..3. Logical: position in the EBR chain
        public ulong FirstLba;          // raw values from the table, never clamped
        public ulong SectorCount;       // 0 for a zero-length or inverted entry
        public ulong LastLba { get { return SectorCount == 0 ? FirstLba : FirstLba + SectorCount - 1; } }
        public long Start = -1;         // bytes; -1 when the LBAs cannot be expressed in bytes (overflow) or the length is 0
        public long Length;             // bytes
        public bool Valid;              // Start and Length are real numbers and Length > 0
        public bool InsideDisk;         // Valid and it ends inside the disk
        public long End { get { return Valid ? Start + Length : -1; } }

        public byte MbrType;            // MBR only
        public Guid TypeGuid;           // GPT only
        public Guid PartGuid;           // GPT only
        public string Name = "";        // GPT only
        public ulong Attributes;        // GPT only
        public bool IsPrimary;          // MBR primary slot; every GPT partition counts as primary
        public bool IsExtended;         // MBR extended container
        public bool IsLogical;          // MBR logical partition (inside the extended container)
        public bool Active;             // MBR boot flag 0x80
        public long EbrLba = -1;        // logical: LBA of the EBR that describes it

        public PartKind Kind;
        public FsKind Fs;
        public bool Aligned1MiB;        // Start is a multiple of 1 MiB
        public bool AlignedPhysical;    // Start is a multiple of the physical sector
        public bool Aligned;            // both

        /// <summary>A copy (T16, for the planner's virtual model). Every field is a value or a string, so a member-wise copy is deep.</summary>
        internal PartEntry Clone() { return (PartEntry)MemberwiseClone(); }

        public string Describe()
        {
            return "#" + Index + " " + (IsExtended ? "ext" : IsLogical ? "log" : "pri") + " lba " + FirstLba + "+" + SectorCount +
                (Valid ? " [" + Start + ".." + End + ")" : " invalid") + " " + Kind + " " + Fs +
                (MbrType != 0 ? " type 0x" + MbrType.ToString("X2") : "") + (TypeGuid != Guid.Empty ? " " + TypeGuid : "") +
                (Name.Length > 0 ? " \"" + Name + "\"" : "") + (Active ? " active" : "") + (Aligned ? "" : " misaligned");
        }
    }

    /// <summary>Unallocated space. AlignedStart/AlignedLength is the part a new partition can use (start on 1 MiB, end on a physical sector).</summary>
    internal sealed class FreeSpan
    {
        public long Start, Length;
        public long AlignedStart, AlignedLength;
        public bool InsideExtended;     // MBR: room inside the extended container (for a logical partition; its EBR is accounted for)
        public long End { get { return Start + Length; } }
        internal FreeSpan Clone() { return (FreeSpan)MemberwiseClone(); }
    }

    /// <summary>The partition layout of one disk, read-only. Built only by PartLayout.Parse / PartLayout.Read.</summary>
    internal sealed class DiskLayout
    {
        public long DiskSize;           // bytes, as given
        public long SectorCount;        // whole logical sectors
        public int LogicalSector = 512;
        public int PhysicalSector = 512;
        public TableStyle Style;
        public Guid DiskGuid;           // GPT
        public uint MbrSignature;       // MBR (also of the protective MBR on GPT)
        public long FirstUsableLba = -1, LastUsableLba = -1;   // GPT: from the header used; MBR: 1 .. min(disk, 2^32 sectors) - 1
        public FsKind WholeDiskFs;      // Raw style: a file system written over the whole disk ("superfloppy"), else Unknown
        public bool HasUnknownData;     // Raw style, no file system recognised, but the first or last MiB of the disk is not all zeros (T18)
        public bool ReadFailed;         // at least one read failed while the table was parsed (issue "read.failed", an Error) (T18)
        public bool HybridMbr;          // GPT with extra MBR entries besides 0xEE
        public bool GptPrimaryOk, GptBackupOk;      // header and entries valid (CRC) at the expected place
        public bool UsedBackupGpt;      // the primary was damaged, the partitions come from the backup
        public uint GptEntryCount, GptEntrySize;
        public List<PartEntry> Partitions = new List<PartEntry>();     // table order: GPT slot order; MBR primaries, then logicals
        public List<FreeSpan> Free = new List<FreeSpan>();             // ascending by Start; spans whose aligned part is < 1 MiB are left out
        public List<LayoutIssue> Issues = new List<LayoutIssue>();
        /// <summary>SHA-256 (lowercase hex) of the canonical layout: style, sizes, disk ID, usable range, every entry and its detected FS.
        /// Equal input gives an equal fingerprint; any change in the table gives another one.</summary>
        public string Fingerprint = "";

        /// <summary>A deep copy (T16): the planner changes the copy, never the layout that was read.</summary>
        internal DiskLayout Clone()
        {
            DiskLayout c = (DiskLayout)MemberwiseClone();
            c.Partitions = new List<PartEntry>();
            foreach (PartEntry p in Partitions) c.Partitions.Add(p.Clone());
            c.Free = new List<FreeSpan>();
            foreach (FreeSpan f in Free) c.Free.Add(f.Clone());
            c.Issues = new List<LayoutIssue>();
            foreach (LayoutIssue i in Issues) c.Issues.Add(i.Clone());
            return c;
        }

        public bool HasErrors
        {
            get { foreach (LayoutIssue i in Issues) if (i.Severity == IssueSeverity.Error) return true; return false; }
        }

        public bool Has(string code)
        {
            foreach (LayoutIssue i in Issues) if (i.Code == code) return true;
            return false;
        }

        public int Count(string code)
        {
            int n = 0;
            foreach (LayoutIssue i in Issues) if (i.Code == code) n++;
            return n;
        }

        internal void Add(string code, IssueSeverity sev, int part, string text)
        {
            if (Issues.Count >= PartLayout.MaxIssues) return;
            LayoutIssue i = new LayoutIssue();
            i.Code = code; i.Severity = sev; i.PartIndex = part; i.Text = text;
            Issues.Add(i);
            if (Issues.Count == PartLayout.MaxIssues)
            {
                LayoutIssue t = new LayoutIssue();
                t.Code = "issues.truncated"; t.Severity = IssueSeverity.Error; t.Text = "Too many problems; the rest are not listed.";
                Issues[Issues.Count - 1] = t;
            }
        }

        internal string ComputeFingerprint()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder sb = new StringBuilder();
            sb.Append("ddup-layout-1|").Append(Style).Append('|').Append(DiskSize.ToString(c)).Append('|').Append(LogicalSector.ToString(c))
              .Append('|').Append(PhysicalSector.ToString(c)).Append('|').Append(DiskGuid.ToString("D")).Append('|').Append(MbrSignature.ToString("X8"))
              .Append('|').Append(FirstUsableLba.ToString(c)).Append('|').Append(LastUsableLba.ToString(c)).Append('|').Append(WholeDiskFs).Append(HasUnknownData ? "|data" : "")
              .Append('|').Append(GptEntryCount.ToString(c)).Append('|').Append(GptEntrySize.ToString(c)).Append('\n');
            foreach (PartEntry p in Partitions)
            {
                sb.Append(p.Index.ToString(c)).Append('|').Append(p.Slot.ToString(c)).Append('|').Append(p.FirstLba.ToString(c)).Append('|')
                  .Append(p.SectorCount.ToString(c)).Append('|').Append(p.MbrType.ToString("X2")).Append('|').Append(p.TypeGuid.ToString("D")).Append('|')
                  .Append(p.PartGuid.ToString("D")).Append('|').Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Name))).Append('|')
                  .Append(p.Attributes.ToString("X16")).Append('|').Append(p.IsPrimary ? 'P' : '-').Append(p.IsExtended ? 'E' : '-')
                  .Append(p.IsLogical ? 'L' : '-').Append(p.Active ? 'A' : '-').Append('|').Append(p.EbrLba.ToString(c)).Append('|').Append(p.Fs).Append('\n');
            }
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                StringBuilder hex = new StringBuilder(64);
                foreach (byte b in h) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        /// <summary>Multi-line text for logs and the self-test.</summary>
        public string Summary()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Style).Append(" size ").Append(DiskSize).Append(" sectors ").Append(LogicalSector).Append('/').Append(PhysicalSector);
            if (Style == TableStyle.Gpt) sb.Append(" guid ").Append(DiskGuid);
            if (Style == TableStyle.Mbr) sb.Append(" sig ").Append(MbrSignature.ToString("X8"));
            sb.Append(" usable ").Append(FirstUsableLba).Append("..").Append(LastUsableLba).Append('\n');
            foreach (PartEntry p in Partitions) sb.Append("  ").Append(p.Describe()).Append('\n');
            foreach (FreeSpan f in Free)
                sb.Append("  free [").Append(f.Start).Append("..").Append(f.End).Append(") aligned ").Append(f.AlignedStart).Append('+').Append(f.AlignedLength)
                  .Append(f.InsideExtended ? " (extended)" : "").Append('\n');
            foreach (LayoutIssue i in Issues) sb.Append("  ").Append(i).Append('\n');
            sb.Append("  fingerprint ").Append(Fingerprint);
            return sb.ToString();
        }
    }

    /// <summary>CRC-32 (IEEE 802.3, reflected, as GPT uses). Same algorithm as PartitionPlan's private copy, which is left untouched.</summary>
    internal static class GptCrc
    {
        static readonly uint[] Table = Make();

        static uint[] Make()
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

        public static uint Compute(byte[] b, int off, int len)
        {
            uint c = 0xFFFFFFFF;
            for (int i = 0; i < len; i++) c = Table[(c ^ b[off + i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFF;
        }
    }

    internal static unsafe class PartLayout
    {
        public const long MiB = 1024 * 1024;
        public const int MaxLogical = 128;              // hard limit on the EBR chain
        public const long MaxGptArrayBytes = 1024 * 1024;   // larger GPT entry arrays are refused ("gpt.too-many-entries"): 8192 entries of 128 bytes
        public const int MaxIssues = 200;
        public const int MaxProbes = 256;               // partitions whose file system is probed; the rest stay Unknown
        public const int MaxOverlapReports = 50;

        /// <summary>
        /// Builds the layout from raw bytes. Pure: all reads go through <paramref name="readAt"/>(offset, count), which is always asked for
        /// whole logical sectors inside the disk and must return exactly count bytes (null, a shorter array or an exception = unreadable).
        /// Never throws: every problem becomes a LayoutIssue.
        /// </summary>
        public static DiskLayout Parse(Func<long, int, byte[]> readAt, long diskSize, int logicalSector, int physicalSector)
        {
            DiskLayout l = new DiskLayout();
            try { new Parser(l, readAt).Run(diskSize, logicalSector, physicalSector); }
            catch (Exception e)
            {
                // Last resort only; the self-test fails if this is ever reached.
                l.Add("parse.internal", IssueSeverity.Error, -1, "Internal parser error: " + e.GetType().Name + ": " + e.Message);
            }
            try { l.Fingerprint = l.ComputeFingerprint(); }
            catch (Exception) { l.Fingerprint = ""; }
            return l;
        }

        /// <summary>
        /// Reads the layout of a real disk: opens \\.\PhysicalDriveN for reading only (GENERIC_READ, shared read/write; never write access)
        /// and calls Parse. Never throws: a disk that cannot be opened gives Style Unknown with an issue. Not used by the tests.
        /// </summary>
        public static DiskLayout Read(DiskInfo d)
        {
            RawDevice dev = null;
            try
            {
                if (d == null) throw new ArgumentNullException("d");
                dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);      // GENERIC_READ, SHARE_RW
                int logical = dev.SectorSize > 0 ? dev.SectorSize : d.SectorSize;
                int physical = PhysicalSectorOf(dev.Handle, logical);
                RawDevice dv = dev;
                return Parse(delegate(long off, int count)
                {
                    byte[] b = new byte[count];
                    dv.ReadAt(off, b, 0, count);
                    return b;
                }, dev.Length, logical, physical);
            }
            catch (Exception e)
            {
                DiskLayout l = new DiskLayout();
                l.Style = TableStyle.Unknown;
                if (d != null) { l.DiskSize = d.Size; l.LogicalSector = d.SectorSize; l.PhysicalSector = d.SectorSize; }
                l.Add("read.open-failed", IssueSeverity.Error, -1, "The disk could not be opened for reading: " + e.Message);
                try { l.Fingerprint = l.ComputeFingerprint(); } catch (Exception) { }
                return l;
            }
            finally { if (dev != null) dev.Dispose(); }
        }

        /// <summary>Physical sector size from IOCTL_STORAGE_QUERY_PROPERTY / StorageAccessAlignmentProperty; the logical size when unknown.</summary>
        static int PhysicalSectorOf(SafeFileHandle h, int logical)
        {
            try
            {
                byte[] query = new byte[12];
                query[0] = 6;                       // PropertyId = StorageAccessAlignmentProperty, QueryType = PropertyStandardQuery (0)
                byte[] desc = new byte[64];
                int ret;
                bool ok;
                fixed (byte* pq = query, pd = desc)
                    ok = Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, pq, query.Length, pd, desc.Length, out ret, IntPtr.Zero);
                if (!ok || ret < 24) return logical;
                int phys = BitConverter.ToInt32(desc, 20);      // STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR.BytesPerPhysicalSector
                return phys >= logical && phys <= 65536 && (phys & (phys - 1)) == 0 ? phys : logical;
            }
            catch (Exception) { return logical; }
        }

        // ---------------------------------------------------------------- helpers

        internal static ushort U16(byte[] b, int o) { return (ushort)(b[o] | b[o + 1] << 8); }
        internal static uint U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        internal static ulong U64(byte[] b, int o) { return U32(b, o) | (ulong)U32(b, o + 4) << 32; }

        internal static bool Ascii(byte[] b, int o, string s)
        {
            if (b == null || o < 0 || o + s.Length > b.Length) return false;
            for (int i = 0; i < s.Length; i++) if (b[o + i] != (byte)s[i]) return false;
            return true;
        }

        static Guid GuidAt(byte[] b, int o)
        {
            byte[] g = new byte[16];
            Buffer.BlockCopy(b, o, g, 0, 16);
            return new Guid(g);
        }

        static bool Pow2(long v) { return v > 0 && (v & (v - 1)) == 0; }

        static bool IsExtType(byte t) { return t == 0x05 || t == 0x0F || t == 0x85; }

        internal static PartKind MbrKind(byte t)
        {
            switch (t)
            {
                case 0x01: case 0x04: case 0x06: case 0x07: case 0x0B: case 0x0C: case 0x0E:
                case 0x11: case 0x14: case 0x16: case 0x17: case 0x1B: case 0x1C: case 0x1E:
                    return PartKind.BasicData;
                case 0x05: case 0x0F: case 0x85: return PartKind.Extended;
                case 0x27: return PartKind.Recovery;
                case 0x12: case 0xDE: return PartKind.Oem;
                case 0x42: return PartKind.Dynamic;
                case 0x82: return PartKind.LinuxSwap;
                case 0x83: return PartKind.LinuxData;
                case 0x8E: return PartKind.LinuxLvm;
                case 0xFD: return PartKind.LinuxRaid;
                case 0xEF: return PartKind.Efi;
                case 0xEE: return PartKind.GptProtective;
                case 0xA8: case 0xAB: case 0xAF: return PartKind.Apple;
                default: return PartKind.Unknown;
            }
        }

        public static readonly Guid GuidEfi = new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
        public static readonly Guid GuidMsr = new Guid("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
        public static readonly Guid GuidRecovery = new Guid("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
        public static readonly Guid GuidBasicData = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
        public static readonly Guid GuidLdmMeta = new Guid("5808C8AA-7E8F-42E0-85D2-E1E90434CFB3");
        public static readonly Guid GuidLdmData = new Guid("AF9B60A0-1431-4F62-BC68-3311714A69AD");
        public static readonly Guid GuidSpaces = new Guid("E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D");
        public static readonly Guid GuidLinuxData = new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
        public static readonly Guid GuidLinuxRootX64 = new Guid("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");
        public static readonly Guid GuidLinuxHome = new Guid("933AC7E1-2EB4-4F13-B844-0E14E2AEF915");
        public static readonly Guid GuidLinuxSrv = new Guid("3B8F8425-20E0-4F3B-907F-1A25A76F98E8");
        public static readonly Guid GuidLinuxSwap = new Guid("0657FD6D-A4AB-43C4-84E5-0933C84B4F4F");
        public static readonly Guid GuidLinuxLvm = new Guid("E6D6D379-F507-44C2-A23C-238F2A3DF928");
        public static readonly Guid GuidLinuxRaid = new Guid("A19D880F-05FC-4D3B-A006-743F0F84911E");
        public static readonly Guid GuidBiosBoot = new Guid("21686148-6449-6E6F-744E-656564454649");
        public static readonly Guid GuidAppleHfs = new Guid("48465300-0000-11AA-AA11-00306543ECAC");
        public static readonly Guid GuidAppleApfs = new Guid("7C3457EF-0000-11AA-AA11-00306543ECAC");

        internal static PartKind GptKind(Guid t, ulong attributes)
        {
            if (t == GuidEfi) return PartKind.Efi;
            if (t == GuidMsr) return PartKind.Msr;
            if (t == GuidRecovery) return PartKind.Recovery;
            if (t == GuidLdmMeta || t == GuidLdmData) return PartKind.Dynamic;
            if (t == GuidSpaces) return PartKind.StorageSpaces;
            if (t == GuidBasicData) return (attributes & 1) != 0 ? PartKind.Oem : PartKind.BasicData;    // bit 0: platform required (OEM partitions)
            if (t == GuidLinuxData || t == GuidLinuxRootX64 || t == GuidLinuxHome || t == GuidLinuxSrv) return PartKind.LinuxData;
            if (t == GuidLinuxSwap) return PartKind.LinuxSwap;
            if (t == GuidLinuxLvm) return PartKind.LinuxLvm;
            if (t == GuidLinuxRaid) return PartKind.LinuxRaid;
            if (t == GuidBiosBoot) return PartKind.BiosBoot;
            if (t == GuidAppleHfs || t == GuidAppleApfs) return PartKind.Apple;
            return (attributes & 1) != 0 ? PartKind.Oem : PartKind.Unknown;
        }

        /// <summary>The BitLocker identifier GUID that BitLocker (Windows 7 and later, BitLocker To Go included) writes into the volume
        /// boot sector. A BitLocker To Go volume on FAT carries a readable FAT boot sector ("MSWIN4.1") for its reader program, so the
        /// GUID is what tells it apart from a plain FAT volume (T18, M2).</summary>
        public static readonly Guid GuidBitLocker = new Guid("4967D63B-2E29-4AD8-8399-F6A339E3D001");

        /// <summary>True when the first 512 bytes contain the BitLocker identifier GUID, on-disk (mixed-endian) or big-endian byte order.
        /// The whole sector is searched, so the check does not depend on the exact offset; 16 random bytes match by chance with
        /// probability 2^-128 per position.</summary>
        internal static bool HasBitLockerGuid(byte[] b)
        {
            if (b == null || b.Length < 512) return false;
            byte[] le = GuidBitLocker.ToByteArray();
            byte[] be = new byte[16];
            be[0] = le[3]; be[1] = le[2]; be[2] = le[1]; be[3] = le[0]; be[4] = le[5]; be[5] = le[4]; be[6] = le[7]; be[7] = le[6];
            Buffer.BlockCopy(le, 8, be, 8, 8);
            for (int o = 0; o + 16 <= 512; o++)
            {
                bool a = true, c = true;
                for (int i = 0; i < 16 && (a || c); i++)
                {
                    if (b[o + i] != le[i]) a = false;
                    if (b[o + i] != be[i]) c = false;
                }
                if (a || c) return true;
            }
            return false;
        }

        /// <summary>File system from the first sector alone (boot-sector based ones). Unknown when it is not one of them.</summary>
        internal static FsKind BootSectorFs(byte[] b)
        {
            if (b == null || b.Length < 512) return FsKind.Unknown;
            if (Ascii(b, 3, "-FVE-FS-") || HasBitLockerGuid(b)) return FsKind.BitLocker;
            if (Ascii(b, 3, "NTFS    ")) return FsKind.Ntfs;
            if (Ascii(b, 3, "EXFAT   ")) return FsKind.ExFat;
            if (Ascii(b, 3, "ReFS") && b[7] == 0 && b[8] == 0 && b[9] == 0 && b[10] == 0) return FsKind.ReFS;
            return FatKind(b);
        }

        /// <summary>FAT12/16/32 from a BIOS parameter block, with sanity checks; Unknown when it is not one.</summary>
        static FsKind FatKind(byte[] b)
        {
            if (!((b[0] == 0xEB && b[2] == 0x90) || b[0] == 0xE9)) return FsKind.Unknown;
            if (b[510] != 0x55 || b[511] != 0xAA) return FsKind.Unknown;
            int bps = U16(b, 11);
            if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return FsKind.Unknown;
            int spc = b[13];
            if (!Pow2(spc)) return FsKind.Unknown;
            long rsv = U16(b, 14);
            int fats = b[16];
            if (rsv == 0 || fats < 1 || fats > 4) return FsKind.Unknown;
            long rootEnt = U16(b, 17);
            long total = U16(b, 19);
            if (total == 0) total = U32(b, 32);
            long fat16 = U16(b, 22);
            long fatSize = fat16 != 0 ? fat16 : U32(b, 36);
            if (total == 0 || fatSize == 0) return FsKind.Unknown;
            long rootSecs = (rootEnt * 32 + bps - 1) / bps;
            long meta = rsv + fats * fatSize + rootSecs;        // all small: at most 2^16 + 4 * 2^32 + 2^11
            if (meta >= total) return FsKind.Unknown;
            if (fat16 == 0) return rootEnt == 0 ? FsKind.Fat32 : FsKind.Unknown;
            long clusters = (total - meta) / spc;
            return clusters < 4085 ? FsKind.Fat12 : clusters < 65525 ? FsKind.Fat16 : FsKind.Fat32;
        }

        /// <summary>ext2/3/4 from the superblock at 1024 (bytes 1024..2047 of the partition); Unknown when the magic is missing.</summary>
        internal static FsKind ExtKind(byte[] b, int sb)
        {
            if (b == null || sb + 1024 > b.Length || U16(b, sb + 56) != 0xEF53) return FsKind.Unknown;
            uint compat = U32(b, sb + 0x5C), incompat = U32(b, sb + 0x60), roCompat = U32(b, sb + 0x64);
            // ext3 knows FILETYPE, RECOVER, JOURNAL_DEV, META_BG (incompat) and SPARSE_SUPER, LARGE_FILE, BTREE_DIR (ro_compat).
            // Anything beyond (extents, 64bit, flex_bg, huge_file, gdt_csum, dir_nlink, extra_isize, metadata_csum, ...) is ext4.
            if ((incompat & ~0x1Eu) != 0 || (roCompat & ~0x7u) != 0) return FsKind.Ext4;
            return (compat & 0x4) != 0 ? FsKind.Ext3 : FsKind.Ext2;
        }

        // ---------------------------------------------------------------- the parser

        sealed class GptHeader
        {
            public ulong Lba;
            public bool ReadFailed, SigOk, SizeOk, CrcOk, LbaOk;
            public uint Revision, HeaderSize, Count, EntrySize, EntriesCrc;
            public ulong MyLba, AltLba, FirstUsable, LastUsable, EntriesLba;
            public Guid DiskGuid;
            public byte[] Entries;          // Count * EntrySize bytes, when read
            public bool EntriesCrcOk;
            public List<LayoutIssue> Problems = new List<LayoutIssue>();
            public bool Valid { get { return SigOk && SizeOk && CrcOk; } }
            public bool EntriesOk { get { return Valid && Entries != null && EntriesCrcOk; } }

            public void Problem(string code, IssueSeverity sev, string text)
            {
                LayoutIssue i = new LayoutIssue();
                i.Code = code; i.Severity = sev; i.Text = text;
                Problems.Add(i);
            }
        }

        sealed class Parser
        {
            readonly DiskLayout L;
            readonly Func<long, int, byte[]> readAt;
            int S;                  // logical sector
            long sectors;           // whole sectors
            long diskBytes;         // sectors * S
            int readFailures;
            long firstFailure = -1;

            public Parser(DiskLayout l, Func<long, int, byte[]> r) { L = l; readAt = r; }

            void Issue(string code, IssueSeverity sev, int part, string text) { L.Add(code, sev, part, text); }

            /// <summary>Reads len bytes at off, asking the delegate for whole sectors only. Null when outside the disk or unreadable.</summary>
            byte[] ReadBytes(long off, int len)
            {
                if (off < 0 || len <= 0 || len > 16 * MiB || off > diskBytes - len) return null;
                long a = off - off % S;
                long e = off + len;
                if (e % S != 0) e += S - e % S;         // e <= diskBytes, since diskBytes is a whole number of sectors
                int n = (int)(e - a);
                byte[] raw;
                try { raw = readAt(a, n); }
                catch (Exception) { raw = null; }
                if (raw == null || raw.Length < n)
                {
                    if (readFailures++ == 0) firstFailure = a;
                    return null;
                }
                if (a == off && n == len && raw.Length == len) return raw;
                byte[] r = new byte[len];
                Buffer.BlockCopy(raw, (int)(off - a), r, 0, len);
                return r;
            }

            byte[] ReadLba(ulong lba)
            {
                if (lba >= (ulong)sectors) return null;
                return ReadBytes((long)lba * S, S);         // lba < sectors, so lba * S < diskBytes
            }

            public void Run(long diskSize, int logical, int physical)
            {
                L.DiskSize = diskSize;
                L.Style = TableStyle.Unknown;
                if (readAt == null) { Issue("read.no-reader", IssueSeverity.Error, -1, "No way to read the disk."); return; }
                if (logical < 512 || logical > 65536 || !Pow2(logical))
                {
                    Issue("disk.sector-size", IssueSeverity.Error, -1, "Logical sector size " + logical + " is not supported.");
                    return;
                }
                L.LogicalSector = S = logical;
                if (physical == 0) physical = logical;
                if (physical < logical || physical > 65536 || !Pow2(physical))
                {
                    Issue("disk.physical-sector", IssueSeverity.Info, -1, "Physical sector size " + physical + " is not plausible; the logical size is used.");
                    physical = logical;
                }
                L.PhysicalSector = physical;
                if (diskSize <= 0) { Issue("disk.size", IssueSeverity.Error, -1, "Disk size " + diskSize + " is not valid."); return; }
                sectors = diskSize / S;
                diskBytes = sectors * S;
                L.SectorCount = sectors;
                if (diskSize % S != 0) Issue("disk.size-not-multiple", IssueSeverity.Info, -1, "Disk size is not a whole number of sectors; the last " + (diskSize % S) + " bytes are ignored.");
                if (sectors < 1) { Issue("disk.too-small", IssueSeverity.Error, -1, "The disk is smaller than one sector."); return; }

                byte[] mbr = ReadLba(0);
                if (mbr == null) { Issue("read.mbr", IssueSeverity.Error, -1, "The first sector could not be read."); Finish(); return; }

                bool sig55 = mbr[510] == 0x55 && mbr[511] == 0xAA;
                bool hasEE = false, anyEntry = false, statusOk = true;
                if (sig55)
                    for (int i = 0; i < 4; i++)
                    {
                        byte st = mbr[446 + i * 16], t = mbr[446 + i * 16 + 4];
                        if (t == 0xEE) hasEE = true;
                        else if (t != 0) anyEntry = true;
                        if (t != 0 && st != 0 && st != 0x80) statusOk = false;
                    }
                bool gptSig = sectors >= 2 && Ascii(ReadLba(1), 0, "EFI PART");

                if (sig55 && hasEE) ParseGpt(mbr, true);
                else
                {
                    // A file system on the whole disk: NTFS/exFAT/ReFS/BitLocker are unambiguous; FAT only when the "entries" are not plausible.
                    FsKind whole = sig55 ? BootSectorFs(mbr) : FsKind.Unknown;
                    bool fatLike = whole == FsKind.Fat12 || whole == FsKind.Fat16 || whole == FsKind.Fat32;
                    if (whole != FsKind.Unknown && !gptSig && (!fatLike || !anyEntry || !statusOk))
                    {
                        L.Style = TableStyle.Raw;
                        L.WholeDiskFs = whole;
                        Issue("disk.superfloppy", IssueSeverity.Info, -1, "No partition table: a " + whole + " file system covers the whole disk.");
                    }
                    else if (sig55 && anyEntry)
                    {
                        ParseMbr(mbr);
                        if (gptSig) Issue("mbr.stale-gpt", IssueSeverity.Warning, -1, "The MBR has no protective entry, but a GPT header is at LBA 1 (left over from an earlier GPT?). The MBR is used.");
                    }
                    else if (gptSig || Ascii(ReadLba((ulong)(sectors - 1)), 0, "EFI PART"))
                    {
                        Issue("gpt.no-protective-mbr", IssueSeverity.Warning, -1, "A GPT is present but the protective MBR is missing.");
                        ParseGpt(mbr, sig55);
                    }
                    else
                    {
                        // No partition table found. Before calling the disk empty, look for a file system or container written over the
                        // whole disk (ext2/3/4, XFS, Btrfs, swap, LUKS; NTFS/FAT/exFAT/ReFS/BitLocker without the 55AA mark) (T18, H4).
                        FsKind w = Probe(0, diskBytes);
                        if (w != FsKind.Unknown && w != FsKind.Raw && w != FsKind.UnknownData)
                        {
                            L.Style = TableStyle.Raw;
                            L.WholeDiskFs = w;
                            Issue("disk.superfloppy", IssueSeverity.Info, -1, "No partition table: a " + w + " file system or container covers the whole disk.");
                        }
                        else if (sig55) ParseMbr(mbr);          // an initialised MBR disk without partitions
                        else
                        {
                            L.Style = TableStyle.Raw;
                            if (HasData(0) || HasData(Math.Max(0, diskBytes - MiB)))
                            {
                                L.HasUnknownData = true;
                                Issue("disk.unknown-data", IssueSeverity.Warning, -1, "No partition table and no known file system, but the first or last MiB of the disk holds data.");
                            }
                        }
                    }
                }
                Finish();
            }

            /// <summary>True when the MiB at off (whole sectors, clipped to the disk) has a byte that is not zero, or cannot be read
            /// (a failed read is counted and reported as read.failed).</summary>
            bool HasData(long off)
            {
                long len = Math.Min(MiB, diskBytes - off);
                if (len <= 0) return false;
                byte[] b = ReadBytes(off, (int)len);
                if (b == null) return true;
                return !AllZero(b);
            }

            static bool AllZero(byte[] b)
            {
                if (b == null) return true;
                for (int i = 0; i < b.Length; i++) if (b[i] != 0) return false;
                return true;
            }

            void Finish()
            {
                // A read that failed while the table was parsed: what was not read is not known, so it is an Error (every change is blocked).
                L.ReadFailed = readFailures > 0;
                if (readFailures > 0)
                    Issue("read.failed", IssueSeverity.Error, -1, readFailures + " read(s) failed, the first at byte " + firstFailure + "; the layout may be incomplete.");
                CheckPartitions();
                ProbeFileSystems();
                ComputeFree();
            }

            // ------------------------------------------------ MBR

            PartEntry NewMbr(int index, int slot, byte status, byte type, ulong firstLba, uint count)
            {
                PartEntry e = new PartEntry();
                e.Index = index; e.Slot = slot; e.MbrType = type; e.Kind = MbrKind(type);
                e.FirstLba = firstLba; e.SectorCount = count;
                e.Active = status == 0x80;
                if (status != 0 && status != 0x80) Issue("mbr.bad-status", IssueSeverity.Warning, index, "Boot flag byte 0x" + status.ToString("X2") + " is neither 0x00 nor 0x80.");
                if (count == 0) Issue("part.zero-length", IssueSeverity.Error, index, "Partition has zero length.");
                Geometry(e);
                ulong limit = 1UL << 32;
                if (count != 0 && firstLba + count > limit)
                    Issue("mbr.part-beyond-2tib", IssueSeverity.Error, index, "Partition ends beyond the MBR limit of 2^32 sectors (" + (limit * (ulong)S) + " bytes).");
                return e;
            }

            void ParseMbr(byte[] mbr)
            {
                L.Style = TableStyle.Mbr;
                L.MbrSignature = U32(mbr, 440);
                long limit = Math.Min(sectors, 1L << 32);
                L.FirstUsableLba = 1;
                L.LastUsableLba = limit - 1;
                if (sectors > 1L << 32)
                    Issue("mbr.disk-over-2tib", IssueSeverity.Warning, -1, "The disk is larger than MBR can address (2^32 sectors = " + ((1L << 32) * S) + " bytes); the space beyond cannot be used.");
                PartEntry ext = null;
                int active = 0;
                for (int i = 0; i < 4; i++)
                {
                    int o = 446 + i * 16;
                    byte type = mbr[o + 4];
                    if (type == 0) continue;
                    PartEntry e = NewMbr(i + 1, i, mbr[o], type, U32(mbr, o + 8), U32(mbr, o + 12));
                    e.IsPrimary = true;
                    if (e.Active) active++;
                    if (type == 0xEE) Issue("mbr.protective-entry", IssueSeverity.Warning, e.Index, "A GPT protective entry in an MBR that is read as MBR.");
                    if (IsExtType(type))
                    {
                        e.IsExtended = true;
                        if (ext == null) ext = e;
                        else Issue("mbr.multiple-extended", IssueSeverity.Error, e.Index, "More than one extended partition; only the first is followed.");
                    }
                    if (e.SectorCount != 0 && e.FirstLba == 0)
                        Issue("part.overlaps-table", IssueSeverity.Error, e.Index, "Partition starts at LBA 0 and overlaps the MBR.");
                    L.Partitions.Add(e);
                }
                if (active > 1) Issue("mbr.multiple-active", IssueSeverity.Warning, -1, active + " partitions are marked active.");
                if (ext != null && ext.Valid) ParseEbrChain(ext);
            }

            void ParseEbrChain(PartEntry ext)
            {
                ulong extStart = ext.FirstLba, extEnd = ext.FirstLba + ext.SectorCount;   // u32 + u32: no overflow
                ulong cur = extStart;
                HashSet<ulong> seen = new HashSet<ulong>();
                int n = 0, number = 5;
                while (true)
                {
                    if (n >= MaxLogical)
                    {
                        Issue("mbr.too-many-logicals", IssueSeverity.Error, ext.Index, "The EBR chain is longer than " + MaxLogical + "; the rest is ignored.");
                        break;
                    }
                    if (!seen.Add(cur)) { Issue("mbr.ebr-loop", IssueSeverity.Error, ext.Index, "The EBR chain loops back to LBA " + cur + "."); break; }
                    if (cur < extStart || cur >= extEnd)
                    {
                        Issue("mbr.ebr-outside-extended", IssueSeverity.Error, ext.Index, "An EBR at LBA " + cur + " lies outside the extended partition.");
                        break;
                    }
                    byte[] ebr = ReadLba(cur);
                    if (ebr == null) { Issue("mbr.ebr-truncated", IssueSeverity.Error, ext.Index, "The EBR at LBA " + cur + " is outside the disk or unreadable."); break; }
                    if (ebr[510] != 0x55 || ebr[511] != 0xAA)
                    {
                        Issue("mbr.ebr-bad-signature", IssueSeverity.Error, ext.Index, "The EBR at LBA " + cur + " has no 55AA signature.");
                        break;
                    }
                    byte t0 = ebr[446 + 4];
                    if (t0 != 0)
                    {
                        PartEntry e = NewMbr(number++, n, ebr[446], t0, cur + U32(ebr, 446 + 8), U32(ebr, 446 + 12));
                        e.IsLogical = true;
                        e.EbrLba = (long)cur;
                        if (IsExtType(t0)) Issue("mbr.nested-extended", IssueSeverity.Error, e.Index, "A logical partition has an extended type.");
                        if (e.SectorCount != 0 && (e.FirstLba <= cur || e.FirstLba + e.SectorCount > extEnd))
                            Issue("mbr.logical-outside-extended", IssueSeverity.Error, e.Index, "Logical partition is not inside the extended partition after its EBR.");
                        L.Partitions.Add(e);
                    }
                    else if (n > 0) Issue("mbr.ebr-empty", IssueSeverity.Warning, ext.Index, "The EBR at LBA " + cur + " describes no partition.");
                    n++;
                    byte t1 = ebr[446 + 16 + 4];
                    uint s1 = U32(ebr, 446 + 16 + 8), c1 = U32(ebr, 446 + 16 + 12);
                    if (t1 == 0 || (s1 == 0 && c1 == 0)) break;
                    if (!IsExtType(t1)) { Issue("mbr.ebr-bad-link", IssueSeverity.Warning, ext.Index, "The EBR at LBA " + cur + " links with type 0x" + t1.ToString("X2") + "; the chain ends there."); break; }
                    cur = extStart + s1;
                }
            }

            // ------------------------------------------------ GPT

            GptHeader ReadHeader(ulong lba, bool primary)
            {
                string who = primary ? "primary" : "backup";
                GptHeader h = new GptHeader();
                h.Lba = lba;
                byte[] b = ReadLba(lba);
                if (b == null) { h.ReadFailed = true; h.Problem("gpt." + who + "-missing", IssueSeverity.Error, "The " + who + " GPT header at LBA " + lba + " is outside the disk or unreadable."); return h; }
                h.SigOk = Ascii(b, 0, "EFI PART");
                if (!h.SigOk) { h.Problem("gpt." + who + "-missing", IssueSeverity.Error, "No " + who + " GPT header at LBA " + lba + "."); return h; }
                h.Revision = U32(b, 8);
                h.HeaderSize = U32(b, 12);
                h.SizeOk = h.HeaderSize >= 92 && h.HeaderSize <= (uint)S;
                if (!h.SizeOk) { h.Problem("gpt." + who + "-header-size", IssueSeverity.Error, "The " + who + " GPT header size " + h.HeaderSize + " is not valid."); return h; }
                byte[] c = new byte[h.HeaderSize];
                Buffer.BlockCopy(b, 0, c, 0, c.Length);
                c[16] = c[17] = c[18] = c[19] = 0;
                h.CrcOk = GptCrc.Compute(c, 0, c.Length) == U32(b, 16);
                if (!h.CrcOk) { h.Problem("gpt." + who + "-header-crc", IssueSeverity.Error, "The " + who + " GPT header CRC is wrong."); return h; }
                h.MyLba = U64(b, 24); h.AltLba = U64(b, 32);
                h.FirstUsable = U64(b, 40); h.LastUsable = U64(b, 48);
                h.DiskGuid = GuidAt(b, 56);
                h.EntriesLba = U64(b, 72);
                h.Count = U32(b, 80); h.EntrySize = U32(b, 84); h.EntriesCrc = U32(b, 88);
                h.LbaOk = h.MyLba == lba;
                if (!h.LbaOk) h.Problem("gpt." + who + "-header-lba", IssueSeverity.Warning, "The " + who + " GPT header at LBA " + lba + " says it is at LBA " + h.MyLba + ".");
                if (h.Revision != 0x00010000) h.Problem("gpt.revision", IssueSeverity.Info, "GPT revision 0x" + h.Revision.ToString("X8") + " is not 1.0.");

                if (h.EntrySize < 128 || h.EntrySize % 8 != 0 || h.EntrySize > 4096)
                {
                    h.Problem("gpt." + who + "-entry-size", IssueSeverity.Error, "GPT entry size " + h.EntrySize + " is not valid.");
                    return h;
                }
                ulong arr = (ulong)h.Count * h.EntrySize;
                if (arr > (ulong)MaxGptArrayBytes)
                {
                    h.Problem("gpt.too-many-entries", IssueSeverity.Error, "The " + who + " GPT has " + h.Count + " entries of " + h.EntrySize + " bytes; more than " + MaxGptArrayBytes + " bytes are not read.");
                    return h;
                }
                if (arr == 0) { h.Entries = new byte[0]; h.EntriesCrcOk = GptCrc.Compute(h.Entries, 0, 0) == h.EntriesCrc; return h; }
                ulong secs = (arr + (ulong)S - 1) / (ulong)S;
                if (h.EntriesLba >= (ulong)sectors || secs > (ulong)sectors - h.EntriesLba)
                {
                    h.Problem("gpt." + who + "-entries-truncated", IssueSeverity.Error, "The " + who + " GPT entry array at LBA " + h.EntriesLba + " does not fit on the disk.");
                    return h;
                }
                // EntriesLba < sectors and secs <= sectors - EntriesLba, so the sums cannot overflow.
                bool placeOk = primary ? h.EntriesLba > lba && h.EntriesLba + secs <= h.FirstUsable
                                       : h.EntriesLba > h.LastUsable && h.EntriesLba + secs <= lba;
                if (!placeOk) h.Problem("gpt." + who + "-entries-location", IssueSeverity.Error, "The " + who + " GPT entry array (LBA " + h.EntriesLba + ", " + secs + " sectors) overlaps the usable area or the header.");
                byte[] e = ReadBytes((long)h.EntriesLba * S, (int)arr);
                if (e == null) { h.Problem("gpt." + who + "-entries-truncated", IssueSeverity.Error, "The " + who + " GPT entry array could not be read."); return h; }
                h.Entries = e;
                h.EntriesCrcOk = GptCrc.Compute(e, 0, e.Length) == h.EntriesCrc;
                if (!h.EntriesCrcOk) h.Problem("gpt." + who + "-entries-crc", IssueSeverity.Error, "The " + who + " GPT entry array CRC is wrong.");
                return h;
            }

            void Report(GptHeader h) { foreach (LayoutIssue i in h.Problems) Issue(i.Code, i.Severity, -1, i.Text); }

            void ParseGpt(byte[] mbr, bool mbrValid)
            {
                L.Style = TableStyle.Gpt;
                if (mbrValid)
                {
                    L.MbrSignature = U32(mbr, 440);
                    int others = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        int o = 446 + i * 16;
                        byte t = mbr[o + 4];
                        if (t == 0) continue;
                        if (t != 0xEE) { others++; continue; }
                        if (U32(mbr, o + 8) != 1) Issue("gpt.pmbr-start", IssueSeverity.Warning, -1, "The protective MBR entry does not start at LBA 1.");
                        uint cnt = U32(mbr, o + 12);
                        long want = Math.Min(sectors - 1, 0xFFFFFFFFL);
                        if (cnt != want && cnt != 0xFFFFFFFF) Issue("gpt.pmbr-size", IssueSeverity.Info, -1, "The protective MBR entry covers " + cnt + " sectors instead of " + want + ".");
                    }
                    if (others > 0)
                    {
                        L.HybridMbr = true;
                        Issue("gpt.hybrid-mbr", IssueSeverity.Warning, -1, "Hybrid MBR: the protective MBR also lists " + others + " partition(s). Changes must keep both tables in step; treat the disk as read-only.");
                    }
                }
                if (sectors < 3) { Issue("gpt.disk-too-small", IssueSeverity.Error, -1, "The disk is too small for a GPT."); return; }

                ulong last = (ulong)(sectors - 1);
                GptHeader prim = ReadHeader(1, true);
                GptHeader back = ReadHeader(last, false);
                if (prim.Valid && prim.AltLba != last)
                {
                    Issue("gpt.backup-not-at-end", IssueSeverity.Warning, -1, "The primary GPT header places the backup at LBA " + prim.AltLba + ", not at the last LBA " + last + " (the disk was enlarged?).");
                    if (!back.Valid && prim.AltLba > 1 && prim.AltLba < last)
                    {
                        GptHeader alt = ReadHeader(prim.AltLba, false);
                        if (alt.Valid) back = alt;
                    }
                }
                Report(prim);
                Report(back);
                L.GptPrimaryOk = prim.EntriesOk && prim.LbaOk;
                L.GptBackupOk = back.EntriesOk && back.LbaOk;

                if (prim.Valid && back.Valid)
                {
                    bool same = prim.FirstUsable == back.FirstUsable && prim.LastUsable == back.LastUsable && prim.DiskGuid == back.DiskGuid &&
                                prim.Count == back.Count && prim.EntrySize == back.EntrySize && prim.EntriesCrc == back.EntriesCrc &&
                                prim.AltLba == back.MyLba && back.AltLba == prim.MyLba;
                    if (same && prim.Entries != null && back.Entries != null && prim.Entries.Length == back.Entries.Length)
                        for (int i = 0; i < prim.Entries.Length && same; i++) same = prim.Entries[i] == back.Entries[i];
                    if (!same) Issue("gpt.backup-mismatch", IssueSeverity.Error, -1, "The primary and backup GPT differ.");
                }

                GptHeader use = null;
                if (prim.EntriesOk) use = prim;
                else if (back.EntriesOk) { use = back; L.UsedBackupGpt = true; Issue("gpt.using-backup", IssueSeverity.Warning, -1, "The primary GPT is damaged; the partitions are read from the backup."); }
                else if (prim.Valid && prim.Entries != null) use = prim;
                else if (back.Valid && back.Entries != null) { use = back; L.UsedBackupGpt = true; }

                if (use == null)
                {
                    Issue("gpt.no-valid-table", IssueSeverity.Error, -1, "Neither GPT copy is usable; no partitions can be listed.");
                    if (prim.Valid) { L.DiskGuid = prim.DiskGuid; }
                    else if (back.Valid) { L.DiskGuid = back.DiskGuid; }
                    return;         // FirstUsable/LastUsable stay -1: no free space is offered on a disk whose table is not understood
                }
                L.DiskGuid = use.DiskGuid;
                L.GptEntryCount = use.Count;
                L.GptEntrySize = use.EntrySize;

                ulong fu = use.FirstUsable, lu = use.LastUsable;
                if (fu < 2 || fu > lu || lu >= last)
                {
                    Issue("gpt.usable-range", IssueSeverity.Error, -1, "The usable range LBA " + fu + ".." + lu + " is not valid for this disk.");
                    if (fu < 2) fu = 2;
                    if (lu >= last) lu = last - 1;
                }
                if (fu <= lu) { L.FirstUsableLba = (long)fu; L.LastUsableLba = (long)lu; }

                Dictionary<Guid, int> guids = new Dictionary<Guid, int>();
                int es = (int)use.EntrySize;
                for (int i = 0; i < (int)use.Count; i++)
                {
                    int o = i * es;
                    bool used = false;
                    for (int k = 0; k < 16; k++) if (use.Entries[o + k] != 0) { used = true; break; }
                    if (!used) continue;
                    PartEntry e = new PartEntry();
                    e.Index = i + 1; e.Slot = i; e.IsPrimary = true;
                    e.TypeGuid = GuidAt(use.Entries, o);
                    e.PartGuid = GuidAt(use.Entries, o + 16);
                    ulong first = U64(use.Entries, o + 32), lastL = U64(use.Entries, o + 40);
                    e.Attributes = U64(use.Entries, o + 48);
                    string name = Encoding.Unicode.GetString(use.Entries, o + 56, 72);
                    int z = name.IndexOf('\0');
                    e.Name = z >= 0 ? name.Substring(0, z) : name;
                    e.Kind = GptKind(e.TypeGuid, e.Attributes);
                    e.FirstLba = first;
                    if (lastL < first) Issue("part.inverted", IssueSeverity.Error, e.Index, "Partition ends (LBA " + lastL + ") before it starts (LBA " + first + ").");
                    else if (lastL - first == ulong.MaxValue) Issue("part.lba-overflow", IssueSeverity.Error, e.Index, "Partition LBAs " + first + ".." + lastL + " cannot be expressed in bytes.");
                    else e.SectorCount = lastL - first + 1;
                    Geometry(e);
                    if (e.PartGuid == Guid.Empty) Issue("gpt.zero-part-guid", IssueSeverity.Warning, e.Index, "Partition has no unique GUID.");
                    else
                    {
                        int prev;
                        if (guids.TryGetValue(e.PartGuid, out prev))
                            Issue("gpt.duplicate-guid", IssueSeverity.Error, e.Index, "Partition GUID " + e.PartGuid + " is also used by #" + prev + ".");
                        else guids[e.PartGuid] = e.Index;
                    }
                    L.Partitions.Add(e);
                }
            }

            // ------------------------------------------------ checks

            /// <summary>Start/Length in bytes, with explicit overflow checks. An absurd LBA becomes an issue, never a wrong number.</summary>
            void Geometry(PartEntry e)
            {
                e.Valid = false; e.Start = -1; e.Length = 0;
                if (e.SectorCount == 0) return;
                ulong maxLba = (ulong)(long.MaxValue / S);
                if (e.FirstLba > maxLba || e.SectorCount > maxLba)
                {
                    Issue("part.lba-overflow", IssueSeverity.Error, e.Index, "Partition LBAs " + e.FirstLba + "+" + e.SectorCount + " cannot be expressed in bytes.");
                    return;
                }
                long start = checked((long)e.FirstLba * S), len = checked((long)e.SectorCount * S);
                if (start > long.MaxValue - len)
                {
                    Issue("part.lba-overflow", IssueSeverity.Error, e.Index, "Partition end cannot be expressed in bytes.");
                    return;
                }
                e.Start = start; e.Length = len; e.Valid = true;
            }

            void CheckPartitions()
            {
                long phys = L.PhysicalSector;
                foreach (PartEntry e in L.Partitions)
                {
                    if (!e.Valid) continue;
                    e.InsideDisk = e.End <= diskBytes;
                    if (!e.InsideDisk)
                        Issue("part.beyond-disk", IssueSeverity.Error, e.Index, "Partition ends at byte " + e.End + ", beyond the end of the disk (" + diskBytes + ").");
                    else if (L.Style == TableStyle.Gpt && L.FirstUsableLba >= 0 && (e.FirstLba < (ulong)L.FirstUsableLba || e.LastLba > (ulong)L.LastUsableLba))
                        Issue("part.outside-usable", IssueSeverity.Error, e.Index, "Partition LBA " + e.FirstLba + ".." + e.LastLba + " is outside the usable range " + L.FirstUsableLba + ".." + L.LastUsableLba + ".");
                    if (e.IsExtended) { e.Aligned1MiB = e.AlignedPhysical = e.Aligned = true; continue; }
                    e.AlignedPhysical = e.Start % phys == 0;
                    e.Aligned1MiB = e.Start % MiB == 0;
                    e.Aligned = e.AlignedPhysical && e.Aligned1MiB;
                    if (!e.AlignedPhysical)
                        Issue("part.misaligned", IssueSeverity.Warning, e.Index, "Partition start (byte " + e.Start + ") is not on a physical sector boundary (" + phys + " bytes); writes will be slow.");
                    else if (!e.Aligned1MiB)
                        Issue("part.not-1mib-aligned", IssueSeverity.Info, e.Index, "Partition start (byte " + e.Start + ") is not on a 1 MiB boundary.");
                }

                // Overlaps: sort by start, compare each with those that start before it ends. The extended container holds its logicals.
                List<PartEntry> v = new List<PartEntry>();
                foreach (PartEntry e in L.Partitions) if (e.Valid) v.Add(e);
                v.Sort(delegate(PartEntry a, PartEntry b) { int c = a.Start.CompareTo(b.Start); return c != 0 ? c : a.Index.CompareTo(b.Index); });
                int reported = 0;
                for (int i = 0; i < v.Count && reported < MaxOverlapReports; i++)
                    for (int j = i + 1; j < v.Count && v[j].Start < v[i].End && reported < MaxOverlapReports; j++)
                    {
                        PartEntry a = v[i], b = v[j];
                        if ((a.IsExtended && b.IsLogical) || (b.IsExtended && a.IsLogical)) continue;
                        Issue("part.overlap", IssueSeverity.Error, b.Index, "Partitions #" + a.Index + " and #" + b.Index + " overlap.");
                        reported++;
                    }
            }

            /// <summary>Signatures in the first sectors of each partition (read through the same delegate).</summary>
            void ProbeFileSystems()
            {
                int probed = 0;
                foreach (PartEntry e in L.Partitions)
                {
                    e.Fs = FsKind.Unknown;
                    if (!e.Valid || !e.InsideDisk || e.IsExtended) continue;
                    if (probed++ >= MaxProbes)
                    {
                        if (probed == MaxProbes + 1) Issue("fs.probe-limit", IssueSeverity.Info, -1, "Only the first " + MaxProbes + " partitions are probed for a file system.");
                        continue;
                    }
                    e.Fs = Probe(e.Start, e.Length);
                }
            }

            byte[] PartRead(long start, long length, long off, int len)
            {
                if (off < 0 || off + len > length) return null;
                return ReadBytes(start + off, len);
            }

            /// <summary>The file system or container at start. Raw only when every byte that was looked at is zero (a blank area);
            /// UnknownData when something is written there that is not recognised; Unknown when nothing could be read.</summary>
            FsKind Probe(long start, long length)
            {
                byte[] b = PartRead(start, length, 0, 8192);
                if (b == null) b = PartRead(start, length, 0, Math.Max(S, 512));
                if (b == null) return FsKind.Unknown;
                FsKind k = BootSectorFs(b);
                if (k != FsKind.Unknown) return k;
                if (b[0] == (byte)'L' && b[1] == (byte)'U' && b[2] == (byte)'K' && b[3] == (byte)'S' && b[4] == 0xBA && b[5] == 0xBE) return FsKind.Luks;
                if (Ascii(b, 0, "XFSB")) return FsKind.Xfs;
                k = ExtKind(b, 1024);
                if (k != FsKind.Unknown) return k;
                bool zero = AllZero(b);
                foreach (int page in new int[] { 4096, 8192, 16384, 65536 })
                {
                    byte[] p = page <= b.Length ? b : PartRead(start, length, page - 512, 512);
                    int o = page <= b.Length ? page - 10 : 512 - 10;
                    if (p != null && (Ascii(p, o, "SWAPSPACE2") || Ascii(p, o, "SWAP-SPACE"))) return FsKind.Swap;
                    if (p != b && !AllZero(p)) zero = false;
                }
                byte[] bt = PartRead(start, length, 65536, 512);
                if (bt != null && Ascii(bt, 64, "_BHRfS_M")) return FsKind.Btrfs;
                if (!AllZero(bt)) zero = false;
                return zero ? FsKind.Raw : FsKind.UnknownData;
            }

            // ------------------------------------------------ free space

            void ComputeFree()
            {
                long uStart, uEnd;
                if (L.Style == TableStyle.Raw) { uStart = 0; uEnd = diskBytes; }
                else if ((L.Style == TableStyle.Gpt || L.Style == TableStyle.Mbr) && L.FirstUsableLba >= 0 && L.LastUsableLba >= L.FirstUsableLba)
                {
                    uStart = L.FirstUsableLba * S;                          // usable LBAs are < sectors here, so these fit
                    uEnd = Math.Min(diskBytes, (L.LastUsableLba + 1) * S);
                }
                else return;
                if (L.Style == TableStyle.Raw && L.WholeDiskFs != FsKind.Unknown) return;     // the whole disk is a file system

                List<long[]> occ = new List<long[]>();
                PartEntry ext = null;
                foreach (PartEntry e in L.Partitions)
                {
                    if (!e.Valid || e.IsLogical) continue;
                    occ.Add(new long[] { e.Start, e.End });
                    if (e.IsExtended && ext == null) ext = e;
                }
                Gaps(uStart, uEnd, occ, false);

                if (ext != null && ext.InsideDisk)
                {
                    List<long[]> lo = new List<long[]>();
                    foreach (PartEntry e in L.Partitions)
                        if (e.Valid && e.IsLogical) lo.Add(new long[] { Math.Max(e.EbrLba, 0) * S, e.End });     // EbrLba < sectors
                    Gaps(ext.Start, Math.Min(ext.End, uEnd), lo, true);
                }
                L.Free.Sort(delegate(FreeSpan a, FreeSpan b) { return a.Start.CompareTo(b.Start); });
            }

            void Gaps(long from, long to, List<long[]> occ, bool inside)
            {
                occ.Sort(delegate(long[] a, long[] b) { return a[0].CompareTo(b[0]); });
                long cur = from;
                foreach (long[] o in occ)
                {
                    if (o[0] > cur) Emit(cur, Math.Min(o[0], to), inside);
                    if (o[1] > cur) cur = o[1];
                    if (cur >= to) return;
                }
                Emit(cur, to, inside);
            }

            void Emit(long a, long b, bool inside)
            {
                if (b <= a) return;
                long first = Math.Max(a, 1) + (inside ? S : 0);         // never sector 0; inside the container leave room for the EBR
                if (first > long.MaxValue - MiB) return;
                long al = first % MiB == 0 ? first : first + (MiB - first % MiB);
                long ae = b - b % L.PhysicalSector;
                if (ae - al < MiB) return;
                FreeSpan f = new FreeSpan();
                f.Start = a; f.Length = b - a; f.AlignedStart = al; f.AlignedLength = ae - al; f.InsideExtended = inside;
                L.Free.Add(f);
            }
        }
    }
}
