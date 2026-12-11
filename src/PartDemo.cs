using System;
using System.Collections.Generic;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>One disk of the sample set: what the Partitions page needs besides the plan.</summary>
    internal sealed class PartDemoDisk
    {
        public DiskInfo Disk;
        public DiskLayout Layout;
        public HealthReport Health;
    }

    /// <summary>
    /// Sample disks for the documentation screenshots of the Partitions page (and for the preview mode of the screenshot tool).
    /// The layouts are not typed in by hand: synthetic sectors (protective MBR, GPT with both copies, boot sectors) are built in memory
    /// and read back by PartLayout.Parse, so the page shows exactly what the real parser makes of such a disk. Nothing here touches a disk.
    /// </summary>
    internal static class PartDemo
    {
        const long MiB = 1024 * 1024;
        const long GiB = 1024 * MiB;

        /// <summary>Sparse in-memory disk: only the sectors that were written exist, the rest read as zeros.</summary>
        sealed class Img
        {
            public long Size;
            public const int S = 512;
            public Dictionary<long, byte[]> Sec = new Dictionary<long, byte[]>();
            public Img(long size) { Size = size; }

            public void Write(long off, byte[] data)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    long p = off + i, lba = p / S;
                    byte[] b;
                    if (!Sec.TryGetValue(lba, out b)) { b = new byte[S]; Sec[lba] = b; }
                    b[(int)(p % S)] = data[i];
                }
            }

            public byte[] ReadAt(long off, int count)
            {
                byte[] r = new byte[count];
                long first = off / S, last = (off + count - 1) / S;
                for (long lba = first; count > 0 && lba <= last; lba++)
                {
                    byte[] b;
                    if (!Sec.TryGetValue(lba, out b)) continue;
                    long from = Math.Max(off, lba * S), to = Math.Min(off + count, (lba + 1) * S);
                    Buffer.BlockCopy(b, (int)(from - lba * S), r, (int)(from - off), (int)(to - from));
                }
                return r;
            }

            public DiskLayout Parse()
            {
                return PartLayout.Parse(delegate(long off, int count) { return ReadAt(off, count); }, Size, S, S);
            }
        }

        static void W32(byte[] b, int o, uint v) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (8 * i)); }
        static void W64(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }
        static void Str(byte[] b, int o, string s) { for (int i = 0; i < s.Length; i++) b[o + i] = (byte)s[i]; }

        sealed class Gp
        {
            public Guid Type, Id;
            public ulong First, Last, Attr;
            public string Name;
            public Gp(Guid type, long startMiB, long lengthMiB, string name, int id, ulong attr)
            {
                Type = type; Name = name; Attr = attr;
                First = (ulong)(startMiB * MiB / Img.S);
                Last = (ulong)((startMiB + lengthMiB) * MiB / Img.S) - 1;
                Id = new Guid(id, 0x4D44, 0x4B31, new byte[] { 0x91, 0x02, 0x33, 0x44, 0x55, 0x66, 0x77, (byte)id });
            }
        }

        static void PutFs(Img m, long startBytes, FsKind k)
        {
            byte[] b = new byte[512];
            switch (k)
            {
                case FsKind.Ntfs: b[0] = 0xEB; b[1] = 0x52; b[2] = 0x90; Str(b, 3, "NTFS    "); b[510] = 0x55; b[511] = 0xAA; break;
                case FsKind.ExFat: b[0] = 0xEB; b[1] = 0x76; b[2] = 0x90; Str(b, 3, "EXFAT   "); b[510] = 0x55; b[511] = 0xAA; break;
                default:
                    // FAT32 boot sector with a plausible BIOS parameter block
                    b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90; Str(b, 3, "MSDOS5.0");
                    b[11] = 0x00; b[12] = 0x02; b[13] = 8; b[14] = 32; b[15] = 0; b[16] = 2;
                    W32(b, 32, 204800); W32(b, 36, 1600); Str(b, 82, "FAT32   "); b[510] = 0x55; b[511] = 0xAA;
                    break;
            }
            m.Write(startBytes, b);
        }

        /// <summary>A GPT disk: protective MBR, the primary and the backup table.</summary>
        static Img Gpt(long size, List<Gp> ps)
        {
            Img m = new Img(size);
            long sectors = size / Img.S;
            byte[] pm = new byte[512];
            W32(pm, 440, 0x5A17C0DE);
            pm[446 + 4] = 0xEE; W32(pm, 446 + 8, 1); W32(pm, 446 + 12, (uint)Math.Min(sectors - 1, 0xFFFFFFFFL));
            pm[510] = 0x55; pm[511] = 0xAA;
            m.Write(0, pm);

            byte[] ent = new byte[128 * 128];
            for (int i = 0; i < ps.Count; i++)
            {
                int o = i * 128;
                Buffer.BlockCopy(ps[i].Type.ToByteArray(), 0, ent, o, 16);
                Buffer.BlockCopy(ps[i].Id.ToByteArray(), 0, ent, o + 16, 16);
                W64(ent, o + 32, ps[i].First); W64(ent, o + 40, ps[i].Last); W64(ent, o + 48, ps[i].Attr);
                byte[] n = Encoding.Unicode.GetBytes(ps[i].Name);
                Buffer.BlockCopy(n, 0, ent, o + 56, Math.Min(n.Length, 72));
            }
            ulong last = (ulong)sectors - 1, es = 32, first = 2 + es, lastUsable = last - 1 - es;
            Guid disk = new Guid("7B3E5A10-2C4D-4E6F-8A9B-0C1D2E3F4A5B");
            uint ecrc = GptCrc.Compute(ent, 0, ent.Length);
            m.Write(2L * Img.S, ent);
            m.Write(Img.S, Header(1, last, first, lastUsable, disk, 2, ecrc));
            ulong backupEntries = last - es;
            m.Write((long)backupEntries * Img.S, ent);
            m.Write((long)last * Img.S, Header(last, 1, first, lastUsable, disk, backupEntries, ecrc));
            return m;
        }

        static byte[] Header(ulong my, ulong alt, ulong first, ulong lastUsable, Guid disk, ulong entriesLba, uint ecrc)
        {
            byte[] h = new byte[Img.S];
            Str(h, 0, "EFI PART");
            W32(h, 8, 0x00010000); W32(h, 12, 92);
            W64(h, 24, my); W64(h, 32, alt); W64(h, 40, first); W64(h, 48, lastUsable);
            Buffer.BlockCopy(disk.ToByteArray(), 0, h, 56, 16);
            W64(h, 72, entriesLba); W32(h, 80, 128); W32(h, 84, 128); W32(h, 88, ecrc);
            W32(h, 16, GptCrc.Compute(h, 0, 92));
            return h;
        }

        static VolumeInfo Vol(int disk, long start, long length, string letters, string fs, string label)
        {
            VolumeInfo v = new VolumeInfo();
            v.DiskNumber = disk; v.Offset = start; v.Length = length; v.Letters = letters; v.FileSystem = fs; v.Label = label; v.SingleExtent = true;
            return v;
        }

        static DiskInfo Info(int number, string model, string bus, long size, string serial)
        {
            DiskInfo d = new DiskInfo();
            d.Number = number; d.Model = model; d.Bus = bus; d.Size = size; d.Serial = serial; d.SectorSize = 512;
            d.ProtectionKnown = true;       // the sample flags are complete by definition
            return d;
        }

        static HealthReport Healthy(DiskInfo d, int score)
        {
            HealthReport h = new HealthReport();
            h.Disk = d; h.Score = score; h.Status = score >= 90 ? 0 : 1;
            return h;
        }

        /// <summary>An MBR disk with primary partitions { type, startLba, sectorCount }.</summary>
        static Img Mbr(long size, uint signature, params long[][] parts)
        {
            Img m = new Img(size);
            byte[] mbr = new byte[512];
            W32(mbr, 440, signature);
            for (int i = 0; i < parts.Length; i++)
            {
                int o = 446 + i * 16;
                mbr[o + 4] = (byte)parts[i][0]; W32(mbr, o + 8, (uint)parts[i][1]); W32(mbr, o + 12, (uint)parts[i][2]);
            }
            mbr[510] = 0x55; mbr[511] = 0xAA;
            m.Write(0, mbr);
            return m;
        }

        /// <summary>
        /// The same three disks as the other screens (MainUi.DemoDisks: number, model, size, bus, letter):
        /// Disk 0: Samsung 990 PRO 1 TB NVMe, GPT, EFI + MSR + C: (system) + recovery at the end.
        /// Disk 1: WDC WD20EZBX 2 TB SATA, MBR, D: (data) and unallocated space after it.
        /// Disk 2: SanDisk Extreme 55AE 500 GB USB, MBR, one exFAT partition E:.
        /// The health scores are set by the caller from the same sample reports as the disk list.
        /// </summary>
        public static List<PartDemoDisk> Disks()
        {
            List<PartDemoDisk> list = new List<PartDemoDisk>();

            long size0 = 1000204886016;
            long totalMiB = size0 / MiB;                      // 953,869 whole MiB
            long recMiB = 1025, cStart = 117, recStart = totalMiB - recMiB, cMiB = recStart - cStart;
            List<Gp> ps = new List<Gp>();
            ps.Add(new Gp(PartLayout.GuidEfi, 1, 100, "EFI system partition", 1, 0));
            ps.Add(new Gp(PartLayout.GuidMsr, 101, 16, "Microsoft reserved partition", 2, 0));
            ps.Add(new Gp(PartLayout.GuidBasicData, cStart, cMiB, "Basic data partition", 3, 0));
            ps.Add(new Gp(PartLayout.GuidRecovery, recStart, recMiB, "", 4, 0x8000000000000001UL));
            Img m0 = Gpt(size0, ps);
            PutFs(m0, 1 * MiB, FsKind.Fat32);
            PutFs(m0, cStart * MiB, FsKind.Ntfs);
            PutFs(m0, recStart * MiB, FsKind.Ntfs);
            PartDemoDisk a = new PartDemoDisk();
            a.Disk = Info(0, "Samsung SSD 990 PRO 1TB", "NVMe", size0, "S7DEMO0000000001");
            a.Disk.IsSystem = true; a.Disk.IsBoot = true;
            a.Disk.Volumes.Add(Vol(0, 1 * MiB, 100 * MiB, "", "FAT32", ""));
            a.Disk.Volumes.Add(Vol(0, cStart * MiB, cMiB * MiB, "C:", "NTFS", "Windows"));
            a.Disk.Volumes.Add(Vol(0, recStart * MiB, recMiB * MiB, "", "NTFS", "Recovery"));
            a.Layout = m0.Parse();
            a.Health = Healthy(a.Disk, 98);
            list.Add(a);

            long size1 = 2000398934016;
            long dSectors = 1400L * GiB / Img.S;
            Img m1 = Mbr(size1, 0x1C2D3E4F, new long[] { 0x07, 2048, dSectors });
            PutFs(m1, 2048L * Img.S, FsKind.Ntfs);
            PartDemoDisk b = new PartDemoDisk();
            b.Disk = Info(1, "WDC WD20EZBX-00AYRA0", "SATA", size1, "WD-DEMO00000002");
            b.Disk.Volumes.Add(Vol(1, 2048L * Img.S, dSectors * Img.S, "D:", "NTFS", "Data"));
            b.Layout = m1.Parse();
            b.Health = Healthy(b.Disk, 90);
            list.Add(b);

            long size2 = 500107862016;
            long eSectors = size2 / Img.S - 2048;
            Img m2 = Mbr(size2, 0x5A4D3C2B, new long[] { 0x07, 2048, eSectors });
            PutFs(m2, 2048L * Img.S, FsKind.ExFat);
            PartDemoDisk c = new PartDemoDisk();
            c.Disk = Info(2, "SanDisk Extreme 55AE", "USB", size2, "DEMO-USB-0003");
            c.Disk.Volumes.Add(Vol(2, 2048L * Img.S, eSectors * Img.S, "E:", "exFAT", "SanDisk"));
            c.Layout = m2.Parse();
            c.Health = Healthy(c.Disk, 100);
            list.Add(c);
            return list;
        }
    }
}
