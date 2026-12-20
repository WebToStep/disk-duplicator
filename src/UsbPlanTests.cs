#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only (T-U12): eligibility, sector 0, recognition of our stick and the write plans of UsbPlan. No disk is opened.
    /// The expected sector 0 bytes are written out here by hand from FINDINGS Q4, not computed by the code under test.
    /// </summary>
    internal static class UsbPlanTests
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok) { Expect(name, ok, null); }

        static void Expect(string name, bool ok, string detail)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok)
            {
                if (!string.IsNullOrEmpty(detail)) log("      " + detail);
                if (failed == null) failed = "selftest FAILED: " + name;
            }
        }

        public static int Run(Action<string> logger)
        {
            log = logger; failed = null;
            bool ru = L.Ru;
            try
            {
                L.Ru = false;
                Chs();
                Head();
                Sector0();
                Parse();
                Plans();
                Eligibility();
                Strings();
            }
            catch (Exception ex)
            {
                Expect("no exception", false, ex.ToString());
            }
            finally { L.Ru = ru; }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        // ------------------------------------------------ helpers

        /// <summary>
        /// A synthetic head.bin, the same as the one the Python cross-check builds: boot code bytes (i * 31 + 7) &amp; 0xFF with the GRUB
        /// fields of make-head.py; 440..511 filled with 0xAB (must be ignored); core.img of 57 sectors at LBA 1, bytes (i * 13 + 5) &amp; 0xFF,
        /// with the block list LBA 2, 56 sectors, segment 0x820.
        /// </summary>
        public static byte[] TestHead()
        {
            byte[] h = new byte[UsbPlan.HeadBytes];
            for (int i = 0; i < 440; i++) h[i] = (byte)((i * 31 + 7) & 0xFF);
            for (int i = 0x5C; i < 0x64; i++) h[i] = 0;
            h[0x5C] = 1;
            h[0x64] = 0xFF; h[0x66] = 0x90; h[0x67] = 0x90;
            for (int i = 440; i < 512; i++) h[i] = 0xAB;
            for (int i = 512; i < 512 + 57 * 512; i++) h[i] = (byte)((i * 13 + 5) & 0xFF);
            int bl = 512 + 500;
            for (int i = 0; i < 12; i++) h[bl + i] = 0;
            h[bl] = 2;                    // start LBA 2 (u64)
            h[bl + 8] = 56;               // 56 sectors (u16)
            h[bl + 10] = 0x20; h[bl + 11] = 0x08;   // segment 0x820
            return h;
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string Hex(byte[] b, int from, int count)
        {
            return BitConverter.ToString(b, from, count).Replace("-", " ");
        }

        static string FirstDiff(byte[] a, byte[] b)
        {
            if (a == null || b == null) return "null";
            if (a.Length != b.Length) return "length " + a.Length + " vs " + b.Length;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return "byte " + i + ": got " + a[i].ToString("X2") + " expected " + b[i].ToString("X2");
            return "equal";
        }

        static string Sha(byte[] b)
        {
            using (SHA256 s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
        }

        static bool Throws(Action a)
        {
            try { a(); return false; }
            catch (ArgumentException) { return true; }
        }

        // ------------------------------------------------ CHS

        static void Chs()
        {
            // lba -> H, S|(C>>2 & 0xC0), C & 0xFF; geometry 255 x 63, one cylinder = 16065 sectors.
            object[][] cases =
            {
                new object[] { 0L, new byte[] { 0x00, 0x01, 0x00 } },
                new object[] { 62L, new byte[] { 0x00, 0x3F, 0x00 } },           // last sector of head 0
                new object[] { 63L, new byte[] { 0x01, 0x01, 0x00 } },
                new object[] { 16064L, new byte[] { 0xFE, 0x3F, 0x00 } },        // last sector of cylinder 0
                new object[] { 16065L, new byte[] { 0x00, 0x01, 0x01 } },        // cylinder 1
                new object[] { 4112640L, new byte[] { 0x00, 0x41, 0x00 } },      // cylinder 256: bit 8 of C in bit 6 of byte 2
                new object[] { 2048L, new byte[] { 0x20, 0x21, 0x00 } },         // p1 start
                new object[] { 4196351L, new byte[] { 0x35, 0x70, 0x05 } },      // p1 end: C 261, H 53, S 48
                new object[] { 4196352L, new byte[] { 0x35, 0x71, 0x05 } },      // p2 start
                new object[] { 16450559L, new byte[] { 0xFE, 0xFF, 0xFF } },     // C 1023, H 254, S 63: the last addressable sector
                new object[] { 16450560L, new byte[] { 0xFE, 0xFF, 0xFF } },     // C 1024: out of range
                new object[] { 16777215L, new byte[] { 0xFE, 0xFF, 0xFF } },
                new object[] { 14647295L, new byte[] { 0xBF, 0xF0, 0x8F } },     // C 911, H 191, S 48 (p2 end of a 7.5e9 stick)
            };
            foreach (object[] c in cases)
            {
                long lba = (long)c[0];
                byte[] got = UsbPlan.Chs(lba), want = (byte[])c[1];
                Expect("CHS of LBA " + lba + " = " + Hex(want, 0, 3), Same(got, want), "got " + Hex(got, 0, 3));
            }
        }

        // ------------------------------------------------ head.bin

        static void Head()
        {
            byte[] h = TestHead();
            Expect("good head accepted", UsbPlan.HeadProblem(h) == null, UsbPlan.HeadProblem(h));
            Expect("head without 55AA at 510 accepted (440..511 ignored)", h[510] != 0x55 && UsbPlan.HeadProblem(h) == null);
            Expect("null head refused", UsbPlan.HeadProblem(null) != null);
            Expect("head one byte short refused", UsbPlan.HeadProblem(new byte[UsbPlan.HeadBytes - 1]) != null);
            byte[] longer = new byte[UsbPlan.HeadBytes + 512]; Array.Copy(h, longer, h.Length);
            Expect("head one sector long refused", UsbPlan.HeadProblem(longer) != null);
            Expect("all-zero head refused", UsbPlan.HeadProblem(new byte[UsbPlan.HeadBytes]) != null);

            byte[] b = TestHead(); b[0x5C] = 2;
            Expect("head with kernel_sector 2 refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[0x63] = 1;
            Expect("head with a high byte in kernel_sector refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[0x64] = 0x80;
            Expect("head with boot_drive 0x80 refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[0x66] = 0x75;
            Expect("head without the drive check NOPs refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[512 + 500] = 3;
            Expect("core.img block list not at LBA 2 refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[512 + 508] = 0; b[512 + 509] = 0;
            Expect("core.img block list of 0 sectors refused", UsbPlan.HeadProblem(b) != null);
            b = TestHead(); b[512 + 508] = 0xFE; b[512 + 509] = 0x07;    // 2046: core.img LBA 1..2047, still fits
            Expect("core.img up to LBA 2047 accepted", UsbPlan.HeadProblem(b) == null);
            b = TestHead(); b[512 + 508] = 0xFF; b[512 + 509] = 0x07;    // 2047: would reach LBA 2048 = p1
            Expect("core.img reaching into p1 refused", UsbPlan.HeadProblem(b) != null);

            byte[] bad = TestHead(); bad[0x5C] = 0;
            Expect("BuildSector0 refuses a bad head", Throws(delegate { UsbPlan.BuildSector0(bad, 1, 16777216); }));
            Expect("BuildSector0 refuses a short head", Throws(delegate { UsbPlan.BuildSector0(new byte[512], 1, 16777216); }));
            Expect("BuildSector0 refuses signature 0", Throws(delegate { UsbPlan.BuildSector0(TestHead(), 0, 16777216); }));
            Expect("BuildSector0 refuses a disk below the minimum", Throws(delegate { UsbPlan.BuildSector0(TestHead(), 1, UsbPlan.MinDiskBytes / 512 - 1); }));
            Expect("BuildSector0 refuses a disk beyond the MBR limit", Throws(delegate { UsbPlan.BuildSector0(TestHead(), 1, 4294967296L + 2048); }));
            Expect("BuildSector0 accepts a disk ending exactly at 2^32 sectors", !Throws(delegate { UsbPlan.BuildSector0(TestHead(), 1, 4294967296L + 2047); }));

            bool nonZero = true; HashSet<uint> seen = new HashSet<uint>();
            for (int i = 0; i < 200; i++) { uint s = UsbPlan.NewDiskSignature(); if (s == 0) nonZero = false; seen.Add(s); }
            Expect("random disk signatures: never 0, not repeating", nonZero && seen.Count >= 195, "distinct " + seen.Count + " of 200");
        }

        // ------------------------------------------------ sector 0, by hand from FINDINGS Q4

        /// <summary>head[0..439] + the 72 bytes given here, written out by hand.</summary>
        static byte[] Expected(byte[] head, byte[] tail72)
        {
            byte[] s = new byte[512];
            Array.Copy(head, 0, s, 0, 440);
            Array.Copy(tail72, 0, s, 440, 72);
            return s;
        }

        static byte[] Tail(byte[] sig4, byte[] entry2)
        {
            List<byte> t = new List<byte>();
            t.AddRange(sig4);
            t.AddRange(new byte[] { 0x00, 0x00 });
            // entry 1: 80 | CHS(2048) 20 21 00 | 0C | CHS(4196351) 35 70 05 | LBA 2048 | count 4194304
            t.AddRange(new byte[] { 0x80, 0x20, 0x21, 0x00, 0x0C, 0x35, 0x70, 0x05, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x40, 0x00 });
            t.AddRange(entry2);
            t.AddRange(new byte[32]);
            t.AddRange(new byte[] { 0x55, 0xAA });
            return t.ToArray();
        }

        static void Sector0()
        {
            byte[] head = TestHead();

            // 8 GiB: 16,777,216 sectors; N = 16,777,216 - 4,196,352 = 12,580,864 = 0x00BFF800; end LBA 16,777,215 has C > 1023.
            Expect("8 GiB: N = 12,580,864", UsbPlan.P2SectorsFor(16777216) == 12580864);
            byte[] want8 = Expected(head, Tail(new byte[] { 0xCD, 0xAB, 0x34, 0x12 },
                new byte[] { 0x00, 0x35, 0x71, 0x05, 0x07, 0xFE, 0xFF, 0xFF, 0x00, 0x08, 0x40, 0x00, 0x00, 0xF8, 0xBF, 0x00 }));
            byte[] got8 = UsbPlan.BuildSector0(head, 0x1234ABCDu, 16777216);
            Expect("8 GiB sector 0 byte for byte", Same(got8, want8), FirstDiff(got8, want8));
            log("      sector0 8GiB sig=1234ABCD sha256=" + Sha(got8));

            // 7.5e9 bytes: 14,648,437 sectors (the last 0.5 dropped); aligned end 7152 * 2048 = 14,647,296; N = 10,450,944 = 0x009F7800;
            // end LBA 14,647,295: C 911, H 191, S 48 -> BF F0 8F.
            Expect("7.5e9: N = 10,450,944", UsbPlan.P2SectorsFor(7500000000L / 512) == 10450944);
            byte[] want75 = Expected(head, Tail(new byte[] { 0x01, 0x00, 0x00, 0x80 },
                new byte[] { 0x00, 0x35, 0x71, 0x05, 0x07, 0xBF, 0xF0, 0x8F, 0x00, 0x08, 0x40, 0x00, 0x00, 0x78, 0x9F, 0x00 }));
            byte[] got75 = UsbPlan.BuildSector0(head, 0x80000001u, 7500000000L / 512);
            Expect("7.5e9 sector 0 byte for byte", Same(got75, want75), FirstDiff(got75, want75));
            log("      sector0 7.5e9 sig=80000001 sha256=" + Sha(got75));

            // The minimum: 7e9 bytes = 13,671,875 sectors; aligned end 13,670,400; N = 9,474,048 = 0x00909000; end LBA 13,670,399:
            // C 850 (0x352), H 240, S 30 -> F0 DE 52.
            Expect("minimum disk: N = 9,474,048", UsbPlan.P2SectorsFor(UsbPlan.MinDiskBytes / 512) == 9474048);
            byte[] wantMin = Expected(head, Tail(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF },
                new byte[] { 0x00, 0x35, 0x71, 0x05, 0x07, 0xF0, 0xDE, 0x52, 0x00, 0x08, 0x40, 0x00, 0x00, 0x90, 0x90, 0x00 }));
            byte[] gotMin = UsbPlan.BuildSector0(head, 0xFFFFFFFFu, UsbPlan.MinDiskBytes / 512);
            Expect("minimum disk sector 0 byte for byte", Same(gotMin, wantMin), FirstDiff(gotMin, wantMin));
            log("      sector0 7e9 sig=FFFFFFFF sha256=" + Sha(gotMin));

            // A size that is not a multiple of 1 MiB gives the same table as the size rounded down.
            byte[] odd = UsbPlan.BuildSector0(head, 0x1234ABCDu, 16777216 + 2047);
            Expect("8 GiB + 2047 sectors: same sector 0 as 8 GiB", Same(odd, want8), FirstDiff(odd, want8));
            Expect("the head is not modified", Same(head, TestHead()));
            Expect("bytes 440..511 of the head are not copied", got8[444] == 0 && got8[445] == 0 && got8[478] == 0 && got8[509] == 0);
        }

        // ------------------------------------------------ ParseSector0

        static void Parse()
        {
            byte[] ours = UsbPlan.BuildSector0(TestHead(), 0xDEADBEEFu, 16777216);
            UsbPlan.StickInfo r = UsbPlan.ParseSector0(ours, 16777216);
            Expect("our sector 0 recognised", r.Ours && r.Reason == null && r.P2Lba == 4196352 && r.P2Sectors == 12580864 &&
                r.DiskSignature == 0xDEADBEEFu && r.P1Active, r.Reason);
            Expect("our sector 0 recognised without a disk size", UsbPlan.ParseSector0(ours, 0).Ours);
            Expect("our sector 0 on a larger disk (p2 not grown) still ours", UsbPlan.ParseSector0(ours, 30000000).Ours);
            r = UsbPlan.ParseSector0(ours, 16000000);
            Expect("p2 beyond the end of the disk: not ours", !r.Ours && r.Code == "beyond-disk" && !string.IsNullOrEmpty(r.Reason));

            foreach (long total in new long[] { 13671875, 14648437, 16777216, 30310400, 60437492, 976773168, 4294967296L + 2047 })
            {
                UsbPlan.StickInfo x = UsbPlan.ParseSector0(UsbPlan.BuildSector0(TestHead(), 7, total), total);
                Expect("round trip on " + total + " sectors", x.Ours && x.P2Sectors == UsbPlan.P2SectorsFor(total));
            }

            byte[] inactive = (byte[])ours.Clone(); inactive[446] = 0;
            r = UsbPlan.ParseSector0(inactive, 0);
            Expect("p1 without the active flag: still ours, P1Active false", r.Ours && !r.P1Active);

            // A typical stick formatted by Windows: one FAT32 LBA partition at 2048 to the end.
            byte[] win = new byte[512];
            win[446 + 4] = 0x0C; PutU32(win, 446 + 8, 2048); PutU32(win, 446 + 12, 15628288); win[510] = 0x55; win[511] = 0xAA;
            r = UsbPlan.ParseSector0(win, 0);
            Expect("foreign MBR (one FAT32 partition): not ours, code p1", !r.Ours && r.Code == "p1" && !string.IsNullOrEmpty(r.Reason));

            byte[] ntfs = (byte[])ours.Clone(); ntfs[446 + 4] = 0x07;
            Expect("p1 of type 0x07: not ours", UsbPlan.ParseSector0(ntfs, 0).Code == "p1");
            byte[] p1size = (byte[])ours.Clone(); PutU32(p1size, 446 + 12, 4194304 + 2048);
            Expect("p1 of another size: not ours", UsbPlan.ParseSector0(p1size, 0).Code == "p1");
            byte[] p1lba = (byte[])ours.Clone(); PutU32(p1lba, 446 + 8, 4096);
            Expect("p1 at LBA 4096: not ours", UsbPlan.ParseSector0(p1lba, 0).Code == "p1");
            byte[] p2type = (byte[])ours.Clone(); p2type[462 + 4] = 0x0C;
            Expect("p2 of type 0x0C: not ours", UsbPlan.ParseSector0(p2type, 0).Code == "p2");
            byte[] p2lba = (byte[])ours.Clone(); PutU32(p2lba, 462 + 8, 4198400);
            Expect("p2 not right after p1: not ours", UsbPlan.ParseSector0(p2lba, 0).Code == "p2");
            byte[] p2none = (byte[])ours.Clone(); for (int i = 462; i < 478; i++) p2none[i] = 0;
            Expect("no p2: not ours", UsbPlan.ParseSector0(p2none, 0).Code == "p2");

            // GPT protective MBR: one entry of type 0xEE from LBA 1 over the whole disk.
            byte[] gpt = new byte[512];
            gpt[446 + 1] = 0x00; gpt[446 + 2] = 0x02; gpt[446 + 4] = 0xEE; gpt[446 + 5] = 0xFF; gpt[446 + 6] = 0xFF; gpt[446 + 7] = 0xFF;
            PutU32(gpt, 446 + 8, 1); PutU32(gpt, 446 + 12, 0xFFFFFFFFu); gpt[510] = 0x55; gpt[511] = 0xAA;
            r = UsbPlan.ParseSector0(gpt, 0);
            Expect("GPT protective MBR: not ours, code gpt", !r.Ours && r.Code == "gpt" && !string.IsNullOrEmpty(r.Reason));
            byte[] hybrid = (byte[])ours.Clone(); hybrid[478 + 4] = 0xEE; PutU32(hybrid, 478 + 8, 1); PutU32(hybrid, 478 + 12, 2047);
            Expect("our table plus an 0xEE entry (hybrid GPT): not ours", UsbPlan.ParseSector0(hybrid, 0).Code == "gpt");

            Expect("empty disk (zeros): not ours, code no-mbr", UsbPlan.ParseSector0(new byte[512], 0).Code == "no-mbr");
            byte[] nosig = (byte[])ours.Clone(); nosig[511] = 0;
            Expect("our table without 55AA: not ours", UsbPlan.ParseSector0(nosig, 0).Code == "no-mbr");
            Expect("short buffer: not ours", UsbPlan.ParseSector0(new byte[100], 0).Code == "short" && UsbPlan.ParseSector0(null, 0).Code == "short");
            byte[] big = new byte[4096]; Array.Copy(ours, big, 512);
            Expect("a 4096-byte read of sector 0 is parsed by its first 512 bytes", UsbPlan.ParseSector0(big, 0).Ours);
        }

        static void PutU32(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        // ------------------------------------------------ write plans

        static UsbPlan.WritePlan Clone(UsbPlan.WritePlan p)
        {
            UsbPlan.WritePlan c = new UsbPlan.WritePlan();
            c.Create = p.Create; c.DiskBytes = p.DiskBytes; c.P2Sectors = p.P2Sectors;
            foreach (UsbPlan.Step s in p.Steps) c.Steps.Add(new UsbPlan.Step(s.Kind, s.Offset, s.Length, s.Writes, s.From, s.SourceOffset));
            return c;
        }

        static int IndexOf(UsbPlan.WritePlan p, UsbPlan.StepKind k)
        {
            for (int i = 0; i < p.Steps.Count; i++) if (p.Steps[i].Kind == k) return i;
            return -1;
        }

        static bool Broken(UsbPlan.WritePlan p) { return UsbPlan.CheckInvariants(p) != null; }

        static void Plans()
        {
            const long P2 = 4196352L * 512;
            UsbPlan.WritePlan c = UsbPlan.CreatePlan(16777216);
            string inv = UsbPlan.CheckInvariants(c);
            Expect("create plan keeps the invariants", inv == null, inv);
            // T-U33: the read-back comes before sector 0, while Windows sees no partition it could mount.
            UsbPlan.StepKind[] order = { UsbPlan.StepKind.LockDismount, UsbPlan.StepKind.ZeroSector0, UsbPlan.StepKind.WriteP1, UsbPlan.StepKind.WriteHeadGap,
                UsbPlan.StepKind.VerifyP1, UsbPlan.StepKind.WriteSector0, UsbPlan.StepKind.UpdateProperties, UsbPlan.StepKind.FormatP2 };
            bool ordered = c.Steps.Count == order.Length;
            for (int i = 0; ordered && i < order.Length; i++) ordered = c.Steps[i].Kind == order[i];
            Expect("create plan: FINDINGS write order", ordered, c.ToString());
            UsbPlan.Step f = c.Steps[IndexOf(c, UsbPlan.StepKind.FormatP2)];
            Expect("create plan: p2 format at 4196352 * 512, N * 512 bytes, to the aligned end", f.Offset == P2 && f.Length == 12580864L * 512 && f.End == 16777216L * 512);
            UsbPlan.Step p1 = c.Steps[IndexOf(c, UsbPlan.StepKind.WriteP1)];
            Expect("create plan: p1 at 1 MiB, 2 GiB", p1.Offset == 1048576 && p1.Length == 2147483648L && p1.End == P2 && p1.From == UsbPlan.Source.P1Image);
            UsbPlan.Step gap = c.Steps[IndexOf(c, UsbPlan.StepKind.WriteHeadGap)];
            Expect("create plan: gap LBA 1..2047 from head[512..]", gap.Offset == 512 && gap.End == 1048576 && gap.SourceOffset == 512 && gap.From == UsbPlan.Source.Head);
            bool beforeP2 = true;
            foreach (UsbPlan.Step s in c.Steps) if (s.Writes && s.Kind != UsbPlan.StepKind.FormatP2 && s.End > P2) beforeP2 = false;
            Expect("create plan: only the format writes at or beyond p2", beforeP2);
            Expect("create plan for an odd size: p2 to the 1 MiB boundary", UsbPlan.CheckInvariants(UsbPlan.CreatePlan(7500000000L / 512)) == null &&
                UsbPlan.CreatePlan(7500000000L / 512).P2Sectors == 10450944);
            Expect("create plan refuses a small disk", Throws(delegate { UsbPlan.CreatePlan(8000000); }));
            Expect("create plan refuses a disk beyond the MBR limit", Throws(delegate { UsbPlan.CreatePlan(5000000000L); }));

            // Broken create plans.
            UsbPlan.WritePlan b = Clone(c); b.Steps[IndexOf(b, UsbPlan.StepKind.WriteP1)].Length += 512;
            Expect("invariant: p1 write one sector into p2 is caught", Broken(b), UsbPlan.CheckInvariants(b));
            b = Clone(c); b.Steps.Insert(2, new UsbPlan.Step(UsbPlan.StepKind.ZeroSector0, P2, 512, true, UsbPlan.Source.Zero, 0));
            Expect("invariant: zeroing the first sector of p2 is caught", Broken(b));
            b = Clone(c); b.Steps[IndexOf(b, UsbPlan.StepKind.FormatP2)].Offset -= 512; b.Steps[IndexOf(b, UsbPlan.StepKind.FormatP2)].Length += 512;
            Expect("invariant: a format starting inside p1 is caught", Broken(b));
            b = Clone(c); b.Steps[IndexOf(b, UsbPlan.StepKind.FormatP2)].Length += 512;
            Expect("invariant: a format beyond the end of the disk is caught", Broken(b));
            b = Clone(c); { int s0 = IndexOf(b, UsbPlan.StepKind.WriteSector0); UsbPlan.Step x = b.Steps[s0]; b.Steps.RemoveAt(s0); b.Steps.Insert(2, x); }
            Expect("invariant: sector 0 before p1 is caught", Broken(b));
            b = Clone(c); b.Steps.RemoveAt(IndexOf(b, UsbPlan.StepKind.ZeroSector0));
            Expect("invariant: create without zeroing LBA 0 first is caught", Broken(b));
            b = Clone(c); b.Steps.RemoveAt(IndexOf(b, UsbPlan.StepKind.LockDismount));
            Expect("invariant: no lock is caught", Broken(b));
            b = Clone(c); { int v = IndexOf(b, UsbPlan.StepKind.VerifyP1); UsbPlan.Step x = b.Steps[v]; b.Steps.RemoveAt(v); b.Steps.Insert(3, x); }
            Expect("invariant: read-back before the gap is written is caught", Broken(b));
            b = Clone(c); { int v = IndexOf(b, UsbPlan.StepKind.VerifyP1); UsbPlan.Step x = b.Steps[v]; b.Steps.RemoveAt(v); b.Steps.Add(x); }
            Expect("invariant: create reading p1 back after the table (the order before T-U33) is caught", Broken(b), UsbPlan.CheckInvariants(b));
            b = Clone(c); b.Steps.RemoveAt(IndexOf(b, UsbPlan.StepKind.VerifyP1));
            Expect("invariant: create without the read-back is caught", Broken(b));
            b = Clone(c); b.Steps.RemoveAt(IndexOf(b, UsbPlan.StepKind.WriteHeadGap));
            Expect("invariant: p1 without the head is caught", Broken(b));

            // Update.
            UsbPlan.StickInfo ours = UsbPlan.ParseSector0(UsbPlan.BuildSector0(TestHead(), 0x11223344u, 16777216), 16777216);
            UsbPlan.WritePlan u = UsbPlan.UpdatePlan(ours);
            inv = UsbPlan.CheckInvariants(u);
            Expect("update plan keeps the invariants", inv == null, inv);
            UsbPlan.StepKind[] uorder = { UsbPlan.StepKind.CheckOurs, UsbPlan.StepKind.LockDismount, UsbPlan.StepKind.WriteP1,
                UsbPlan.StepKind.WriteHeadGap, UsbPlan.StepKind.WriteBootCode, UsbPlan.StepKind.VerifyP1 };
            ordered = u.Steps.Count == uorder.Length;
            for (int i = 0; ordered && i < uorder.Length; i++) ordered = u.Steps[i].Kind == uorder[i];
            Expect("update plan: check, lock p1, p1, gap, boot code, read back (T-U19)", ordered, u.ToString());
            bool untouched = true, tableKept = true;
            foreach (UsbPlan.Step s in u.Steps)
            {
                if (s.Writes && s.End > P2) untouched = false;
                if (s.Writes && s.Offset < 512 && s.End > 440) tableKept = false;
            }
            Expect("update plan: p2 never touched", untouched && IndexOf(u, UsbPlan.StepKind.FormatP2) < 0);
            Expect("update plan: bytes 440..511 kept", tableKept && u.Steps[IndexOf(u, UsbPlan.StepKind.WriteBootCode)].Length == 440);
            UsbPlan.Step ul = u.Steps[1];
            Expect("update plan: only p1 is locked", ul.Offset == 1048576 && ul.Length == 2147483648L);
            Expect("update plan refuses a stick that is not ours", Throws(delegate { UsbPlan.UpdatePlan(UsbPlan.ParseSector0(new byte[512], 0)); }) &&
                Throws(delegate { UsbPlan.UpdatePlan(null); }));

            b = Clone(u); b.Steps.Add(new UsbPlan.Step(UsbPlan.StepKind.FormatP2, P2, 512, true, UsbPlan.Source.ExFat, 0));
            Expect("invariant: format in an update is caught", Broken(b));
            b = Clone(u); b.Steps[IndexOf(b, UsbPlan.StepKind.WriteBootCode)].Length = 512;
            Expect("invariant: update writing the whole sector 0 is caught", Broken(b));
            b = Clone(u); b.Steps.Insert(2, new UsbPlan.Step(UsbPlan.StepKind.WriteSector0, 0, 512, true, UsbPlan.Source.Sector0, 0));
            Expect("invariant: update rewriting the table is caught", Broken(b));
            b = Clone(u); b.Steps.RemoveAt(0);
            Expect("invariant: update without the check first is caught", Broken(b));
            b = Clone(u); b.Steps.RemoveAt(IndexOf(b, UsbPlan.StepKind.WriteBootCode));
            Expect("invariant: update of p1 without the boot code is caught", Broken(b));
            b = Clone(u); { int bc = IndexOf(b, UsbPlan.StepKind.WriteBootCode); UsbPlan.Step x = b.Steps[bc]; b.Steps.RemoveAt(bc); b.Steps.Insert(2, x); }
            Expect("invariant: update writing the boot code before p1 is caught (T-U19)", Broken(b), UsbPlan.CheckInvariants(b));
            b = Clone(u); { int g = IndexOf(b, UsbPlan.StepKind.WriteHeadGap); UsbPlan.Step x = b.Steps[g]; b.Steps.RemoveAt(g); b.Steps.Insert(2, x); }
            Expect("invariant: update writing the gap before p1 is caught (T-U19)", Broken(b), UsbPlan.CheckInvariants(b));
            b = Clone(u); b.Steps[IndexOf(b, UsbPlan.StepKind.WriteP1)].Offset += 512;
            Expect("invariant: p1 shifted by a sector is caught", Broken(b));
            Expect("invariant: empty plan is caught", Broken(new UsbPlan.WritePlan()) && Broken(null));
        }

        // ------------------------------------------------ eligibility

        static DiskInfo Stick(long size)
        {
            DiskInfo d = new DiskInfo();
            d.Number = 7; d.Model = "Test Flash"; d.Serial = "ABC123"; d.Bus = "USB"; d.Size = size; d.SectorSize = 512; d.ProtectionKnown = true;
            return d;
        }

        static UsbPlan.Context Ctx()
        {
            UsbPlan.Context c = new UsbPlan.Context();
            c.TempDisks.Add(0);
            return c;
        }

        static bool Only(UsbPlan.Eligibility e, string code)
        {
            return e.Codes.Count == 1 && e.Codes[0] == code && e.Reasons.Count == 1 && !string.IsNullOrEmpty(e.Reasons[0]) && !e.Ok;
        }

        static void Eligibility()
        {
            UsbPlan.Eligibility e = UsbPlan.Check(Stick(8589934592L), Ctx());
            Expect("8 GiB USB stick: OK, p2 = 12,580,864 sectors", e.Ok && !e.NeedsExtraConfirmation && e.P2Sectors == 12580864 && e.TotalSectors == 16777216,
                string.Join(" | ", e.Reasons.ToArray()));
            e = UsbPlan.Check(Stick(7500000000L), Ctx());
            Expect("7.5e9-byte stick: OK, p2 = 10,450,944 sectors", e.Ok && e.P2Sectors == 10450944);
            e = UsbPlan.Check(Stick(7200000000L), Ctx());
            Expect("7.2e9-byte \"8 GB\" stick: OK", e.Ok);
            e = UsbPlan.Check(Stick(UsbPlan.MinDiskBytes), Ctx());
            Expect("exactly the minimum: OK, p2 = 9,474,048 sectors", e.Ok && e.P2Sectors == 9474048);
            e = UsbPlan.Check(Stick(UsbPlan.MinDiskBytes - 1), Ctx());
            Expect("one byte below the minimum: refused (small)", Only(e, "small") && e.P2Sectors == 0);
            e = UsbPlan.Check(Stick(4000000000L), Ctx());
            Expect("\"4 GB\" stick: refused (small), message names disk 7", Only(e, "small") && e.Reasons[0].Contains("7"));
            e = UsbPlan.Check(Stick(0), Ctx());
            Expect("size unknown (0): refused (small)", Only(e, "small"));

            DiskInfo d = Stick(8589934592L); d.SectorSize = 4096;
            e = UsbPlan.Check(d, Ctx());
            Expect("4096-byte sectors: refused (sector), message names 4096", Only(e, "sector") && e.Reasons[0].Contains("4096") && e.P2Sectors == 0);

            e = UsbPlan.Check(Stick(256000000000L), Ctx());
            Expect("exactly 256 GB: OK, no extra confirmation", e.Ok && !e.NeedsExtraConfirmation && e.ConfirmText == null);
            e = UsbPlan.Check(Stick(500107862016L), Ctx());
            Expect("500 GB USB disk: allowed with extra confirmation", e.Ok && e.NeedsExtraConfirmation && !string.IsNullOrEmpty(e.ConfirmText));
            e = UsbPlan.Check(Stick(2199023255552L), Ctx());
            Expect("2 TiB exactly: allowed with extra confirmation", e.Ok && e.NeedsExtraConfirmation && e.P2Sectors == 4294967296L - 4196352);
            e = UsbPlan.Check(Stick(4000787030016L), Ctx());
            Expect("4 TB USB disk: refused (mbr-limit), no confirmation", Only(e, "mbr-limit") && !e.NeedsExtraConfirmation);

            d = Stick(8589934592L); d.Bus = "SATA";
            e = UsbPlan.Check(d, Ctx());
            Expect("SATA disk: refused (bus), message names SATA", Only(e, "bus") && e.Reasons[0].Contains("SATA"));
            d.Bus = "";
            Expect("unknown bus: refused (bus)", Only(UsbPlan.Check(d, Ctx()), "bus"));
            d.Bus = "SD";
            Expect("SD card reader: refused (bus; no removable flag in DiskInfo)", Only(UsbPlan.Check(d, Ctx()), "bus"));
            d.Bus = "usb";
            Expect("bus compared without case", UsbPlan.Check(d, Ctx()).Ok);

            d = Stick(8589934592L); d.IsSystem = true;
            e = UsbPlan.Check(d, Ctx());
            Expect("system disk: refused (system) with the Protect text", Only(e, "system") && e.Reasons[0] == L.T("err.systemtarget"));
            d = Stick(8589934592L); d.IsBoot = true;
            e = UsbPlan.Check(d, Ctx());
            Expect("boot disk: refused (boot) with the Protect text", Only(e, "boot") && e.Reasons[0] == Protect.Refusal(d));
            d = Stick(8589934592L); d.PageFiles.Add(@"Q:\pagefile.sys");
            e = UsbPlan.Check(d, Ctx());
            Expect("page file disk: refused (pagefile), names the file", Only(e, "pagefile") && e.Reasons[0].Contains(@"Q:\pagefile.sys") && e.Reasons[0] == Protect.Refusal(d));
            d = Stick(8589934592L); d.HoldsProgram = true;
            e = UsbPlan.Check(d, Ctx());
            Expect("program disk: refused (program) with the Protect text", Only(e, "program") && e.Reasons[0] == Protect.Refusal(d));
            d = Stick(8589934592L); d.ProtectionKnown = false;
            e = UsbPlan.Check(d, Ctx());
            Expect("unknown protection: refused (protection-unknown)", Only(e, "protection-unknown") && e.Reasons[0].Contains("7"));

            UsbPlan.Context ct = Ctx(); ct.TempDisks.Add(7);
            e = UsbPlan.Check(Stick(8589934592L), ct);
            Expect("temp folder on the stick: refused (temp)", Only(e, "temp") && e.Reasons[0].Contains("7"));
            ct = Ctx(); ct.TempKnown = false;
            Expect("temp folder disk unknown: refused (temp-unknown)", Only(UsbPlan.Check(Stick(8589934592L), ct), "temp-unknown"));
            ct = Ctx(); ct.ImagePath = @"E:\dd-usb.img.gz"; ct.ImageDisks.Add(7);
            e = UsbPlan.Check(Stick(8589934592L), ct);
            Expect("chosen image on the stick: refused (image), names the file", Only(e, "image") && e.Reasons[0].Contains(@"E:\dd-usb.img.gz"));
            ct = Ctx(); ct.ImagePath = @"E:\dd-usb.img.gz"; ct.ImageDisks.Add(3);
            Expect("chosen image on another disk: OK", UsbPlan.Check(Stick(8589934592L), ct).Ok);
            ct = Ctx(); ct.ImagePath = @"E:\dd-usb.img.gz"; ct.ImageKnown = false;
            Expect("chosen image disk unknown: refused (image-unknown)", Only(UsbPlan.Check(Stick(8589934592L), ct), "image-unknown"));
            ct = Ctx(); ct.ImageDisks.Add(7);
            Expect("image disks without a chosen file are ignored (download)", UsbPlan.Check(Stick(8589934592L), ct).Ok);
            Expect("null context: OK for a plain stick", UsbPlan.Check(Stick(8589934592L), null).Ok);

            d = Stick(4000000000L); d.Bus = "SATA"; d.IsSystem = true; d.IsBoot = true; d.PageFiles.Add(@"C:\pagefile.sys"); d.HoldsProgram = true;
            d.SectorSize = 4096; d.ProtectionKnown = false;
            ct = Ctx(); ct.TempDisks.Add(7); ct.ImagePath = @"C:\x.img"; ct.ImageDisks.Add(7);
            e = UsbPlan.Check(d, ct);
            Expect("every failed rule is listed", string.Join(",", e.Codes.ToArray()) == "bus,protection-unknown,system,boot,pagefile,program,temp,image,sector,small" &&
                e.Reasons.Count == e.Codes.Count, string.Join(",", e.Codes.ToArray()));

            d = Stick(8589934592L);
            VolumeInfo v1 = new VolumeInfo(); v1.Letters = "E:"; v1.Label = "PHOTOS"; v1.FileSystem = "exFAT"; v1.Length = 8000000000L; v1.DiskNumber = 7;
            VolumeInfo v2 = new VolumeInfo(); v2.Letters = ""; v2.Label = ""; v2.FileSystem = ""; v2.Length = 100L * 1024 * 1024; v2.DiskNumber = 7;
            d.Volumes.Add(v1); d.Volumes.Add(v2);
            e = UsbPlan.Check(d, Ctx());
            Expect("volumes listed for the confirmation", e.Ok && e.DataVolumes.Count == 2 && e.DataVolumes[0].Contains("E:") && e.DataVolumes[0].Contains("PHOTOS") &&
                e.DataVolumes[0].Contains("exFAT") && e.DataVolumes[1].Contains(L.T("usb.plan.vol.noletter")) && e.DataVolumes[1].Contains(L.T("usb.plan.vol.nofs")),
                string.Join(" | ", e.DataVolumes.ToArray()));
            log("      " + string.Join(" | ", e.DataVolumes.ToArray()));
        }

        // ------------------------------------------------ strings

        static void Strings()
        {
            string[] keys = { "usb.plan.notusb", "usb.plan.busunknown", "usb.plan.protunknown", "usb.plan.tempunknown", "usb.plan.temptarget",
                "usb.plan.imageunknown", "usb.plan.imagetarget", "usb.plan.sector", "usb.plan.toosmall", "usb.plan.mbrlimit", "usb.plan.large",
                "usb.plan.vol.noletter", "usb.plan.vol.label", "usb.plan.vol.nofs", "usb.plan.volume", "usb.plan.head.size", "usb.plan.head.bootcode",
                "usb.plan.head.core", "usb.plan.sigzero", "usb.plan.badsize", "usb.plan.notours.short", "usb.plan.notours.nombr", "usb.plan.notours.gpt",
                "usb.plan.notours.p1", "usb.plan.notours.p2", "usb.plan.notours.beyond" };
            string bad = null;
            foreach (string k in keys)
            {
                string[] v = L.All(k);
                if (v.Length != 2 || string.IsNullOrEmpty(v[0]) || string.IsNullOrEmpty(v[1])) { bad = k + " missing"; break; }
                bool cyr = false;
                foreach (char ch in v[1]) if (ch >= '\u0400' && ch <= '\u04FF') cyr = true;
                if (!cyr && k != "usb.plan.vol.label" && k != "usb.plan.volume") { bad = k + " has no Russian text"; break; }
                try { string.Format(v[0], 1, 2, 3); string.Format(v[1], 1, 2, 3); }
                catch (FormatException) { bad = k + " bad format"; break; }
            }
            Expect("usb.plan strings: English and Russian for every key", bad == null, bad);

            bool ru = L.Ru;
            L.Ru = true;
            DiskInfo d = Stick(4000000000L); d.Bus = "SATA";
            UsbPlan.Eligibility e = UsbPlan.Check(d, Ctx());
            bool cyrillic = e.Reasons.Count == 2;
            foreach (string r in e.Reasons) { bool c = false; foreach (char ch in r) if (ch >= '\u0400' && ch <= '\u04FF') c = true; cyrillic &= c; }
            L.Ru = ru;
            Expect("reasons in Russian when the language is Russian", cyrillic, string.Join(" | ", e.Reasons.ToArray()));
        }
    }
}
#endif
