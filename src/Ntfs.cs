using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>T-S01: reads len bytes at a byte offset of a volume (relative to its first sector) into buf[0..len). Throws when it cannot.</summary>
    internal delegate void VolRead(long offset, byte[] buf, int len);

    /// <summary>T-S01: why an NTFS volume cannot be shrunk. Code is stable (a key of "shrink.why.*"); the message is English, for the log.</summary>
    internal sealed class NtfsRefusal : Exception
    {
        public readonly string Code;
        public NtfsRefusal(string code, string message) : base(message) { Code = code; }
    }

    /// <summary>A change to write to a volume: bytes at an offset relative to the volume's first sector.</summary>
    internal sealed class VolPatch
    {
        public long Offset;
        public byte[] Data;
        public VolPatch(long offset, byte[] data) { Offset = offset; Data = data; }
    }

    /// <summary>One run of a non-resident attribute: Len clusters from Vcn at Lcn (-1: a hole).</summary>
    internal struct NtfsRun
    {
        public long Vcn, Lcn, Len;
        public NtfsRun(long vcn, long lcn, long len) { Vcn = vcn; Lcn = lcn; Len = len; }
    }

    /// <summary>
    /// T-S01: an NTFS volume read through its own metadata (boot sector, $MFT, $Volume, $LogFile, $Bitmap, $BadClus, the root
    /// directory), and the no-relocation shrink that ntfsresize (ntfs-3g 2022.10.3, ntfsprogs/ntfsresize.c) does when every used
    /// cluster already lies below the new end. Anything unexpected is a refusal (NtfsRefusal), never a guess.
    /// </summary>
    internal sealed class NtfsVolume
    {
        public const int AttrStdInfo = 0x10, AttrList = 0x20, AttrFileName = 0x30, AttrVolInfo = 0x70, AttrData = 0x80,
            AttrIndexRoot = 0x90, AttrIndexAlloc = 0xA0, AttrBitmap = 0xB0;
        const int MaxRuns = 1 << 20;

        readonly VolRead read;
        public int Bps, Spc, ClusterSize, RecSize;
        public long NumSectors, Clusters, MftLcn, MirrLcn;
        public byte[] Boot;
        List<NtfsRun> mft;
        public long MftDataSize;

        // Results of Analyze.
        public long LastUsed = -1, Used;
        public int Major, Minor;

        NtfsVolume(VolRead read) { this.read = read; }

        static NtfsRefusal No(string code, string msg) { return new NtfsRefusal(code, msg); }

        byte[] Read(long off, int len)
        {
            byte[] b = new byte[len];
            read(off, b, len);
            return b;
        }

        /// <summary>
        /// Opens the volume: checks the boot sector against the partition it is in (partLength bytes, sector size of the disk:
        /// 0 = any) and reads the runlist of $MFT. Throws NtfsRefusal.
        /// </summary>
        public static NtfsVolume Open(VolRead read, long partLength, int diskSector)
        {
            NtfsVolume v = new NtfsVolume(read);
            byte[] b = v.Read(0, 512);
            if (Encoding.ASCII.GetString(b, 3, 8) != "NTFS    " || b[510] != 0x55 || b[511] != 0xAA) throw No("notntfs", "no NTFS boot sector");
            v.Bps = BitConverter.ToUInt16(b, 11);
            if (v.Bps != 512 && v.Bps != 1024 && v.Bps != 2048 && v.Bps != 4096) throw No("meta", "bytes per sector " + v.Bps);
            if (diskSector > 0 && v.Bps != diskSector) throw No("meta", "bytes per sector " + v.Bps + " on a disk with " + diskSector);
            if (v.Bps > 512) b = v.Read(0, v.Bps);
            v.Boot = b;
            int spc = b[13];
            if (spc == 0) throw No("meta", "sectors per cluster 0");
            if (spc > 128) { if (spc < 244) throw No("meta", "sectors per cluster " + spc); spc = 1 << (256 - spc); }
            if ((spc & (spc - 1)) != 0) throw No("meta", "sectors per cluster " + spc);
            v.Spc = spc;
            v.ClusterSize = v.Bps * spc;
            if (v.ClusterSize > (2 << 20)) throw No("meta", "cluster size " + v.ClusterSize);
            v.NumSectors = BitConverter.ToInt64(b, 0x28);
            if (v.NumSectors <= 0 || (v.NumSectors + 1) * v.Bps > partLength) throw No("meta", "volume size " + v.NumSectors + " sectors in a partition of " + partLength + " bytes");
            v.Clusters = v.NumSectors / spc;
            v.MftLcn = BitConverter.ToInt64(b, 0x30);
            v.MirrLcn = BitConverter.ToInt64(b, 0x38);
            if (v.MftLcn <= 0 || v.MftLcn >= v.Clusters || v.MirrLcn <= 0 || v.MirrLcn >= v.Clusters) throw No("meta", "MFT at " + v.MftLcn + ", mirror at " + v.MirrLcn);
            v.RecSize = SizeOf((sbyte)b[0x40], v.ClusterSize);
            if (v.RecSize < 1024 || v.RecSize > 4096 || (v.RecSize & (v.RecSize - 1)) != 0) throw No("meta", "MFT record size " + v.RecSize);
            v.ReadMft();
            return v;
        }

        static int SizeOf(sbyte c, int cluster)
        {
            if (c > 0) return c * cluster;
            if (c < -31 || c == 0) return -1;
            return 1 << -c;
        }

        // ---- MFT records ----

        /// <summary>Undoes the update sequence of a multi-sector record in place. False when it does not check out.</summary>
        internal static bool Unfix(byte[] b, int size)
        {
            int ofs = BitConverter.ToUInt16(b, 4), cnt = BitConverter.ToUInt16(b, 6);
            if (cnt != size / 512 + 1 || ofs < 8 || ofs + cnt * 2 > size || (ofs & 1) != 0) return false;
            byte u0 = b[ofs], u1 = b[ofs + 1];
            for (int i = 1; i < cnt; i++)
            {
                int p = i * 512 - 2;
                if (b[p] != u0 || b[p + 1] != u1) return false;
            }
            for (int i = 1; i < cnt; i++)
            {
                int p = i * 512 - 2;
                b[p] = b[ofs + i * 2]; b[p + 1] = b[ofs + i * 2 + 1];
            }
            return true;
        }

        /// <summary>Applies a new update sequence to a record before it is written (the number goes up by one, as ntfs-3g does).</summary>
        internal static void Fix(byte[] b, int size)
        {
            int ofs = BitConverter.ToUInt16(b, 4), cnt = BitConverter.ToUInt16(b, 6);
            ushort usn = BitConverter.ToUInt16(b, ofs);
            usn++;
            if (usn == 0 || usn == 0xFFFF) usn = 1;
            b[ofs] = (byte)usn; b[ofs + 1] = (byte)(usn >> 8);
            for (int i = 1; i < cnt; i++)
            {
                int p = i * 512 - 2;
                b[ofs + i * 2] = b[p]; b[ofs + i * 2 + 1] = b[p + 1];
                b[p] = (byte)usn; b[p + 1] = (byte)(usn >> 8);
            }
        }

        void ReadMft()
        {
            byte[] r0 = Read(MftLcn * ClusterSize, RecSize);
            CheckRecord(r0, 0);
            int list = Find(r0, AttrList, null);
            int a = Find(r0, AttrData, "");
            if (a < 0) throw No("meta", "$MFT has no $DATA");
            if (r0[a + 8] == 0 || Flags(r0, a) != 0) throw No("meta", "$MFT $DATA is resident, compressed or sparse");
            if (BitConverter.ToInt64(r0, a + 16) != 0) throw No("meta", "$MFT $DATA does not start at VCN 0");
            MftDataSize = BitConverter.ToInt64(r0, a + 48);
            mft = Runs(r0, a);
            if (list >= 0)
            {
                // A fragmented MFT: the rest of the runlist of its $DATA is in extension records named by the attribute list.
                byte[] al = AttrValue(r0, list, null);
                List<long[]> ext = new List<long[]>();          // { lowest vcn, record }
                for (int p = 0; p + 26 <= al.Length; )
                {
                    int type = BitConverter.ToInt32(al, p), len = BitConverter.ToUInt16(al, p + 4), nlen = al[p + 6];
                    if (len < 26 || p + len > al.Length) throw No("meta", "bad $MFT attribute list");
                    long vcn = BitConverter.ToInt64(al, p + 8), rec = BitConverter.ToInt64(al, p + 16) & 0xFFFFFFFFFFFFL;
                    if (type == AttrData && nlen == 0 && vcn > 0 && rec != 0) ext.Add(new long[] { vcn, rec });
                    p += len;
                }
                ext.Sort(delegate(long[] x, long[] y) { return x[0].CompareTo(y[0]); });
                foreach (long[] e in ext)
                {
                    long have = mft.Count == 0 ? 0 : mft[mft.Count - 1].Vcn + mft[mft.Count - 1].Len;
                    if (e[0] != have) throw No("meta", "$MFT runlist has a gap at VCN " + have);
                    byte[] r = Record(e[1]);
                    int x = Find(r, AttrData, "");
                    if (x < 0 || r[x + 8] == 0 || BitConverter.ToInt64(r, x + 16) != e[0]) throw No("meta", "$MFT extension record " + e[1] + " is not as expected");
                    mft.AddRange(Runs(r, x));
                }
            }
            foreach (NtfsRun run in mft)
                if (run.Lcn < 0 || run.Lcn + run.Len > Clusters) throw No("meta", "$MFT runlist outside the volume");
            long covered = mft.Count == 0 ? 0 : mft[mft.Count - 1].Vcn + mft[mft.Count - 1].Len;
            if (covered * ClusterSize < Math.Min(MftDataSize, 16L * RecSize)) throw No("meta", "$MFT runlist too short");
        }

        void CheckRecord(byte[] r, long n)
        {
            if (Encoding.ASCII.GetString(r, 0, 4) != "FILE") throw No("meta", "MFT record " + n + " has no FILE signature");
            if (!Unfix(r, RecSize)) throw No("meta", "MFT record " + n + " fails its update sequence check");
            if ((BitConverter.ToUInt16(r, 22) & 1) == 0) throw No("meta", "MFT record " + n + " is not in use");
            int first = BitConverter.ToUInt16(r, 20);
            uint used = BitConverter.ToUInt32(r, 24), alloc = BitConverter.ToUInt32(r, 28);
            if (alloc != RecSize || used > alloc || first < 24 || first >= used) throw No("meta", "MFT record " + n + " has a bad header");
        }

        /// <summary>The byte offset in the volume of MFT record n.</summary>
        long RecordOffset(long n)
        {
            long off = n * RecSize;
            if (off + RecSize > MftDataSize) throw No("meta", "MFT record " + n + " beyond the end of $MFT");
            return MapOne(mft, off, RecSize, "$MFT");
        }

        /// <summary>Maps a byte range of a non-resident attribute that lies in one run to its volume offset.</summary>
        long MapOne(List<NtfsRun> runs, long off, int len, string what)
        {
            long vcn = off / ClusterSize, last = (off + len - 1) / ClusterSize;
            foreach (NtfsRun r in runs)
                if (vcn >= r.Vcn && vcn < r.Vcn + r.Len)
                {
                    if (last >= r.Vcn + r.Len || r.Lcn < 0) throw No("meta", what + ": a record spans runs or lies in a hole");
                    return (r.Lcn + vcn - r.Vcn) * ClusterSize + off % ClusterSize;
                }
            throw No("meta", what + ": offset " + off + " is not mapped");
        }

        /// <summary>Reads and checks MFT record n (update sequence undone).</summary>
        public byte[] Record(long n)
        {
            byte[] r = Read(RecordOffset(n), RecSize);
            CheckRecord(r, n);
            return r;
        }

        /// <summary>Record n ready to be written back: the update sequence applied, with its volume offset.</summary>
        VolPatch RecordPatch(long n, byte[] rec)
        {
            byte[] b = (byte[])rec.Clone();
            Fix(b, RecSize);
            return new VolPatch(RecordOffset(n), b);
        }

        // ---- attributes ----

        static int Flags(byte[] r, int a) { return BitConverter.ToUInt16(r, a + 12); }

        static string Name(byte[] r, int a)
        {
            int n = r[a + 9], o = BitConverter.ToUInt16(r, a + 10);
            if (n == 0) return "";
            if (o + n * 2 > BitConverter.ToInt32(r, a + 4)) throw No("meta", "attribute name outside the attribute");
            return Encoding.Unicode.GetString(r, a + o, n * 2);
        }

        /// <summary>Offsets of the attributes of a record (checked to lie inside it).</summary>
        static List<int> Attrs(byte[] r)
        {
            List<int> l = new List<int>();
            int off = BitConverter.ToUInt16(r, 20);
            uint used = BitConverter.ToUInt32(r, 24);
            while (off + 8 <= used)
            {
                uint type = BitConverter.ToUInt32(r, off);
                if (type == 0xFFFFFFFF) return l;
                int len = BitConverter.ToInt32(r, off + 4);
                if (len < 24 || (len & 7) != 0 || off + len > used) throw No("meta", "attribute at " + off + " has a bad length");
                l.Add(off);
                off += len;
                if (l.Count > 512) break;
            }
            throw No("meta", "record without an attribute end marker");
        }

        /// <summary>The first attribute of this type and name (null: any name; "": unnamed), or -1.</summary>
        static int Find(byte[] r, int type, string name)
        {
            foreach (int a in Attrs(r))
                if (BitConverter.ToInt32(r, a) == type && (name == null || Name(r, a) == name)) return a;
            return -1;
        }

        /// <summary>The value of an attribute: resident as is, non-resident read through its runlist (holes are zeros); max bytes.</summary>
        byte[] AttrValue(byte[] r, int a, string what)
        {
            if (r[a + 8] == 0)
            {
                int len = BitConverter.ToInt32(r, a + 16), off = BitConverter.ToUInt16(r, a + 20);
                if (len < 0 || off + len > BitConverter.ToInt32(r, a + 4)) throw No("meta", "resident value outside its attribute");
                byte[] v = new byte[len];
                Buffer.BlockCopy(r, a + off, v, 0, len);
                return v;
            }
            if (Flags(r, a) != 0) throw No("meta", (what ?? "attribute") + " is compressed, encrypted or sparse");
            long size = BitConverter.ToInt64(r, a + 48);
            if (size < 0 || size > (64 << 20)) throw No("meta", (what ?? "attribute") + " is too big to read (" + size + " bytes)");
            return ReadStream(Runs(r, a), 0, (int)size);
        }

        /// <summary>Decodes the mapping pairs of a non-resident attribute.</summary>
        internal static List<NtfsRun> Runs(byte[] r, int a)
        {
            if (r[a + 8] == 0) throw No("meta", "attribute is resident");
            int alen = BitConverter.ToInt32(r, a + 4), mp = BitConverter.ToUInt16(r, a + 32);
            if (mp < 64 || mp >= alen) throw No("meta", "mapping pairs outside the attribute");
            return DecodeRuns(r, a + mp, a + alen, BitConverter.ToInt64(r, a + 16));
        }

        internal static List<NtfsRun> DecodeRuns(byte[] b, int pos, int end, long vcn)
        {
            List<NtfsRun> runs = new List<NtfsRun>();
            long lcn = 0;
            while (true)
            {
                if (pos >= end) throw No("meta", "mapping pairs without an end");
                byte h = b[pos++];
                if (h == 0) break;
                int ln = h & 0xF, lo = h >> 4;
                if (ln == 0 || ln > 8 || lo > 8 || pos + ln + lo > end) throw No("meta", "bad mapping pair");
                long len = Signed(b, pos, ln);
                pos += ln;
                if (len <= 0) throw No("meta", "mapping pair with length " + len);
                long at = -1;
                if (lo > 0)
                {
                    lcn += Signed(b, pos, lo);
                    pos += lo;
                    if (lcn < 0) throw No("meta", "mapping pair before the volume");
                    at = lcn;
                }
                runs.Add(new NtfsRun(vcn, at, len));
                vcn += len;
                if (runs.Count > MaxRuns) throw No("meta", "too many runs");
            }
            return runs;
        }

        static long Signed(byte[] b, int pos, int n)
        {
            long v = 0;
            for (int i = n - 1; i >= 0; i--) v = (v << 8) | b[pos + i];
            if (n < 8 && (b[pos + n - 1] & 0x80) != 0) v -= 1L << (n * 8);
            return v;
        }

        static int SignedBytes(long v)
        {
            for (int n = 1; n < 8; n++)
            {
                long lo = -(1L << (n * 8 - 1)), hi = (1L << (n * 8 - 1)) - 1;
                if (v >= lo && v <= hi) return n;
            }
            return 8;
        }

        /// <summary>Encodes runs that start at VCN 0 (holes: Lcn below 0) as mapping pairs, with the closing zero.</summary>
        internal static byte[] EncodeRuns(List<NtfsRun> runs)
        {
            List<byte> o = new List<byte>();
            long prev = 0;
            foreach (NtfsRun r in runs)
            {
                int ln = SignedBytes(r.Len);
                int lo = r.Lcn < 0 ? 0 : SignedBytes(r.Lcn - prev);
                o.Add((byte)(ln | (lo << 4)));
                for (int i = 0; i < ln; i++) o.Add((byte)(r.Len >> (8 * i)));
                if (lo > 0)
                {
                    long d = r.Lcn - prev;
                    for (int i = 0; i < lo; i++) o.Add((byte)(d >> (8 * i)));
                    prev = r.Lcn;
                }
            }
            o.Add(0);
            return o.ToArray();
        }

        /// <summary>Reads len bytes from offset off of an attribute stream (holes are zeros, as is anything past the runs).</summary>
        byte[] ReadStream(List<NtfsRun> runs, long off, int len)
        {
            byte[] res = new byte[len];
            long cs = ClusterSize;
            foreach (NtfsRun r in runs)
            {
                long a = Math.Max(off, r.Vcn * cs), e = Math.Min(off + len, (r.Vcn + r.Len) * cs);
                if (e <= a || r.Lcn < 0) continue;
                if (r.Lcn + r.Len > Clusters) throw No("meta", "a run lies outside the volume");
                byte[] piece = Read(r.Lcn * cs + (a - r.Vcn * cs), (int)(e - a));
                Buffer.BlockCopy(piece, 0, res, (int)(a - off), piece.Length);
            }
            return res;
        }

        /// <summary>Splits a write to an attribute stream into volume patches.</summary>
        void StreamPatches(List<NtfsRun> runs, long off, byte[] data, List<VolPatch> into)
        {
            long cs = ClusterSize, end = off + data.Length;
            foreach (NtfsRun r in runs)
            {
                long a = Math.Max(off, r.Vcn * cs), e = Math.Min(end, (r.Vcn + r.Len) * cs);
                if (e <= a) continue;
                if (r.Lcn < 0) throw No("meta", "a write into a hole");
                byte[] piece = new byte[e - a];
                Buffer.BlockCopy(data, (int)(a - off), piece, 0, piece.Length);
                into.Add(new VolPatch(r.Lcn * cs + (a - r.Vcn * cs), piece));
            }
        }

        // ---- analysis ----

        /// <summary>
        /// Everything that has to hold before the volume may be shrunk without moving data, as ntfsresize checks it, and the
        /// highest used cluster (from $Bitmap). Throws NtfsRefusal.
        /// </summary>
        public void Analyze()
        {
            // $Volume: version 3.x and not dirty (ntfsresize mount_volume refuses a volume that is scheduled for a check).
            byte[] vol = Record(3);
            if (Find(vol, AttrList, null) >= 0) throw No("meta", "$Volume has an attribute list");
            int vi = Find(vol, AttrVolInfo, null);
            if (vi < 0 || vol[vi + 8] != 0) throw No("meta", "$Volume has no resident $VOLUME_INFORMATION");
            byte[] info = AttrValue(vol, vi, "$VOLUME_INFORMATION");
            if (info.Length < 12) throw No("meta", "$VOLUME_INFORMATION too short");
            Major = info[8]; Minor = info[9];
            if (Major != 3) throw No("version", "NTFS version " + Major + "." + Minor);
            if ((BitConverter.ToUInt16(info, 10) & 0x0001) != 0) throw No("dirty", "the volume is marked dirty");

            CheckLog();
            CheckBadClus();
            ScanBitmap();
            CheckHiberfile();

            // The system files that must stay where they are lie in clusters marked used; this is checked directly as well.
            if (MftLcn > LastUsed || MirrLcn > LastUsed) throw No("bitmap", "$MFT or $MFTMirr in a cluster marked free");
        }

        /// <summary>$LogFile: the journal must say the volume was closed cleanly (ntfs-3g ntfs_is_logfile_clean); an emptied one is clean.</summary>
        void CheckLog()
        {
            byte[] rec = Record(2);
            if (Find(rec, AttrList, null) >= 0) throw No("meta", "$LogFile has an attribute list");
            int a = Find(rec, AttrData, "");
            if (a < 0 || rec[a + 8] == 0 || Flags(rec, a) != 0) throw No("meta", "$LogFile $DATA is not a plain non-resident stream");
            List<NtfsRun> runs = Runs(rec, a);
            long size = BitConverter.ToInt64(rec, a + 48);
            if (size < 8192) throw No("log", "$LogFile is too small");
            byte[] first = ReadStream(runs, 0, 4096);
            bool empty = true;
            foreach (byte x in first) if (x != 0xFF) { empty = false; break; }
            if (empty) return;
            int page = BitConverter.ToInt32(first, 16);
            if (page < 512 || page > 65536 || (page & (page - 1)) != 0 || 2L * page > size) throw No("log", "$LogFile restart page size " + page);
            long bestLsn = -1;
            bool clean = false, any = false;
            for (int k = 0; k < 2; k++)
            {
                byte[] p = ReadStream(runs, (long)k * page, page);
                string magic = Encoding.ASCII.GetString(p, 0, 4);
                if (magic != "RSTR" && magic != "CHKD") continue;
                if (!Unfix(p, page)) continue;
                int ra = BitConverter.ToUInt16(p, 24);
                if (ra < 30 || ra + 16 > page) continue;
                long lsn = BitConverter.ToInt64(p, ra);
                ushort inUse = BitConverter.ToUInt16(p, ra + 12), flags = BitConverter.ToUInt16(p, ra + 14);
                if (!any || lsn > bestLsn)
                {
                    any = true; bestLsn = lsn;
                    clean = inUse == 0xFFFF || (flags & 0x0002) != 0;
                }
            }
            if (!any) throw No("log", "$LogFile has no valid restart page");
            if (!clean) throw No("log", "$LogFile says the volume was not closed cleanly");
        }

        /// <summary>$BadClus:$Bad must be all holes: no bad clusters (ntfsresize check_bad_sectors refuses them).</summary>
        void CheckBadClus()
        {
            byte[] rec = Record(8);
            if (Find(rec, AttrList, null) >= 0) throw No("meta", "$BadClus has an attribute list");
            int a = Find(rec, AttrData, "$Bad");
            if (a < 0 || rec[a + 8] == 0) throw No("meta", "$BadClus has no non-resident $Bad stream");
            if ((Flags(rec, a) & 0x40FF) != 0) throw No("meta", "$BadClus:$Bad is compressed or encrypted");
            if (BitConverter.ToInt64(rec, a + 16) != 0) throw No("meta", "$BadClus:$Bad does not start at VCN 0");
            foreach (NtfsRun r in Runs(rec, a))
                if (r.Lcn >= 0) throw No("bad", "the volume has bad clusters");
        }

        List<NtfsRun> bitmapRuns;
        long bitmapSize;

        /// <summary>Reads $Bitmap: the number of used clusters and the highest one (ntfsresize: inuse, and the last used LCN).</summary>
        void ScanBitmap()
        {
            byte[] rec = Record(6);
            if (Find(rec, AttrList, null) >= 0) throw No("meta", "$Bitmap has an attribute list");
            int a = Find(rec, AttrData, "");
            // ntfsresize truncate_bitmap_data_attr: "Resident attribute in $Bitmap isn't supported".
            if (a < 0 || rec[a + 8] == 0) throw No("meta", "$Bitmap $DATA is resident");
            if (Flags(rec, a) != 0) throw No("meta", "$Bitmap is compressed, encrypted or sparse");
            if (BitConverter.ToInt64(rec, a + 16) != 0) throw No("meta", "$Bitmap does not start at VCN 0");
            bitmapRuns = Runs(rec, a);
            bitmapSize = BitConverter.ToInt64(rec, a + 48);
            long init = BitConverter.ToInt64(rec, a + 56), alloc = BitConverter.ToInt64(rec, a + 40);
            if (bitmapSize < (Clusters + 7) / 8 || init != bitmapSize || alloc < bitmapSize) throw No("bitmap", "$Bitmap is " + bitmapSize + " bytes for " + Clusters + " clusters");
            foreach (NtfsRun r in bitmapRuns) if (r.Lcn < 0) throw No("bitmap", "$Bitmap has a hole");
            long bytes = (Clusters + 7) / 8;
            const int Piece = 4 << 20;
            long used = 0, last = -1;
            for (long off = 0; off < bytes; off += Piece)
            {
                int n = (int)Math.Min(Piece, bytes - off);
                byte[] b = ReadStream(bitmapRuns, off, n);
                for (int i = 0; i < n; i++)
                {
                    int x = b[i];
                    if (x == 0) continue;
                    long c0 = (off + i) * 8;
                    for (int k = 0; k < 8; k++)
                        if ((x & (1 << k)) != 0 && c0 + k < Clusters) { used++; last = c0 + k; }
                }
            }
            if (used == 0 || last < 0) throw No("bitmap", "$Bitmap marks no cluster as used");
            Used = used; LastUsed = last;
        }

        /// <summary>hiberfil.sys in the root directory must not hold a hibernated Windows (ntfs-3g ntfs_volume_check_hiberfile).</summary>
        void CheckHiberfile()
        {
            byte[] root = Record(5);
            if (Find(root, AttrList, null) >= 0) throw No("meta", "the root directory has an attribute list");
            int ir = Find(root, AttrIndexRoot, "$I30");
            if (ir < 0 || root[ir + 8] != 0) throw No("meta", "the root directory has no $I30 index root");
            byte[] v = AttrValue(root, ir, "$INDEX_ROOT");
            if (v.Length < 32) throw No("meta", "the root index is too short");
            int block = BitConverter.ToInt32(v, 8);
            List<long> hits = new List<long>();
            ScanEntries(v, 16, hits);
            int ia = Find(root, AttrIndexAlloc, "$I30");
            if (ia >= 0)
            {
                if (root[ia + 8] == 0 || Flags(root, ia) != 0) throw No("meta", "the root index allocation is not a plain stream");
                if (block < 512 || block > 65536 || (block & (block - 1)) != 0) throw No("meta", "index block size " + block);
                List<NtfsRun> runs = Runs(root, ia);
                long size = BitConverter.ToInt64(root, ia + 48);
                byte[] bm = null;
                int ib = Find(root, AttrBitmap, "$I30");
                if (ib >= 0) bm = AttrValue(root, ib, "$I30 bitmap");
                long blocks = size / block;
                if (blocks > 65536) throw No("meta", "the root directory is too big");
                for (long i = 0; i < blocks; i++)
                {
                    if (bm != null && (i / 8 >= bm.Length || (bm[i / 8] & (1 << (int)(i % 8))) == 0)) continue;
                    byte[] b = ReadStream(runs, i * block, block);
                    if (Encoding.ASCII.GetString(b, 0, 4) != "INDX" || !Unfix(b, block)) throw No("meta", "root index block " + i + " is damaged");
                    ScanEntries(b, 24, hits);
                }
            }
            foreach (long n in hits)
            {
                byte[] rec = Record(n);
                if (Find(rec, AttrList, null) >= 0) throw No("meta", "hiberfil.sys has an attribute list");
                int a = Find(rec, AttrData, "");
                if (a < 0) continue;
                byte[] head;
                if (rec[a + 8] == 0) head = AttrValue(rec, a, "hiberfil.sys");
                else
                {
                    if ((Flags(rec, a) & 0x40FF) != 0) throw No("hiber", "hiberfil.sys is compressed or encrypted");
                    long init = BitConverter.ToInt64(rec, a + 56);
                    if (init < 4) continue;
                    head = ReadStream(Runs(rec, a), 0, 512);
                }
                if (head.Length < 4) continue;
                string magic = Encoding.ASCII.GetString(head, 0, 4);
                if (magic == "hibr" || magic == "HIBR") throw No("hiber", "Windows is hibernated on this volume");
            }
        }

        /// <summary>Collects the MFT records of the entries named hiberfil.sys (any case) in an index node; at is its index header.</summary>
        static void ScanEntries(byte[] b, int at, List<long> hits)
        {
            int start = at + BitConverter.ToInt32(b, at), end = at + BitConverter.ToInt32(b, at + 4);
            if (start < at || end > b.Length || start > end) throw No("meta", "bad index header");
            int p = start, n = 0;
            while (p + 16 <= end && n++ < 4096)
            {
                int len = BitConverter.ToUInt16(b, p + 8), klen = BitConverter.ToUInt16(b, p + 10), flags = BitConverter.ToUInt16(b, p + 12);
                if (len < 16 || p + len > end) throw No("meta", "bad index entry");
                if ((flags & 2) != 0) return;
                if (klen >= 66 && 16 + klen <= len)
                {
                    int nl = b[p + 16 + 64];
                    if (66 + nl * 2 <= klen && nl == 12)
                    {
                        string name = Encoding.Unicode.GetString(b, p + 16 + 66, nl * 2);
                        if (string.Equals(name, "hiberfil.sys", StringComparison.OrdinalIgnoreCase))
                        {
                            long rec = BitConverter.ToInt64(b, p) & 0xFFFFFFFFFFFFL;
                            if (!hits.Contains(rec)) hits.Add(rec);
                        }
                    }
                }
                p += len;
            }
        }

        // ---- the shrink ----

        /// <summary>Clusters of a volume in a partition of partLength bytes (the last sector holds the backup boot sector).</summary>
        public static long ClustersFor(long partLength, int bps, int cs) { return (partLength / bps - 1) * bps / cs; }

        /// <summary>
        /// The writes that shrink this volume, without moving anything, to fill a partition of newPartLength bytes; the volume must
        /// have been analysed (Analyze). After ntfsresize: truncate_badclust_file, truncate_bitmap_file, update_bootsector. Where
        /// this differs: the boot sector counts the sectors of the partition less one (as Windows formats it), so the backup boot
        /// sector, written here, sits where Windows looks for it; and $Bitmap keeps the first of its own clusters instead of being
        /// reallocated. The dirty flag is not set and $LogFile is not reset: the volume was checked to be clean (see the report).
        /// moveTo: the new first sector of the partition on the disk (LBA) for the boot sector's hidden sectors, or -1 to keep it.
        /// </summary>
        public List<VolPatch> ShrinkPatches(long newPartLength, long moveTo)
        {
            if (LastUsed < 0) throw new InvalidOperationException("Analyze first");
            long newSectors = newPartLength / Bps - 1;
            long nc = newSectors / Spc;
            if (nc >= Clusters) throw No("meta", "the new size is not smaller");
            if (nc <= LastUsed) throw No("bitmap", "cluster " + LastUsed + " is in use, the new volume has " + nc + " clusters");
            List<VolPatch> patches = new List<VolPatch>();

            // $Bitmap: one bit per cluster of the shrunk volume, in whole 8-byte words; the bits past the end are set
            // (ntfsresize nr_clusters_to_bitmap_byte_size, bitmap_file_data_fixup). Its clusters past the new size are freed.
            long bmBytes = ((nc + 7) / 8 + 7) & ~7L;
            long bmClusters = (bmBytes + ClusterSize - 1) / ClusterSize;
            byte[] rec6 = Record(6);
            int a6 = Find(rec6, AttrData, "");
            long oldAllocClusters = BitConverter.ToInt64(rec6, a6 + 40) / ClusterSize;
            List<NtfsRun> keep = Truncate(bitmapRuns, bmClusters), freed = Tail(bitmapRuns, bmClusters);
            long from = nc / 8;
            byte[] tail = ReadStream(bitmapRuns, from, (int)(bmBytes - from));
            for (long c = nc; c < bmBytes * 8; c++) tail[(c >> 3) - from] |= (byte)(1 << (int)(c & 7));
            // Freed $Bitmap clusters are marked free in the bitmap itself (they lie below the new end: they are in use).
            Dictionary<long, byte> changed = new Dictionary<long, byte>();
            foreach (NtfsRun r in freed)
                for (long c = r.Lcn; c < r.Lcn + r.Len; c++)
                {
                    if (c >= nc) throw No("bitmap", "a $Bitmap cluster lies past the new end");
                    long byteAt = c / 8;
                    byte cur;
                    if (byteAt >= from) { tail[byteAt - from] &= (byte)~(1 << (int)(c & 7)); continue; }
                    if (!changed.TryGetValue(byteAt, out cur)) cur = ReadStream(bitmapRuns, byteAt, 1)[0];
                    changed[byteAt] = (byte)(cur & ~(1 << (int)(c & 7)));
                }
            StreamPatches(keep, from, tail, patches);
            foreach (KeyValuePair<long, byte> kv in changed) StreamPatches(keep, kv.Key, new byte[] { kv.Value }, patches);
            Resize(rec6, a6, bmClusters, bmBytes, bmBytes, keep);
            patches.Add(RecordPatch(6, rec6));

            // $BadClus:$Bad: as long as the volume, all of it a hole (ntfsresize truncate_badclust_bad_attr).
            byte[] rec8 = Record(8);
            int a8 = Find(rec8, AttrData, "$Bad");
            List<NtfsRun> hole = new List<NtfsRun>();
            hole.Add(new NtfsRun(0, -1, nc));
            long init8 = Math.Min(BitConverter.ToInt64(rec8, a8 + 56), nc * (long)ClusterSize);
            Resize(rec8, a8, nc, nc * (long)ClusterSize, init8, hole);
            patches.Add(RecordPatch(8, rec8));

            // Boot sector and its backup in the last sector of the partition (ntfsresize update_bootsector).
            byte[] boot = (byte[])Boot.Clone();
            Buffer.BlockCopy(BitConverter.GetBytes(newSectors), 0, boot, 0x28, 8);
            if (moveTo >= 0)
            {
                if (moveTo > uint.MaxValue) throw No("meta", "the partition would start past 2^32 sectors");
                Buffer.BlockCopy(BitConverter.GetBytes((uint)moveTo), 0, boot, 0x1C, 4);
            }
            patches.Add(new VolPatch(0, boot));
            patches.Add(new VolPatch(newSectors * Bps, (byte[])boot.Clone()));
            if (oldAllocClusters < bmClusters) throw No("meta", "$Bitmap would have to grow");
            return patches;
        }

        /// <summary>A volume that only moves (keeps its size): the hidden sectors of its boot sector and of the backup.</summary>
        public List<VolPatch> MovePatches(long moveTo)
        {
            List<VolPatch> patches = new List<VolPatch>();
            if (moveTo > uint.MaxValue) return patches;
            byte[] boot = (byte[])Boot.Clone();
            Buffer.BlockCopy(BitConverter.GetBytes((uint)moveTo), 0, boot, 0x1C, 4);
            patches.Add(new VolPatch(0, boot));
            byte[] backup = Read(NumSectors * Bps, Bps);
            if (Encoding.ASCII.GetString(backup, 3, 8) == "NTFS    ")
            {
                Buffer.BlockCopy(BitConverter.GetBytes((uint)moveTo), 0, backup, 0x1C, 4);
                patches.Add(new VolPatch(NumSectors * Bps, backup));
            }
            return patches;
        }

        static List<NtfsRun> Truncate(List<NtfsRun> runs, long clusters)
        {
            List<NtfsRun> l = new List<NtfsRun>();
            foreach (NtfsRun r in runs)
            {
                if (r.Vcn >= clusters) break;
                l.Add(new NtfsRun(r.Vcn, r.Lcn, Math.Min(r.Len, clusters - r.Vcn)));
            }
            long have = l.Count == 0 ? 0 : l[l.Count - 1].Vcn + l[l.Count - 1].Len;
            if (have != clusters) throw No("meta", "the runlist is shorter than " + clusters + " clusters");
            return l;
        }

        static List<NtfsRun> Tail(List<NtfsRun> runs, long clusters)
        {
            List<NtfsRun> l = new List<NtfsRun>();
            foreach (NtfsRun r in runs)
            {
                long a = Math.Max(r.Vcn, clusters), e = r.Vcn + r.Len;
                if (e <= a || r.Lcn < 0) continue;
                l.Add(new NtfsRun(a, r.Lcn + (a - r.Vcn), e - a));
            }
            return l;
        }

        /// <summary>
        /// Rewrites a non-resident attribute in a record: highest VCN, sizes and mapping pairs. The attribute shrinks or grows to its
        /// new length (8-byte aligned) and the attributes after it move; the record must have room.
        /// </summary>
        void Resize(byte[] rec, int a, long clusters, long dataSize, long initSize, List<NtfsRun> runs)
        {
            int mp = BitConverter.ToUInt16(rec, a + 32), oldLen = BitConverter.ToInt32(rec, a + 4);
            byte[] pairs = EncodeRuns(runs);
            int newLen = (mp + pairs.Length + 7) & ~7;
            int used = (int)BitConverter.ToUInt32(rec, 24);
            int delta = newLen - oldLen;
            if (used + delta > RecSize) throw No("meta", "the MFT record has no room for the new runlist");
            if (delta != 0)
            {
                Buffer.BlockCopy(rec, a + oldLen, rec, a + newLen, used - (a + oldLen));
                if (delta < 0) Array.Clear(rec, used + delta, -delta);
                Buffer.BlockCopy(BitConverter.GetBytes((uint)(used + delta)), 0, rec, 24, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(newLen), 0, rec, a + 4, 4);
            }
            Array.Clear(rec, a + mp, newLen - mp);
            Buffer.BlockCopy(pairs, 0, rec, a + mp, pairs.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(clusters - 1), 0, rec, a + 24, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(clusters * (long)ClusterSize), 0, rec, a + 40, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(dataSize), 0, rec, a + 48, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(initSize), 0, rec, a + 56, 8);
        }
    }
}
