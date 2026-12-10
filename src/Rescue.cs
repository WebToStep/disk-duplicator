using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    /// <summary>State of a byte range of the source during a rescue copy.</summary>
    internal enum RState { Untried = 0, Copied = 1, Free = 2, Unread = 3, Bad = 4 }

    /// <summary>
    /// Map of the source: a sorted list of contiguous ranges [start, length, state] covering the whole disk, neighbours with
    /// the same state merged. Byte granular (a bad area is known to the sector). Per-state byte and range counts are kept up
    /// to date, so progress and damage figures cost nothing to read.
    /// </summary>
    internal sealed class RescueMap
    {
        struct R
        {
            public long Start, Len;
            public RState S;
            public R(long start, long len, RState s) { Start = start; Len = len; S = s; }
        }

        static readonly string[] Names = { "untried", "copied", "skipped-free", "unread", "bad" };
        readonly List<R> list = new List<R>();
        readonly long[] bytes = new long[5];
        readonly int[] counts = new int[5];
        public readonly long Size;

        public RescueMap(long size) : this(size, false) { }

        RescueMap(long size, bool empty)
        {
            Size = size;
            if (size > 0 && !empty) { Ins(0, new R(0, size, RState.Untried)); bytes[0] = size; }
        }

        void Ins(int i, R r) { list.Insert(i, r); counts[(int)r.S]++; }
        void Rem(int i, int n) { for (int k = i; k < i + n; k++) counts[(int)list[k].S]--; list.RemoveRange(i, n); }

        public long Bytes(RState s) { return bytes[(int)s]; }
        /// <summary>Number of separate ranges in this state (neighbours are merged, so: areas).</summary>
        public int Count(RState s) { return counts[(int)s]; }
        /// <summary>Copied, free and bad: what needs no more work.</summary>
        public long Settled { get { return bytes[1] + bytes[2] + bytes[4]; } }
        public int RangeCount { get { return list.Count; } }

        int Find(long off)
        {
            int lo = 0, hi = list.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (list[mid].Start <= off) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        public void Set(long start, long len, RState s)
        {
            if (start < 0) { len += start; start = 0; }
            if (start + len > Size) len = Size - start;
            if (len <= 0) return;
            long end = start + len;
            int i = Find(start);
            int j = i;
            while (j < list.Count && list[j].Start < end)
            {
                R r = list[j];
                bytes[(int)r.S] -= Math.Min(end, r.Start + r.Len) - Math.Max(start, r.Start);
                j++;
            }
            R first = list[i], last = list[j - 1];
            Rem(i, j - i);
            int k = i;
            if (first.Start < start) Ins(k++, new R(first.Start, start - first.Start, first.S));
            int m = k;
            Ins(k++, new R(start, len, s));
            long lastEnd = last.Start + last.Len;
            if (lastEnd > end) Ins(k, new R(end, lastEnd - end, last.S));
            bytes[(int)s] += len;
            if (m + 1 < list.Count && list[m + 1].S == s) { R a = list[m]; a.Len += list[m + 1].Len; Rem(m + 1, 1); list[m] = a; }
            if (m > 0 && list[m - 1].S == s) { R a = list[m - 1]; a.Len += list[m].Len; Rem(m, 1); list[m - 1] = a; }
        }

        /// <summary>The first range in state s that ends after pos, clipped to start at pos or later.</summary>
        public bool Next(RState s, long pos, out long a, out long b)
        {
            a = b = 0;
            if (pos >= Size || list.Count == 0) return false;
            for (int i = Find(Math.Max(0, pos)); i < list.Count; i++)
            {
                R r = list[i];
                if (r.S != s) continue;
                a = Math.Max(pos, r.Start);
                b = r.Start + r.Len;
                if (a < b) return true;
            }
            return false;
        }

        /// <summary>A copy of the ranges in state s inside [lo, hi): { start, end }.</summary>
        public List<long[]> Ranges(RState s, long lo, long hi)
        {
            List<long[]> res = new List<long[]>();
            if (list.Count == 0 || lo >= hi) return res;
            for (int i = Find(Math.Max(0, lo)); i < list.Count && list[i].Start < hi; i++)
            {
                R r = list[i];
                if (r.S != s) continue;
                long a = Math.Max(lo, r.Start), b = Math.Min(hi, r.Start + r.Len);
                if (a < b) res.Add(new long[] { a, b });
            }
            return res;
        }

        /// <summary>True when the whole span is in state s.</summary>
        public bool AllIs(long start, long len, RState s)
        {
            if (list.Count == 0) return false;
            R r = list[Find(start)];
            return r.S == s && r.Start + r.Len >= start + len;
        }

        /// <summary>Unreadable areas: neighbouring bad and unread ranges merged, { start, length }.</summary>
        public List<long[]> Losses()
        {
            List<long[]> res = new List<long[]>();
            foreach (R r in list)
            {
                if (r.S != RState.Bad && r.S != RState.Unread) continue;
                if (res.Count > 0)
                {
                    long[] p = res[res.Count - 1];
                    if (p[0] + p[1] == r.Start) { p[1] += r.Len; continue; }
                }
                res.Add(new long[] { r.Start, r.Len });
            }
            return res;
        }

        public void Write(StringBuilder sb)
        {
            foreach (R r in list)
                sb.Append(r.Start.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(r.Len.ToString(CultureInfo.InvariantCulture))
                  .Append(' ').Append(Names[(int)r.S]).Append('\n');
        }

        /// <summary>Reads the range lines of a map file; null unless they cover exactly [0, size) in order.</summary>
        public static RescueMap Parse(List<string> lines, long size)
        {
            RescueMap m = new RescueMap(size, true);
            long pos = 0;
            foreach (string line in lines)
            {
                string[] p = line.Trim().Split(' ');
                if (p.Length != 3) return null;
                long s, l;
                if (!long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out s) ||
                    !long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out l)) return null;
                int st = Array.IndexOf(Names, p[2]);
                if (st < 0 || s != pos || l <= 0) return null;
                if (m.list.Count > 0 && m.list[m.list.Count - 1].S == (RState)st)
                {
                    R a = m.list[m.list.Count - 1]; a.Len += l; m.list[m.list.Count - 1] = a;
                }
                else m.Ins(m.list.Count, new R(s, l, (RState)st));
                m.bytes[st] += l;
                pos += l;
            }
            return pos == size && size > 0 ? m : null;
        }

        public string Summary()
        {
            return "copied " + bytes[1] + ", skipped-free " + bytes[2] + ", bad " + bytes[4] + " in " + counts[4] + " areas, unread " + bytes[3] +
                   " in " + counts[3] + " areas, untried " + bytes[0] + " bytes; " + list.Count + " ranges";
        }
    }

    /// <summary>What a rescue copy could not read, for the end of the job.</summary>
    internal sealed class RescueResult
    {
        public long BadBytes, BudgetBytes, Largest;
        public int Areas;
        public List<long[]> Losses = new List<long[]>();
        public List<string> Notes = new List<string>();     // reasons the copy may be inconsistent although everything was read
        public string MapPath;
        public long Lost { get { return BadBytes + BudgetBytes; } }
        public bool HasLoss { get { return Lost > 0; } }
        /// <summary>Not a clean success: unreadable areas, or a note (exit code 3, Warn colour).</summary>
        public bool Warn { get { return HasLoss || Notes.Count > 0; } }
    }

    /// <summary>
    /// Change markers of a source disk's NTFS volumes, to notice between two runs of a copy that the source was written to
    /// (Windows mounted it again, files were changed). Read-only queries; a USN journal is never created.
    ///   usn:&lt;journal id&gt;:&lt;next USN&gt;:&lt;NTFS serial&gt;   when the volume has a USN journal (FSCTL_QUERY_USN_JOURNAL)
    ///   ntfs:&lt;NTFS serial&gt;:&lt;MFT valid data length&gt;:&lt;free clusters&gt;   otherwise (FSCTL_GET_NTFS_VOLUME_DATA)
    ///   ?   the volume could not be queried
    /// Text form: "volume=marker|volume=marker", volumes sorted.
    /// </summary>
    internal static class SourceMarkers
    {
        public static string Query(List<VolumeInfo> vols, Func<VolumeInfo, SafeFileHandle> held)
        {
            SortedDictionary<string, string> m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (vols != null)
                foreach (VolumeInfo v in vols)
                {
                    if (v.FileSystem != "NTFS" || string.IsNullOrEmpty(v.Name) || m.ContainsKey(v.Name)) continue;
                    m[v.Name] = One(v, held != null ? held(v) : null);
                }
            return Join(m);
        }

        static string One(VolumeInfo v, SafeFileHandle h)
        {
            bool own = false;
            try
            {
                if (h == null)
                {
                    h = Native.CreateFileW(v.Name.TrimEnd('\\'), Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                    own = true;
                    if (h.IsInvalid) return "?";
                }
                byte[] nt = new byte[128], u = new byte[128];
                bool ntOk = Native.IoctlOut(h, Native.FSCTL_GET_NTFS_VOLUME_DATA, nt);
                bool uOk = Native.IoctlOut(h, Native.FSCTL_QUERY_USN_JOURNAL, u);
                string serial = ntOk ? BitConverter.ToUInt64(nt, 0).ToString("x16", CultureInfo.InvariantCulture) : "-";
                if (uOk)
                    return "usn:" + BitConverter.ToUInt64(u, 0).ToString("x16", CultureInfo.InvariantCulture) + ":" +
                           BitConverter.ToInt64(u, 16).ToString(CultureInfo.InvariantCulture) + ":" + serial;
                if (ntOk)
                    return "ntfs:" + serial + ":" + BitConverter.ToInt64(nt, 48).ToString(CultureInfo.InvariantCulture) + ":" +
                           BitConverter.ToInt64(nt, 24).ToString(CultureInfo.InvariantCulture);
                return "?";
            }
            catch (Exception) { return "?"; }
            finally { if (own && h != null) h.Dispose(); }
        }

        static SortedDictionary<string, string> Parse(string s)
        {
            SortedDictionary<string, string> m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in (s ?? "").Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) m[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            return m;
        }

        static string Join(SortedDictionary<string, string> m)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in m) { if (sb.Length > 0) sb.Append('|'); sb.Append(kv.Key).Append('=').Append(kv.Value); }
            return sb.ToString();
        }

        /// <summary>New markers, keeping the earlier one of a volume that cannot be queried now (e.g. the source just dropped out).</summary>
        public static string Merge(string before, string now)
        {
            SortedDictionary<string, string> a = Parse(before), b = Parse(now);
            foreach (KeyValuePair<string, string> kv in b)
                if (kv.Value != "?" || !a.ContainsKey(kv.Key)) a[kv.Key] = kv.Value;
            return Join(a);
        }

        /// <summary>Null when every volume that had a marker still has the same one; otherwise what changed.</summary>
        public static string Diff(string saved, string now)
        {
            SortedDictionary<string, string> a = Parse(saved), b = Parse(now);
            foreach (KeyValuePair<string, string> kv in a)
            {
                if (kv.Value == "?") continue;      // never known: nothing to compare
                string n;
                if (!b.TryGetValue(kv.Key, out n)) return "volume " + kv.Key + " is no longer there";
                if (n == "?") return "volume " + kv.Key + " cannot be queried any more";
                if (n != kv.Value) return "volume " + kv.Key + " changed (" + kv.Value + " -> " + n + ")";
            }
            return null;
        }

