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
        public bool Resume;             // clone: continue an unfinished copy of the same disks (see RescueSession)
        public bool ResumeChanged;      // ... even when the source was written to since (the copy then ends with a warning)
        public int RescueBudget = 30;   // minutes spent inside failed reads after the first pass; 0 = first pass only
    }

    internal sealed class JobContext
    {
        public CancellationToken Cancel;
        public Action<string> Log;
        public volatile int Phase;      // 0 copying, 1 reading the target back; Report restarts from 0 in phase 1
        public volatile int Step;       // rescue copy: 0 first pass, 1 returning to skipped areas, 2 sector by sector, 3 writing the image from the side file
        public volatile RescueResult Rescue;    // set at the end of a job that used the rescue strategy
        long done, total, dmgBytes, laterBytes, stepDone, stepTotal;
        int dmgAreas;
        public long Done { get { return Volatile.Read(ref done); } }
        public long Total { get { return Volatile.Read(ref total); } }
        public void Report(long d, long t) { Volatile.Write(ref done, d); Volatile.Write(ref total, t); }

        /// <summary>Damage found so far: unreadable bytes and areas, and bytes skipped for a later pass.</summary>
        public void SetDamage(long bad, int areas, long later) { Volatile.Write(ref dmgBytes, bad); Volatile.Write(ref dmgAreas, areas); Volatile.Write(ref laterBytes, later); }
        public long DamageBytes { get { return Volatile.Read(ref dmgBytes); } }
        public int DamageAreas { get { return Volatile.Read(ref dmgAreas); } }
        public long LaterBytes { get { return Volatile.Read(ref laterBytes); } }

        /// <summary>Progress inside a step that has no place on the main bar (Step 3).</summary>
        public void ReportStep(long d, long t) { Volatile.Write(ref stepDone, d); Volatile.Write(ref stepTotal, t); }
        public long StepDone { get { return Volatile.Read(ref stepDone); } }
        public long StepTotal { get { return Volatile.Read(ref stepTotal); } }
    }

    internal static class Jobs
    {
        public static bool IsDisk(string endpoint) { return endpoint != null && endpoint.StartsWith("disk:", StringComparison.OrdinalIgnoreCase); }

        internal static DiskInfo FindDisk(string endpoint)
        {
            int n;
            if (!int.TryParse(endpoint.Substring(5), out n)) throw new IOException(L.F("err.nodisk", endpoint));
            foreach (DiskInfo d in DiskEnumerator.List())
                if (d.Number == n) return d;
            throw new IOException(L.F("err.nodisk", n));
        }

        static DiskSource OpenSource(JobSpec spec, JobContext ctx)
        {
            if (!IsDisk(spec.Source)) return DiskSource.OpenFile(spec.Source);
            DiskInfo d = FindDisk(spec.Source);
            DiagLog.Disk("source", d);
            ctx.Log(L.F("log.source", d.Title, Fmt.Size(d.Size)));
            bool vss = spec.Vss, live = false;
            if (vss && DiagLog.HealthStatus(d.Number) == 2)
            {
                // A snapshot makes Windows copy every changed block first, i.e. write to the failing disk: not for a disk in bad health.
                vss = false;
                live = true;
                ctx.Log(L.T("log.rescue.nosnap"));
                DiagLog.Warn("source health is bad (status shown in this session): no snapshots; NTFS volumes are locked where possible" + (spec.Smart ? " and their free space skipped" : ""));
            }
            DiskSource s = DiskSource.OpenDisk(d, vss, spec.Smart, ctx.Log, live);
            DiagLog.Info("source partition style: " + s.Style + ", sector " + s.SectorSize + " bytes, length " + s.Length + " bytes");
            return s;
        }

        /// <summary>Every safety check happens here, before anything on the target is touched.</summary>
        static DiskTarget OpenTarget(JobSpec spec, long required, JobContext ctx)
        {
            if (!IsDisk(spec.Target)) return DiskTarget.OpenFile(spec.Target, required);
            DiskInfo d = FindDisk(spec.Target);
            DiagLog.Disk("target", d);
            if (d.IsSystem) throw new IOException(L.T("err.systemtarget"));
            if (IsDisk(spec.Source) && FindDisk(spec.Source).Number == d.Number) throw new IOException(L.T("err.same"));
            if (d.Size < required) throw new IOException(L.F("err.small", Fmt.Size(d.Size), Fmt.Size(required)));
            if (!IsDisk(spec.Source))
            {
                string root = Path.GetPathRoot(Path.GetFullPath(spec.Source)).TrimEnd('\\').ToUpperInvariant();
                foreach (VolumeInfo v in d.Volumes)
                    if (root.Length > 0 && (" " + v.Letters.ToUpperInvariant() + " ").Contains(" " + root + " "))
                        throw new IOException(L.T("err.imageontarget"));
            }
            ctx.Log(L.F("log.target", d.Title, Fmt.Size(d.Size)));
            if (d.Size > required && !spec.Grow) ctx.Log(L.T("log.larger"));
            return DiskTarget.OpenDisk(d, required, spec.Grow, ctx.Log);
        }

        public static void Run(JobSpec spec, JobContext ctx)
        {
            switch (spec.Mode)
            {
                case JobMode.Backup:
                    using (DiskSource src = OpenSource(spec, ctx))
                        Engine.Backup(src, spec.Target, spec.Password, spec.Compress, ctx, spec);
                    break;
                case JobMode.Clone:
                    using (DiskSource src = OpenSource(spec, ctx))
                    {
                        // The resume check reads the target before OpenTarget changes it.
                        RescueSession rs = src.RescueCapable ? RescueSession.BeginClone(spec, src, ctx) : null;
                        using (DiskTarget dst = OpenTarget(spec, src.Length, ctx))
                        {
                            if (spec.VerifyWrite) dst.EnableVerify();
                            if (rs != null) RescueRun.Clone(src, dst, rs, spec, ctx);
                            else Engine.Clone(src, dst, ctx);
                        }
                    }
                    break;
                case JobMode.Restore:
                    Engine.Restore(spec.Source, spec.Password, delegate(long size)
                    {
                        DiskTarget dst = OpenTarget(spec, size, ctx);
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
            public RawRecord Raw;
        }

        static int Workers { get { return Math.Max(2, Math.Min(Environment.ProcessorCount, 16)); } }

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

        static bool IsZero(byte[] buf, int len)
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

        /// <summary>Writes encoded slots to the image in order, merging zero and free chunks into runs.</summary>
        sealed class RunWriter
        {
            readonly ImageWriter w;
            long runStart, runCount;
            byte runType;
            public long FreeChunks, ZeroChunks;

            public RunWriter(ImageWriter w) { this.w = w; }

            public void Put(Slot[] slots, int n)
            {
                Each(n, delegate(int i)
                {
                    Slot s = slots[i];
                    if (s.Kind != 0) return;
                    if (IsZero(s.Buf, s.Len)) s.Kind = 1;
                    else s.Rec = w.EncodeData(s.Index, s.Buf, s.Len);
                });
                for (int i = 0; i < n; i++)
                {
                    Slot s = slots[i];
                    byte t = s.Kind == 1 ? Rec.Zero : s.Kind == 2 ? Rec.Free : (byte)0;
                    if (t != 0 && runCount > 0 && runType == t) { runCount++; }
                    else
                    {
                        if (runCount > 0) { w.Write(w.EncodeRun(runType, runStart, runCount)); runCount = 0; }
                        if (t != 0) { runType = t; runStart = s.Index; runCount = 1; }
                        else { w.Write(s.Rec); s.Rec = null; }
                    }
                    if (s.Kind == 1) ZeroChunks++;
                    if (s.Kind == 2) FreeChunks++;
                }
            }

            public void End()
            {
                if (runCount > 0) w.Write(w.EncodeRun(runType, runStart, runCount));
                runCount = 0;
            }
        }

        /// <summary>
        /// Disk to image. The image is one sequential stream, so the rescue strategy (see RescueJob) works like this when the
        /// source is a disk: until the first media error the image is written directly, exactly as before. From the first
        /// error on, the rest of the disk is collected in a sparse side file next to the image (&lt;image&gt;.rescue.tmp), the
        /// damaged areas are revisited as for a clone, and then the side file is streamed into the image (and freed as it goes).
        /// Without room or sparse-file support for the side file, each damaged chunk is rescued in place, in order (no skipping ahead).
        /// The image format is unchanged; unreadable areas are zeros in it.
        /// </summary>
        public static void Backup(DiskSource src, string imagePath, string password, bool compress, JobContext ctx, JobSpec spec)
        {
            long size = src.Length;
            long total = (size + ChunkSize - 1) / ChunkSize;
            bool ok = false;
            ctx.Report(0, size);
            ctx.Log(L.F("log.writing", imagePath));
            ctx.Log(string.IsNullOrEmpty(password) ? L.T("log.noenc") : L.T("log.enc"));
            RescueSession rs = null;
            RescueJob rj = null;
            string sidePath = imagePath + ".rescue.tmp";
            if (src.RescueCapable && spec != null)
            {
                rs = RescueSession.ForBackup(spec, src, ctx);
                rj = new RescueJob(src, rs.Map, ctx, spec.RescueBudget);
                // A side file left by an earlier backup to this image that did not end (power loss, a killed process).
                try { if (File.Exists(sidePath)) { File.Delete(sidePath); DiagLog.Info("stale rescue side file deleted: " + DiagLog.Clean(sidePath)); } }
                catch (Exception ex) { DiagLog.Warn("stale rescue side file could not be deleted: " + ex.Message); }
            }
            RawDevice side = null;
            long unreleased = 0;
            try
            {
                using (FileStream fs = new FileStream(imagePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
                using (ImageWriter w = new ImageWriter(fs, size, src.SectorSize, ChunkSize, compress, password, src.Metadata))
                {
                    Slot[] slots = MakeSlots();
                    RunWriter runs = new RunWriter(w);
                    long idx = 0, pending = -1, sideFrom = 0, skipUntil = -1;
                    int mode = rj == null ? -1 : 0;     // -1 plain; 0 first pass, direct; 1 damaged chunks rescued in place; 2 the rest from the side file
                    while (idx < total)
                    {
                        ctx.Cancel.ThrowIfCancellationRequested();
                        int n = 0;
                        long failAt = -1;
                        while (n < slots.Length && idx < total)
                        {
                            Slot s = slots[n];
                            long off = idx * ChunkSize;
                            s.Index = idx;
                            s.Len = (int)Math.Min(ChunkSize, size - off);
                            if (mode < 0) s.Kind = src.ReadChunk(off, s.Buf, s.Len) ? 0 : 2;
                            else if (mode == 2)
                            {
                                if (rs.Map.AllIs(off, s.Len, RState.Free)) s.Kind = 2;
                                else { side.ReadAt(off, s.Buf, 0, s.Len); s.Kind = 0; }
                            }
                            else if (mode == 1 && off < skipUntil)
                            {
                                // Skipped after a failure (and never read: an image is written in order): zeros, counted as not read.
                                Array.Clear(s.Buf, 0, s.Len);
                                s.Kind = 1;
                            }
                            else if (idx == pending) { skipUntil = InPlace(rj, off, s); pending = -1; }
                            else
                            {
                                int k = rj.Chunk(off, s.Buf, s.Len);
                                if (k < 0 && mode == 0) { failAt = idx; break; }
                                if (k < 0) skipUntil = InPlace(rj, off, s);
                                else { rj.Done(off, s.Len, k); s.Kind = k; }
                            }
                            n++; idx++;
                        }
                        runs.Put(slots, n);
                        if (mode == 2)
                        {
                            if (n > 0 && !side.ZeroData(slots[0].Index * ChunkSize, (long)n * ChunkSize))
                            {
                                if (unreleased == 0) DiagLog.Warn("rescue side file: space could not be given back to the file system (FSCTL_SET_ZERO_DATA failed); it stays in use until the file is deleted");
                                unreleased += (long)n * ChunkSize;
                            }
                            ctx.ReportStep(Math.Min(idx * ChunkSize, size) - sideFrom, size - sideFrom);
                        }
                        else if (rj != null) rj.Progress();
                        else ctx.Report(Math.Min(idx * ChunkSize, size), size);
                        if (failAt < 0) continue;

                        // First media error: everything before it is in the image; decide how to go on.
                        idx = failAt;
                        long failOff = failAt * ChunkSize;
                        side = RescueRun.OpenSide(sidePath, src, failOff, size, ctx);
                        if (side == null)
                        {
                            // In place, the first pass can never come back: its failed reads count against the time limit too.
                            mode = 1; pending = failAt;
                            rj.CountPass1 = true;
                            rj.AddSpent(rj.LastFailMs);
                            continue;
                        }
                        RescueSink sink = RescueRun.SideSink(side);
                        rj.SkipAfter(failOff + Math.Min(ChunkSize, size - failOff));
                        rj.Pass1(sink, slots[0].Buf);
                        rj.Pass2(sink, 0, size);
                        rj.Pass3(sink, 0, size);
                        rj.End();
                        mode = 2;
                        sideFrom = failOff;
                        ctx.ReportStep(0, size - sideFrom);
                        ctx.Step = 3;
                        DiagLog.Info("writing the image from the side file, from offset " + failOff);
                    }
                    if (rj != null && mode != 2) rj.End();
                    runs.End();
                    w.Finish(total);
                    fs.Flush(true);
                    ctx.Step = 0;
                    ctx.Log(L.F("log.summary", Fmt.Size(size), Fmt.Size(fs.Length), Fmt.Size((runs.FreeChunks + runs.ZeroChunks) * ChunkSize)));
                }
                if (src.BadBytes > 0) ctx.Log(L.F("log.bad", Fmt.Size(src.BadBytes)));
                if (unreleased > 0) DiagLog.Warn("rescue side file: " + unreleased + " bytes were not given back while the image was written");
                if (rj != null) RescueRun.Finish(rj, rs, src, ctx);
                ok = true;
            }
            finally
            {
                if (side != null) { side.Dispose(); try { File.Delete(sidePath); } catch (Exception) { } }
                if (!ok) { try { File.Delete(imagePath); } catch (Exception) { } }
            }
        }

        /// <summary>
        /// Image without a side file, a chunk whose first read failed: rescued in place while the time limit lasts (otherwise
        /// zeros, and it stays unread). Once the limit is used up, the next skip size after a failure is not read at all
        /// (1 MiB, doubling up to 64 MiB, as in the first pass): the image cannot come back to it, so skipping earlier would
        /// lose readable data, while skipping later keeps a large damaged area from costing one slow failed read per chunk.
        /// Returns the end of the skipped part.
        /// </summary>
        static long InPlace(RescueJob rj, long off, Slot s)
        {
            if (!rj.OutOfBudget) rj.RescueInPlace(off, s.Buf, s.Len);
            else Array.Clear(s.Buf, 0, s.Len);
            s.Kind = 0;
            if (!rj.OutOfBudget) return -1;
            long from = off + s.Len;
            return from + rj.SkipAfter(from);
        }

        public static void Clone(DiskSource src, DiskTarget dst, JobContext ctx)
        {
            long size = src.Length;
            long total = (size + ChunkSize - 1) / ChunkSize;
            byte[] buf = new byte[ChunkSize];
            long skipped = 0;
            ctx.Report(0, size);
            for (long idx = 0; idx < total; idx++)
            {
                if ((idx & 15) == 0) ctx.Cancel.ThrowIfCancellationRequested();
                long off = idx * ChunkSize;
                int len = (int)Math.Min(ChunkSize, size - off);
                if (src.ReadChunk(off, buf, len)) dst.Write(off, buf, len);
                else skipped += len;
                if ((idx & 15) == 15) ctx.Report(off + len, size);
            }
            dst.Finish(ctx);
            if (ctx.Phase == 0) ctx.Report(size, size);
            ctx.Log(L.F("log.clonesummary", Fmt.Size(size), Fmt.Size(skipped)));
            if (src.BadBytes > 0) ctx.Log(L.F("log.bad", Fmt.Size(src.BadBytes)));
        }

        /// <summary>Restores an image. With openTarget == null it only verifies the image.</summary>
        public static void Restore(string imagePath, string password, Func<long, DiskTarget> openTarget, JobContext ctx)
        {
            using (FileStream fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (ImageReader r = new ImageReader(fs))
            {
                ctx.Log(L.F("log.reading", imagePath));
                r.Unlock(password);
                long size = r.Header.DiskSize;
                int cs = r.Header.ChunkSize;
                long total = r.Header.TotalChunks;
                ctx.Report(0, size);
                foreach (string line in ImageInfo.Describe(r)) ctx.Log(line);

                DiskTarget dst = openTarget != null ? openTarget(size) : null;
                try
                {
                    List<Slot> batch = new List<Slot>();
                    Slot[] slots = new Slot[Workers];
                    long next = 0;
                    bool finished = false;
                    while (!finished)
                    {
                        ctx.Cancel.ThrowIfCancellationRequested();
                        RawRecord rec = r.Next();
                        if (rec.Type == Rec.Raw || rec.Type == Rec.Deflate)
                        {
                            if (rec.Index != next || next >= total) throw new ImageException(L.T("err.corrupt"));
                            int k = batch.Count;
                            if (slots[k] == null) { slots[k] = new Slot(); if (cs > ChunkSize) slots[k].Buf = new byte[cs]; }
                            Slot s = slots[k];
                            s.Raw = rec; s.Index = next;
                            s.Len = (int)Math.Min(cs, size - next * cs);
                            batch.Add(s);
                            next++;
                            if (batch.Count == slots.Length) Flush(r, dst, batch, cs, size, ctx);
                            continue;
                        }
                        Flush(r, dst, batch, cs, size, ctx);
                        if (rec.Type == Rec.Zero || rec.Type == Rec.Free)
                        {
                            long count = r.DecodeRun(rec);
                            if (rec.Index != next || count <= 0 || count > total - next) throw new ImageException(L.T("err.corrupt"));
                            long off = next * cs;
                            long len = Math.Min(count * cs, size - off);
                            if (dst != null && rec.Type == Rec.Zero)
                            {
                                // Zeros are real data and must be written; free space is simply skipped.
                                for (long o = 0; o < len; o += 64L << 20)
                                {
                                    ctx.Cancel.ThrowIfCancellationRequested();
                                    long n = Math.Min(64L << 20, len - o);
                                    dst.WriteZeros(off + o, n);
                                    ctx.Report(off + o + n, size);
                                }
                            }
                            next += count;
                            ctx.Report(Math.Min(next * cs, size), size);
                        }
                        else if (rec.Type == Rec.End)
                        {
                            r.VerifyEnd(rec, next);
                            finished = true;
                        }
                        else throw new ImageException(L.T("err.corrupt"));
                    }
                    if (dst != null) { dst.Finish(ctx); ctx.Log(L.T("log.restored")); }
                    else ctx.Log(L.T("log.verified"));
                    if (ctx.Phase == 0) ctx.Report(size, size);
                }
                finally { if (dst != null) dst.Dispose(); }
            }
        }

        static void Flush(ImageReader r, DiskTarget dst, List<Slot> batch, int cs, long size, JobContext ctx)
        {
            if (batch.Count == 0) return;
            Each(batch.Count, delegate(int i)
            {
                Slot s = batch[i];
                r.DecodeData(s.Raw, s.Buf, s.Len);
                s.Raw = null;
            });
            if (dst != null)
                foreach (Slot s in batch) dst.Write(s.Index * cs, s.Buf, s.Len);
            Slot last = batch[batch.Count - 1];
            ctx.Report(Math.Min((last.Index + 1) * cs, size), size);
            batch.Clear();
        }
    }

    internal static class ImageInfo
    {
        /// <summary>Human-readable lines for an unlocked image.</summary>
        public static List<string> Describe(ImageReader r)
        {
            List<string> lines = new List<string>();
            string model = "", created = "", host = "", style = "";
            List<string> vols = new List<string>();
            foreach (string raw in (r.Metadata ?? "").Split('\n'))
            {
                int eq = raw.IndexOf('=');
                if (eq < 0) continue;
                string k = raw.Substring(0, eq), v = raw.Substring(eq + 1).Trim();
                if (k == "model") model = v;
                else if (k == "created") created = v;
                else if (k == "host") host = v;
                else if (k == "style") style = v;
                else if (k == "volume")
                {
                    string[] p = v.Split('|');
                    long len;
                    if (p.Length >= 5 && long.TryParse(p[4], out len))
                        vols.Add("  " + (p[0].Length > 0 ? p[0] : "—") + "  " + p[1] + "  " + Fmt.Size(len) + (p[2].Length > 0 ? "  " + p[2] : ""));
                }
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
