#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Img = DiskDuplicator.PartLayoutTests.Img;
using GP = DiskDuplicator.PartLayoutTests.GP;

namespace DiskDuplicator
{
    /// <summary>Test builds only (T16): capabilities, planner, Dry Run and Safety on synthetic layouts (PartLayoutTests' images). No disk is opened.</summary>
    internal static class PartPlanTests
    {
        const long MiB = PartSize.MiB, GiB = PartSize.GiB, TiB = PartSize.TiB;
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok) { Expect(name, ok, null); }

        static void Expect(string name, bool ok, string detail)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok)
            {
                if (!string.IsNullOrEmpty(detail)) log(detail);
                if (failed == null) failed = "selftest FAILED: " + name;
            }
        }

        // ------------------------------------------------ layouts and contexts

        static DiskLayout Parse(Img m) { return PartLayoutTests.Parse(m); }

        static DiskContext Ctx(DiskLayout l)
        {
            DiskContext c = DiskContext.Of(l, null, null);
            c.SystemLetter = "C:"; c.ProgramLetter = "P:";
            return c;
        }

        static DiskInfo Disk(DiskLayout l, int number, string serial)
        {
            DiskInfo d = new DiskInfo();
            d.Number = number; d.Model = "Test Disk"; d.Serial = serial; d.Bus = "USB"; d.Size = l.DiskSize; d.SectorSize = l.LogicalSector;
            d.ProtectionKnown = true;       // T18: every query behind the protection flags succeeded
            return d;
        }

        static VolumeInfo Vol(PartEntry p, string letters, string fs, string label)
        {
            VolumeInfo v = new VolumeInfo();
            v.Name = @"\\?\Volume{" + Guid.NewGuid() + @"}\"; v.Offset = p.Start; v.Length = p.Length; v.Letters = letters; v.FileSystem = fs; v.Label = label;
            v.SingleExtent = true;
            return v;
        }

        /// <summary>Everything Safety needs is known and fine: identity, state, health 100 %, not protected.</summary>
        static DiskContext Full(DiskLayout l)
        {
            DiskContext c = Ctx(l);
            c.Disk = Disk(l, 3, "T123");
            foreach (PartEntry p in l.Partitions) if (p.Valid && !p.IsExtended) c.Disk.Volumes.Add(Vol(p, "", "NTFS", ""));
            c.Health = new HealthReport();
            c.Health.Status = 0; c.Health.Score = 100;
            c.StateKnown = true;
            c.OtherSignatures = new List<string>();       // T18: the other disks are known, none has the same signature
            return c;
        }

        /// <summary>GPT 1 GiB: NTFS 1..101 MiB, the rest free.</summary>
        static Img GptOneImg()
        {
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "data", 1));
            Img m = PartLayoutTests.Gpt(GiB, 512, ps);
            PartLayoutTests.PutFs(m, 2048L * 512, FsKind.Ntfs);
            return m;
        }

        /// <summary>GPT 1 GiB: NTFS 1..101 MiB and NTFS (101 + gap)..(201 + gap) MiB.</summary>
        static Img GptTwoImg(int gapMiB, FsKind fs2)
        {
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "one", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, (ulong)(101 + gapMiB) * 2048, (ulong)(201 + gapMiB) * 2048 - 1, "two", 2));
            Img m = PartLayoutTests.Gpt(GiB, 512, ps);
            PartLayoutTests.PutFs(m, 2048L * 512, FsKind.Ntfs);
            PartLayoutTests.PutFs(m, (long)ps[1].First * 512, fs2);
            return m;
        }

        /// <summary>MBR 128 MiB with n primaries of 10 MiB from 1 MiB (NTFS), the rest free.</summary>
        static Img MbrPrimaries(int n)
        {
            List<uint[]> e = new List<uint[]>();
            for (int i = 0; i < n; i++) e.Add(PartLayoutTests.E(i == 0 ? 0x80u : 0u, 0x07, (uint)(2048 + i * 20480), 20480));
            Img m = PartLayoutTests.Mbr(128 * MiB, 512, e.ToArray());
            for (int i = 0; i < n; i++) PartLayoutTests.PutFs(m, (2048L + i * 20480) * 512, FsKind.Ntfs);
            return m;
        }

        static OpCheck Find(List<OpCheck> list, OpKind k)
        {
            foreach (OpCheck c in list) if (c.Op == k) return c;
            return null;
        }

        static bool Refused(OpCheck c, string code) { return c != null && !c.Allowed && c.Code == code && c.Risk == Risk.Forbidden; }
        static bool Allowed(OpCheck c, Risk r) { return c != null && c.Allowed && c.Risk == r && c.Code == "ok"; }
        static string Show(OpCheck c) { return c == null ? "null" : c.ToString(); }

        static string ShowAll(List<OpCheck> list)
        {
            List<string> s = new List<string>();
            foreach (OpCheck c in list) s.Add(c.ToString());
            return string.Join("\n", s.ToArray());
        }

        static string Snapshot(DiskLayout l) { return l.Summary() + "|" + l.ComputeFingerprint(); }

        // ------------------------------------------------ the tests

        public static int Run(Action<string> logger)
        {
            log = logger;
            failed = null;
            Stopwatch total = Stopwatch.StartNew();
            try
            {
                Features();
                Matrix();
                NamedCapabilities();
                Protected();
                MbrRules();
                RawDisk();
                Damaged();
                Queue();
                ExtendRules();
                ShrinkRules();
                FormatRules();
                LettersAndLabels();
                ActiveAndHidden();
                SizeParsing();
                Big16TB();
                FreeRecompute();
                DryRunCases();
                SafetyCases();
                StageOps();
                T18();
            }
            catch (Exception e)
            {
                Expect("no exception in the self-test: " + e.GetType().Name + ": " + e.Message, false, e.StackTrace);
            }
            log("plan-selftest: " + total.ElapsedMilliseconds + " ms");
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void Features()
        {
            bool any = false;
            foreach (OpKind k in Enum.GetValues(typeof(OpKind))) if (PartFeatures.Enabled(k)) any = true;
            Expect("feature flags: writing is off for every operation in this version", !any);
        }

        static void Matrix()
        {
            DiskLayout baseL = Parse(GptOneImg());
            Array kinds = Enum.GetValues(typeof(PartKind)), fss = Enum.GetValues(typeof(FsKind));
            foreach (PartKind k in kinds)
            {
                int bad = 0;
                string first = null;
                foreach (FsKind f in fss)
                {
                    DiskLayout l = baseL.Clone();
                    l.Partitions[0].Kind = k; l.Partitions[0].Fs = f;
                    List<OpCheck> caps = Capabilities.For(Ctx(l), l.Partitions[0]);
                    bool w = k == PartKind.BasicData && (FsRules.IsWindowsFs(f) || f == FsKind.Raw || f == FsKind.UnknownData);
                    Dictionary<OpKind, bool> want = new Dictionary<OpKind, bool>();
                    want[OpKind.DeletePartition] = w;
                    want[OpKind.Format] = w;
                    want[OpKind.Shrink] = w && f == FsKind.Ntfs;
                    want[OpKind.Extend] = w && (f == FsKind.Ntfs || f == FsKind.ReFS);
                    want[OpKind.SetLabel] = w && FsRules.IsWindowsFs(f);
                    want[OpKind.SetLetter] = w;
                    want[OpKind.RemoveLetter] = w;     // letters unknown without DiskInfo
                    want[OpKind.SetActive] = false;    // GPT
                    want[OpKind.Hide] = w;
                    want[OpKind.Unhide] = false;       // not hidden
                    foreach (OpKind s in new OpKind[] { OpKind.Move, OpKind.Merge, OpKind.Split, OpKind.CopyPartition, OpKind.ExtendFromNeighbour }) want[s] = false;
                    foreach (KeyValuePair<OpKind, bool> kv in want)
                    {
                        OpCheck c = Find(caps, kv.Key);
                        if (c == null || c.Allowed != kv.Value || (!c.Allowed && c.Risk != Risk.Forbidden))
                        {
                            bad++;
                            if (first == null) first = k + "/" + f + " " + kv.Key + ": expected " + (kv.Value ? "allowed" : "refused") + ", got " + Show(c);
                        }
                    }
                }
                Expect("capability matrix: kind " + k + " x " + fss.Length + " file systems", bad == 0, first);
            }
        }

        static void NamedCapabilities()
        {
            DiskLayout w = Parse(PartLayoutTests.Windows(256 * GiB, 512));
            List<OpCheck> efi = Capabilities.For(Ctx(w), w.Partitions[0]);
            Expect("EFI: delete forbidden (part.protected-kind)", Refused(Find(efi, OpKind.DeletePartition), "part.protected-kind"), ShowAll(efi));
            Expect("MSR, recovery: format forbidden", Refused(Find(Capabilities.For(Ctx(w), w.Partitions[1]), OpKind.Format), "part.protected-kind") &&
                Refused(Find(Capabilities.For(Ctx(w), w.Partitions[3]), OpKind.Format), "part.protected-kind"));

            DiskLayout l = Parse(GptOneImg());
            List<OpCheck> caps = Capabilities.For(Ctx(l), l.Partitions[0]);
            Expect("NTFS: shrink allowed (Elevated), extend allowed, delete Critical, label Low", Allowed(Find(caps, OpKind.Shrink), Risk.Elevated) &&
                Allowed(Find(caps, OpKind.Extend), Risk.Elevated) && Allowed(Find(caps, OpKind.DeletePartition), Risk.Critical) && Allowed(Find(caps, OpKind.SetLabel), Risk.Low), ShowAll(caps));

            DiskLayout f = l.Clone();
            f.Partitions[0].Fs = FsKind.Fat32;
            caps = Capabilities.For(Ctx(f), f.Partitions[0]);
            Expect("FAT32: shrink refused (fs.shrink-unsupported), extend refused (fs.extend-unsupported)",
                Refused(Find(caps, OpKind.Shrink), "fs.shrink-unsupported") && Refused(Find(caps, OpKind.Extend), "fs.extend-unsupported"), ShowAll(caps));

            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidLinuxData, 2048, 101 * 2048 - 1, "linux", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 101 * 2048, 201 * 2048 - 1, "ext4 in basic data", 2));
            Img m = PartLayoutTests.Gpt(GiB, 512, ps);
            PartLayoutTests.PutFs(m, 2048L * 512, FsKind.Ext4);
            PartLayoutTests.PutFs(m, 101L * 2048 * 512, FsKind.Ext4);
            DiskLayout x = Parse(m);
            bool allLinux = true, allExt = true, allBl = true;
            foreach (OpCheck c in Capabilities.For(Ctx(x), x.Partitions[0])) if (c.Allowed) allLinux = false;
            foreach (OpCheck c in Capabilities.For(Ctx(x), x.Partitions[1])) if (c.Allowed || (c.Code != "fs.read-only" && c.Code != "stage.not-available")) allExt = false;
            Expect("ext4 on a Linux partition: every operation refused", x.Partitions[0].Fs == FsKind.Ext4 && allLinux);
            Expect("ext4 in a basic data partition: every operation refused (fs.read-only)", x.Partitions[1].Fs == FsKind.Ext4 && allExt);
            // T18 (M1): a BitLocker partition makes the whole disk read-only, so the code is now disk.foreign-container (was fs.read-only).
            List<GP> bps = new List<GP>();
            bps.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "bitlocker", 1));
            Img bm = PartLayoutTests.Gpt(GiB, 512, bps);
            PartLayoutTests.PutFs(bm, 2048L * 512, FsKind.BitLocker);
            DiskLayout bx = Parse(bm);
            foreach (OpCheck c in Capabilities.For(Ctx(bx), bx.Partitions[0])) if (c.Allowed || (c.Code != "disk.foreign-container" && c.Code != "stage.not-available")) allBl = false;
            Expect("BitLocker: every operation refused (disk.foreign-container since T18)", bx.Partitions[0].Fs == FsKind.BitLocker && allBl);

            List<GP> dyn = new List<GP>();
            dyn.Add(new GP(PartLayout.GuidLdmMeta, 2048, 4095, "", 1));
            dyn.Add(new GP(PartLayout.GuidBasicData, 4096, 100000, "", 2));
            DiskLayout d = Parse(PartLayoutTests.Gpt(GiB, 512, dyn));
            List<OpCheck> dc = Capabilities.For(Ctx(d), d.Partitions[1]);
            Expect("dynamic disk: everything read-only (disk.dynamic)", Refused(Find(dc, OpKind.DeletePartition), "disk.dynamic") &&
                Refused(Find(Capabilities.For(Ctx(d), d.Free[0]), OpKind.CreatePartition), "disk.dynamic"), ShowAll(dc));

            DiskContext ro = Ctx(l);
            ro.ReadOnly = true;
            Expect("read-only disk: delete refused (disk.read-only)", Refused(Find(Capabilities.For(ro, l.Partitions[0]), OpKind.DeletePartition), "disk.read-only"));
            DiskContext busy = Ctx(l);
            busy.JobRunning = true;
            Expect("job running: create refused (disk.job-running)", Refused(Find(Capabilities.For(busy, l.Free[0]), OpKind.CreatePartition), "disk.job-running"));
        }

        static void Protected()
        {
            DiskLayout w = Parse(PartLayoutTests.Windows(256 * GiB, 512));
            PartEntry efi = w.Partitions[0], c = w.Partitions[2], rec = w.Partitions[3];
            DiskContext ctx = Ctx(w);
            ctx.Disk = Disk(w, 0, "SYS1");
            ctx.Disk.IsSystem = true; ctx.Disk.IsBoot = true;
            ctx.Disk.Volumes.Add(Vol(efi, "", "FAT32", ""));
            ctx.Disk.Volumes.Add(Vol(c, "C:", "NTFS", "Windows"));
            ctx.Disk.Volumes.Add(Vol(rec, "", "NTFS", ""));
            List<OpCheck> caps = Capabilities.For(ctx, c);
            Expect("system volume (offset match, C:): delete/format/shrink/letter refused (volume.system)",
                Refused(Find(caps, OpKind.DeletePartition), "volume.system") && Refused(Find(caps, OpKind.Format), "volume.system") &&
                Refused(Find(caps, OpKind.Shrink), "volume.system") && Refused(Find(caps, OpKind.SetLetter), "volume.system") &&
                Refused(Find(caps, OpKind.RemoveLetter), "volume.system"), ShowAll(caps));
            Expect("system volume: label still allowed (Low)", Allowed(Find(caps, OpKind.SetLabel), Risk.Low), ShowAll(caps));
            Expect("system disk: EFI refused as protected kind", Refused(Find(Capabilities.For(ctx, efi), OpKind.DeletePartition), "part.protected-kind"));
            ctx.SystemLetter = "";
            Expect("system letter unknown: the volume still counts as system", Refused(Find(Capabilities.For(ctx, c), OpKind.DeletePartition), "volume.system"));
            ctx.SystemLetter = "Q:";
            Expect("system letter on no volume of this disk: every volume counts as system", Refused(Find(Capabilities.For(ctx, c), OpKind.DeletePartition), "volume.system"));

            DiskLayout m = Parse(MbrPrimaries(3));
            DiskContext mc = Ctx(m);
            mc.Disk = Disk(m, 1, "DATA1");
            mc.Disk.Volumes.Add(Vol(m.Partitions[0], "D:", "NTFS", ""));
            mc.Disk.Volumes.Add(Vol(m.Partitions[1], "E:", "NTFS", ""));
            mc.Disk.Volumes.Add(Vol(m.Partitions[2], "F:", "NTFS", ""));
            mc.Disk.PageFiles.Add(@"E:\pagefile.sys");
            Expect("page file on E: (second volume): only that one refused (volume.pagefile)",
                Allowed(Find(Capabilities.For(mc, m.Partitions[0]), OpKind.DeletePartition), Risk.Critical) &&
                Refused(Find(Capabilities.For(mc, m.Partitions[1]), OpKind.DeletePartition), "volume.pagefile") &&
                Allowed(Find(Capabilities.For(mc, m.Partitions[2]), OpKind.DeletePartition), Risk.Critical));
            mc.Disk.PageFiles.Clear();
            mc.Disk.HoldsProgram = true; mc.ProgramLetter = "F:";
            Expect("program on F:: that volume refused (volume.program)", Refused(Find(Capabilities.For(mc, m.Partitions[2]), OpKind.Shrink), "volume.program") &&
                Allowed(Find(Capabilities.For(mc, m.Partitions[1]), OpKind.Shrink), Risk.Elevated));
            mc.Disk.HoldsProgram = false;
            mc.Disk.IsBoot = true;
            Expect("boot disk: the active MBR partition refused (volume.boot)", m.Partitions[0].Active && Refused(Find(Capabilities.For(mc, m.Partitions[0]), OpKind.Format), "volume.boot") &&
                Refused(Find(Capabilities.For(mc, m.Partitions[1]), OpKind.SetActive), "active.boot-disk"));
        }

        static void MbrRules()
        {
            DiskLayout four = Parse(MbrPrimaries(4));
            Expect("MBR 4 primaries: one free span after them", four.Partitions.Count == 4 && four.Free.Count == 1 && !four.HasErrors, four.Summary());
            DiskContext ctx = Ctx(four);
            Expect("MBR: a 5th primary refused (mbr.primary-limit)", Refused(Find(Capabilities.For(ctx, four.Free[0]), OpKind.CreatePartition), "mbr.primary-limit"));
            PartPlan plan = new PartPlan(ctx);
            Expect("MBR: planner refuses the 5th primary and queues nothing", Refused(plan.Add(PartOp.CreateIn(four.Free[0], 10 * MiB)), "mbr.primary-limit") && plan.Ops.Count == 0);

            DiskLayout ext = Parse(PartLayoutTests.MbrExtended());
            FreeSpan inside = null, outside = null;
            foreach (FreeSpan f in ext.Free) if (f.InsideExtended) inside = f; else outside = f;
            plan = new PartPlan(Ctx(ext));
            OpCheck a = plan.Add(PartOp.CreateIn(inside, 10 * MiB));
            OpCheck b = plan.Add(PartOp.CreateIn(outside, 0));
            DiskLayout after = plan.After.Layout;
            int logicals = 0;
            bool numbered = true;
            foreach (PartEntry p in after.Partitions) if (p.IsLogical) { if (p.Index != 5 + logicals) numbered = false; logicals++; }
            PartEntry nl = plan.After.FindAt(inside.AlignedStart);
            Expect("MBR extended: logical in the container + primary after it, logicals renumbered 5..8",
                Allowed(a, Risk.Low) && Allowed(b, Risk.Low) && logicals == 4 && numbered && nl != null && nl.IsLogical && nl.EbrLba == inside.AlignedStart / 512 - 1 &&
                PartGeometry.Primaries(after) == 3, after.Summary());

            long tb3 = 3000L * 1000 * 1000 * 1000;
            DiskLayout big = Parse(PartLayoutTests.Mbr(tb3, 512));
            Expect("MBR on 3 TB: free space ends at 2^32 sectors", big.Free.Count == 1 && big.Free[0].AlignedStart + big.Free[0].AlignedLength == (1L << 32) * 512, big.Summary());
            plan = new PartPlan(Ctx(big));
            OpCheck across = plan.Add(PartOp.Create((1L << 32) * 512 - MiB, 2 * MiB));
            Expect("MBR: a partition across 2 TiB refused (mbr.over-2tib)", Refused(across, "mbr.over-2tib"), Show(across));
            Expect("MBR: 1 TiB below the limit allowed", Allowed(plan.Add(PartOp.CreateIn(big.Free[0], TiB)), Risk.Low));
            Expect("MBR: up to exactly 2 TiB allowed (the rest of the space)", Allowed(plan.Add(PartOp.CreateIn(plan.After.Layout.Free[0], 0)), Risk.Low) &&
                plan.After.Layout.Partitions[1].End == (1L << 32) * 512);

            Img e = PartLayoutTests.Mbr(128 * MiB, 512, PartLayoutTests.E(0, 0x0F, 2048, 40960));
            PartLayoutTests.Ebr(e, 2048, 0, 0, 0, 0, 0);
            DiskLayout empty = Parse(e);
            Expect("MBR: empty extended container can be deleted (Low)", !empty.HasErrors && Allowed(Find(Capabilities.For(Ctx(empty), empty.Partitions[0]), OpKind.DeletePartition), Risk.Low), empty.Summary());
            Expect("MBR: extended container with logicals cannot", Refused(Find(Capabilities.For(Ctx(ext), ext.Partitions[1]), OpKind.DeletePartition), "part.extended-not-empty"));
            Expect("MBR: extended container cannot be formatted", Refused(Find(Capabilities.For(Ctx(ext), ext.Partitions[1]), OpKind.Format), "part.extended"));
        }

        static void RawDisk()
        {
            DiskLayout raw = Parse(new Img(128 * MiB, 512));
            DiskContext ctx = Ctx(raw);
            List<OpCheck> disk = Capabilities.ForDisk(ctx);
            Expect("RAW: initialise allowed (Critical), conversions refused (stage)", Allowed(Find(disk, OpKind.InitializeDisk), Risk.Critical) &&
                Refused(Find(disk, OpKind.ConvertGptToMbr), "stage.not-available") && Refused(Find(disk, OpKind.ConvertMbrToGpt), "stage.not-available"), ShowAll(disk));
            Expect("RAW: create refused (disk.not-initialized)", Refused(Find(Capabilities.For(ctx, raw.Free[0]), OpKind.CreatePartition), "disk.not-initialized"));
            PartPlan plan = new PartPlan(ctx);
            Expect("RAW: initialise needs GPT or MBR (init.style)", Refused(plan.Add(PartOp.Initialize(TableStyle.Unknown)), "init.style"));
            OpCheck i = plan.Add(PartOp.Initialize(TableStyle.Gpt));
            DiskLayout a = plan.After.Layout;
            long end = (raw.SectorCount - 33) * 512;
            Expect("RAW -> GPT: style, usable range 34.., one free span 1 MiB..end of usable", Allowed(i, Risk.Critical) && a.Style == TableStyle.Gpt && a.FirstUsableLba == 34 &&
                a.LastUsableLba == raw.SectorCount - 34 && a.Free.Count == 1 && a.Free[0].AlignedStart == MiB && a.Free[0].AlignedStart + a.Free[0].AlignedLength == end, a.Summary());
            OpCheck c = plan.Add(PartOp.CreateIn(a.Free[0], 0));
            PartEntry np = plan.After.Layout.Partitions.Count == 1 ? plan.After.Layout.Partitions[0] : null;
            OpCheck f = np != null ? plan.Add(PartOp.FormatAs(np, FsKind.ExFat, 0, "USB")) : null;
            Expect("RAW -> GPT -> create all -> exFAT: allowed, new partition formatted at Low risk, total Critical",
                Allowed(c, Risk.Low) && Allowed(f, Risk.Low) && plan.TotalRisk == Risk.Critical && plan.After.Layout.Partitions[0].Fs == FsKind.ExFat, Show(f));
            Expect("base RAW layout untouched", raw.Style == TableStyle.Raw && raw.Partitions.Count == 0);

            DiskLayout mbr = Parse(MbrPrimaries(1));
            Expect("initialise on an MBR disk refused (init.not-raw)", Refused(Find(Capabilities.ForDisk(Ctx(mbr)), OpKind.InitializeDisk), "init.not-raw"));
            Img sf = new Img(64 * MiB, 512);
            PartLayoutTests.PutFs(sf, 0, FsKind.Ntfs);
            DiskLayout super = Parse(sf);
            Expect("superfloppy: initialise refused (init.has-data since T18; was disk.superfloppy)", Refused(Find(Capabilities.ForDisk(Ctx(super)), OpKind.InitializeDisk), "init.has-data"));
            Expect("superfloppy: create refused (disk.superfloppy)", Refused(Capabilities.Check(Ctx(super), null, PartOp.Create(MiB, MiB)), "disk.superfloppy"));
            DiskLayout tb3 = Parse(new Img(3000L * 1000 * 1000 * 1000, 512));
            PartPlan p3 = new PartPlan(Ctx(tb3));
            Expect("RAW 3 TB: MBR refused (init.mbr-too-large), GPT allowed", Refused(p3.Add(PartOp.Initialize(TableStyle.Mbr)), "init.mbr-too-large") &&
                Allowed(p3.Add(PartOp.Initialize(TableStyle.Gpt)), Risk.Critical));
        }

        static void Damaged()
        {
            Img m = PartLayoutTests.Windows(8 * GiB, 512);
            m.Poke(512 + 60, (byte)(m.Peek(512 + 60) ^ 0xFF));
            DiskLayout l = Parse(m);
            DiskContext ctx = Ctx(l);
            int bad = 0, total = 0;
            string first = null;
            List<OpCheck> all = new List<OpCheck>();
            foreach (PartEntry p in l.Partitions) all.AddRange(Capabilities.For(ctx, p));
            foreach (FreeSpan f in l.Free) all.AddRange(Capabilities.For(ctx, f));
            all.AddRange(Capabilities.ForDisk(ctx));
            all.Add(Capabilities.Check(ctx, null, PartOp.Create(l.Partitions[3].End, 0)));
            foreach (OpCheck c in all)
            {
                total++;
                if (c.Allowed || (c.Code != "table.damaged" && c.Code != "stage.not-available")) { bad++; if (first == null) first = c.ToString(); }
            }
            Expect("damaged table: all " + total + " operations refused (table.damaged)", l.HasErrors && bad == 0 && total > 40, first);
        }

        static void Queue()
        {
            DiskLayout l = Parse(PartLayoutTests.Gpt(GiB, 512, new List<GP>()));
            string before = Snapshot(l), fp = l.Fingerprint;
            PartPlan plan = new PartPlan(Ctx(l));
            OpCheck a = plan.Add(PartOp.CreateIn(l.Free[0], 100 * MiB));
            PartEntry np = plan.After.Layout.Partitions.Count == 1 ? plan.After.Layout.Partitions[0] : null;
            Expect("queue: create 100 MB at 1 MB (Low), unformatted", Allowed(a, Risk.Low) && np != null && np.Start == MiB && np.Length == 100 * MiB && np.Fs == FsKind.Raw &&
                np.Index == 1 && np.FirstLba == 2048 && np.SectorCount == 100 * 2048);
            OpCheck b = plan.Add(PartOp.FormatAs(np, FsKind.Ntfs, 0, "DATA"));
            OpCheck c = plan.Add(PartOp.SetLabel(np, "BACKUP"));
            PlanState s = plan.After;
            Expect("queue: format NTFS (Low: new partition) then label; 3 ops", Allowed(b, Risk.Low) && Allowed(c, Risk.Low) && plan.Ops.Count == 3 &&
                s.Layout.Partitions[0].Fs == FsKind.Ntfs && s.LabelOf(s.Layout.Partitions[0]) == "BACKUP");
            Expect("queue: state after 1 op is still unformatted", plan.StateAt(1).Layout.Partitions[0].Fs == FsKind.Raw);
            bool u = plan.Undo();
            Expect("undo: 2 ops, label back to the format's, redo available", u && plan.Ops.Count == 2 && plan.After.LabelOf(np) == "DATA" && plan.CanRedo);
            bool r = plan.Redo();
            Expect("redo: 3 ops, label again", r && plan.Ops.Count == 3 && plan.After.LabelOf(np) == "BACKUP" && !plan.CanRedo);
            plan.Undo();
            OpCheck d = plan.Add(PartOp.SetLetter(np, "x"));
            Expect("new op after undo clears redo; letter normalised to X:", Allowed(d, Risk.Low) && !plan.CanRedo && plan.Ops.Count == 3 && plan.After.LetterOf(np) == "X:");
            PlanState copy = plan.After;
            copy.Layout.Partitions.Clear();
            Expect("After returns a copy (changing it does not change the plan)", plan.After.Layout.Partitions.Count == 1);
            plan.UndoAll();
            Expect("undo all: empty queue, no redo, layout as read", plan.Ops.Count == 0 && !plan.CanRedo && !plan.CanUndo && plan.After.Layout.Partitions.Count == 0 &&
                plan.After.Layout.Free.Count == 1 && !plan.Undo() && !plan.Redo());
            Expect("base layout never changed by the planner (summary + fingerprint)", Snapshot(l) == before && l.Fingerprint == fp && plan.BaseFingerprint == fp);

            Expect("invalid op is not queued", plan.Add(PartOp.Create(MiB + 512, 10 * MiB)).Code == "create.misaligned" && plan.Ops.Count == 0);
            Expect("null op refused", !plan.Add(null).Allowed && plan.Ops.Count == 0);
            plan.Add(PartOp.CreateIn(l.Free[0], 10 * MiB));
            Expect("op on a partition that no longer exists in the plan refused (target.not-found)",
                Refused(plan.Add(PartOp.Delete(Parse(GptOneImg()).Partitions[0])), "target.not-found") || Refused(plan.Add(PartOp.Shrink(Parse(GptOneImg()).Partitions[0], 5 * MiB)), "target.not-found"));
            PartEntry gone = plan.After.Layout.Partitions[0];
            plan.Add(PartOp.Delete(gone));
            Expect("delete then format the deleted partition: target.not-found", Refused(plan.Add(PartOp.FormatAs(gone, FsKind.Ntfs, 0, "")), "target.not-found") && plan.Ops.Count == 2);
        }

        static void ExtendRules()
        {
            DiskLayout l = Parse(GptTwoImg(100, FsKind.Ntfs));
            string before = Snapshot(l);
            PartEntry p1 = l.Partitions[0], p2 = l.Partitions[1];
            PartPlan plan = new PartPlan(Ctx(l));
            Expect("extend into adjacent free space beyond it refused (extend.beyond-free)", Refused(plan.Add(PartOp.Extend(p1, 250 * MiB)), "extend.beyond-free"));
            OpCheck a = plan.Add(PartOp.Extend(p1, 200 * MiB));
            PartEntry q = plan.After.FindAt(MiB);
            Expect("extend into the adjacent free space up to its end (Elevated)", Allowed(a, Risk.Elevated) && q != null && q.Length == 200 * MiB && q.End == p2.Start &&
                q.SectorCount == 200 * 2048 && plan.After.Layout.Free.Count == 1, plan.After.Layout.Summary());
            Expect("extend: smaller or equal size refused (extend.not-larger)", Refused(Capabilities.Check(Ctx(l), null, PartOp.Extend(p1, 100 * MiB)), "extend.not-larger"));
            Expect("extend by a size that is not whole sectors refused", Refused(Capabilities.Check(Ctx(l), null, PartOp.Extend(p1, 150 * MiB + 7)), "size.not-sector-multiple"));
            PartPlan p = new PartPlan(Ctx(l));
            p.Add(PartOp.Extend(p1, 150 * MiB + 12345));
            Expect("extend: requested size rounded down to a whole MB", p.Ops.Count == 1 && p.Ops[0].Size == 150 * MiB && p.After.FindAt(MiB).Length == 150 * MiB);

            DiskLayout adj = Parse(GptTwoImg(0, FsKind.Ntfs));
            List<OpCheck> c1 = Capabilities.For(Ctx(adj), adj.Partitions[0]);
            Expect("extend with free space only elsewhere on the disk refused (extend.no-adjacent-free)", Refused(Find(c1, OpKind.Extend), "extend.no-adjacent-free") &&
                adj.Free.Count == 1, adj.Summary());
            PartPlan p2p = new PartPlan(Ctx(adj));
            Expect("extend the partition that has the free space after it", Allowed(p2p.Add(PartOp.Extend(adj.Partitions[1], 300 * MiB)), Risk.Elevated));
            long max = PartGeometry.MaxExtendLength(adj, adj.Partitions[1]);
            PartPlan pm = new PartPlan(Ctx(adj));
            Expect("extend to the maximum (not a whole MB) is kept exactly", Allowed(pm.Add(PartOp.Extend(adj.Partitions[1], max)), Risk.Elevated) && pm.Ops[0].Size == max &&
                max % 512 == 0 && pm.After.Layout.Free.Count == 0);
            DiskLayout fat = Parse(GptTwoImg(100, FsKind.Fat32));
            Expect("extend FAT32 refused (fs.extend-unsupported)", Refused(Find(Capabilities.For(Ctx(fat), fat.Partitions[1]), OpKind.Extend), "fs.extend-unsupported"));
            Expect("base layout unchanged after the extend plans", Snapshot(l) == before);
        }

        static void ShrinkRules()
        {
            DiskLayout l = Parse(GptOneImg());
            PartEntry p = l.Partitions[0];
            PartPlan plan = new PartPlan(Ctx(l));
            Expect("shrink below 1 MB refused (size.too-small)", Refused(plan.Add(PartOp.Shrink(p, MiB / 2)), "size.too-small"));
            Expect("shrink to 0 refused", Refused(plan.Add(PartOp.Shrink(p, 0)), "size.too-small"));
            Expect("shrink to a negative size refused", Refused(plan.Add(PartOp.Shrink(p, -5)), "size.too-small") && Refused(plan.Add(PartOp.Shrink(p, long.MinValue)), "size.too-small"));
            Expect("shrink below the NTFS minimum refused (size.below-fs-min)", Refused(plan.Add(PartOp.Shrink(p, 4 * MiB)), "size.below-fs-min"));
            Expect("shrink to a larger size refused (shrink.not-smaller)", Refused(plan.Add(PartOp.Shrink(p, 150 * MiB)), "shrink.not-smaller") &&
                Refused(plan.Add(PartOp.Shrink(p, 100 * MiB)), "shrink.not-smaller"));
            Expect("forged shrink to a size that is not whole sectors refused", Refused(Capabilities.Check(Ctx(l), null, PartOp.Shrink(p, 50 * MiB + 1)), "size.not-sector-multiple"));
            OpCheck a = plan.Add(PartOp.Shrink(p, 50 * MiB + 12345));
            DiskLayout after = plan.After.Layout;
            Expect("shrink to 50 MB (rounded down), new free space starts at 51 MB", Allowed(a, Risk.Elevated) && plan.Ops.Count == 1 && after.Partitions[0].Length == 50 * MiB &&
                after.Free.Count == 1 && after.Free[0].Start == 51 * MiB && after.Free[0].AlignedStart == 51 * MiB, after.Summary());
            Expect("after shrinking it can be extended again into the freed space", Allowed(plan.Add(PartOp.Extend(after.Partitions[0], 80 * MiB)), Risk.Elevated));
        }

        static void FormatRules()
        {
            DiskLayout l = Parse(GptOneImg());
            PartEntry p = l.Partitions[0];
            DiskContext c = Ctx(l);
            Expect("format existing NTFS -> FAT32: Critical", Allowed(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.Fat32, 0, "")), Risk.Critical));
            Expect("format to ext4 refused (format.fs-unsupported)", Refused(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.Ext4, 0, "")), "format.fs-unsupported") &&
                Refused(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.Fat12, 0, "")), "format.fs-unsupported"));
            Expect("format ReFS on 100 MB refused (format.too-small)", Refused(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.ReFS, 0, "")), "format.too-small"));
            Expect("format with cluster 3000 refused (format.cluster)", Refused(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.Ntfs, 3000, "")), "format.cluster"));
            Expect("format ReFS cluster 8192 refused, NTFS 64K ok", Refused(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.ReFS, 8192, "")), "format.too-small") &&
                Allowed(Capabilities.Check(c, null, PartOp.FormatAs(p, FsKind.Ntfs, 65536, "")), Risk.Critical));

            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, (ulong)(5 * GiB / 512) + 2047, "five", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, (ulong)(6 * GiB / 512), (ulong)(46 * GiB / 512) - 1, "forty", 2));
            Img m = PartLayoutTests.Gpt(64 * GiB, 512, ps);
            PartLayoutTests.PutFs(m, 2048L * 512, FsKind.Ntfs);
            PartLayoutTests.PutFs(m, 6 * GiB, FsKind.Ntfs);
            DiskLayout b = Parse(m);
            DiskContext bc = Ctx(b);
            Expect("FAT16 on 5 GB refused (format.fat16-too-large), FAT32 ok", Refused(Capabilities.Check(bc, null, PartOp.FormatAs(b.Partitions[0], FsKind.Fat16, 0, "")), "format.fat16-too-large") &&
                Allowed(Capabilities.Check(bc, null, PartOp.FormatAs(b.Partitions[0], FsKind.Fat32, 0, "")), Risk.Critical));
            Expect("FAT32 on 40 GB refused (format.fat32-too-large), exFAT and NTFS ok", Refused(Capabilities.Check(bc, null, PartOp.FormatAs(b.Partitions[1], FsKind.Fat32, 0, "")), "format.fat32-too-large") &&
                Allowed(Capabilities.Check(bc, null, PartOp.FormatAs(b.Partitions[1], FsKind.ExFat, 0, "")), Risk.Critical) &&
                Allowed(Capabilities.Check(bc, null, PartOp.FormatAs(b.Partitions[1], FsKind.ReFS, 0, "")), Risk.Critical));
            Expect("NTFS with 4 KB clusters: at most 16 TB (cluster * (2^32 - 1))", FsRules.MaxSize(FsKind.Ntfs, 4096) == 4096L * 0xFFFFFFFFL);
        }

        static void LettersAndLabels()
        {
            DiskLayout l = Parse(GptTwoImg(100, FsKind.Fat32));
            PartEntry p1 = l.Partitions[0], p2 = l.Partitions[1];
            DiskContext c = Ctx(l);
            c.Disk = Disk(l, 2, "L1");
            c.Disk.Volumes.Add(Vol(p1, "D:", "NTFS", "one"));
            c.Disk.Volumes.Add(Vol(p2, "E:", "FAT32", "TWO"));
            c.LettersInUse.AddRange(new string[] { "C:", "D:", "E:", "F:" });
            PartPlan plan = new PartPlan(c);
            Expect("letter used by another disk refused (letter.in-use)", Refused(plan.Add(PartOp.SetLetter(p1, "F")), "letter.in-use"));
            Expect("letter of the other volume on this disk refused", Refused(plan.Add(PartOp.SetLetter(p1, "E:")), "letter.in-use"));
            Expect("same letter refused (letter.same)", Refused(plan.Add(PartOp.SetLetter(p1, "d")), "letter.same"));
            Expect("letters A, B, 1, empty refused (letter.invalid)", Refused(plan.Add(PartOp.SetLetter(p1, "A")), "letter.invalid") &&
                Refused(plan.Add(PartOp.SetLetter(p1, "B:")), "letter.invalid") && Refused(plan.Add(PartOp.SetLetter(p1, "1")), "letter.invalid") &&
                Refused(plan.Add(PartOp.SetLetter(p1, "")), "letter.invalid"));
            Expect("free letter G allowed", Allowed(plan.Add(PartOp.SetLetter(p1, "G")), Risk.Low) && plan.After.LetterOf(p1) == "G:");
            Expect("E freed in the plan, then given to the first volume", Allowed(plan.Add(PartOp.RemoveLetter(p2)), Risk.Low) && Allowed(plan.Add(PartOp.SetLetter(p1, "E")), Risk.Low) &&
                plan.After.LetterOf(p1) == "E:" && plan.After.LetterOf(p2) == "");
            Expect("remove letter from a volume without one refused (letter.none)", Refused(plan.Add(PartOp.RemoveLetter(p2)), "letter.none"));
            Expect("labels from DiskInfo are the starting point", PlanState.From(c).LabelOf(p2) == "TWO");
            Expect("FAT32 label of 12 characters refused, 11 ok", Refused(plan.Add(PartOp.SetLabel(p2, "ABCDEFGHIJKL")), "label.invalid") && Allowed(plan.Add(PartOp.SetLabel(p2, "ABCDEFGHIJK")), Risk.Low));
            Expect("FAT32 label with * refused, NTFS label of 33 refused, 32 ok", Refused(plan.Add(PartOp.SetLabel(p2, "A*B")), "label.invalid") &&
                Refused(plan.Add(PartOp.SetLabel(p1, new string('x', 33))), "label.invalid") && Allowed(plan.Add(PartOp.SetLabel(p1, new string('x', 32))), Risk.Low));
        }

        static void ActiveAndHidden()
        {
            DiskLayout m = Parse(MbrPrimaries(2));
            PartPlan plan = new PartPlan(Ctx(m));
            Expect("MBR: active already set refused (active.already)", Refused(plan.Add(PartOp.SetActive(m.Partitions[0])), "active.already"));
            OpCheck a = plan.Add(PartOp.SetActive(m.Partitions[1]));
            Expect("MBR: set the second partition active (Elevated), the first is no longer active", Allowed(a, Risk.Elevated) && plan.After.Layout.Partitions[1].Active && !plan.After.Layout.Partitions[0].Active);
            DiskLayout ext = Parse(PartLayoutTests.MbrExtended());
            Expect("MBR: a logical partition cannot be active (active.not-primary)", Refused(Find(Capabilities.For(Ctx(ext), ext.Partitions[2]), OpKind.SetActive), "active.not-primary"));
            DiskLayout g = Parse(GptOneImg());
            Expect("GPT: no active partition (active.mbr-only)", Refused(Find(Capabilities.For(Ctx(g), g.Partitions[0]), OpKind.SetActive), "active.mbr-only"));

            PartPlan h = new PartPlan(Ctx(g));
            OpCheck hi = h.Add(PartOp.Hide(g.Partitions[0]));
            Expect("GPT hide: attribute bit 62 set (Elevated); hiding again refused; unhide allowed", Allowed(hi, Risk.Elevated) &&
                (h.After.Layout.Partitions[0].Attributes & PartGeometry.GptHidden) != 0 && Refused(h.Add(PartOp.Hide(g.Partitions[0])), "hide.already") &&
                Allowed(h.Add(PartOp.Unhide(g.Partitions[0])), Risk.Elevated) && h.After.Layout.Partitions[0].Attributes == g.Partitions[0].Attributes);
            PartPlan mh = new PartPlan(Ctx(m));
            Expect("MBR hide: type 0x07 -> 0x17; unhide of a visible one refused", Allowed(mh.Add(PartOp.Hide(m.Partitions[1])), Risk.Elevated) &&
                mh.After.Layout.Partitions[1].MbrType == 0x17 && Refused(mh.Add(PartOp.Unhide(m.Partitions[0])), "unhide.not-hidden") && m.Partitions[1].MbrType == 0x07);
        }

        static void SizeParsing()
        {
            object[][] good = {
                new object[] { "123", 123L }, new object[] { "123 B", 123L }, new object[] { "123bytes", 123L }, new object[] { "100 MB", 100 * MiB },
                new object[] { "100M", 100 * MiB }, new object[] { "100 mib", 100 * MiB }, new object[] { "1.5 GB", GiB + GiB / 2 }, new object[] { "1,5 GB", GiB + GiB / 2 },
                new object[] { "2 TB", 2 * TiB }, new object[] { "0.5 KB", 512L }, new object[] { " 7 GiB ", 7 * GiB }, new object[] { "+3MB", 3 * MiB },
                new object[] { "9223372036854775807", long.MaxValue }, new object[] { "0", 0L }, new object[] { "1.0000001 B", 1L },
                new object[] { "8388607 TB", 8388607L * TiB }, new object[] { "0.3 MB", 314572L } };
            foreach (object[] g in good)
            {
                long v; string code;
                bool ok = PartSize.TryParse((string)g[0], out v, out code);
                Expect("size \"" + g[0] + "\" = " + g[1], ok && v == (long)g[1], ok ? "got " + v : "code " + code);
            }
            string[][] bad = {
                new string[] { "-5 MB", "size.negative" }, new string[] { "abc", "size.invalid" }, new string[] { "", "size.empty" }, new string[] { null, "size.empty" },
                new string[] { "5 XB", "size.unit" }, new string[] { "1.2.3 GB", "size.invalid" }, new string[] { "1e9", "size.invalid" }, new string[] { "12 MB 3", "size.invalid" },
                new string[] { "9223372036854775808", "size.overflow" }, new string[] { "8388608 TB", "size.overflow" }, new string[] { "99999999999999999999999 GB", "size.overflow" },
                new string[] { "100000000000000000000000000000000000", "size.overflow" }, new string[] { ".", "size.invalid" } };
            foreach (string[] b in bad)
            {
                long v; string code;
                bool ok = PartSize.TryParse(b[0], out v, out code);
                Expect("size \"" + b[0] + "\" refused: " + b[1], !ok && code == b[1] && v == 0, "got " + ok + " " + v + " " + code);
            }
            Expect("size format: 100 MB, 1.5 GB, 512 B, 14.55 TB", PartSize.Format(100 * MiB) == "100 MB" && PartSize.Format(GiB + GiB / 2) == "1.5 GB" &&
                PartSize.Format(512) == "512 B" && PartSize.Format(16L * 1000 * 1000 * 1000 * 1000) == "14.55 TB", PartSize.Format(16L * 1000 * 1000 * 1000 * 1000));
            Expect("align down: 3 MB + 1 -> 3 MB, -5 -> -1 MB, exact stays", PartSize.AlignDown(3 * MiB + 1, MiB) == 3 * MiB && PartSize.AlignDown(-5, MiB) == -MiB &&
                PartSize.AlignDown(7 * MiB, MiB) == 7 * MiB);
            long s;
            Expect("checked add: overflow detected", !PartSize.TryAdd(long.MaxValue, 1, out s) && PartSize.TryAdd(long.MaxValue - 1, 1, out s) && s == long.MaxValue);
        }

        static void Big16TB()
        {
            long size = 16L * 1000 * 1000 * 1000 * 1000;
            foreach (int S in new int[] { 512, 4096 })
            {
                ulong per = (ulong)(MiB / S), half = (ulong)(size / 2 / MiB) * per;
                List<GP> ps = new List<GP>();
                ps.Add(new GP(PartLayout.GuidBasicData, per, half - 1, "data", 1));
                Img m = PartLayoutTests.Gpt(size, S, ps);
                PartLayoutTests.PutFs(m, MiB, FsKind.Ntfs);
                DiskLayout l = PartLayoutTests.Parse(m, size, S, 4096);
                string before = Snapshot(l);
                FreeSpan f = l.Free[0];
                string name = "16 TB GPT " + (S == 512 ? "512e" : "4Kn");
                long seven;
                string code;
                PartSize.TryParse("7 TB", out seven, out code);
                PartPlan plan = new PartPlan(Ctx(l));
                Expect(name + ": 8 TB does not fit in the free half (create.not-free)", Refused(plan.Add(PartOp.CreateIn(f, 8 * TiB)), "create.not-free"));
                OpCheck a = plan.Add(PartOp.CreateIn(f, seven));
                PartEntry np = plan.After.FindAt(f.AlignedStart);
                Expect(name + ": create 7 TB at the free span's aligned start, LBAs exact", Allowed(a, Risk.Low) && np != null && np.Length == 7 * TiB &&
                    np.FirstLba == (ulong)(f.AlignedStart / S) && np.SectorCount == (ulong)(7 * TiB / S) && np.Index == 2 && np.Slot == 1, plan.After.Layout.Summary());
                FreeSpan rest = plan.After.Layout.Free.Count == 1 ? plan.After.Layout.Free[0] : null;
                Expect(name + ": the rest is one free span right after it", rest != null && rest.Start == f.AlignedStart + 7 * TiB &&
                    rest.AlignedStart + rest.AlignedLength == f.AlignedStart + f.AlignedLength);
                OpCheck b = plan.Add(PartOp.CreateIn(rest, 0));
                Expect(name + ": the rest as a third partition, up to the last usable sector", Allowed(b, Risk.Low) && plan.After.Layout.Free.Count == 0 &&
                    plan.After.Layout.Partitions[2].End == f.AlignedStart + f.AlignedLength);
                Expect(name + ": FAT32 on 7 TB refused, NTFS allowed", Refused(plan.Add(PartOp.FormatAs(np, FsKind.Fat32, 0, "")), "format.fat32-too-large") &&
                    Allowed(plan.Add(PartOp.FormatAs(np, FsKind.Ntfs, 0, "BIG")), Risk.Low));
                DryRunReport dr = DryRun.Run(plan);
                Expect(name + ": dry run ok, boundaries reported, risk Low", dr.Ok && dr.Steps.Count == 3 && dr.Steps[0].AfterStart == f.AlignedStart && dr.Steps[0].AfterLength == 7 * TiB &&
                    dr.TotalRisk == Risk.Low && dr.Has("result.bounds", CheckState.Passed), dr.Text());
                PartPlan e = new PartPlan(Ctx(l));
                PartEntry p1 = l.Partitions[0];
                Expect(name + ": extend the first partition by 1 TB into the free half", Allowed(e.Add(PartOp.Extend(p1, p1.Length + TiB)), Risk.Elevated) &&
                    e.After.FindAt(MiB).End == p1.End + TiB);
                Expect(name + ": base layout unchanged", Snapshot(l) == before);
            }
        }

        static bool SameFree(DiskLayout a, DiskLayout b)
        {
            if (a.Free.Count != b.Free.Count) return false;
            for (int i = 0; i < a.Free.Count; i++)
            {
                FreeSpan x = a.Free[i], y = b.Free[i];
                if (x.Start != y.Start || x.Length != y.Length || x.AlignedStart != y.AlignedStart || x.AlignedLength != y.AlignedLength || x.InsideExtended != y.InsideExtended) return false;
            }
            return true;
        }

        static void FreeRecompute()
        {
            List<GP> odd = new List<GP>();
            odd.Add(new GP(PartLayout.GuidBasicData, 2048 + 7, 4 * 2048, "", 1));
            odd.Add(new GP(PartLayout.GuidBasicData, 30 * 2048 + 1024, 40 * 2048 - 1, "", 2));
            Img[] imgs = { GptOneImg(), GptTwoImg(100, FsKind.Ntfs), GptTwoImg(0, FsKind.Ntfs), PartLayoutTests.MbrExtended(), new Img(128 * MiB, 512), MbrPrimaries(4),
                           PartLayoutTests.Windows(64 * GiB, 4096), PartLayoutTests.Gpt(64 * MiB, 512, odd), PartLayoutTests.Mbr(3000L * 1000 * 1000 * 1000, 512) };
            int bad = 0;
            string first = null;
            foreach (Img m in imgs)
            {
                DiskLayout l = Parse(m), c = l.Clone();
                PartGeometry.ComputeFree(c);
                if (!SameFree(l, c)) { bad++; if (first == null) first = l.Summary() + "\nrecomputed:\n" + c.Summary(); }
            }
            Expect("free space recomputed by the planner = the parser's, on " + imgs.Length + " layouts", bad == 0, first);
            DiskLayout w = Parse(PartLayoutTests.Windows(64 * GiB, 512)), k = w.Clone();
            k.Partitions[2].Length = 1; k.Free.Clear(); k.Issues.Clear();
            Expect("Clone is deep: changing the copy leaves the original", w.Partitions[2].Length != 1 && w.Issues.Count == 0 && w.Partitions.Count == 4 && Snapshot(w) == Snapshot(Parse(PartLayoutTests.Windows(64 * GiB, 512))));
        }

        static void DryRunCases()
        {
            DiskLayout l = Parse(GptTwoImg(100, FsKind.Ntfs));
            string before = Snapshot(l);
            DiskContext c = Ctx(l);
            PartEntry p1 = l.Partitions[0];
            List<PartOp> forged = new List<PartOp>();
            forged.Add(PartOp.Create(p1.Start + MiB, 10 * MiB));      // T18: inside p1, not at its start (a create AT a start is not applied at all)
            DryRunReport r = DryRun.Run(c, forged);
            Expect("dry run, forged create over a partition: step refused (create.not-free), result overlap found",
                !r.Ok && !r.Steps[0].Allowed && r.Steps[0].Applied && r.Has("create.not-free", CheckState.Failed) && r.Has("result.overlap", CheckState.Failed) &&
                r.TotalRisk == Risk.Forbidden, r.Text());
            Expect("dry run did not change the base layout", Snapshot(l) == before);

            forged.Clear();
            forged.Add(PartOp.Create(l.SectorCount * 512 / MiB * MiB - MiB, 10 * MiB));
            r = DryRun.Run(c, forged);
            Expect("dry run, forged create past the end of the disk: result.bounds failed", !r.Ok && r.Has("result.bounds", CheckState.Failed), r.Text());

            DiskLayout four = Parse(MbrPrimaries(4));
            forged.Clear();
            forged.Add(PartOp.CreateIn(four.Free[0], 10 * MiB));
            r = DryRun.Run(Ctx(four), forged);
            Expect("dry run, forged 5th MBR primary: result.mbr-primaries failed", !r.Ok && r.Has("mbr.primary-limit", CheckState.Failed) && r.Has("result.mbr-primaries", CheckState.Failed), r.Text());

            DiskLayout big = Parse(PartLayoutTests.Mbr(3000L * 1000 * 1000 * 1000, 512));
            forged.Clear();
            forged.Add(PartOp.Create((1L << 32) * 512 - MiB, 2 * MiB));
            r = DryRun.Run(Ctx(big), forged);
            Expect("dry run, forged MBR partition across 2 TiB: result.mbr-2tib failed", !r.Ok && r.Has("result.mbr-2tib", CheckState.Failed), r.Text());

            forged.Clear();
            forged.Add(PartOp.Shrink(p1, 2 * MiB));
            r = DryRun.Run(c, forged);
            Expect("dry run, forged shrink below the NTFS minimum: result.fs-size failed", !r.Ok && r.Has("result.fs-size", CheckState.Failed), r.Text());

            forged.Clear();
            forged.Add(PartOp.Of(OpKind.Move, p1));
            forged.Add(PartOp.Delete(Parse(GptOneImg()).Partitions[0]));
            forged.Add(null);
            r = DryRun.Run(c, forged);
            Expect("dry run, forged stage-7 move / a stale target / null: refused and not applied, no exception", !r.Ok && r.Steps.Count == 3 &&
                !r.Steps[0].Applied && r.Has("stage.not-available", CheckState.Failed) && !r.Has("dryrun.internal", CheckState.Failed), r.Text());

            r = DryRun.Run(c, new List<PartOp>());
            Expect("dry run of an empty plan: not ok (plan.empty)", !r.Ok && r.Has("plan.empty", CheckState.Failed));

            PartPlan plan = new PartPlan(c);
            plan.Add(PartOp.Delete(l.Partitions[1]));
            plan.Add(PartOp.Extend(p1, 400 * MiB));
            r = DryRun.Run(plan);
            bool hasBackup = false, hasConfirm = false, hasOff = false, hasRecheck = false;
            foreach (Precondition pc in r.Preconditions)
            {
                if (pc.Code == "pre.backup") hasBackup = true;
                if (pc.Code == "pre.confirm-text") hasConfirm = true;
                if (pc.Code == "pre.not-enabled") hasOff = true;
                if (pc.Code == "pre.recheck") hasRecheck = true;
            }
            Expect("dry run of delete + extend into the freed space: ok, Critical, before/after boundaries",
                r.Ok && r.TotalRisk == Risk.Critical && r.Steps[0].BeforeStart == l.Partitions[1].Start && r.Steps[0].AfterStart == -1 &&
                r.Steps[1].BeforeLength == 100 * MiB && r.Steps[1].AfterLength == 400 * MiB, r.Text());
            Expect("dry run preconditions: backup, confirmation text, re-check, not enabled", hasBackup && hasConfirm && hasOff && hasRecheck, r.Text());
            Expect("dry run result is the plan's virtual layout", r.After.Partitions.Count == 1 && r.After.Partitions[0].Length == 400 * MiB && Snapshot(l) == before);
        }

        static bool Only(SafetyReport r, params string[] failing)
        {
            List<string> want = new List<string>(failing);
            foreach (PlanCheck c in r.Checks) if (c.Passed == want.Contains(c.Code)) return false;
            return true;
        }

        static void SafetyCases()
        {
            DiskLayout l = Parse(GptTwoImg(100, FsKind.Ntfs));
            DiskContext c = Full(l);
            DiskIdentity id = DiskIdentity.Of(c.Disk);
            PartPlan plan = new PartPlan(c);
            plan.Add(PartOp.CreateIn(l.Free[0], 10 * MiB));
            SafetyReport r = Safety.Check(plan, c, id);
            Expect("safety, all known and fine: only the feature flag fails -> blocked: not enabled", r.Verdict == SafetyVerdict.NotEnabled && !r.CanExecute &&
                Only(r, "safety.feature") && r.VerdictText == "blocked: not enabled in this version", r.Text());

            DiskInfo other = Disk(l, 3, "OTHER");
            r = Safety.Check(plan, c, DiskIdentity.Of(other));
            Expect("safety: identity mismatch (other serial) fails", r.Verdict == SafetyVerdict.Failed && Only(r, "safety.identity", "safety.feature"), r.Text());
            DiskInfo moved = Disk(l, 7, "T123");
            r = Safety.Check(plan, c, DiskIdentity.Of(moved));
            Expect("safety: same disk under another number still matches", r.Verdict == SafetyVerdict.NotEnabled, r.Text());

            Img changed = GptTwoImg(100, FsKind.Ntfs);
            List<GP> ps = new List<GP>();
            ps.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "one", 1));
            ps.Add(new GP(PartLayout.GuidBasicData, 201 * 2048, 300 * 2048 - 1, "two", 2));     // 1 MiB shorter
            changed = PartLayoutTests.Gpt(GiB, 512, ps);
            PartLayoutTests.PutFs(changed, 2048L * 512, FsKind.Ntfs);
            PartLayoutTests.PutFs(changed, 201L * 2048 * 512, FsKind.Ntfs);
            DiskLayout l2 = Parse(changed);
            DiskContext c2 = Full(l2);
            c2.Disk = c.Disk;
            r = Safety.Check(plan, c2, id);
            Expect("safety: table changed since planning (fingerprint) fails", l2.Fingerprint != l.Fingerprint && r.Verdict == SafetyVerdict.Failed &&
                r.Get("safety.fingerprint").State == CheckState.Failed, r.Text());

            r = Safety.Check(plan, c, null);
            Expect("safety: identity cannot be checked -> failed", r.Verdict == SafetyVerdict.Failed && r.Get("safety.identity").State == CheckState.CannotCheck, r.Text());
            PartPlan anon = new PartPlan(Ctx(l));
            anon.Add(PartOp.CreateIn(l.Free[0], 10 * MiB));
            r = Safety.Check(anon, c, id);
            Expect("safety: plan made without disk identity -> cannot check -> failed", r.Verdict == SafetyVerdict.Failed && r.Get("safety.identity").State == CheckState.CannotCheck);
            DiskContext noDisk = Full(l);
            noDisk.Disk = null;
            r = Safety.Check(plan, noDisk, id);
            Expect("safety: volumes unknown -> protected check cannot be done -> failed", r.Verdict == SafetyVerdict.Failed && r.Get("safety.protected").State == CheckState.CannotCheck);
            DiskContext noHealth = Full(l);
            noHealth.Health = null;
            r = Safety.Check(plan, noHealth, id);
            Expect("safety: health unknown -> cannot check -> failed", r.Verdict == SafetyVerdict.Failed && Only(r, "safety.health", "safety.feature") &&
                r.Get("safety.health").State == CheckState.CannotCheck, r.Text());
            DiskContext noState = Full(l);
            noState.StateKnown = false;
            r = Safety.Check(plan, noState, id);
            Expect("safety: online/read-only state not read -> cannot check -> failed", r.Verdict == SafetyVerdict.Failed && r.Get("safety.disk-state").State == CheckState.CannotCheck);
            r = Safety.Check(plan, null, id);
            Expect("safety: no current state at all -> failed, no exception", r.Verdict == SafetyVerdict.Failed);
            r = Safety.Check(null, c, id);
            Expect("safety: no plan -> failed", r.Verdict == SafetyVerdict.Failed);

            DiskContext sick = Full(l);
            sick.Health.Score = 30; sick.Health.Status = 2;
            r = Safety.Check(plan, sick, id);
            Expect("safety: bad health fails with 'image first'", r.Verdict == SafetyVerdict.Failed && Only(r, "safety.health", "safety.feature") &&
                r.Get("safety.health").Text.IndexOf("image", StringComparison.Ordinal) >= 0, r.Text());
            DiskContext ro = Full(l); ro.ReadOnly = true;
            DiskContext off = Full(l); off.Offline = true;
            DiskContext busy = Full(l); busy.JobRunning = true;
            Expect("safety: read-only / offline / job running fail", Safety.Check(plan, ro, id).Get("safety.disk-state").State == CheckState.Failed &&
                Safety.Check(plan, off, id).Get("safety.disk-state").State == CheckState.Failed && Safety.Check(plan, busy, id).Get("safety.job").State == CheckState.Failed &&
                Safety.Check(plan, busy, id).Verdict == SafetyVerdict.Failed);
            Img dmg = GptTwoImg(100, FsKind.Ntfs);
            dmg.Poke(512 + 60, (byte)(dmg.Peek(512 + 60) ^ 0xFF));
            DiskContext dc = Full(Parse(dmg));
            dc.Disk = c.Disk;
            r = Safety.Check(plan, dc, id);
            Expect("safety: damaged table now fails", r.Verdict == SafetyVerdict.Failed && r.Get("safety.table").State == CheckState.Failed);

            PartPlan crit = new PartPlan(c);
            crit.Add(PartOp.Delete(l.Partitions[0]));
            r = Safety.Check(crit, c, id);
            Expect("safety: Critical without backup and confirmation fails; the text holds number, model and size in bytes",
                r.Verdict == SafetyVerdict.Failed && Only(r, "safety.backup", "safety.confirm", "safety.feature") &&
                r.ExpectedConfirmation == "DISK 3 Test Disk " + l.DiskSize, r.Text());
            crit.BackupConfirmed = true;
            crit.ConfirmationEntered = "disk 3 test disk " + l.DiskSize;
            r = Safety.Check(crit, c, id);
            Expect("safety: confirmation text must match exactly", r.Verdict == SafetyVerdict.Failed && Only(r, "safety.confirm", "safety.feature"), r.Text());
            crit.ConfirmationEntered = "DISK 3 Test Disk";
            r = Safety.Check(crit, c, id);
            Expect("safety: \"DISK 3 Test Disk\" without the size is not enough (T18)", r.Get("safety.confirm").State == CheckState.Failed, r.Text());
            crit.ConfirmationEntered = "DISK 3 Test Disk " + l.DiskSize;
            r = Safety.Check(crit, c, id);
            Expect("safety: Critical with backup and confirmation still blocked (not enabled)", r.Verdict == SafetyVerdict.NotEnabled && !r.CanExecute && Only(r, "safety.feature"), r.Text());

            DiskContext sys = Full(l);
            sys.Disk.IsSystem = true;
            sys.Disk.Volumes[0].Letters = "C:";
            PartPlan bad = new PartPlan(sys);
            bad.InjectUncheckedForTest(PartOp.Delete(l.Partitions[0]));
            bad.BackupConfirmed = true; bad.ConfirmationEntered = Safety.ExpectedConfirmation(sys);
            r = Safety.Check(bad, sys, DiskIdentity.Of(sys.Disk));
            Expect("safety: forged delete of the system volume fails (safety.protected and the dry run)", r.Verdict == SafetyVerdict.Failed &&
                r.Get("safety.protected").State == CheckState.Failed && r.Get("safety.dry-run").State == CheckState.Failed, r.Text());

            PartPlan empty = new PartPlan(c);
            Expect("safety: empty plan fails", Safety.Check(empty, c, id).Verdict == SafetyVerdict.Failed);

            // Never Ok in this build, whatever the operation, with everything else in order.
            DiskLayout raw = Parse(new Img(GiB, 512));
            DiskLayout mbr = Parse(MbrPrimaries(2));
            int ok = 0, n = 0;
            string first = null;
            foreach (OpKind k in Enum.GetValues(typeof(OpKind)))
            {
                DiskLayout tl = k == OpKind.InitializeDisk ? raw : k == OpKind.SetActive ? mbr : l;
                DiskContext tc = Full(tl);
                PartPlan tp = new PartPlan(tc);
                PartEntry t = tl.Partitions.Count > 0 ? tl.Partitions[tl.Partitions.Count - 1] : null;
                PartOp op;
                switch (k)
                {
                    case OpKind.CreatePartition: op = PartOp.CreateIn(tl.Free[0], 10 * MiB); break;
                    case OpKind.Format: op = PartOp.FormatAs(t, FsKind.Ntfs, 0, ""); break;
                    case OpKind.Shrink: op = PartOp.Shrink(t, 50 * MiB); break;
                    case OpKind.Extend: op = PartOp.Extend(t, 200 * MiB); break;
                    case OpKind.SetLabel: op = PartOp.SetLabel(t, "X"); break;
                    case OpKind.SetLetter: op = PartOp.SetLetter(t, "R"); break;
                    case OpKind.InitializeDisk: op = PartOp.Initialize(TableStyle.Gpt); break;
                    default: op = PartOp.Of(k, t); break;
                }
                if (k == OpKind.RemoveLetter) tc.Disk.Volumes[tc.Disk.Volumes.Count - 1].Letters = "R:";
                if (k == OpKind.Unhide) { tp.InjectUncheckedForTest(PartOp.Hide(t)); }
                tp.InjectUncheckedForTest(op);
                tp.BackupConfirmed = true;
                tp.ConfirmationEntered = Safety.ExpectedConfirmation(tc);
                SafetyReport sr = Safety.Check(tp, tc, DiskIdentity.Of(tc.Disk));
                n++;
                if (sr.Verdict == SafetyVerdict.Ok || sr.CanExecute) { ok++; if (first == null) first = k + ": " + sr.Text(); }
                bool stage = Capabilities.IsStageLater(k);
                bool expectNotEnabled = !stage;
                if (expectNotEnabled && sr.Verdict != SafetyVerdict.NotEnabled && first == null) first = k + " expected NotEnabled (all else fine): " + sr.Text() + (sr.DryRun != null ? sr.DryRun.Text() : "");
                if (stage && sr.Verdict != SafetyVerdict.Failed && first == null) first = k + " (stage 7/8) expected Failed: " + sr.Text();
            }
            Expect("safety verdict is never ok in this build: all " + n + " operation kinds blocked (valid ones: not enabled; stage 7/8: failed)", ok == 0 && first == null, first);
        }

        static void StageOps()
        {
            DiskLayout l = Parse(GptTwoImg(100, FsKind.Ntfs));
            DiskContext c = Ctx(l);
            PartPlan plan = new PartPlan(c);
            int bad = 0;
            string first = null;
            foreach (OpKind k in new OpKind[] { OpKind.Move, OpKind.Merge, OpKind.Split, OpKind.CopyPartition, OpKind.ExtendFromNeighbour, OpKind.ConvertGptToMbr, OpKind.ConvertMbrToGpt })
            {
                PartOp op = PartOp.Of(k, l.Partitions[0]);
                op.Size = 50 * MiB;
                OpCheck a = Capabilities.Check(c, null, op), b = plan.Add(op);
                if (!Refused(a, "stage.not-available") || !Refused(b, "stage.not-available") || PartFeatures.Enabled(k)) { bad++; if (first == null) first = Show(a) + " / " + Show(b); }
            }
            Expect("stage 7/8 operations (move, merge, split, copy, extend from neighbour, MBR<->GPT): all refused, none queued", bad == 0 && plan.Ops.Count == 0, first);
        }

        // ------------------------------------------------ T18: findings of the security audit

        static bool AllRefused(List<OpCheck> list, string code, out string first)
        {
            first = null;
            foreach (OpCheck c in list)
                if (c.Allowed || (c.Code != code && c.Code != "stage.not-available")) { if (first == null) first = c.ToString(); }
            return first == null;
        }

        static void T18()
        {
            string first;

            // H4: a disk without a table that holds a file system, a container or unknown data cannot be initialised; nor after a read error.
            foreach (FsKind k in new FsKind[] { FsKind.Ext4, FsKind.Luks, FsKind.Xfs, FsKind.Btrfs, FsKind.Swap })
            {
                Img m = new Img(256 * MiB, 512);
                PartLayoutTests.PutFs(m, 0, k);
                DiskLayout l = Parse(m);
                OpCheck init = Find(Capabilities.ForDisk(Ctx(l)), OpKind.InitializeDisk);
                Expect("T18 whole-disk " + k + ": not initializable (init.has-data)", l.WholeDiskFs == k && Refused(init, "init.has-data"), Show(init) + "\n" + l.Summary());
            }
            Img ud = new Img(256 * MiB, 512);
            ud.Poke(512 * 7 + 3, 0xC3);
            DiskLayout udl = Parse(ud);
            PartPlan up = new PartPlan(Ctx(udl));
            Expect("T18 unknown non-zero data, no table: not initializable (init.has-data), planner queues nothing",
                udl.HasUnknownData && Refused(Find(Capabilities.ForDisk(Ctx(udl)), OpKind.InitializeDisk), "init.has-data") &&
                Refused(up.Add(PartOp.Initialize(TableStyle.Gpt)), "init.has-data") && up.Ops.Count == 0, udl.Summary());
            Img rf = new Img(256 * MiB, 512);
            rf.FailLba = rf.Sectors - 1;
            DiskLayout rfl = Parse(rf);
            Expect("T18 read failure: an Error in the layout, init refused (init.read-failed)", rfl.HasErrors &&
                Refused(Find(Capabilities.ForDisk(Ctx(rfl)), OpKind.InitializeDisk), "init.read-failed"), rfl.Summary());
            Img gpt = PartLayoutTests.Windows(8 * GiB, 512);
            gpt.FailLba = 1;
            DiskLayout gfl = Parse(gpt);
            Expect("T18 read failure while parsing a GPT: every operation refused (table.damaged)",
                AllRefused(Capabilities.For(Ctx(gfl), gfl.Partitions[2]), "table.damaged", out first), first);
            DiskLayout empty = Parse(new Img(256 * MiB, 512));
            Expect("T18 an all-zero disk is still initializable (Critical)", Allowed(Find(Capabilities.ForDisk(Ctx(empty)), OpKind.InitializeDisk), Risk.Critical));

            // H1: identity without serial numbers; duplicate disk signatures.
            DiskLayout l2 = Parse(GptTwoImg(100, FsKind.Ntfs));
            DiskContext a = Full(l2);
            a.Disk.Serial = "";
            PartPlan pa = new PartPlan(a);
            pa.Add(PartOp.CreateIn(l2.Free[0], 10 * MiB));
            DiskInfo twin = Disk(l2, 4, "");
            SafetyReport sr = Safety.Check(pa, a, DiskIdentity.Of(twin));
            Expect("T18 two serial-less disks with the same model, size and fingerprint: identity cannot be checked -> Safety fails",
                sr.Verdict == SafetyVerdict.Failed && sr.Get("safety.identity").State == CheckState.CannotCheck && sr.Get("safety.identity").TextCode == "safety.identity-noserial" &&
                sr.Get("safety.fingerprint").State == CheckState.Passed, sr.Text());
            DiskContext b = Full(l2);
            PartPlan pb = new PartPlan(b);
            pb.Add(PartOp.CreateIn(l2.Free[0], 10 * MiB));
            DiskIdentity bid = DiskIdentity.Of(b.Disk);
            string sig = DiskContext.SignatureOf(l2);
            b.OtherSignatures = new List<string>(new string[] { "MBR:12345678", sig });
            sr = Safety.Check(pb, b, bid);
            Expect("T18 the same GPT disk GUID on another disk: safety.duplicate-signature fails", sig != null && sig.StartsWith("GPT:", StringComparison.Ordinal) &&
                sr.Verdict == SafetyVerdict.Failed && Only(sr, "safety.duplicate-signature", "safety.feature"), sr.Text());
            b.OtherSignatures = null;
            sr = Safety.Check(pb, b, bid);
            Expect("T18 signatures of the other disks unknown: cannot check -> Safety fails", sr.Verdict == SafetyVerdict.Failed &&
                sr.Get("safety.duplicate-signature").State == CheckState.CannotCheck && Only(sr, "safety.duplicate-signature", "safety.feature"), sr.Text());
            b.OtherSignatures = new List<string>(new string[] { "MBR:12345678" });
            Expect("T18 other disks with other signatures: passes", Safety.Check(pb, b, bid).Verdict == SafetyVerdict.NotEnabled);
            DiskLayout mbrl = Parse(MbrPrimaries(2));
            Expect("T18 MBR signature string", DiskContext.SignatureOf(mbrl) == "MBR:A1B2C3D4" && DiskContext.SignatureOf(Parse(new Img(64 * MiB, 512))) == null);

            // H2: protection not known.
            DiskContext pu = Full(l2);
            pu.Disk.ProtectionKnown = false;
            bool allProt = true;
            foreach (PartEntry p in l2.Partitions)
                foreach (OpKind k in new OpKind[] { OpKind.DeletePartition, OpKind.Format, OpKind.Shrink, OpKind.SetLetter, OpKind.RemoveLetter, OpKind.Hide })
                    if (!Refused(Find(Capabilities.For(pu, p), k), "volume.protection-unknown")) allProt = false;
            Expect("T18 ProtectionKnown = false: every partition protected (volume.protection-unknown)", allProt && pu.ProtectedReason(l2.Partitions[0]) == "volume.protection-unknown");
            PartPlan ppu = new PartPlan(pu);
            ppu.Add(PartOp.CreateIn(l2.Free[0], 10 * MiB));
            sr = Safety.Check(ppu, pu, DiskIdentity.Of(pu.Disk));
            Expect("T18 ProtectionKnown = false: safety.protected cannot be checked -> Safety fails", sr.Verdict == SafetyVerdict.Failed &&
                sr.Get("safety.protected").State == CheckState.CannotCheck && Only(sr, "safety.protected", "safety.feature"), sr.Text());
            DiskLayout rawl = Parse(new Img(GiB, 512));
            DiskContext rawc = Full(rawl);
            rawc.Disk.ProtectionKnown = false;
            Expect("T18 ProtectionKnown = false: initialise refused", Refused(Find(Capabilities.ForDisk(rawc), OpKind.InitializeDisk), "volume.protection-unknown"));

            // H3: a needed letter on this disk on a volume that starts where no partition starts.
            DiskContext un = Full(l2);
            un.Disk.IsSystem = true;
            un.Disk.Volumes[0].Letters = "D:";
            VolumeInfo stray = Vol(l2.Partitions[0], "C:", "NTFS", "Windows");
            stray.Offset = l2.Partitions[1].End + 5 * MiB;
            un.Disk.Volumes.Add(stray);
            bool allUn = true;
            foreach (PartEntry p in l2.Partitions) if (!Refused(Find(Capabilities.For(un, p), OpKind.DeletePartition), "volume.protected-unmatched")) allUn = false;
            Expect("T18 system letter on a volume of this disk that matches no partition: every partition protected (volume.protected-unmatched)", allUn);
            un.Disk.Volumes.Remove(stray);
            stray.Offset = 0;
            un.Disk.Volumes.Add(stray);
            Expect("T18 ... also when the volume's offset is 0 / unknown", Refused(Find(Capabilities.For(un, l2.Partitions[1]), OpKind.Format), "volume.protected-unmatched"));
            DiskContext pg = Full(l2);
            pg.Disk.Volumes[1].Letters = "E:";
            pg.Disk.PageFiles.Add(@"E:\pagefile.sys");
            Expect("T18 page file letter matched to its partition: only that one protected", Refused(Find(Capabilities.For(pg, l2.Partitions[1]), OpKind.DeletePartition), "volume.pagefile") &&
                Allowed(Find(Capabilities.For(pg, l2.Partitions[0]), OpKind.DeletePartition), Risk.Critical));
            pg.Disk.Volumes[1].Offset = l2.Partitions[1].Start + MiB;
            Expect("T18 page file letter on a volume that no partition starts at: every partition protected",
                Refused(Find(Capabilities.For(pg, l2.Partitions[0]), OpKind.DeletePartition), "volume.protected-unmatched"));

            // M1: LVM, RAID, BitLocker, LUKS make the whole disk read-only.
            object[][] foreign = {
                new object[] { "LVM", PartLayout.GuidLinuxLvm, FsKind.Unknown }, new object[] { "RAID", PartLayout.GuidLinuxRaid, FsKind.Unknown },
                new object[] { "BitLocker", PartLayout.GuidBasicData, FsKind.BitLocker }, new object[] { "LUKS", PartLayout.GuidLinuxData, FsKind.Luks } };
            foreach (object[] fo in foreign)
            {
                List<GP> ps = new List<GP>();
                ps.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "ntfs", 1));
                ps.Add(new GP((Guid)fo[1], 101 * 2048, 201 * 2048 - 1, "foreign", 2));
                Img m = PartLayoutTests.Gpt(GiB, 512, ps);
                PartLayoutTests.PutFs(m, 2048L * 512, FsKind.Ntfs);
                if ((FsKind)fo[2] != FsKind.Unknown) PartLayoutTests.PutFs(m, 101L * 2048 * 512, (FsKind)fo[2]);
                DiskLayout l = Parse(m);
                DiskContext fc = Full(l);
                List<OpCheck> all = new List<OpCheck>();
                all.AddRange(Capabilities.For(fc, l.Partitions[0]));
                all.AddRange(Capabilities.For(fc, l.Free[0]));
                Expect("T18 disk with " + fo[0] + ": every write refused, also on the NTFS partition and the free space (disk.foreign-container)",
                    fc.HasForeignContainer && AllRefused(all, "disk.foreign-container", out first), first);
                PartPlan fp = new PartPlan(fc);
                fp.InjectUncheckedForTest(PartOp.CreateIn(l.Free[0], 10 * MiB));
                sr = Safety.Check(fp, fc, DiskIdentity.Of(fc.Disk));
                Expect("T18 disk with " + fo[0] + ": safety.disk-type fails", sr.Verdict == SafetyVerdict.Failed && sr.Get("safety.disk-type").State == CheckState.Failed, sr.Text());
            }
            Img lw = new Img(GiB, 512);
            PartLayoutTests.PutFs(lw, 0, FsKind.Luks);
            DiskContext lwc = Full(Parse(lw));
            Expect("T18 LUKS over the whole disk: a foreign container, initialise refused", lwc.HasForeignContainer &&
                !Find(Capabilities.ForDisk(lwc), OpKind.InitializeDisk).Allowed);

            // M3: unknown contents are labelled UnknownData and stay formattable (Critical).
            List<GP> ups = new List<GP>();
            ups.Add(new GP(PartLayout.GuidBasicData, 2048, 101 * 2048 - 1, "junk", 1));
            Img um = PartLayoutTests.Gpt(GiB, 512, ups);
            um.Poke(2048L * 512 + 9, 0x42);
            DiskLayout ul = Parse(um);
            List<OpCheck> uc = Capabilities.For(Ctx(ul), ul.Partitions[0]);
            Expect("T18 unknown contents: UnknownData; format and delete allowed as Critical, label refused, shrink refused",
                ul.Partitions[0].Fs == FsKind.UnknownData && Allowed(Find(uc, OpKind.Format), Risk.Critical) && Allowed(Find(uc, OpKind.DeletePartition), Risk.Critical) &&
                Refused(Find(uc, OpKind.SetLabel), "label.fs-unsupported") && Refused(Find(uc, OpKind.Shrink), "fs.shrink-unsupported") &&
                Allowed(Capabilities.Check(Ctx(ul), null, PartOp.FormatAs(ul.Partitions[0], FsKind.Ntfs, 0, "X")), Risk.Critical), ShowAll(uc));

            // M6: any change of the plan voids the backup confirmation and the typed text; the version goes up.
            DiskContext mc = Full(l2);
            PartPlan mp = new PartPlan(mc);
            int v0 = mp.Version;
            Func<bool> armed = delegate { mp.BackupConfirmed = true; mp.ConfirmationEntered = Safety.ExpectedConfirmation(mc); return true; };
            armed();
            mp.Add(PartOp.Delete(l2.Partitions[1]));
            bool afterAdd = !mp.BackupConfirmed && mp.ConfirmationEntered == "" && mp.Version == v0 + 1;
            armed(); mp.Undo();
            bool afterUndo = !mp.BackupConfirmed && mp.ConfirmationEntered == "" && mp.Version == v0 + 2;
            armed(); mp.Redo();
            bool afterRedo = !mp.BackupConfirmed && mp.ConfirmationEntered == "" && mp.Version == v0 + 3;
            armed(); mp.UndoAll();
            bool afterAll = !mp.BackupConfirmed && mp.ConfirmationEntered == "" && mp.Version == v0 + 4;
            armed();
            bool refused = !mp.Add(PartOp.Shrink(l2.Partitions[0], 0)).Allowed;
            bool keptOnRefusal = mp.BackupConfirmed && mp.Version == v0 + 4;
            Expect("T18 backup/confirmation reset and version up after Add, Undo, Redo, Undo all; kept when an op is refused",
                afterAdd && afterUndo && afterRedo && afterAll && refused && keptOnRefusal,
                afterAdd + " " + afterUndo + " " + afterRedo + " " + afterAll + " " + refused + " " + keptOnRefusal + " v" + mp.Version);
            string conf = Safety.ExpectedConfirmation(mc);
            Expect("T18 confirmation text holds the size in bytes", conf == "DISK 3 Test Disk " + l2.DiskSize && conf != "DISK 3");
            DiskContext nm = Full(l2);
            nm.Disk.Model = "";
            Expect("T18 confirmation text without a model is still more than the number", Safety.ExpectedConfirmation(nm) == "DISK 3 " + l2.DiskSize);

            // H5: the snapshot for a background check is independent of later changes.
            PartPlan sp = new PartPlan(mc);
            sp.Add(PartOp.Delete(l2.Partitions[1]));
            PartPlan frozen = sp.Snapshot();
            sp.Add(PartOp.Extend(l2.Partitions[0], 400 * MiB));
            sp.Undo(); sp.Undo();
            Expect("T18 snapshot keeps its own queue and version while the plan changes", frozen.Ops.Count == 1 && frozen.Ops[0].Kind == OpKind.DeletePartition &&
                frozen.Version == 1 && sp.Version == 4 && sp.Ops.Count == 0 && frozen.BaseFingerprint == sp.BaseFingerprint);

            // L7: a create at a start where a partition exists is never applied.
            PlanState st = PlanState.From(Ctx(l2));
            int before = st.Layout.Partitions.Count;
            bool applied = PlanApply.Apply(st, PartOp.Create(l2.Partitions[1].Start, 10 * MiB));
            DryRunReport dr = DryRun.Run(Ctx(l2), new List<PartOp>(new PartOp[] { PartOp.Create(l2.Partitions[0].Start, MiB) }));
            Expect("T18 create at the start of an existing partition: apply fails, dry run step not applied",
                !applied && st.Layout.Partitions.Count == before && !dr.Steps[0].Applied && !dr.Ok, dr.Text());

            // L8: folder mount paths are not drive letters.
            List<string> sl = FsRules.SplitLetters(@"D: E:\Mount x F:\ G:\My Folder\H y");
            Expect("T18 SplitLetters takes only X: and X:\\ tokens (folder mount paths ignored)", sl.Count == 2 && sl[0] == "D:" && sl[1] == "F:", string.Join(",", sl.ToArray()));
            DiskContext lc = Full(l2);
            lc.Disk.Volumes[0].Letters = @"E:\Mounts\x y";
            Expect("T18 a volume mounted only in a folder has no letter in the plan", PlanState.From(lc).LetterOf(l2.Partitions[0]) == "");
        }
    }
}
#endif
