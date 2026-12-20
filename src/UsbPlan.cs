using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>
    /// T-U12: the pure-logic part of writing the bootable USB stick (docs/BOOT_USB.md sections 3, 4, 7;
    /// probes/usb-layout/FINDINGS.md section Q4; reference model probes/usb-layout/assemble-stick.py).
    /// Nothing here opens a disk: it decides which disk may be written, builds sector 0, recognises a stick made by this
    /// program, and lists the write steps that UsbWrite (T-U14) executes.
    /// </summary>
    internal static class UsbPlan
    {
        // ------------------------------------------------ layout (FINDINGS Q4)

        public const int Sector = 512;
        public const long MiB = 1024L * 1024;
        /// <summary>head.bin covers LBA 0..2047.</summary>
        public const int HeadBytes = 1048576;
        /// <summary>MBR bytes 0..439 come from head.bin; 440..511 (signature, table, 55AA) always from the program.</summary>
        public const int BootCodeBytes = 440;
        public const long P1Lba = 2048;
        public const long P1Sectors = 4194304;                    // 2 GiB, fixed
        public const long P1Offset = P1Lba * Sector;              // 1 MiB
        public const long P1Bytes = P1Sectors * Sector;           // 2,147,483,648 = size of p1.img
        public const long P2Lba = P1Lba + P1Sectors;              // 4,196,352
        public const long P2Offset = P2Lba * Sector;
        /// <summary>p2 ends on a 1 MiB boundary.</summary>
        public const long AlignSectors = MiB / Sector;
        public const byte P1Type = 0x0C, P2Type = 0x07, ActiveFlag = 0x80;
        public const string DataLabel = "DDDATA";

        /// <summary>
        /// Smallest disk accepted: 7,000,000,000 bytes. A stick sold as "8 GB" reports about 7.2e9..8.0e9 bytes (decimal GB, minus
        /// the controller's reserve), so 7.0e9 admits all of them with a margin, while every "4 GB" stick (at most 4.0e9) is refused.
        /// At exactly this size p2 gets floor(13,671,875 / 2048) * 2048 - 4,196,352 = 9,474,048 sectors (4.85e9 bytes, 4.5 GiB):
        /// room for the program folder, drivers, logs and user files, and far above the 128 MiB floor of assemble-stick.py.
        /// </summary>
        public const long MinDiskBytes = 7000000000L;

        /// <summary>
        /// Above 256 GB (decimal) the disk is still allowed but needs an extra confirmation: it looks more like an external disk with
        /// data than a flash drive. A stick sold as "256 GB" reports about 2.5e11 bytes and is not affected.
        /// </summary>
        public const long ConfirmAboveBytes = 256000000000L;

        /// <summary>The MBR stores LBA and count as u32: p2 must end (exclusive) at or before sector 2^32, i.e. within 2 TiB.</summary>
        public const long MaxEndSectors = 4294967296L;

        // ------------------------------------------------ eligibility (BOOT_USB.md section 4, "Защита от записи не туда")

        /// <summary>Where the files of the job live. A list per path, because a volume may span disks.</summary>
        public sealed class Context
        {
            /// <summary>Disks holding the temporary download folder.</summary>
            public List<int> TempDisks = new List<int>();
            /// <summary>False when the disks of the temporary folder could not be determined: every disk is then refused.</summary>
            public bool TempKnown = true;
            /// <summary>The local image file the user picked (offline variant); null when the image is downloaded.</summary>
            public string ImagePath;
            public List<int> ImageDisks = new List<int>();
            public bool ImageKnown = true;

            /// <summary>
            /// Fills the context from the paths through FileLocation.DisksOf (read-only queries, no disk is opened for writing).
            /// imagePath null or empty: the image is downloaded into the temporary folder.
            /// </summary>
            public static Context Of(string tempFolder, string imagePath)
            {
                Context c = new Context();
                FileLocation.Where t = FileLocation.DisksOf(tempFolder);
                c.TempKnown = t.Known;
                if (t.Known) c.TempDisks.AddRange(t.Disks);
                if (!string.IsNullOrEmpty(imagePath))
                {
                    c.ImagePath = imagePath;
                    FileLocation.Where w = FileLocation.DisksOf(imagePath);
                    c.ImageKnown = w.Known;
                    if (w.Known) c.ImageDisks.AddRange(w.Disks);
                }
                return c;
            }
        }

        /// <summary>The answer for one disk. Ok when there is no refusal; there is no way to override a refusal.</summary>
        public sealed class Eligibility
        {
            /// <summary>Localized reasons, one per failed rule, in the order of Codes.</summary>
            public List<string> Reasons = new List<string>();
            /// <summary>Stable codes of the failed rules (for tests and logs): bus, protection-unknown, system, boot, pagefile, program,
            /// temp, temp-unknown, image, image-unknown, sector, small, mbr-limit.</summary>
            public List<string> Codes = new List<string>();
            /// <summary>Allowed, but the confirmation must say that the disk is large (ConfirmText).</summary>
            public bool NeedsExtraConfirmation;
            /// <summary>Localized warning for the extra confirmation, or null.</summary>
            public string ConfirmText;
            /// <summary>Localized lines, one per existing volume on the disk, for the confirmation ("everything on it is erased").</summary>
            public List<string> DataVolumes = new List<string>();
            /// <summary>Total sectors of the disk and the size of p2 that BuildSector0 would write (0 when refused for size or sectors).</summary>
            public long TotalSectors, P2Sectors;

            public bool Ok { get { return Codes.Count == 0; } }

            internal void Refuse(string code, string text) { Codes.Add(code); Reasons.Add(text); }
        }

        /// <summary>
        /// The rules of BOOT_USB.md section 4, all checked, every failure listed:
        ///  - the bus is USB. DiskInfo has no "removable media" flag, so the bus alone decides (SD/MMC card readers are refused);
        ///  - the protection flags are known and none is set (the texts of Protect.Refusal, every flag that is set);
        ///  - not a disk holding the temporary folder or the chosen image file;
        ///  - 512-byte logical sectors (the MBR layout is in 512-byte sectors);
        ///  - at least MinDiskBytes, and p2 must end within the MBR's 2 TiB;
        ///  - above ConfirmAboveBytes: allowed, NeedsExtraConfirmation.
        /// </summary>
        public static Eligibility Check(DiskInfo d, Context ctx)
        {
            if (d == null) throw new ArgumentNullException("d");
            if (ctx == null) ctx = new Context();
            Eligibility e = new Eligibility();

            string bus = (d.Bus ?? "").Trim();
            bool busOk = string.Equals(bus, "USB", StringComparison.OrdinalIgnoreCase);
#if VERIFYTEST
            // T-U17, test builds only: build\test-usb.ps1 writes a stick onto a VHD; every other rule below stays.
            if (!busOk && string.Equals(bus, "VHD", StringComparison.OrdinalIgnoreCase) && Environment.GetEnvironmentVariable("DDUP_TEST_USB_ALLOW_VHD") == "1") busOk = true;
#endif
            if (!busOk)
                e.Refuse("bus", L.F("usb.plan.notusb", d.Number, bus.Length > 0 ? bus : L.T("usb.plan.busunknown")));

            if (!d.ProtectionKnown) e.Refuse("protection-unknown", L.F("usb.plan.protunknown", d.Number));
            // The same texts as Protect.Refusal, but every flag that is set, not only the first.
            if (d.IsSystem) e.Refuse("system", L.T("err.systemtarget"));
            if (d.IsBoot) e.Refuse("boot", L.F("err.boottarget", d.Number));
            if (d.PageFiles.Count > 0) e.Refuse("pagefile", L.F("err.pagefiletarget", d.Number, string.Join(", ", d.PageFiles.ToArray())));
            if (d.HoldsProgram) e.Refuse("program", L.F("err.programtarget", d.Number, Protect.ProgramPath));

            if (!ctx.TempKnown) e.Refuse("temp-unknown", L.T("usb.plan.tempunknown"));
            else if (ctx.TempDisks.Contains(d.Number)) e.Refuse("temp", L.F("usb.plan.temptarget", d.Number));
            if (!string.IsNullOrEmpty(ctx.ImagePath))
            {
                if (!ctx.ImageKnown) e.Refuse("image-unknown", L.F("usb.plan.imageunknown", ctx.ImagePath));
                else if (ctx.ImageDisks.Contains(d.Number)) e.Refuse("image", L.F("usb.plan.imagetarget", d.Number, ctx.ImagePath));
            }

            bool sectorOk = d.SectorSize == Sector;
            if (!sectorOk) e.Refuse("sector", L.F("usb.plan.sector", d.Number, d.SectorSize));
            if (d.Size < MinDiskBytes) e.Refuse("small", L.F("usb.plan.toosmall", d.Number, Fmt.Size(Math.Max(0, d.Size))));
            else if (sectorOk && AlignedEnd(d.Size / Sector) > MaxEndSectors) e.Refuse("mbr-limit", L.F("usb.plan.mbrlimit", d.Number, Fmt.Size(d.Size)));
            else if (sectorOk)
            {
                e.TotalSectors = d.Size / Sector;
                e.P2Sectors = P2SectorsFor(e.TotalSectors);
            }
            if (d.Size > ConfirmAboveBytes && !e.Codes.Contains("mbr-limit"))
            {
                e.NeedsExtraConfirmation = true;
                e.ConfirmText = L.F("usb.plan.large", d.Number, Fmt.Size(d.Size));
            }

            foreach (VolumeInfo v in d.Volumes) e.DataVolumes.Add(DescribeVolume(v));
            return e;
        }

        /// <summary>One line for the confirmation: drive letters (or "no letter"), label, file system, size.</summary>
        public static string DescribeVolume(VolumeInfo v)
        {
            string name = (v.Letters ?? "").Trim();
            if (name.Length == 0) name = L.T("usb.plan.vol.noletter");
            string label = (v.Label ?? "").Trim();
            if (label.Length > 0) name += " " + L.F("usb.plan.vol.label", label);
            string fs = (v.FileSystem ?? "").Trim();
            if (fs.Length == 0) fs = L.T("usb.plan.vol.nofs");
            return L.F("usb.plan.volume", name, fs, Fmt.Size(Math.Max(0, v.Length)));
        }

        // ------------------------------------------------ sector 0

        /// <summary>The exclusive end of p2: the disk rounded down to 1 MiB.</summary>
        public static long AlignedEnd(long totalSectors) { return totalSectors / AlignSectors * AlignSectors; }

        /// <summary>N = floor(total / 2048) * 2048 - 4196352 (FINDINGS Q4). May be zero or negative for a disk that is too small.</summary>
        public static long P2SectorsFor(long totalSectors) { return AlignedEnd(totalSectors) - P2Lba; }

        /// <summary>
        /// Null when head.bin is usable, otherwise the localized reason. Checks (make-head.py, FINDINGS Q4): exactly 1,048,576 bytes;
        /// GRUB boot.img with kernel_sector (u64 at 0x5C) = 1, boot_drive (0x64) = 0xFF, drive check NOPs at 0x66 = 90 90; core.img at
        /// LBA 1 whose block list (last 12 bytes of its first sector) starts at LBA 2 and ends inside the 1 MiB gap.
        /// head[440..511] is not checked: it is zero in the artifact and always ignored.
        /// </summary>
        public static string HeadProblem(byte[] head)
        {
            if (head == null || head.Length != HeadBytes) return L.F("usb.plan.head.size", head == null ? 0 : head.Length, HeadBytes);
            if (BitConverter.ToUInt64(head, 0x5C) != 1UL || head[0x64] != 0xFF || head[0x66] != 0x90 || head[0x67] != 0x90)
                return L.T("usb.plan.head.bootcode");
            ulong start = BitConverter.ToUInt64(head, Sector + Sector - 12);
            int length = BitConverter.ToUInt16(head, Sector + Sector - 4);
            if (start != 2UL || length < 1 || 1 + length > AlignSectors - 1) return L.T("usb.plan.head.core");
            return null;
        }

        /// <summary>CHS triple of an MBR entry with 255 heads x 63 sectors: H, ((C >> 2) &amp; 0xC0) | S, C &amp; 0xFF; FE FF FF when C > 1023.</summary>
        public static byte[] Chs(long lba)
        {
            if (lba < 0) throw new ArgumentOutOfRangeException("lba");
            long c = lba / (255 * 63);
            if (c > 1023) return new byte[] { 0xFE, 0xFF, 0xFF };
            long h = (lba / 63) % 255;
            long s = (lba % 63) + 1;
            return new byte[] { (byte)h, (byte)(((c >> 2) & 0xC0) | s), (byte)(c & 0xFF) };
        }

        static void PutEntry(byte[] s, int at, bool active, byte type, long lba, long count)
        {
            s[at] = active ? ActiveFlag : (byte)0;
            Array.Copy(Chs(lba), 0, s, at + 1, 3);
            s[at + 4] = type;
            Array.Copy(Chs(lba + count - 1), 0, s, at + 5, 3);
            PutU32(s, at + 8, (uint)lba);
            PutU32(s, at + 12, (uint)count);
        }

        static void PutU32(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        /// <summary>
        /// Sector 0 of a new stick, as FINDINGS Q4: head[0..439]; disk signature (u32 LE) at 440; 00 00; entry 1 active, 0x0C,
        /// LBA 2048, 4194304 sectors; entry 2 0x07, LBA 4196352, N = floor(total / 2048) * 2048 - 4196352 sectors; entries 3 and 4
        /// zero; 55 AA. Throws ArgumentException (localized message) for a bad head, a zero signature, or a disk outside
        /// MinDiskBytes .. 2 TiB.
        /// </summary>
        public static byte[] BuildSector0(byte[] head, uint diskSignature, long totalSectors)
        {
            string hp = HeadProblem(head);
            if (hp != null) throw new ArgumentException(hp, "head");
            if (diskSignature == 0) throw new ArgumentException(L.T("usb.plan.sigzero"), "diskSignature");
            if (totalSectors < 0 || totalSectors * Sector < MinDiskBytes || AlignedEnd(totalSectors) > MaxEndSectors)
                throw new ArgumentException(L.F("usb.plan.badsize", totalSectors), "totalSectors");
            long n = P2SectorsFor(totalSectors);

            byte[] s = new byte[Sector];
            Array.Copy(head, 0, s, 0, BootCodeBytes);
            PutU32(s, 440, diskSignature);
            // 444..445 stay 00 00
            PutEntry(s, 446, true, P1Type, P1Lba, P1Sectors);
            PutEntry(s, 462, false, P2Type, P2Lba, n);
            // 478..509 stay zero: entries 3 and 4
            s[510] = 0x55; s[511] = 0xAA;
            return s;
        }

        /// <summary>A random non-zero disk signature from RNGCryptoServiceProvider.</summary>
        public static uint NewDiskSignature()
        {
            byte[] b = new byte[4];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                uint v = 0;
                while (v == 0)
                {
                    rng.GetBytes(b);
                    v = BitConverter.ToUInt32(b, 0);
                }
                return v;
            }
        }

        /// <summary>What sector 0 of a disk says about it.</summary>
        public sealed class StickInfo
        {
            /// <summary>Made by this program: entry 1 is 0x0C at LBA 2048 with 4194304 sectors, entry 2 is 0x07 at LBA 4196352.</summary>
            public bool Ours;
            /// <summary>Why not (localized), and a stable code: short, no-mbr, gpt, p1, p2, beyond-disk. Null when ours.</summary>
            public string Reason, Code;
            public uint DiskSignature;
            public bool P1Active;
            public long P2Lba, P2Sectors;
        }

        /// <summary>
        /// Recognises "our stick" from its sector 0. totalSectors &gt; 0 also checks that p2 ends inside the disk; 0 skips that check.
        /// The update of the system is allowed only when Ours is true.
        /// </summary>
        public static StickInfo ParseSector0(byte[] s0, long totalSectors)
        {
            StickInfo r = new StickInfo();
            if (s0 == null || s0.Length < Sector) return NotOurs(r, "short", L.T("usb.plan.notours.short"));
            if (s0[510] != 0x55 || s0[511] != 0xAA) return NotOurs(r, "no-mbr", L.T("usb.plan.notours.nombr"));
            r.DiskSignature = BitConverter.ToUInt32(s0, 440);
            for (int i = 0; i < 4; i++)
                if (s0[446 + 16 * i + 4] == 0xEE) return NotOurs(r, "gpt", L.T("usb.plan.notours.gpt"));
            byte t1 = s0[446 + 4], t2 = s0[462 + 4];
            uint l1 = BitConverter.ToUInt32(s0, 446 + 8), c1 = BitConverter.ToUInt32(s0, 446 + 12);
            uint l2 = BitConverter.ToUInt32(s0, 462 + 8), c2 = BitConverter.ToUInt32(s0, 462 + 12);
            if (t1 != P1Type || l1 != P1Lba || c1 != P1Sectors) return NotOurs(r, "p1", L.T("usb.plan.notours.p1"));
            if (t2 != P2Type || l2 != P2Lba || c2 == 0) return NotOurs(r, "p2", L.T("usb.plan.notours.p2"));
            r.P1Active = s0[446] == ActiveFlag;
            r.P2Lba = l2; r.P2Sectors = c2;
            if (totalSectors > 0 && r.P2Lba + r.P2Sectors > totalSectors) return NotOurs(r, "beyond-disk", L.T("usb.plan.notours.beyond"));
            r.Ours = true;
            return r;
        }

        static StickInfo NotOurs(StickInfo r, string code, string reason) { r.Ours = false; r.Code = code; r.Reason = reason; return r; }

        // ------------------------------------------------ write plans

        public enum StepKind
        {
            /// <summary>Read sector 0 and require ParseSector0(...).Ours (update only); also re-check DiskIdentity.</summary>
            CheckOurs,
            /// <summary>Lock and dismount every volume that overlaps [Offset, Offset + Length).</summary>
            LockDismount,
            ZeroSector0,
            WriteP1,
            /// <summary>head.bin[512..] to LBA 1..2047.</summary>
            WriteHeadGap,
            /// <summary>head.bin[0..439] to bytes 0..439, bytes 440..511 kept (update only; a partial-sector write).</summary>
            WriteBootCode,
            /// <summary>The 512 bytes of BuildSector0 to LBA 0 (create only).</summary>
            WriteSector0,
            /// <summary>IOCTL_DISK_UPDATE_PROPERTIES.</summary>
            UpdateProperties,
            /// <summary>Format p2 exFAT with label DDDATA (create only).</summary>
            FormatP2,
            /// <summary>Read p1 back and compare its SHA-256 with the manifest.</summary>
            VerifyP1,
        }

        public enum Source { None, Zero, Head, P1Image, Sector0, ExFat }

        /// <summary>One step. Offset and Length are bytes on the disk; SourceOffset is the byte offset in the source (head.bin, p1.img).</summary>
        public sealed class Step
        {
            public StepKind Kind;
            public long Offset, Length;
            public bool Writes;
            public Source From;
            public long SourceOffset;

            public Step(StepKind kind, long offset, long length, bool writes, Source from, long sourceOffset)
            {
                Kind = kind; Offset = offset; Length = length; Writes = writes; From = from; SourceOffset = sourceOffset;
            }

            public long End { get { return Offset + Length; } }

            public override string ToString()
            {
                return Kind + (Writes ? " write " : " ") + "offset=" + Offset + " length=" + Length + (From != Source.None ? " from=" + From + "+" + SourceOffset : "");
            }
        }

        public sealed class WritePlan
        {
            /// <summary>True: a new stick (the whole disk); false: update of the system, p2 kept.</summary>
            public bool Create;
            /// <summary>Create: the disk size the plan was made for; update: the end of p2 from the parsed sector 0.</summary>
            public long DiskBytes;
            public long P2Sectors;
            public List<Step> Steps = new List<Step>();

            public override string ToString()
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(Create ? "create" : "update").Append(" disk=").Append(DiskBytes).Append(" p2=").Append(P2Sectors);
                for (int i = 0; i < Steps.Count; i++) sb.Append("\n  ").Append(i + 1).Append(". ").Append(Steps[i]);
                return sb.ToString();
            }
        }

        /// <summary>
        /// A new stick, in the order of FINDINGS "Recommended write order": lock and dismount; zero LBA 0; p1.img at 1 MiB (2 GiB);
        /// head[512..] to LBA 1..2047; read back p1 and the gap; sector 0 last; update properties; format p2.
        /// T-U33: the read-back comes before the table. With LBA 0 zero there is no partition, so Windows cannot mount p1 and write
        /// to it (FSInfo, System Volume Information) between the table and the check; the VHD run of 2026-12-20 failed exactly so.
        /// </summary>
        public static WritePlan CreatePlan(long totalSectors)
        {
            if (totalSectors < 0 || totalSectors * Sector < MinDiskBytes || AlignedEnd(totalSectors) > MaxEndSectors)
                throw new ArgumentException(L.F("usb.plan.badsize", totalSectors), "totalSectors");
            WritePlan p = new WritePlan();
            p.Create = true;
            p.DiskBytes = totalSectors * Sector;
            p.P2Sectors = P2SectorsFor(totalSectors);
            p.Steps.Add(new Step(StepKind.LockDismount, 0, p.DiskBytes, false, Source.None, 0));
            p.Steps.Add(new Step(StepKind.ZeroSector0, 0, Sector, true, Source.Zero, 0));
            p.Steps.Add(new Step(StepKind.WriteP1, P1Offset, P1Bytes, true, Source.P1Image, 0));
            p.Steps.Add(new Step(StepKind.WriteHeadGap, Sector, HeadBytes - Sector, true, Source.Head, Sector));
            p.Steps.Add(new Step(StepKind.VerifyP1, P1Offset, P1Bytes, false, Source.None, 0));
            p.Steps.Add(new Step(StepKind.WriteSector0, 0, Sector, true, Source.Sector0, 0));
            p.Steps.Add(new Step(StepKind.UpdateProperties, 0, 0, false, Source.None, 0));
            p.Steps.Add(new Step(StepKind.FormatP2, P2Offset, p.P2Sectors * Sector, true, Source.ExFat, 0));
            return p;
        }

        /// <summary>
        /// Update of the system on a stick made by this program; p2 is never touched. Throws ArgumentException when the parsed sector 0
        /// is not ours. Steps: check sector 0 again on the disk; lock and dismount p1; p1.img; head[512..] to LBA 1..2047;
        /// head[0..439] to bytes 0..439 (440..511 kept); read back p1. head.bin and p1 always go together (FINDINGS Q4).
        /// p1 comes first (T-U19): its stream is checked against rawSha256 at its end, so a bad p1 is found before the boot code
        /// changes, and the stick keeps its old boot code (the marker on p2 still says "update").
        /// </summary>
        public static WritePlan UpdatePlan(StickInfo ours)
        {
            if (ours == null || !ours.Ours) throw new ArgumentException(ours != null && ours.Reason != null ? ours.Reason : L.T("usb.plan.notours.p1"), "ours");
            WritePlan p = new WritePlan();
            p.Create = false;
            p.DiskBytes = (ours.P2Lba + ours.P2Sectors) * Sector;
            p.P2Sectors = ours.P2Sectors;
            p.Steps.Add(new Step(StepKind.CheckOurs, 0, Sector, false, Source.None, 0));
            p.Steps.Add(new Step(StepKind.LockDismount, P1Offset, P1Bytes, false, Source.None, 0));
            p.Steps.Add(new Step(StepKind.WriteP1, P1Offset, P1Bytes, true, Source.P1Image, 0));
            p.Steps.Add(new Step(StepKind.WriteHeadGap, Sector, HeadBytes - Sector, true, Source.Head, Sector));
            p.Steps.Add(new Step(StepKind.WriteBootCode, 0, BootCodeBytes, true, Source.Head, 0));
            p.Steps.Add(new Step(StepKind.VerifyP1, P1Offset, P1Bytes, false, Source.None, 0));
            return p;
        }

        /// <summary>
        /// Null when the plan keeps the rules, otherwise the first broken rule (English, for logs and tests). The main rule: no step
        /// writes at or beyond the start of p2 (4196352 * 512), except the FormatP2 step of a create plan. Also: every write lies
        /// inside the disk and has a positive length; the lock comes before the first write; create zeroes LBA 0 first and writes
        /// sector 0 after p1 and the gap; update checks sector 0 first, never writes bytes 440..511 and never formats, and writes p1,
        /// then the gap, then the boot code; head and p1 are written together. The read-back of p1 (and the gap): in an update after
        /// the last write; in a create after p1 and the gap and before sector 0 (T-U33: while no partition exists that Windows could mount).
        /// </summary>
        public static string CheckInvariants(WritePlan p)
        {
            if (p == null || p.Steps == null || p.Steps.Count == 0) return "empty plan";
            int firstWrite = -1, lastWrite = -1, lockAt = -1, zeroAt = -1, sector0At = -1, p1At = -1, gapAt = -1, bootAt = -1, verifyAt = -1, formatAt = -1, checkAt = -1;
            for (int i = 0; i < p.Steps.Count; i++)
            {
                Step s = p.Steps[i];
                if (s == null) return "step " + (i + 1) + " is null";
                if (s.Offset < 0 || s.Length < 0) return "step " + (i + 1) + " has a negative offset or length";
                switch (s.Kind)
                {
                    case StepKind.LockDismount: if (lockAt < 0) lockAt = i; break;
                    case StepKind.ZeroSector0: if (zeroAt < 0) zeroAt = i; break;
                    case StepKind.WriteSector0: sector0At = i; break;
                    case StepKind.WriteP1: p1At = i; break;
                    case StepKind.WriteHeadGap: gapAt = i; break;
                    case StepKind.WriteBootCode: bootAt = i; break;
                    case StepKind.VerifyP1: verifyAt = i; break;
                    case StepKind.FormatP2: formatAt = i; break;
                    case StepKind.CheckOurs: if (checkAt < 0) checkAt = i; break;
                }
                if (!s.Writes) continue;
                if (firstWrite < 0) firstWrite = i;
                lastWrite = i;
                if (s.Length <= 0) return "step " + (i + 1) + " (" + s.Kind + ") writes nothing";
                if (p.DiskBytes > 0 && s.End > p.DiskBytes) return "step " + (i + 1) + " (" + s.Kind + ") writes beyond the end of the disk";
                if (s.End > P2Offset)
                {
                    if (!(p.Create && s.Kind == StepKind.FormatP2)) return "step " + (i + 1) + " (" + s.Kind + ") writes into p2";
                    if (s.Offset != P2Offset) return "the p2 format does not start at the start of p2";
                }
                if (!p.Create && s.Offset < 512 && s.End > BootCodeBytes) return "step " + (i + 1) + " (" + s.Kind + ") of an update writes the signature or the partition table";
                if (s.Kind == StepKind.WriteP1 && (s.Offset != P1Offset || s.Length != P1Bytes)) return "p1 is not written at 1 MiB with 2 GiB";
                if (s.Kind == StepKind.WriteHeadGap && (s.Offset != Sector || s.Length != HeadBytes - Sector || s.SourceOffset != Sector)) return "the gap is not LBA 1..2047 from head[512..]";
                if (s.Kind == StepKind.WriteBootCode && (s.Offset != 0 || s.Length != BootCodeBytes || s.SourceOffset != 0)) return "the boot code is not head[0..439] to bytes 0..439";
            }
            if (firstWrite < 0) return "the plan writes nothing";
            if (lockAt < 0 || lockAt > firstWrite) return "no lock before the first write";
            if (p1At < 0 || gapAt < 0) return "head and p1 are not written together";
            if (verifyAt < 0) return "p1 is not read back";
            if (!p.Create && verifyAt < lastWrite) return "p1 is not read back after the last write";
            if (p.Create)
            {
                if (zeroAt != firstWrite) return "create: LBA 0 is not zeroed first";
                if (sector0At < 0 || sector0At < p1At || sector0At < gapAt) return "create: sector 0 is not written after p1 and the gap";
                if (verifyAt < p1At || verifyAt < gapAt) return "create: p1 is not read back after p1 and the gap are written";
                if (verifyAt > sector0At) return "create: p1 is not read back before the partition table is written";
                if (formatAt < 0 || formatAt < sector0At) return "create: p2 is not formatted after the table is written";
                if (bootAt >= 0) return "create: partial boot code write";
            }
            else
            {
                if (checkAt != 0) return "update: sector 0 is not checked first";
                if (formatAt >= 0) return "update: formats p2";
                if (zeroAt >= 0 || sector0At >= 0) return "update: rewrites sector 0";
                if (bootAt < 0) return "update: boot code not rewritten with p1";
                if (gapAt < p1At) return "update: the gap is not written after p1";
                if (bootAt < gapAt) return "update: the boot code is not written after p1 and the gap";
            }
            return null;
        }

#if VERIFYTEST
        /// <summary>Test builds only: command usb-selftest. Logs "selftest OK" on success.</summary>
        public static int SelfTest(Action<string> log) { return UsbPlanTests.Run(log); }
#endif
    }
}
