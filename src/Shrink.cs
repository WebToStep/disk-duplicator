using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DiskDuplicator
{
    // ------------------------------------------------------------------------------------------
    //  T-S01: clone and restore to a smaller disk when the data fits.
    //
    //  ShrinkSource   what the source holds: the partitions and, for each NTFS volume, its used clusters and the highest one
    //                 (read from the volume's own $Bitmap through the snapshot), or why it cannot shrink. Images carry it in their
    //                 metadata ("shrink.*" lines, written by the backup).
    //  ShrinkPlanner  the smallest target and, for a given target, where every partition goes and how long it is.
    //  ShrinkTable    the partition table of the target (GPT or MBR) and the moves of the data (a PartitionPlan).
    //  ShrinkFix      the NTFS changes on the target after the data is written (NtfsVolume.ShrinkPatches).
    // ------------------------------------------------------------------------------------------

    /// <summary>One partition of the source as the shrink planner sees it.</summary>
    internal sealed class SrcPart
    {
        public int Index, Slot;         // PartEntry.Index and .Slot
        public long Start, Length;      // bytes
        public string Kind = "";        // for messages: the file system, else the partition kind
        public string Name = "";        // drive letter, if any
        public bool Ntfs;               // the partition starts with an NTFS boot sector
        public string Refusal = "";     // why it cannot shrink ("" = it can); a key suffix of "shrink.why."
        public int Bps, Cs;             // NTFS: bytes per sector, cluster size
        public long Clusters, LastUsed = -1, Used;      // NTFS: clusters, highest used cluster, used clusters

        public bool Known { get { return Ntfs && LastUsed >= 0 && Cs > 0; } }
        public bool CanShrink { get { return Known && Refusal.Length == 0 && MinLength < Length; } }
        public long UsedBytes { get { return Known ? Used * Cs : Length; } }
        public long End { get { return Start + Length; } }

        /// <summary>The smallest partition this volume can live in without moving data: its highest used cluster, the margin, the backup boot sector.</summary>
        public long MinLength
        {
            get
            {
                if (!Known) return Length;
                long need = (LastUsed + 1) * Cs;
                long min = ShrinkPlanner.AlignUp(need + ShrinkPlanner.Margin(need) + Bps, ShrinkPlanner.MiB);
                return Math.Min(min, Length);
            }
        }

        /// <summary>The partition in messages: its letter, else its number, with what it is and its size.</summary>
        public string Title
        {
            get { return (Name.Length > 0 ? Name : "#" + Index) + " (" + Kind + ", " + Fmt.Size(Length) + ")"; }
        }

        public string Short { get { return Name.Length > 0 ? Name : "#" + Index; } }
    }

    internal sealed class ShrinkSource
    {
        public long DiskSize;
        public int Sector = 512;
        public TableStyle Style;
        public long GptEntryBytes;      // GPT: bytes of the entry array
        public string Problem = "";     // the table cannot be rebuilt: "table", "hybrid", "extended" ("" = it can)
        public List<SrcPart> Parts = new List<SrcPart>();

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public long UsedData
        {
            get
            {
                long n = Parts.Count > 0 ? Parts[0].Start : 0;
                foreach (SrcPart p in Parts) n += p.UsedBytes;
                return n + Tail;
            }
        }

        /// <summary>Bytes at the end of the disk the table needs (the backup GPT), 0 on MBR disks.</summary>
        public long Tail
        {
            get { return Style == TableStyle.Gpt ? (1 + (GptEntryBytes + Sector - 1) / Sector) * Sector : 0; }
        }

        /// <summary>
        /// Reads what the planner needs from a source. raw: whole logical sectors of the disk itself (never a snapshot); volume(start):
        /// a reader of the volume that starts there (through its snapshot); guard(start): null when the volume is read from a snapshot
        /// or a lock, else the refusal code; name(start): its drive letter or "". Never throws: problems become refusals.
        /// </summary>
        public static ShrinkSource Read(Func<long, int, byte[]> raw, Func<long, VolRead> volume, long diskSize, int sector, Func<long, string> guard, Func<long, string> name)
        {
            ShrinkSource s = new ShrinkSource();
            s.DiskSize = diskSize; s.Sector = sector;
            DiskLayout l = PartLayout.Parse(raw, diskSize, sector, sector);
            s.Style = l.Style;
            s.GptEntryBytes = (long)l.GptEntryCount * l.GptEntrySize;
            if (l.Style != TableStyle.Gpt && l.Style != TableStyle.Mbr) s.Problem = "table";
            else if (l.HasErrors || l.UsedBackupGpt || (l.Style == TableStyle.Gpt && !l.GptPrimaryOk)) s.Problem = "table";
            else if (l.HybridMbr) s.Problem = "hybrid";
            foreach (PartEntry p in l.Partitions)
            {
                if (p.IsExtended || p.IsLogical) { if (s.Problem.Length == 0) s.Problem = "extended"; continue; }
                if (!p.Valid || !p.InsideDisk) { s.Problem = "table"; continue; }
                SrcPart x = new SrcPart();
                x.Index = p.Index; x.Slot = p.Slot; x.Start = p.Start; x.Length = p.Length;
                x.Kind = KindOf(p);
                try { x.Name = name != null ? (name(p.Start) ?? "") : ""; } catch (Exception) { x.Name = ""; }
                if (p.Fs == FsKind.Ntfs)
                {
                    x.Ntfs = true;
                    string g = guard != null ? guard(p.Start) : null;
                    if (g != null) x.Refusal = g;
                    Analyze(x, volume(p.Start), sector, x.Refusal.Length == 0);
                }
                else x.Refusal = p.Fs == FsKind.BitLocker ? "bitlocker" : "notntfs";
                s.Parts.Add(x);
            }
            s.Parts.Sort(delegate(SrcPart a, SrcPart b) { return a.Start.CompareTo(b.Start); });
            for (int i = 1; i < s.Parts.Count; i++) if (s.Parts[i].Start < s.Parts[i - 1].End) s.Problem = "table";
            return s;
        }

        /// <summary>Fills the NTFS numbers of a part; full: every check of a shrink (else only the boot sector and $Bitmap, for the estimate).</summary>
        static void Analyze(SrcPart x, VolRead read, int sector, bool full)
        {
            try
            {
                NtfsVolume v = NtfsVolume.Open(read, x.Length, sector);
                x.Bps = v.Bps; x.Cs = v.ClusterSize; x.Clusters = v.Clusters;
                v.Analyze();
                x.LastUsed = v.LastUsed; x.Used = v.Used;
            }
            catch (NtfsRefusal r)
            {
                if (x.Refusal.Length == 0) x.Refusal = r.Code;
                DiagLog.Info("shrink: volume at " + x.Start.ToString(Inv) + " cannot shrink: " + r.Code + " (" + r.Message + ")");
            }
            catch (Exception e)
            {
                if (x.Refusal.Length == 0) x.Refusal = "meta";
                DiagLog.Info("shrink: volume at " + x.Start.ToString(Inv) + " could not be read: " + e.Message);
            }
            if (!full && x.Refusal.Length == 0) x.Refusal = "unguarded";
        }

        static string KindOf(PartEntry p)
        {
            switch (p.Fs)
            {
                case FsKind.Ntfs: return "NTFS";
                case FsKind.Fat12: return "FAT12";
                case FsKind.Fat16: return "FAT16";
                case FsKind.Fat32: return "FAT32";
                case FsKind.ExFat: return "exFAT";
                case FsKind.ReFS: return "ReFS";
                case FsKind.BitLocker: return "BitLocker";
                case FsKind.Ext2: case FsKind.Ext3: case FsKind.Ext4: return p.Fs.ToString().ToLowerInvariant();
                case FsKind.Xfs: return "XFS";
                case FsKind.Btrfs: return "Btrfs";
                case FsKind.Swap: return "swap";
                case FsKind.Luks: return "LUKS";
            }
            switch (p.Kind)
            {
                case PartKind.Efi: return "EFI";
                case PartKind.Msr: return "MSR";
                case PartKind.Recovery: return "Recovery";
            }
            return L.T("shrink.kind.unknown");
        }

        /// <summary>The source of a disk job: the partition table from the disk, the volumes through the source (its snapshots).</summary>
        public static ShrinkSource Of(DiskSource src)
        {
            List<VolumeInfo> vols = src.Volumes;
            int S = src.SectorSize;
            return Read(delegate(long off, int count) { return src.ReadRaw(off, count); },
                delegate(long start) { return Aligned(delegate(long off, byte[] buf, int len) { if (!src.ReadSpan(start + off, buf, 0, len)) Array.Clear(buf, 0, len); }); },
                src.Length, S, delegate(long start) { return src.Guarded(start) ? null : "unguarded"; },
                delegate(long start) { foreach (VolumeInfo v in vols) if (v.Offset == start) return v.Letters.Split(' ')[0]; return ""; });
        }

        /// <summary>A volume reader that only asks its inner reader for whole 4 KiB blocks (devices want aligned requests).</summary>
        internal static VolRead Aligned(VolRead inner)
        {
            return delegate(long off, byte[] buf, int len)
            {
                const int A = 4096;
                long a = off / A * A, e = (off + len + A - 1) / A * A;
                if (a == off && e == off + len) { inner(off, buf, len); return; }
                byte[] b = new byte[e - a];
                inner(a, b, b.Length);
                Buffer.BlockCopy(b, (int)(off - a), buf, 0, len);
            };
        }

        // ---- metadata of an image ----

        public string ToMeta()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("shrink.disk=").Append(Style).Append('|').Append(Sector.ToString(Inv)).Append('|').Append(GptEntryBytes.ToString(Inv)).Append('|').Append(Problem).Append('\n');
            foreach (SrcPart p in Parts)
                sb.Append("shrink.part=").Append(p.Index.ToString(Inv)).Append('|').Append(p.Slot.ToString(Inv)).Append('|').Append(p.Start.ToString(Inv)).Append('|')
                  .Append(p.Length.ToString(Inv)).Append('|').Append(Clean(p.Kind)).Append('|').Append(Clean(p.Name)).Append('|').Append(p.Ntfs ? '1' : '0').Append('|')
                  .Append(p.Refusal).Append('|').Append(p.Bps.ToString(Inv)).Append('|').Append(p.Cs.ToString(Inv)).Append('|').Append(p.Clusters.ToString(Inv)).Append('|')
                  .Append(p.LastUsed.ToString(Inv)).Append('|').Append(p.Used.ToString(Inv)).Append('\n');
            return sb.ToString();
        }

        static string Clean(string s) { return (s ?? "").Replace('|', ' ').Replace('\n', ' ').Replace('\r', ' '); }

        /// <summary>The source as an image's metadata describes it; null when the image has none (made by an older version).</summary>
        public static ShrinkSource FromMeta(string meta, long diskSize)
        {
            ShrinkSource s = null;
            List<SrcPart> parts = new List<SrcPart>();
            try
            {
                foreach (string raw in (meta ?? "").Split('\n'))
                {
                    int eq = raw.IndexOf('=');
                    if (eq < 0) continue;
                    string k = raw.Substring(0, eq), v = raw.Substring(eq + 1);
                    string[] f = v.Split('|');
                    if (k == "shrink.disk" && f.Length >= 4)
                    {
                        s = new ShrinkSource();
                        s.DiskSize = diskSize;
                        s.Style = (TableStyle)Enum.Parse(typeof(TableStyle), f[0]);
                        s.Sector = int.Parse(f[1], Inv);
                        s.GptEntryBytes = long.Parse(f[2], Inv);
                        s.Problem = f[3];
                    }
                    else if (k == "shrink.part" && f.Length >= 13)
                    {
                        SrcPart p = new SrcPart();
                        p.Index = int.Parse(f[0], Inv); p.Slot = int.Parse(f[1], Inv);
                        p.Start = long.Parse(f[2], Inv); p.Length = long.Parse(f[3], Inv);
                        p.Kind = f[4]; p.Name = f[5]; p.Ntfs = f[6] == "1"; p.Refusal = f[7];
                        p.Bps = int.Parse(f[8], Inv); p.Cs = int.Parse(f[9], Inv); p.Clusters = long.Parse(f[10], Inv);
                        p.LastUsed = long.Parse(f[11], Inv); p.Used = long.Parse(f[12], Inv);
                        parts.Add(p);
                    }
                }
            }
            catch (Exception e)
            {
                DiagLog.Warn("shrink: the image's layout lines cannot be read: " + e.Message);
                return null;
            }
            if (s == null) return null;
            parts.Sort(delegate(SrcPart a, SrcPart b) { return a.Start.CompareTo(b.Start); });
            s.Parts = parts;
            return s;
        }
    }

    /// <summary>A partition of the target: where it goes and how long it is.</summary>
    internal sealed class PlacedPart
    {
        public SrcPart P;
        public long NewStart, NewLength;
        public bool Moved { get { return NewStart != P.Start; } }
        public bool Shrunk { get { return NewLength < P.Length; } }
    }

    internal enum ShrinkOutcome { Full, Fit, Shrink, Refused }

    internal sealed class ShrinkPlan
    {
        public ShrinkOutcome Outcome;
        public long TargetSize, MinDisk, UsedData;
        public string Message = "";             // Refused: what to tell the user
        public string Case = "";                // Refused: "data", "move", "block", "table", "noinfo" (for tests and the log)
        public long MoveBytes;                  // case "move": how much the user should shrink the volume in Windows
        public SrcPart MoveVolume;
        public ShrinkSource Source;
        public List<PlacedPart> Parts = new List<PlacedPart>();

        public bool Changes { get { return Outcome == ShrinkOutcome.Fit || Outcome == ShrinkOutcome.Shrink; } }

        public List<PlacedPart> ShrunkParts
        {
            get { List<PlacedPart> l = new List<PlacedPart>(); foreach (PlacedPart p in Parts) if (p.Shrunk) l.Add(p); return l; }
        }

        /// <summary>The line "data X · at least Y needed on the target".</summary>
        public string SizeLine() { return L.F("fit.line", Fmt.Size(UsedData), Fmt.Size(MinDisk)); }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Outcome).Append(" target ").Append(TargetSize).Append(" min ").Append(MinDisk).Append(" used ").Append(UsedData);
            if (Case.Length > 0) sb.Append(" case ").Append(Case);
            foreach (PlacedPart p in Parts)
                sb.Append("\n  #").Append(p.P.Index).Append(' ').Append(p.P.Start).Append('+').Append(p.P.Length).Append(" -> ").Append(p.NewStart).Append('+').Append(p.NewLength);
            return sb.ToString();
        }
    }

    internal static class ShrinkPlanner
    {
        public const long MiB = 1L << 20, GiB = 1L << 30;

        /// <summary>Room left free after the highest used cluster of a shrunk volume: 1 GiB plus 1 % of what lies below it.</summary>
        public static long MarginFixed = GiB;

        public static long Margin(long usedEnd) { return MarginFixed + usedEnd / 100; }

#if VERIFYTEST
        // Test builds only: the volumes of the test disks are a few MiB; DDUP_TEST_SHRINK_MARGIN = bytes replaces the 1 GiB.
        static ShrinkPlanner()
        {
            long m;
            string v = Environment.GetEnvironmentVariable("DDUP_TEST_SHRINK_MARGIN");
            if (!string.IsNullOrEmpty(v) && long.TryParse(v, out m) && m >= 0) MarginFixed = m;
        }
#endif

        public static long AlignUp(long v, long a) { return (v + a - 1) / a * a; }

        static long UsableEnd(ShrinkSource s, long T)
        {
            long S = s.Sector;
            if (s.Style == TableStyle.Gpt) return (T / S - 1 - (s.GptEntryBytes + S - 1) / S) * S;
            return Math.Min(T / S, 0xFFFFFFFFL) * S;
        }

        /// <summary>Places the partitions from index f on, one after the other; before f they stay. Returns the end.</summary>
        static long Pack(ShrinkSource s, long[] len, long[] start, int f)
        {
            long end = 0;
            for (int i = 0; i < s.Parts.Count; i++)
            {
                SrcPart p = s.Parts[i];
                if (i <= f || f < 0) start[i] = p.Start;
                else
                {
                    start[i] = AlignUp(end, p.Start % MiB == 0 ? MiB : s.Sector);
                    if (start[i] > p.Start) start[i] = AlignUp(end, s.Sector);     // an unaligned source: sector alignment only
                }
                end = Math.Max(end, start[i] + len[i]);
            }
            return end;
        }

        /// <summary>The plan for a target of targetSize bytes. Never throws; a target that cannot hold the source gets a Refused plan with a message.</summary>
        public static ShrinkPlan Plan(ShrinkSource s, long targetSize)
        {
            ShrinkPlan plan = new ShrinkPlan();
            plan.Source = s; plan.TargetSize = targetSize;
            int n = s.Parts.Count;
            long tail = s.Tail;
            plan.UsedData = s.UsedData;
            long origEnd = 0;
            foreach (SrcPart p in s.Parts) origEnd = Math.Max(origEnd, p.End);
            int f = -1;
            if (s.Problem.Length == 0 && n > 0) f = 0;      // the first partition stays; the others are packed behind it (gaps closed)
            long[] len = new long[n], start = new long[n];
            for (int i = 0; i < n; i++) len[i] = s.Parts[i].MinLength;
            long minEnd = f >= 0 ? Pack(s, len, start, f) : origEnd;
            plan.MinDisk = Math.Min(Math.Min(minEnd, origEnd) + tail, s.DiskSize);
            if (n == 0) plan.MinDisk = s.DiskSize;

            if (targetSize >= s.DiskSize) { plan.Outcome = ShrinkOutcome.Full; return plan; }
            long usable = UsableEnd(s, targetSize);
            if (s.Problem.Length > 0 || n == 0) return Refuse(plan, "table", L.F("err.shrink.table", Fmt.Size(targetSize), Fmt.Size(s.DiskSize), L.T("shrink.table." + (n == 0 ? "table" : s.Problem))));
            if (origEnd <= usable)
            {
                plan.Outcome = ShrinkOutcome.Fit;
                foreach (SrcPart p in s.Parts) plan.Parts.Add(Placed(p, p.Start, p.Length));
                return plan;
            }
            if (f < 0 || minEnd > usable) return Diagnose(plan, s, minEnd, usable);

            // Every partition starts at its full size; the biggest volume that can shrink gives up what does not fit (normally C:,
            // which then takes all the room the target allows), the next one only when that is not enough.
            List<int> order = new List<int>();
            for (int i = 0; i < n; i++) if (s.Parts[i].CanShrink) order.Add(i);
            order.Sort(delegate(int a, int b) { return s.Parts[b].Length.CompareTo(s.Parts[a].Length); });
            for (int i = 0; i < n; i++) len[i] = s.Parts[i].Length;
            long end = Pack(s, len, start, f);
            for (int k = 0; k < n + 8 && end > usable; k++)
            {
                long over = AlignUp(end - usable, MiB);
                foreach (int i in order)
                {
                    long can = len[i] - s.Parts[i].MinLength;
                    if (can <= 0) continue;
                    long take = Math.Min(can, over);
                    len[i] -= take;
                    break;
                }
                end = Pack(s, len, start, f);
            }
            if (end > usable) return Diagnose(plan, s, minEnd, usable);
            plan.Outcome = ShrinkOutcome.Shrink;
            for (int i = 0; i < n; i++) plan.Parts.Add(Placed(s.Parts[i], start[i], len[i]));
            return plan;
        }

        static PlacedPart Placed(SrcPart p, long start, long len)
        {
            PlacedPart x = new PlacedPart();
            x.P = p; x.NewStart = start; x.NewLength = len;
            return x;
        }

        static ShrinkPlan Refuse(ShrinkPlan plan, string kase, string message)
        {
            plan.Outcome = ShrinkOutcome.Refused;
            plan.Case = kase;
            plan.Message = message;
            plan.Parts.Clear();
            return plan;
        }

        /// <summary>Why the target is too small: too much data, data near the end of a volume, or a partition that cannot shrink.</summary>
        static ShrinkPlan Diagnose(ShrinkPlan plan, ShrinkSource s, long minEnd, long usable)
        {
            string T = Fmt.Size(plan.TargetSize), need = Fmt.Size(plan.MinDisk);
            if (plan.TargetSize < plan.UsedData)
                return Refuse(plan, "data", L.F("err.shrink.data", Fmt.Size(plan.UsedData), T));
            // minEnd is the end of the layout with every volume at its own minimum. Beyond the usable end even then: the data of the
            // volumes (their highest used cluster plus the margin) does not fit, and no partition that keeps its size is to blame.
            bool tooSmall = minEnd > usable;
            // The biggest NTFS volume that could shrink: if Windows moves its data down, a smaller copy of it fits.
            SrcPart big = null;
            foreach (SrcPart p in s.Parts)
                if (p.Known && p.Refusal.Length == 0 && (big == null || p.Length > big.Length)) big = p;
            if (big != null && tooSmall)
            {
                long over = minEnd - usable;
                long x = big.MinLength - over;          // the size the volume may keep and still fit (when it is not shrunk here)
                long used = big.UsedBytes;
                long bytes = AlignUp(big.Length - x, MiB);
                if (x >= used + Margin(used) && bytes > 0 && bytes < big.Length)
                {
                    plan.MoveBytes = bytes; plan.MoveVolume = big;
                    return Refuse(plan, "move", L.F("err.shrink.move", T, need, big.Short, (bytes / MiB).ToString(CultureInfo.InvariantCulture), Fmt.Size(bytes)));
                }
            }
            // A partition that keeps its size blocks the copy only if the copy would fit were that partition smaller: a volume whose
            // minimum is known shrinks to it, one that is not understood (not NTFS, BitLocker) to nothing. The biggest such one is named.
            SrcPart block = null;
            for (int i = 0; i < s.Parts.Count; i++)
            {
                SrcPart c = s.Parts[i];
                if (c.CanShrink || (block != null && c.Length <= block.Length)) continue;
                long[] len = new long[s.Parts.Count], start = new long[s.Parts.Count];
                for (int j = 0; j < len.Length; j++)
                    len[j] = j == i ? (s.Parts[j].Known ? s.Parts[j].MinLength : 0) : (s.Parts[j].CanShrink ? s.Parts[j].MinLength : s.Parts[j].Length);
                if (Pack(s, len, start, 0) <= usable) block = c;
            }
            if (block != null)
                return Refuse(plan, "block", L.F("err.shrink.block", T, need, block.Title, L.T("shrink.why." + (block.Refusal.Length > 0 ? block.Refusal : "full"))));
            if (tooSmall)
                return Refuse(plan, "small", L.F("err.shrink.small", T, need, Fmt.Size(plan.UsedData)));
            // Several partitions together keep the copy from fitting: name the biggest one that cannot shrink.
            foreach (SrcPart p in s.Parts)
                if (!p.CanShrink && (block == null || p.Length > block.Length)) block = p;
            if (block != null)
                return Refuse(plan, "block", L.F("err.shrink.block", T, need, block.Title, L.T("shrink.why." + (block.Refusal.Length > 0 ? block.Refusal : "full"))));
            return Refuse(plan, "data", L.F("err.shrink.data", Fmt.Size(plan.UsedData), T));
        }

        /// <summary>For a restore: the plan from the image's metadata; an image without it only fits a target as big as its disk.</summary>
        public static ShrinkPlan ForImage(string meta, long imageSize, long targetSize)
        {
            ShrinkSource s = ShrinkSource.FromMeta(meta, imageSize);
            if (s != null) return Plan(s, targetSize);
            ShrinkPlan p = new ShrinkPlan();
            p.TargetSize = targetSize; p.MinDisk = imageSize; p.UsedData = imageSize;
            if (targetSize >= imageSize) { p.Outcome = ShrinkOutcome.Full; return p; }
            return Refuse(p, "noinfo", L.F("err.shrink.oldimage", Fmt.Size(targetSize), Fmt.Size(imageSize)));
        }
    }

    /// <summary>The partition table of a target that is smaller than its source, as a PartitionPlan (moves, drop, final table).</summary>
    internal static class ShrinkTable
    {
        /// <summary>
        /// first: the first chunk of the source as it is written (it holds the table). Checks that the table is the one the plan was
        /// made from, then moves and resizes the entries. Throws IOException when anything does not match.
        /// </summary>
        public static PartitionPlan Build(byte[] first, int len, int S, ShrinkPlan sp, long targetSize)
        {
            ShrinkSource s = sp.Source;
            if (targetSize != sp.TargetSize) throw Mismatch("target is " + targetSize + " bytes, the plan was made for " + sp.TargetSize);
            if (S != s.Sector) throw Mismatch("sector size " + S + ", the plan was made for " + s.Sector);
            DiskLayout l = PartLayout.Parse(delegate(long off, int count)
            {
                if (off + count > len) return null;
                byte[] b = new byte[count];
                Buffer.BlockCopy(first, (int)off, b, 0, count);
                return b;
            }, s.DiskSize, S, S);
            if (l.Style != s.Style) throw Mismatch("the table is " + l.Style + ", the plan was made for " + s.Style);
            int listed = 0;
            foreach (PartEntry e in l.Partitions)
            {
                if (e.IsExtended || e.IsLogical) throw Mismatch("extended partitions");
                PlacedPart pp = null;
                foreach (PlacedPart x in sp.Parts) if (x.P.Slot == e.Slot && x.P.Start == e.Start && x.P.Length == e.Length) pp = x;
                if (pp == null) throw Mismatch("partition #" + e.Index + " is not in the plan");
                listed++;
            }
            if (listed != sp.Parts.Count) throw Mismatch(listed + " partitions, the plan has " + sp.Parts.Count);

            PartitionPlan plan = new PartitionPlan();
            plan.DropFrom = DropFrom(sp);
            foreach (PlacedPart p in sp.Parts)
                if (p.P.Start >= plan.DropFrom)
                    plan.Moves.Add(new long[] { p.P.Start, p.P.Start + Math.Min(p.P.Length, p.NewLength), p.NewStart - p.P.Start });
            // Nothing of the copy may land past the end of the target (T-S03): the 1:1 part ends at DropFrom, the moves where they go.
            if (plan.DropFrom > targetSize) throw Mismatch("the copy reaches " + plan.DropFrom + ", the target has " + targetSize + " bytes");
            foreach (long[] m in plan.Moves)
                if (m[1] + m[2] > targetSize) throw Mismatch("a partition would end at " + (m[1] + m[2]) + ", the target has " + targetSize + " bytes");

            long T = targetSize / S;
            if (s.Style == TableStyle.Gpt)
            {
                int h = S;
                int headerSize = BitConverter.ToInt32(first, h + 12);
                long entLba = BitConverter.ToInt64(first, h + 72);
                int n = BitConverter.ToInt32(first, h + 80), size = BitConverter.ToInt32(first, h + 84);
                long entBytes = (long)n * size;
                if (entBytes != s.GptEntryBytes || entLba * S + entBytes > len || headerSize < 92 || headerSize > S) throw Mismatch("GPT header");
                int entSectors = (int)((entBytes + S - 1) / S);
                byte[] ent = new byte[entBytes];
                Buffer.BlockCopy(first, (int)(entLba * S), ent, 0, (int)entBytes);
                foreach (PlacedPart p in sp.Parts)
                {
                    int o = p.P.Slot * size;
                    Buffer.BlockCopy(BitConverter.GetBytes(p.NewStart / S), 0, ent, o + 32, 8);
                    Buffer.BlockCopy(BitConverter.GetBytes((p.NewStart + p.NewLength) / S - 1), 0, ent, o + 40, 8);
                }
                byte[] guid = new byte[16];
                Buffer.BlockCopy(first, h + 56, guid, 0, 16);
                long lastUsable = T - 2 - entSectors;
                plan.BackupOffset = (T - 1 - entSectors) * S;
                plan.TableLength = (int)((entLba * S + entBytes + S - 1) / S * S);
                plan.FinalFirst = PartitionPlan.MakeGpt(first, len, S, ent, guid, T, entSectors, lastUsable, headerSize, out plan.FinalBackup);
            }
            else
            {
                byte[] f = new byte[len];
                Buffer.BlockCopy(first, 0, f, 0, len);
                foreach (PlacedPart p in sp.Parts)
                {
                    if (!p.Moved && !p.Shrunk) continue;
                    int o = 446 + p.P.Slot * 16;
                    long lba = p.NewStart / S, cnt = p.NewLength / S;
                    if (lba + cnt > 0xFFFFFFFFL) throw Mismatch("MBR partition past 2^32 sectors");
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)lba), 0, f, o + 8, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)cnt), 0, f, o + 12, 4);
                    // CHS cannot address these sectors anyway: the "use LBA" values, as Windows writes them for big disks.
                    f[o + 1] = 0xFE; f[o + 2] = 0xFF; f[o + 3] = 0xFF;
                    f[o + 5] = 0xFE; f[o + 6] = 0xFF; f[o + 7] = 0xFF;
                }
                plan.FinalFirst = f;
                plan.TableLength = S;
            }
            return plan;
        }

        /// <summary>
        /// T-S03: where the 1:1 copy of the source stops. Below it lie the head of the disk (the table and whatever precedes the first
        /// partition) and the partitions that keep their place and size, with the gaps between them: all of it below the start of
        /// the first partition that changes, so inside the target and below every moved partition's new place. From there on only
        /// the partitions are written, at their new offsets (shrunk ones cut); unallocated source space there (a gap left by a
        /// Windows shrink, alignment gaps, the tail) is not copied at all, so it can never land past the end of the target nor on
        /// a moved partition. Without a change: the end of the last partition (the unallocated tail is not copied).
        /// </summary>
        internal static long DropFrom(ShrinkPlan sp)
        {
            PlacedPart firstChange = null;
            foreach (PlacedPart p in sp.Parts)
                if (p.Moved || p.Shrunk) { firstChange = p; break; }
            long origEnd = 0;
            foreach (PlacedPart p in sp.Parts) origEnd = Math.Max(origEnd, p.P.End);
            if (firstChange == null) return origEnd;
            // The end of the last partition before the first change: the gap between it and the change is not copied either.
            long drop = firstChange.P.Start, prev = -1;
            foreach (PlacedPart p in sp.Parts)
                if (p != firstChange && p.P.End <= firstChange.P.Start) prev = Math.Max(prev, p.P.End);
            if (prev >= 0) drop = prev;
            return drop;
        }

        static IOException Mismatch(string what)
        {
            DiagLog.Warn("shrink: the partition table does not match the plan: " + what);
            return new IOException(L.F("err.shrink.mismatch", what));
        }
    }

    /// <summary>The NTFS changes on the target, once every chunk is written: the shrunk volumes, and the boot sectors of moved ones.</summary>
    internal static class ShrinkFix
    {
        /// <summary>Patches at disk offsets of the target. read: bytes of the target at a disk offset. Throws IOException with the reason.</summary>
        public static List<VolPatch> Patches(ShrinkPlan sp, Func<long, int, byte[]> read, int S, Action<string> log)
        {
            List<VolPatch> res = new List<VolPatch>();
            foreach (PlacedPart p in sp.Parts)
            {
                if (!p.Shrunk && !(p.Moved && p.P.Ntfs)) continue;
                long at = p.NewStart;
                VolRead vr = ShrinkSource.Aligned(delegate(long off, byte[] buf, int len)
                {
                    byte[] b = read(at + off, len);
                    Buffer.BlockCopy(b, 0, buf, 0, len);
                });
                List<VolPatch> list;
                try
                {
                    NtfsVolume v = NtfsVolume.Open(vr, p.P.Length, S);
                    long oldLba = p.P.Start / S, newLba = p.NewStart / S;
                    long moveTo = p.Moved && BitConverter.ToUInt32(v.Boot, 0x1C) == oldLba ? newLba : -1;
                    if (p.Shrunk)
                    {
                        v.Analyze();
                        if (p.P.Known && v.LastUsed > p.P.LastUsed) throw new NtfsRefusal("bitmap", "the copy uses cluster " + v.LastUsed + ", the plan knew " + p.P.LastUsed);
                        list = v.ShrinkPatches(p.NewLength, moveTo);
                        long nc = NtfsVolume.ClustersFor(p.NewLength, v.Bps, v.ClusterSize);
                        log(L.F("log.shrink.ntfs", p.P.Short, Fmt.Size(v.Clusters * v.ClusterSize), Fmt.Size(nc * v.ClusterSize)));
                        DiagLog.Info("shrink: NTFS at " + at + " shrunk from " + v.Clusters + " to " + nc + " clusters (highest used " + v.LastUsed + ")");
                    }
                    else
                    {
                        if (moveTo < 0) continue;
                        list = v.MovePatches(moveTo);
                    }
                }
                catch (NtfsRefusal r)
                {
                    DiagLog.Error("shrink: NTFS at " + at + " on the target: " + r.Code + " (" + r.Message + ")");
                    if (!p.Shrunk) continue;        // a moved volume keeps its old hidden sectors; nothing else depends on them on GPT
                    throw new IOException(L.F("err.shrink.fix", p.P.Short, L.T("shrink.why." + r.Code)));
                }
                foreach (VolPatch x in list)
                {
                    if (x.Offset < 0 || x.Offset + x.Data.Length > p.NewLength) throw new IOException(L.F("err.shrink.fix", p.P.Short, "patch outside the partition"));
                    res.Add(new VolPatch(at + x.Offset, x.Data));
                }
            }
            return res;
        }
    }
}