#if VERIFYTEST
        /// <summary>Test builds only: DDUP_TEST_MARKER=value gives a file source one pretend volume with this marker.</summary>
        public static string TestMarker()
        {
            string t = Environment.GetEnvironmentVariable("DDUP_TEST_MARKER");
            return string.IsNullOrEmpty(t) ? null : "test=" + t;
        }
#endif
    }

    internal delegate void RescueSink(long offset, byte[] buf, int bufOffset, int count);

    /// <summary>
    /// The rescue strategy for a source that may be failing (the order ddrescue uses: easy data first, hard parts later).
    ///  Pass 1, fast copy: sequential 1 MiB reads, as fast as a normal copy while reads succeed. A media error is not retried:
    ///    the chunk is left "unread" and the next skip size (1 MiB, doubling with every error up to 64 MiB, back to 1 MiB after
    ///    8 MiB read without error) is skipped and left "unread" too. 8 slow but successful reads in a row are only logged.
    ///  Pass 2, trim: each unread range is read in 64 KiB pieces forward from its start up to the first failure, then backward
    ///    from its end up to the first failure.
    ///  Pass 3, scrape: what is still unread, 64 KiB at a time, once. A failed piece is read sector by sector only if the failed
    ///    read took under 3 s, otherwise it is bad at once; sector by sector: 16 failures in a row or a failure over 10 s make
    ///    the rest of the piece bad.
    ///  Budget: passes 2 and 3 stop once the time spent inside failed reads exceeds it (0: they do not run). What is still
    ///    unread then becomes zeros and is reported as not read because of the time limit.
    /// A device that stops answering ends the job at once (DeviceLostException); nothing is zero-filled because of it.
    /// </summary>
    internal sealed class RescueJob
    {
        public const int Piece = 65536;
        public const long SkipMin = 1L << 20, SkipMax = 64L << 20, SkipReset = 8L << 20;
        public const int SectorLevelMaxMs = 3000, SlowOkMs = 5000, SlowOkRun = 8, PersistMs = 30000;

        readonly DiskSource src;
        readonly JobContext ctx;
        public readonly RescueMap Map;
        readonly long size, budgetMs;
        readonly int budgetMin, sector;
        readonly byte[] pbuf = new byte[Piece];
        long spentMs, skip = SkipMin, okRun, pass1Failures, skips, reopenedAt = long.MaxValue;
        int slowRun, sectorLogged, inPlace, lastPersist = Environment.TickCount, persistMs = PersistMs;
        bool slowWarned, seenMedia, budgetLogged;
        public Action Persist;          // called about every 30 s from the job thread
        public Action HeadUnreadable;   // the first chunk failed in pass 1
        public bool ReopenFree;         // clone: free space classed by an older bitmap is checked again when the bitmaps change
        public long ReopenFrom;         // ... from this offset on (the first chunk is never reopened)
        public bool CountPass1;         // image without a side file: failed first-pass reads count against the budget too
        public int LastFailMs;          // duration of the last failed first-pass read

        public RescueJob(DiskSource src, RescueMap map, JobContext ctx, int budgetMinutes)
        {
            this.src = src; this.ctx = ctx; Map = map;
            size = map.Size;
            budgetMin = Math.Max(0, budgetMinutes);
            budgetMs = budgetMin * 60000L;
            sector = Math.Max(512, src.SectorSize);
            src.Rescue = true;
#if VERIFYTEST
            string pm = Environment.GetEnvironmentVariable("DDUP_TEST_PERSISTMS");      // test builds only: a shorter map interval
            if (!string.IsNullOrEmpty(pm)) persistMs = int.Parse(pm, CultureInfo.InvariantCulture);
#endif
        }

        public long SpentMs { get { return spentMs; } }

        /// <summary>True when no more time may be spent on failed reads.</summary>
        public bool OutOfBudget { get { return spentMs >= budgetMs; } }

        public void AddSpent(int ms) { spentMs += Math.Max(0, ms); }

        /// <summary>
        /// Free space recorded by an older allocation bitmap is checked against the current one (after the snapshots were
        /// dropped, or when a copy is continued): whatever may hold data now is tried again.
        /// </summary>
        public void Revalidate(string why)
        {
            if (!ReopenFree) return;
            long n = 0;
            foreach (long[] f in Map.Ranges(RState.Free, ReopenFrom, size))
                foreach (long[] u in src.UsedRuns(f[0], f[1]))
                {
                    Map.Set(u[0], u[1] - u[0], RState.Untried);
                    n += u[1] - u[0];
                    if (u[0] < reopenedAt) reopenedAt = u[0];
                }
            DiagLog.Info("free space re-checked (" + why + "): " + n + " bytes classed free before may hold data now and are copied again");
            Publish();
        }

        /// <summary>Pass 1 read of one chunk: 0 data, 2 free space, -1 media error (the chunk is marked unread). Successes are marked by Done.</summary>
        public int Chunk(long off, byte[] buf, int len)
        {
#if VERIFYTEST
            if (src.TestCancelAt >= 0 && off + len > src.TestCancelAt) { DiagLog.Info("test hook: cancelling at offset " + off); throw new OperationCanceledException(); }
#endif
            int t0 = Environment.TickCount;
            bool any;
            try { any = src.ReadSpan(off, buf, 0, len); }
            catch (MediaErrorException e) { Failed1(off, len, e); return -1; }
            int el = Environment.TickCount - t0;
            if (el > SlowOkMs)
            {
                if (++slowRun >= SlowOkRun && !slowWarned)
                {
                    slowWarned = true;
                    DiagLog.Warn("pass 1: " + SlowOkRun + " reads in a row took over " + SlowOkMs + " ms each but succeeded (slow area ending at offset " + (off + len) + "); readable data is not skipped, the copy goes on");
                }
            }
            else { slowRun = 0; slowWarned = false; }
            okRun += len;
            if (okRun >= SkipReset && skip != SkipMin)
            {
                skip = SkipMin;
                DiagLog.Info("pass 1: " + (SkipReset >> 20) + " MiB read without errors up to offset " + (off + len) + "; skip size back to " + (SkipMin >> 20) + " MiB");
            }
            return any ? 0 : 2;
        }

        public void Done(long off, int len, int kind)
        {
            Map.Set(off, len, kind == 0 ? RState.Copied : RState.Free);
        }

        void Failed1(long off, int len, MediaErrorException e)
        {
            pass1Failures++;
            Map.Set(off, len, RState.Unread);
            okRun = 0; slowRun = 0;
            LastFailMs = Math.Max(0, e.ElapsedMs);
            if (CountPass1) spentMs += LastFailMs;
            if (!seenMedia)
            {
                seenMedia = true;
                ctx.Log(L.F(budgetMs == 0 ? "log.rescue.first0" : "log.rescue.first", Fmt.Size(off)));
                int locked0 = src.Locked.Count, unlocked0 = src.Unlocked.Count;
                if (src.DropSnapshots())
                {
                    ctx.Log(L.T("log.rescue.snapdrop"));
                    if (src.Dropped.Count > 0)
                    {
                        string vols = string.Join(", ", src.Dropped.ToArray());
                        ctx.Log(L.F("log.rescue.snapmixed", vols));
                        DiagLog.Warn("snapshots dropped at offset " + off + " for " + vols + ": data copied before comes from the snapshots, the rest from the live volumes");
                    }
                    if (src.Locked.Count > locked0) ctx.Log(L.F("log.rescue.locked", string.Join(", ", src.Locked.GetRange(locked0, src.Locked.Count - locked0).ToArray())));
                    if (src.Unlocked.Count > unlocked0) ctx.Log(L.F("log.rescue.inuse", string.Join(", ", src.Unlocked.GetRange(unlocked0, src.Unlocked.Count - unlocked0).ToArray())));
                    Revalidate("snapshots dropped");
                }
            }
            if (off == 0 && HeadUnreadable != null) HeadUnreadable();
            if (pass1Failures <= 200)
                DiagLog.Warn("pass 1: media error reading " + len + " bytes at offset " + off + " (error " + e.Code + ", " + e.ElapsedMs + " ms): left unread for later");
            else if (pass1Failures == 201) DiagLog.Warn("pass 1: further media errors are only counted");
            Publish();
        }

        /// <summary>After a pass-1 failure: leaves the next skip-size bytes of the untried area at <paramref name="from"/> unread. Returns the bytes skipped.</summary>
        public long SkipAfter(long from)
        {
            long a, b, n = 0;
            if (Map.Next(RState.Untried, from, out a, out b) && a == from)
            {
                n = Math.Min(skip, b - from);
                Map.Set(from, n, RState.Unread);
                skips++;
                if (skips <= 200) DiagLog.Warn("pass 1: skipping " + n + " bytes ahead, offsets " + from + ".." + (from + n) + " left unread for later");
            }
            skip = Math.Min(skip * 2, SkipMax);
            Publish();
            return n;
        }

        /// <summary>Pass 1 over everything not tried yet, in order. buf: at least one chunk.</summary>
        public void Pass1(RescueSink sink, byte[] buf)
        {
            long todo = Map.Bytes(RState.Untried);
            if (todo == 0) return;
            ctx.Step = 0;
            DateTime t0 = DateTime.UtcNow;
            long failed0 = pass1Failures, copied0 = Map.Bytes(RState.Copied), first, dummy;
            Map.Next(RState.Untried, 0, out first, out dummy);
            DiagLog.Info("pass 1 (fast copy) started: " + todo + " bytes not tried yet, from offset " + first);
            long a, b, cursor = 0;
            int n = 0;
            reopenedAt = long.MaxValue;
            // Forward from a cursor; back only to where Revalidate re-opened free space behind it.
            while (true)
            {
                if (reopenedAt < cursor) cursor = reopenedAt;
                reopenedAt = long.MaxValue;
                if (!Map.Next(RState.Untried, cursor, out a, out b)) break;
                cursor = b;
                long pos = a;
                while (pos < b)
                {
                    if ((n++ & 15) == 0) { ctx.Cancel.ThrowIfCancellationRequested(); Tick(); }
                    int len = (int)Math.Min(Engine.ChunkSize - pos % Engine.ChunkSize, b - pos);
                    int k = Chunk(pos, buf, len);
                    if (k < 0) { pos += len; pos += SkipAfter(pos); continue; }
                    if (k == 0) sink(pos, buf, 0, len);
                    Done(pos, len, k);
                    pos += len;
                }
            }
            Tick();
            DiagLog.Info("pass 1 finished in " + Secs(t0) + ": copied " + (Map.Bytes(RState.Copied) - copied0) + " bytes, " + (pass1Failures - failed0) +
                         " media errors; left for later: " + Map.Bytes(RState.Unread) + " bytes in " + Map.Count(RState.Unread) + " areas; map: " + Map.Summary());
        }

        static string Secs(DateTime t0) { return (DateTime.UtcNow - t0).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s"; }

        /// <summary>True once the time spent in failed reads has reached the budget.</summary>
        bool Out()
        {
            if (spentMs < budgetMs) return false;
            if (!budgetLogged)
            {
                budgetLogged = true;
                DiagLog.Warn("time budget used up: " + spentMs + " ms spent in failed reads (budget " + budgetMs + " ms); " + Map.Bytes(RState.Unread) +
                             " bytes stay unread and become zeros");
                ctx.Log(L.F("log.rescue.budgetout", budgetMin));
            }
            return true;
        }

        /// <summary>One piece of passes 2 and 3: on success it goes to the sink and is marked; on failure the time is counted and the error returned.</summary>
        MediaErrorException ReadPiece(long p, int n, RescueSink sink)
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            bool any;
            try { any = src.ReadSpan(p, pbuf, 0, n); }
            catch (MediaErrorException e) { spentMs += Math.Max(0, e.ElapsedMs); return e; }
            if (any) sink(p, pbuf, 0, n);
            Map.Set(p, n, any ? RState.Copied : RState.Free);
            Tick();
            return null;
        }

        bool Quiet { get { return inPlace > 20; } }

        /// <summary>Pass 2 (trim) over the unread ranges inside [lo, hi).</summary>
        public void Pass2(RescueSink sink, long lo, long hi)
        {
            List<long[]> rs = Map.Ranges(RState.Unread, lo, hi);
            if (rs.Count == 0) return;
            if (budgetMs == 0) { if (!budgetLogged) { budgetLogged = true; DiagLog.Info("rescue budget 0: passes 2 and 3 do not run; " + Map.Bytes(RState.Unread) + " unread bytes become zeros"); } return; }
            if (Out()) return;
            ctx.Step = 1;
            DateTime t0 = DateTime.UtcNow;
            long before = Map.Bytes(RState.Unread);
            if (!Quiet) DiagLog.Info("pass 2 (trim) started: " + rs.Count + " unread areas, " + before + " bytes; failed-read time so far " + spentMs + " of " + budgetMs + " ms");
            bool stopped = false;
            foreach (long[] r in rs)
            {
                long p = r[0], b = r[1];
                while (p < b && !stopped)
                {
                    if (Out()) { stopped = true; break; }
                    int n = (int)Math.Min(Piece, b - p);
                    if (ReadPiece(p, n, sink) != null) break;
                    p += n;
                }
                long stop = Math.Min(b, p + Piece), q = b;      // the piece that failed going forward stays for pass 3
                while (q > stop && !stopped)
                {
                    if (Out()) { stopped = true; break; }
                    int n = (int)Math.Min(Piece, q - stop);
                    if (ReadPiece(q - n, n, sink) != null) break;
                    q -= n;
                }
                if (stopped) break;
            }
            Tick();
            if (!Quiet) DiagLog.Info("pass 2 finished in " + Secs(t0) + ": " + (before - Map.Bytes(RState.Unread)) + " bytes recovered; still unread " + Map.Bytes(RState.Unread) +
                                     " bytes in " + Map.Count(RState.Unread) + " areas; failed-read time " + spentMs + " of " + budgetMs + " ms");
        }

        /// <summary>Pass 3 (scrape) over the unread ranges inside [lo, hi).</summary>
        public void Pass3(RescueSink sink, long lo, long hi)
        {
            List<long[]> rs = Map.Ranges(RState.Unread, lo, hi);
            if (rs.Count == 0 || budgetMs == 0 || Out()) return;
            ctx.Step = 2;
            DateTime t0 = DateTime.UtcNow;
            long before = Map.Bytes(RState.Unread), bad0 = Map.Bytes(RState.Bad);
            if (!Quiet) DiagLog.Info("pass 3 (scrape) started: " + rs.Count + " unread areas, " + before + " bytes");
            bool stopped = false;
            foreach (long[] r in rs)
            {
                for (long p = r[0]; p < r[1]; )
                {
                    if (Out()) { stopped = true; break; }
                    int n = (int)Math.Min(Piece, r[1] - p);
                    MediaErrorException e = ReadPiece(p, n, sink);
                    if (e != null)
                    {
                        if (e.ElapsedMs < SectorLevelMaxMs) Sectors(p, n, sink);
                        else
                        {
                            Map.Set(p, n, RState.Bad);
                            if (sectorLogged++ < 200) DiagLog.Warn("pass 3: the failed read of " + n + " bytes at offset " + p + " took " + e.ElapsedMs + " ms: marked bad without sector reads");
                        }
                        Tick();
                    }
                    p += n;
                }
                if (stopped) break;
            }
            Tick();
            if (!Quiet) DiagLog.Info("pass 3 finished in " + Secs(t0) + ": " + (before - Map.Bytes(RState.Unread) - (Map.Bytes(RState.Bad) - bad0)) + " bytes recovered, " +
                                     (Map.Bytes(RState.Bad) - bad0) + " bytes found bad; still unread " + Map.Bytes(RState.Unread) + " bytes; failed-read time " + spentMs + " of " + budgetMs + " ms");
        }

        /// <summary>
        /// One failed piece, sector by sector (the rules of TolerantRead): 16 failures in a row or one over 10 s make the rest
        /// bad. The piece goes to the sink in one write (bad sectors as zeros), so the target sees whole, aligned pieces.
        /// </summary>
        void Sectors(long p, int n, RescueSink sink)
        {
            if (sectorLogged++ < 200) DiagLog.Info("pass 3: reading " + n + " bytes at offset " + p + " sector by sector");
            Array.Clear(pbuf, 0, n);
            int run = 0, count = (n + sector - 1) / sector;
            byte[] good = new byte[count];      // 1 copied, 2 free
            string why = null;
            bool any = false;
            for (int i = 0; i < count; i++)
            {
                int s = i * sector, m = Math.Min(sector, n - s);
                if (run >= TolerantRead.MaxFailedRun) { Map.Set(p + s, n - s, RState.Bad); why = run + " sector reads in a row failed"; break; }
                if (Out()) break;       // the rest stays unread
                ctx.Cancel.ThrowIfCancellationRequested();
                try
                {
                    bool d = src.ReadSpan(p + s, pbuf, s, m);
                    good[i] = (byte)(d ? 1 : 2);
                    if (d) any = true;
                    run = 0;
                }
                catch (MediaErrorException e)
                {
                    spentMs += Math.Max(0, e.ElapsedMs);
                    Map.Set(p + s, m, RState.Bad);
                    run++;
                    if (e.ElapsedMs > TolerantRead.SlowFailMs && s + m < n)
                    {
                        Map.Set(p + s + m, n - s - m, RState.Bad);
                        why = "a failed sector read took " + e.ElapsedMs + " ms";
                        break;
                    }
                }
            }
            if (why != null && sectorLogged < 200) DiagLog.Warn("pass 3: rest of the piece at offset " + p + " marked bad without reading (" + why + ")");
            if (any) sink(p, pbuf, 0, n);
            for (int i = 0; i < count; )
            {
                if (good[i] == 0) { i++; continue; }
                int j = i;
                while (j < count && good[j] == good[i]) j++;
                long a = p + (long)i * sector, e2 = Math.Min(p + n, p + (long)j * sector);
                Map.Set(a, e2 - a, good[i] == 1 ? RState.Copied : RState.Free);
                i = j;
            }
            Publish();
        }

        /// <summary>Images without a side file: passes 2 and 3 limited to one chunk that failed in pass 1; the result lands in buf (zeros where unreadable).</summary>
        public void RescueInPlace(long off, byte[] buf, int len)
        {
            inPlace++;
            if (inPlace == 21) DiagLog.Info("rescue in place: further damaged chunks are not logged pass by pass");
            Array.Clear(buf, 0, len);
            RescueSink into = delegate(long o, byte[] b, int bo, int n) { Buffer.BlockCopy(b, bo, buf, (int)(o - off), n); };
            Pass2(into, off, off + len);
            Pass3(into, off, off + len);
            ctx.Step = 0;
            Tick();
        }

        /// <summary>Progress, damage figures and (about every 30 s) the map file.</summary>
        void Tick()
        {
            ctx.Report(Map.Settled, size);
            Publish();
            int now = Environment.TickCount;
            if (Persist != null && now - lastPersist >= persistMs)
            {
                lastPersist = now;
                Persist();
            }
        }

        public void Progress() { Tick(); }

        /// <summary>The map is written at the next progress update.</summary>
        public void SaveSoon() { lastPersist = Environment.TickCount - persistMs; }

        void Publish() { ctx.SetDamage(Map.Bytes(RState.Bad), Map.Count(RState.Bad), Map.Bytes(RState.Unread)); }

        /// <summary>End of the passes: whatever is still unread counts as not read because of the time limit.</summary>
        public void End()
        {
            ctx.Step = 0;
            Publish();
            DiagLog.Info("rescue passes done: failed-read time " + spentMs + " ms of a budget of " + budgetMs + " ms" + (Out() && Map.Bytes(RState.Unread) > 0 ? " (used up)" : "") +
                         "; map: " + Map.Summary());
        }

        public RescueResult Result()
        {
            RescueResult r = new RescueResult();
            r.BadBytes = Map.Bytes(RState.Bad);
            r.BudgetBytes = Map.Bytes(RState.Unread) + Map.Bytes(RState.Untried);
            r.Losses = Map.Losses();
            r.Areas = r.Losses.Count;
            foreach (long[] l in r.Losses) if (l[1] > r.Largest) r.Largest = l[1];
            if (src.Dropped.Count > 0) r.Notes.Add(L.F("log.rescue.note.mixed", string.Join(", ", src.Dropped.ToArray())));
            return r;
        }
    }

    /// <summary>
    /// Identity, map file and resume of one rescue copy. The map lives in a folder that is not on the source disk, as
    /// rescue-&lt;id&gt;.map (text: a header of key=value lines, then "start length state" per range), next to rescue-&lt;id&gt;.head,
    /// the first chunk of the source (its partition table goes to the target last, so a stopped clone never wrote it).
    /// Both are replaced atomically (temporary file, then rename).
    /// Durability: a map is only ever written for a state the target has confirmed (FlushFileBuffers succeeded after the
    /// writes it lists). When the target fails, the map of the last confirmed state is written instead.
    /// Identity of the target: a random token in sector 0 (written at the start of every run, replaced by the real first
    /// chunk at the very end) and up to 8 sampled 4 KiB blocks of copied data, compared before the target is opened.
    /// </summary>
    internal sealed class RescueSession
    {
        public const string Magic = "DDUP-RESCUE-MAP 2";
        const string TokenMagic = "DDUP RESCUE COPY IN PROGRESS";
        const int SampleLen = 4096;
        public string SourceId, TargetId, SourceText, TargetText, MapPath, HeadPath, Token = "", Samples = "";
        public bool Grow, Smart;
        public long Size;
        public int TargetSector = 512;
        public RescueMap Map;
        public byte[] Head;
        public int HeadMode;            // 0 not yet, 1 read in pass 1 and handed to the target, 2 collected piece by piece (plain sector copy)
        public bool Resumed;
        public bool SourceChanged;      // continued although the source was written to between runs: never a clean success
        public bool Unconfirmed;        // the target answers but does not confirm writes (flush or sample read fails): no map this run
        public string Markers = "";     // change markers of the source volumes (SourceMarkers), as of the last saved state
        public DiskTarget Target;       // clone: flushed before every map write, sampled for the resume check
        public DiskSource Source;       // clone: queried for change markers at every map write
        public JobContext Ctx;
        string goodBody;                // the map of the last state the target confirmed
        byte[] goodHead;
        string goodHeadSha = "", writtenHeadSha = "";

        public static string Sha(byte[] b, int off, int len)
        {
            byte[] h;
            using (SHA256 s = new SHA256Cng()) h = s.ComputeHash(b, off, len);
            StringBuilder sb = new StringBuilder(64);
            foreach (byte x in h) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        static string Id(string source, string target)
        {
            byte[] b = Encoding.UTF8.GetBytes(source + "\n" + target);
            return Sha(b, 0, b.Length).Substring(0, 16);
        }

        public static string DiskIdentity(DiskInfo d) { return "disk|" + d.Model + "|" + d.Serial + "|" + d.Size.ToString(CultureInfo.InvariantCulture); }

        public static string DiskText(DiskInfo d)
        {
            return (d.Model.Length > 0 ? d.Model : "-") + ", " + (d.Serial.Length > 0 ? "serial " + d.Serial : "size " + d.Size.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>True when the path lies on one of these volumes (of the source disk).</summary>
        public static bool OnDisk(List<VolumeInfo> vols, string path)
        {
            if (vols == null || vols.Count == 0) return false;
            string v = Native.VolumeOf(path);
            if (v == null) return false;
            foreach (VolumeInfo x in vols)
                if (string.Equals(x.Name, v, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>The folder for maps: the first writable one of the log folders (and extra) that is not on the source disk; null if none.</summary>
        static string Folder(List<VolumeInfo> sourceVols, string extra, out bool onSourceOnly)
        {
            return DiagLog.DataFolder(delegate(string dir) { return OnDisk(sourceVols, dir); }, extra, out onSourceOnly);
        }

        /// <summary>Identity and description of a clone target, from its endpoint (disk:N or a file).</summary>
        public static string TargetIdentity(string endpoint, out string text)
        {
            if (Jobs.IsDisk(endpoint))
            {
                DiskInfo d = Jobs.FindDisk(endpoint);
                text = (d.Model.Length > 0 ? d.Model : "-") + ", size " + d.Size.ToString(CultureInfo.InvariantCulture);
                return DiskIdentity(d);
            }
            string full = Path.GetFullPath(endpoint);
            text = "file " + DiagLog.Clean(full);
            return "file|" + full;
        }

        public static string NewToken()
        {
            byte[] b = new byte[32];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            StringBuilder sb = new StringBuilder(64);
            foreach (byte x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>
        /// Sector 0 of a target while a rescue copy is in progress: a text marker and the token, zeros elsewhere. No boot
        /// signature (bytes 510-511 are zero) and no partition entries, so nothing takes it for a valid MBR or GPT disk.
        /// </summary>
        public static byte[] TokenSector(string token, int sectorSize)
        {
            byte[] s = new byte[Math.Max(512, sectorSize)];
            byte[] m = Encoding.ASCII.GetBytes(TokenMagic);
            Buffer.BlockCopy(m, 0, s, 0, m.Length);
            byte[] t = Encoding.ASCII.GetBytes(token);
            Buffer.BlockCopy(t, 0, s, 64, Math.Min(t.Length, 128));
            return s;
        }

        /// <summary>Opens a clone target for reading before the job opens it (opening a disk target clears its partition table); null if it does not exist.</summary>
        static RawDevice OpenTargetRead(string endpoint)
        {
            RawDevice dev;
            if (Jobs.IsDisk(endpoint))
            {
                DiskInfo d = Jobs.FindDisk(endpoint);
                dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);
            }
            else
            {
                if (!File.Exists(endpoint)) return null;
                dev = RawDevice.OpenRead(endpoint);
            }
            dev.Role = "target (resume check)";
            return dev;
        }

        static RescueSession Create(string sourceId, string sourceText, long size, string targetId, string targetText, JobSpec spec,
                                    List<VolumeInfo> sourceVols, string extraDir, JobContext ctx)
        {
            RescueSession s = new RescueSession();
            s.SourceId = sourceId; s.SourceText = sourceText; s.TargetId = targetId; s.TargetText = targetText;
            s.Size = size; s.Grow = spec.Grow; s.Smart = spec.Smart;
            s.Map = new RescueMap(size);
            s.Head = new byte[(int)Math.Min(Engine.ChunkSize, size)];
            s.Token = NewToken();
            bool onSource;
            string dir = Folder(sourceVols, extraDir, out onSource);
            if (dir != null)
            {
                string id = Id(sourceId, targetId);
                s.MapPath = Path.Combine(dir, "rescue-" + id + ".map");
                s.HeadPath = Path.Combine(dir, "rescue-" + id + ".head");
            }
            else if (onSource)
            {
                ctx.Log(L.T("log.rescue.nomapfolder"));
                DiagLog.Warn("rescue map: every folder for it is on the source disk; the map is not written there, resume is not available");
            }
            else
            {
                ctx.Log(L.T("log.rescue.nofolder"));
                DiagLog.Warn("rescue map: no writable folder; progress is not saved");
            }
            s.Ctx = ctx;
            return s;
        }

        public static RescueSession ForBackup(JobSpec spec, DiskSource src, JobContext ctx)
        {
            string full = Path.GetFullPath(spec.Target);
            return Create(src.Identity, src.Description, src.Length, "image|" + full, "image " + DiagLog.Clean(full), spec,
                          src.Volumes, Path.GetDirectoryName(full), ctx);
        }

        /// <summary>
        /// Clone: looks for an unfinished copy of the same source to the same target, before the target is opened.
        /// Continues it when asked (spec.Resume) and still possible, otherwise starts a new map and says why.
        /// </summary>
        public static RescueSession BeginClone(JobSpec spec, DiskSource src, JobContext ctx)
        {
            string tText;
            string tId = TargetIdentity(spec.Target, out tText);
            ResumeCheck rc = null;
            try { rc = Find(src.Identity, src.Length, tId, spec.Target, spec, src.Volumes); }
            catch (DeviceLostException) { throw; }
            catch (Exception ex) { DiagLog.Warn("rescue map: resume check failed: " + ex.Message); }
            bool changed = false;
            if (rc != null && rc.Ok && spec.Resume)
            {
                // Before anything of the source is read: were its volumes written to since the copy was interrupted?
                // (Markers taken when the source was opened, before this job's own snapshots or locks.)
                string now = src.OpenMarkers;
                string diff = SourceMarkers.Diff(rc.Session.Markers, now);
                if (diff == null) DiagLog.Info("resume check: change markers of the source volumes unchanged: " + (now.Length > 0 ? now : "(no NTFS volumes)"));
                else
                {
                    changed = true;
                    DiagLog.Warn("resume check: the source was written to since the copy was interrupted: " + diff + "; saved markers: " + rc.Session.Markers + "; now: " + now);
                    if (!spec.ResumeChanged) { rc.Ok = false; rc.Reason = L.T("log.rescue.why.modified"); }
                }
            }
            if (rc != null && rc.Ok && spec.Resume)
            {
                string why;
                try { why = SourceCheck(src, rc.Session); }
                catch (DeviceLostException) { throw; }
                catch (Exception ex) { DiagLog.Warn("resume check: the start of the source could not be read: " + ex.Message); why = src.HasSerial ? null : L.T("log.rescue.why.source"); }
                if (why != null) { rc.Ok = false; rc.Reason = why; }
            }
#if VERIFYTEST
            src.ResetTestCounters();        // the resume check reads the start of the source; the copy's own reads are counted from here
#endif
            if (rc != null && rc.Ok && spec.Resume)
            {
                RescueSession r = rc.Session;
                r.SourceText = src.Description; r.TargetText = tText;
                r.Resumed = true;
                r.Ctx = ctx;
                ctx.Log(L.F("log.rescue.resume", Fmt.Size(rc.Done), Fmt.Size(rc.Left)));
                if (changed)
                {
                    r.SourceChanged = true;
                    ctx.Log(L.T("log.rescue.modifiedgo"));
                    DiagLog.Warn("resume: continued at the user's request (--resume-changed / Continue anyway) although the source changed; the copy may be inconsistent and the job ends with a warning");
                }
                else if (r.SourceChanged) DiagLog.Warn("resume: an earlier run of this copy was already continued after the source changed; the job ends with a warning");
                DiagLog.Info("resume: continuing the copy in " + DiagLog.Clean(r.MapPath) + ": " + rc.Done + " bytes already settled are neither read nor written again; map: " + r.Map.Summary());
                return r;
            }
            if (rc != null && !rc.Ok) { ctx.Log(L.F("log.rescue.changed", rc.Reason)); DiagLog.Info("resume: not possible: " + rc.Reason + "; starting over"); }
            else if (rc != null) { ctx.Log(L.T("log.rescue.startover")); DiagLog.Info("resume: an unfinished copy exists, but resume was not asked for; starting over"); }
            else if (spec.Resume) { ctx.Log(L.T("log.rescue.noresume")); DiagLog.Info("resume: asked for, but no unfinished copy of this source to this target was found"); }
            RescueSession s = Create(src.Identity, src.Description, src.Length, tId, tText, spec, src.Volumes, null, ctx);
            if (s.HeadPath != null) { try { File.Delete(s.HeadPath); } catch (Exception) { } }
            return s;
        }

        /// <summary>
        /// Resume: the start of the source (its partition table area) must still be what the earlier run read. Returns the
        /// reason when it is not, or when it cannot be compared and the source has no serial number that names it.
        /// </summary>
        static string SourceCheck(DiskSource src, RescueSession s)
        {
            int n = (int)Math.Min(65536, s.Head.Length);
            long compared = 0;
            bool differs = false, readable = false;
            if (s.HeadMode != 0)
            {
                byte[] now = new byte[n];
                bool prev = src.Rescue;
                src.Rescue = true;
                try { src.ReadSpan(0, now, 0, n); readable = true; }
                catch (MediaErrorException) { readable = false; }
                finally { src.Rescue = prev; }
                if (readable)
                {
                    List<long[]> parts = new List<long[]>();
                    if (s.HeadMode == 1) parts.Add(new long[] { 0, n });
                    else parts = s.Map.Ranges(RState.Copied, 0, n);
                    foreach (long[] p in parts)
                        for (long i = p[0]; i < p[1]; i++)
                        {
                            compared++;
                            if (now[i] != s.Head[i]) { differs = true; break; }
                        }
                }
            }
            if (differs)
            {
                DiagLog.Warn("resume check: the start of the source differs from what the earlier run read");
                return L.T("log.rescue.why.source");
            }
            if (compared > 0) { DiagLog.Info("resume check: " + compared + " bytes at the start of the source match what the earlier run read"); return null; }
            if (src.HasSerial) { DiagLog.Info("resume check: the start of the source could not be compared; the source is identified by its serial number"); return null; }
            DiagLog.Warn("resume check: the start of the source could not be compared and the source has no serial number");
            return L.T("log.rescue.why.source");
        }

        /// <summary>For the window: is there an unfinished copy of this clone that can be continued? Null when there is none. Slow (disk list, target read): not on the UI thread.</summary>
        public static ResumeCheck ProbeClone(JobSpec spec)
        {
            if (spec.Mode != JobMode.Clone || !Jobs.IsDisk(spec.Source)) return null;
            DiskInfo d = Jobs.FindDisk(spec.Source);
            string tText;
            string tId = TargetIdentity(spec.Target, out tText);
            ResumeCheck rc = Find(DiskIdentity(d), -1, tId, spec.Target, spec, d.Volumes);
            if (rc != null && rc.Ok)
            {
                string diff = SourceMarkers.Diff(rc.Session.Markers, SourceMarkers.Query(d.Volumes, null));
                if (diff != null) { rc.SourceChanged = true; DiagLog.Info("resume offer: the source was written to since the copy was interrupted: " + diff); }
            }
            return rc;
        }

        static ResumeCheck Find(string sourceId, long size, string targetId, string targetEndpoint, JobSpec spec, List<VolumeInfo> sourceVols)
        {
            bool onSource;
            string dir = Folder(sourceVols, null, out onSource);
            if (dir == null) return null;
            string id = Id(sourceId, targetId);
            string path = Path.Combine(dir, "rescue-" + id + ".map");
            if (!File.Exists(path)) return null;
            Dictionary<string, string> h = new Dictionary<string, string>();
            List<string> ranges = new List<string>();
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length == 0 || lines[0] != Magic) return null;
            bool body = false;
            for (int i = 1; i < lines.Length; i++)
            {
                string l = lines[i];
                if (l.Length == 0) continue;
                if (body) { ranges.Add(l); continue; }
                if (l == "ranges:") { body = true; continue; }
                int eq = l.IndexOf('=');
                if (eq > 0) h[l.Substring(0, eq)] = l.Substring(eq + 1);
            }
            string v;
            long mapSize;
            // Only a copy that stopped on its own terms can be continued: "running" (written while the job ran) and
            // "stopped". A finished map only describes the losses; a failed job leaves no map.
            if (!h.TryGetValue("status", out v) || (v != "running" && v != "stopped")) return null;
            if (!h.TryGetValue("source-id", out v) || v != sourceId || !h.TryGetValue("target-id", out v) || v != targetId) return null;
            if (!h.TryGetValue("source-size", out v) || !long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out mapSize)) return null;
            if (size >= 0 && mapSize != size) return null;
            RescueMap map = RescueMap.Parse(ranges, mapSize);
            if (map == null) { DiagLog.Warn("rescue map " + DiagLog.Clean(path) + " is damaged; ignored"); return null; }

            ResumeCheck rc = new ResumeCheck();
            rc.Done = map.Settled;
            rc.Left = mapSize - map.Settled;
            RescueSession s = new RescueSession();
            s.SourceId = sourceId; s.TargetId = targetId; s.Size = mapSize; s.Map = map;
            s.Grow = Get(h, "grow") == "yes"; s.Smart = Get(h, "smart") == "yes";
            s.MapPath = path; s.HeadPath = Path.Combine(dir, "rescue-" + id + ".head");
            s.Head = new byte[(int)Math.Min(Engine.ChunkSize, mapSize)];
            s.Token = Get(h, "target-token");
            s.Samples = Get(h, "target-samples");
            int ts;
            if (int.TryParse(Get(h, "target-sector"), NumberStyles.None, CultureInfo.InvariantCulture, out ts) && ts >= 512 && ts <= 65536) s.TargetSector = ts;
            string hm = Get(h, "head");
            s.HeadMode = hm == "read" ? 1 : hm == "pieces" ? 2 : 0;
            s.Markers = Get(h, "source-markers");
            s.SourceChanged = Get(h, "source-changed") == "yes";
            rc.Session = s;

            if (s.Grow != spec.Grow || s.Smart != spec.Smart) { rc.Reason = L.T("log.rescue.why.options"); return rc; }
            if (s.HeadMode != 0)
            {
                byte[] head = File.Exists(s.HeadPath) ? File.ReadAllBytes(s.HeadPath) : null;
                if (head == null || head.Length != s.Head.Length || Sha(head, 0, head.Length) != Get(h, "head-sha")) { rc.Reason = L.T("log.rescue.why.head"); return rc; }
                s.Head = head;
            }
            string bad = TargetCheck(targetEndpoint, s);
            if (bad != null) { DiagLog.Info("resume check: target: " + bad); rc.Reason = L.T("log.rescue.why.target"); return rc; }
            rc.Ok = true;
            return rc;
        }

        /// <summary>The target must still carry this copy's token in sector 0 and the sampled blocks of copied data. Returns what differs, or null.</summary>
        static string TargetCheck(string endpoint, RescueSession s)
        {
            if (s.Token.Length != 64) return "no token in the map";
            try
            {
                using (RawDevice dev = OpenTargetRead(endpoint))
                {
                    if (dev == null) return "the target does not exist";
                    if (dev.SectorSize != s.TargetSector && dev.IsDevice) return "sector size differs";
                    byte[] want = TokenSector(s.Token, s.TargetSector);
                    if (dev.Length < want.Length) return "the target is too small";
                    byte[] got = new byte[want.Length];
                    dev.ReadAt(0, got, 0, got.Length);
                    for (int i = 0; i < want.Length; i++) if (got[i] != want[i]) return "sector 0 does not hold this copy's token";
                    int n = 0;
                    foreach (string part in s.Samples.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] p = part.Split(':');
                        long at;
                        if (p.Length != 2 || !long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out at) || at < 0 || at + SampleLen > dev.Length) return "damaged sample list";
                        byte[] b = new byte[SampleLen];
                        dev.ReadAt(at, b, 0, SampleLen);
                        if (Sha(b, 0, SampleLen) != p[1]) return "the copied data at target offset " + at + " changed";
                        n++;
                    }
                    DiagLog.Info("resume check: target token and " + n + " sampled blocks match");
                    return null;
                }
            }
            catch (Exception ex) { return "the target could not be read: " + ex.Message; }
        }

        static string Get(Dictionary<string, string> h, string k)
        {
            string v;
            return h.TryGetValue(k, out v) ? v : "";
        }

        /// <summary>Up to 8 blocks of copied data spread over the disk: "targetOffset:sha256;..." (read back from the target after a flush).</summary>
        string TakeSamples()
        {
            if (Target == null) return "";
            StringBuilder sb = new StringBuilder();
            long floor = Head.Length, last = -1;
            for (int i = 1; i <= 8; i++)
            {
                long p = Math.Max(floor, Size / 9 * i), a, b;
                if (!Map.Next(RState.Copied, p, out a, out b)) continue;
                long s = (a + SampleLen - 1) / SampleLen * SampleLen;
                if (s + SampleLen > b || s == last) continue;
                long at;
                if (!Target.Locate(s, SampleLen, out at)) continue;
                byte[] d = Target.ReadBack(at, SampleLen);
                sb.Append(at.ToString(CultureInfo.InvariantCulture)).Append(':').Append(Sha(d, 0, SampleLen)).Append(';');
                last = s;
            }
            return sb.ToString();
        }

        /// <summary>The map text without the status and time lines.</summary>
        string Body()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("source=").Append(OneLine(SourceText)).Append('\n');
            sb.Append("source-id=").Append(OneLine(SourceId)).Append('\n');
            sb.Append("source-size=").Append(Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("source-markers=").Append(OneLine(Markers)).Append('\n');
            sb.Append("source-changed=").Append(SourceChanged ? "yes" : "no").Append('\n');
            sb.Append("target=").Append(OneLine(TargetText)).Append('\n');
            sb.Append("target-id=").Append(OneLine(TargetId)).Append('\n');
            sb.Append("target-token=").Append(Token).Append('\n');
            sb.Append("target-sector=").Append(TargetSector.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("target-samples=").Append(Samples).Append('\n');
            sb.Append("grow=").Append(Grow ? "yes" : "no").Append('\n');
            sb.Append("smart=").Append(Smart ? "yes" : "no").Append('\n');
            sb.Append("head=").Append(HeadMode == 1 ? "read" : HeadMode == 2 ? "pieces" : "none").Append('\n');
            sb.Append("head-sha=").Append(HeadMode != 0 ? Sha(Head, 0, Head.Length) : "").Append('\n');
            sb.Append("summary=").Append(Map.Summary()).Append('\n');
            sb.Append("ranges:\n");
            Map.Write(sb);
            return sb.ToString();
        }

        /// <summary>The state at the start of a run (nothing written yet, or what an earlier run had confirmed) is the first confirmed state.</summary>
        public void Baseline()
        {
            TakeMarkers();
            goodBody = Body();
            goodHead = HeadMode != 0 ? (byte[])Head.Clone() : null;
            goodHeadSha = HeadMode != 0 ? Sha(Head, 0, Head.Length) : "";
            if (Resumed) writtenHeadSha = goodHeadSha;
        }

        /// <summary>The change markers of the source now, keeping the earlier one of a volume that cannot be queried at the moment.</summary>
        void TakeMarkers()
        {
            if (Source == null) return;
            Markers = SourceMarkers.Merge(Markers, Source.ChangeMarkers());
        }

        /// <summary>
        /// Flushes the target and reads the sampled blocks back. True: the target holds what was written. False: the target
        /// still answers but rejects the flush or the read (some USB bridges and card readers do): progress cannot be
        /// confirmed, so no map is kept for this run and the copy goes on (said once). A target that dropped out throws
        /// DeviceLostException.
        /// </summary>
        public bool TryConfirm()
        {
            if (Unconfirmed) return false;
            if (Target == null) return true;
            try { Target.Flush(); Samples = TakeSamples(); return true; }
            catch (DeviceLostException) { throw; }
            catch (Exception ex)
            {
                Unconfirmed = true;
                DiagLog.Warn("rescue map: the target answers but does not confirm written data (" + ex.Message + "); progress cannot be saved, this run cannot be continued later; the copy goes on");
                if (MapPath != null)
                {
                    Delete();
                    if (Ctx != null) Ctx.Log(L.T("log.rescue.noconfirm"));
                }
                return false;
            }
        }

        /// <summary>
        /// Flushes the target, then writes the map of the state it now holds. When the target dropped out, the map of the last
        /// confirmed state is written instead and, with rethrow, the error is passed on. A target that answers but cannot
        /// confirm switches the map off for this run (TryConfirm). Returns whether a map was written.
        /// </summary>
        public bool Checkpoint(string status, bool rethrow)
        {
            if (MapPath == null || Unconfirmed) return false;
            try
            {
                if (!TryConfirm()) return false;
            }
            catch (Exception ex)
            {
                DiagLog.Warn("rescue map: the target did not confirm the data written since the last save (" + ex.Message + "); the map of the last confirmed state is kept");
                bool ok = WriteLastGood("stopped");
                if (rethrow) throw;
                return ok;
            }
            TakeMarkers();
            goodBody = Body();
            goodHead = HeadMode != 0 ? (byte[])Head.Clone() : null;
            goodHeadSha = HeadMode != 0 ? Sha(Head, 0, Head.Length) : "";
            return WriteFiles(status, goodBody, goodHead, goodHeadSha);
        }

        /// <summary>Writes the map of the last state the target confirmed (after the target failed).</summary>
        public bool WriteLastGood(string status)
        {
            if (MapPath == null || goodBody == null || Unconfirmed) return false;
            return WriteFiles(status, goodBody, goodHead, goodHeadSha);
        }

        /// <summary>End of a job with losses: the map stays as a record of them (status finished: it cannot be continued).</summary>
        public bool SaveFinal()
        {
            if (MapPath == null) return false;
            return WriteFiles("finished", Body(), null, "");
        }

        bool WriteFiles(string status, string body, byte[] head, string headSha)
        {
            try
            {
                if (head != null && HeadPath != null && headSha != writtenHeadSha) { WriteAtomic(HeadPath, head); writtenHeadSha = headSha; }
                StringBuilder sb = new StringBuilder();
                sb.Append(Magic).Append('\n');
                sb.Append("version=").Append(Program.Version).Append('\n');
                sb.Append("time=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("status=").Append(status).Append('\n');
                sb.Append(body);
                WriteAtomic(MapPath, Encoding.UTF8.GetBytes(sb.ToString()));
                int k = body.IndexOf("summary=", StringComparison.Ordinal);
                string summary = k >= 0 ? body.Substring(k + 8, body.IndexOf('\n', k) - k - 8) : "";
                DiagLog.Info("rescue map saved (" + status + "): " + DiagLog.Clean(MapPath) + "; " + summary);
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Warn("rescue map could not be saved: " + ex.Message);
                return false;
            }
        }

        static string OneLine(string s) { return (s ?? "").Replace('\r', ' ').Replace('\n', ' '); }

        static void WriteAtomic(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch (Exception) { File.Delete(path); }
            }
            File.Move(tmp, path);
        }

        public void Delete()
        {
            try { if (MapPath != null && File.Exists(MapPath)) File.Delete(MapPath); } catch (Exception) { }
            try { if (HeadPath != null && File.Exists(HeadPath)) File.Delete(HeadPath); } catch (Exception) { }
        }

        /// <summary>A job that failed in a way that leaves the target's state unknown: no map is kept, so the next run starts over.</summary>
        public void Discard(string why)
        {
            if (MapPath == null) return;
            Delete();
            DiagLog.Warn("rescue map deleted, the copy cannot be continued: " + why);
        }
    }

    internal sealed class ResumeCheck
    {
        public bool Ok;
        public bool SourceChanged;      // window: the source volumes were written to since (Start over is offered first)
        public string Reason;
        public long Done, Left;
        public RescueSession Session;
    }

    /// <summary>The rescue copy of a disk to a disk, and the parts shared with the image backup (see Engine.Backup).</summary>
    internal static class RescueRun
    {
        public static void Clone(DiskSource src, DiskTarget dst, RescueSession rs, JobSpec spec, JobContext ctx)
        {
            long size = src.Length;
            int firstLen = (int)Math.Min(Engine.ChunkSize, size);
            byte[] buf = new byte[Engine.ChunkSize];
            RescueJob rj = new RescueJob(src, rs.Map, ctx, spec.RescueBudget);
            rj.ReopenFree = true;
            rj.ReopenFrom = firstLen;
            rs.Target = dst;
            rs.Source = src;
            rs.Ctx = ctx;
            rj.Persist = delegate { rs.Checkpoint("running", true); };
            rj.HeadUnreadable = delegate
            {
                rs.HeadMode = 2;
                dst.PlainCopy();
                ctx.Log(L.T("log.rescue.notable"));
                rj.SaveSoon();
            };
            try
            {
                // The first chunk goes last on a file target too, and sector 0 names this copy until then.
                dst.DeferFirst();
                rs.TargetSector = Math.Max(512, dst.SectorSize);
                dst.WriteToken(RescueSession.TokenSector(rs.Token, rs.TargetSector));
                if (rs.TryConfirm()) DiagLog.Info("target: sector 0 marks this copy as in progress (token written and flushed)");
                rs.Baseline();
                if (rs.Resumed)
                {
                    // The first chunk was read by the earlier run and kept in the .head file; the source is not read there again.
                    if (rs.HeadMode == 1) dst.Write(0, rs.Head, firstLen);
                    else if (rs.HeadMode == 2) { dst.PlainCopy(); ctx.Log(L.T("log.rescue.notable")); }
                    if (spec.VerifyWrite) ctx.Log(L.T("log.rescue.verifyresume"));
                    rj.Revalidate("copy continued");
                }
                RescueSink sink = delegate(long off, byte[] b, int bo, int n)
                {
                    if (off < firstLen)
                    {
                        if (rs.HeadMode == 0 && off == 0 && bo == 0 && n == firstLen)
                        {
                            // Pass 1 read the first chunk: it goes the usual way (partition table last, partition plan).
                            Buffer.BlockCopy(b, 0, rs.Head, 0, n);
                            rs.HeadMode = 1;
                            dst.Write(0, b, n);
                            rj.SaveSoon();
                            return;
                        }
                        // Only a first chunk collected piece by piece takes pieces; anything else would be marked copied unwritten.
                        if (rs.HeadMode != 2) throw new InvalidOperationException("rescue copy: a piece at offset " + off + " of the first chunk arrived in head mode " + rs.HeadMode);
                        int h = (int)Math.Min(n, firstLen - off);
                        Buffer.BlockCopy(b, bo, rs.Head, (int)off, h);
                        off += h; bo += h; n -= h;
                        if (n == 0) return;
                    }
                    dst.WriteRange(off, b, bo, n);
                };
                ctx.Report(rs.Map.Settled, size);
                rj.Pass1(sink, buf);
                rj.Pass2(sink, 0, size);
                rj.Pass3(sink, 0, size);
                rj.End();

                // What could not be read becomes zeros on the target, so nothing of its previous contents shows through.
                long zeros = 0;
                foreach (long[] l in rs.Map.Losses())
                {
                    long a = Math.Max(l[0], firstLen), e = l[0] + l[1];
                    if (a >= e) continue;
                    ctx.Cancel.ThrowIfCancellationRequested();
                    dst.WriteZeros(a, e - a);
                    zeros += e - a;
                }
                if (zeros > 0) DiagLog.Info("target: " + zeros + " bytes of unreadable areas written as zeros");
                // A first chunk collected piece by piece (or one that was free space, all zeros) is handed over last.
                if (rs.HeadMode != 1) dst.Write(0, rs.Head, firstLen);
                rs.Checkpoint("running", true);
                dst.Finish(ctx);
                if (ctx.Phase == 0) ctx.Report(size, size);
                ctx.Log(L.F("log.clonesummary", Fmt.Size(rs.Map.Bytes(RState.Copied)), Fmt.Size(rs.Map.Bytes(RState.Free))));
                Finish(rj, rs, src, ctx);
            }
            catch (Exception ex)
            {
                Stopped(rs, src, dst, ex, ctx);
                throw;
            }
        }

        /// <summary>
        /// A clone that did not finish. Cancelled, or a disk dropped out: the map of what the target has confirmed is kept for
        /// Continue. Anything else (a write or verification error, an unknown read error): the target's state is not known,
        /// so the map is deleted and the next run starts over.
        /// </summary>
        static void Stopped(RescueSession rs, DiskSource src, DiskTarget dst, Exception ex, JobContext ctx)
        {
            if (rs.MapPath == null || rs.Unconfirmed) return;      // nothing saved; already said why
            DeviceLostException lost = ex as DeviceLostException;
            bool cancelled = ex is OperationCanceledException;
            if (lost == null && !cancelled)
            {
                rs.Discard(ex.GetType().Name + ": " + ex.Message);
                ctx.Log(L.T("log.rescue.discarded"));
                return;
            }
            bool target = lost != null && lost.Role == "target";
            if (dst.Completing)
            {
                // The token in sector 0 was being replaced by the real partition table: the next run cannot recognise the target.
                rs.Discard("stopped while the partition table was being written (" + ex.Message + ")");
                ctx.Log(L.T("log.rescue.lostfinal"));
                return;
            }
            src.ReleaseSnapshots();     // before the markers of the stopped state are taken: deleting a snapshot writes to its volume
            bool saved = target ? rs.WriteLastGood("stopped") : rs.Checkpoint("stopped", false);
            if (!saved) ctx.Log(L.T("log.rescue.notsaved"));
            else ctx.Log(L.T(cancelled ? "log.rescue.savedstop" : target ? "log.rescue.saved.target" : "log.rescue.saved"));
        }

        /// <summary>End of a rescue job: result for the window and the command line, report lines, the map kept or deleted.</summary>
        public static void Finish(RescueJob rj, RescueSession rs, DiskSource src, JobContext ctx)
        {
            RescueResult r = rj.Result();
            if (rs.SourceChanged)
            {
                r.Notes.Add(L.T("log.rescue.note.changed"));
                DiagLog.Warn("result: the source changed between runs; the copy may be inconsistent - check the file system (chkdsk) on the copy");
            }
            if (src.Dropped.Count > 0)
                DiagLog.Warn("result: part of " + string.Join(", ", src.Dropped.ToArray()) + " was read from snapshots, the rest live after they were dropped; files changed in between may be inconsistent");
            DiagLog.Info("rescue result: unreadable " + r.Lost + " bytes (bad " + r.BadBytes + ", not read because of the time limit " + r.BudgetBytes + ") in " +
                         r.Areas + " areas, largest " + r.Largest + " bytes; failed-read time " + rj.SpentMs + " ms");
            foreach (string note in r.Notes) ctx.Log(note);
            if (r.HasLoss)
            {
                if (rs.SaveFinal()) r.MapPath = rs.MapPath;
                try { if (rs.HeadPath != null) File.Delete(rs.HeadPath); } catch (Exception) { }
                foreach (string line in ReportLines(r, src.Where)) ctx.Log(line);
                int n = 0;
                foreach (long[] l in r.Losses) { if (n++ >= 200) break; DiagLog.Warn("unreadable area: offset " + l[0] + ", " + l[1] + " bytes"); }
            }
            else rs.Delete();
            ctx.Rescue = r;
        }

        public static string SummaryLine(RescueResult r)
        {
            return L.F("log.rescue.summary", Fmt.Size(r.Lost), r.Lost, r.Areas, Fmt.Size(r.Largest));
        }

        /// <summary>The window's line under the progress bar at the end: the summary of unreadable areas and the notes.</summary>
        public static string DamageText(RescueResult r)
        {
            List<string> parts = new List<string>();
            if (r.HasLoss) parts.Add(SummaryLine(r));
            parts.AddRange(r.Notes);
            return string.Join("\r\n", parts.ToArray());
        }

        /// <summary>The lines shown at the end of a job with unreadable areas (up to 20 areas listed).</summary>
        public static List<string> ReportLines(RescueResult r, Func<long, string> where)
        {
            List<string> lines = new List<string>();
            lines.Add(SummaryLine(r));
            if (r.BudgetBytes > 0) lines.Add(L.F("log.rescue.budget", Fmt.Size(r.BudgetBytes), r.BudgetBytes));
            lines.Add(L.T("log.rescue.list"));
            for (int i = 0; i < r.Losses.Count && i < 20; i++)
            {
                long[] l = r.Losses[i];
                string w = where != null ? where(l[0]) : "";
                lines.Add(w.Length > 0 ? L.F("log.rescue.itemvol", l[0], Fmt.Size(l[1]), l[1], w) : L.F("log.rescue.item", l[0], Fmt.Size(l[1]), l[1]));
            }
            if (r.Losses.Count > 20) lines.Add(L.F("log.rescue.more", r.Losses.Count - 20));
            if (r.MapPath != null) lines.Add(L.F("log.rescue.map", r.MapPath));
            return lines;
        }

        /// <summary>
        /// Image backup after its first media error: a sparse side file for the rest of the disk, when the image's volume has
        /// room for what will be written into it and supports sparse files. Null otherwise (the caller rescues each damaged
        /// chunk in place). Only 64 KiB blocks holding data are written to it (see SideSink), so what it can take up is the
        /// part of [from, size) that is not whole free 64 KiB blocks; the room needed does not count on space being given
        /// back while the image is written from it.
        /// </summary>
        public static RawDevice OpenSide(string path, DiskSource src, long from, long size, JobContext ctx)
        {
            long need = (size - from) - src.FreeBlocks(from, size) + (256L << 20);
            long free = -1;
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                long total, totalFree;
                if (!Native.GetDiskFreeSpaceExW(dir.EndsWith("\\") ? dir : dir + "\\", out free, out total, out totalFree)) free = -1;
            }
            catch (Exception) { free = -1; }
#if VERIFYTEST
            if (Environment.GetEnvironmentVariable("DDUP_TEST_NOSPACE") != null) free = 0;     // test builds only: no room for the side file
#endif
            DiagLog.Info("rescue side file: needs up to " + need + " bytes, free on the image's volume " + free);
            if (free < need)
            {
                ctx.Log(L.F("log.rescue.nospace", Fmt.Size(need), free < 0 ? "?" : Fmt.Size(free)));
                return null;
            }
            RawDevice d = null;
            try { d = RawDevice.OpenSparse(path, size); }
            catch (Exception ex) { DiagLog.Warn("rescue side file could not be created: " + ex.Message); d = null; }
            if (d == null)
            {
                ctx.Log(L.F("log.rescue.nospace", Fmt.Size(need), free < 0 ? "?" : Fmt.Size(free)));
                return null;
            }
            ctx.Log(L.F("log.rescue.side", Fmt.Size(need)));
            return d;
        }

        /// <summary>Writes rescued data to the sparse side file, leaving all-zero 64 KiB blocks as holes (they read as zeros).</summary>
        public static RescueSink SideSink(RawDevice side)
        {
            return delegate(long off, byte[] b, int bo, int n)
            {
                int i = 0;
                while (i < n)
                {
                    // Blocks aligned to the disk, so a block is whole or a piece at an edge.
                    int m = (int)Math.Min(n - i, RescueJob.Piece - (off + i) % RescueJob.Piece);
                    if (!AllZero(b, bo + i, m))
                    {
                        // Neighbouring data blocks go in one write.
                        int j = i + m;
                        while (j < n)
                        {
                            int m2 = (int)Math.Min(n - j, RescueJob.Piece - (off + j) % RescueJob.Piece);
                            if (AllZero(b, bo + j, m2)) break;
                            j += m2;
                        }
                        side.WriteAt(off + i, b, bo + i, j - i);
                        i = j;
                    }
                    else i += m;
                }
            };
        }

        static bool AllZero(byte[] b, int off, int n)
        {
            for (int i = 0; i < n; i++) if (b[off + i] != 0) return false;
            return true;
        }
    }

#if VERIFYTEST
    /// <summary>
    /// Test builds only: simulated faults on a file source (build\test-engine.ps1).
    ///   DDUP_TEST_BAD=none | offset:length[:ms][,...]   reads overlapping a range fail with ERROR_CRC; ms is the reported
    ///                                                   duration of the failed read (simulated, nothing sleeps)
    ///   DDUP_TEST_LOST=offset                           from the first read reaching this offset every read fails with
    ///                                                   ERROR_DEVICE_NOT_CONNECTED and the device no longer answers
    /// </summary>
    internal sealed class TestFaults
    {
        readonly List<long[]> bad = new List<long[]>();     // { offset, length, ms }
        long lostAt = -1;
        public bool Lost;
        public long Lowest = long.MaxValue, ReadBytes;
        public int Reads;

        public static TestFaults FromEnvironment()
        {
            string b = Environment.GetEnvironmentVariable("DDUP_TEST_BAD"), l = Environment.GetEnvironmentVariable("DDUP_TEST_LOST");
            if (string.IsNullOrEmpty(b) && string.IsNullOrEmpty(l)) return null;
            TestFaults f = new TestFaults();
            if (!string.IsNullOrEmpty(b) && b != "none")
                foreach (string part in b.Split(','))
                {
                    string[] p = part.Split(':');
                    long[] r = new long[3];
                    for (int i = 0; i < p.Length && i < 3; i++) r[i] = long.Parse(p[i], CultureInfo.InvariantCulture);
                    f.bad.Add(r);
                }
            if (!string.IsNullOrEmpty(l)) f.lostAt = long.Parse(l, CultureInfo.InvariantCulture);
            return f;
        }

        TestFaults parent;
        long baseOff;

        /// <summary>The same faults seen from a device that starts at disk offset b (a volume snapshot).</summary>
        public TestFaults View(long b)
        {
            TestFaults v = new TestFaults();
            v.parent = this; v.baseOff = b;
            return v;
        }

        public bool Fail(long off, int n, out int code, out int ms)
        {
            if (parent != null) return parent.Fail(off + baseOff, n, out code, out ms);
            Reads++; ReadBytes += n;
            if (off < Lowest) Lowest = off;
            code = 0; ms = 0;
            if (Lost || (lostAt >= 0 && off + n > lostAt)) { Lost = true; code = 1167; return true; }
            foreach (long[] r in bad)
                if (off < r[0] + r[1] && off + n > r[0]) { code = 23; ms = (int)r[2]; return true; }
            return false;
        }

        public void ResetCounters() { Reads = 0; ReadBytes = 0; Lowest = long.MaxValue; }

        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            foreach (long[] r in bad) sb.Append("bad ").Append(r[0]).Append('+').Append(r[1]).Append(" (").Append(r[2]).Append(" ms) ");
            if (lostAt >= 0) sb.Append("lost at ").Append(lostAt);
            return sb.Length > 0 ? sb.ToString().Trim() : "none";
        }
    }

    /// <summary>
    /// Test builds only: a file target whose write cache is lost (build\test-engine.ps1).
    ///   DDUP_TEST_TLOST=offset   from the first write reaching this offset, writes are acknowledged but not stored; the next
    ///                            flush, or the write after 4 MiB more, fails with ERROR_DEVICE_NOT_CONNECTED, and so does
    ///                            everything after it. What was acknowledged since then never reached the file.
    /// </summary>
    internal sealed class TestTargetFaults
    {
        long lostAt = long.MaxValue, discarded;
        bool caching, failed, noFlush;

        /// <summary>Also DDUP_TEST_NOFLUSH=1: every strict flush fails while writes work and the device still answers.</summary>
        public static TestTargetFaults FromEnvironment()
        {
            string l = Environment.GetEnvironmentVariable("DDUP_TEST_TLOST"), nf = Environment.GetEnvironmentVariable("DDUP_TEST_NOFLUSH");
            if (string.IsNullOrEmpty(l) && string.IsNullOrEmpty(nf)) return null;
            TestTargetFaults f = new TestTargetFaults();
            if (!string.IsNullOrEmpty(l)) f.lostAt = long.Parse(l, CultureInfo.InvariantCulture);
            f.noFlush = !string.IsNullOrEmpty(nf);
            return f;
        }

        void Fail(string role, long off)
        {
            failed = true;
            DiagLog.Warn("test hook: " + role + " lost at offset " + off + "; " + discarded + " bytes acknowledged since offset " + lostAt + " were never stored");
            throw new DeviceLostException(role, off, 1167);
        }

        /// <summary>True: the write is swallowed.</summary>
        public bool Write(string role, long off, int n)
        {
            if (failed) Fail(role, off);
            if (!caching && off + n > lostAt && off > 0) caching = true;
            if (!caching) return false;
            discarded += n;
            if (discarded > (4L << 20)) Fail(role, off);
            return true;
        }

        public void Flush(string role)
        {
            if (caching || failed) Fail(role, -1);
            if (noFlush) throw new IOException(role + ": flush failed: test hook: the device rejects cache flushes (it still answers)");
        }

        public void Read(string role, long off) { if (failed) Fail(role, off); }

        public override string ToString() { return (lostAt != long.MaxValue ? "write cache lost from offset " + lostAt : "") + (noFlush ? " flushes rejected" : ""); }
    }
#endif
}
