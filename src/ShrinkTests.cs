#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>T-S01, test builds only: the shrink planner, the tables it writes, runlists, record fixups, the image metadata.</summary>
    internal static class ShrinkTests
    {
        /// <summary>shrink-info &lt;disk image file&gt; [target bytes]: what the planner sees in a file that holds a disk, and its plan.</summary>
        public static int Info(string path, long target, Action<string> log)
        {
            using (DiskSource src = DiskSource.OpenFile(path))
            {
                ShrinkSource s = ShrinkSource.Of(src);
                log("style " + s.Style + " sector " + s.Sector + " size " + s.DiskSize + " problem '" + s.Problem + "' used " + s.UsedData);
                foreach (SrcPart p in s.Parts)
                    log("part #" + p.Index + " slot " + p.Slot + " " + p.Start + "+" + p.Length + " " + p.Kind + " ntfs " + p.Ntfs + " refusal '" + p.Refusal +
                        "' cs " + p.Cs + " clusters " + p.Clusters + " last " + p.LastUsed + " used " + p.Used + " min " + p.MinLength + " canshrink " + p.CanShrink);
                if (target > 0)
                {
                    ShrinkPlan sp = ShrinkPlanner.Plan(s, target);
                    log("plan " + sp.Describe().Replace("\n", "\n     "));
                    if (sp.Message.Length > 0) log("message " + sp.Message);
                    log("moveBytes " + sp.MoveBytes);
                }
            }
            return 0;
        }

        const long MiB = 1L << 20, GiB = 1L << 30;
        const int S = 512;
        static string failed;
        static Action<string> logf;

        static void Expect(string name, bool ok) { Expect(name, ok, null); }

        static void Expect(string name, bool ok, string detail)
        {
            logf((ok ? "ok    " : "FAIL  ") + name);
            if (!ok)
            {
                if (!string.IsNullOrEmpty(detail)) logf(detail);
                if (failed == null) failed = "selftest FAILED: " + name;
            }
        }

        static ShrinkSource Src(TableStyle style, long size)
        {
            ShrinkSource s = new ShrinkSource();
            s.Style = style; s.DiskSize = size; s.Sector = S;
            s.GptEntryBytes = style == TableStyle.Gpt ? 128 * 128 : 0;
            return s;
        }

        /// <summary>A partition; used/last (bytes, from its start) below 0: not NTFS (kind is its file system).</summary>
        static SrcPart Part(ShrinkSource s, int index, long start, long len, string kind, long used, long last)
        {
            SrcPart p = new SrcPart();
            p.Index = index; p.Slot = index - 1; p.Start = start; p.Length = len; p.Kind = kind;
            if (kind == "NTFS")
            {
                p.Ntfs = true; p.Bps = S; p.Cs = 4096; p.Clusters = (len / S - 1) * S / 4096;
                if (used >= 0) { p.Used = used / 4096; p.LastUsed = last / 4096 - 1; }
            }
            else p.Refusal = kind == "BitLocker" ? "bitlocker" : "notntfs";
            s.Parts.Add(p);
            return p;
        }

        /// <summary>The layout the owner reported: a 477 GB Windows disk (EFI, MSR, C: 382 GB used, recovery).</summary>
        static ShrinkSource Owner(long lastUsed)
        {
            long size = 512110190592L;              // 1 000 215 216 sectors: "477 GB"
            ShrinkSource s = Src(TableStyle.Gpt, size);
            long recEnd = ((size / S - 34) * S) / MiB * MiB, recStart = recEnd - 750 * MiB;
            Part(s, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(s, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            SrcPart c = Part(s, 3, 117 * MiB, recStart - 117 * MiB, "NTFS", 382 * GiB, lastUsed);
            c.Name = "C:";
            Part(s, 4, recStart, 750 * MiB, "NTFS", 600 * MiB, 700 * MiB);
            return s;
        }

        /// <summary>Checks that hold for every plan that changes the layout.</summary>
        static string Sane(ShrinkPlan p)
        {
            ShrinkSource s = p.Source;
            long usable = s.Style == TableStyle.Gpt ? (p.TargetSize / S - 1 - (s.GptEntryBytes + S - 1) / S) * S : p.TargetSize / S * S;
            long prevEnd = 0;
            if (p.Parts.Count != s.Parts.Count) return "parts " + p.Parts.Count;
            for (int i = 0; i < p.Parts.Count; i++)
            {
                PlacedPart x = p.Parts[i];
                if (x.P != s.Parts[i]) return "order";
                if (x.NewStart < prevEnd) return "overlap at #" + x.P.Index;
                if (x.NewStart > x.P.Start) return "#" + x.P.Index + " moved up the disk";
                if (x.P.Start % MiB == 0 && x.NewStart % MiB != 0) return "#" + x.P.Index + " not aligned";
                if (x.NewLength > x.P.Length) return "#" + x.P.Index + " grew";
                if (x.Shrunk && (!x.P.CanShrink || x.NewLength < x.P.MinLength)) return "#" + x.P.Index + " shrunk below its minimum";
                if (x.Shrunk && NtfsVolume.ClustersFor(x.NewLength, x.P.Bps, x.P.Cs) <= x.P.LastUsed) return "#" + x.P.Index + " cuts a used cluster";
                if (x.NewLength % S != 0 || x.NewStart % S != 0) return "#" + x.P.Index + " not in whole sectors";
                prevEnd = x.NewStart + x.NewLength;
            }
            if (prevEnd > usable) return "ends at " + prevEnd + " past the usable end " + usable;
            return null;
        }

        static void Planner()
        {
            // The owner's report: 477 GB disk, C: 382 GB used, target 466 GB. Data in the first 400 GB of C: no data needs moving.
            long target = 500107862016L;            // "466 GB"
            ShrinkSource o = Owner(400 * GiB);
            ShrinkPlan p = ShrinkPlanner.Plan(o, target);
            Expect("owner 477 -> 466 GB: shrink", p.Outcome == ShrinkOutcome.Shrink, p.Describe());
            Expect("owner: layout sane", Sane(p) == null, Sane(p));
            Expect("owner: only C: shrinks", p.Outcome == ShrinkOutcome.Shrink && p.ShrunkParts.Count == 1 && p.ShrunkParts[0].P.Name == "C:");
            Expect("owner: EFI and MSR stay", p.Parts.Count == 4 && !p.Parts[0].Moved && !p.Parts[1].Moved && !p.Parts[2].Moved);
            Expect("owner: recovery moves up, keeps its size", p.Parts.Count == 4 && p.Parts[3].Moved && p.Parts[3].NewLength == 750 * MiB);
            long usable = (target / S - 34) * S;
            Expect("owner: C: takes all the room (less than 1 MiB left)", p.Parts.Count == 4 && usable - (p.Parts[3].NewStart + p.Parts[3].NewLength) < MiB);
            Expect("owner: data and minimum", p.UsedData > 382 * GiB && p.UsedData < 384 * GiB && p.MinDisk > 400 * GiB && p.MinDisk < 410 * GiB, p.Describe());
            Expect("owner: the line", p.SizeLine().Contains(Fmt.Size(p.UsedData)) && p.SizeLine().Contains(Fmt.Size(p.MinDisk)));
            // Exact boundary: the minimum itself fits, one sector less does not.
            ShrinkPlan at = ShrinkPlanner.Plan(o, p.MinDisk), below = ShrinkPlanner.Plan(o, p.MinDisk - S);
            Expect("boundary: target = minimum fits", at.Outcome == ShrinkOutcome.Shrink && Sane(at) == null, at.Describe());
            Expect("boundary: one sector less is refused", below.Outcome == ShrinkOutcome.Refused, below.Describe());
            Expect("boundary: C: at its minimum", at.Parts.Count == 4 && at.Parts[2].NewLength == o.Parts[2].MinLength);
            // Margin: highest used cluster + 1 GiB + 1 % + the backup boot sector, whole MiB.
            SrcPart c = o.Parts[2];
            long need = 400 * GiB;
            Expect("margin: 1 GiB + 1 %", c.MinLength == ShrinkPlanner.AlignUp(need + GiB + need / 100 + S, MiB), c.MinLength.ToString());
            // Same disk as the source or bigger: nothing changes (today's behaviour).
            Expect("target = source: full copy", ShrinkPlanner.Plan(o, o.DiskSize).Outcome == ShrinkOutcome.Full);
            Expect("target > source: full copy", ShrinkPlanner.Plan(o, o.DiskSize + GiB).Outcome == ShrinkOutcome.Full);

            // Case 4: the data of C: reaches 470 GB. The message names C: and the MB to shrink it by; shrunk by that, it fits.
            ShrinkSource late = Owner(470 * GiB);
            ShrinkPlan m = ShrinkPlanner.Plan(late, target);
            Expect("data near the end: refused, case move", m.Outcome == ShrinkOutcome.Refused && m.Case == "move", m.Describe());
            Expect("data near the end: message names C: and MB", m.Message.Contains("C:") && m.MoveBytes > 0 && m.Message.Contains((m.MoveBytes / MiB).ToString()), m.Message);
            if (m.MoveBytes > 0)
            {
                // What Windows leaves after "Shrink Volume" by that much: C: smaller, its data anywhere inside it.
                ShrinkSource after = Owner(470 * GiB);
                SrcPart ac = after.Parts[2];
                ac.Length -= m.MoveBytes;
                ac.Clusters = (ac.Length / S - 1) * S / 4096;
                ac.LastUsed = ac.Clusters - 1;
                ShrinkPlan again = ShrinkPlanner.Plan(after, target);
                Expect("data near the end: after Windows shrinks C: by N the copy fits", again.Outcome != ShrinkOutcome.Refused && (again.Parts.Count == 0 || Sane(again) == null), again.Describe());
                ac.Length += MiB; ac.Clusters = (ac.Length / S - 1) * S / 4096; ac.LastUsed = ac.Clusters - 1;
                ShrinkPlan less = ShrinkPlanner.Plan(after, target);
                Expect("data near the end: 1 MiB less than N would not do", less.Outcome == ShrinkOutcome.Refused, less.Describe());
            }
            // The Windows-like disk of the VHD test: EFI, MSR, C: (3377 MB, 305 MB used, data up to 900 MB), recovery NTFS that is
            // read without a snapshot (a guard refusal: it moves, it never shrinks).
            ShrinkSource w = Src(TableStyle.Gpt, 4096 * MiB);
            Part(w, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(w, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(w, 3, 117 * MiB, 3377 * MiB, "NTFS", 305 * MiB, 900 * MiB).Name = "C:";
            Part(w, 4, 3494 * MiB, 601 * MiB, "NTFS", 500 * MiB, 580 * MiB).Refusal = "unguarded";
            ShrinkPlan wp = ShrinkPlanner.Plan(w, 5000 * MiB);
            Expect("windows layout: min is above the data", wp.Outcome == ShrinkOutcome.Full && wp.MinDisk > wp.UsedData && wp.MinDisk > 2 * GiB, wp.Describe());
            // Between the data and the minimum, and the data cannot move far enough: the size is named, the recovery partition is not.
            ShrinkPlan ws = ShrinkPlanner.Plan(w, 1536 * MiB);
            Expect("windows layout, target between data and minimum: refused, case small", ws.Outcome == ShrinkOutcome.Refused && ws.Case == "small", ws.Describe() + "\n" + ws.Message);
            Expect("small: the message names the needed size", ws.Message.Contains(Fmt.Size(ws.MinDisk)) && ws.MinDisk > 1536 * MiB, ws.Message);
            Expect("small: the unguarded recovery partition is not blamed", !ws.Message.Contains("#4") && !ws.Message.Contains(L.T("shrink.why.unguarded")), ws.Message);
            Expect("small: no move advice", ws.MoveBytes == 0);
            // Close to the minimum: Windows moving the data of C: down makes it fit: an exact positive size.
            ShrinkPlan wm = ShrinkPlanner.Plan(w, 2560 * MiB);
            Expect("windows layout, data near the end of C:: refused, case move", wm.Outcome == ShrinkOutcome.Refused && wm.Case == "move", wm.Describe() + "\n" + wm.Message);
            Expect("move: positive MB, less than C:, named in the message", wm.MoveBytes > 0 && wm.MoveBytes < w.Parts[2].Length && wm.Message.Contains((wm.MoveBytes / MiB).ToString()) && !wm.Message.Contains("#4"), wm.Message);
            // The minimum itself, and a little more: the copy shrinks C: and packs the recovery partition behind it.
            ShrinkPlan wf = ShrinkPlanner.Plan(w, ws.MinDisk + 8 * MiB);
            Expect("windows layout, target = minimum + a little: shrink", wf.Outcome == ShrinkOutcome.Shrink && Sane(wf) == null, wf.Describe());
            Expect("windows layout: C: shrinks, recovery follows it unchanged in size", wf.Outcome == ShrinkOutcome.Shrink && wf.ShrunkParts.Count == 1 && wf.Parts[3].Moved && !wf.Parts[3].Shrunk &&
                wf.Parts[3].NewStart == wf.Parts[2].NewStart + wf.Parts[2].NewLength && wf.Parts[3].NewLength == 601 * MiB, wf.Describe());
            // A guarded volume that would have to shrink for the fit is the one named: here the recovery volume has room to give.
            ShrinkSource wg = Src(TableStyle.Gpt, 4096 * MiB);
            Part(wg, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(wg, 2, 101 * MiB, 1000 * MiB, "NTFS", 100 * MiB, 200 * MiB).Name = "C:";
            Part(wg, 3, 1101 * MiB, 2900 * MiB, "NTFS", 100 * MiB, 200 * MiB).Refusal = "unguarded";
            ShrinkPlan wb = ShrinkPlanner.Plan(wg, 3000 * MiB);
            Expect("a guarded volume that must shrink for the fit is blamed", wb.Outcome == ShrinkOutcome.Refused && wb.Case == "block" && wb.Message.Contains("#3") && wb.Message.Contains(L.T("shrink.why.unguarded")), wb.Describe() + "\n" + wb.Message);
            // Case 5: less room than data.
            ShrinkPlan d = ShrinkPlanner.Plan(o, 300 * GiB);
            Expect("target below the data: refused, case data", d.Outcome == ShrinkOutcome.Refused && d.Case == "data" && d.Message.Contains(Fmt.Size(d.UsedData)), d.Describe());
        }

        // T-S02: what the "Shrink C:" button does with the answer of MSFT_Partition.GetSupportedSize.
        static void Button()
        {
            long size = 400 * GiB, need = 11444 * MiB, head = VolumeShrink.Headroom;
            ShrinkDecision d = VolumeShrink.Decide(size, 100 * GiB, size, need);
            Expect("button: the need and the headroom", d.Can && d.By == need + head && d.NewSize == size - need - head && d.CanFree == 300 * GiB, d.NewSize.ToString());
            d = VolumeShrink.Decide(size, size - need - MiB, size, need);
            Expect("button: no room for the headroom: exactly the need", d.Can && d.By == need, d.By.ToString());
            d = VolumeShrink.Decide(size, size - need, size, need);
            Expect("button: the minimum is exactly the need", d.Can && d.NewSize == size - need, d.NewSize.ToString());
            d = VolumeShrink.Decide(size + 512, size + 512 - need, size + 512, need);
            Expect("button: a minimum off the MiB grid", d.Can && d.NewSize == size + 512 - need && d.By >= need, d.NewSize.ToString());
            d = VolumeShrink.Decide(size, size - need + 512, size, need);
            Expect("button: one sector short: cannot, says what can be freed", !d.Can && d.CanFree == need - 512 && d.Needed == need, d.CanFree.ToString());
            Expect("button: unknown minimum, nothing needed, more than the volume: cannot",
                !VolumeShrink.Decide(size, 0, size, need).Can && !VolumeShrink.Decide(size, GiB, size, 0).Can && !VolumeShrink.Decide(size, GiB, size, size).Can);
            // After a resize by what the button offers the plan must fit, even when Windows leaves the data right up to the new end.
            ShrinkSource late = Owner(470 * GiB);
            long target = 500107862016L;
            ShrinkPlan m = ShrinkPlanner.Plan(late, target);
            SrcPart c = late.Parts[2];
            d = VolumeShrink.Decide(c.Length, 100 * GiB, c.Length, m.MoveBytes);
            c.Length = d.NewSize; c.Clusters = (c.Length / 512 - 1) * 512 / 4096; c.LastUsed = c.Clusters - 1;
            ShrinkPlan again = ShrinkPlanner.Plan(late, target);
            Expect("button: after the resize the copy fits", d.Can && again.Outcome != ShrinkOutcome.Refused, again.Describe());
        }

        static void Layouts()
        {
            // MBR: C: is the last partition; no backup table at the end.
            ShrinkSource m = Src(TableStyle.Mbr, 200 * GiB);
            Part(m, 1, MiB, 500 * MiB, "NTFS", 300 * MiB, 400 * MiB);
            Part(m, 2, 501 * MiB, 200 * GiB - 502 * MiB, "NTFS", 50 * GiB, 60 * GiB).Name = "C:";
            ShrinkPlan p = ShrinkPlanner.Plan(m, 100 * GiB);
            Expect("MBR: C: shrinks to the end of the disk", p.Outcome == ShrinkOutcome.Shrink && Sane(p) == null && p.Parts[1].Shrunk && p.Parts[1].NewStart + p.Parts[1].NewLength == 100 * GiB, p.Describe());
            Expect("MBR: the small system partition keeps its size", p.Parts.Count == 2 && !p.Parts[0].Shrunk);
            Expect("MBR: minimum without a backup table", p.MinDisk == m.Parts[1].Start + m.Parts[1].MinLength, p.MinDisk.ToString());

            // Several NTFS volumes: C: and D: both have to shrink; the bigger one gives first, the recovery partition is left alone.
            ShrinkSource g = Src(TableStyle.Gpt, 1000 * GiB);
            Part(g, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(g, 2, 101 * MiB, 500 * GiB, "NTFS", 100 * GiB, 120 * GiB).Name = "C:";
            Part(g, 3, 101 * MiB + 500 * GiB, 400 * GiB, "NTFS", 200 * GiB, 250 * GiB).Name = "D:";
            Part(g, 4, 101 * MiB + 900 * GiB, GiB, "NTFS", 500 * MiB, 900 * MiB);
            ShrinkPlan a = ShrinkPlanner.Plan(g, 700 * GiB);
            Expect("two volumes, target 700 GB: only C: shrinks", a.Outcome == ShrinkOutcome.Shrink && Sane(a) == null && a.ShrunkParts.Count == 1 && a.ShrunkParts[0].P.Name == "C:", a.Describe());
            ShrinkPlan b = ShrinkPlanner.Plan(g, 400 * GiB);
            Expect("two volumes, target 400 GB: C: to its minimum, then D:", b.Outcome == ShrinkOutcome.Shrink && Sane(b) == null && b.ShrunkParts.Count == 2 && b.Parts[1].NewLength == g.Parts[1].MinLength, b.Describe());
            Expect("two volumes: recovery keeps its size and moves", b.Parts.Count == 4 && !b.Parts[3].Shrunk && b.Parts[3].Moved);

            // A partition that cannot shrink (BitLocker) blocks: the message names it and why.
            ShrinkSource k = Src(TableStyle.Gpt, 1000 * GiB);
            Part(k, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(k, 2, 101 * MiB, 300 * GiB, "NTFS", 50 * GiB, 60 * GiB).Name = "C:";
            Part(k, 3, 101 * MiB + 300 * GiB, 600 * GiB, "BitLocker", -1, -1).Name = "E:";
            ShrinkPlan kb = ShrinkPlanner.Plan(k, 651 * GiB);   // above the data, below data + the margins of C:
            Expect("non-NTFS blocks: refused, case block, names E: and BitLocker", kb.Outcome == ShrinkOutcome.Refused && kb.Case == "block" && kb.Message.Contains("E:") && kb.Message.Contains(L.T("shrink.why.bitlocker")), kb.Describe() + "\n" + kb.Message);
            Expect("non-NTFS counts in full as data", kb.UsedData >= 650 * GiB);
            // ... but it is fine when the NTFS volume alone gives enough.
            ShrinkPlan kk = ShrinkPlanner.Plan(k, 700 * GiB);
            Expect("non-NTFS after C:: moved whole behind the shrunk C:", kk.Outcome == ShrinkOutcome.Shrink && Sane(kk) == null && kk.Parts[2].Moved && !kk.Parts[2].Shrunk, kk.Describe());

            // An NTFS volume that may not shrink (dirty): named with its reason.
            ShrinkSource dv = Src(TableStyle.Gpt, 500 * GiB);
            SrcPart dc = Part(dv, 1, MiB, 499 * GiB, "NTFS", 10 * GiB, 20 * GiB);
            dc.Name = "C:"; dc.Refusal = "dirty";
            ShrinkPlan dp = ShrinkPlanner.Plan(dv, 400 * GiB);
            Expect("dirty volume: refused with the reason", dp.Outcome == ShrinkOutcome.Refused && dp.Case == "block" && dp.Message.Contains(L.T("shrink.why.dirty")), dp.Message);

            // Unallocated space at the end of the source: a smaller target that holds every partition where it is.
            ShrinkSource u = Src(TableStyle.Gpt, 1000 * GiB);
            Part(u, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(u, 2, 101 * MiB, 300 * GiB, "NTFS", 250 * GiB, 299 * GiB);
            ShrinkPlan up = ShrinkPlanner.Plan(u, 400 * GiB);
            Expect("unallocated tail: fits as it is, nothing moves", up.Outcome == ShrinkOutcome.Fit && Sane(up) == null && !up.Parts[1].Moved && !up.Parts[1].Shrunk, up.Describe());

            // An extended partition: no rebuilt table; a target that needs one is refused with the reason.
            ShrinkSource x = Src(TableStyle.Mbr, 100 * GiB);
            Part(x, 1, MiB, 99 * GiB, "NTFS", 10 * GiB, 11 * GiB);
            x.Problem = "extended";
            ShrinkPlan xp = ShrinkPlanner.Plan(x, 50 * GiB);
            Expect("extended partition: refused, case table", xp.Outcome == ShrinkOutcome.Refused && xp.Case == "table" && xp.Message.Contains(L.T("shrink.table.extended")), xp.Message);

            // An image of an older version: no metadata, only a target as big as its disk.
            ShrinkPlan old = ShrinkPlanner.ForImage("model=x\n", 100 * GiB, 90 * GiB);
            Expect("image without layout lines: refused, case noinfo", old.Outcome == ShrinkOutcome.Refused && old.Case == "noinfo");
            Expect("image without layout lines, same size: full", ShrinkPlanner.ForImage("", 100 * GiB, 100 * GiB).Outcome == ShrinkOutcome.Full);

            // The image metadata carries the source exactly: the same plan from it.
            ShrinkSource o = Owner(400 * GiB);
            ShrinkPlan direct = ShrinkPlanner.Plan(o, 500107862016L), fromMeta = ShrinkPlanner.ForImage("model=x\n" + o.ToMeta(), o.DiskSize, 500107862016L);
            Expect("metadata round trip gives the same plan", direct.Describe() == fromMeta.Describe(), direct.Describe() + "\n" + fromMeta.Describe());
        }

        // ---- tables ----

        static void Put64(byte[] b, int o, long v) { Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, o, 8); }
        static void Put32(byte[] b, int o, uint v) { Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, o, 4); }

        /// <summary>The first MiB of a GPT disk of the given size with these partitions ({ start, length } bytes), valid CRCs.</summary>
        static byte[] GptHead(long size, long[][] parts, Guid[] types, out byte[] backup)
        {
            byte[] f = new byte[(int)MiB];
            f[446 + 4] = 0xEE; Put32(f, 446 + 8, 1); f[510] = 0x55; f[511] = 0xAA;
            byte[] sig = System.Text.Encoding.ASCII.GetBytes("EFI PART");
            Buffer.BlockCopy(sig, 0, f, S, 8);
            Put32(f, S + 8, 0x00010000); Put32(f, S + 12, 92); Put64(f, S + 40, 34); Put64(f, S + 72, 2);
            Put32(f, S + 80, 128); Put32(f, S + 84, 128);
            byte[] ent = new byte[128 * 128];
            for (int i = 0; i < parts.Length; i++)
            {
                Buffer.BlockCopy(types[i].ToByteArray(), 0, ent, i * 128, 16);
                Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, ent, i * 128 + 16, 16);
                Put64(ent, i * 128 + 32, parts[i][0] / S); Put64(ent, i * 128 + 40, (parts[i][0] + parts[i][1]) / S - 1);
            }
            long T = size / S;
            return PartitionPlan.MakeGpt(f, f.Length, S, ent, Guid.NewGuid().ToByteArray(), T, 32, T - 34, 92, out backup);
        }

        /// <summary>Parses a target made of the plan's first chunk and backup table.</summary>
        static DiskLayout Target(PartitionPlan pp, long size)
        {
            return PartLayout.Parse(delegate(long off, int count)
            {
                byte[] b = new byte[count];
                if (off + count <= pp.FinalFirst.Length) Buffer.BlockCopy(pp.FinalFirst, (int)off, b, 0, count);
                else if (pp.FinalBackup != null && off >= pp.BackupOffset && off + count <= pp.BackupOffset + pp.FinalBackup.Length)
                    Buffer.BlockCopy(pp.FinalBackup, (int)(off - pp.BackupOffset), b, 0, count);
                return b;
            }, size, S, S);
        }

        static void Tables()
        {
            long size = 200 * GiB;
            long[][] parts = { new long[] { MiB, 100 * MiB }, new long[] { 101 * MiB, 16 * MiB }, new long[] { 117 * MiB, 190 * GiB }, new long[] { 117 * MiB + 190 * GiB, 750 * MiB } };
            Guid[] types = { PartLayout.GuidEfi, PartLayout.GuidMsr, PartLayout.GuidBasicData, PartLayout.GuidRecovery };
            byte[] bk;
            byte[] head = GptHead(size, parts, types, out bk);
            ShrinkSource s = Src(TableStyle.Gpt, size);
            Part(s, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(s, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(s, 3, 117 * MiB, 190 * GiB, "NTFS", 30 * GiB, 40 * GiB);
            Part(s, 4, 117 * MiB + 190 * GiB, 750 * MiB, "NTFS", 500 * MiB, 600 * MiB);
            long target = 120 * GiB;
            ShrinkPlan sp = ShrinkPlanner.Plan(s, target);
            Expect("table: plan", sp.Outcome == ShrinkOutcome.Shrink && Sane(sp) == null, sp.Describe());
            PartitionPlan pp = null;
            try { pp = ShrinkTable.Build(head, head.Length, S, sp, target); }
            catch (Exception e) { Expect("table: GPT built", false, e.Message); return; }
            DiskLayout l = Target(pp, target);
            Expect("table: GPT valid on the smaller disk (both copies, CRCs)", l.Style == TableStyle.Gpt && l.GptPrimaryOk && l.GptBackupOk && !l.HasErrors, l.Summary());
            bool same = l.Partitions.Count == 4;
            for (int i = 0; same && i < 4; i++)
                same = l.Partitions[i].Start == sp.Parts[i].NewStart && l.Partitions[i].Length == sp.Parts[i].NewLength && l.Partitions[i].TypeGuid == types[i];
            Expect("table: entries where the plan puts them, types kept", same, l.Summary());
            Expect("table: backup GPT at the new end", pp.BackupOffset == (target / S - 33) * S && pp.FinalBackup.Length == 33 * S);
            Expect("table: data dropped from C: on, partitions moved", pp.DropFrom == 117 * MiB && pp.Moves.Count == 2 && pp.Moves[0][1] - pp.Moves[0][0] == sp.Parts[2].NewLength && pp.Moves[1][2] == sp.Parts[3].NewStart - sp.Parts[3].P.Start);
            // A table that is not the planned one is refused.
            ShrinkSource s2 = Src(TableStyle.Gpt, size);
            Part(s2, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(s2, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(s2, 3, 117 * MiB, 190 * GiB - MiB, "NTFS", 30 * GiB, 40 * GiB);
            Part(s2, 4, 117 * MiB + 190 * GiB, 750 * MiB, "NTFS", 500 * MiB, 600 * MiB);
            bool refused = false;
            try { ShrinkTable.Build(head, head.Length, S, ShrinkPlanner.Plan(s2, target), target); }
            catch (IOException) { refused = true; }
            Expect("table: another layout than planned is refused", refused);
            refused = false;
            try { ShrinkTable.Build(head, head.Length, S, sp, target + MiB); }
            catch (IOException) { refused = true; }
            Expect("table: another target size than planned is refused", refused);

            // MBR: C: shrinks, the recovery partition after it moves; the other entries stay as they were.
            byte[] mbr = new byte[(int)MiB];
            mbr[510] = 0x55; mbr[511] = 0xAA; Put32(mbr, 440, 0x12345678);
            long[][] mp = { new long[] { MiB, 100 * GiB }, new long[] { MiB + 100 * GiB, 600 * MiB } };
            byte[] mt = { 0x07, 0x27 };
            for (int i = 0; i < 2; i++) { mbr[446 + i * 16 + 4] = mt[i]; Put32(mbr, 446 + i * 16 + 8, (uint)(mp[i][0] / S)); Put32(mbr, 446 + i * 16 + 12, (uint)(mp[i][1] / S)); }
            mbr[446] = 0x80;
            ShrinkSource ms = Src(TableStyle.Mbr, 101 * GiB);
            Part(ms, 1, MiB, 100 * GiB, "NTFS", 10 * GiB, 20 * GiB).Name = "C:";
            Part(ms, 2, MiB + 100 * GiB, 600 * MiB, "NTFS", 400 * MiB, 500 * MiB);
            ShrinkPlan msp = ShrinkPlanner.Plan(ms, 50 * GiB);
            try
            {
                PartitionPlan mpp = ShrinkTable.Build(mbr, mbr.Length, S, msp, 50 * GiB);
                DiskLayout ml = Target(mpp, 50 * GiB);
                Expect("MBR table: valid, entries moved and shrunk", ml.Style == TableStyle.Mbr && !ml.HasErrors && ml.Partitions.Count == 2 &&
                    ml.Partitions[0].Length == msp.Parts[0].NewLength && ml.Partitions[1].Start == msp.Parts[1].NewStart && ml.Partitions[1].MbrType == 0x27 && ml.Partitions[0].Active && ml.MbrSignature == 0x12345678, ml.Summary());
                Expect("MBR table: no backup", mpp.FinalBackup == null);
            }
            catch (Exception e) { Expect("MBR table built", false, e.Message); }
        }

        // ---- T-S03: what the copy writes where, with unallocated gaps in the source ----

        /// <summary>
        /// Runs the whole source through the plan in 1 MiB chunks as the engine does (PartitionPlan.Step, as DiskTarget.Put) and checks
        /// every write: nothing at or past the target's end (nor on its backup GPT), partition bytes exactly at their new place, gap
        /// bytes never on a partition's new place. Returns null when all holds; gapBytes: source bytes between or after the partitions
        /// (not the head before the first one) that were written.
        /// </summary>
        static string CopyMap(ShrinkPlan sp, PartitionPlan pp, out long gapBytes)
        {
            gapBytes = 0;
            ShrinkSource s = sp.Source;
            long end = pp.FinalBackup != null ? pp.BackupOffset : sp.TargetSize;
            long[] got = new long[sp.Parts.Count];
            for (long off = 0; off < s.DiskSize; off += MiB)
            {
                long o = off, stop = Math.Min(off + MiB, s.DiskSize);
                while (o < stop)
                {
                    long delta; bool drop;
                    long e = pp.Step(o, stop, out delta, out drop);
                    if (e <= o) return "no progress at " + o;
                    // A step is uniform (one shift, or dropped): for the accounting below it is cut at every partition boundary.
                    foreach (SrcPart q in s.Parts)
                    {
                        if (q.Start > o && q.Start < e) e = q.Start;
                        if (q.End > o && q.End < e) e = q.End;
                    }
                    if (!drop)
                    {
                        long dst = o + delta, n = e - o;
                        if (dst < 0 || dst + n > end) return "write of source " + o + " lands at " + dst + "+" + n + ", the target ends at " + end;
                        PlacedPart own = null;
                        foreach (PlacedPart p in sp.Parts) if (o >= p.P.Start && o < p.P.End) own = p;
                        if (own != null)
                        {
                            if (e > own.P.End) return "a step crosses the end of #" + own.P.Index;
                            if (e > own.P.Start + own.NewLength) return "source " + o + " written past the new length of #" + own.P.Index;
                            if (dst != o - own.P.Start + own.NewStart) return "source " + o + " of #" + own.P.Index + " lands at " + dst;
                            got[sp.Parts.IndexOf(own)] += n;
                        }
                        else
                        {
                            if (o >= sp.Parts[0].P.Start) gapBytes += n;       // the head of the disk is not a gap
                            foreach (PlacedPart p in sp.Parts)
                                if (dst < p.NewStart + p.NewLength && dst + n > p.NewStart) return "gap at source " + o + " written over #" + p.P.Index + " at " + dst;
                        }
                    }
                    o = e;
                }
            }
            for (int i = 0; i < sp.Parts.Count; i++)
            {
                PlacedPart p = sp.Parts[i];
                if (got[i] != Math.Min(p.P.Length, p.NewLength)) return "#" + p.P.Index + ": " + got[i] + " bytes written, " + Math.Min(p.P.Length, p.NewLength) + " expected";
            }
            return null;
        }

        /// <summary>Builds the table of the source's own partitions (GPT) and the copy plan for the target, or returns the error.</summary>
        static PartitionPlan GapTable(ShrinkSource s, ShrinkPlan sp, long target, out string err)
        {
            err = null;
            long[][] parts = new long[s.Parts.Count][];
            Guid[] types = new Guid[s.Parts.Count];
            for (int i = 0; i < s.Parts.Count; i++)
            {
                parts[i] = new long[] { s.Parts[i].Start, s.Parts[i].Length };
                types[i] = PartLayout.GuidBasicData;
            }
            byte[] bk;
            byte[] head = GptHead(s.DiskSize, parts, types, out bk);
            try { return ShrinkTable.Build(head, head.Length, S, sp, target); }
            catch (Exception e) { err = e.Message; return null; }
        }

        static void Gaps()
        {
            // The owner's VHD (T-S03): 8 GiB, C: shrunk by Windows, then ~4 GiB unallocated, recovery near the end; target 4 GiB.
            // The recovery partition moves right behind C:, into what was the gap; the gap itself lies past the target's end.
            long size = 8L * GiB, target = 4L * GiB;
            ShrinkSource a = Src(TableStyle.Gpt, size);
            Part(a, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(a, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(a, 3, 122683392, 3473932288L, "NTFS", 1500 * MiB, 2 * GiB).Name = "C:";
            Part(a, 4, 7958691840L, 630194176, "NTFS", 500 * MiB, 580 * MiB);
            ShrinkPlan ap = ShrinkPlanner.Plan(a, target);
            Expect("gap before a moved partition: plan as in the owner's log (#4 7958691840 -> 3596615680, others stay)", ap.Outcome == ShrinkOutcome.Shrink && Sane(ap) == null &&
                ap.Parts.Count == 4 && ap.Parts[3].NewStart == 3596615680L && !ap.Parts[2].Moved && !ap.Parts[2].Shrunk && !ap.Parts[1].Moved, ap.Describe());
            string err;
            PartitionPlan app = GapTable(a, ap, target, out err);
            Expect("gap before a moved partition: table built", app != null, err);
            if (app != null)
            {
                long gap;
                string bad = CopyMap(ap, app, out gap);
                Expect("gap before a moved partition: 1:1 copy stops at the end of C:", app.DropFrom == 3596615680L, app.DropFrom.ToString());
                Expect("gap before a moved partition: nothing past the end, recovery intact at its new place", bad == null, bad);
                Expect("gap before a moved partition: no byte of the gap written", gap == 0, gap.ToString());
            }

            // A gap after a moved partition: C: keeps its place; then a gap, the recovery partition, a second gap, a data partition,
            // the unallocated tail. Both move down behind C:; neither gap is copied.
            ShrinkSource b = Src(TableStyle.Gpt, size);
            Part(b, 1, MiB, 100 * MiB, "FAT32", -1, -1);
            Part(b, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(b, 3, 117 * MiB, 3000 * MiB, "NTFS", 1000 * MiB, 1500 * MiB).Name = "C:";
            Part(b, 4, 3617 * MiB, 600 * MiB, "NTFS", 400 * MiB, 500 * MiB);
            Part(b, 5, 6265 * MiB, 200 * MiB, "FAT32", -1, -1);
            long tb = 5L * GiB;
            ShrinkPlan bp = ShrinkPlanner.Plan(b, tb);
            Expect("gap after a moved partition: plan moves #4 and #5, C: stays", bp.Outcome == ShrinkOutcome.Shrink && Sane(bp) == null && bp.Parts.Count == 5 &&
                !bp.Parts[2].Moved && !bp.Parts[2].Shrunk && bp.Parts[3].NewStart == 3117 * MiB && bp.Parts[4].NewStart == 3717 * MiB, bp.Describe());
            PartitionPlan bpp = GapTable(b, bp, tb, out err);
            Expect("gap after a moved partition: table built", bpp != null, err);
            if (bpp != null)
            {
                long gap;
                string bad = CopyMap(bp, bpp, out gap);
                Expect("gap after a moved partition: every write inside the target, partitions where planned", bad == null, bad);
                Expect("gap after a moved partition: no byte of either gap written", gap == 0 && bpp.DropFrom == 3117 * MiB, gap + " " + bpp.DropFrom);
            }

            // A gap that fits below the end: an alignment gap of 64 KiB between EFI and MSR, before anything changes. The planner
            // packs every partition after the first one, so only a gap that alignment keeps (MSR stays at its MiB boundary) is left;
            // it is copied where it is (1:1, below every moved partition). C: shrinks; the gap after it is not copied.
            ShrinkSource c = Src(TableStyle.Gpt, size);
            Part(c, 1, MiB, 100 * MiB - 64 * 1024, "FAT32", -1, -1);
            Part(c, 2, 101 * MiB, 16 * MiB, "MSR", -1, -1);
            Part(c, 3, 117 * MiB, 6000 * MiB, "NTFS", 1000 * MiB, 1500 * MiB).Name = "C:";
            Part(c, 4, 7000 * MiB, 600 * MiB, "NTFS", 400 * MiB, 500 * MiB);
            long tc = 4L * GiB;
            ShrinkPlan cp = ShrinkPlanner.Plan(c, tc);
            Expect("gap below the end: plan shrinks C:, moves #4", cp.Outcome == ShrinkOutcome.Shrink && Sane(cp) == null && cp.Parts[2].Shrunk && cp.Parts[3].Moved && !cp.Parts[1].Moved, cp.Describe());
            PartitionPlan cpp = GapTable(c, cp, tc, out err);
            Expect("gap below the end: table built", cpp != null, err);
            if (cpp != null)
            {
                long gap;
                string bad = CopyMap(cp, cpp, out gap);
                Expect("gap below the end: every write inside the target, partitions where planned", bad == null, bad);
                Expect("gap below the end: the alignment gap before MSR copied as it is, nothing after the MSR", cpp.DropFrom == 117 * MiB && gap == 64 * 1024, gap + " " + cpp.DropFrom);
            }

            // The same through an image's metadata (restore): the same plan and the same copy.
            ShrinkPlan im = ShrinkPlanner.ForImage("model=x\n" + a.ToMeta(), a.DiskSize, target);
            PartitionPlan ipp = im.Outcome == ShrinkOutcome.Shrink ? GapTable(a, im, target, out err) : null;
            long ig;
            Expect("gap, restore from an image: same plan, same copy", ipp != null && im.Describe() == ap.Describe() && ipp.DropFrom == 3596615680L && CopyMap(im, ipp, out ig) == null && ig == 0, im.Describe());
        }

        static void Records()
        {
            List<NtfsRun> runs = new List<NtfsRun>();
            runs.Add(new NtfsRun(0, 786432, 16)); runs.Add(new NtfsRun(16, 100, 3000000)); runs.Add(new NtfsRun(3000016, -1, 70000));
            runs.Add(new NtfsRun(3070016, 5000000000L, 1)); runs.Add(new NtfsRun(3070017, 7, 255));
            byte[] enc = NtfsVolume.EncodeRuns(runs);
            List<NtfsRun> back = NtfsVolume.DecodeRuns(enc, 0, enc.Length, 0);
            bool same = back.Count == runs.Count;
            for (int i = 0; same && i < runs.Count; i++) same = back[i].Vcn == runs[i].Vcn && back[i].Lcn == runs[i].Lcn && back[i].Len == runs[i].Len;
            Expect("runlist: encode and decode (negative deltas, holes, 5-byte LCN)", same);
            List<NtfsRun> hole = new List<NtfsRun>();
            hole.Add(new NtfsRun(0, -1, 0x7FFF));
            byte[] h = NtfsVolume.EncodeRuns(hole);
            Expect("runlist: one hole of 32767 clusters is 02 FF 7F 00", h.Length == 4 && h[0] == 0x02 && h[1] == 0xFF && h[2] == 0x7F && h[3] == 0);
            hole[0] = new NtfsRun(0, -1, 0x8000);
            h = NtfsVolume.EncodeRuns(hole);
            Expect("runlist: 32768 needs three bytes (positive)", h.Length == 5 && h[0] == 0x03 && h[3] == 0);

            byte[] rec = new byte[1024];
            System.Text.Encoding.ASCII.GetBytes("FILE").CopyTo(rec, 0);
            rec[4] = 48; rec[6] = 3; rec[48] = 7;
            new Random(5).NextBytes(rec);
            System.Text.Encoding.ASCII.GetBytes("FILE").CopyTo(rec, 0);
            rec[4] = 48; rec[5] = 0; rec[6] = 3; rec[7] = 0; rec[48] = 7; rec[49] = 0;
            byte[] orig = (byte[])rec.Clone();
            NtfsVolume.Fix(rec, 1024);
            bool marked = rec[510] == 8 && rec[511] == 0 && rec[1022] == 8 && rec[1023] == 0;
            bool undone = NtfsVolume.Unfix(rec, 1024);
            bool equal = true;
            for (int i = 0; i < 1024; i++) if (i < 48 || i > 53) { if (rec[i] != orig[i]) equal = false; }
            Expect("record: update sequence written and undone", marked && undone && equal);
            rec[510] ^= 1;
            NtfsVolume.Fix(rec, 1024); rec[1022] ^= 1;
            Expect("record: a torn sector fails the check", !NtfsVolume.Unfix(rec, 1024));
        }

        public static int Run(Action<string> log)
        {
            logf = log;
            failed = null;
            long keep = ShrinkPlanner.MarginFixed;
            ShrinkPlanner.MarginFixed = GiB;
            try
            {
                Planner();
                Button();
                Layouts();
                Tables();
                Gaps();
                Records();
            }
            catch (Exception e) { Expect("no exception", false, e.ToString()); }
            finally { ShrinkPlanner.MarginFixed = keep; }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
    }
}
#endif
