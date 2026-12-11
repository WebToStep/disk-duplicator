using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace DiskDuplicator
{
    // Partition manager, stage 2 (T16): capabilities, the operation planner on a virtual copy of the layout, Dry Run and Safety.
    // Pure logic: nothing in this file opens a disk, a volume or a file, and nothing here queries WMI. The layout comes from
    // PartLayout (read-only), the disk facts from DiskInfo / HealthReport that the caller already has.
    // Every refusal has a stable code (the UI translates by code) and an English text for logs.
    //
    // Sizes: "MB", "GB", "TB" mean binary units everywhere here (1 MB = 1,048,576 bytes, 1 GB = 2^30, 1 TB = 2^40), as Windows shows them.
    // Rounding: a new partition starts on a 1 MiB boundary. A new length (create, shrink, extend) is rounded DOWN to a whole MiB,
    // except when it is exactly the largest length the free space allows (then it ends where the free space's aligned part ends,
    // on a physical sector). Nothing is ever rounded up.

    /// <summary>Typed operations. The stage 7/8 kinds exist only so that they can be shown and refused with a reason.</summary>
    internal enum OpKind
    {
        CreatePartition,
        DeletePartition,
        Format,
        Shrink,
        Extend,
        SetLabel,
        SetLetter,
        RemoveLetter,
        SetActive,
        Hide,
        Unhide,
        InitializeDisk,
        // stage 7/8: always refused in this version ("stage.not-available")
        Move,
        Merge,
        Split,
        CopyPartition,
        ConvertMbrToGpt,
        ConvertGptToMbr,
        ExtendFromNeighbour
    }

    /// <summary>Risk levels of docs/PARTITION_MANAGER.md section 4, in increasing order.</summary>
    internal enum Risk { Info, Low, Elevated, Critical, Forbidden }

    internal enum CheckState { Passed, Failed, CannotCheck }

    /// <summary>One rule that was checked. Code is stable; Text is English and states the rule.</summary>
    internal sealed class PlanCheck
    {
        public string Code;
        public CheckState State;
        public string Text;
        /// <summary>The code the UI translates the text by, when it differs from Code (a more specific reason); null: Code.</summary>
        public string TextCode;
        public bool Passed { get { return State == CheckState.Passed; } }

        public PlanCheck(string code, CheckState state, string text) { Code = code; State = state; Text = text; }

        public override string ToString()
        {
            return (State == CheckState.Passed ? "pass " : State == CheckState.Failed ? "FAIL " : "CANNOT-CHECK ") + Code + ": " + Text;
        }
    }

    /// <summary>
    /// One operation. A partition is addressed by its byte offset and length in the layout the operation was planned against,
    /// never by its number or drive letter. CreatePartition: TargetStart/TargetLength are the new partition itself.
    /// </summary>
    internal sealed class PartOp
    {
        public OpKind Kind;
        public long TargetStart = -1;
        public long TargetLength;
        public long Size;                   // Shrink / Extend / Split: the new length in bytes; Move: the new start
        public FsKind Fs = FsKind.Unknown;  // Format
        public int ClusterSize;             // Format: bytes, 0 = the file system's default
        public string Label = "";           // Format, SetLabel
        public string Letter = "";          // SetLetter ("D:")
        public TableStyle Style = TableStyle.Unknown;   // InitializeDisk

        public PartOp Clone() { return (PartOp)MemberwiseClone(); }

        static PartOp On(OpKind k, PartEntry p)
        {
            PartOp o = new PartOp();
            o.Kind = k;
            if (p != null && p.Valid) { o.TargetStart = p.Start; o.TargetLength = p.Length; }
            return o;
        }

        public static PartOp Create(long start, long length)
        {
            PartOp o = new PartOp();
            o.Kind = OpKind.CreatePartition; o.TargetStart = start; o.TargetLength = length;
            return o;
        }

        /// <summary>A new partition at the start of the free span's aligned part. length 0: all of it.</summary>
        public static PartOp CreateIn(FreeSpan s, long length)
        {
            if (s == null) return Create(-1, length);
            return Create(s.AlignedStart, length > 0 ? length : s.AlignedLength);
        }

        public static PartOp Delete(PartEntry p) { return On(OpKind.DeletePartition, p); }

        public static PartOp FormatAs(PartEntry p, FsKind fs, int cluster, string label)
        {
            PartOp o = On(OpKind.Format, p);
            o.Fs = fs; o.ClusterSize = cluster; o.Label = label ?? "";
            return o;
        }

        public static PartOp Shrink(PartEntry p, long newLength) { PartOp o = On(OpKind.Shrink, p); o.Size = newLength; return o; }
        public static PartOp Extend(PartEntry p, long newLength) { PartOp o = On(OpKind.Extend, p); o.Size = newLength; return o; }
        public static PartOp SetLabel(PartEntry p, string label) { PartOp o = On(OpKind.SetLabel, p); o.Label = label ?? ""; return o; }
        public static PartOp SetLetter(PartEntry p, string letter) { PartOp o = On(OpKind.SetLetter, p); o.Letter = letter ?? ""; return o; }
        public static PartOp RemoveLetter(PartEntry p) { return On(OpKind.RemoveLetter, p); }
        public static PartOp SetActive(PartEntry p) { return On(OpKind.SetActive, p); }
        public static PartOp Hide(PartEntry p) { return On(OpKind.Hide, p); }
        public static PartOp Unhide(PartEntry p) { return On(OpKind.Unhide, p); }

        public static PartOp Initialize(TableStyle style)
        {
            PartOp o = new PartOp();
            o.Kind = OpKind.InitializeDisk; o.Style = style;
            return o;
        }

        /// <summary>Any kind on a partition (p may be null for the disk-wide kinds). Used for the stage 7/8 kinds.</summary>
        public static PartOp Of(OpKind k, PartEntry p) { return On(k, p); }

        public bool TargetsPartition
        {
            get { return Kind != OpKind.CreatePartition && Kind != OpKind.InitializeDisk && Kind != OpKind.ConvertGptToMbr && Kind != OpKind.ConvertMbrToGpt; }
        }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Kind);
            if (Kind == OpKind.InitializeDisk) sb.Append(' ').Append(Style);
            else if (TargetStart >= 0 || TargetLength != 0) sb.Append(" [").Append(TargetStart).Append('+').Append(TargetLength).Append(']');
            if (Kind == OpKind.Shrink || Kind == OpKind.Extend || Kind == OpKind.Split) sb.Append(" to ").Append(Size).Append(" (").Append(PartSize.Format(Size)).Append(')');
            if (Kind == OpKind.Format) sb.Append(' ').Append(Fs).Append(ClusterSize > 0 ? " cluster " + ClusterSize : "");
            if ((Kind == OpKind.Format || Kind == OpKind.SetLabel) && Label.Length > 0) sb.Append(" \"").Append(Label).Append('"');
            if (Kind == OpKind.SetLetter) sb.Append(' ').Append(Letter);
            return sb.ToString();
        }
    }

    /// <summary>Whether one operation may be planned, with its risk; Checks lists the rules evaluated (the last one failed when refused).</summary>
    internal sealed class OpCheck
    {
        public OpKind Op;
        public bool Allowed;
        public Risk Risk;                   // Forbidden when refused
        public string Code = "ok";          // "ok", or the code of the rule that refused it
        public string Text = "";
        public List<PlanCheck> Checks = new List<PlanCheck>();

        public override string ToString() { return Op + ": " + (Allowed ? "allowed, " + Risk : "refused " + Code + " (" + Text + ")"); }
    }

    /// <summary>
    /// Write to real disks, per operation. ALL false in this version: planning and Dry Run work, execution (stage 5, PartExec)
    /// will consult these and Safety refuses every plan while one of its operations is off. Read-only fields: no API changes them.
    /// </summary>
    internal static class PartFeatures
    {
        public static readonly bool CreatePartition = false;
        public static readonly bool DeletePartition = false;
        public static readonly bool Format = false;
        public static readonly bool Shrink = false;
        public static readonly bool Extend = false;
        public static readonly bool SetLabel = false;
        public static readonly bool SetLetter = false;
        public static readonly bool RemoveLetter = false;
        public static readonly bool SetActive = false;
        public static readonly bool Hide = false;
        public static readonly bool Unhide = false;
        public static readonly bool InitializeDisk = false;
        public static readonly bool Move = false;
        public static readonly bool Merge = false;
        public static readonly bool Split = false;
        public static readonly bool CopyPartition = false;
        public static readonly bool ConvertMbrToGpt = false;
        public static readonly bool ConvertGptToMbr = false;
        public static readonly bool ExtendFromNeighbour = false;

        public static bool Enabled(OpKind k)
        {
            switch (k)
            {
                case OpKind.CreatePartition: return CreatePartition;
                case OpKind.DeletePartition: return DeletePartition;
                case OpKind.Format: return Format;
                case OpKind.Shrink: return Shrink;
                case OpKind.Extend: return Extend;
                case OpKind.SetLabel: return SetLabel;
                case OpKind.SetLetter: return SetLetter;
                case OpKind.RemoveLetter: return RemoveLetter;
                case OpKind.SetActive: return SetActive;
                case OpKind.Hide: return Hide;
                case OpKind.Unhide: return Unhide;
                case OpKind.InitializeDisk: return InitializeDisk;
                case OpKind.Move: return Move;
                case OpKind.Merge: return Merge;
                case OpKind.Split: return Split;
                case OpKind.CopyPartition: return CopyPartition;
                case OpKind.ConvertMbrToGpt: return ConvertMbrToGpt;
                case OpKind.ConvertGptToMbr: return ConvertGptToMbr;
                case OpKind.ExtendFromNeighbour: return ExtendFromNeighbour;
                default: return false;
            }
        }
    }

    /// <summary>Sizes as the user types them, and as they are shown. Binary units: 1 KB = 1024, 1 MB = 2^20, 1 GB = 2^30, 1 TB = 2^40 bytes.</summary>
    internal static class PartSize
    {
        public const long KiB = 1024, MiB = 1024 * 1024, GiB = 1024L * 1024 * 1024, TiB = 1024L * 1024 * 1024 * 1024;

        /// <summary>
        /// "123" or "123 B" (bytes), "100 MB" / "100M" / "100 MiB", "1.5 GB" / "1,5 GB", "2 TB"; K/KB/KiB too. Case and spaces are ignored.
        /// The result is rounded down to a whole byte. Codes: size.empty, size.negative, size.invalid, size.unit, size.overflow.
        /// </summary>
        public static bool TryParse(string text, out long bytes, out string code)
        {
            bytes = 0; code = null;
            string s = (text ?? "").Trim().Replace(" ", "").Replace("\u00A0", "");
            if (s.Length == 0) { code = "size.empty"; return false; }
            if (s[0] == '-' || s[0] == '\u2212') { code = "size.negative"; return false; }
            if (s[0] == '+') s = s.Substring(1);
            int i = 0, seps = 0, digits = 0;
            while (i < s.Length && ((s[i] >= '0' && s[i] <= '9') || s[i] == '.' || s[i] == ','))
            {
                if (s[i] == '.' || s[i] == ',') seps++; else digits++;
                i++;
            }
            if (digits == 0 || seps > 1) { code = "size.invalid"; return false; }
            string num = s.Substring(0, i).Replace(',', '.'), unit = s.Substring(i).ToLowerInvariant();
            long mult;
            switch (unit)
            {
                case "": case "b": case "byte": case "bytes": mult = 1; break;
                case "k": case "kb": case "kib": mult = KiB; break;
                case "m": case "mb": case "mib": mult = MiB; break;
                case "g": case "gb": case "gib": mult = GiB; break;
                case "t": case "tb": case "tib": mult = TiB; break;
                default: code = unit.IndexOfAny("0123456789.,-+".ToCharArray()) >= 0 ? "size.invalid" : "size.unit"; return false;
            }
            if (num.IndexOf('.') < 0 ? num.TrimStart('0').Length > 19 : num.Substring(0, num.IndexOf('.')).TrimStart('0').Length > 19)
            {
                code = "size.overflow"; return false;
            }
            if (num.Length > 40) { code = "size.invalid"; return false; }       // absurdly many decimals
            decimal v;
            if (!decimal.TryParse(num, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v)) { code = "size.invalid"; return false; }
            try
            {
                decimal b = decimal.Floor(v * mult);
                if (b > long.MaxValue) { code = "size.overflow"; return false; }
                bytes = (long)b;
            }
            catch (OverflowException) { code = "size.overflow"; return false; }
            return true;
        }

        public static string Message(string code)
        {
            switch (code)
            {
                case "size.empty": return "No size was entered.";
                case "size.negative": return "A size cannot be negative.";
                case "size.unit": return "Unknown unit; use B, MB, GB or TB (binary: 1 MB = 1,048,576 bytes).";
                case "size.overflow": return "The size is too large.";
                default: return "The size is not a number.";
            }
        }

        /// <summary>"512 B", "100 MB", "1.5 GB", "7 TB" (binary units, up to two decimals, invariant culture).</summary>
        public static string Format(long bytes)
        {
            if (bytes < 0) return "-" + Format(bytes == long.MinValue ? long.MaxValue : -bytes);
            long[] units = { TiB, GiB, MiB, KiB };
            string[] names = { "TB", "GB", "MB", "KB" };
            for (int i = 0; i < units.Length; i++)
                if (bytes >= units[i])
                {
                    decimal v = decimal.Round((decimal)bytes / units[i], 2, MidpointRounding.AwayFromZero);
                    return v.ToString("0.##", CultureInfo.InvariantCulture) + " " + names[i];
                }
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        /// <summary>v rounded down to a multiple of unit (unit &gt; 0; negative v gives 0 or less, never more).</summary>
        public static long AlignDown(long v, long unit)
        {
            if (unit <= 0) return v;
            long r = v % unit;
            return r >= 0 ? v - r : v - r - unit;
        }

        public static bool TryAdd(long a, long b, out long sum)
        {
            sum = 0;
            if (b > 0 && a > long.MaxValue - b) return false;
            if (b < 0 && a < long.MinValue - b) return false;
            sum = a + b;
            return true;
        }
    }

    /// <summary>File system rules of section 3: what can be formatted, size limits, labels. Limits are conservative planning limits;
    /// Windows checks again at execution (stage 5).</summary>
    internal static class FsRules
    {
        const long MiB = PartSize.MiB, GiB = PartSize.GiB, TiB = PartSize.TiB;

        public static bool IsWindowsFs(FsKind f)
        {
            return f == FsKind.Ntfs || f == FsKind.Fat12 || f == FsKind.Fat16 || f == FsKind.Fat32 || f == FsKind.ExFat || f == FsKind.ReFS;
        }

        /// <summary>Linux file systems, swap and encrypted containers: recognised only, never changed.</summary>
        public static bool IsReadOnlyFs(FsKind f)
        {
            return f == FsKind.Ext2 || f == FsKind.Ext3 || f == FsKind.Ext4 || f == FsKind.Xfs || f == FsKind.Btrfs || f == FsKind.Swap ||
                   f == FsKind.BitLocker || f == FsKind.Luks;
        }

        public static bool CanFormatTo(FsKind f) { return f == FsKind.Ntfs || f == FsKind.Fat32 || f == FsKind.ExFat || f == FsKind.Fat16 || f == FsKind.ReFS; }

        public static long MinSize(FsKind f)
        {
            switch (f)
            {
                case FsKind.Ntfs: return 8 * MiB;
                case FsKind.Fat16: return 8 * MiB;
                case FsKind.Fat32: return 64 * MiB;
                case FsKind.ExFat: return 1 * MiB;
                case FsKind.ReFS: return 2 * GiB;
                default: return MiB;
            }
        }

        /// <summary>Largest volume. FAT32: 32 GiB, the limit of Windows' own format. FAT16: 4 GiB. NTFS: cluster * (2^32 - 1), 256 TiB with the default.</summary>
        public static long MaxSize(FsKind f, int cluster)
        {
            switch (f)
            {
                case FsKind.Fat16: return 4 * GiB;
                case FsKind.Fat32: return 32 * GiB;
                case FsKind.ExFat: return 128L * 1024 * TiB;
                case FsKind.ReFS: return 32L * 1024 * TiB;
                case FsKind.Ntfs: return cluster > 0 ? (long)cluster * 0xFFFFFFFFL : 256 * TiB - 64 * 1024;
                default: return long.MaxValue;
            }
        }

        /// <summary>0 = default; else a power of two from the logical sector up to the file system's maximum.</summary>
        public static bool ClusterOk(FsKind f, int cluster, int logicalSector)
        {
            if (cluster == 0) return true;
            if (cluster < 512 || cluster < logicalSector || (cluster & (cluster - 1)) != 0) return false;
            switch (f)
            {
                case FsKind.ReFS: return cluster == 4096 || cluster == 65536;
                case FsKind.Ntfs: return cluster <= 2 * 1024 * 1024;
                case FsKind.ExFat: return cluster <= 32 * 1024 * 1024;
                default: return cluster <= 64 * 1024;
            }
        }

        public static bool LabelOk(FsKind f, string label)
        {
            string s = label ?? "";
            foreach (char ch in s) if (ch < 32 || ch == 127) return false;
            switch (f)
            {
                case FsKind.Ntfs: case FsKind.ReFS: return s.Length <= 32;
                case FsKind.ExFat: return s.Length <= 15;
                case FsKind.Fat12: case FsKind.Fat16: case FsKind.Fat32:
                    if (s.Length > 11) return false;
                    foreach (char ch in s) if ("*?.,;:/\\|+=<>[]\"".IndexOf(ch) >= 0 || ch > 127) return false;
                    return true;
                default: return false;
            }
        }

        /// <summary>"D", "d:", "D:\" -> "D:"; "" when it is not a letter C..Z.</summary>
        public static string NormLetter(string letter)
        {
            string s = (letter ?? "").Trim().TrimEnd('\\').TrimEnd(':').ToUpperInvariant();
            if (s.Length != 1 || s[0] < 'C' || s[0] > 'Z') return "";
            return s + ":";
        }

        /// <summary>
        /// The drive letters in a volume's mount list ("C:", "C: D:\Mount\Data"). Only tokens that are exactly a letter and a colon
        /// ("X:", or the root "X:\") count: a folder mount point is not a drive letter, and the pieces of a folder path that contains
        /// spaces ("D:\My x") must not turn into letters (T18, L8). A colon cannot occur in a folder name, so "X:" never comes from a path.
        /// </summary>
        public static List<string> SplitLetters(string letters)
        {
            List<string> r = new List<string>();
            foreach (string x in (letters ?? "").Split(new char[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!(x.Length == 2 && x[1] == ':') && !(x.Length == 3 && x[1] == ':' && x[2] == '\\')) continue;
                string n = NormLetter(x);
                if (n.Length > 0 && !r.Contains(n)) r.Add(n);
            }
            return r;
        }
    }

    /// <summary>What the planner and Safety know about one disk besides its layout. Built by the caller; nothing here queries the system.</summary>
    internal sealed class DiskContext
    {
        public DiskLayout Layout;
        public DiskInfo Disk;               // null: unknown (tests); volume protection then cannot be checked and Safety fails
        public HealthReport Health;         // null: unknown
        public bool StateKnown;             // ReadOnly / Offline were actually read (MSFT_Disk); false: Safety cannot check them
        public bool ReadOnly, Offline;
        public bool JobRunning;             // a backup / restore / clone is running (the shared lock with Engine)
        public string SystemLetter = "";    // drive of the Windows folder ("C:")
        public string ProgramLetter = "";   // drive of this program
        public List<string> LettersInUse = new List<string>();     // all drive letters of the machine, for SetLetter
        /// <summary>GPT disk GUIDs and MBR signatures (SignatureOf) of every OTHER attached disk, for the duplicate check in Safety.
        /// Null: not known (some other disk could not be read), and Safety cannot check it (T18, H1).</summary>
        public List<string> OtherSignatures;

        public bool IsDynamic { get { return HasKind(PartKind.Dynamic); } }
        public bool IsStorageSpaces { get { return HasKind(PartKind.StorageSpaces); } }

        /// <summary>The disk holds LVM or software RAID members, or a BitLocker / LUKS container (in a partition or over the whole disk).
        /// Such a disk is read-only as a whole: a change to one part can break the container that spans the rest (T18, M1).</summary>
        public bool HasForeignContainer
        {
            get
            {
                if (Layout == null) return false;
                if (Layout.WholeDiskFs == FsKind.BitLocker || Layout.WholeDiskFs == FsKind.Luks) return true;
                foreach (PartEntry p in Layout.Partitions)
                    if (p.Kind == PartKind.LinuxLvm || p.Kind == PartKind.LinuxRaid || p.Fs == FsKind.BitLocker || p.Fs == FsKind.Luks) return true;
                return false;
            }
        }

        /// <summary>"GPT:{guid}" or "MBR:XXXXXXXX" of a layout; null when it has none (no table, an all-zero GUID or signature).</summary>
        public static string SignatureOf(DiskLayout l)
        {
            if (l == null) return null;
            if (l.Style == TableStyle.Gpt) return l.DiskGuid != Guid.Empty ? "GPT:" + l.DiskGuid.ToString("D").ToUpperInvariant() : null;
            if (l.Style == TableStyle.Mbr) return l.MbrSignature != 0 ? "MBR:" + l.MbrSignature.ToString("X8") : null;
            return null;
        }

        bool HasKind(PartKind k)
        {
            if (Layout == null) return false;
            foreach (PartEntry p in Layout.Partitions) if (p.Kind == k) return true;
            return false;
        }

        /// <summary>The context with the system and program drive letters of the running Windows filled in (string operations only).</summary>
        public static DiskContext Of(DiskLayout layout, DiskInfo disk, HealthReport health)
        {
            DiskContext c = new DiskContext();
            c.Layout = layout; c.Disk = disk; c.Health = health;
            try { c.SystemLetter = DriveOf(Environment.SystemDirectory); } catch (Exception) { c.SystemLetter = ""; }
            try { c.ProgramLetter = DriveOf(System.Reflection.Assembly.GetExecutingAssembly().Location); } catch (Exception) { c.ProgramLetter = ""; }
            return c;
        }

        public static string DriveOf(string path)
        {
            string p = path ?? "";
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && p.Length > 6 && p[5] == ':') p = p.Substring(4);
            return p.Length >= 2 && p[1] == ':' ? FsRules.NormLetter(p.Substring(0, 1)) : "";
        }

        /// <summary>The volume that starts where the partition starts (DiskInfo.Volumes, from the disk extents); null when none or unknown.</summary>
        public VolumeInfo VolumeAt(long start)
        {
            if (Disk == null || start < 0) return null;
            foreach (VolumeInfo v in Disk.Volumes) if (v.Offset == start) return v;
            return null;
        }

        bool AnyVolumeHas(string letter)
        {
            foreach (VolumeInfo v in Disk.Volumes) if (FsRules.SplitLetters(v.Letters).Contains(letter)) return true;
            return false;
        }

        /// <summary>A Valid partition of the layout starts at the offset (a volume can be matched to it).</summary>
        bool PartitionStartsAt(long offset)
        {
            if (Layout == null || offset <= 0) return false;
            foreach (PartEntry q in Layout.Partitions) if (q.Valid && !q.IsExtended && q.Start == offset) return true;
            return false;
        }

        /// <summary>
        /// The drive letters on this disk that the running Windows or this program needs: the system drive, the drives with a page
        /// file, the program's drive (each when the disk is flagged for it or a volume of this disk has the letter).
        /// </summary>
        List<string> NeededLetters()
        {
            List<string> r = new List<string>();
            string sl = FsRules.NormLetter(SystemLetter);
            if (sl.Length > 0 && (Disk.IsSystem || AnyVolumeHas(sl))) r.Add(sl);
            foreach (string pf in Disk.PageFiles) { string pl = DriveOf(pf); if (pl.Length > 0 && !r.Contains(pl)) r.Add(pl); }
            string gl = FsRules.NormLetter(ProgramLetter);
            if (gl.Length > 0 && (Disk.HoldsProgram || AnyVolumeHas(gl)) && !r.Contains(gl)) r.Add(gl);
            return r;
        }

        /// <summary>
        /// Why the running Windows needs this partition (volume.system, volume.boot, volume.pagefile, volume.program), or null.
        /// When the disk is known to hold one of them but the volume cannot be told (no matching letter on this disk), every
        /// partition of the disk counts as protected. Also every partition when the protection of the disk is not known
        /// (volume.protection-unknown, T18 H2), or when a needed letter is on a volume of this disk that no partition starts at
        /// (volume.protected-unmatched, T18 H3). Null also when Disk is unknown (tests only): Safety treats that as "cannot check".
        /// </summary>
        public string ProtectedReason(PartEntry p)
        {
            if (Disk == null || p == null || !p.Valid) return null;
            if (!Disk.ProtectionKnown) return "volume.protection-unknown";

            // A needed letter that sits on a volume of this disk, but the volume cannot be placed on a partition of the table.
            List<string> needed = NeededLetters();
            foreach (VolumeInfo v in Disk.Volumes)
            {
                List<string> vl = FsRules.SplitLetters(v.Letters);
                foreach (string n in needed)
                    if (vl.Contains(n) && !PartitionStartsAt(v.Offset)) return "volume.protected-unmatched";
            }
            // The boot partition cannot be told on this disk: no EFI system partition, and on MBR no active partition.
            if (Disk.IsBoot && Layout != null)
            {
                bool candidate = false;
                foreach (PartEntry q in Layout.Partitions)
                    if (q.Valid && (q.Kind == PartKind.Efi || (Layout.Style == TableStyle.Mbr && q.Active))) candidate = true;
                if (!candidate) return "volume.protected-unmatched";
            }

            VolumeInfo own = VolumeAt(p.Start);
            List<string> letters = own != null ? FsRules.SplitLetters(own.Letters) : new List<string>();
            if (Disk.IsBoot && (p.Kind == PartKind.Efi || (Layout != null && Layout.Style == TableStyle.Mbr && p.Active))) return "volume.boot";
            if (Disk.IsSystem)
            {
                string sl = FsRules.NormLetter(SystemLetter);
                if (sl.Length == 0 || !AnyVolumeHas(sl) || letters.Contains(sl)) return "volume.system";
            }
            else
            {
                string sl = FsRules.NormLetter(SystemLetter);
                if (sl.Length > 0 && letters.Contains(sl)) return "volume.system";
            }
            foreach (string pf in Disk.PageFiles)
            {
                string pl = DriveOf(pf);
                if (pl.Length == 0 || !AnyVolumeHas(pl) || letters.Contains(pl)) return "volume.pagefile";
            }
            string gl = FsRules.NormLetter(ProgramLetter);
            if (Disk.HoldsProgram)
            {
                if (gl.Length == 0 || !AnyVolumeHas(gl) || letters.Contains(gl)) return "volume.program";
            }
            else if (gl.Length > 0 && letters.Contains(gl)) return "volume.program";
            return null;
        }
    }

    /// <summary>The virtual disk: a private copy of the layout plus what the table does not hold (labels, letters), by partition start.</summary>
    internal sealed class PlanState
    {
        public DiskLayout Layout;
        public Dictionary<long, string> Labels = new Dictionary<long, string>();
        public Dictionary<long, string> Letters = new Dictionary<long, string>();     // "D:" or "" (none); missing = unknown
        public HashSet<long> Created = new HashSet<long>();     // partitions created by this plan (they hold no data yet)
        public HashSet<long> Touched = new HashSet<long>();     // created, formatted or resized by this plan

        public static PlanState From(DiskContext ctx)
        {
            PlanState s = new PlanState();
            s.Layout = ctx.Layout.Clone();
            if (ctx.Disk != null)
                foreach (PartEntry p in s.Layout.Partitions)
                {
                    if (!p.Valid || p.IsExtended) continue;
                    VolumeInfo v = ctx.VolumeAt(p.Start);
                    s.Labels[p.Start] = v != null ? v.Label ?? "" : "";
                    List<string> l = v != null ? FsRules.SplitLetters(v.Letters) : new List<string>();
                    s.Letters[p.Start] = l.Count > 0 ? string.Join(" ", l.ToArray()) : "";
                }
            return s;
        }

        public PlanState Copy()
        {
            PlanState s = new PlanState();
            s.Layout = Layout.Clone();
            s.Labels = new Dictionary<long, string>(Labels);
            s.Letters = new Dictionary<long, string>(Letters);
            s.Created = new HashSet<long>(Created);
            s.Touched = new HashSet<long>(Touched);
            return s;
        }

        /// <summary>null: unknown.</summary>
        public string LabelOf(PartEntry p) { string v; return p != null && Labels.TryGetValue(p.Start, out v) ? v : null; }
        public string LetterOf(PartEntry p) { string v; return p != null && Letters.TryGetValue(p.Start, out v) ? v : null; }

        public PartEntry Find(long start, long length)
        {
            foreach (PartEntry p in Layout.Partitions) if (p.Valid && p.Start == start && p.Length == length) return p;
            return null;
        }

        public PartEntry FindAt(long start)
        {
            foreach (PartEntry p in Layout.Partitions) if (p.Valid && !p.IsExtended && p.Start == start) return p;
            return null;
        }
    }

    /// <summary>Geometry helpers on a layout: free space (the parser's rules), the space after a partition, MBR counts.</summary>
    internal static class PartGeometry
    {
        public const long MiB = PartSize.MiB;
        public const ulong MbrMaxSectors = 1UL << 32;
        public const ulong GptHidden = 0x4000000000000000UL;        // GPT basic data attribute bit 62: hidden (bit 63 is "no drive letter", bit 60 read-only)

        /// <summary>Recomputes l.Free exactly as PartLayout does after parsing (same usable range, extended container, 1 MiB alignment).</summary>
        public static void ComputeFree(DiskLayout l)
        {
            l.Free.Clear();
            int S = l.LogicalSector;
            if (S <= 0) return;
            long diskBytes = l.SectorCount * S;
            long uStart, uEnd;
            if (l.Style == TableStyle.Raw) { uStart = 0; uEnd = diskBytes; }
            else if ((l.Style == TableStyle.Gpt || l.Style == TableStyle.Mbr) && l.FirstUsableLba >= 0 && l.LastUsableLba >= l.FirstUsableLba)
            {
                uStart = l.FirstUsableLba * S;
                uEnd = Math.Min(diskBytes, (l.LastUsableLba + 1) * S);
            }
            else return;
            if (l.Style == TableStyle.Raw && l.WholeDiskFs != FsKind.Unknown) return;

            List<long[]> occ = new List<long[]>();
            PartEntry ext = null;
            foreach (PartEntry e in l.Partitions)
            {
                if (!e.Valid || e.IsLogical) continue;
                occ.Add(new long[] { e.Start, e.End });
                if (e.IsExtended && ext == null) ext = e;
            }
            Gaps(l, uStart, uEnd, occ, false);
            if (ext != null && ext.InsideDisk)
            {
                List<long[]> lo = new List<long[]>();
                foreach (PartEntry e in l.Partitions)
                    if (e.Valid && e.IsLogical) lo.Add(new long[] { Math.Max(e.EbrLba, 0) * S, e.End });
                Gaps(l, ext.Start, Math.Min(ext.End, uEnd), lo, true);
            }
            l.Free.Sort(delegate(FreeSpan a, FreeSpan b) { return a.Start.CompareTo(b.Start); });
        }

        static void Gaps(DiskLayout l, long from, long to, List<long[]> occ, bool inside)
        {
            occ.Sort(delegate(long[] a, long[] b) { return a[0].CompareTo(b[0]); });
            long cur = from;
            foreach (long[] o in occ)
            {
                if (o[0] > cur) Emit(l, cur, Math.Min(o[0], to), inside);
                if (o[1] > cur) cur = o[1];
                if (cur >= to) return;
            }
            Emit(l, cur, to, inside);
        }

        static void Emit(DiskLayout l, long a, long b, bool inside)
        {
            if (b <= a) return;
            long first = Math.Max(a, 1) + (inside ? l.LogicalSector : 0);
            if (first > long.MaxValue - MiB) return;
            long al = first % MiB == 0 ? first : first + (MiB - first % MiB);
            long ae = b - b % l.PhysicalSector;
            if (ae - al < MiB) return;
            FreeSpan f = new FreeSpan();
            f.Start = a; f.Length = b - a; f.AlignedStart = al; f.AlignedLength = ae - al; f.InsideExtended = inside;
            l.Free.Add(f);
        }

        /// <summary>The free span whose aligned part holds [start, start + length); null when none does.</summary>
        public static FreeSpan SpanFor(DiskLayout l, long start, long length)
        {
            long end;
            if (start < 0 || length <= 0 || !PartSize.TryAdd(start, length, out end)) return null;
            foreach (FreeSpan f in l.Free)
                if (start >= f.AlignedStart && end <= f.AlignedStart + f.AlignedLength) return f;
            return null;
        }

        /// <summary>Free space that begins right where the partition ends (inside the container for a logical one); null when none.</summary>
        public static FreeSpan After(DiskLayout l, PartEntry p)
        {
            if (p == null || !p.Valid) return null;
            foreach (FreeSpan f in l.Free)
                if (f.Start == p.End && f.InsideExtended == p.IsLogical) return f;
            return null;
        }

        /// <summary>Largest new length for Extend (to the end of the aligned part of the space after it); -1 when there is none.</summary>
        public static long MaxExtendLength(DiskLayout l, PartEntry p)
        {
            FreeSpan f = After(l, p);
            return f == null ? -1 : f.AlignedStart + f.AlignedLength - p.Start;
        }

        public static int Primaries(DiskLayout l)
        {
            int n = 0;
            foreach (PartEntry p in l.Partitions) if (p.IsPrimary) n++;
            return n;
        }

        public static int Logicals(DiskLayout l)
        {
            int n = 0;
            foreach (PartEntry p in l.Partitions) if (p.IsLogical) n++;
            return n;
        }

        public static bool IsHidden(DiskLayout l, PartEntry p)
        {
            if (l.Style == TableStyle.Gpt) return (p.Attributes & GptHidden) != 0;
            switch (p.MbrType)
            {
                case 0x11: case 0x14: case 0x16: case 0x17: case 0x1B: case 0x1C: case 0x1E: return true;
                default: return false;
            }
        }

        /// <summary>MBR types that have a hidden twin (+0x10): FAT12/16/32, NTFS/exFAT/ReFS (0x07).</summary>
        public static bool MbrHideable(byte t)
        {
            switch (t)
            {
                case 0x01: case 0x04: case 0x06: case 0x07: case 0x0B: case 0x0C: case 0x0E:
                case 0x11: case 0x14: case 0x16: case 0x17: case 0x1B: case 0x1C: case 0x1E: return true;
                default: return false;
            }
        }

        public static byte MbrTypeFor(FsKind f)
        {
            switch (f)
            {
                case FsKind.Fat32: return 0x0C;
                case FsKind.Fat16: return 0x0E;
                default: return 0x07;
            }
        }

        /// <summary>Table order as the parser produces it: GPT by slot; MBR primaries by slot, then logicals by position (renumbered 5, 6, ...).</summary>
        public static void Order(DiskLayout l)
        {
            if (l.Style == TableStyle.Gpt)
            {
                l.Partitions.Sort(delegate(PartEntry a, PartEntry b) { return a.Slot.CompareTo(b.Slot); });
                return;
            }
            List<PartEntry> pri = new List<PartEntry>(), log = new List<PartEntry>();
            foreach (PartEntry p in l.Partitions) (p.IsLogical ? log : pri).Add(p);
            pri.Sort(delegate(PartEntry a, PartEntry b) { return a.Slot.CompareTo(b.Slot); });
            log.Sort(delegate(PartEntry a, PartEntry b) { return a.Start.CompareTo(b.Start); });
            for (int i = 0; i < log.Count; i++) { log[i].Index = 5 + i; log[i].Slot = i; }
            l.Partitions.Clear();
            l.Partitions.AddRange(pri);
            l.Partitions.AddRange(log);
        }
    }

    /// <summary>
    /// Section 3-5 rules: whether an operation may be planned on a partition, a free span or the disk, with its risk.
    /// For(...) gives the list for a target (operations without parameters checked generically); Check(...) checks one concrete
    /// operation with its parameters against a (virtual) state.
    /// </summary>
    internal static class Capabilities
    {
        const long MiB = PartSize.MiB;

        public static readonly OpKind[] PartitionOps = {
            OpKind.DeletePartition, OpKind.Format, OpKind.Shrink, OpKind.Extend, OpKind.SetLabel, OpKind.SetLetter, OpKind.RemoveLetter,
            OpKind.SetActive, OpKind.Hide, OpKind.Unhide, OpKind.Move, OpKind.Merge, OpKind.Split, OpKind.CopyPartition, OpKind.ExtendFromNeighbour };
        public static readonly OpKind[] DiskOps = { OpKind.InitializeDisk, OpKind.ConvertMbrToGpt, OpKind.ConvertGptToMbr };

        public static bool IsStageLater(OpKind k)
        {
            return k == OpKind.Move || k == OpKind.Merge || k == OpKind.Split || k == OpKind.CopyPartition ||
                   k == OpKind.ConvertMbrToGpt || k == OpKind.ConvertGptToMbr || k == OpKind.ExtendFromNeighbour;
        }

        public static List<OpCheck> For(DiskContext ctx, PartEntry p) { return For(ctx, PlanState.From(ctx), p); }
        public static List<OpCheck> For(DiskContext ctx, FreeSpan s) { return For(ctx, PlanState.From(ctx), s); }
        public static List<OpCheck> ForDisk(DiskContext ctx) { return ForDisk(ctx, PlanState.From(ctx)); }

        public static List<OpCheck> For(DiskContext ctx, PlanState st, PartEntry p)
        {
            List<OpCheck> r = new List<OpCheck>();
            foreach (OpKind k in PartitionOps)
            {
                PartOp o = PartOp.Of(k, p);
                if (k == OpKind.Format) o.Fs = FsKind.Ntfs;
                r.Add(Evaluate(ctx, st, o, true));
            }
            return r;
        }

        public static List<OpCheck> For(DiskContext ctx, PlanState st, FreeSpan s)
        {
            List<OpCheck> r = new List<OpCheck>();
            r.Add(Evaluate(ctx, st, PartOp.CreateIn(s, 0), true));
            return r;
        }

        public static List<OpCheck> ForDisk(DiskContext ctx, PlanState st)
        {
            List<OpCheck> r = new List<OpCheck>();
            foreach (OpKind k in DiskOps)
            {
                PartOp o = PartOp.Of(k, null);
                if (k == OpKind.InitializeDisk) o.Style = TableStyle.Gpt;
                r.Add(Evaluate(ctx, st, o, true));
            }
            return r;
        }

        /// <summary>One concrete operation with its parameters against the state (the base layout when st is null).</summary>
        public static OpCheck Check(DiskContext ctx, PlanState st, PartOp op)
        {
            return Evaluate(ctx, st ?? PlanState.From(ctx), op, false);
        }

        public static Risk BaseRisk(OpKind k)
        {
            switch (k)
            {
                case OpKind.SetLabel: case OpKind.SetLetter: case OpKind.RemoveLetter: case OpKind.CreatePartition: return Risk.Low;
                case OpKind.Shrink: case OpKind.Extend: case OpKind.SetActive: case OpKind.Hide: case OpKind.Unhide: return Risk.Elevated;
                case OpKind.Format: case OpKind.DeletePartition: case OpKind.InitializeDisk: return Risk.Critical;
                default: return Risk.Forbidden;
            }
        }

        sealed class Rules
        {
            public readonly List<PlanCheck> Trail = new List<PlanCheck>();
            public string Code, Text;

            public bool Need(string code, bool ok, string text)
            {
                Trail.Add(new PlanCheck(code, ok ? CheckState.Passed : CheckState.Failed, text));
                if (!ok && Code == null) { Code = code; Text = text; }
                return ok;
            }
        }

        static OpCheck No(PartOp op, Rules r)
        {
            OpCheck c = new OpCheck();
            c.Op = op.Kind; c.Allowed = false; c.Risk = Risk.Forbidden; c.Code = r.Code; c.Text = r.Text; c.Checks = r.Trail;
            return c;
        }

        static OpCheck Yes(PartOp op, Risk risk, Rules r)
        {
            OpCheck c = new OpCheck();
            c.Op = op.Kind; c.Allowed = true; c.Risk = risk; c.Code = "ok"; c.Text = "Allowed (" + risk + ")."; c.Checks = r.Trail;
            return c;
        }

        /// <summary>generic: no parameters yet (the list for a target); the parameter rules are skipped.</summary>
        internal static OpCheck Evaluate(DiskContext ctx, PlanState st, PartOp op, bool generic)
        {
            Rules r = new Rules();
            if (op == null) { op = new PartOp(); r.Need("op.missing", false, "No operation."); return No(op, r); }
            if (!r.Need("stage.not-available", !IsStageLater(op.Kind),
                "Move, merge, split, copy, MBR/GPT conversion and extending from a neighbour are not available in this version (stages 7-8).")) return No(op, r);
            if (ctx == null || ctx.Layout == null || st == null || st.Layout == null) { r.Need("context.missing", false, "No disk layout to plan against."); return No(op, r); }
            DiskLayout b = ctx.Layout, l = st.Layout;
            int S = l.LogicalSector > 0 ? l.LogicalSector : 512;

            // ---- initialising: only a disk that was read completely and holds nothing (T18, H4)
            if (op.Kind == OpKind.InitializeDisk)
            {
                if (!r.Need("init.read-failed", !b.ReadFailed && !b.Has("read.failed") && !b.Has("read.mbr") && !b.Has("read.open-failed"),
                    "Every sector the check needs must have been read; a disk with read errors is not initialised.")) return No(op, r);
                if (!r.Need("init.has-data", b.WholeDiskFs == FsKind.Unknown && !b.HasUnknownData,
                    "The disk must hold no data: a file system, a container or unknown data was found on it although it has no partition table.")) return No(op, r);
            }

            // ---- the disk
            if (!r.Need("disk.read-only", !ctx.ReadOnly, "The disk must not be read-only.")) return No(op, r);
            if (!r.Need("disk.offline", !ctx.Offline, "The disk must be online.")) return No(op, r);
            if (!r.Need("disk.job-running", !ctx.JobRunning, "No backup, restore or clone may be running.")) return No(op, r);
            if (!r.Need("table.damaged", !b.HasErrors, "The partition table must be consistent; a damaged table (errors in the layout check) blocks every change.")) return No(op, r);
            if (!r.Need("disk.dynamic", !ctx.IsDynamic, "Dynamic disks (LDM) are read-only.")) return No(op, r);
            if (!r.Need("disk.storage-spaces", !ctx.IsStorageSpaces, "Storage Spaces members are read-only.")) return No(op, r);
            if (!r.Need("disk.hybrid-mbr", !b.HybridMbr, "Disks with a hybrid MBR are read-only.")) return No(op, r);
            if (!r.Need("disk.foreign-container", !ctx.HasForeignContainer,
                "Disks with LVM or RAID members or a BitLocker or LUKS container are read-only as a whole.")) return No(op, r);
            if (!r.Need("disk.style-unknown", l.Style != TableStyle.Unknown, "The partition style must be known (MBR, GPT or not initialised).")) return No(op, r);
            if (!r.Need("disk.superfloppy", !(l.Style == TableStyle.Raw && l.WholeDiskFs != FsKind.Unknown),
                "A disk with a file system over the whole disk and no partition table is read-only.")) return No(op, r);

            if (op.Kind == OpKind.InitializeDisk) return Initialize(ctx, l, op, generic, r);
            if (!r.Need("disk.not-initialized", l.Style != TableStyle.Raw, "The disk has no partition table; only initialising it (GPT or MBR) is possible.")) return No(op, r);
            if (op.Kind == OpKind.CreatePartition) return Create(l, op, generic, S, r);

            // ---- a partition
            PartEntry p = st.Find(op.TargetStart, op.TargetLength);
            if (!r.Need("target.not-found", p != null, "The partition must exist at offset " + op.TargetStart + " with length " + op.TargetLength + " in the planned layout.")) return No(op, r);
            if (!r.Need("part.invalid", p.Valid && p.InsideDisk, "The partition must lie inside the disk.")) return No(op, r);
            if (p.IsExtended)
            {
                if (!r.Need("part.extended", op.Kind == OpKind.DeletePartition, "The extended container itself can only be deleted, and only when empty.")) return No(op, r);
                if (!r.Need("part.extended-not-empty", PartGeometry.Logicals(l) == 0, "The extended container must hold no logical partitions to be deleted.")) return No(op, r);
                return Yes(op, Risk.Low, r);
            }
            bool created = st.Created.Contains(p.Start);
            PartKind k = p.Kind;
            if (!r.Need("part.protected-kind", k != PartKind.Efi && k != PartKind.Msr && k != PartKind.Recovery && k != PartKind.Oem && k != PartKind.BiosBoot,
                "EFI system, Microsoft reserved, recovery, OEM and BIOS boot partitions are protected.")) return No(op, r);
            if (!r.Need("part.foreign-kind", k == PartKind.BasicData,
                "Only Windows basic data partitions can be changed; Linux, Apple and unknown partition types are read-only.")) return No(op, r);
            if (!r.Need("fs.read-only", !FsRules.IsReadOnlyFs(p.Fs), "Linux file systems, swap, BitLocker and LUKS are recognised only and are read-only.")) return No(op, r);
            // UnknownData (written, not recognised) is not refused here: it may be deleted or formatted, both Critical (section 3, "RAW / unknown").
            if (!r.Need("fs.unknown", p.Fs != FsKind.Unknown, "The partition's contents must have been examined.")) return No(op, r);
            if (op.Kind != OpKind.SetLabel)
            {
                string why = created ? null : ctx.ProtectedReason(p);
                if (!r.Need(why ?? "volume.protected", why == null,
                    "The volume must not be needed by the running Windows (system, boot, page file, this program)" + (why != null ? ": " + why + "." : "."))) return No(op, r);
            }

            switch (op.Kind)
            {
                case OpKind.DeletePartition:
                    return Yes(op, created ? Risk.Low : Risk.Critical, r);

                case OpKind.Format:
                {
                    if (generic)
                    {
                        if (!r.Need("format.no-target", p.Length >= FsRules.MinSize(FsKind.ExFat), "The partition must be large enough for a file system.")) return No(op, r);
                        return Yes(op, created ? Risk.Low : Risk.Critical, r);
                    }
                    FsKind f = op.Fs;
                    if (!r.Need("format.fs-unsupported", FsRules.CanFormatTo(f), "Format to NTFS, FAT32, exFAT, FAT16 or ReFS only.")) return No(op, r);
                    if (f == FsKind.Fat32 && !r.Need("format.fat32-too-large", p.Length <= FsRules.MaxSize(f, 0), "FAT32 is formatted up to 32 GB only (as Windows does).")) return No(op, r);
                    if (f == FsKind.Fat16 && !r.Need("format.fat16-too-large", p.Length <= FsRules.MaxSize(f, 0), "FAT16 holds up to 4 GB only.")) return No(op, r);
                    if (!r.Need("format.too-large", p.Length <= FsRules.MaxSize(f, op.ClusterSize), "The partition is larger than " + f + " can hold with this cluster size.")) return No(op, r);
                    if (!r.Need("format.too-small", p.Length >= FsRules.MinSize(f), f + " needs at least " + PartSize.Format(FsRules.MinSize(f)) + ".")) return No(op, r);
                    if (!r.Need("format.cluster", FsRules.ClusterOk(f, op.ClusterSize, S), "The cluster size must be 0 (default) or a power of two the file system supports.")) return No(op, r);
                    if (!r.Need("label.invalid", FsRules.LabelOk(f, op.Label), "The label must fit the file system (NTFS/ReFS 32, exFAT 15, FAT 11 characters, no reserved characters).")) return No(op, r);
                    return Yes(op, created ? Risk.Low : Risk.Critical, r);
                }

                case OpKind.Shrink:
                {
                    if (!r.Need("fs.shrink-unsupported", p.Fs == FsKind.Ntfs, "Only NTFS can be shrunk.")) return No(op, r);
                    if (generic)
                    {
                        if (!r.Need("shrink.too-small", p.Length >= FsRules.MinSize(FsKind.Ntfs) + MiB, "The partition is too small to shrink.")) return No(op, r);
                        return Yes(op, Risk.Elevated, r);
                    }
                    if (!r.Need("size.too-small", op.Size >= MiB, "The new size must be at least 1 MB.")) return No(op, r);
                    if (!r.Need("size.not-sector-multiple", op.Size % S == 0, "The new size must be a whole number of sectors.")) return No(op, r);
                    if (!r.Need("shrink.not-smaller", op.Size < p.Length, "The new size must be smaller than the current one.")) return No(op, r);
                    if (!r.Need("size.below-fs-min", op.Size >= FsRules.MinSize(FsKind.Ntfs), "NTFS needs at least " + PartSize.Format(FsRules.MinSize(FsKind.Ntfs)) + ".")) return No(op, r);
                    return Yes(op, Risk.Elevated, r);
                }

                case OpKind.Extend:
                {
                    if (!r.Need("fs.extend-unsupported", p.Fs == FsKind.Ntfs || p.Fs == FsKind.ReFS, "Only NTFS and ReFS can be extended.")) return No(op, r);
                    long max = PartGeometry.MaxExtendLength(l, p);
                    if (!r.Need("extend.no-adjacent-free", max > p.Length, "There must be free space directly after the partition.")) return No(op, r);
                    if (generic) return Yes(op, Risk.Elevated, r);
                    if (!r.Need("extend.not-larger", op.Size > p.Length, "The new size must be larger than the current one.")) return No(op, r);
                    if (!r.Need("size.not-sector-multiple", op.Size % S == 0, "The new size must be a whole number of sectors.")) return No(op, r);
                    if (!r.Need("extend.beyond-free", op.Size <= max, "The partition can grow only up to the end of the free space after it (" + PartSize.Format(max) + ").")) return No(op, r);
                    if (!r.Need("size.above-fs-max", op.Size <= FsRules.MaxSize(p.Fs, 0), p.Fs + " cannot be that large.")) return No(op, r);
                    return Yes(op, Risk.Elevated, r);
                }

                case OpKind.SetLabel:
                    if (!r.Need("label.fs-unsupported", FsRules.IsWindowsFs(p.Fs), "Only NTFS, ReFS, FAT and exFAT volumes have a label.")) return No(op, r);
                    if (!generic && !r.Need("label.invalid", FsRules.LabelOk(p.Fs, op.Label),
                        "The label must fit the file system (NTFS/ReFS 32, exFAT 15, FAT 11 characters, no reserved characters).")) return No(op, r);
                    return Yes(op, Risk.Low, r);

                case OpKind.SetLetter:
                {
                    if (!r.Need("letter.fs-unsupported", FsRules.IsWindowsFs(p.Fs) || p.Fs == FsKind.Raw || p.Fs == FsKind.UnknownData, "Only Windows volumes get a drive letter.")) return No(op, r);
                    if (generic) return Yes(op, Risk.Low, r);
                    string want = FsRules.NormLetter(op.Letter);
                    if (!r.Need("letter.invalid", want.Length > 0, "The drive letter must be one of C to Z.")) return No(op, r);
                    string cur = st.LetterOf(p);
                    if (!r.Need("letter.same", cur == null || !FsRules.SplitLetters(cur).Contains(want), "The volume already has this letter.")) return No(op, r);
                    if (!r.Need("letter.in-use", !LetterUsed(ctx, st, p, want), "The drive letter must not be in use.")) return No(op, r);
                    return Yes(op, Risk.Low, r);
                }

                case OpKind.RemoveLetter:
                {
                    if (!r.Need("letter.fs-unsupported", FsRules.IsWindowsFs(p.Fs) || p.Fs == FsKind.Raw || p.Fs == FsKind.UnknownData, "Only Windows volumes have a drive letter.")) return No(op, r);
                    string cur = st.LetterOf(p);
                    if (!r.Need("letter.none", cur == null || cur.Length > 0, "The volume has no drive letter.")) return No(op, r);
                    return Yes(op, Risk.Low, r);
                }

                case OpKind.SetActive:
                    if (!r.Need("active.mbr-only", l.Style == TableStyle.Mbr, "Only MBR disks have an active partition.")) return No(op, r);
                    if (!r.Need("active.not-primary", p.IsPrimary && !p.IsLogical, "Only a primary partition can be active.")) return No(op, r);
                    if (!r.Need("active.already", !p.Active, "The partition is already active.")) return No(op, r);
                    if (!r.Need("active.boot-disk", ctx.Disk == null || !ctx.Disk.IsBoot, "The active partition of the disk Windows boots from cannot be changed.")) return No(op, r);
                    return Yes(op, Risk.Elevated, r);

                case OpKind.Hide:
                case OpKind.Unhide:
                {
                    if (l.Style == TableStyle.Mbr && !r.Need("hide.mbr-type", PartGeometry.MbrHideable(p.MbrType), "This MBR partition type has no hidden variant.")) return No(op, r);
                    bool hidden = PartGeometry.IsHidden(l, p);
                    if (op.Kind == OpKind.Hide) { if (!r.Need("hide.already", !hidden, "The partition is already hidden.")) return No(op, r); }
                    else if (!r.Need("unhide.not-hidden", hidden, "The partition is not hidden.")) return No(op, r);
                    return Yes(op, Risk.Elevated, r);
                }
            }
            r.Need("op.unknown", false, "Unknown operation.");
            return No(op, r);
        }

        static bool LetterUsed(DiskContext ctx, PlanState st, PartEntry p, string want)
        {
            foreach (KeyValuePair<long, string> kv in st.Letters)
                if (kv.Key != p.Start && FsRules.SplitLetters(kv.Value).Contains(want)) return true;
            List<string> own = new List<string>();
            if (ctx.Disk != null) foreach (VolumeInfo v in ctx.Disk.Volumes) own.AddRange(FsRules.SplitLetters(v.Letters));
            foreach (string x in ctx.LettersInUse)
            {
                string n = FsRules.NormLetter(x);
                if (n == want && !own.Contains(n)) return true;     // this disk's own letters are tracked by the plan state
            }
            return false;
        }

        static OpCheck Initialize(DiskContext ctx, DiskLayout l, PartOp op, bool generic, Rules r)
        {
            if (!r.Need("init.not-raw", l.Style == TableStyle.Raw && l.Partitions.Count == 0, "Only a disk without a partition table can be initialised.")) return No(op, r);
            if (!r.Need("volume.protection-unknown", ctx.Disk == null || ctx.Disk.ProtectionKnown,
                "Whether the running Windows needs this disk must be known; it could not be determined.")) return No(op, r);
            if (!r.Need("init.protected-disk", ctx.Disk == null || !ctx.Disk.Protected, "The disk must not be needed by the running Windows.")) return No(op, r);
            if (!generic)
            {
                if (!r.Need("init.style", op.Style == TableStyle.Gpt || op.Style == TableStyle.Mbr, "Choose GPT or MBR.")) return No(op, r);
                if (op.Style == TableStyle.Mbr && !r.Need("init.mbr-too-large", (ulong)l.SectorCount <= PartGeometry.MbrMaxSectors,
                    "MBR cannot address this disk (more than 2^32 sectors); use GPT.")) return No(op, r);
            }
            if (!r.Need("init.too-small", l.SectorCount * (long)l.LogicalSector >= 4 * MiB, "The disk is too small for a partition table.")) return No(op, r);
            return Yes(op, Risk.Critical, r);
        }

        static OpCheck Create(DiskLayout l, PartOp op, bool generic, int S, Rules r)
        {
            if (!r.Need("create.style", l.Style == TableStyle.Gpt || l.Style == TableStyle.Mbr, "New partitions need a GPT or MBR table.")) return No(op, r);
            long start = op.TargetStart, len = op.TargetLength, end = 0;
            if (!r.Need("size.too-small", len >= MiB, "A partition must be at least 1 MB.")) return No(op, r);
            if (!r.Need("size.overflow", start >= 0 && PartSize.TryAdd(start, len, out end), "Offset and size must be valid numbers.")) return No(op, r);
            if (!r.Need("create.misaligned", start % MiB == 0, "A new partition starts on a 1 MB boundary.")) return No(op, r);
            if (!r.Need("size.not-sector-multiple", len % S == 0 && len % l.PhysicalSector == 0, "The size must be a whole number of physical sectors.")) return No(op, r);
            if (l.Style == TableStyle.Mbr &&
                !r.Need("mbr.over-2tib", (ulong)(end / S) <= PartGeometry.MbrMaxSectors, "On MBR a partition must end within the first 2^32 sectors (2 TB with 512-byte sectors).")) return No(op, r);
            FreeSpan f = PartGeometry.SpanFor(l, start, len);
            if (!r.Need("create.not-free", f != null, "The new partition must lie in free space.")) return No(op, r);
            if (l.Style == TableStyle.Mbr)
            {
                if (!f.InsideExtended)
                {
                    if (!r.Need("mbr.primary-limit", PartGeometry.Primaries(l) < 4, "MBR holds at most 4 primary partitions (the extended container counts as one).")) return No(op, r);
                }
                else if (!r.Need("mbr.logical-limit", PartGeometry.Logicals(l) < PartLayout.MaxLogical, "Too many logical partitions.")) return No(op, r);
            }
            else
            {
                uint slots = l.GptEntryCount > 0 ? l.GptEntryCount : 128;
                if (!r.Need("gpt.table-full", (uint)l.Partitions.Count < slots, "The GPT has no free entry.")) return No(op, r);
            }
            return Yes(op, Risk.Low, r);
        }
    }

    /// <summary>Applies operations to a PlanState (a private copy). Used by the planner and Dry Run; never by anything that writes.</summary>
    internal static class PlanApply
    {
        /// <summary>Rounding of a new length (see the file header). Returns a copy; other kinds unchanged.</summary>
        public static PartOp Normalize(PlanState st, PartOp op)
        {
            if (op == null) return null;
            PartOp n = op.Clone();
            DiskLayout l = st.Layout;
            if (n.Kind == OpKind.CreatePartition)
            {
                FreeSpan f = null;
                foreach (FreeSpan s in l.Free) if (n.TargetStart >= s.AlignedStart && n.TargetStart < s.AlignedStart + s.AlignedLength) { f = s; break; }
                long max = f != null ? f.AlignedStart + f.AlignedLength - n.TargetStart : -1;
                if (n.TargetLength != max) n.TargetLength = PartSize.AlignDown(n.TargetLength, PartSize.MiB);
            }
            else if (n.Kind == OpKind.Shrink) n.Size = PartSize.AlignDown(n.Size, PartSize.MiB);
            else if (n.Kind == OpKind.Extend)
            {
                PartEntry p = st.Find(n.TargetStart, n.TargetLength);
                long max = p != null ? PartGeometry.MaxExtendLength(l, p) : -1;
                if (n.Size != max) n.Size = PartSize.AlignDown(n.Size, PartSize.MiB);
            }
            else if (n.Kind == OpKind.SetLetter) n.Letter = FsRules.NormLetter(n.Letter).Length > 0 ? FsRules.NormLetter(n.Letter) : n.Letter;
            return n;
        }

        /// <summary>Changes the state as the operation would change the disk. False when it cannot be applied (no target, absurd numbers).
        /// Does not check the rules: the planner checks before, Dry Run reports them separately.</summary>
        public static bool Apply(PlanState s, PartOp op)
        {
            if (s == null || op == null) return false;
            DiskLayout l = s.Layout;
            int S = l.LogicalSector;
            if (S <= 0) return false;
            long diskBytes = l.SectorCount * S;
            PartEntry p = null;
            if (op.TargetsPartition)
            {
                p = s.Find(op.TargetStart, op.TargetLength);
                if (p == null) return false;
            }
            switch (op.Kind)
            {
                case OpKind.InitializeDisk:
                {
                    if (op.Style != TableStyle.Gpt && op.Style != TableStyle.Mbr) return false;
                    long sectors = l.SectorCount;
                    long first, last;
                    if (op.Style == TableStyle.Gpt)
                    {
                        long es = (128 * 128 + S - 1) / S;
                        first = 2 + es; last = sectors - 2 - es;
                        l.GptEntryCount = 128; l.GptEntrySize = 128; l.GptPrimaryOk = l.GptBackupOk = true;
                    }
                    else
                    {
                        first = 1; last = Math.Min(sectors, 1L << 32) - 1;
                        l.GptEntryCount = 0; l.GptEntrySize = 0; l.GptPrimaryOk = l.GptBackupOk = false;
                    }
                    if (last < first) return false;
                    l.Style = op.Style; l.Partitions.Clear(); l.WholeDiskFs = FsKind.Unknown; l.HybridMbr = false; l.UsedBackupGpt = false;
                    l.FirstUsableLba = first; l.LastUsableLba = last;
                    s.Labels.Clear(); s.Letters.Clear(); s.Created.Clear(); s.Touched.Clear();
                    break;
                }

                case OpKind.CreatePartition:
                {
                    long start = op.TargetStart, len = op.TargetLength, end;
                    if (start < 0 || len <= 0 || !PartSize.TryAdd(start, len, out end) || start % S != 0 || len % S != 0) return false;
                    if (l.Style != TableStyle.Gpt && l.Style != TableStyle.Mbr) return false;
                    // Labels, letters and the "created" mark are kept by start offset: a new partition can never start where one exists (T18, L7).
                    foreach (PartEntry q in l.Partitions) if (q.Valid && q.Start == start) return false;
                    PartEntry e = new PartEntry();
                    e.FirstLba = (ulong)(start / S); e.SectorCount = (ulong)(len / S);
                    e.Start = start; e.Length = len; e.Valid = true; e.InsideDisk = end <= diskBytes;
                    e.Kind = PartKind.BasicData; e.Fs = FsKind.Raw;
                    e.AlignedPhysical = start % l.PhysicalSector == 0; e.Aligned1MiB = start % PartSize.MiB == 0; e.Aligned = e.AlignedPhysical && e.Aligned1MiB;
                    if (l.Style == TableStyle.Gpt)
                    {
                        HashSet<int> used = new HashSet<int>();
                        foreach (PartEntry q in l.Partitions) used.Add(q.Slot);
                        int slot = 0;
                        while (used.Contains(slot)) slot++;
                        e.Slot = slot; e.Index = slot + 1; e.IsPrimary = true;
                        e.TypeGuid = PartLayout.GuidBasicData; e.Name = "Basic data partition";
                    }
                    else
                    {
                        e.MbrType = 0x07;
                        bool inside = false;
                        foreach (PartEntry q in l.Partitions)
                            if (q.IsExtended && q.Valid && start > q.Start && end <= q.End) inside = true;
                        if (inside) { e.IsLogical = true; e.EbrLba = start / S - 1; e.Index = 5; }
                        else
                        {
                            HashSet<int> used = new HashSet<int>();
                            foreach (PartEntry q in l.Partitions) if (q.IsPrimary) used.Add(q.Slot);
                            int slot = 0;
                            while (used.Contains(slot)) slot++;
                            e.Slot = slot; e.Index = slot + 1; e.IsPrimary = true;
                        }
                    }
                    l.Partitions.Add(e);
                    s.Created.Add(start); s.Touched.Add(start);
                    s.Labels[start] = ""; s.Letters[start] = "";
                    break;
                }

                case OpKind.DeletePartition:
                {
                    List<PartEntry> gone = new List<PartEntry>();
                    gone.Add(p);
                    if (p.IsExtended) foreach (PartEntry q in l.Partitions) if (q.IsLogical) gone.Add(q);
                    foreach (PartEntry q in gone)
                    {
                        l.Partitions.Remove(q);
                        if (q.Valid) { s.Labels.Remove(q.Start); s.Letters.Remove(q.Start); s.Created.Remove(q.Start); s.Touched.Remove(q.Start); }
                    }
                    break;
                }

                case OpKind.Format:
                {
                    if (p.IsExtended) return false;
                    bool hidden = l.Style == TableStyle.Mbr && PartGeometry.IsHidden(l, p);
                    p.Fs = op.Fs;
                    if (l.Style == TableStyle.Mbr) p.MbrType = (byte)(PartGeometry.MbrTypeFor(op.Fs) + (hidden ? 0x10 : 0));
                    s.Labels[p.Start] = op.Label ?? "";
                    s.Touched.Add(p.Start);
                    break;
                }

                case OpKind.Shrink:
                case OpKind.Extend:
                {
                    if (p.IsExtended || op.Size <= 0 || op.Size % S != 0 || p.Start > long.MaxValue - op.Size) return false;
                    p.Length = op.Size; p.SectorCount = (ulong)(op.Size / S);
                    p.InsideDisk = p.End <= diskBytes;
                    s.Touched.Add(p.Start);
                    break;
                }

                case OpKind.SetLabel: s.Labels[p.Start] = op.Label ?? ""; break;
                case OpKind.SetLetter: s.Letters[p.Start] = FsRules.NormLetter(op.Letter); break;
                case OpKind.RemoveLetter: s.Letters[p.Start] = ""; break;

                case OpKind.SetActive:
                    if (l.Style != TableStyle.Mbr) return false;
                    foreach (PartEntry q in l.Partitions) if (q.IsPrimary) q.Active = false;
                    p.Active = true;
                    break;

                case OpKind.Hide:
                case OpKind.Unhide:
                {
                    bool hide = op.Kind == OpKind.Hide;
                    if (l.Style == TableStyle.Gpt) p.Attributes = hide ? p.Attributes | PartGeometry.GptHidden : p.Attributes & ~PartGeometry.GptHidden;
                    else
                    {
                        if (!PartGeometry.MbrHideable(p.MbrType)) return false;
                        bool now = PartGeometry.IsHidden(l, p);
                        if (hide && !now) p.MbrType = (byte)(p.MbrType + 0x10);
                        else if (!hide && now) p.MbrType = (byte)(p.MbrType - 0x10);
                    }
                    break;
                }

                default: return false;      // stage 7/8: never modelled
            }
            PartGeometry.Order(l);
            PartGeometry.ComputeFree(l);
            return true;
        }
    }

    /// <summary>
    /// The plan: the layout it was made against (with its fingerprint and the disk identity), a queue of checked operations and the
    /// virtual "after" state. The base layout is never changed. Undo / Redo / UndoAll as usual; adding a new operation clears Redo.
    /// </summary>
    internal sealed class PartPlan
    {
        readonly DiskContext context;
        readonly DiskLayout baseLayout;
        readonly string baseFingerprint;
        readonly DiskIdentity identity;
        readonly List<PartOp> ops = new List<PartOp>();
        readonly List<PartOp> redo = new List<PartOp>();     // last undone at the end
        PlanState after;
        int version;

        /// <summary>Set by the caller once a verified image of the whole disk exists on another physical disk. Nothing sets it in this version.</summary>
        public bool BackupConfirmed;
        /// <summary>What the user typed into the confirmation box; Safety compares it with Safety.ExpectedConfirmation.</summary>
        public string ConfirmationEntered = "";

        public PartPlan(DiskContext ctx) : this(ctx, ctx != null ? DiskIdentity.Of(ctx.Disk) : null) { }

        public PartPlan(DiskContext ctx, DiskIdentity id)
        {
            if (ctx == null || ctx.Layout == null) throw new ArgumentNullException("ctx");
            context = ctx;
            baseLayout = ctx.Layout;
            baseFingerprint = ctx.Layout.Fingerprint ?? "";
            identity = id;
        }

        public DiskContext Context { get { return context; } }
        public DiskLayout Base { get { return baseLayout; } }
        public string BaseFingerprint { get { return baseFingerprint; } }
        public DiskIdentity Identity { get { return identity; } }
        public ReadOnlyCollection<PartOp> Ops { get { return ops.AsReadOnly(); } }
        public bool CanUndo { get { return ops.Count > 0; } }
        public bool CanRedo { get { return redo.Count > 0; } }
        public int RedoCount { get { return redo.Count; } }
        /// <summary>Goes up by one on every change of the queue (add, undo, redo, undo all). A result computed for an older version is stale.</summary>
        public int Version { get { return version; } }

        /// <summary>Any change of the plan voids the backup confirmation and the typed confirmation text (T18, M6).</summary>
        void Changed()
        {
            version++;
            BackupConfirmed = false;
            ConfirmationEntered = "";
        }

        /// <summary>
        /// A frozen copy for a background check (T18, H5): same disk, identity and base fingerprint, a private copy of the queue, the same
        /// confirmations and version. The UI keeps changing the original; nothing changes the copy.
        /// </summary>
        public PartPlan Snapshot()
        {
            PartPlan c = new PartPlan(context, identity);
            foreach (PartOp o in ops) c.ops.Add(o != null ? o.Clone() : null);
            c.BackupConfirmed = BackupConfirmed;
            c.ConfirmationEntered = ConfirmationEntered;
            c.version = version;
            return c;
        }

        /// <summary>The virtual state after all queued operations (a copy; changing it does not change the plan).</summary>
        public PlanState After { get { return Current().Copy(); } }

        /// <summary>The state after the first n operations.</summary>
        public PlanState StateAt(int n)
        {
            PlanState s = PlanState.From(context);
            for (int i = 0; i < n && i < ops.Count; i++) PlanApply.Apply(s, ops[i]);
            return s;
        }

        PlanState Current()
        {
            if (after == null) after = StateAt(ops.Count);
            return after;
        }

        /// <summary>What the operation would be allowed as, on the current virtual state, without queuing it.</summary>
        public OpCheck Preview(PartOp op)
        {
            PlanState cur = Current();
            return Capabilities.Check(context, cur, PlanApply.Normalize(cur, op));
        }

        /// <summary>Checks the operation (rules and geometry) on the current virtual state; queues it (rounded, see the header) only when allowed.</summary>
        public OpCheck Add(PartOp op)
        {
            PlanState cur = Current();
            PartOp n = PlanApply.Normalize(cur, op);
            OpCheck c = Capabilities.Check(context, cur, n);
            if (!c.Allowed) return c;
            PlanState next = cur.Copy();
            if (!PlanApply.Apply(next, n))
            {
                OpCheck f = new OpCheck();
                f.Op = n.Kind; f.Allowed = false; f.Risk = Risk.Forbidden; f.Code = "plan.cannot-apply"; f.Text = "The operation cannot be applied to the planned layout.";
                f.Checks = c.Checks;
                f.Checks.Add(new PlanCheck(f.Code, CheckState.Failed, f.Text));
                return f;
            }
            ops.Add(n);
            redo.Clear();
            after = next;
            Changed();
            return c;
        }

        public bool Undo()
        {
            if (ops.Count == 0) return false;
            redo.Add(ops[ops.Count - 1]);
            ops.RemoveAt(ops.Count - 1);
            after = null;
            Changed();
            return true;
        }

        /// <summary>Re-applies the last undone operation (checked again); false when there is none or it no longer fits.</summary>
        public bool Redo()
        {
            if (redo.Count == 0) return false;
            PartOp op = redo[redo.Count - 1];
            PlanState cur = Current();
            if (!Capabilities.Check(context, cur, op).Allowed) return false;
            PlanState next = cur.Copy();
            if (!PlanApply.Apply(next, op)) return false;
            redo.RemoveAt(redo.Count - 1);
            ops.Add(op);
            after = next;
            Changed();
            return true;
        }

        /// <summary>Empties the queue and the redo list: back to the layout as read.</summary>
        public void UndoAll()
        {
            ops.Clear();
            redo.Clear();
            after = null;
            Changed();
        }

        /// <summary>Highest risk of the queued operations (Info for an empty plan).</summary>
        public Risk TotalRisk
        {
            get
            {
                Risk r = Risk.Info;
                PlanState s = PlanState.From(context);
                foreach (PartOp op in ops)
                {
                    OpCheck c = Capabilities.Check(context, s, op);
                    if (c.Risk > r) r = c.Risk;
                    PlanApply.Apply(s, op);
                }
                return r;
            }
        }

#if VERIFYTEST
        /// <summary>Test builds only: queues an operation WITHOUT any check, to feed Dry Run and Safety with forged plans.</summary>
        internal void InjectUncheckedForTest(PartOp op)
        {
            ops.Add(op);
            redo.Clear();
            after = null;
            Changed();
        }
#endif
    }

    internal sealed class Precondition
    {
        public string Code, Text;
        public Precondition(string code, string text) { Code = code; Text = text; }
        public override string ToString() { return Code + ": " + Text; }
    }

    /// <summary>One operation in the Dry Run: where the partition is before and after, its risk and the rules checked.</summary>
    internal sealed class DryStep
    {
        public int Number;
        public PartOp Op;
        public bool Allowed;            // the rules allowed it on the state it met
        public bool Applied;            // the model could apply it
        public Risk Risk;
        public long BeforeStart = -1, BeforeLength;
        public long AfterStart = -1, AfterLength;       // -1 / 0: no partition afterwards (deleted, or a disk-wide operation)
        public List<PlanCheck> Checks = new List<PlanCheck>();
        public bool Ok { get { return Allowed && Applied; } }
    }

    internal sealed class DryRunReport
    {
        public List<DryStep> Steps = new List<DryStep>();
        public List<PlanCheck> Checks = new List<PlanCheck>();         // on the resulting layout
        public List<Precondition> Preconditions = new List<Precondition>();
        public Risk TotalRisk = Risk.Info;
        public DiskLayout Before, After;
        public PlanState Result;
        public bool Ok;

        public bool Has(string code, CheckState state)
        {
            foreach (PlanCheck c in Checks) if (c.Code == code && c.State == state) return true;
            foreach (DryStep s in Steps) foreach (PlanCheck c in s.Checks) if (c.Code == code && c.State == state) return true;
            return false;
        }

        public string Text()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("dry run: ").Append(Ok ? "ok" : "FAILED").Append(", risk ").Append(TotalRisk).Append(", ").Append(Steps.Count).Append(" step(s)\n");
            foreach (DryStep s in Steps)
            {
                sb.Append("  ").Append(s.Number).Append(". ").Append(s.Op != null ? s.Op.Describe() : "?").Append(" -> ").Append(s.Ok ? "ok" : "FAILED").Append(", ").Append(s.Risk);
                if (s.AfterStart >= 0) sb.Append(", result [").Append(s.AfterStart).Append('+').Append(s.AfterLength).Append("] ").Append(PartSize.Format(s.AfterLength));
                sb.Append('\n');
                foreach (PlanCheck c in s.Checks) if (!c.Passed) sb.Append("     ").Append(c).Append('\n');
            }
            foreach (PlanCheck c in Checks) sb.Append("  ").Append(c).Append('\n');
            foreach (Precondition p in Preconditions) sb.Append("  requires ").Append(p).Append('\n');
            return sb.ToString();
        }
    }

    /// <summary>
    /// Applies a plan to a copy of the model and checks the result. Pure: works on DiskLayout / PlanState objects only and has no
    /// way to reach a disk (this file uses no I/O or WMI type at all).
    /// </summary>
    internal static class DryRun
    {
        public static DryRunReport Run(PartPlan plan)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            List<PartOp> ops = new List<PartOp>(plan.Ops);
            return Run(plan.Context, ops);
        }

        /// <summary>Every operation is checked against the state it meets and then applied anyway when the model can (so a forged list
        /// still shows its overlaps and limits in the result). Ok only when every step and every result check passed.</summary>
        public static DryRunReport Run(DiskContext ctx, IList<PartOp> ops)
        {
            DryRunReport rep = new DryRunReport();
            if (ctx == null || ctx.Layout == null)
            {
                rep.Checks.Add(new PlanCheck("context.missing", CheckState.CannotCheck, "No disk layout to simulate on."));
                rep.TotalRisk = Risk.Forbidden;
                return rep;
            }
            rep.Before = ctx.Layout;
            PlanState s = PlanState.From(ctx);
            bool allSteps = true;
            try
            {
                for (int i = 0; ops != null && i < ops.Count; i++)
                {
                    PartOp op = ops[i];
                    DryStep st = new DryStep();
                    st.Number = i + 1; st.Op = op;
                    OpCheck c = Capabilities.Check(ctx, s, op);
                    st.Allowed = c.Allowed;
                    st.Risk = c.Allowed ? c.Risk : Risk.Forbidden;
                    st.Checks.AddRange(c.Checks);
                    if (op != null && op.TargetsPartition)
                    {
                        PartEntry p = s.Find(op.TargetStart, op.TargetLength);
                        if (p != null) { st.BeforeStart = p.Start; st.BeforeLength = p.Length; }
                    }
                    st.Applied = op != null && PlanApply.Apply(s, op);
                    if (!st.Applied) st.Checks.Add(new PlanCheck("dryrun.not-applied", CheckState.Failed, "The model could not apply this operation."));
                    else if (op.Kind == OpKind.CreatePartition) { st.AfterStart = op.TargetStart; st.AfterLength = op.TargetLength; }
                    else if (op.TargetsPartition && op.Kind != OpKind.DeletePartition)
                    {
                        PartEntry q = s.FindAt(op.TargetStart);
                        if (q != null) { st.AfterStart = q.Start; st.AfterLength = q.Length; }
                    }
                    if (st.Risk > rep.TotalRisk) rep.TotalRisk = st.Risk;
                    if (!st.Ok) allSteps = false;
                    rep.Steps.Add(st);
                }
            }
            catch (Exception e)
            {
                rep.Checks.Add(new PlanCheck("dryrun.internal", CheckState.Failed, "Internal error in the simulation: " + e.GetType().Name + ": " + e.Message));
                allSteps = false;
            }
            rep.Result = s;
            rep.After = s.Layout;
            rep.Checks.Add(new PlanCheck("plan.empty", rep.Steps.Count > 0 ? CheckState.Passed : CheckState.Failed, "The plan must contain at least one operation."));
            rep.Checks.Add(new PlanCheck("plan.steps", allSteps ? CheckState.Passed : CheckState.Failed, "Every operation must pass its checks on the state it meets."));
            try { ResultChecks(ctx, s, rep.Checks); }
            catch (Exception e) { rep.Checks.Add(new PlanCheck("dryrun.internal", CheckState.Failed, "Internal error while checking the result: " + e.Message)); }
            Preconditions(ctx, ops, rep);
            bool ok = true;
            foreach (PlanCheck c in rep.Checks) if (!c.Passed) ok = false;
            rep.Ok = ok && allSteps;
            return rep;
        }

        static void Add(List<PlanCheck> list, string code, bool ok, string text) { list.Add(new PlanCheck(code, ok ? CheckState.Passed : CheckState.Failed, text)); }

        static void ResultChecks(DiskContext ctx, PlanState s, List<PlanCheck> list)
        {
            DiskLayout l = s.Layout;
            int S = l.LogicalSector;
            long diskBytes = l.SectorCount * S;
            List<PartEntry> v = new List<PartEntry>();
            foreach (PartEntry p in l.Partitions) if (p.Valid) v.Add(p);

            // Overlaps (the extended container holds its logicals).
            bool overlap = false;
            string what = "";
            v.Sort(delegate(PartEntry a, PartEntry b) { return a.Start.CompareTo(b.Start); });
            for (int i = 0; i < v.Count && !overlap; i++)
                for (int j = i + 1; j < v.Count && v[j].Start < v[i].End; j++)
                {
                    if ((v[i].IsExtended && v[j].IsLogical) || (v[j].IsExtended && v[i].IsLogical)) continue;
                    overlap = true; what = " [" + v[i].Start + ".." + v[i].End + ") and [" + v[j].Start + ".." + v[j].End + ")";
                    break;
                }
            Add(list, "result.overlap", !overlap, "No two partitions may overlap" + (overlap ? ":" + what : "."));

            // Bounds: inside the disk and inside the usable range of the table.
            bool bounds = true;
            long uStart = l.FirstUsableLba >= 0 ? l.FirstUsableLba * S : 0, uEnd = l.LastUsableLba >= 0 ? Math.Min(diskBytes, (l.LastUsableLba + 1) * S) : diskBytes;
            foreach (PartEntry p in l.Partitions)
                if (!p.Valid || p.Start < uStart || p.End > uEnd || p.End > diskBytes) bounds = false;
            Add(list, "result.bounds", bounds, "Every partition must lie inside the disk and the table's usable area.");

            // Alignment of what the plan created or resized.
            bool aligned = true;
            foreach (PartEntry p in l.Partitions)
                if (p.Valid && s.Created.Contains(p.Start) && (p.Start % PartSize.MiB != 0 || p.End % l.PhysicalSector != 0)) aligned = false;
            Add(list, "result.alignment", aligned, "New partitions start on 1 MB and end on a physical sector.");

            if (l.Style == TableStyle.Mbr)
            {
                Add(list, "result.mbr-primaries", PartGeometry.Primaries(l) <= 4, "MBR holds at most 4 primary partitions.");
                bool within = true;
                foreach (PartEntry p in l.Partitions) if (p.Valid && (ulong)(p.End / S) > PartGeometry.MbrMaxSectors) within = false;
                Add(list, "result.mbr-2tib", within, "On MBR every partition ends within the first 2^32 sectors.");
                bool inside = true;
                PartEntry ext = null;
                foreach (PartEntry p in l.Partitions) if (p.IsExtended) ext = p;
                foreach (PartEntry p in l.Partitions)
                    if (p.IsLogical && (ext == null || !p.Valid || !ext.Valid || p.Start <= ext.Start || p.End > ext.End)) inside = false;
                Add(list, "result.mbr-logicals", inside, "Logical partitions lie inside the extended container.");
            }
            if (l.Style == TableStyle.Gpt)
            {
                uint slots = l.GptEntryCount > 0 ? l.GptEntryCount : 128;
                HashSet<int> seen = new HashSet<int>();
                bool ok = (uint)l.Partitions.Count <= slots;
                foreach (PartEntry p in l.Partitions) if (!seen.Add(p.Slot) || p.Slot < 0 || (uint)p.Slot >= slots) ok = false;
                Add(list, "result.gpt-entries", ok, "Every GPT partition has its own entry in the table.");
            }

            // File system size limits for what the plan formatted or resized.
            bool fs = true;
            string fsWhat = "";
            foreach (PartEntry p in l.Partitions)
            {
                if (!p.Valid || !s.Touched.Contains(p.Start) || !FsRules.CanFormatTo(p.Fs)) continue;
                if (p.Length < FsRules.MinSize(p.Fs) || p.Length > FsRules.MaxSize(p.Fs, 0)) { fs = false; fsWhat = " (" + p.Fs + ", " + PartSize.Format(p.Length) + ")"; }
            }
            Add(list, "result.fs-size", fs, "Every changed volume is within its file system's size limits" + (fs ? "." : fsWhat + "."));
        }

        static void Preconditions(DiskContext ctx, IList<PartOp> ops, DryRunReport rep)
        {
            List<Precondition> p = rep.Preconditions;
            p.Add(new Precondition("pre.recheck", "Right before execution Safety reads the disk again: its identity and the table fingerprint must still match this plan."));
            bool off = false, shrink = false;
            if (ops != null) foreach (PartOp o in ops) { if (o == null || !PartFeatures.Enabled(o.Kind)) off = true; if (o != null && o.Kind == OpKind.Shrink) shrink = true; }
            if (off) p.Add(new Precondition("pre.not-enabled", "Writing these operations to a disk is not enabled in this version; the plan can only be simulated."));
            if (rep.TotalRisk >= Risk.Critical)
            {
                p.Add(new Precondition("pre.backup", "A verified image of the whole disk on another physical disk is required."));
                string t = Safety.ExpectedConfirmation(ctx);
                p.Add(new Precondition("pre.confirm-text", t != null ? "The confirmation text must be typed by hand: " + t : "The confirmation text must be typed by hand (it needs the disk's number, model and size)."));
            }
            else if (rep.TotalRisk == Risk.Elevated)
                p.Add(new Precondition("pre.backup-recommended", "An image of the disk on another physical disk is recommended."));
            if (shrink) p.Add(new Precondition("pre.supported-size", "Windows' smallest possible size for the volume (GetSupportedSize) is checked before shrinking."));
            if (ctx.Health != null && Health.Band(ctx.Health.Score) == 2)
                p.Add(new Precondition("pre.health", "The disk's health is bad: make an image of it first."));
        }
    }

    internal enum SafetyVerdict
    {
        Failed,         // at least one check failed or could not be performed
        NotEnabled,     // every check passed, but writing is not enabled in this version for at least one operation
        Ok              // may go to execution (impossible in this version: all feature flags are off)
    }

    internal sealed class SafetyReport
    {
        public List<PlanCheck> Checks = new List<PlanCheck>();
        public SafetyVerdict Verdict = SafetyVerdict.Failed;
        public string ExpectedConfirmation;     // null when it cannot be generated (disk unknown)
        public DryRunReport DryRun;
        public bool CanExecute { get { return Verdict == SafetyVerdict.Ok; } }

        public PlanCheck Get(string code)
        {
            foreach (PlanCheck c in Checks) if (c.Code == code) return c;
            return null;
        }

        public string VerdictText
        {
            get
            {
                switch (Verdict)
                {
                    case SafetyVerdict.Ok: return "ok";
                    case SafetyVerdict.NotEnabled: return "blocked: not enabled in this version";
                    default: return "blocked: safety checks failed";
                }
            }
        }

        public string Text()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("safety: ").Append(VerdictText).Append('\n');
            foreach (PlanCheck c in Checks) sb.Append("  ").Append(c).Append('\n');
            return sb.ToString();
        }
    }

    /// <summary>
    /// Section 5: the checks before any write. A check that cannot be performed counts as failed. There is no override: the
    /// verdict depends only on the plan, the state of the disk now and the feature flags.
    /// </summary>
    internal static class Safety
    {
        /// <summary>What the user must type for a Critical plan: "DISK &lt;number&gt; &lt;model&gt; &lt;size in bytes&gt;" (the model left out when
        /// unknown), so the text is never just "DISK 3"; null when the disk or its size is unknown.</summary>
        public static string ExpectedConfirmation(DiskContext ctx)
        {
            if (ctx == null || ctx.Disk == null) return null;
            long size = ctx.Disk.Size > 0 ? ctx.Disk.Size : ctx.Layout != null ? ctx.Layout.DiskSize : 0;
            if (size <= 0) return null;
            string m = (ctx.Disk.Model ?? "").Trim();
            return "DISK " + ctx.Disk.Number.ToString(CultureInfo.InvariantCulture) + (m.Length > 0 ? " " + m : "") + " " + size.ToString(CultureInfo.InvariantCulture);
        }

        static void Add(SafetyReport r, string code, CheckState st, string text) { r.Checks.Add(new PlanCheck(code, st, text)); }
        static CheckState Of(bool ok) { return ok ? CheckState.Passed : CheckState.Failed; }

        public static SafetyReport Check(PartPlan plan, DiskContext now, DiskIdentity nowIdentity)
        {
            SafetyReport r = new SafetyReport();
            if (plan == null) { Add(r, "safety.plan", CheckState.Failed, "No plan."); return r; }
            List<PartOp> ops = new List<PartOp>(plan.Ops);
            Add(r, "safety.plan-empty", Of(ops.Count > 0), "The plan must contain at least one operation.");

            // Identity: the same physical disk.
            if (plan.Identity == null || nowIdentity == null)
                Add(r, "safety.identity", CheckState.CannotCheck, "The disk's identity (serial number, model, size, bus) must match the one the plan was made for; it is not known.");
            else if ((plan.Identity.Serial ?? "").Trim().Length == 0 || (nowIdentity.Serial ?? "").Trim().Length == 0)
            {
                Add(r, "safety.identity", CheckState.CannotCheck, "The disk reports no serial number; it cannot be told apart from an identical disk.");
                r.Checks[r.Checks.Count - 1].TextCode = "safety.identity-noserial";
            }
            else Add(r, "safety.identity", Of(DiskIdentity.Matches(plan.Identity, nowIdentity)), "The disk's identity (serial number, model, size, bus) must match the one the plan was made for.");

            // No other attached disk may carry the same GPT disk GUID / MBR signature (a clone could be taken for this disk).
            string sig = DiskContext.SignatureOf(plan.Base);
            if (now == null || now.OtherSignatures == null)
                Add(r, "safety.duplicate-signature", CheckState.CannotCheck, "No other disk may have the same disk signature (GPT disk GUID or MBR signature); the other disks are not known.");
            else if (sig == null) Add(r, "safety.duplicate-signature", CheckState.Passed, "No other disk may have the same disk signature; this disk has none.");
            else Add(r, "safety.duplicate-signature", Of(!now.OtherSignatures.Contains(sig)), "No other disk may have the same disk signature (" + sig + "); a disk with the same one could be a clone and taken for this one.");

            DiskLayout cur = now != null ? now.Layout : null;
            if (cur == null || string.IsNullOrEmpty(cur.Fingerprint) || string.IsNullOrEmpty(plan.BaseFingerprint))
                Add(r, "safety.fingerprint", CheckState.CannotCheck, "The partition table must be unchanged since planning; it could not be read.");
            else Add(r, "safety.fingerprint", Of(cur.Fingerprint == plan.BaseFingerprint), "The partition table must be unchanged since planning (any change: plan again).");

            if (cur == null) Add(r, "safety.table", CheckState.CannotCheck, "The partition table must be consistent; it could not be read.");
            else
            {
                Add(r, "safety.table", Of(!cur.HasErrors), "The partition table must be consistent (no errors).");
                Add(r, "safety.style", Of(cur.Style != TableStyle.Unknown && !cur.HybridMbr && !(cur.Style == TableStyle.Raw && cur.WholeDiskFs != FsKind.Unknown)),
                    "The partition style must be MBR, GPT or not initialised (no hybrid MBR, no whole-disk file system).");
            }
            if (now == null)
            {
                Add(r, "safety.disk-type", CheckState.CannotCheck, "The disk must be a basic disk; unknown.");
                Add(r, "safety.disk-state", CheckState.CannotCheck, "The disk must be online and writable; unknown.");
                Add(r, "safety.job", CheckState.CannotCheck, "No backup, restore or clone may be running; unknown.");
            }
            else
            {
                Add(r, "safety.disk-type", Of(!now.IsDynamic && !now.IsStorageSpaces && !now.HasForeignContainer),
                    "The disk must be a basic disk (not dynamic, not a Storage Spaces member, no LVM, RAID, BitLocker or LUKS container).");
                if (!now.StateKnown) Add(r, "safety.disk-state", CheckState.CannotCheck, "The disk must be online and writable; its state was not read.");
                else Add(r, "safety.disk-state", Of(!now.ReadOnly && !now.Offline), "The disk must be online and writable.");
                Add(r, "safety.job", Of(!now.JobRunning), "No backup, restore or clone may be running.");
            }

            // Protected targets, on the state each operation meets.
            if (now == null || now.Disk == null || cur == null)
                Add(r, "safety.protected", CheckState.CannotCheck, "No operation may touch a volume the running Windows needs; the disk's volumes are not known.");
            else if (!now.Disk.ProtectionKnown)
            {
                Add(r, "safety.protected", CheckState.CannotCheck, "No operation may touch a volume the running Windows needs; which volumes it needs could not be determined.");
                r.Checks[r.Checks.Count - 1].TextCode = "safety.protected-unknown";
            }
            else
            {
                string hit = null;
                PlanState s = PlanState.From(now);
                foreach (PartOp op in ops)
                {
                    if (op == null) continue;
                    if (op.Kind == OpKind.InitializeDisk && now.Disk.Protected) hit = "the whole disk";
                    if (op.TargetsPartition && op.Kind != OpKind.SetLabel)
                    {
                        PartEntry p = s.Find(op.TargetStart, op.TargetLength);
                        string why = p != null && !s.Created.Contains(p.Start) ? now.ProtectedReason(p) : null;
                        if (why != null && hit == null) hit = why + " at offset " + p.Start;
                    }
                    PlanApply.Apply(s, op);
                }
                Add(r, "safety.protected", Of(hit == null), "No operation may touch a volume the running Windows needs (system, boot, page file, this program)" + (hit != null ? ": " + hit + "." : "."));
            }

            // The whole plan simulated on the disk as it is now.
            DryRunReport dr = now != null && cur != null ? DryRun.Run(now, ops) : null;
            r.DryRun = dr;
            if (dr == null) Add(r, "safety.dry-run", CheckState.CannotCheck, "The plan must simulate without errors on the disk as it is now; it could not be simulated.");
            else Add(r, "safety.dry-run", Of(dr.Ok), "The plan must simulate without errors on the disk as it is now (no overlaps, inside the disk, MBR and file system limits).");

            Risk total = dr != null ? dr.TotalRisk : Risk.Forbidden;
            if (total >= Risk.Critical)
            {
                Add(r, "safety.backup", Of(plan.BackupConfirmed), "A Critical plan needs a verified image of the disk on another physical disk first.");
                string want = ExpectedConfirmation(now);
                r.ExpectedConfirmation = want;
                if (want == null) Add(r, "safety.confirm", CheckState.CannotCheck, "A Critical plan needs the confirmation text typed by hand; it cannot be generated without the disk's details.");
                else Add(r, "safety.confirm", Of(string.Equals(plan.ConfirmationEntered ?? "", want, StringComparison.Ordinal)), "A Critical plan needs the confirmation text typed by hand: " + want);
            }

            // Health: bad -> make an image first; unknown -> cannot check.
            HealthReport h = now != null ? now.Health : null;
            if (h == null || h.Score < 0) Add(r, "safety.health", CheckState.CannotCheck, "The disk's health must be known and not bad; it is unknown.");
            else Add(r, "safety.health", Of(Health.Band(h.Score) != 2), "The disk's health must not be bad (" + h.Score + "%); make an image of it first.");

            // Feature flags: nothing passes this in the present version.
            List<string> off = new List<string>();
            foreach (PartOp op in ops) if (op == null || !PartFeatures.Enabled(op.Kind)) { string k = op == null ? "?" : op.Kind.ToString(); if (!off.Contains(k)) off.Add(k); }
            if (ops.Count == 0) off.Add("(empty plan)");
            bool feature = off.Count == 0;
            Add(r, "safety.feature", Of(feature), "Writing must be enabled in this version for every operation" + (feature ? "." : "; not enabled: " + string.Join(", ", off.ToArray()) + "."));

            bool otherFailed = false;
            foreach (PlanCheck c in r.Checks) if (!c.Passed && c.Code != "safety.feature") otherFailed = true;
            r.Verdict = otherFailed ? SafetyVerdict.Failed : !feature ? SafetyVerdict.NotEnabled : SafetyVerdict.Ok;
            return r;
        }
    }
}
