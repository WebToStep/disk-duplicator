using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DiskDuplicator
{
    internal enum JobMode { Backup, Restore, Clone, Verify }

    internal sealed class JobSpec
    {
        public JobMode Mode;
        public string Source;       // "disk:N" or a file path
        public string Target;       // "disk:N" or a file path
        public string Password;
        public bool Compress = true;
        public bool Vss = true;
        public bool Smart = true;
        public bool Grow = true;        // let the main partition take the extra space of a larger target
        public bool VerifyWrite;        // restore and clone: read the target back after writing it
        public bool CheckFirst;         // restore: read the whole image first and open the target only if it is intact (T11)
        // The disks as the user saw them when choosing (null from the command line: Run takes them from the list at job start).
        public DiskIdentity SourceId, TargetId;
        // T22: rescue mode of a clone.
        public int RescueBudget = 30;   // minutes that may be spent in failed reads; 0: pass 1 only
        public bool Resume;             // continue an unfinished rescue copy of this source to this target
        public bool ResumeChanged;      // ... even when the source was written to since (the result is then "may be inconsistent")
        // T24: the health of the source disk as the command line read it before the job (the window notes it in DiagLog instead).
        public bool HealthRead;
        public int HealthStatus = -1, HealthScore = -1;
        // T26: the job runs from the command line (messages may name its options); false: the window (the default).
        public bool FromCli;
    }

    /// <summary>T-S01: what the window and the command line tell before a job to a smaller target (the line, the plan).</summary>
    internal static class FitCheck
    {
        /// <summary>The plan for a disk source and a target of this size (reads the live volumes' bitmaps: an estimate).</summary>
        public static ShrinkPlan ForDisk(DiskInfo src, long targetSize)
        {
            return ShrinkPlanner.Plan(Live(src), targetSize);
        }

        /// <summary>
        /// The source as the live disk shows it: the table from the disk, each NTFS volume's used clusters from Windows (its volume
        /// bitmap). The checks that need a snapshot (clean journal, no hibernation, no bad clusters) are made when the job starts.
        /// </summary>
        public static ShrinkSource Live(DiskInfo d)
        {
            ShrinkSource s;
            using (RawDevice dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number))
            {
                RawDevice dv = dev;
                s = ShrinkSource.Read(delegate(long off, int count) { byte[] b = new byte[count]; dv.ReadAt(off, b, 0, count); return b; },
                    delegate(long start) { return delegate(long off, byte[] buf, int len) { throw new IOException("not read"); }; },
                    dev.Length, dev.SectorSize, delegate(long start) { return "unguarded"; }, null);
            }
            foreach (SrcPart p in s.Parts)
            {
                VolumeInfo vol = null;
                foreach (VolumeInfo v in d.Volumes) if (v.Offset == p.Start && v.SingleExtent) vol = v;
                if (vol == null || !p.Ntfs) continue;
                p.Name = vol.Letters.Split(' ')[0];
                using (Microsoft.Win32.SafeHandles.SafeFileHandle h = Native.CreateFileW(vol.Name.TrimEnd('\\'), Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    long cs, count;
                    byte[] bm = DiskSource.GetBitmap(h, out cs, out count);
                    if (bm == null) continue;
                    long used = 0, last = -1;
                    for (long c = 0; c < count; c++)
                        if ((bm[c >> 3] & (1 << (int)(c & 7))) != 0) { used++; last = c; }
                    p.Cs = (int)cs; p.Bps = d.SectorSize > 0 ? d.SectorSize : 512; p.Clusters = count; p.Used = used; p.LastUsed = last;
                    p.Refusal = "";
                }
            }
            return s;
        }

        /// <summary>The size of the disk in an image (from its header, no password needed); 0 when it cannot be read.</summary>
        public static long ImageSize(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (ImageReader r = new ImageReader(fs))
                    return r.Header.DiskSize;
            }
            catch (Exception) { return 0; }
        }

        /// <summary>The metadata and disk size of an image (unlocked with the password); null when it cannot be opened.</summary>
        public static string ImageMeta(string path, string password, System.Threading.CancellationToken cancel, out long size)
        {
            size = 0;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (ImageReader r = new ImageReader(fs))
            {
                size = r.Header.DiskSize;
                r.Unlock(password, cancel);
                return r.Metadata;
            }
        }

        /// <summary>Logs the plan of a job to a smaller target; throws with the reason when the target is too small.</summary>
        public static void Report(ShrinkPlan sp, JobContext ctx)
        {
            ctx.Log(sp.SizeLine());
            if (sp.Outcome == ShrinkOutcome.Refused)
            {
                DiagLog.Warn("shrink: refused: " + sp.Describe());
                throw new IOException(sp.Message);
            }
            DiagLog.Info("shrink: plan: " + sp.Describe());
            if (sp.Outcome == ShrinkOutcome.Fit) ctx.Log(L.T("log.shrink.fit"));
            foreach (PlacedPart p in sp.Parts)
                if (p.Shrunk) ctx.Log(L.F("log.shrink.part", p.P.Short, Fmt.Size(p.P.Length), Fmt.Size(p.NewLength)));
        }
    }

    internal sealed class JobContext
    {
        CancellationToken cancel;
        /// <summary>The token of the job. Setting it also lets the pauses between repeats of a failed request end when the job is cancelled.</summary>
        public CancellationToken Cancel
        {
            get { return cancel; }
            set { cancel = value; RawDevice.CancelToken = value; }
        }
        public Action<string> Log;
        /// <summary>P1: time and bytes per stage of the running copy (read, encode, decode, write, image read).</summary>
        public readonly StageTimes Perf = new StageTimes();
        public volatile int Stage;      // 0 a single pass; 1 and 2 while a restore with a check first runs its two passes
        public volatile int Phase;      // 0 copying, 1 reading the target back; Report restarts from 0 in phase 1
        /// <summary>Personal details met during the job (volume labels and host name from an image, disks opened); only used to clean error reports.</summary>
        public readonly ReportSecrets Secrets = new ReportSecrets();
        /// <summary>T-S01: the metadata of the image being restored, once it is unlocked (the plan for a smaller target needs it).</summary>
        public string ImageMeta;
        long done, total;
        public long Done { get { return Volatile.Read(ref done); } }
        public long Total { get { return Volatile.Read(ref total); } }
        public void Report(long d, long t) { Volatile.Write(ref done, d); Volatile.Write(ref total, t); }

        // Things that did not stop the job but make its result less than perfect: data replaced with zeros, volumes read live, and so on.
        readonly List<string> warnings = new List<string>();

        /// <summary>Logs the line and remembers it for the summary at the end of the job.</summary>
        public void Warn(string line)
        {
            Log(line);
            Remember(line);
        }

        /// <summary>Remembers a warning that has already been logged.</summary>
        public void Remember(string line)
        {
            lock (warnings) warnings.Add(line);
        }

        public List<string> Warnings
        {
            get { lock (warnings) return new List<string>(warnings); }
        }

        /// <summary>Tells once that the start of the program deleted snapshots which an earlier run had left behind. Quiet otherwise.</summary>
        public void LogLeftovers()
        {
            int n = SnapshotRegistry.TakeCleaned();
            if (n > 0) Log(L.F("log.snapclean", n));
        }

        /// <summary>T22: what a clone in rescue mode could not read (null when rescue mode was not used).</summary>
        public RescueResult Rescue;

        /// <summary>T25, read-only for the window: 0 no rescue mode; 1..3 the pass of rescue mode; 4 a backup writes the image from what was read.</summary>
        public volatile int RescueStep;
        long rescueUnread;
        int rescueAreas;
        /// <summary>T25: what rescue mode has not read so far (damaged areas and areas left for later): bytes, and the number of areas. A snapshot for the window.</summary>
        public long RescueUnreadBytes { get { return Volatile.Read(ref rescueUnread); } }
        public int RescueUnreadAreas { get { return Volatile.Read(ref rescueAreas); } }
        public void NoteRescue(long bytes, int areas) { Volatile.Write(ref rescueUnread, bytes); Volatile.Write(ref rescueAreas, areas); }

        /// <summary>T22: the job finished, but data was lost or the copy may be inconsistent (command line exit code 3).</summary>
        public bool DataLost { get { RescueResult r = Rescue; return r != null && (r.HasLoss || r.Inconsistent); } }

        /// <summary>
        /// T26: a job that did not enter rescue mode finished, but its copy may be inconsistent (a volume read live with neither a
        /// lock nor a snapshot): a result is attached so that the exit code (3) and the RESULT line say so.
        /// </summary>
        public void MarkInconsistent(string why)
        {
            if (Rescue == null) Rescue = new RescueResult();
            Rescue.AddInconsistent(why);
            DiagLog.Warn("result: the copy may be inconsistent: " + why);
        }

        /// <summary>The lines that close the log of a job that finished with warnings; empty without warnings.</summary>
        public List<string> WarningSummary()
        {
            List<string> w = Warnings, lines = new List<string>();
            if (w.Count == 0) return lines;
            lines.Add(L.F("log.warnings", w.Count));
            foreach (string s in w) lines.Add("  - " + s);
            return lines;
        }
    }

    internal static class Jobs
    {
        public static bool IsDisk(string endpoint) { return endpoint != null && endpoint.StartsWith("disk:", StringComparison.OrdinalIgnoreCase); }

        static DiskInfo FindDisk(string endpoint)
        {
            int n;
            if (!int.TryParse(endpoint.Substring(5), out n)) throw new IOException(L.F("err.nodisk", endpoint));
            foreach (DiskInfo d in DiskEnumerator.List())
                if (d.Number == n) return d;
            throw new IOException(L.F("err.nodisk", n));
        }

        /// <summary>
        /// The disk under the endpoint's number, which must still be the disk described by <paramref name="expected"/>:
        /// disk numbers shift when disks are swapped or a dock re-enumerates. Null expected: no check.
        /// </summary>
        internal static DiskInfo FindDisk(string endpoint, DiskIdentity expected)
        {
            if (expected == null) return FindDisk(endpoint);
            int n;
            if (!int.TryParse(endpoint.Substring(5), out n)) throw new IOException(L.F("err.nodisk", endpoint));
            foreach (DiskInfo d in DiskEnumerator.List())
            {
                if (d.Number != n) continue;
                if (!DiskIdentity.Matches(expected, DiskIdentity.Of(d)))
                {
                    DiagLog.Warn("disk identity mismatch: disk " + n + " is not the disk that was chosen (now: " + DiskIdentity.ChangedMessage(n, d) + ")");
                    throw new IOException(DiskIdentity.ChangedMessage(n, d));
                }
                return d;
            }
            DiagLog.Warn("disk identity mismatch: disk " + n + " is not in the list any more");
            throw new IOException(DiskIdentity.ChangedMessage(n, null));
        }

        /// <summary>
        /// Before anything is touched: the disks of the job must be the ones the user chose. From the command line there is
        /// nothing to compare with, so the identity is taken here from the list and checked again on the opened target handle.
        /// </summary>
        static void CheckDisks(JobSpec spec)
        {
            if (IsDisk(spec.Source))
            {
                DiskInfo d = FindDisk(spec.Source, spec.SourceId);
                if (spec.SourceId == null) spec.SourceId = DiskIdentity.Of(d);
            }
            if (spec.Mode != JobMode.Backup && spec.Mode != JobMode.Verify && IsDisk(spec.Target))
            {
                DiskInfo d = FindDisk(spec.Target, spec.TargetId);
                if (spec.TargetId == null) spec.TargetId = DiskIdentity.Of(d);
            }
        }

        static DiskSource OpenSource(JobSpec spec, JobContext ctx)
        {
            // T23, rule D: a failing source (or a resumed copy) gets no snapshots, which write to it; the user is told why.
            if (!IsDisk(spec.Source))
            {
                SnapshotPlan fp = SnapshotPlan.For(spec, -1);
                if (fp.Why.Length > 0) ctx.Log(L.T(fp.Why));
                fp.KeepImageVolume(spec, null);         // T29 (test builds only for a file source)
                return DiskSource.OpenFile(spec.Source, fp, ctx.Log);
            }
            DiskInfo d = FindDisk(spec.Source, spec.SourceId);
            ctx.Secrets.AddDisk(d);
            DiagLog.Disk("source", d);
            ctx.Log(L.F("log.source", d.Title, Fmt.Size(d.Size)));
            SnapshotPlan plan = SnapshotPlan.For(spec, d.Number);
            if (plan.Why.Length > 0) ctx.Log(L.T(plan.Why));
            plan.KeepImageVolume(spec, d);          // T29: the volume that holds the image of a backup is never locked
            return DiskSource.OpenDisk(d, spec.Vss, spec.Vss && spec.Smart, ctx.Log, plan);
        }

        /// <summary>
        /// Every safety check happens here, before anything on the target is touched. <paramref name="sectorSize"/>: the logical
        /// sector size the data was made with (0 = no check, below 0 = unknown, refused); a disk target must have the same.
        /// </summary>
        static DiskTarget OpenTarget(JobSpec spec, long required, int sectorSize, JobContext ctx)
        {
            return OpenTarget(spec, required, sectorSize, false, ctx);
        }

        /// <summary>
        /// T-S01: the size of the target before it is opened: a disk as the list shows it; a file target is as big as its source
        /// (test builds: DDUP_TEST_TARGET_SIZE makes it a "disk" of that size).
        /// </summary>
        static long TargetSize(JobSpec spec, long sourceSize)
        {
            if (IsDisk(spec.Target)) return CheckTargetDisk(spec).Size;
#if VERIFYTEST
            long t;
            string v = Environment.GetEnvironmentVariable("DDUP_TEST_TARGET_SIZE");
            if (!string.IsNullOrEmpty(v) && long.TryParse(v, out t) && t > 0) return t;
#endif
            return sourceSize;
        }

        /// <summary>T-S01: opens a target for the plan of a smaller target (null: as before).</summary>
        static DiskTarget OpenTarget(JobSpec spec, long required, int sectorSize, JobContext ctx, ShrinkPlan sp)
        {
            if (sp == null) return OpenTarget(spec, required, sectorSize, false, ctx);
            DiskTarget t = OpenTarget(spec, sp.TargetSize, sectorSize, false, ctx);
            try
            {
                if (t.Length != sp.TargetSize) throw new IOException(L.F("err.shrink.mismatch", "the target is " + t.Length + " bytes, the plan was made for " + sp.TargetSize));
                t.SetShrink(sp);
                return t;
            }
            catch { t.Dispose(); throw; }
        }

        /// <summary>As above. resume (T22): the target holds an unfinished rescue copy whose data stays (its layout is not deleted).</summary>
        internal static DiskTarget OpenTarget(JobSpec spec, long required, int sectorSize, bool resume, JobContext ctx)
        {
            if (!IsDisk(spec.Target))
            {
#if VERIFYTEST
                // Test builds only: a file target that pretends to have another sector size; refused before the file is touched.
                if (DiskIdentity.TestTargetSector > 0)
                {
                    string why = DiskIdentity.SectorProblem(sectorSize, DiskIdentity.TestTargetSector);
                    if (why != null) throw new IOException(why);
                }
                // T22: a file target that pretends to be a disk the protection rules refuse.
                string refused = RescueTestHooks.TargetRefusal();
                if (refused != null) { DiagLog.Warn("target refused by the protection rules (test hook): " + refused); throw new IOException(refused); }
#endif
                return DiskTarget.OpenFile(spec.Target, required, resume, delegate(byte[] sector0) { RescueSession.ForgetTarget(spec, null, sector0); });
            }
            DiskInfo d = CheckTargetDisk(spec);
            ctx.Secrets.AddDisk(d);
            DiagLog.Disk("target", d);
            if (d.Size < required) throw new IOException(L.F("err.small", Fmt.Size(d.Size), Fmt.Size(required)));
            ctx.Log(L.F("log.target", d.Title, Fmt.Size(d.Size)));
            if (d.Size > required && !spec.Grow) ctx.Log(L.T("log.larger"));
            // T26 (F4): a new job to this target ends every interrupted rescue copy to it: its maps are deleted before the target
            // is erased, and sector 0 (the marker of such a copy) is zeroed before anything else is written.
            return DiskTarget.OpenDisk(d, spec.TargetId ?? DiskIdentity.Of(d), sectorSize, required, spec.Grow, resume, ctx.Log, delegate(byte[] sector0) { RescueSession.ForgetTarget(spec, spec.TargetId ?? DiskIdentity.Of(d), sector0); });
        }

        /// <summary>
        /// The checks of a disk target that need no size: what the running Windows needs (system, boot, page file, this program),
        /// the same disk as the source, the image stored on it. Returns the disk; throws when it must not be written.
        /// </summary>
        internal static DiskInfo CheckTargetDisk(JobSpec spec)
        {
            DiskInfo d = FindDisk(spec.Target, spec.TargetId);
            string refusal = Protect.Refusal(d);
            if (refusal != null)
            {
                DiagLog.Warn("target disk " + d.Number + " refused by the protection rules: " + refusal);
                throw new IOException(refusal);
            }
            if (IsDisk(spec.Source) && FindDisk(spec.Source, spec.SourceId).Number == d.Number)
            {
                DiagLog.Warn("target disk " + d.Number + " refused: it is the source disk");
                throw new IOException(L.T("err.same"));
            }
            if (!IsDisk(spec.Source))
            {
                // The physical disks under the image file (seen through subst, mount points, loopback shares and VHDs) ...
                FileLocation.Where w = FileLocation.DisksOf(spec.Source);
                if (w.LocalShare) { DiagLog.Warn("target disk " + d.Number + " refused: the image is on a local share, its disk cannot be told"); throw new IOException(L.F("err.image.share", spec.Source)); }
                if (!w.Known) { DiagLog.Warn("target disk " + d.Number + " refused: the disks under the image file are not known"); throw new IOException(L.F("err.image.where", spec.Source)); }
                if (w.Disks.Contains(d.Number)) { DiagLog.Warn("target disk " + d.Number + " refused: the image file is stored on it"); throw new IOException(L.T("err.imageontarget")); }
                // ... and its drive letter, as before.
                string root = Path.GetPathRoot(Path.GetFullPath(spec.Source)).TrimEnd('\\').ToUpperInvariant();
                foreach (VolumeInfo v in d.Volumes)
                    if (root.Length > 0 && (" " + v.Letters.ToUpperInvariant() + " ").Contains(" " + root + " "))
                    {
                        DiagLog.Warn("target disk " + d.Number + " refused: the image file is on its drive " + root);
                        throw new IOException(L.T("err.imageontarget"));
                    }
            }
            return d;
        }

        /// <summary>Logs how big the image can get and how much room the target has; a warning when it may not fit.</summary>
        static void LogSpace(JobSpec spec, JobContext ctx)
        {
            long free;
            string drive;
            Space.SizeEstimate e = Space.Estimate(spec.Source, spec.Vss, spec.Vss && spec.Smart, 4000);
            if (e == null) return;
            long need = e.Expected(spec.Compress);
            if (spec.Compress && e.Compressed >= 0) ctx.Log(L.F("log.estimate", Fmt.Size(e.Used), Fmt.Size(need)));
            else ctx.Log(L.F("log.estimate.raw", Fmt.Size(need)));
            // T24: a source whose health is known to be bad may need the temporary file of rescue mode as well (worst case).
            int number = -1;
            if (IsDisk(spec.Source) && !int.TryParse(spec.Source.Substring(5), out number)) number = -1;
            long side = Space.RescueSide(e, number, spec);
            if (side > 0) ctx.Log(L.F("log.estimate.rescue", Fmt.Size(side)));
            if (!Space.FreeFor(spec.Target, out free, out drive)) return;
            ctx.Log(L.F("log.free", drive, Fmt.Size(free)));
            if (free < need) ctx.Log(L.F("log.freewarn", drive, Fmt.Size(free), Fmt.Size(need)));
            else if (free < need + side) ctx.Log(L.F("log.freewarn.rescue", drive, Fmt.Size(free), Fmt.Size(need + side)));
            if (IsDisk(spec.Source))
            {
                DiskInfo d = FindDisk(spec.Source, spec.SourceId);
                if (Space.IsOnDisk(d, spec.Target)) ctx.Log(L.F("log.onsource", drive));
            }
        }

        public static void Run(JobSpec spec, JobContext ctx)
        {
            CheckDisks(spec);
            switch (spec.Mode)
            {
                case JobMode.Backup:
                    LogSpace(spec, ctx);
                    using (DiskSource src = OpenSource(spec, ctx))
                    {
                        // T-S01: the layout and the used space of the NTFS volumes go into the image, so that it can be restored to a smaller disk.
                        try { src.Metadata += ShrinkSource.Of(src).ToMeta(); }
                        catch (Exception ex) { DiagLog.Warn("shrink: the layout of the source could not be read for the image: " + ex.Message); }
                        Engine.Backup(src, spec.Target, spec.Password, spec.Compress, spec, ctx);
                    }
                    break;
                case JobMode.Clone:
                    // T22: resuming compares the change markers of the source volumes as they are before this run's snapshots.
                    string markers = spec.Resume ? RescueSession.MarkersBeforeOpen(spec) : null;
                    using (DiskSource src = OpenSource(spec, ctx))
                    {
                        if (spec.Resume) RescueRun.Resume(spec, src, markers, ctx);
                        else
                        {
                            // T-S01: a smaller target: the plan from the source as it is read (its snapshots), before the target is touched.
                            long size = TargetSize(spec, src.Length);
                            ShrinkPlan sp = null;
                            if (size < src.Length)
                            {
                                sp = ShrinkPlanner.Plan(ShrinkSource.Of(src), size);
                                FitCheck.Report(sp, ctx);
                            }
                            using (DiskTarget dst = OpenTarget(spec, src.Length, IsDisk(spec.Source) ? src.SectorSize : 0, ctx, sp))
                            {
                                if (spec.VerifyWrite) dst.EnableVerify();
                                Engine.Clone(src, dst, spec, ctx);
                            }
                        }
                    }
                    break;
                case JobMode.Restore:
                    // The image's sector size is read here, as Engine.Restore passes only the size to the target opener. An unreadable
                    // header gives -1; the restore then fails on that header before it would open the target.
                    int imageSector = DiskIdentity.ImageSectorSize(spec.Source);
                    // T-S01: a target smaller than the image's disk: the plan is made (and a refusal given) before anything else.
                    ShrinkPlan early = null;
                    if (spec.Mode == JobMode.Restore)
                    {
                        long isize = FitCheck.ImageSize(spec.Source);
                        long tsize = isize > 0 ? TargetSize(spec, isize) : 0;
                        if (isize > 0 && tsize < isize)
                        {
                            string meta = null;
                            try { meta = FitCheck.ImageMeta(spec.Source, spec.Password, ctx.Cancel, out isize); }
                            catch (Exception) { isize = 0; }        // the restore below reports a damaged image or a wrong password itself
                            if (isize > 0) { early = ShrinkPlanner.ForImage(meta, isize, tsize); FitCheck.Report(early, ctx); }
                        }
                    }
                    if (spec.CheckFirst)
                    {
                        // T11: the target is erased as soon as it is opened, so a damaged or incomplete image must be found before
                        // that. A disk that can never be written is refused first, not after the whole image has been read.
                        if (IsDisk(spec.Target)) CheckTargetDisk(spec);
                        ctx.Stage = 1;
                        ctx.Log(L.T("log.stage1"));
                        Engine.Restore(spec.Source, spec.Password, null, ctx);      // stops here on any damage or on cancel: nothing opened
                        ctx.Stage = 2;
                        ctx.Log(L.T("log.stage2"));
                    }
                    Engine.Restore(spec.Source, spec.Password, delegate(long size)
                    {
                        ShrinkPlan sp = null;
                        long tsize = TargetSize(spec, size);
                        if (tsize < size)
                        {
                            sp = ShrinkPlanner.ForImage(ctx.ImageMeta, size, tsize);
                            if (early == null) FitCheck.Report(sp, ctx);
                            else if (sp.Outcome == ShrinkOutcome.Refused) throw new IOException(sp.Message);
                        }
                        DiskTarget dst = OpenTarget(spec, size, imageSector, ctx, sp);
                        if (spec.VerifyWrite) dst.EnableVerify();
                        return dst;
                    }, ctx);
                    break;
                case JobMode.Verify:
                    Engine.Restore(spec.Source, spec.Password, null, ctx);
                    break;
            }
        }
    }

    internal static unsafe class Engine
    {
        public const int ChunkSize = 1 << 20;

        sealed class Slot
        {
            public byte[] Buf = new byte[ChunkSize];
            public long Index;
            public int Len;
            public int Kind;            // 0 data, 1 zero, 2 free
            public byte[] Rec;
        }

        static int Workers { get { return Math.Max(2, Math.Min(Environment.ProcessorCount, 16)); } }

        /// <summary>
        /// P2: items (1 MiB chunks) of the backup and restore pipelines. Workers are encoding or decoding, one is being written, one
        /// read; the rest lets the reader run ahead while a slow chunk holds up the ordered writer. At 16 workers: 34 MiB of
        /// buffers, plus up to as much again in the records they carry (encoded records in a backup, stored ones in a restore).
        /// </summary>
        static int Depth { get { return 2 * Workers + 2; } }

        /// <summary>P2: chunks a clone reads ahead of the one being written (16 MiB); enough to smooth out uneven reads and writes.</summary>
        const int CloneDepth = 16;

        static Slot[] MakeSlots()
        {
            Slot[] s = new Slot[Workers];
            for (int i = 0; i < s.Length; i++) s[i] = new Slot();
            return s;
        }

        /// <summary>Parallel loop that rethrows the first real error instead of an AggregateException.</summary>
        internal static void Each(int n, Action<int> body)
        {
            try { Parallel.For(0, n, body); }
            catch (AggregateException ae) { throw ae.Flatten().InnerExceptions[0]; }
        }

        internal static bool IsZero(byte[] buf, int len)
        {
            fixed (byte* p = buf)
            {
                int i = 0;
                for (; i + 8 <= len; i += 8)
                    if (*(ulong*)(p + i) != 0) return false;
                for (; i < len; i++)
                    if (p[i] != 0) return false;
            }
            return true;
        }

        /// <summary>T24: whether buf[off, off + len) is all zeros.</summary>
        internal static bool IsZero(byte[] buf, int off, int len)
        {
            if (off < 0 || len < 0 || off + len > buf.Length) throw new ArgumentOutOfRangeException("len");
            fixed (byte* p0 = buf)
            {
                byte* p = p0 + off;
                int i = 0;
                for (; i + 8 <= len; i += 8)
                    if (*(ulong*)(p + i) != 0) return false;
                for (; i < len; i++)
                    if (p[i] != 0) return false;
            }
            return true;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileExW(string existing, string newName, int flags);
        const int MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 8;

        /// <summary>The file a backup writes while it runs; it takes the place of the image only once the image is complete.</summary>
        public static string PartialPath(string imagePath) { return imagePath + ".partial"; }

        /// <summary>T24: the sparse temporary file of a backup in rescue mode; deleted on every way the backup ends.</summary>
        public static string SidePath(string imagePath) { return PartialPath(imagePath) + ".rescue.tmp"; }

        /// <summary>
        /// The records of an image in chunk order, runs of zero and free chunks merged. The ordinary backup (P2: its pipeline,
        /// through WriteRecord) and (T24) the rescue part of a backup (batches encoded in parallel: Buffer, Set, Put) write through
        /// the same object, so the records are the same.
        /// </summary>
        internal sealed class ChunkWriter
        {
            readonly ImageWriter w;
            Slot[] slots;       // made when first used: the pipelined backup does not use them, rescue mode does
            long runStart, runCount;
            byte runType;
            public long FreeChunks, ZeroChunks, DataBytes;
            /// <summary>P1: where the time of Put goes (null: not measured).</summary>
            public StageTimes Perf;

            public ChunkWriter(ImageWriter w) { this.w = w; }

            Slot[] Slots { get { if (slots == null) slots = MakeSlots(); return slots; } }

            /// <summary>How many chunks one batch holds.</summary>
            public int Capacity { get { return Workers; } }

            /// <summary>The buffer of slot i (one chunk).</summary>
            public byte[] Buffer(int i) { return Slots[i].Buf; }

            /// <summary>Slot i holds chunk index, len bytes; kind 0 data (zero or not, decided here), 2 free space.</summary>
            public void Set(int i, long index, int len, int kind)
            {
                Slot s = Slots[i];
                s.Index = index; s.Len = len; s.Kind = kind;
            }

            /// <summary>Encodes slots [0, n) and writes their records in order.</summary>
            public void Put(int n)
            {
                if (n <= 0) return;
                Slot[] slots = Slots;
                long t0 = StageTimes.Now();
                Each(n, delegate(int i)
                {
                    Slot s = slots[i];
                    if (s.Kind != 0) return;
                    if (IsZero(s.Buf, s.Len)) s.Kind = 1;
                    else s.Rec = w.EncodeData(s.Index, s.Buf, s.Len);
                });
                long encoded = 0;
                for (int i = 0; i < n; i++) if (slots[i].Kind != 2) encoded += slots[i].Len;
                if (Perf != null) Perf.Add(StageTimes.Encode, t0, encoded);
                t0 = StageTimes.Now();
                long written = 0;
                for (int i = 0; i < n; i++)
                {
                    Slot s = slots[i];
                    written += WriteRecord(s.Index, s.Len, s.Kind, s.Rec);
                    s.Rec = null;
                }
                if (Perf != null) Perf.Add(StageTimes.Write, t0, written);
            }

            /// <summary>
            /// The records of one chunk, the next in order: kind 0 data (rec: its encoded record), 1 zero, 2 free. Runs of zero and
            /// free chunks are merged into one record, written when the run ends. Returns the bytes written to the image. One
            /// thread at a time (the writer): the run state and the counters live here.
            /// </summary>
            internal long WriteRecord(long index, int len, int kind, byte[] rec)
            {
                long written = 0;
                byte t = kind == 1 ? Rec.Zero : kind == 2 ? Rec.Free : (byte)0;
                if (t != 0 && runCount > 0 && runType == t) { runCount++; }
                else
                {
                    if (runCount > 0) { byte[] rr = w.EncodeRun(runType, runStart, runCount); w.Write(rr); written += rr.Length; runCount = 0; }
                    if (t != 0) { runType = t; runStart = index; runCount = 1; }
                    else { w.Write(rec); written += rec.Length; DataBytes += len; }
                }
                if (kind == 1) ZeroChunks++;
                if (kind == 2) FreeChunks++;
                return written;
            }

            public void Finish(long total)
            {
                long t0 = StageTimes.Now();
                long written = 0;
                if (runCount > 0) { byte[] rr = w.EncodeRun(runType, runStart, runCount); w.Write(rr); written += rr.Length; runCount = 0; }
                w.Finish(total);
                if (Perf != null) Perf.Add(StageTimes.Write, t0, written);
            }
        }

        /// <summary>
        /// An exception of the source side: a read error, a source that is gone or ended early, a lost snapshot. It is reported as
        /// it is, never as a failure to write the image (T24).
        /// </summary>
        internal static bool FromSource(Exception ex)
        {
            DiskIOException d = ex as DiskIOException;
            if (d != null) return !d.Target;
            return ex is MediaErrorException || ex is SourceEndedException || ex is SnapshotLostException || ex is RawIOException;
        }

        static void DeleteQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        /// <summary>
        /// Backs up a disk (or file) into an image. spec null: no rescue mode. T24: for a physical source (RescueCapable) the first
        /// media error switches the rest of the backup to rescue mode (BackupRescue); until then every read and every record is the
        /// same as without it.
        /// </summary>
        public static void Backup(DiskSource src, string imagePath, string password, bool compress, JobSpec spec, JobContext ctx)
        {
            long size = src.Length;
            long total = (size + ChunkSize - 1) / ChunkSize;
            bool ok = false;
            // An image that already has this name is left alone until the new one is complete; a crash or an error leaves only the .partial file.
            string partial = PartialPath(imagePath), side = SidePath(imagePath);
            bool canRescue = spec != null && src.RescueCapable;
            BackupRescue rescue = null;
            if (canRescue) src.StopAtMedia = true;
            ctx.Perf.Begin();
            ctx.Report(0, size);
            foreach (string w in src.OpenWarnings) ctx.Remember(w);
            ctx.LogLeftovers();
            ctx.Log(L.F("log.writing", imagePath));
            ctx.Log(string.IsNullOrEmpty(password) ? L.T("log.noenc") : L.T("log.enc"));
            try { if (File.Exists(partial)) File.Delete(partial); }
            catch (Exception) { }       // FileMode.Create below overwrites it anyway
            if (File.Exists(side))
            {
                // T24: the temporary file of a rescue backup that crashed; it holds raw data of the source and is never used again.
                DeleteQuietly(side);
                DiagLog.Info("rescue: the temporary file of an earlier backup to this image was left behind and is deleted" + (File.Exists(side) ? " (failed: it is in use)" : ""));
            }
            try
            {
                // A failed write is turned into a clear message here; closing the file may fail again for the same reason and must not hide it.
                IOException failure = null;
                try
                {
                using (FileStream fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
                {
                    try
                    {
                        using (ImageWriter w = new ImageWriter(fs, size, src.SectorSize, ChunkSize, compress, password, src.Metadata))
                        {
                            ChunkWriter cw = new ChunkWriter(w);
                            cw.Perf = ctx.Perf;
                            MediaErrorException media;
                            long idx = BackupPipe(src, w, cw, fs, size, total, ctx, out media);
                            if (media != null)
                            {
                                // The rest of the backup, from the chunk that failed on, is the rescue part. The pipeline has ended and
                                // its reader is joined: every chunk before this one is in the image, and only this thread uses the source.
                                rescue = new BackupRescue(src, spec, ctx, cw, fs, side);
                                rescue.Run(idx, media);
                            }
                            cw.Finish(total);
                            fs.Flush(true);
                            ctx.Log(L.F("log.summary", Fmt.Size(size), Fmt.Size(fs.Length), Fmt.Size((cw.FreeChunks + cw.ZeroChunks) * ChunkSize)));
                            ctx.Perf.Report(ctx, "backup", size, StageTimes.Read, StageTimes.Encode, StageTimes.Write);
                        }
                    }
                    catch (IOException ex)
                    {
                        // The file stream is in an unknown state after a failed write, so nothing is retried here. A problem of the
                        // source (T24: also a media error, a source gone in rescue mode) is reported as it is, not as a write error.
                        if (FromSource(ex)) throw;
                        failure = ImageWriteError(ex, imagePath, fs);
                    }
                }
                }
                catch (IOException) { if (failure == null) throw; }
                if (failure != null) throw failure;
                // The new image is complete and on the disk (flushed above): only now does it take the place of the old one.
                int moveErr = ReplaceImage(partial, imagePath);
                if (moveErr != 0)
                {
                    string why = new System.ComponentModel.Win32Exception(moveErr).Message;
                    ok = true;      // the finished image stays in the .partial file; nothing is deleted
                    throw new IOException(L.F("err.image.replace", partial, imagePath, Sentence(why)));
                }
                ok = true;
                src.ReportFallbacks(ctx);
                if (src.BadBytes > 0) ctx.Warn(L.F("log.bad", Fmt.Size(src.BadBytes)));
                if (rescue != null) rescue.Report();
                else
                {
                    // T26: a volume read live with neither a lock nor a snapshot (the warning was given when it was opened).
                    string why = src.UnguardedWhy(false);
                    if (why != null) ctx.MarkInconsistent(why);
                }
            }
            finally
            {
                if (!ok) { try { File.Delete(partial); } catch (Exception) { } }
                if (rescue != null) rescue.Close();
                DeleteQuietly(side);
            }
        }

        /// <summary>
        /// P2: the backup as a pipeline, up to its end or up to the first media error of a RescueCapable source (returned in
        /// <paramref name="media"/>; the result is then the index of its chunk). The reader thread reads the chunks in order,
        /// the workers find zero chunks and encode the rest, this thread writes the records strictly in chunk order through cw
        /// (which keeps the merging of zero and free runs and the counters). Everything before the failing chunk is written; the
        /// pipeline has ended (its threads joined) when this returns or throws.
        /// </summary>
        static long BackupPipe(DiskSource src, ImageWriter w, ChunkWriter cw, FileStream fs, long size, long total, JobContext ctx, out MediaErrorException media)
        {
            media = null;
            StageTimes perf = ctx.Perf;
            long idx = 0;
            using (Pipeline p = new Pipeline(Depth, ChunkSize, ctx.Cancel))
            {
                p.Start("backup", delegate
                {
                    for (long i = 0; i < total; i++)
                    {
                        PipeItem it = p.Rent();
                        if (it == null) return;
                        long off = i * ChunkSize;
                        int len = (int)Math.Min(ChunkSize, size - off);
                        // Only a RescueCapable source read with StopAtMedia throws MediaErrorException: the first media error of a physical disk.
                        long tr = StageTimes.Now();
#if VERIFYTEST
                        PipeHooks.Read(i);
#endif
                        bool data = src.ReadChunk(off, it.Buf, len);
#if VERIFYTEST
                        PipeHooks.ReadDelay();
#endif
                        perf.Add(StageTimes.Read, tr, data ? len : 0);
                        it.Index = i; it.Len = len; it.Kind = data ? 0 : 2;
                        p.Post(it, data);
                    }
                }, Workers, delegate(PipeItem it)
                {
                    perf.Enter(StageTimes.Encode);
                    try
                    {
#if VERIFYTEST
                        PipeHooks.Work(it.Index);
#endif
                        if (IsZero(it.Buf, it.Len)) it.Kind = 1;
                        else it.Rec = w.EncodeData(it.Index, it.Buf, it.Len);
                    }
                    finally { perf.Leave(StageTimes.Encode, it.Len); }
                });
                while (idx < total)
                {
                    ctx.Cancel.ThrowIfCancellationRequested();
                    PipeItem it = p.Next();
                    if (it == null) throw new InvalidOperationException("backup: the reader ended before the last chunk");      // never: it posts every chunk or an error
                    if (it.Error != null)
                    {
                        media = it.Error as MediaErrorException;
                        if (media != null) break;
                        throw Pipeline.Rethrow(it.Error);
                    }
                    long t0 = StageTimes.Now();
#if VERIFYTEST
                    PipeHooks.Write(it.Index);
#endif
                    long n = cw.WriteRecord(it.Index, it.Len, it.Kind, it.Rec);
#if VERIFYTEST
                    PipeHooks.WriteDelay();
#endif
                    perf.Add(StageTimes.Write, t0, n);
                    p.Return(it);
                    idx++;
                    ctx.Report(Math.Min(idx * ChunkSize, size), size);
#if VERIFYTEST
                    if (TestHooks.ImageFailAt >= 0 && fs.Position >= TestHooks.ImageFailAt)
                        throw new IOException("injected", unchecked((int)(0x80070000u | (uint)TestHooks.ImageFailCode)));
                    PipeHooks.Written(idx - 1);
#endif
                }
            }
            return idx;
        }

        /// <summary>
        /// Renames the finished .partial file to the image name, replacing an older image in one step. An antivirus scanner or the
        /// search indexer often opens a file that was just closed, so access and sharing errors are repeated for a few seconds.
        /// Returns 0 or the Windows error.
        /// </summary>
        static int ReplaceImage(string partial, string imagePath)
        {
            for (int attempt = 0; ; attempt++)
            {
                if (MoveFileExW(partial, imagePath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) return 0;
                int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (attempt == 0 || (err != 5 && err != 32) || attempt >= 20)
                    DiagLog.Warn("ReplaceImage: renaming the finished .partial file failed with Win32 error " + err + ", attempt " + (attempt + 1) +
                                 ((err != 5 && err != 32) || attempt >= 20 ? ": giving up" : ": will retry"));
                if ((err != 5 && err != 32) || attempt >= 20) return err;       // 5 ACCESS_DENIED, 32 SHARING_VIOLATION
                Thread.Sleep(250);
            }
        }

        static long SafeLength(FileStream fs)
        {
            try { return fs.Length; } catch (Exception) { return -1; }
        }

        /// <summary>Turns a failed write of the image file into a message that says what, where and how far it got.</summary>
        static IOException ImageWriteError(IOException ex, string imagePath, FileStream fs)
        {
            long len = SafeLength(fs);
            string size = len >= 0 ? Fmt.Size(len) : "?";
            string drive = "";
            try { drive = Path.GetPathRoot(Path.GetFullPath(imagePath)).TrimEnd('\\'); } catch (Exception) { }
            string msg = DeviceErrors.IsDiskFull(ex) ? L.F("err.nospace.write", drive, imagePath, size) : L.F("err.image.write", imagePath, size, Sentence(ex.Message));
            return new IOException(msg, ex);
        }

        static string Sentence(string text)
        {
            text = (text ?? "").Trim();
            return text.EndsWith(".") ? text : text + ".";
        }

        /// <summary>Turns a failed read of the image file (restore, verify) into a message that says where it stopped.</summary>
        static IOException ImageReadError(IOException ex, string imagePath, FileStream fs)
        {
            long pos = -1;
            try { pos = fs.Position; } catch (Exception) { }
            return new IOException(L.F("err.image.read", imagePath, pos >= 0 ? Fmt.Size(pos) : "?", Sentence(ex.Message)), ex);
        }

        /// <summary>
        /// Copies a disk to a disk. spec null: no rescue mode. T22: for a physical source (RescueCapable) the first media error
        /// switches to the rescue copy (RescueRun.FromClone) for the rest of the job; until then every read, write, flush and
        /// reconnect is the same as without it (a successful read is the same single request; only a failed one differs).
        /// </summary>
        public static void Clone(DiskSource src, DiskTarget dst, JobSpec spec, JobContext ctx)
        {
            long size = src.Length;
            long total = (size + ChunkSize - 1) / ChunkSize;
            long skipped = 0, reached = 0;      // reached: chunks done at least once (a reconnect goes back)
            int reconnects = 0;
            bool canRescue = spec != null && src.RescueCapable && !dst.Shrinking;
            byte[] head = null;                 // the first chunk as read, kept for rescue mode
            if (canRescue) src.StopAtMedia = true;
            StageTimes perf = ctx.Perf;
            perf.Begin();
            ctx.Report(0, size);
            foreach (string w in src.OpenWarnings) ctx.Remember(w);
            ctx.LogLeftovers();
            // P2: a reader thread reads ahead (CloneDepth chunks) while this thread writes, in order. A pipeline runs from idx to
            // the end, or until a media error (rescue mode) or a lost target (reconnect); it has ended, its reader joined, before
            // either is handled, so what was read ahead past that point is dropped and only this thread touches the source.
            long idx = 0;
            while (true)
            {
                MediaErrorException media = null;
                DiskIOException lost = null;
                using (Pipeline p = new Pipeline(CloneDepth, ChunkSize, ctx.Cancel))
                {
                    long from = idx;
                    p.Start("clone", delegate
                    {
                        for (long i = from; i < total; i++)
                        {
                            PipeItem it = p.Rent();
                            if (it == null) return;
                            long off = i * ChunkSize;
                            int len = (int)Math.Min(ChunkSize, size - off);
                            long tr = StageTimes.Now();
#if VERIFYTEST
                            PipeHooks.Read(i);
#endif
                            bool data = src.ReadChunk(off, it.Buf, len);
#if VERIFYTEST
                            PipeHooks.ReadDelay();
#endif
                            perf.Add(StageTimes.Read, tr, data ? len : 0);
                            it.Index = i; it.Len = len; it.Kind = data ? 0 : 2;
                            p.Post(it, false);
                        }
                    }, 0, null);
                    for (; idx < total; idx++)
                    {
                        if ((idx & 15) == 0) ctx.Cancel.ThrowIfCancellationRequested();
                        PipeItem it = p.Next();
                        if (it == null) throw new InvalidOperationException("clone: the reader ended before the last chunk");      // never
                        if (it.Error != null)
                        {
                            // The first media error of a physical source: the rest of the job is the rescue copy.
                            media = it.Error as MediaErrorException;
                            if (media != null) break;
                            throw Pipeline.Rethrow(it.Error);
                        }
                        long off = idx * ChunkSize;
                        int len = it.Len;
                        bool data = it.Kind == 0;
                        if (canRescue && idx == 0)
                        {
                            head = new byte[len];
                            if (data) Buffer.BlockCopy(it.Buf, 0, head, 0, len);     // free space: zeros
                        }
                        if (data)
                        {
                            long tw = StageTimes.Now();
                            try
                            {
#if VERIFYTEST
                                PipeHooks.WriteTarget(idx, off);
#endif
                                dst.Write(off, it.Buf, len);
#if VERIFYTEST
                                PipeHooks.WriteDelay();
#endif
                                perf.Add(StageTimes.Write, tw, len);
                            }
                            catch (DiskIOException ex)
                            {
                                // The target dropped off the bus: wait for the same disk to come back and repeat the last writes.
                                if (!ex.Target || !ex.Gone || !dst.CanReconnect) throw;
                                if (reconnects == DiskTarget.MaxReconnects) throw ex.With(L.F("err.gone.limit", reconnects));
                                lost = ex;
                                break;
                            }
                        }
                        else if (idx >= reached) skipped += len;
                        if (idx >= reached) reached = idx + 1;
                        if ((idx & 15) == 15) ctx.Report(off + len, size);
                        p.Return(it);
#if VERIFYTEST
                        PipeHooks.Written(idx);
#endif
                    }
                }
                if (media != null)
                {
                    RescueRun.FromClone(src, dst, spec, ctx, idx * ChunkSize, media, idx == 0 ? null : head, reconnects);
                    return;
                }
                if (lost == null) break;
                reconnects++;
                long resume = dst.Reconnect(lost, reconnects, ctx);
                src.Rewind(resume);         // what is read again must not be counted as unreadable twice
                idx = resume / ChunkSize;
            }
            long tf = StageTimes.Now();
            dst.Finish(ctx);
            ctx.Perf.Add(StageTimes.Write, tf, 0);
            if (ctx.Phase == 0) ctx.Report(size, size);
            ctx.Log(L.F("log.clonesummary", Fmt.Size(size), Fmt.Size(skipped)));
            ctx.Perf.Report(ctx, "clone", size, StageTimes.Read, StageTimes.Write);
            src.ReportFallbacks(ctx);
            if (src.BadBytes > 0) ctx.Warn(L.F("log.bad", Fmt.Size(src.BadBytes)));
            if (reconnects > 0)
            {
                if (dst.Verified) ctx.Log(L.F("log.gone.verified", reconnects));
                else ctx.Warn(L.F("log.gone.noverify", reconnects));
            }
            // T26: a volume read live with neither a lock nor a snapshot (the warning was given when it was opened).
            string why = src.UnguardedWhy(false);
            if (why != null) ctx.MarkInconsistent(why);
        }

        /// <summary>Restores an image. With openTarget == null it only verifies the image.</summary>
        public static void Restore(string imagePath, string password, Func<long, DiskTarget> openTarget, JobContext ctx)
        {
            using (FileStream fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                try { RestoreFrom(fs, imagePath, password, openTarget, ctx); }
                catch (IOException ex)
                {
                    // A file that is cut short and the disks have their own messages; this is for a failing read of the image file itself.
                    if (ex is DiskIOException || ex is EndOfStreamException) throw;
                    uint hr = unchecked((uint)ex.HResult);
                    if ((hr & 0xFFFF0000u) != 0x80070000u) throw;
                    throw ImageReadError(ex, imagePath, fs);
                }
            }
        }

        static void RestoreFrom(FileStream fs, string imagePath, string password, Func<long, DiskTarget> openTarget, JobContext ctx)
        {
            using (ImageReader r = new ImageReader(fs))
            {
                ctx.Log(L.F("log.reading", imagePath));
                r.Unlock(password, ctx.Cancel);
                long size = r.Header.DiskSize;
                int cs = r.Header.ChunkSize;
                long total = r.Header.TotalChunks;
                ctx.Perf.Begin();
                ctx.Report(0, size);
                foreach (string line in ImageInfo.Describe(r, ctx.Secrets)) ctx.Log(line);
                ctx.ImageMeta = r.Metadata;

                DiskTarget dst = openTarget != null ? openTarget(size) : null;
                try
                {
                    RestorePipe(r, dst, size, cs, total, ctx);
                    if (dst != null)
                    {
                        long tf = StageTimes.Now();
                        dst.Finish(ctx);
                        ctx.Perf.Add(StageTimes.Write, tf, 0);
                        ctx.Log(L.T("log.restored"));
                        ctx.Perf.Report(ctx, "restore", size, StageTimes.ImageRead, StageTimes.Decode, StageTimes.Write);
                    }
                    else
                    {
                        ctx.Log(L.T("log.verified"));
                        ctx.Perf.Report(ctx, "verify", size, StageTimes.ImageRead, StageTimes.Decode);
                    }
                    if (ctx.Phase == 0) ctx.Report(size, size);
                }
                finally { if (dst != null) dst.Dispose(); }
            }
        }

        /// <summary>
        /// P2: restore and verify as a pipeline. The reader thread reads the records in order and checks their place (zero and free
        /// runs keep theirs; the END record is checked there too), the workers decode the data records, this thread writes the
        /// chunks to the target (none when verifying) strictly in order. An error is thrown when its turn in the order comes, so
        /// everything before it is written first. The pipeline has ended (its threads joined) when this returns or throws.
        /// </summary>
        static void RestorePipe(ImageReader r, DiskTarget dst, long size, int cs, long total, JobContext ctx)
        {
            StageTimes perf = ctx.Perf;
            // Images of this program have 1 MiB chunks; one with bigger chunks gets as many items as before P2 had slots, plus two.
            int depth = cs > ChunkSize ? Workers + 2 : Depth;
            using (Pipeline p = new Pipeline(depth, Math.Max(cs, ChunkSize), ctx.Cancel))
            {
                p.Start("restore", delegate
                {
                    long next = 0, records = 0;
                    while (true)
                    {
                        PipeItem it = p.Rent();
                        if (it == null) return;
                        long tn = StageTimes.Now();
#if VERIFYTEST
                        PipeHooks.Read(records);
#endif
                        records++;
                        RawRecord rec = r.Next();
#if VERIFYTEST
                        PipeHooks.ReadDelay();
#endif
                        perf.Add(StageTimes.ImageRead, tn, Rec.HeadSize + rec.Len + 16);
                        if (rec.Type == Rec.Raw || rec.Type == Rec.Deflate)
                        {
                            if (rec.Index != next || next >= total) throw new ImageException(L.T("err.corrupt"));
                            it.Raw = rec; it.Index = next; it.Kind = 0;
                            it.Len = (int)Math.Min(cs, size - next * cs);
                            next++;
                            p.Post(it, true);
                        }
                        else if (rec.Type == Rec.Zero || rec.Type == Rec.Free)
                        {
                            long count = r.DecodeRun(rec);
                            if (rec.Index != next || count <= 0 || count > total - next) throw new ImageException(L.T("err.corrupt"));
                            it.Index = next; it.Count = count; it.Kind = rec.Type == Rec.Zero ? 1 : 2;
                            next += count;
                            p.Post(it, false);
                        }
                        else if (rec.Type == Rec.End)
                        {
                            r.VerifyEnd(rec, next);
                            it.Kind = 3;
                            p.Post(it, false);
                            return;
                        }
                        else throw new ImageException(L.T("err.corrupt"));
                    }
                }, Workers, delegate(PipeItem it)
                {
                    perf.Enter(StageTimes.Decode);
                    try
                    {
#if VERIFYTEST
                        PipeHooks.Work(it.Index);
#endif
                        r.DecodeData(it.Raw, it.Buf, it.Len);
                        it.Raw = null;
                    }
                    finally { perf.Leave(StageTimes.Decode, it.Len); }
                });
                while (true)
                {
                    ctx.Cancel.ThrowIfCancellationRequested();
                    PipeItem it = p.Next();
                    if (it == null) throw new InvalidOperationException("restore: the reader ended before the end record");      // never
                    if (it.Error != null) throw Pipeline.Rethrow(it.Error);
                    if (it.Kind == 3) break;
#if VERIFYTEST
                    if (dst != null) PipeHooks.WriteTarget(it.Index, it.Index * cs);
#endif
                    if (it.Kind == 0)
                    {
                        if (dst != null)
                        {
                            long t0 = StageTimes.Now();
                            dst.Write(it.Index * cs, it.Buf, it.Len);
#if VERIFYTEST
                            PipeHooks.WriteDelay();
#endif
                            perf.Add(StageTimes.Write, t0, it.Len);
                        }
                        ctx.Report(Math.Min((it.Index + 1) * cs, size), size);
                    }
                    else
                    {
                        long off = it.Index * cs;
                        long len = Math.Min(it.Count * cs, size - off);
                        if (dst != null && it.Kind == 1)
                        {
                            // Zeros are real data and must be written; free space is simply skipped.
                            for (long o = 0; o < len; o += 64L << 20)
                            {
                                ctx.Cancel.ThrowIfCancellationRequested();
                                long n = Math.Min(64L << 20, len - o);
                                long tz = StageTimes.Now();
                                dst.WriteZeros(off + o, n);
#if VERIFYTEST
                                PipeHooks.WriteDelay();
#endif
                                perf.Add(StageTimes.Write, tz, n);
                                ctx.Report(off + o + n, size);
                            }
                        }
                        ctx.Report(Math.Min((it.Index + it.Count) * cs, size), size);
                    }
#if VERIFYTEST
                    PipeHooks.Written(it.Index);
#endif
                    p.Return(it);
                }
            }
        }
    }

    internal static class ImageInfo
    {
        /// <summary>Human-readable lines for an unlocked image.</summary>
        public static List<string> Describe(ImageReader r) { return Describe(r, null); }

        /// <summary>As above; secrets (may be null) collects the image's host name, volume labels and, for an image of a file, the file name.</summary>
        public static List<string> Describe(ImageReader r, ReportSecrets secrets)
        {
            List<string> lines = new List<string>();
            string model = "", created = "", host = "", style = "";
            List<string> vols = new List<string>();
            bool hasSerial = false;
            foreach (string raw in (r.Metadata ?? "").Split('\n'))
            {
                int eq = raw.IndexOf('=');
                if (eq < 0) continue;
                string k = raw.Substring(0, eq), v = raw.Substring(eq + 1).Trim();
                if (k == "model") model = v;
                else if (k == "created") created = v;
                else if (k == "host") host = v;
                else if (k == "style") style = v;
                else if (k == "serial") hasSerial = true;
                else if (k == "volume")
                {
                    string[] p = v.Split('|');
                    long len;
                    if (secrets != null && p.Length >= 3) secrets.AddLabel(p[2]);
                    if (p.Length >= 5 && long.TryParse(p[4], out len))
                        vols.Add("  " + (p[0].Length > 0 ? p[0] : "—") + "  " + p[1] + "  " + Fmt.Size(len) + (p[2].Length > 0 ? "  " + p[2] : ""));
                }
            }
            if (secrets != null)
            {
                secrets.AddHost(host);
                if (!hasSerial) secrets.AddFile(model);      // an image of a file: "model" is that file's name
            }
            lines.Add(L.F("info.disk", model.Length > 0 ? model : "—", Fmt.Size(r.Header.DiskSize), style));
            if (created.Length > 0) lines.Add(L.F("info.created", created, host));
            lines.Add(L.T(r.Header.Encrypted ? "info.enc" : "info.noenc") + (r.Header.Compressed ? ", " + L.T("info.comp") : ""));
            lines.AddRange(vols);
            return lines;
        }

        /// <summary>Short one-line summary available without the password.</summary>
        public static string Summary(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (ImageReader r = new ImageReader(fs))
            {
                string s = L.F("info.short", Fmt.Size(r.Header.DiskSize), Fmt.Size(fs.Length));
                s += "  ·  " + L.T(r.Header.Encrypted ? "info.enc" : "info.noenc");
                return s;
            }
        }
    }
}
