#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>Test builds only (T15): PartLayout.Parse on synthetic disk images held as sparse sectors in memory. No disk is opened.</summary>
    internal static class PartLayoutTests
    {
        const long MiB = 1024 * 1024;
        static string failed;
        static Action<string> log;
        static int unalignedReads;

        static void Expect(string name, bool ok) { Expect(name, ok, null); }

        static void Expect(string name, bool ok, DiskLayout l)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok)
            {
                if (l != null) log(l.Summary());
                if (failed == null) failed = "selftest FAILED: " + name;
            }
        }

        // ------------------------------------------------ a sparse disk image

        internal sealed class Img
        {
            public long Size;
            public int S;
            public Dictionary<long, byte[]> Sec = new Dictionary<long, byte[]>();
            public long FailLba = -1;           // a read that covers this LBA throws

            public Img(long size, int s) { Size = size; S = s; }

            public long Sectors { get { return Size / S; } }

            public byte[] Get(long lba)
            {
                byte[] b;
                if (!Sec.TryGetValue(lba, out b)) { b = new byte[S]; Sec[lba] = b; }
                return b;
            }

            public void Write(long off, byte[] data)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    long p = off + i;
                    Get(p / S)[(int)(p % S)] = data[i];
                }
            }

            public byte Peek(long off)
            {
                byte[] b;
                return Sec.TryGetValue(off / S, out b) ? b[(int)(off % S)] : (byte)0;
            }

            public void Poke(long off, byte v) { Get(off / S)[(int)(off % S)] = v; }

            public int ReadSector;          // the logical sector size the parser was told; reads must be whole sectors of it

            public byte[] ReadAt(long off, int count)
            {
                int rs = ReadSector > 0 ? ReadSector : S;
                if (off % rs != 0 || count % rs != 0) { unalignedReads++; throw new ArgumentException("unaligned read"); }
                if (off < 0 || count < 0) throw new ArgumentOutOfRangeException("off");
                long first = off / S, last = (off + count - 1) / S;
                if (count > 0 && FailLba >= first && FailLba <= last) throw new System.IO.IOException("simulated read error");
                byte[] r = new byte[count];
                for (long lba = first; count > 0 && lba <= last; lba++)
                {
                    byte[] b;
                    if (!Sec.TryGetValue(lba, out b)) continue;
                    long from = Math.Max(off, lba * S), to = Math.Min(off + count, (lba + 1) * S);
                    Buffer.BlockCopy(b, (int)(from - lba * S), r, (int)(from - off), (int)(to - from));
                }
                return r;
            }

            public Img Clone()
            {
                Img c = new Img(Size, S);
                c.FailLba = FailLba;
                foreach (KeyValuePair<long, byte[]> kv in Sec) c.Sec[kv.Key] = (byte[])kv.Value.Clone();
                return c;
            }
        }

        internal static DiskLayout Parse(Img m) { return Parse(m, m.Size, m.S, m.S); }

        internal static DiskLayout Parse(Img m, long size, int logical, int physical)
        {
            m.ReadSector = logical;
            return PartLayout.Parse(delegate(long off, int count) { return m.ReadAt(off, count); }, size, logical, physical);
        }

        static void W16(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        static void W32(byte[] b, int o, uint v) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (8 * i)); }
        static void W64(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }
        static void Str(byte[] b, int o, string s) { for (int i = 0; i < s.Length; i++) b[o + i] = (byte)s[i]; }

        // ------------------------------------------------ MBR images

        /// <summary>Each entry: { status, type, startLba, count }.</summary>
        internal static Img Mbr(long size, int S, params uint[][] e)
        {
            Img m = new Img(size, S);
            byte[] s = new byte[512];
            W32(s, 440, 0xA1B2C3D4);
            for (int i = 0; i < e.Length; i++)
            {
                int o = 446 + 16 * i;
                s[o] = (byte)e[i][0]; s[o + 4] = (byte)e[i][1];
                W32(s, o + 8, e[i][2]); W32(s, o + 12, e[i][3]);
            }
            s[510] = 0x55; s[511] = 0xAA;
            m.Write(0, s);
            return m;
        }

        internal static uint[] E(uint status, uint type, uint start, uint count) { return new uint[] { status, type, start, count }; }

        internal static void Ebr(Img m, long lba, byte type, uint rel, uint count, uint nextRel, uint nextCount)
        {
            byte[] s = new byte[512];
            s[446 + 4] = type; W32(s, 446 + 8, rel); W32(s, 446 + 12, count);
            if (nextCount > 0) { s[462 + 4] = 0x05; W32(s, 462 + 8, nextRel); W32(s, 462 + 12, nextCount); }
            s[510] = 0x55; s[511] = 0xAA;
            m.Write(lba * m.S, s);
        }

        /// <summary>128 MiB, 512-byte sectors: primary 20 MiB at 1 MiB, extended 21..119 MiB with three 10 MiB logicals.</summary>
        internal static Img MbrExtended()
        {
            Img m = Mbr(128 * MiB, 512, E(0x80, 0x07, 2048, 40960), E(0, 0x0F, 43008, 200704));
            Ebr(m, 43008, 0x07, 2048, 20480, 22528, 22528);
            Ebr(m, 65536, 0x83, 2048, 20480, 45056, 22528);
            Ebr(m, 88064, 0x0B, 2048, 20480, 0, 0);
            return m;
        }

        // ------------------------------------------------ GPT images

        internal sealed class GP
        {
            public Guid Type, Id;
            public ulong First, Last, Attr;
            public string Name;
            public GP(Guid t, ulong first, ulong last, string name, int id) { Type = t; First = first; Last = last; Name = name; Id = G(id); }
        }

        internal static Guid G(int n) { return new Guid(n, 0x1234, 0x5678, new byte[] { 1, 2, 3, 4, 5, 6, 7, (byte)n }); }
        static readonly Guid DiskG = new Guid("11111111-2222-3333-4444-555555555555");

        static byte[] Entries(List<GP> ps, uint count)
        {
            byte[] e = new byte[count * 128];
            for (int i = 0; i < ps.Count; i++)
            {
                int o = i * 128;
                Buffer.BlockCopy(ps[i].Type.ToByteArray(), 0, e, o, 16);
                Buffer.BlockCopy(ps[i].Id.ToByteArray(), 0, e, o + 16, 16);
                W64(e, o + 32, ps[i].First); W64(e, o + 40, ps[i].Last); W64(e, o + 48, ps[i].Attr);
                byte[] n = Encoding.Unicode.GetBytes(ps[i].Name);
                Buffer.BlockCopy(n, 0, e, o + 56, Math.Min(n.Length, 72));
            }
            return e;
        }

        static byte[] Header(int S, ulong my, ulong alt, ulong fu, ulong lu, Guid disk, ulong entLba, uint count, uint ecrc)
        {
            byte[] h = new byte[S];
            Str(h, 0, "EFI PART");
            W32(h, 8, 0x00010000); W32(h, 12, 92);
            W64(h, 24, my); W64(h, 32, alt); W64(h, 40, fu); W64(h, 48, lu);
            Buffer.BlockCopy(disk.ToByteArray(), 0, h, 56, 16);
            W64(h, 72, entLba); W32(h, 80, count); W32(h, 84, 128); W32(h, 88, ecrc);
            W32(h, 16, GptCrc.Compute(h, 0, 92));
            return h;
        }

        static ulong ESecs(int S) { return (ulong)((128 * 128 + S - 1) / S); }
        static ulong FirstUsable(int S) { return 2 + ESecs(S); }
        internal static ulong LastUsable(Img m) { return (ulong)m.Sectors - 2 - ESecs(m.S); }

        static void WriteGpt(Img m, byte[] ent, Guid disk, bool prim, bool back)
        {
            int S = m.S;
            ulong last = (ulong)m.Sectors - 1, es = ESecs(S);
            uint ecrc = GptCrc.Compute(ent, 0, ent.Length);
            if (prim) { m.Write(2L * S, ent); m.Write(S, Header(S, 1, last, FirstUsable(S), LastUsable(m), disk, 2, 128, ecrc)); }
            if (back) { ulong bl = last - es; m.Write((long)bl * S, ent); m.Write((long)last * S, Header(S, last, 1, FirstUsable(S), LastUsable(m), disk, bl, 128, ecrc)); }
        }

        static void Pmbr(Img m, int extraType)
        {
            byte[] s = new byte[512];
            W32(s, 440, 0x01020304);
            s[446 + 4] = 0xEE; W32(s, 446 + 8, 1); W32(s, 446 + 12, (uint)Math.Min(m.Sectors - 1, 0xFFFFFFFFL));
            if (extraType != 0) { s[462 + 4] = (byte)extraType; W32(s, 462 + 8, 2048); W32(s, 462 + 12, 2048); }
            s[510] = 0x55; s[511] = 0xAA;
            m.Write(0, s);
        }

        internal static Img Gpt(long size, int S, List<GP> ps)
        {
            Img m = new Img(size, S);
            Pmbr(m, 0);
            WriteGpt(m, Entries(ps, 128), DiskG, true, true);
            return m;
        }

        /// <summary>EFI 100 MiB, MSR 16 MiB, C, Recovery 1 GiB, ending 1 MiB before the end; FAT32 / NTFS boot sectors written.</summary>
        internal static Img Windows(long size, int S)
        {
            ulong per = (ulong)(MiB / S), tot = (ulong)(size / MiB);
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidEfi, per, 101 * per - 1, "EFI system partition", 1));
            ps.Add(new GP(PartLayout.GuidMsr, 101 * per, 117 * per - 1, "Microsoft reserved partition", 2));
            ps.Add(new GP(PartLayout.GuidBasicData, 117 * per, (tot - 1 - 1024) * per - 1, "Basic data partition", 3));
            ps.Add(new GP(PartLayout.GuidRecovery, (tot - 1 - 1024) * per, (tot - 1) * per - 1, "", 4));
            ps[3].Attr = 0x8000000000000001UL;
            Img m = Gpt(size, S, ps);
            PutFs(m, (long)ps[0].First * S, FsKind.Fat32);
            PutFs(m, (long)ps[2].First * S, FsKind.Ntfs);
            PutFs(m, (long)ps[3].First * S, FsKind.Ntfs);
            return m;
        }

        // ------------------------------------------------ file system signatures

        internal static void PutFs(Img m, long start, FsKind k)
        {
            byte[] b = new byte[512];
            switch (k)
            {
                case FsKind.Ntfs: b[0] = 0xEB; b[1] = 0x52; b[2] = 0x90; Str(b, 3, "NTFS    "); b[510] = 0x55; b[511] = 0xAA; break;
                case FsKind.ExFat: b[0] = 0xEB; b[1] = 0x76; b[2] = 0x90; Str(b, 3, "EXFAT   "); b[510] = 0x55; b[511] = 0xAA; break;
                case FsKind.ReFS: Str(b, 3, "ReFS"); Str(b, 16, "FSRS"); break;
                case FsKind.BitLocker: b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90; Str(b, 3, "-FVE-FS-"); b[510] = 0x55; b[511] = 0xAA; break;
                case FsKind.Fat12: Bpb(b, 512, 1, 1, 2, 224, 2880, 0, 9, 0); break;
                case FsKind.Fat16: Bpb(b, 512, 4, 4, 2, 512, 0, 200000, 200, 0); break;
                case FsKind.Fat32: Bpb(b, 512, 8, 32, 2, 0, 0, 2000000, 0, 1000); Str(b, 82, "FAT32   "); break;
                case FsKind.Luks: Str(b, 0, "LUKS"); b[4] = 0xBA; b[5] = 0xBE; b[7] = 1; break;
                case FsKind.Xfs: Str(b, 0, "XFSB"); break;
                case FsKind.Ext2: case FsKind.Ext3: case FsKind.Ext4:
                {
                    byte[] sb = new byte[1024];
                    W16(sb, 56, 0xEF53);
                    if (k != FsKind.Ext2) W32(sb, 0x5C, 0x4 | 0x20);            // has_journal, resize_inode
                    if (k == FsKind.Ext4) { W32(sb, 0x60, 0x2 | 0x40 | 0x200); W32(sb, 0x64, 0x1 | 0x2 | 0x8); }    // filetype extents flex_bg; huge_file
                    else W32(sb, 0x60, 0x2);
                    m.Write(start + 1024, sb);
                    return;
                }
                case FsKind.Swap: { byte[] p = new byte[10]; Str(p, 0, "SWAPSPACE2"); m.Write(start + 4096 - 10, p); return; }
                case FsKind.Btrfs: { byte[] p = new byte[8]; Str(p, 0, "_BHRfS_M"); m.Write(start + 65536 + 64, p); return; }
                default: return;
            }
            m.Write(start, b);
        }

        static void Bpb(byte[] b, int bps, int spc, int rsv, int fats, int root, int tot16, uint tot32, int fat16, uint fat32)
        {
            b[0] = 0xEB; b[1] = 0x3C; b[2] = 0x90; Str(b, 3, "MSDOS5.0");
            W16(b, 11, bps); b[13] = (byte)spc; W16(b, 14, rsv); b[16] = (byte)fats; W16(b, 17, root);
            W16(b, 19, tot16); b[21] = 0xF8; W16(b, 22, fat16); W32(b, 32, tot32); W32(b, 36, fat32);
            b[510] = 0x55; b[511] = 0xAA;
        }

        static List<PartKind> Kinds(DiskLayout l) { List<PartKind> r = new List<PartKind>(); foreach (PartEntry p in l.Partitions) r.Add(p.Kind); return r; }
        static List<FsKind> Fss(DiskLayout l) { List<FsKind> r = new List<FsKind>(); foreach (PartEntry p in l.Partitions) r.Add(p.Fs); return r; }

        static bool Same<T>(List<T> a, params T[] b)
        {
            if (a.Count != b.Length) return false;
            for (int i = 0; i < b.Length; i++) if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return false;
            return true;
        }

        static bool AllAligned(DiskLayout l) { foreach (PartEntry p in l.Partitions) if (!p.Aligned) return false; return true; }

        // ------------------------------------------------ the tests

        public static int Run(Action<string> logger)
        {
            log = logger;
            failed = null;
            unalignedReads = 0;
            Stopwatch total = Stopwatch.StartNew();

            Raw();
            MbrCases();
            GptWindows();
            GptDamage();
            Geometry();
            Sizes();
            FileSystems();
            FreeSpans();
            Fingerprints();
            Odd();
            T18();
            Expect("every read the parser made was whole sectors", unalignedReads == 0);
            Fuzz();

            log("part-selftest: " + total.ElapsedMilliseconds + " ms");
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void Raw()
        {
            Img m = new Img(128 * MiB, 512);
            DiskLayout l = Parse(m);
            Expect("RAW 128 MiB: style Raw, no partitions, no issues", l.Style == TableStyle.Raw && l.Partitions.Count == 0 && l.Issues.Count == 0, l);
            Expect("RAW: one free span, usable from 1 MiB to the end", l.Free.Count == 1 && l.Free[0].Start == 0 && l.Free[0].AlignedStart == MiB && l.Free[0].AlignedLength == 127 * MiB, l);
            Expect("RAW: fingerprint is 64 hex chars", l.Fingerprint.Length == 64);

            Img f = new Img(64 * MiB, 512);
            PutFs(f, 0, FsKind.Ntfs);
            l = Parse(f);
            Expect("superfloppy: NTFS over the whole disk is Raw + WholeDiskFs, no free space", l.Style == TableStyle.Raw && l.WholeDiskFs == FsKind.Ntfs && l.Free.Count == 0 && l.Has("disk.superfloppy"), l);
            f = new Img(64 * MiB, 512);
            PutFs(f, 0, FsKind.Fat16);
            l = Parse(f);
            Expect("superfloppy: FAT16 boot sector with no plausible entries", l.Style == TableStyle.Raw && l.WholeDiskFs == FsKind.Fat16, l);

            Img e = Mbr(64 * MiB, 512);
            l = Parse(e);
            Expect("MBR initialised but empty: style Mbr, no partitions, one free span", l.Style == TableStyle.Mbr && l.Partitions.Count == 0 && l.Free.Count == 1 && l.Free[0].AlignedStart == MiB, l);
        }

        static void MbrCases()
        {
            Img m = Mbr(128 * MiB, 512, E(0x80, 0x07, 2048, 204800));
            PutFs(m, 2048L * 512, FsKind.Ntfs);
            DiskLayout l = Parse(m);
            PartEntry p = l.Partitions.Count == 1 ? l.Partitions[0] : null;
            Expect("MBR one partition: index 1, primary, active, basic data, NTFS, aligned",
                l.Style == TableStyle.Mbr && p != null && p.Index == 1 && p.IsPrimary && p.Active && p.Kind == PartKind.BasicData && p.Fs == FsKind.Ntfs && p.Aligned &&
                p.Start == MiB && p.Length == 100 * MiB && l.MbrSignature == 0xA1B2C3D4 && l.Issues.Count == 0, l);
            Expect("MBR one partition: free span 101..128 MiB", l.Free.Count == 1 && l.Free[0].AlignedStart == 101 * MiB && l.Free[0].AlignedLength == 27 * MiB, l);

            m = Mbr(128 * MiB, 512, E(0x80, 0x07, 2048, 20480), E(0, 0x0C, 22528, 20480), E(0, 0x83, 43008, 20480), E(0, 0x82, 63488, 20480));
            l = Parse(m);
            Expect("MBR 4 primaries: kinds and no issues", l.Partitions.Count == 4 && Same(Kinds(l), PartKind.BasicData, PartKind.BasicData, PartKind.LinuxData, PartKind.LinuxSwap) && l.Issues.Count == 0, l);

            m = MbrExtended();
            l = Parse(m);
            bool ok = l.Partitions.Count == 5 && l.Partitions[1].IsExtended && l.Partitions[1].Kind == PartKind.Extended && l.Partitions[1].Fs == FsKind.Unknown;
            for (int i = 2; i < 5 && ok; i++)
                ok = l.Partitions[i].IsLogical && l.Partitions[i].Index == i + 3 && !l.Partitions[i].IsPrimary && l.Partitions[i].Aligned;
            Expect("MBR extended + 3 logicals: numbered 5..7, inside the container", ok && l.Issues.Count == 0 && l.Partitions[3].Kind == PartKind.LinuxData && l.Partitions[4].Start == 90112L * 512, l);
            int inside = 0, outside = 0;
            foreach (FreeSpan f in l.Free) if (f.InsideExtended) { inside++; ok = f.AlignedStart == 55 * MiB && f.AlignedLength == 64 * MiB; } else outside++;
            Expect("MBR extended: free space inside the container (EBR room kept) and after it", inside == 1 && ok && outside == 1 && l.Free[l.Free.Count - 1].AlignedStart == 119 * MiB, l);

            m = MbrExtended();
            Ebr(m, 88064, 0x0B, 2048, 20480, 0, 22528);       // the last EBR links back to the first
            Stopwatch sw = Stopwatch.StartNew();
            l = Parse(m);
            Expect("EBR loop: an issue, no hang (" + sw.ElapsedMilliseconds + " ms)", l.Has("mbr.ebr-loop") && l.Partitions.Count == 5 && sw.ElapsedMilliseconds < 2000, l);

            m = Mbr(1024 * MiB, 512, E(0, 0x05, 2048, 2000000));
            for (int i = 0; i < 300; i++) Ebr(m, 2048 + i * 4096, 0x83, 1, 2000, (uint)((i + 1) * 4096), 4096);
            l = Parse(m);
            int logicals = 0;
            foreach (PartEntry q in l.Partitions) if (q.IsLogical) logicals++;
            Expect("EBR chain of 300: stops at the hard limit of " + PartLayout.MaxLogical, l.Has("mbr.too-many-logicals") && logicals == PartLayout.MaxLogical, null);

            m = MbrExtended();
            Ebr(m, 88064, 0x0B, 2048, 20480, 900000, 22528);      // link far beyond the container
            l = Parse(m);
            Expect("EBR link outside the extended partition: issue", l.Has("mbr.ebr-outside-extended") && l.Partitions.Count == 5, l);

            m = MbrExtended();
            m.Get(65536)[510] = 0;
            l = Parse(m);
            Expect("EBR without 55AA: chain ends with an issue", l.Has("mbr.ebr-bad-signature") && l.Partitions.Count == 3, l);

            m = Mbr(128 * MiB, 512, E(0, 0x05, 200000, 60000));
            Ebr(m, 200000, 0x07, 2048, 100000, 0, 0);
            l = Parse(m);
            Expect("logical larger than its container: outside-extended + beyond-disk", l.Has("mbr.logical-outside-extended") && l.Has("part.beyond-disk"), l);

            m = Mbr(128 * MiB, 512, E(0x80, 0x07, 2048, 20480), E(0x80, 0x07, 22528, 20480), E(0x23, 0x07, 43008, 0));
            l = Parse(m);
            Expect("MBR: two active, a bad boot flag, a zero-length entry", l.Has("mbr.multiple-active") && l.Has("mbr.bad-status") && l.Has("part.zero-length"), l);

            m = Mbr(128 * MiB, 512, E(0, 0x07, 0, 2048));
            l = Parse(m);
            Expect("MBR: partition at LBA 0 overlaps the table", l.Has("part.overlaps-table"), l);
        }

        static void CheckWindows(string what, Img m, int phys, ulong fu)
        {
            DiskLayout l = Parse(m, m.Size, m.S, phys);
            Expect(what + ": EFI, MSR, data, recovery; FAT32, raw, NTFS, NTFS",
                l.Style == TableStyle.Gpt && Same(Kinds(l), PartKind.Efi, PartKind.Msr, PartKind.BasicData, PartKind.Recovery) && Same(Fss(l), FsKind.Fat32, FsKind.Raw, FsKind.Ntfs, FsKind.Ntfs), l);
            Expect(what + ": both GPT copies valid, no issues, all aligned, no free span",
                l.GptPrimaryOk && l.GptBackupOk && !l.UsedBackupGpt && l.Issues.Count == 0 && AllAligned(l) && l.Free.Count == 0 && l.DiskGuid == DiskG &&
                l.FirstUsableLba == (long)fu && l.LastUsableLba == (long)LastUsable(m) && l.GptEntryCount == 128, l);
            Expect(what + ": names, GUIDs, attributes", l.Partitions.Count == 4 && l.Partitions[0].Name == "EFI system partition" && l.Partitions[2].PartGuid == G(3) &&
                l.Partitions[3].Attributes == 0x8000000000000001UL && l.Partitions[3].Index == 4, l);
        }

        static void GptWindows()
        {
            CheckWindows("GPT Windows 256 GiB 512n", Windows(256L * 1024 * MiB, 512), 512, 34);
            CheckWindows("GPT Windows 256 GiB 512e", Windows(256L * 1024 * MiB, 512), 4096, 34);
            CheckWindows("GPT Windows 256 GiB 4Kn", Windows(256L * 1024 * MiB, 4096), 4096, 6);

            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 4095, "oem", 1)); ps[0].Attr = 1;
            ps.Add(new GP(PartLayout.GuidLdmMeta, 4096, 6143, "", 2));
            ps.Add(new GP(PartLayout.GuidSpaces, 6144, 8191, "", 3));
            ps.Add(new GP(PartLayout.GuidLinuxLvm, 8192, 10239, "", 4));
            ps.Add(new GP(PartLayout.GuidBiosBoot, 10240, 12287, "", 5));
            ps.Add(new GP(new Guid("AAAAAAAA-0000-0000-0000-000000000001"), 12288, 14335, "", 6));
            DiskLayout l = Parse(Gpt(64 * MiB, 512, ps));
            Expect("GPT kinds: OEM attribute, LDM, Storage Spaces, LVM, BIOS boot, unknown",
                Same(Kinds(l), PartKind.Oem, PartKind.Dynamic, PartKind.StorageSpaces, PartKind.LinuxLvm, PartKind.BiosBoot, PartKind.Unknown) && l.Issues.Count == 0, l);
        }

        static void GptDamage()
        {
            long size = 8L * 1024 * MiB;
            Img m = Windows(size, 512);
            m.Poke(512 + 60, (byte)(m.Peek(512 + 60) ^ 0xFF));      // disk GUID byte in the primary header, CRC not updated
            DiskLayout l = Parse(m);
            Expect("GPT primary header CRC wrong: issue, partitions from the backup", l.Has("gpt.primary-header-crc") && l.Has("gpt.using-backup") && l.UsedBackupGpt &&
                l.Partitions.Count == 4 && l.DiskGuid == DiskG && !l.GptPrimaryOk && l.GptBackupOk && l.HasErrors, l);

            m = Windows(size, 512);
            m.Poke(1024 + 56, (byte)'X');                              // first entry's name in the primary array
            l = Parse(m);
            Expect("GPT primary entries CRC wrong: issue, original entries from the backup", l.Has("gpt.primary-entries-crc") && l.UsedBackupGpt &&
                l.Partitions.Count == 4 && l.Partitions[0].Name == "EFI system partition", l);

            m = Windows(size, 512);
            m.Sec.Remove(m.Sectors - 1);
            l = Parse(m);
            Expect("GPT backup header missing: issue, primary used", l.Has("gpt.backup-missing") && !l.UsedBackupGpt && l.GptPrimaryOk && !l.GptBackupOk && l.Partitions.Count == 4, l);

            m = Windows(size, 512);
            long lastEntries = (long)((ulong)m.Sectors - 1 - ESecs(512));
            m.Poke(lastEntries * 512 + 128 + 60, 0x77);                 // second backup entry, CRC not updated
            l = Parse(m);
            Expect("GPT backup entries CRC wrong: issue, primary used", l.Has("gpt.backup-entries-crc") && !l.UsedBackupGpt && l.Partitions.Count == 4, l);

            m = Windows(size, 512);
            WriteGpt(m, new byte[128 * 128], new Guid("99999999-2222-3333-4444-555555555555"), false, true);     // valid, but different
            l = Parse(m);
            Expect("GPT backup valid but different: mismatch", l.Has("gpt.backup-mismatch") && !l.UsedBackupGpt && l.Partitions.Count == 4, l);

            m = Windows(size, 512);
            m.Poke(512 + 60, 0); m.Sec.Remove(m.Sectors - 1);
            l = Parse(m);
            Expect("GPT both headers bad: no-valid-table, no partitions, no free space", l.Has("gpt.no-valid-table") && l.Partitions.Count == 0 && l.Free.Count == 0 && l.Style == TableStyle.Gpt, l);

            m = Windows(size, 512);
            l = Parse(m, size + 1024 * MiB, 512, 512);                  // the disk grew: backup is no longer at the end
            Expect("GPT on an enlarged disk: backup-not-at-end, backup found where the header says", l.Has("gpt.backup-not-at-end") && l.GptBackupOk && !l.Has("gpt.backup-missing") && l.Partitions.Count == 4, l);

            m = Windows(size, 512);
            Pmbr(m, 0x07);
            l = Parse(m);
            Expect("hybrid MBR: issue", l.HybridMbr && l.Has("gpt.hybrid-mbr") && l.Partitions.Count == 4, l);

            m = Windows(size, 512);
            m.Sec.Remove(0);
            l = Parse(m);
            Expect("GPT without protective MBR: still read, with an issue", l.Style == TableStyle.Gpt && l.Has("gpt.no-protective-mbr") && l.Partitions.Count == 4, l);

            // Header with an absurd entry array, CRC valid.
            m = new Img(size, 512);
            Pmbr(m, 0);
            m.Write(512, Header(512, 1, (ulong)m.Sectors - 1, 34, LastUsable(m), DiskG, ulong.MaxValue - 5, 128, 0));
            l = Parse(m);
            Expect("GPT entry array LBA 2^64-6: truncated, no exception", l.Has("gpt.primary-entries-truncated") && !l.Has("parse.internal"), l);
            m = new Img(size, 512);
            Pmbr(m, 0);
            m.Write(512, Header(512, 1, (ulong)m.Sectors - 1, 34, LastUsable(m), DiskG, 2, 0xFFFFFFFF, 0));
            l = Parse(m);
            Expect("GPT with 2^32-1 entries: too-many-entries", l.Has("gpt.too-many-entries") && !l.Has("parse.internal"), l);
            m = new Img(64 * MiB, 512);
            Pmbr(m, 0);
            m.Write(512, Header(512, 1, (ulong)m.Sectors - 1, 34, LastUsable(m), DiskG, (ulong)m.Sectors - 3, 128, 0));
            l = Parse(m);
            Expect("GPT entry array running past the end of the disk: truncated", l.Has("gpt.primary-entries-truncated"), l);

            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 4095, "", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 4096, 6143, "", 1));
            l = Parse(Gpt(64 * MiB, 512, ps));
            Expect("GPT duplicate partition GUIDs: issue", l.Has("gpt.duplicate-guid"), l);
        }

        static void Geometry()
        {
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 40959, "", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 30000, 60000, "", 2));
            DiskLayout l = Parse(Gpt(64 * MiB, 512, ps));
            Expect("GPT overlapping partitions: issue", l.Has("part.overlap") && l.Count("part.overlap") == 1, l);

            l = Parse(Mbr(64 * MiB, 512, E(0, 0x07, 2048, 40960), E(0, 0x07, 40000, 20000)));
            Expect("MBR overlapping partitions: issue", l.Has("part.overlap"), l);

            Img g = Gpt(64 * MiB, 512, new List<GP>());
            ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, LastUsable(g) + 5000, "", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 10, 100, "", 2));
            l = Parse(Gpt(64 * MiB, 512, ps));
            Expect("GPT partition beyond the disk end / inside the table area: issues", l.Has("part.beyond-disk") && l.Has("part.outside-usable") && !l.Partitions[0].InsideDisk, l);
            Expect("partition beyond the end: not probed, free space still sane", l.Partitions[0].Fs == FsKind.Unknown && l.Free.Count == 0, l);

            l = Parse(Mbr(64 * MiB, 512, E(0, 0x07, 2048, 200000)));
            Expect("MBR partition beyond the disk end: issue", l.Has("part.beyond-disk"), l);

            ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 0xFFFFFFFFFFFFFFF0UL, ulong.MaxValue, "", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 0, ulong.MaxValue, "", 2));
            ps.Add(new GP(PartLayout.GuidBasicData, 5000, 4000, "", 3));
            ps.Add(new GP(PartLayout.GuidBasicData, 0x0100000000000000UL, 0x0100000000000010UL, "", 4));
            l = Parse(Gpt(64 * MiB, 512, ps));
            bool none = true;
            foreach (PartEntry p in l.Partitions) if (p.Valid) none = false;
            Expect("LBA 0xFFFFFFFFFFFFFFF0 / full range / inverted / 2^56: issues, no valid numbers, no exception",
                l.Count("part.lba-overflow") == 3 && l.Has("part.inverted") && none && !l.Has("parse.internal") && l.Partitions.Count == 4 && l.Free.Count == 1, l);

            long tb3 = 3000L * 1000 * 1000 * 1000;
            l = Parse(Mbr(tb3, 512, E(0, 0x07, 2048, 0xFFFFF000)));
            Expect("MBR on a 3 TB 512-byte disk: disk-over-2tib, partition within 2^32", l.Has("mbr.disk-over-2tib") && !l.Has("mbr.part-beyond-2tib") && l.LastUsableLba == 0xFFFFFFFFL, l);
            l = Parse(Mbr(tb3, 512, E(0, 0x07, 0xFFFFF000, 0x10000)));
            Expect("MBR partition crossing 2^32 sectors: part-beyond-2tib", l.Has("mbr.part-beyond-2tib"), l);
            l = Parse(Mbr(tb3, 4096, E(0, 0x07, 256, 700000000)));
            Expect("MBR on a 3 TB 4Kn disk: within the 16 TiB limit, no issue", !l.Has("mbr.disk-over-2tib") && l.Issues.Count == 0, l);

            l = Parse(Mbr(64 * MiB, 512, E(0, 0x07, 63, 100000)));
            PartEntry q = l.Partitions[0];
            Expect("MBR at LBA 63 on 512n: physically aligned, not 1 MiB (info)", q.AlignedPhysical && !q.Aligned1MiB && !q.Aligned && l.Has("part.not-1mib-aligned") && !l.Has("part.misaligned"), l);
            l = Parse(Mbr(64 * MiB, 512, E(0, 0x07, 63, 100000)), 64 * MiB, 512, 4096);
            Expect("MBR at LBA 63 on 512e: misaligned (warning)", !l.Partitions[0].AlignedPhysical && l.Has("part.misaligned"), l);
        }

        static void Sizes()
        {
            long[] sizes = { 128L * 1000 * 1000, 2L * 1000 * 1000 * 1000 * 1000, 16L * 1000 * 1000 * 1000 * 1000, 16L * 1000 * 1000 * 1000 * 1000 };
            int[] secs = { 512, 512, 512, 4096 };
            string[] names = { "128 MB 512n", "2 TB 512n", "16 TB 512e", "16 TB 4Kn" };
            int[] phys = { 512, 512, 4096, 4096 };
            for (int i = 0; i < sizes.Length; i++)
            {
                int S = secs[i];
                ulong per = (ulong)(MiB / S);
                ulong half = (ulong)(sizes[i] / 2 / MiB) * per;
                List<GP> ps = new List<GP>();
                ps.Add(new GP(PartLayout.GuidBasicData, per, half - 1, "data", 1));
                Img m = Gpt(sizes[i], S, ps);
                int before = m.Sec.Count;
                DiskLayout l = Parse(m, sizes[i], S, phys[i]);
                long end = (long)(LastUsable(m) + 1) * S;
                end -= end % phys[i];
                bool ok = l.Style == TableStyle.Gpt && l.Issues.Count == 0 && l.GptPrimaryOk && l.GptBackupOk && l.Partitions.Count == 1 &&
                          l.Partitions[0].End == (long)half * S && l.Free.Count == 1 && l.Free[0].AlignedStart == (long)half * S && l.Free[0].AlignedLength == end - (long)half * S &&
                          l.SectorCount == sizes[i] / S && m.Sec.Count < before + 50;
                Expect("GPT " + names[i] + ": half used, free span to the end, sparse image", ok, l);

                Img mb = Mbr(sizes[i], S, E(0, 0x07, (uint)per, (uint)Math.Min(half - per, 0xFFFFFFF0UL)));
                l = Parse(mb, sizes[i], S, phys[i]);
                bool over = (sizes[i] / S) > (1L << 32);
                Expect("MBR " + names[i] + ": " + (over ? "over the MBR limit" : "within the MBR limit"), l.Has("mbr.disk-over-2tib") == over && l.Partitions.Count == 1, l);
            }
        }

        static void FileSystems()
        {
            FsKind[] all = { FsKind.Ntfs, FsKind.Fat12, FsKind.Fat16, FsKind.Fat32, FsKind.ExFat, FsKind.ReFS, FsKind.Ext2, FsKind.Ext3, FsKind.Ext4,
                             FsKind.Xfs, FsKind.Btrfs, FsKind.Swap, FsKind.BitLocker, FsKind.Luks, FsKind.Raw };
            foreach (int S in new int[] { 512, 4096 })
            {
                ulong per = (ulong)(MiB / S);
                List<GP> ps = new List<GP>();
                for (int i = 0; i < all.Length; i++) ps.Add(new GP(PartLayout.GuidBasicData, (ulong)(1 + 2 * i) * per, (ulong)(3 + 2 * i) * per - 1, all[i].ToString(), i + 1));
                Img m = Gpt(64 * MiB, S, ps);
                for (int i = 0; i < all.Length; i++) PutFs(m, (long)ps[i].First * S, all[i]);
                DiskLayout l = Parse(m);
                for (int i = 0; i < all.Length; i++)
                    Expect("FS detection (" + S + "-byte sectors): " + all[i], l.Partitions.Count == all.Length && l.Partitions[i].Fs == all[i], i == 0 ? l : null);
            }
            // A partition too small for the Btrfs superblock: no out-of-partition read decides its type.
            List<GP> small = new List<GP>();
            small.Add(new GP(PartLayout.GuidBasicData, 2048, 2048 + 63, "", 1));
            Img sm = Gpt(64 * MiB, 512, small);
            byte[] p = new byte[8]; Str(p, 0, "_BHRfS_M"); sm.Write(2048L * 512 + 65536 + 64, p);
            DiskLayout ls = Parse(sm);
            Expect("FS detection: a 32 KiB partition is not Btrfs because of bytes past its end", ls.Partitions[0].Fs == FsKind.Raw, ls);
        }

        static void FreeSpans()
        {
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 10 * 2048 - 1, "", 1));               // 1..10 MiB
            ps.Add(new GP(PartLayout.GuidBasicData, 20 * 2048, 30 * 2048 - 1, "", 2));          // 20..30 MiB
            ps.Add(new GP(PartLayout.GuidBasicData, 30 * 2048 + 1024, 40 * 2048 - 1, "", 3));   // 30.5..40 MiB (gap of 0.5 MiB is ignored)
            Img m = Gpt(64 * MiB, 512, ps);
            DiskLayout l = Parse(m);
            long end = (long)(LastUsable(m) + 1) * 512;
            Expect("free spans: 10..20 MiB and 40 MiB..end, small gaps ignored", l.Free.Count == 2 &&
                l.Free[0].Start == 10 * MiB && l.Free[0].Length == 10 * MiB && l.Free[0].AlignedStart == 10 * MiB && l.Free[0].AlignedLength == 10 * MiB &&
                l.Free[1].Start == 40 * MiB && l.Free[1].End == end && l.Free[1].AlignedStart == 40 * MiB && l.Free[1].AlignedLength == end - 40 * MiB, l);

            ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048 + 7, 4 * 2048, "", 1));                 // ends off a MiB boundary
            l = Parse(Gpt(64 * MiB, 512, ps));
            Expect("free span after a partition that ends mid-MiB starts on the next MiB", l.Free.Count == 1 && l.Free[0].Start == (4 * 2048 + 1) * 512L && l.Free[0].AlignedStart == 5 * MiB, l);
        }

        static void Fingerprints()
        {
            long size = 8L * 1024 * MiB;
            string a = Parse(Windows(size, 512)).Fingerprint, b = Parse(Windows(size, 512)).Fingerprint;
            Expect("fingerprint: identical input, identical fingerprint", a.Length == 64 && a == b);

            ulong per = 2048, tot = (ulong)(size / MiB);
            Func<int, string> variant = delegate(int which)
            {
                List<GP> ps = new List<GP>();
                ps.Add(new GP(PartLayout.GuidEfi, per, 101 * per - 1, "EFI system partition", 1));
                ps.Add(new GP(PartLayout.GuidMsr, 101 * per, 117 * per - 1, "Microsoft reserved partition", 2));
                ps.Add(new GP(PartLayout.GuidBasicData, 117 * per, (tot - 1 - 1024) * per - 1 - (which == 1 ? per : 0), which == 2 ? "Basic data partitioN" : "Basic data partition", 3));
                ps.Add(new GP(PartLayout.GuidRecovery, (tot - 1 - 1024) * per, (tot - 1) * per - 1, "", which == 3 ? 9 : 4));
                ps[3].Attr = 0x8000000000000001UL;
                Img m = Gpt(size, 512, ps);
                PutFs(m, (long)ps[0].First * 512, FsKind.Fat32);
                PutFs(m, (long)ps[2].First * 512, which == 4 ? FsKind.ExFat : FsKind.Ntfs);
                PutFs(m, (long)ps[3].First * 512, FsKind.Ntfs);
                return Parse(m).Fingerprint;
            };
            Expect("fingerprint: rebuilt identical layout is equal", variant(0) == a);
            Expect("fingerprint: one partition 1 MiB shorter changes it", variant(1) != a);
            Expect("fingerprint: one name changes it", variant(2) != a);
            Expect("fingerprint: one partition GUID changes it", variant(3) != a);
            Expect("fingerprint: a reformatted partition changes it", variant(4) != a);
            Expect("fingerprint: other sector size changes it", Parse(Windows(size, 512), size, 512, 4096).Fingerprint != a);
        }

        static void Odd()
        {
            Img m = Windows(8L * 1024 * MiB, 512);
            m.FailLba = 1;
            DiskLayout l = Parse(m);
            Expect("unreadable LBA 1: read.failed issue (an Error since T18), backup used, no exception", l.Has("read.failed") && l.UsedBackupGpt && l.Partitions.Count == 4 &&
                !l.Has("parse.internal") && l.ReadFailed && l.HasErrors && Severity(l, "read.failed") == IssueSeverity.Error, l);
            m = Windows(8L * 1024 * MiB, 512);
            m.FailLba = 0;
            l = Parse(m);
            Expect("unreadable LBA 0: style Unknown with an issue", l.Style == TableStyle.Unknown && l.Has("read.mbr"), l);

            l = PartLayout.Parse(delegate(long o, int c) { return null; }, 64 * MiB, 512, 512);
            Expect("reader that returns null: Unknown, no exception", l.Style == TableStyle.Unknown && !l.Has("parse.internal"));
            l = PartLayout.Parse(delegate(long o, int c) { return new byte[1]; }, 64 * MiB, 512, 512);
            Expect("reader that returns short arrays: Unknown, no exception", l.Style == TableStyle.Unknown && !l.Has("parse.internal"));
            l = PartLayout.Parse(null, 64 * MiB, 512, 512);
            Expect("no reader: issue", l.Has("read.no-reader"));
            l = Parse(new Img(64 * MiB, 512), 64 * MiB, 1000, 512);
            Expect("sector size 1000: issue", l.Has("disk.sector-size") && l.Style == TableStyle.Unknown);
            l = Parse(new Img(64 * MiB, 512), 64 * MiB, 512, 3000);
            Expect("physical sector 3000: replaced by the logical size", l.Has("disk.physical-sector") && l.PhysicalSector == 512);
            l = Parse(new Img(64 * MiB, 512), 0, 512, 512);
            Expect("disk size 0: issue", l.Has("disk.size"));
            l = Parse(new Img(64 * MiB, 512), 100, 512, 512);
            Expect("disk smaller than a sector: issue", l.Has("disk.too-small"));
            l = Parse(new Img(64 * MiB, 512), long.MaxValue, 512, 512);
            Expect("disk size long.MaxValue: no exception", !l.Has("parse.internal") && l.Style == TableStyle.Raw, l);
        }

        static IssueSeverity Severity(DiskLayout l, string code)
        {
            foreach (LayoutIssue i in l.Issues) if (i.Code == code) return i.Severity;
            return (IssueSeverity)(-1);
        }

        /// <summary>T18: whole-disk file systems and containers, unknown data on a disk without a table, read failures, unknown
        /// partition contents, BitLocker To Go.</summary>
        static void T18()
        {
            foreach (FsKind k in new FsKind[] { FsKind.Ext4, FsKind.Ext2, FsKind.Luks, FsKind.Xfs, FsKind.Btrfs, FsKind.Swap, FsKind.BitLocker, FsKind.Ntfs })
            {
                Img m = new Img(64 * MiB, 512);
                PutFs(m, 0, k);
                DiskLayout l = Parse(m);
                Expect("T18 whole-disk " + k + ": Raw, WholeDiskFs " + k + ", superfloppy note, no free space", l.Style == TableStyle.Raw && l.WholeDiskFs == k &&
                    l.Has("disk.superfloppy") && l.Free.Count == 0 && !l.HasUnknownData, l);
            }

            Img u = new Img(64 * MiB, 512);
            u.Poke(4096 + 17, 0x5A);
            DiskLayout ul = Parse(u);
            Expect("T18 unknown data in the first MiB: Raw, HasUnknownData, disk.unknown-data warning", ul.Style == TableStyle.Raw && ul.HasUnknownData &&
                ul.WholeDiskFs == FsKind.Unknown && Severity(ul, "disk.unknown-data") == IssueSeverity.Warning && !ul.HasErrors, ul);
            Img e = new Img(64 * MiB, 512);
            e.Poke(e.Size - 100, 0x01);
            DiskLayout el = Parse(e);
            Expect("T18 unknown data in the last MiB: HasUnknownData", el.Style == TableStyle.Raw && el.HasUnknownData && el.Has("disk.unknown-data"), el);
            Img mid = new Img(64 * MiB, 512);
            mid.Poke(32 * MiB, 0x01);
            DiskLayout ml = Parse(mid);
            Expect("T18 a byte in the middle only (not looked at): still an empty RAW disk", ml.Style == TableStyle.Raw && !ml.HasUnknownData && ml.Issues.Count == 0, ml);
            Expect("T18 unknown data changes the fingerprint", ul.Fingerprint != Parse(new Img(64 * MiB, 512)).Fingerprint);

            Img f = new Img(64 * MiB, 512);
            f.FailLba = f.Sectors - 3;
            DiskLayout fl = Parse(f);
            Expect("T18 read failure while checking a RAW disk: read.failed is an Error, ReadFailed set", fl.ReadFailed && Severity(fl, "read.failed") == IssueSeverity.Error && fl.HasErrors, fl);

            // Partition contents: zeros = Raw (blank), anything else unrecognised = UnknownData.
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 4095, "blank", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 4096, 6143, "junk", 2));
            ps.Add(new GP(PartLayout.GuidBasicData, 6144, 8191, "junk at 64K", 3));
            ps.Add(new GP(PartLayout.GuidBasicData, 8192, 10239, "bitlocker to go", 4));
            Img g = Gpt(64 * MiB, 512, ps);
            g.Poke(4096L * 512 + 300, 0x77);
            g.Poke(6144L * 512 + 65536 + 3, 0x01);
            PutFs(g, 8192L * 512, FsKind.Fat32);
            byte[] guid = PartLayout.GuidBitLocker.ToByteArray();
            g.Write(8192L * 512 + 160, guid);
            DiskLayout gl = Parse(g);
            Expect("T18 partition contents: blank -> Raw, written but unknown -> UnknownData (also data at 64 KiB)",
                gl.Partitions.Count == 4 && gl.Partitions[0].Fs == FsKind.Raw && gl.Partitions[1].Fs == FsKind.UnknownData && gl.Partitions[2].Fs == FsKind.UnknownData, gl);
            Expect("T18 BitLocker To Go: FAT boot sector with the BitLocker identifier GUID -> BitLocker", gl.Partitions[3].Fs == FsKind.BitLocker, gl);
            byte[] fat = new byte[512];
            Img plain = new Img(64 * MiB, 512); PutFs(plain, 0, FsKind.Fat32);
            Buffer.BlockCopy(plain.ReadAt(0, 512), 0, fat, 0, 512);
            Expect("T18 plain FAT32 boot sector is not BitLocker", PartLayout.BootSectorFs(fat) == FsKind.Fat32 && !PartLayout.HasBitLockerGuid(fat));
        }

        // ------------------------------------------------ fuzz

        static void FixGptCrc(Img m, long hdrLba)
        {
            int S = m.S;
            byte[] h = m.ReadAt(hdrLba * S, S);
            uint hs = PartLayout.U32(h, 12);
            if (hs < 92 || hs > S) hs = 92;
            ulong ent = PartLayout.U64(h, 72);
            uint cnt = PartLayout.U32(h, 80), es = PartLayout.U32(h, 84);
            ulong arr = (ulong)cnt * es;
            if (arr > 0 && arr <= 1024 * 1024 && ent < (ulong)m.Sectors && ent < (1UL << 40))
            {
                int len = (int)arr, n = (len + S - 1) / S * S;
                if ((long)ent * S + n <= m.Size)
                {
                    byte[] e = m.ReadAt((long)ent * S, n);
                    W32(h, 88, GptCrc.Compute(e, 0, len));
                }
            }
            W32(h, 16, 0);
            W32(h, 16, GptCrc.Compute(h, 0, (int)hs));
            m.Write(hdrLba * S, h);
        }

        static void Fuzz()
        {
            Random r = new Random(20261211);
            List<Img> bases = new List<Img>();
            bases.Add(MbrExtended());
            bases.Add(Windows(4L * 1024 * MiB, 512));
            bases.Add(Windows(4L * 1024 * MiB, 4096));
            bases.Add(Mbr(64 * MiB, 512, E(0x80, 0x07, 2048, 20480), E(0, 0x0C, 22528, 20480), E(0, 0x83, 43008, 20480), E(0, 0x0F, 63488, 40000)));
            Img sf = new Img(64 * MiB, 512); PutFs(sf, 0, FsKind.Fat32); bases.Add(sf);
            bases.Add(new Img(64 * MiB, 512));

            int iterations = 2000, exceptions = 0, internalErrors = 0, broken = 0;
            long worst = 0;
            string firstBad = null;
            Stopwatch all = Stopwatch.StartNew();
            for (int it = 0; it < iterations; it++)
            {
                Img b = bases[it % bases.Count].Clone();
                bool gpt = (it % bases.Count) == 1 || (it % bases.Count) == 2;
                int mode = r.Next(6);
                List<long> keys = new List<long>(b.Sec.Keys);
                int muts = 1 + r.Next(24);
                for (int k = 0; k < muts; k++)
                {
                    long lba;
                    int pick = r.Next(10);
                    if (pick < 6 && keys.Count > 0) lba = keys[r.Next(keys.Count)];
                    else if (pick < 8) lba = r.Next(4);
                    else lba = b.Sectors - 1 - r.Next(4);
                    if (lba < 0) lba = 0;
                    byte[] s = b.Get(lba);
                    int what = r.Next(4);
                    int off = r.Next(b.S);
                    if (what == 0) s[off] = (byte)r.Next(256);
                    else if (what == 1 && off + 8 <= b.S) { ulong v = ((ulong)(uint)r.Next() << 33) ^ (ulong)(uint)r.Next() ^ (r.Next(4) == 0 ? ulong.MaxValue : 0); W64(s, off, v); }
                    else if (what == 2)
                    {
                        // Entry fields: MBR start/count, GPT first/last LBA of a random entry.
                        int e = r.Next(4);
                        W32(s, 446 + 16 * e + 8 + 4 * r.Next(2), (uint)r.Next() * (uint)(1 + r.Next(3)));
                        s[446 + 16 * e + 4] = (byte)(new int[] { 0x05, 0x0F, 0x07, 0xEE, 0, 0x83 })[r.Next(6)];
                    }
                    else { byte[] rnd = new byte[b.S]; r.NextBytes(rnd); if (r.Next(2) == 0) { rnd[510] = 0x55; rnd[511] = 0xAA; } Buffer.BlockCopy(rnd, 0, s, 0, b.S); }
                }
                if (mode == 5)
                {
                    byte[] s1 = b.Get(1); Str(s1, 0, "EFI PART");
                    if (r.Next(2) == 0) W32(s1, 80, (uint)r.Next(0, 300));
                }
                if (gpt || mode == 5)
                {
                    if (mode >= 2) FixGptCrc(b, 1);               // CRCs right: the parser must survive the structure itself
                    if (mode >= 3) FixGptCrc(b, b.Sectors - 1);
                }
                long size = b.Size;
                int ls = b.S, ps = b.S;
                int sz = r.Next(12);
                if (sz == 0) size = b.Size / 2;
                else if (sz == 1) size = b.Size + b.S * (long)r.Next(1, 5000);
                else if (sz == 2) size = long.MaxValue - r.Next(1000);
                else if (sz == 3) size = r.Next(1, 4096);
                else if (sz == 4) { ls = 512; ps = 4096; }
                else if (sz == 5) { ls = (ls == 512) ? 4096 : 512; ps = ls; }
                Stopwatch one = Stopwatch.StartNew();
                DiskLayout l = null;
                try { l = Parse(b, size, ls, ps); }
                catch (Exception) { exceptions++; }
                long ms = one.ElapsedMilliseconds;
                if (ms > worst) worst = ms;
                if (l == null) continue;
                if (l.Has("parse.internal")) { internalErrors++; if (firstBad == null) firstBad = "iteration " + it + ": " + l.Summary(); }
                string why = Invariants(l, size, ls);
                if (why != null) { broken++; if (firstBad == null) firstBad = "iteration " + it + ": " + why + "\n" + l.Summary(); }
            }
            Expect("fuzz " + iterations + " images (seed fixed): Parse never threw", exceptions == 0);
            Expect("fuzz: no internal error caught by the last-resort handler", internalErrors == 0);
            Expect("fuzz: invariants hold (bounds, aligned free spans, fingerprint)", broken == 0);
            Expect("fuzz: slowest parse " + worst + " ms (< 2000), all " + all.ElapsedMilliseconds + " ms", worst < 2000);
            if (firstBad != null) log(firstBad);
            Expect("fuzz: every read was whole sectors", unalignedReads == 0);
        }

        static string Invariants(DiskLayout l, long size, int S)
        {
            if (l.Fingerprint == null || l.Fingerprint.Length != 64) return "fingerprint";
            if (l.Style == TableStyle.Unknown && l.Issues.Count == 0) return "unknown style without an issue";
            long diskBytes = size / S * S;
            foreach (PartEntry p in l.Partitions)
            {
                if (p.Valid && (p.Start < 0 || p.Length <= 0 || p.Start > long.MaxValue - p.Length)) return "partition numbers";
                if (p.InsideDisk && p.End > diskBytes) return "inside-disk partition past the end";
                if (!p.Valid && p.Fs != FsKind.Unknown) return "invalid partition probed";
            }
            long prev = -1;
            foreach (FreeSpan f in l.Free)
            {
                if (f.Start < 0 || f.Length <= 0 || f.End > diskBytes) return "free span outside the disk";
                if (f.AlignedStart % MiB != 0 || f.AlignedLength < MiB || f.AlignedStart < f.Start || f.AlignedStart + f.AlignedLength > f.End) return "free span alignment";
                if (f.AlignedStart == 0) return "free span at sector 0";
                if (!f.InsideExtended)
                {
                    if (f.Start < prev) return "free spans overlap";
                    prev = f.End;
                    foreach (PartEntry p in l.Partitions)
                        if (p.Valid && !p.IsLogical && p.Start < f.AlignedStart + f.AlignedLength && f.AlignedStart < p.End) return "free span over a partition";
                }
            }
            return null;
        }
    }
}
#endif
