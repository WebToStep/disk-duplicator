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
    }

    internal sealed class JobContext
    {
        public CancellationToken Cancel;
        public Action<string> Log;
        public volatile int Phase;      // 0 copying, 1 reading the target back; Report restarts from 0 in phase 1
        /// <summary>Personal details met during the job (volume labels and host name from an image, disks opened); only used to clean error reports.</summary>
        public readonly ReportSecrets Secrets = new ReportSecrets();
        long done, total;
        public long Done { get { return Volatile.Read(ref done); } }
        public long Total { get { return Volatile.Read(ref total); } }
        public void Report(long d, long t) { Volatile.Write(ref done, d); Volatile.Write(ref total, t); }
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

        static DiskSource OpenSource(JobSpec spec, JobContext ctx)
        {
            if (!IsDisk(spec.Source)) return DiskSource.OpenFile(spec.Source);
            DiskInfo d = FindDisk(spec.Source);
            ctx.Secrets.AddDisk(d);
            ctx.Log(L.F("log.source", d.Title, Fmt.Size(d.Size)));
            return DiskSource.OpenDisk(d, spec.Vss, spec.Vss && spec.Smart, ctx.Log);
        }

        /// <summary>Every safety check happens here, before anything on the target is touched.</summary>
        static DiskTarget OpenTarget(JobSpec spec, long required, JobContext ctx)
        {
            if (!IsDisk(spec.Target)) return DiskTarget.OpenFile(spec.Target, required);
            DiskInfo d = FindDisk(spec.Target);
            ctx.Secrets.AddDisk(d);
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
                        Engine.Backup(src, spec.Target, spec.Password, spec.Compress, ctx);
                    break;
                case JobMode.Clone:
                    using (DiskSource src = OpenSource(spec, ctx))
                    using (DiskTarget dst = OpenTarget(spec, src.Length, ctx))
                    {
                        if (spec.VerifyWrite) dst.EnableVerify();
                        Engine.Clone(src, dst, ctx);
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

        public static void Backup(DiskSource src, string imagePath, string password, bool compress, JobContext ctx)
        {
            long size = src.Length;
            long total = (size + ChunkSize - 1) / ChunkSize;
            bool ok = false;
            ctx.Report(0, size);
            ctx.Log(L.F("log.writing", imagePath));
            ctx.Log(string.IsNullOrEmpty(password) ? L.T("log.noenc") : L.T("log.enc"));
            try
            {
                using (FileStream fs = new FileStream(imagePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
                using (ImageWriter w = new ImageWriter(fs, size, src.SectorSize, ChunkSize, compress, password, src.Metadata))
                {
                    Slot[] slots = MakeSlots();
                    long idx = 0, runStart = 0, runCount = 0, freeChunks = 0, zeroChunks = 0;
                    byte runType = 0;
                    while (idx < total)
                    {
                        ctx.Cancel.ThrowIfCancellationRequested();
                        int n = 0;
                        while (n < slots.Length && idx < total)
                        {
                            Slot s = slots[n];
                            long off = idx * ChunkSize;
                            s.Index = idx;
                            s.Len = (int)Math.Min(ChunkSize, size - off);
                            s.Kind = src.ReadChunk(off, s.Buf, s.Len) ? 0 : 2;
                            n++; idx++;
                        }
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
                            if (s.Kind == 1) zeroChunks++;
                            if (s.Kind == 2) freeChunks++;
                        }
                        ctx.Report(Math.Min(idx * ChunkSize, size), size);
                    }
                    if (runCount > 0) w.Write(w.EncodeRun(runType, runStart, runCount));
                    w.Finish(total);
                    fs.Flush(true);
                    ctx.Log(L.F("log.summary", Fmt.Size(size), Fmt.Size(fs.Length), Fmt.Size((freeChunks + zeroChunks) * ChunkSize)));
                }
                if (src.BadBytes > 0) ctx.Log(L.F("log.bad", Fmt.Size(src.BadBytes)));
                ok = true;
            }
            finally
            {
                if (!ok) { try { File.Delete(imagePath); } catch (Exception) { } }
            }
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
                foreach (string line in ImageInfo.Describe(r, ctx.Secrets)) ctx.Log(line);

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
