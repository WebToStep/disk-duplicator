using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    // T22: rescue mode and resume for the clone of a failing disk.
    //
    // A clone of a physical disk runs the ordinary copy (Engine.Clone) until the first media error of the source. From there
    // on the rest of the job is the rescue copy (RescueRun): a map of the source (RescueMap), three passes (RescueJob), a map
    // file kept only for states the target has confirmed (RescueSession), and resume (RescueSession.Check / ProbeClone).

    // T23: snapshots and locks of a failing source.
    //
    // A VSS snapshot is held by copy-on-write: every write Windows makes to the volume is first copied to the shadow storage, so
    // a snapshot WRITES to the disk it protects, and so does making one. On a failing disk that is not wanted. The rules:
    // T26 refined the rules into one (it needs the owner's confirmation): a snapshot is avoided or removed only where a volume
    // LOCK can take its place; a copy that may be inconsistent never ends as a clean success.
    //  A. Windows deleted the snapshot by itself: the job stops with SnapshotLostException, as before. Also in rescue mode.
    //  B. Rescue mode starts (DiskSource.LeaveSnapshots): each volume read from a snapshot is locked (FSCTL_LOCK_VOLUME, no
    //     dismount) FIRST, while the snapshot still exists. Only once the lock holds does the program delete the snapshot; the lock
    //     stays until the job ends; the cluster bitmap is read again from the locked live volume; areas that the snapshot bitmap
    //     called free (skipped) and the new bitmap calls used go back to "untried" (RescueRun.Requeue, one pass with the map's
    //     ordered ranges, no rescan). A volume that cannot be locked (in use, the system volume) KEEPS its snapshot and is still
    //     read from it, as in 2.3.3 (consistent; a media error under it goes through the snapshot-to-disk fallback); one log line
    //     says so. Lock first, then delete: no order of failures leaves a volume with neither. (Not verifiable without real VSS:
    //     if a live snapshot made every lock fail, every volume would keep its snapshot, which is the 2.3.3 behaviour.)
    //  C. A volume read partly from its snapshot and partly directly: one warning (ctx.Warn) with the volume's name, and the result
    //     counts as possibly inconsistent (RescueResult.Inconsistent, exit code 3). A volume read entirely one way gets none. The
    //     map file keeps the names of mixed volumes (source-mixed), so a resumed copy ends with the same warning (T26).
    //     T29, across runs: the map also keeps the volumes a run read from a snapshot (source-snapread) or live with neither a
    //     lock nor a snapshot (source-unguarded), by its extent on the source disk ("start+length:name", the name for messages
    //     only). The change markers are taken live, so they cannot see what changed between the snapshot and the stop: a resumed
    //     run watches these extents (DiskSource.Watch; every read of the source is counted, with or without snapshots or locks)
    //     and for each one it reads anything of gives one warning and "may be inconsistent" (exit code 3). A volume copied
    //     completely before the stop and not read again stays clean. A map without these keys whose first run used snapshots,
    //     or with an entry that cannot be read, counts as mixed.
    //     T30, a copy resumed more than once: a snapshot volume that a later run read (or settled as free) is kept in
    //     source-across and warned by every run that finishes the copy, read or not; a volume an earlier run read unguarded is
    //     warned by the finishing run, read or not (such a copy may be inconsistent in itself). Mixed volumes were already kept
    //     and warned unconditionally. Any decision about a watched extent counts, also "free, nothing to read". Backup (T29): the volume that holds the image is
    //     never locked (a lock would make writing the image fail): it gets a snapshot, and keeps it when rescue mode starts.
    //  D. A source whose health is bad (clone and backup): each NTFS volume is locked instead of getting a snapshot; a volume that
    //     cannot be locked gets its snapshot as in 2.3.3; only if that fails too: the 2.3.3 warning and the result may be
    //     inconsistent. A resumed clone (rescue mode from its first read) locks its volumes; one that cannot be locked is read live
    //     (warning, may be inconsistent). Unknown, good or caution health: as before.
    //  F. A volume read live with neither a lock nor a snapshot (a failed lock of D or of a resume, a snapshot that failed on a
    //     disk in bad health): a warning when it is opened and the result may be inconsistent (exit code 3), also for a job that
    //     never entered rescue mode (JobContext.MarkInconsistent). In rescue mode a snapshot that failed on a healthy disk counts as
    //     well; without rescue mode it keeps its 2.3.3 outcome (warning, exit 0). A mounted non-NTFS volume (never a snapshot) keeps
    //     its 2.3.3 warning in every case.
    //     T31, snapshots off (--no-vss, the box unticked) means no snapshot is ever made, not no protection: a resumed clone locks
    //     its NTFS volumes as with snapshots on (a failed lock: rule F, kept in source-unguarded). An ordinary clone reads them live
    //     as in 2.3.3 and locks them when rescue mode starts (DiskSource.LockLiveVolumes); a volume partly read live before its
    //     lock held, or one that cannot be locked, counts as unguarded in rescue mode. Without rescue mode: 2.3.3 (no lock, no new
    //     warning). A backup with snapshots off is not changed (no lock: the image may be stored on one of its volumes).
    //  E. A locked volume is unavailable to other programs: the log says so when the lock is taken; the locks are released when the
    //     source is disposed (every way a job ends).
    //  G. Resuming a copy whose first run used snapshots: the markers say "changed" almost always; the refusal says why.
    //  H. The diagnostic log never holds change marker values, volume GUID names or labels: volumes are named by letter or by
    //     their offset on the disk, markers by a short hash (T26).

    /// <summary>A media error of the source in rescue mode: a damaged place of a device that still answers. Never zero-filled.</summary>
    internal sealed class MediaErrorException : IOException
    {
        public readonly int Code;
        public readonly long Offset;
        public readonly int ElapsedMs;      // how long the failed read took (its last attempt)
        public readonly int AnswerMs;       // T26: how long the question "does the device still answer" took after it

        public MediaErrorException(RawIOException e) : this(e.NativeErrorCode, e.Offset, e.ElapsedMs, e) { }

        public MediaErrorException(RawIOException e, int answerMs) : this(e.NativeErrorCode, e.Offset, e.ElapsedMs, answerMs, e) { }

        public MediaErrorException(int code, long offset, int elapsedMs, Exception inner) : this(code, offset, elapsedMs, 0, inner) { }

        public MediaErrorException(int code, long offset, int elapsedMs, int answerMs, Exception inner)
            : base(L.F("err.rescue.media", Fmt.Size(offset), code, offset), inner)
        {
            Code = code; Offset = offset; ElapsedMs = Math.Max(0, elapsedMs); AnswerMs = Math.Max(0, answerMs);
        }

        /// <summary>T26: what the failure cost: the read and the question after it (counted into the time budget).</summary>
        public long CostMs { get { return (long)ElapsedMs + AnswerMs; } }
    }

    /// <summary>The target came back in rescue mode but could not be confirmed to be the disk with this copy: nothing more is written to it.</summary>
    internal sealed class RescueStopException : IOException
    {
        public RescueStopException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>State of a byte range of the source during a rescue copy.</summary>
    internal enum RState { Untried = 0, Copied = 1, Free = 2, Unread = 3, Bad = 4 }

    /// <summary>
    /// Map of the source: a sorted list of contiguous ranges [start, length, state] covering the whole disk, neighbours with the
    /// same state merged. Per-state byte and range counts are kept up to date, so progress and damage figures cost nothing.
    /// Lookups are binary searches; the passes walk it with a cursor that only moves forward.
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
        readonly GapList<R> list = new GapList<R>();
        readonly long[] bytes = new long[5];
        readonly int[] counts = new int[5];
        public readonly long Size;
        /// <summary>Ranges looked at by Next (the cursor test counts them).</summary>
        public long ScanSteps;

        public RescueMap(long size) : this(size, false) { }

        RescueMap(long size, bool empty)
        {
            Size = size;
            if (size > 0 && !empty) { Ins(0, new R(0, size, RState.Untried)); bytes[0] = size; }
        }

        void Ins(int i, R r) { list.Insert(i, r); counts[(int)r.S]++; }


        public long Bytes(RState s) { return bytes[(int)s]; }
        /// <summary>Number of separate ranges in this state.</summary>
        public int Count(RState s) { return counts[(int)s]; }
        /// <summary>Copied, free and bad: what needs no more work.</summary>
        public long Settled { get { return bytes[1] + bytes[2] + bytes[4]; } }
        public int RangeCount { get { return list.Count; } }

        public RescueMap Clone()
        {
            RescueMap m = new RescueMap(Size, true);
            m.Assign(this);
            return m;
        }

        /// <summary>Takes over the ranges of another map of the same size (a roll back to the last confirmed state).</summary>
        public void Assign(RescueMap o)
        {
            list.CopyFrom(o.list);
            Array.Copy(o.bytes, bytes, bytes.Length);
            Array.Copy(o.counts, counts, counts.Length);
        }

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
            bytes[(int)s] += len;
            // The ranges [a, z) are replaced by at most three: a remnant before, the new range (merged with equal neighbours), a remnant after.
            // Entries are overwritten in place where the count stays the same, so the common case costs no shifting of the list.
            R first = list[i], last = list[j - 1];
            long ns = start, ne = end;
            int a = i, z = j, k = 0;
            R[] rep = new R[3];
            if (first.Start < start)
            {
                if (first.S == s) ns = first.Start;
                else rep[k++] = new R(first.Start, start - first.Start, first.S);
            }
            else if (i > 0 && list[i - 1].S == s) { a = i - 1; ns = list[i - 1].Start; }
            long lastEnd = last.Start + last.Len;
            bool tail = false;
            if (lastEnd > end)
            {
                if (last.S == s) ne = lastEnd;
                else tail = true;
            }
            else if (j < list.Count && list[j].S == s) { z = j + 1; ne = list[j].Start + list[j].Len; }
            rep[k++] = new R(ns, ne - ns, s);
            if (tail) rep[k++] = new R(end, lastEnd - end, last.S);
            for (int q = a; q < z; q++) counts[(int)list[q].S]--;
            int old = z - a, common = Math.Min(old, k);
            for (int q = 0; q < common; q++) list[a + q] = rep[q];
            if (k > old)
            {
                R[] more = new R[k - old];
                Array.Copy(rep, old, more, 0, k - old);
                list.InsertRange(a + old, more);
            }
            else if (old > k) list.RemoveRange(a + k, old - k);
            for (int q = 0; q < k; q++) counts[(int)rep[q].S]++;
        }

        /// <summary>The first range in state s that ends after pos, clipped to start at pos or later.</summary>
        public bool Next(RState s, long pos, out long a, out long b)
        {
            a = b = 0;
            if (pos >= Size || list.Count == 0) return false;
            for (int i = Find(Math.Max(0, pos)); i < list.Count; i++)
            {
                ScanSteps++;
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

        /// <summary>What was not read: bad, unread and untried ranges, neighbours merged: { start, length }.</summary>
        public List<long[]> Losses()
        {
            List<long[]> res = new List<long[]>();
            foreach (R r in list)
            {
                if (r.S != RState.Bad && r.S != RState.Unread && r.S != RState.Untried) continue;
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

    /// <summary>
    /// A list kept in one array with a gap at the place of the last change: inserting or removing near the last change costs
    /// only the distance moved. The passes change the map at a cursor that moves forward, so a whole pass costs O(n) moves,
    /// where a List would shift the whole tail on every merge (quadratic with many fragments).
    /// </summary>
    internal sealed class GapList<T> : IEnumerable<T>
    {
        T[] a = new T[16];
        int gap, gapEnd = 16;       // the gap is [gap, gapEnd)

        public int Count { get { return a.Length - (gapEnd - gap); } }

        int Phys(int i) { return i < gap ? i : i + (gapEnd - gap); }

        public T this[int i]
        {
            get { if ((uint)i >= (uint)Count) throw new ArgumentOutOfRangeException("i"); return a[Phys(i)]; }
            set { if ((uint)i >= (uint)Count) throw new ArgumentOutOfRangeException("i"); a[Phys(i)] = value; }
        }

        void MoveGap(int i)
        {
            if (i < gap) { int n = gap - i; Array.Copy(a, i, a, gapEnd - n, n); gap = i; gapEnd -= n; }
            else if (i > gap) { int n = i - gap; Array.Copy(a, gapEnd, a, gap, n); gap = i; gapEnd += n; }
        }

        void Room(int n)
        {
            if (gapEnd - gap >= n) return;
            int count = Count, size = Math.Max(a.Length * 2, count + n + 16);
            T[] b = new T[size];
            Array.Copy(a, 0, b, 0, gap);
            int tail = a.Length - gapEnd;
            Array.Copy(a, gapEnd, b, size - tail, tail);
            a = b;
            gapEnd = size - tail;
        }

        public void Insert(int i, T x) { InsertRange(i, new T[] { x }); }

        public void InsertRange(int i, T[] xs)
        {
            if (i < 0 || i > Count) throw new ArgumentOutOfRangeException("i");
            Room(xs.Length);
            MoveGap(i);
            Array.Copy(xs, 0, a, gap, xs.Length);
            gap += xs.Length;
        }

        public void RemoveRange(int i, int n)
        {
            if (i < 0 || n < 0 || i + n > Count) throw new ArgumentOutOfRangeException("i");
            MoveGap(i);
            Array.Clear(a, gapEnd, n);
            gapEnd += n;
        }

        public void CopyFrom(GapList<T> o)
        {
            a = (T[])o.a.Clone();
            gap = o.gap; gapEnd = o.gapEnd;
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < gap; i++) yield return a[i];
            for (int i = gapEnd; i < a.Length; i++) yield return a[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }
    }

    /// <summary>What a rescue copy could not read, for the end of the job (JobContext.Rescue, the RESULT line, exit code 3).</summary>
    internal sealed class RescueResult
    {
        public long BadBytes, BudgetBytes, Largest, CopiedBytes, FreeBytes;
        public int Areas;
        public List<long[]> Losses = new List<long[]>();
        public bool Inconsistent;       // the copy may be inconsistent: resumed although the source had changed, or a volume was read partly from a snapshot (T23)
        public string InconsistentWhy = "the source changed between runs";      // for the diagnostic log
        public string MapPath;
        public long Lost { get { return BadBytes + BudgetBytes; } }
        public bool HasLoss { get { return Lost > 0; } }

        /// <summary>T26: marks the result as possibly inconsistent; the reasons are joined for the diagnostic log.</summary>
        public void AddInconsistent(string why)
        {
            if (!Inconsistent) { Inconsistent = true; InconsistentWhy = why; }
            else if (!InconsistentWhy.Contains(why)) InconsistentWhy += "; " + why;
        }
    }

    /// <summary>
    /// Change markers of a source disk's NTFS volumes, to notice between two runs of a copy that the source was written to.
    /// Read-only queries; a USN journal is never created.
    ///   usn:&lt;journal id&gt;:&lt;next USN&gt;:&lt;NTFS serial&gt;   when the volume has a USN journal (FSCTL_QUERY_USN_JOURNAL)
    ///   ntfs:&lt;NTFS serial&gt;:&lt;MFT valid data length&gt;:&lt;free clusters&gt;   otherwise (FSCTL_GET_NTFS_VOLUME_DATA)
    ///   ?   the volume could not be queried
    /// Text form: "volume=marker|volume=marker", volumes sorted.
    /// </summary>
    internal static class SourceMarkers
    {
        public static string Query(List<VolumeInfo> vols) { return Query(vols, null); }

        /// <summary>
        /// held: the volume handle this process keeps locked for a volume (T23), or null. A locked volume cannot be opened a second
        /// time, so its markers are read through the locking handle.
        /// </summary>
        public static string Query(List<VolumeInfo> vols, Func<string, SafeFileHandle> held)
        {
            SortedDictionary<string, string> m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (vols != null)
                foreach (VolumeInfo v in vols)
                {
                    if (v.FileSystem != "NTFS" || string.IsNullOrEmpty(v.Name) || m.ContainsKey(v.Name)) continue;
                    m[v.Name] = One(v, held != null ? held(v.Name) : null);
                }
            return Join(m);
        }

        static string One(VolumeInfo v, SafeFileHandle given)
        {
            SafeFileHandle h = given;
            try
            {
                if (h == null) h = Native.CreateFileW(v.Name.TrimEnd('\\'), Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) return "?";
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
            finally { if (h != null && h != given) h.Dispose(); }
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

        /// <summary>New markers, keeping the earlier one of a volume that cannot be queried now (the source just dropped out, say).</summary>
        public static string Merge(string before, string now)
        {
            SortedDictionary<string, string> a = Parse(before), b = Parse(now);
            foreach (KeyValuePair<string, string> kv in b)
                if (kv.Value != "?" || !a.ContainsKey(kv.Key)) a[kv.Key] = kv.Value;
            return Join(a);
        }

        /// <summary>Null when every volume that had a marker still has the same one; otherwise what changed (no marker values).</summary>
        public static string Diff(string saved, string now) { return Diff(saved, now, null); }

        /// <summary>
        /// As above. T26: the text is for the diagnostic log, so it holds neither marker values nor volume GUID names: name gives
        /// the volume of a key (its letter or offset; null: a GUID name becomes a short hash, anything else stays).
        /// </summary>
        public static string Diff(string saved, string now, Func<string, string> name)
        {
            SortedDictionary<string, string> a = Parse(saved), b = Parse(now);
            foreach (KeyValuePair<string, string> kv in a)
            {
                if (kv.Value == "?") continue;      // never known: nothing to compare
                string n, v = (name ?? Namer(null))(kv.Key);
                if (!b.TryGetValue(kv.Key, out n)) return "volume " + v + " is no longer there";
                if (n == "?") return "volume " + v + " cannot be queried any more";
                if (n != kv.Value) return "volume " + v + " changed (marker hash " + Hash(kv.Value) + " -> " + Hash(n) + ")";
            }
            return null;
        }

        /// <summary>T26: a short hash of a text, for the diagnostic log (8 hex digits of SHA-256).</summary>
        public static string Hash(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            return RescueSession.Sha(b, 0, b.Length).Substring(0, 8);
        }

        /// <summary>T26: markers for the diagnostic log: how many volumes, and a short hash of them all.</summary>
        public static string Summary(string markers)
        {
            int n = Parse(markers).Count;
            return n == 0 ? "(no NTFS volumes)" : n + (n == 1 ? " volume" : " volumes") + ", hash " + Hash(markers);
        }

        /// <summary>T26: the diagnostic name of a marker key (a volume GUID name): the letter or offset of that volume, else a short hash.</summary>
        public static Func<string, string> Namer(List<VolumeInfo> vols)
        {
            return delegate(string key)
            {
                if (vols != null)
                    foreach (VolumeInfo v in vols)
                        if (string.Equals(v.Name, key, StringComparison.OrdinalIgnoreCase)) return DiskSource.VolLogName(v);
                return key.StartsWith(@"\\?\", StringComparison.Ordinal) ? "#" + Hash(key) : key;
            };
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

    /// <summary>What the passes read. A media error is thrown as MediaErrorException; anything else (a device gone) as it is.</summary>
    internal interface IRescueSource
    {
        /// <summary>Reads n bytes at off into buf at bo; false when the whole span is free space (nothing read).</summary>
        bool Read(long off, byte[] buf, int bo, int n);
        int SectorSize { get; }
    }

    /// <summary>A DiskSource read in rescue mode (StopAtMedia).</summary>
    internal sealed class DiskRescueSource : IRescueSource
    {
        readonly DiskSource s;
        public DiskRescueSource(DiskSource s) { this.s = s; s.StopAtMedia = true; }
        public bool Read(long off, byte[] buf, int bo, int n) { return s.ReadSpan(off, buf, bo, n); }
        public int SectorSize { get { return s.SectorSize; } }
    }

    /// <summary>
    /// The passes of a rescue copy (easy data first, the damaged areas later, as ddrescue does):
    ///  Pass 1: sequential chunk reads in order, with a cursor that only moves forward. A media error is not retried: the chunk
    ///    stays unread and the next skip size (1 MiB, doubling with every error up to 64 MiB, back to 1 MiB after 8 MiB read
    ///    without an error) is left unread too.
    ///  Pass 2 (trim): each unread area is read in 64 KiB pieces forward from its start up to the first failure, then backward
    ///    from its end up to the first failure.
    ///  Pass 3 (scrape): what is still unread, 64 KiB at a time. A failed piece is read sector by sector only if the failure took
    ///    less than 3 s, and only while failed sector reads keep taking less than 3 s (and fewer than 16 fail in a row); the rest is bad.
    ///  Budget: the time spent in failed reads (T26: with the question whether the device still answers that follows each one),
    ///    all passes counted. Passes 2 and 3 stop once it is used up (budget 0: they do not run). Pass 1 goes on, but from then on
    ///    every failure skips the largest size (64 MiB) at once (budget 0: from the first failure). What is still unread then
    ///    becomes zeros and is reported as not read because of the time limit.
    /// A device that is gone or stops answering is never a bad area: it ends the passes (DiskIOException).
    /// </summary>
    internal sealed class RescueJob
    {
        public const int Piece = 65536;
        public const long SkipMin = 1L << 20, SkipMax = 64L << 20, SkipReset = 8L << 20;
        public const int SectorLevelMaxMs = 3000;
        public const int PersistMs = 30000;

        readonly IRescueSource src;
        readonly JobContext ctx;
        public readonly RescueMap Map;
        readonly long size, budgetMs;
        readonly int sector;
        readonly byte[] pbuf = new byte[Piece];
        long spentMs, skip = SkipMin, okRun, failures1, skips;
        int sectorLogged, lastPersist = Environment.TickCount;
        bool budgetLogged, skipMaxLogged;
        /// <summary>A checkpoint (flush of the target, then the map); called about every PersistInterval ms from the job thread.</summary>
        public Action Persist;
        public int PersistInterval = PersistMs;
        /// <summary>Test builds: the job is cancelled when pass 1 reaches this offset (-1: never).</summary>
        public long CancelAt = -1;

        public RescueJob(IRescueSource src, RescueMap map, JobContext ctx, long budgetMs)
        {
            this.src = src; this.ctx = ctx; Map = map;
            size = map.Size;
            this.budgetMs = Math.Max(0, budgetMs);
            sector = Math.Max(512, src.SectorSize);
        }

        public long SpentMs { get { return spentMs; } }
        public long BudgetMs { get { return budgetMs; } }

        /// <summary>A failed pass-1 read of [off, off + len): left unread for later, its time counted.</summary>
        public void Failed1(long off, int len, MediaErrorException e)
        {
            failures1++;
            Map.Set(off, len, RState.Unread);
            okRun = 0;
            spentMs += e.CostMs;
            if (failures1 <= 200)
                DiagLog.Warn("pass 1: media error reading " + len + " bytes at offset " + off + " (error " + e.Code + ", " + e.ElapsedMs + " ms" +
                             (e.AnswerMs > 0 ? ", " + e.AnswerMs + " ms more to ask the device" : "") + "): left unread for later");
            else if (failures1 == 201) DiagLog.Warn("pass 1: further media errors are only counted");
        }

        /// <summary>
        /// After a pass-1 failure: leaves the next skip-size bytes of the untried area at <paramref name="from"/> unread. Returns the
        /// bytes skipped. T26: once the time budget is used up (budget 0: at once) the skip is the largest size every time.
        /// </summary>
        public long SkipAfter(long from)
        {
            long a, b, n = 0;
            long want = skip;
            if (spentMs >= budgetMs)
            {
                want = SkipMax;
                if (!skipMaxLogged)
                {
                    skipMaxLogged = true;
                    DiagLog.Warn("pass 1: the time for failed reads is used up (" + spentMs + " of " + budgetMs + " ms): from here on every media error skips " +
                                 (SkipMax >> 20) + " MiB at once");
                }
            }
            if (Map.Next(RState.Untried, from, out a, out b) && a == from)
            {
                n = Math.Min(want, b - from);
                Map.Set(from, n, RState.Unread);
                skips++;
                if (skips <= 200) DiagLog.Warn("pass 1: skipping " + n + " bytes ahead, offsets " + from + ".." + (from + n) + " left unread for later");
                else if (skips == 201) DiagLog.Warn("pass 1: further skips are only counted");
            }
            skip = Math.Min(skip * 2, SkipMax);
            return n;
        }

        /// <summary>Pass 1 over everything not tried yet, in order, with a forward-only cursor. buf: at least one chunk.</summary>
        public void Pass1(RescueSink sink, byte[] buf)
        {
            long todo = Map.Bytes(RState.Untried);
            if (todo == 0) return;
            ctx.RescueStep = 1;
            DateTime t0 = DateTime.UtcNow;
            long failed0 = failures1, copied0 = Map.Bytes(RState.Copied);
            DiagLog.Info("pass 1 (fast copy) started: " + todo + " bytes not tried yet");
            long a, b, cursor = 0;
            int n = 0;
            while (Map.Next(RState.Untried, cursor, out a, out b))
            {
                long pos = a;
                while (pos < b)
                {
                    if ((n++ & 15) == 0) { ctx.Cancel.ThrowIfCancellationRequested(); Tick(); }
                    int len = (int)Math.Min(Engine.ChunkSize - pos % Engine.ChunkSize, b - pos);
                    if (CancelAt >= 0 && pos + len > CancelAt)
                    {
                        DiagLog.Info("test hook: cancelling at offset " + pos);
                        throw new OperationCanceledException();
                    }
                    bool any;
                    try { any = src.Read(pos, buf, 0, len); }
                    catch (MediaErrorException e)
                    {
                        Failed1(pos, len, e);
                        pos += len;
                        if (pos < b) pos += SkipAfter(pos);
                        continue;
                    }
                    if (any) sink(pos, buf, 0, len);
                    Map.Set(pos, len, any ? RState.Copied : RState.Free);
                    okRun += len;
                    if (okRun >= SkipReset && skip != SkipMin)
                    {
                        skip = SkipMin;
                        DiagLog.Info("pass 1: " + (SkipReset >> 20) + " MiB read without errors up to offset " + (pos + len) + "; skip size back to " + (SkipMin >> 20) + " MiB");
                    }
                    pos += len;
                }
                cursor = b;
            }
            Tick();
            DiagLog.Info("pass 1 finished in " + Secs(t0) + ": copied " + (Map.Bytes(RState.Copied) - copied0) + " bytes, " + (failures1 - failed0) +
                         " media errors; left for later: " + Map.Bytes(RState.Unread) + " bytes in " + Map.Count(RState.Unread) + " areas; map: " + Map.Summary());
        }

        /// <summary>
        /// T24, a backup written straight into the image (no room for the temporary file): pass 1 over the untried parts of
        /// [lo, hi) only, with no log lines of its own. While time for failed reads is left, a failure skips nothing (the caller
        /// reads the failed piece again at once with Pass2 / Pass3 on the same window); once it is used up, a failure leaves the
        /// next skip size unread, as pass 1 does.
        /// </summary>
        public void Pass1Range(RescueSink sink, byte[] buf, long lo, long hi)
        {
            ctx.RescueStep = 1;
            long a, b, cursor = lo;
            while (cursor < hi && Map.Next(RState.Untried, cursor, out a, out b) && a < hi)
            {
                b = Math.Min(b, hi);
                long pos = a;
                while (pos < b)
                {
                    ctx.Cancel.ThrowIfCancellationRequested();
                    int len = (int)Math.Min(Engine.ChunkSize - pos % Engine.ChunkSize, b - pos);
                    if (CancelAt >= 0 && pos + len > CancelAt)
                    {
                        DiagLog.Info("test hook: cancelling at offset " + pos);
                        throw new OperationCanceledException();
                    }
                    bool any;
                    try { any = src.Read(pos, buf, 0, len); }
                    catch (MediaErrorException e)
                    {
                        Failed1(pos, len, e);
                        pos += len;
                        long x, y;
                        if (!BudgetLeft && Map.Next(RState.Untried, pos, out x, out y) && x == pos) pos += SkipAfter(pos);
                        continue;
                    }
                    if (any) sink(pos, buf, 0, len);
                    Map.Set(pos, len, any ? RState.Copied : RState.Free);
                    okRun += len;
                    if (okRun >= SkipReset && skip != SkipMin)
                    {
                        skip = SkipMin;
                        DiagLog.Info("pass 1: " + (SkipReset >> 20) + " MiB read without errors up to offset " + (pos + len) + "; skip size back to " + (SkipMin >> 20) + " MiB");
                    }
                    pos += len;
                }
                cursor = b;
            }
            Tick();
        }

        /// <summary>T24: time for failed reads is left (a budget of 0 has none).</summary>
        public bool BudgetLeft { get { return budgetMs > 0 && spentMs < budgetMs; } }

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
                ctx.Log(L.F("log.rescue.budgetout", budgetMs / 60000));
            }
            return true;
        }

        /// <summary>One piece of passes 2 and 3: on success it goes to the sink and is marked; on failure the time is counted and the error returned.</summary>
        MediaErrorException ReadPiece(long p, int n, RescueSink sink)
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            bool any;
            try { any = src.Read(p, pbuf, 0, n); }
            catch (MediaErrorException e) { spentMs += e.CostMs; return e; }
            if (any) sink(p, pbuf, 0, n);
            Map.Set(p, n, any ? RState.Copied : RState.Free);
            Tick();
            return null;
        }

        bool BudgetZero()
        {
            if (budgetMs > 0) return false;
            if (!budgetLogged && Map.Bytes(RState.Unread) > 0)
            {
                budgetLogged = true;
                DiagLog.Info("rescue budget 0: passes 2 and 3 do not run; " + Map.Bytes(RState.Unread) + " unread bytes become zeros");
            }
            return true;
        }

        /// <summary>Pass 2 (trim) over the unread areas.</summary>
        public void Pass2(RescueSink sink) { Pass2(sink, 0, size, false); }

        /// <summary>Pass 2 over the unread areas inside [lo, hi); quiet (T24, one window of a backup without the temporary file): no start and end lines.</summary>
        public void Pass2(RescueSink sink, long lo, long hi, bool quiet)
        {
            List<long[]> rs = Map.Ranges(RState.Unread, lo, hi);
            if (rs.Count == 0 || BudgetZero() || Out()) return;
            DateTime t0 = DateTime.UtcNow;
            long before = Map.Bytes(RState.Unread);
            if (!quiet)
            {
                ctx.RescueStep = 2;
                DiagLog.Info("pass 2 (trim) started: " + rs.Count + " unread areas, " + before + " bytes; failed-read time so far " + spentMs + " of " + budgetMs + " ms");
                ctx.Log(L.F("log.rescue.pass2", Fmt.Size(before), rs.Count));
            }
            bool stopped = false;
            foreach (long[] r in rs)
            {
                long p = r[0], b = r[1];
                while (p < b)
                {
                    if (Out()) { stopped = true; break; }
                    int n = (int)Math.Min(Piece, b - p);
                    if (ReadPiece(p, n, sink) != null) break;
                    p += n;
                }
                if (stopped) break;
                long stop = Math.Min(b, p + Piece), q = b;      // the piece that failed going forward stays for pass 3
                while (q > stop)
                {
                    if (Out()) { stopped = true; break; }
                    int n = (int)Math.Min(Piece, q - stop);
                    if (ReadPiece(q - n, n, sink) != null) break;
                    q -= n;
                }
                if (stopped) break;
            }
            Tick();
            if (!quiet)
                DiagLog.Info("pass 2 finished in " + Secs(t0) + ": " + (before - Map.Bytes(RState.Unread)) + " bytes recovered; still unread " + Map.Bytes(RState.Unread) +
                             " bytes in " + Map.Count(RState.Unread) + " areas; failed-read time " + spentMs + " of " + budgetMs + " ms");
        }

        /// <summary>Pass 3 (scrape) over what is still unread.</summary>
        public void Pass3(RescueSink sink) { Pass3(sink, 0, size, false); }

        /// <summary>Pass 3 over what is still unread inside [lo, hi); quiet as in Pass2.</summary>
        public void Pass3(RescueSink sink, long lo, long hi, bool quiet)
        {
            List<long[]> rs = Map.Ranges(RState.Unread, lo, hi);
            if (rs.Count == 0 || BudgetZero() || Out()) return;
            DateTime t0 = DateTime.UtcNow;
            long before = Map.Bytes(RState.Unread), bad0 = Map.Bytes(RState.Bad);
            if (!quiet)
            {
                ctx.RescueStep = 3;
                DiagLog.Info("pass 3 (scrape) started: " + rs.Count + " unread areas, " + before + " bytes");
                ctx.Log(L.F("log.rescue.pass3", Fmt.Size(before)));
            }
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
            long badNew = Map.Bytes(RState.Bad) - bad0;
            if (!quiet)
                DiagLog.Info("pass 3 finished in " + Secs(t0) + ": " + (before - Map.Bytes(RState.Unread) - badNew) + " bytes recovered, " + badNew +
                             " bytes found bad; still unread " + Map.Bytes(RState.Unread) + " bytes; failed-read time " + spentMs + " of " + budgetMs + " ms");
        }

        /// <summary>
        /// One failed piece, sector by sector, while failures stay quick: a failed sector read of 3 s or more, or 16 failures in a
        /// row, make the rest of the piece bad unread. The piece goes to the sink in one write (bad sectors as zeros).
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
                    bool d = src.Read(p + s, pbuf, s, m);
                    good[i] = (byte)(d ? 1 : 2);
                    if (d) any = true;
                    run = 0;
                }
                catch (MediaErrorException e)
                {
                    spentMs += e.CostMs;
                    Map.Set(p + s, m, RState.Bad);
                    run++;
                    if (e.ElapsedMs >= SectorLevelMaxMs && s + m < n)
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
        }

        /// <summary>Progress and, about every PersistInterval ms, a checkpoint.</summary>
        void Tick()
        {
            ctx.Report(Map.Settled, size);
            NoteDamage();
            int now = Environment.TickCount;
            if (Persist != null && now - lastPersist >= PersistInterval)
            {
                lastPersist = now;
                Persist();
            }
        }

        /// <summary>T25: the live numbers for the window (read-only copies; the map itself is only touched by the job thread).</summary>
        void NoteDamage()
        {
            ctx.NoteRescue(Map.Bytes(RState.Bad) + Map.Bytes(RState.Unread), Map.Count(RState.Bad) + Map.Count(RState.Unread));
        }

        public void End()
        {
            NoteDamage();
            DiagLog.Info("rescue passes done: failed-read time " + spentMs + " ms of a budget of " + budgetMs + " ms" + (Map.Bytes(RState.Unread) > 0 && spentMs >= budgetMs ? " (used up)" : "") +
                         "; map: " + Map.Summary());
        }

        public RescueResult Result()
        {
            RescueResult r = new RescueResult();
            r.BadBytes = Map.Bytes(RState.Bad);
            r.BudgetBytes = Map.Bytes(RState.Unread) + Map.Bytes(RState.Untried);
            r.CopiedBytes = Map.Bytes(RState.Copied);
            r.FreeBytes = Map.Bytes(RState.Free);
            r.Losses = Map.Losses();
            r.Areas = r.Losses.Count;
            foreach (long[] l in r.Losses) if (l[1] > r.Largest) r.Largest = l[1];
            return r;
        }
    }

    /// <summary>Whether an unfinished rescue copy can be continued; the window asks through RescueSession.ProbeClone.</summary>
    internal sealed class ResumeCheck
    {
        public bool Ok;
        public bool SourceChanged;      // the source volumes were written to since the copy was interrupted
        public string Reason;           // why not (user-visible), when !Ok
        public long Done, Left;
        public string MapPath;
        public RescueSession Session;
    }

    /// <summary>
    /// Identity, map file and resume of one rescue copy. The map lives in a folder that is never on the source disk
    /// (DiagLog.RescueFolder), as rescue-&lt;id&gt;.map (a header of key=value lines, then "start length state" per range), next to
    /// rescue-&lt;id&gt;.head, the first chunk of the source (its partition table goes to the target last). Both are replaced atomically.
    /// Durability: a map is only ever written for a state the target has confirmed (FlushStrict succeeded after the writes it
    /// lists, and the sampled blocks read back). When the target fails, the map of the last confirmed state is what stays.
    /// Identity of the target: a random marker in sector 0 (written before any rescue write, replaced by the real first chunk
    /// at the very end; no boot signature, no partition table) and up to 8 hashes of 4 KiB blocks of copied data.
    /// </summary>
    internal sealed class RescueSession
    {
        public const string Magic = "DDUP-RESCUE-MAP 3";
        const string MarkerText = "DDUP RESCUE COPY IN PROGRESS";
        const int SampleLen = 4096;

        public string SourceKey = "", TargetKey = "", SourceText = "", TargetText = "", MapPath, HeadPath, Token = "", Samples = "";
        public bool Grow;
        public long Size;
        public int TargetSector = 512;
        public RescueMap Map;
        public byte[] Head;
        public int HeadMode;            // 1 the first chunk was read whole, 2 it is put together piece by piece (sector for sector copy)
        public bool Resumed, SourceChanged, Unconfirmed;
        public bool Snapshots;          // T23: the first run read volumes through snapshots (Windows kept writing to them meanwhile)
        public string Markers = "";     // change markers of the source volumes (SourceMarkers)
        /// <summary>
        /// T26: the volumes read partly from a snapshot and partly directly, by this run or an earlier run of this copy (names as
        /// in DiskSource.MixedVolumes; MixedUnknown: a map written before the names were kept, whose first run used snapshots).
        /// </summary>
        public readonly List<string> Mixed = new List<string>();
        public const string MixedUnknown = "*";
        /// <summary>
        /// T29: the volumes an EARLIER run of this copy read (at least one byte) from a snapshot (EarlierSnap, map key
        /// source-snapread) or live with neither a lock nor a snapshot (EarlierLive, source-unguarded), by their extent on the
        /// source disk (VolExtent; the name is for messages only). Loaded from the map; this run's own volumes are added to what
        /// the map file says (nowSnap, nowLive), never to these lists. An entry that cannot be read makes the copy mixed (*).
        /// </summary>
        public readonly List<VolExtent> EarlierSnap = new List<VolExtent>(), EarlierLive = new List<VolExtent>();
        readonly List<VolExtent> nowSnap = new List<VolExtent>(), nowLive = new List<VolExtent>();
        /// <summary>
        /// T30: volumes of EarlierSnap that a later (resumed) run already read or settled as free (map key source-across): their
        /// copy holds two moments in time, so every run that finishes this copy warns for them, whether it reads them or not.
        /// EarlierAcross is loaded from the map; this run's additions (nowAcross) only go to the map file.
        /// </summary>
        public readonly List<VolExtent> EarlierAcross = new List<VolExtent>();
        readonly List<VolExtent> nowAcross = new List<VolExtent>();
        public DiskTarget Target;
        public DiskSource Source;
        public JobContext Ctx;

        // The last state the target confirmed.
        RescueMap goodMap;
        byte[] goodHead;
        int goodHeadMode;
        string goodSamples = "";
        long[] goodCheck;
        string writtenHeadSha = "";

        public byte[] MarkerSector { get { return TokenSector(Token, TargetSector); } }

        /// <summary>Whether there is a confirmed state to go back to when the target comes back.</summary>
        public bool CanRollBack { get { return goodMap != null && !Unconfirmed; } }

        public static string Sha(byte[] b, int off, int len)
        {
            byte[] h;
            using (SHA256 s = new SHA256Cng()) h = s.ComputeHash(b, off, len);
            StringBuilder sb = new StringBuilder(64);
            foreach (byte x in h) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        static string Id(string sourceKey, string targetKey)
        {
            byte[] b = Encoding.UTF8.GetBytes(sourceKey + "\n" + targetKey);
            return Sha(b, 0, b.Length).Substring(0, 16);
        }

        static string Up(string s) { return (s ?? "").Trim().ToUpperInvariant().Replace('|', ' ').Replace('\n', ' ').Replace('\r', ' '); }

        /// <summary>The key of a source: a disk by DiskIdentity (serial, model, size), a file by its full path.</summary>
        public static string SourceKeyOf(JobSpec spec, DiskIdentity id, out string text)
        {
            if (Jobs.IsDisk(spec.Source))
            {
                text = (id.Model.Length > 0 ? id.Model : "-") + ", " + id.Size.ToString(CultureInfo.InvariantCulture) + " bytes";
                return "disk|" + Up(id.Serial) + "|" + Up(id.Model) + "|" + id.Size.ToString(CultureInfo.InvariantCulture);
            }
            string full = Path.GetFullPath(spec.Source);
            text = "file " + DiagLog.Clean(full);
            return "file|" + Up(full);
        }

        /// <summary>The key of a target, the same way.</summary>
        public static string TargetKeyOf(JobSpec spec, DiskIdentity id, out string text)
        {
            if (Jobs.IsDisk(spec.Target))
            {
                text = (id.Model.Length > 0 ? id.Model : "-") + ", " + id.Size.ToString(CultureInfo.InvariantCulture) + " bytes";
                return "disk|" + Up(id.Serial) + "|" + Up(id.Model) + "|" + id.Size.ToString(CultureInfo.InvariantCulture);
            }
            string full = Path.GetFullPath(spec.Target);
            text = "file " + DiagLog.Clean(full);
            string key = "file|" + Up(full);
#if VERIFYTEST
            string ts = RescueTestHooks.TargetSerial();
            if (ts != null) key += "|" + Up(ts);        // the file pretends to be a disk with this serial number
#endif
            return key;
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
        /// Sector 0 of a target while a rescue copy is in progress: a text marker and the random token, zeros elsewhere. No boot
        /// signature (bytes 510-511 are zero) and no partition entries, so nothing takes it for a valid MBR or GPT disk.
        /// </summary>
        public static byte[] TokenSector(string token, int sectorSize)
        {
            byte[] s = new byte[Math.Max(512, sectorSize)];
            byte[] m = Encoding.ASCII.GetBytes(MarkerText);
            Buffer.BlockCopy(m, 0, s, 0, m.Length);
            byte[] t = Encoding.ASCII.GetBytes(token ?? "");
            Buffer.BlockCopy(t, 0, s, 64, Math.Min(t.Length, 128));
            return s;
        }

        /// <summary>T29: the token of the rescue marker in a sector 0 (TokenSector), or null when the sector holds no such marker.</summary>
        internal static string TokenIn(byte[] sector)
        {
            if (sector == null || sector.Length < 512) return null;
            byte[] m = Encoding.ASCII.GetBytes(MarkerText);
            for (int i = 0; i < m.Length; i++) if (sector[i] != m[i]) return null;
            string t = Encoding.ASCII.GetString(sector, 64, 64);
            foreach (char c in t) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return null;
            return t;
        }

        /// <summary>The change markers of the source volumes as they are now, before this run's snapshots (resume only).</summary>
        public static string MarkersBeforeOpen(JobSpec spec)
        {
            try
            {
                if (!Jobs.IsDisk(spec.Source))
                {
#if VERIFYTEST
                    string t = SourceMarkers.TestMarker();
                    if (t != null) return t;
#endif
                    return "";
                }
                return SourceMarkers.Query(Jobs.FindDisk(spec.Source, spec.SourceId).Volumes);
            }
            catch (Exception ex) { DiagLog.Warn("resume: the change markers of the source could not be read: " + ex.Message); return ""; }
        }

        /// <summary>
        /// T30: the target is a disk without a serial number (named by model and size only, like an identical twin). Test builds:
        /// DDUP_TEST_TARGET_NOSERIAL=1 makes a file target count as one.
        /// </summary>
        internal static bool NoSerialTarget(JobSpec spec) { return NoSerialTarget(spec, spec != null ? spec.TargetId : null); }

        internal static bool NoSerialTarget(JobSpec spec, DiskIdentity id)
        {
            if (spec == null) return false;
#if VERIFYTEST
            if (!Jobs.IsDisk(spec.Target) && Environment.GetEnvironmentVariable("DDUP_TEST_TARGET_NOSERIAL") == "1") return true;
#endif
            return Jobs.IsDisk(spec.Target) && (id == null || Up(id.Serial).Length == 0);
        }

        /// <summary>
        /// T30: the file name of a map: rescue-&lt;id&gt;.map, or for a target without a serial number rescue-&lt;id&gt;-&lt;first 16
        /// hex digits of the copy's random token&gt;.map (nothing personal: the id is a hash, the token random).
        /// </summary>
        internal static string MapName(string id, string token, bool noSerial)
        {
            string t = token ?? "";
            return "rescue-" + id + (noSerial && t.Length >= 16 ? "-" + t.Substring(0, 16) : "") + ".map";
        }

        /// <summary>A new session at the start of rescue mode; replaces an older map of the same source and target.</summary>
        public static RescueSession Create(JobSpec spec, DiskSource src, DiskTarget dst, JobContext ctx)
        {
            RescueSession s = new RescueSession();
            s.SourceKey = SourceKeyOf(spec, spec.SourceId, out s.SourceText);
            s.TargetKey = TargetKeyOf(spec, spec.TargetId, out s.TargetText);
            s.Size = src.Length; s.Grow = spec.Grow;
            s.TargetSector = Math.Max(512, dst.SectorSize);
            s.Token = NewToken();
            s.Target = dst; s.Source = src; s.Ctx = ctx;
            string dir = DiagLog.RescueFolder(src.DiskNumber);
            if (dir != null)
            {
                // T30: a target disk without a serial number shares its key (and so this name) with an identical twin, whose
                // interrupted copy ForgetTarget kept: this copy's files carry a part of its own random token instead.
                string name = MapName(Id(s.SourceKey, s.TargetKey), s.Token, NoSerialTarget(spec));
                s.MapPath = Path.Combine(dir, name);
                s.HeadPath = Path.ChangeExtension(s.MapPath, ".head");
                s.Delete();
                DiagLog.Info("rescue map: " + DiagLog.Clean(s.MapPath));
            }
            else
            {
                ctx.Warn(L.T("warn.rescue.nomapfolder"));
                DiagLog.Warn("rescue map: no writable folder outside the source disk; progress is not saved, this copy cannot be resumed");
            }
            return s;
        }

        // ---- checkpoints ----

        /// <summary>
        /// Flushes the target (FlushStrict), reads the sampled blocks back, and makes the state now the confirmed one; the map file
        /// is written for it. A target that dropped out throws DiskIOException (Target, Gone). A target that answers but refuses
        /// the flush: warned once (ctx.Warn), no map from then on, the copy goes on. Returns whether a map file was written.
        /// </summary>
        public bool Checkpoint(string status)
        {
            if (Unconfirmed || Target == null) return false;
            int code = Target.FlushConfirm();
            if (code != 0)
            {
                if (DeviceErrors.IsGone(code) || !Target.Answers())
                {
                    DiagLog.Warn("rescue checkpoint: the target did not confirm its writes (flush failed with Windows error " + code + ") and is gone; the last confirmed state stays");
                    throw DiskIOException.Make(true, Target.Title, 0, new RawIOException(code, 0).Judged(!DeviceErrors.IsGone(code), false));
                }
                NoConfirm("the flush of its write cache failed with Windows error " + code);
                return false;
            }
            try { Samples = TakeSamples(); }
            catch (DiskIOException ex) { if (ex.Target && ex.Gone) throw; NoConfirm("a sampled block could not be read back: " + ex.Message); return false; }
            catch (Exception ex) { NoConfirm("a sampled block could not be read back: " + ex.Message); return false; }
            goodMap = Map.Clone();
            goodHead = Head != null ? (byte[])Head.Clone() : null;
            goodHeadMode = HeadMode;
            goodSamples = Samples;
            goodCheck = Target.CheckMark();
            if (MapPath == null) return false;
            return WriteFiles(status, goodMap, goodHead, goodHeadMode, goodSamples);
        }

        /// <summary>The target answers but does not confirm what was written: said once, the map is deleted, the copy goes on.</summary>
        void NoConfirm(string why)
        {
            Unconfirmed = true;
            DiagLog.Warn("rescue: the target answers but does not confirm written data (" + why + "); progress cannot be saved, this copy cannot be resumed; the copy goes on");
            Delete();
            MapPath = null; HeadPath = null;
            if (Ctx != null) Ctx.Warn(L.T("warn.rescue.noflush"));
        }

        /// <summary>The loaded map of a resumed copy is a confirmed state: the target holds its marker and its sampled blocks.</summary>
        public void PrimeConfirmed()
        {
            goodMap = Map.Clone();
            goodHead = Head != null ? (byte[])Head.Clone() : null;
            goodHeadMode = HeadMode;
            goodSamples = Samples;
            goodCheck = Target != null ? Target.CheckMark() : null;
            if (HeadMode != 0 && Head != null) writtenHeadSha = Sha(Head, 0, Head.Length);
        }

        /// <summary>The target came back: everything goes back to the last confirmed state, written again from there.</summary>
        public void RollBack()
        {
            Map.Assign(goodMap);
            Head = goodHead != null ? (byte[])goodHead.Clone() : null;
            HeadMode = goodHeadMode;
            Samples = goodSamples;
            Target.CheckTruncate(goodCheck);
        }

        /// <summary>Writes the map of the last confirmed state (the target failed or the job stopped). False when there is none.</summary>
        public bool WriteLastGood(string status)
        {
            if (MapPath == null || goodMap == null || Unconfirmed) return false;
            return WriteFiles(status, goodMap, goodHead, goodHeadMode, goodSamples);
        }

        /// <summary>End of a job with losses: the map stays as a record of them (status finished: it cannot be continued).</summary>
        public bool SaveFinal()
        {
            if (MapPath == null) return false;
            bool ok = WriteFiles("finished", Map, null, 0, Samples);
            try { if (HeadPath != null && File.Exists(HeadPath)) File.Delete(HeadPath); } catch (Exception) { }
            return ok;
        }

        /// <summary>Up to 8 blocks of copied data spread over the disk: "targetOffset:sha256;..." (read back from the target after a flush).</summary>
        string TakeSamples()
        {
            if (Target == null) return "";
            StringBuilder sb = new StringBuilder();
            long floor = Head != null ? Head.Length : Engine.ChunkSize, last = -1;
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

        void TakeMarkers()
        {
            if (Source == null) return;
            try { Markers = SourceMarkers.Merge(Markers, Source.ChangeMarkers()); }
            catch (Exception ex) { DiagLog.Warn("rescue: change markers of the source not read: " + ex.Message); }
        }

        /// <summary>T26: adds the volumes the source reports as mixed now (call while its snapshots are still known: before ReleaseSnapshots).</summary>
        public void NoteMixed()
        {
            if (Source == null) return;
            foreach (string v in Source.MixedVolumes()) if (!Mixed.Contains(v)) Mixed.Add(v);
        }

        /// <summary>
        /// T29: adds the volumes this run read from a snapshot or unguarded (for the map file; call before ReleaseSnapshots, as
        /// NoteMixed). A later run that reads any of them again ends with a warning and "may be inconsistent".
        /// </summary>
        public void NoteReads()
        {
            if (Source == null) return;
            foreach (VolExtent v in Source.SnapshotReadVolumes()) VolExtent.AddTo(nowSnap, v);
            foreach (VolExtent v in Source.UnguardedReadVolumes()) VolExtent.AddTo(nowLive, v);
            // T30: a volume an earlier run read from a snapshot, of which this run read (or settled as free) anything: from now on
            // it is copied from two moments in time, even if a later run reads nothing more of it.
            foreach (VolExtent v in EarlierSnap) if (Source.ReadFrom(v.Start, v.Length) > 0) VolExtent.AddTo(nowAcross, v);
        }

        static string Joined(List<VolExtent> a, List<VolExtent> b)
        {
            List<VolExtent> all = new List<VolExtent>(a);
            foreach (VolExtent v in b) VolExtent.AddTo(all, v);
            List<string> parts = new List<string>();
            foreach (VolExtent v in all) parts.Add(v.ToString());
            return OneLine(string.Join("|", parts.ToArray()));
        }

        /// <summary>T29: the entries of a map value; false when one of them cannot be read (an older or damaged entry).</summary>
        static bool SplitInto(string value, List<VolExtent> into)
        {
            bool ok = true;
            foreach (string v in value.Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                VolExtent e = VolExtent.Parse(v);
                if (e == null) ok = false;
                else VolExtent.AddTo(into, e);
            }
            return ok;
        }

        static string OneLine(string s) { return (s ?? "").Replace('\r', ' ').Replace('\n', ' '); }

        string Body(RescueMap map, byte[] head, int headMode, string samples)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("source=").Append(OneLine(SourceText)).Append('\n');
            sb.Append("source-key=").Append(OneLine(SourceKey)).Append('\n');
            sb.Append("source-size=").Append(Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("source-markers=").Append(OneLine(Markers)).Append('\n');
            sb.Append("source-changed=").Append(SourceChanged ? "yes" : "no").Append('\n');
            sb.Append("source-snapshots=").Append(Snapshots ? "yes" : "no").Append('\n');
            sb.Append("source-mixed=").Append(OneLine(string.Join("|", Mixed.ToArray()))).Append('\n');      // T26
            sb.Append("source-snapread=").Append(Joined(EarlierSnap, nowSnap)).Append('\n');                  // T29
            sb.Append("source-unguarded=").Append(Joined(EarlierLive, nowLive)).Append('\n');                 // T29
            sb.Append("source-across=").Append(Joined(EarlierAcross, nowAcross)).Append('\n');                // T30
            sb.Append("target=").Append(OneLine(TargetText)).Append('\n');
            sb.Append("target-key=").Append(OneLine(TargetKey)).Append('\n');
            sb.Append("target-token=").Append(Token).Append('\n');
            sb.Append("target-sector=").Append(TargetSector.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("target-samples=").Append(samples ?? "").Append('\n');
            sb.Append("grow=").Append(Grow ? "yes" : "no").Append('\n');
            sb.Append("head=").Append(headMode == 1 ? "read" : headMode == 2 ? "pieces" : "none").Append('\n');
            sb.Append("head-sha=").Append(headMode != 0 && head != null ? Sha(head, 0, head.Length) : "").Append('\n');
            sb.Append("summary=").Append(map.Summary()).Append('\n');
            sb.Append("ranges:\n");
            map.Write(sb);
            return sb.ToString();
        }

        /// <summary>The text of a map file (also for the self-test).</summary>
        internal string MapText(string status, RescueMap map, byte[] head, int headMode, string samples)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Magic).Append('\n');
            sb.Append("version=").Append(Program.Version).Append('\n');
            sb.Append("time=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("status=").Append(status).Append('\n');
            sb.Append(Body(map, head, headMode, samples));
            return sb.ToString();
        }

        bool WriteFiles(string status, RescueMap map, byte[] head, int headMode, string samples)
        {
            try
            {
                TakeMarkers();
                NoteMixed();
                NoteReads();
                if (head != null && headMode != 0 && HeadPath != null)
                {
                    string sha = Sha(head, 0, head.Length);
                    if (sha != writtenHeadSha) { WriteAtomic(HeadPath, head); writtenHeadSha = sha; }
                }
                WriteAtomic(MapPath, Encoding.UTF8.GetBytes(MapText(status, map, head, headMode, samples)));
                // T26: never the marker values themselves in the diagnostic log.
                DiagLog.Info("rescue map saved (" + status + "): " + map.Summary() + "; change markers: " + SourceMarkers.Summary(Markers) +
                             (Mixed.Count > 0 ? "; volumes read partly from a snapshot: " + Mixed.Count : ""));
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Warn("rescue map could not be saved: " + ex.Message);
                return false;
            }
        }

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

        /// <summary>A job that failed in a way that leaves the target's state unknown: no map is kept, the next run starts over.</summary>
        public void Discard(string why)
        {
            if (MapPath == null) return;
            Delete();
            DiagLog.Warn("rescue map deleted, the copy cannot be resumed: " + why);
        }

        /// <summary>
        /// T26 (F4): a new (not resumed) job is about to write to this target: every rescue map whose target is this one is deleted,
        /// in every folder maps are kept in (whatever its source), so that no interrupted copy can be resumed onto data another job
        /// has written. id: the disk the user chose (null for a file target). Never throws.
        /// T29: sector0 is sector 0 of the target as it is now (read through the checked handle; null when unknown). A disk without
        /// a serial number is named only by model and size, so an identical twin has the same key: then only the maps whose
        /// marker is the one actually in sector 0 are deleted; the map of a copy to a twin disk (which keeps its marker) stays.
        /// </summary>
        public static void ForgetTarget(JobSpec spec, DiskIdentity id, byte[] sector0)
        {
            try
            {
                string text;
                string key = OneLine(TargetKeyOf(spec, id, out text));
                bool noSerial = NoSerialTarget(spec, id);
                string onDisk = noSerial ? TokenIn(sector0) : null;
                if (noSerial) DiagLog.Info("rescue maps: the target disk has no serial number; only a map whose marker is in its sector 0 is deleted (" + (onDisk != null ? "a marker is there" : "no marker there") + ")");
                int n = 0;
                foreach (string dir in DiagLog.RescueFolders())
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string map in Directory.GetFiles(dir, "rescue-*.map"))
                    {
                        string tk;
                        try { tk = HeaderValue(map, "target-key"); }
                        catch (Exception ex) { DiagLog.Warn("rescue map " + DiagLog.Clean(map) + " could not be read: " + ex.Message); continue; }
                        if (tk != key) continue;
                        if (noSerial)
                        {
                            string tt;
                            try { tt = HeaderValue(map, "target-token"); }
                            catch (Exception ex) { DiagLog.Warn("rescue map " + DiagLog.Clean(map) + " could not be read: " + ex.Message); continue; }
                            if (onDisk == null || tt != onDisk)
                            {
                                DiagLog.Info("rescue map " + DiagLog.Clean(map) + " kept: its target has the same model and size but its marker is not in sector 0 of this disk (another disk without a serial number)");
                                continue;
                            }
                        }
                        try
                        {
                            File.Delete(map);
                            string head = Path.ChangeExtension(map, ".head");
                            if (File.Exists(head)) File.Delete(head);
                            n++;
                            DiagLog.Info("rescue map " + DiagLog.Clean(map) + " deleted: its target is written by this job, the copy it describes can no longer be resumed");
                        }
                        catch (Exception ex) { DiagLog.Warn("rescue map " + DiagLog.Clean(map) + " of this target could not be deleted: " + ex.Message); }
                    }
                }
                if (n == 0) DiagLog.Info("rescue maps: none for this target");
            }
            catch (Exception ex) { DiagLog.Warn("rescue maps of this target not checked: " + ex.Message); }
        }

        /// <summary>One header value of a map file ("" when it has none, null when it is not a map of this version).</summary>
        static string HeaderValue(string path, string key)
        {
            using (StreamReader r = new StreamReader(path, Encoding.UTF8))
            {
                string l = r.ReadLine();
                if (l != Magic) return null;
                while ((l = r.ReadLine()) != null)
                {
                    if (l == "ranges:") break;
                    if (l.StartsWith(key + "=", StringComparison.Ordinal)) return l.Substring(key.Length + 1);
                }
            }
            return "";
        }

        // ---- resume ----

        static string Get(Dictionary<string, string> h, string k)
        {
            string v;
            return h.TryGetValue(k, out v) ? v : "";
        }

        /// <summary>Reads a map file; null when there is none or it is not one this program wrote.</summary>
        internal static RescueSession Load(string path, out string status, out string problem)
        {
            status = ""; problem = null;
            if (path == null || !File.Exists(path)) return null;
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length == 0 || lines[0] != Magic) { problem = "not a map of this version"; return null; }
            Dictionary<string, string> h = new Dictionary<string, string>();
            List<string> ranges = new List<string>();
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
            status = Get(h, "status");
            long size;
            if (!long.TryParse(Get(h, "source-size"), NumberStyles.None, CultureInfo.InvariantCulture, out size) || size <= 0) { problem = "no source size"; return null; }
            RescueMap map = RescueMap.Parse(ranges, size);
            if (map == null) { problem = "the ranges are damaged"; return null; }
            RescueSession s = new RescueSession();
            s.MapPath = path;
            s.HeadPath = Path.ChangeExtension(path, ".head");
            s.Map = map; s.Size = size;
            s.SourceText = Get(h, "source"); s.SourceKey = Get(h, "source-key");
            s.TargetText = Get(h, "target"); s.TargetKey = Get(h, "target-key");
            s.Markers = Get(h, "source-markers");
            s.SourceChanged = Get(h, "source-changed") == "yes";
            s.Snapshots = Get(h, "source-snapshots") == "yes";
            // T26: the mixed volumes of earlier runs; a map without the key whose first run used snapshots counts as mixed.
            if (h.ContainsKey("source-mixed"))
            {
                foreach (string v in Get(h, "source-mixed").Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                    if (!s.Mixed.Contains(v)) s.Mixed.Add(v);
            }
            else if (s.Snapshots) s.Mixed.Add(MixedUnknown);
            // T29: how earlier runs read the volumes. A map without these keys whose first run used snapshots: which volumes were
            // read from them is not known, so (as an older map without source-mixed) it counts as mixed.
            // An entry that cannot be read (no extent: an older format, or damaged) is not known either: mixed, the safe side.
            if (h.ContainsKey("source-snapread") || h.ContainsKey("source-unguarded"))
            {
                bool ok = SplitInto(Get(h, "source-snapread"), s.EarlierSnap);
                ok &= SplitInto(Get(h, "source-unguarded"), s.EarlierLive);
                ok &= SplitInto(Get(h, "source-across"), s.EarlierAcross);     // T30 (absent in a T29 map: nothing)
                if (!ok && !s.Mixed.Contains(MixedUnknown)) s.Mixed.Add(MixedUnknown);
            }
            else if (s.Snapshots && !s.Mixed.Contains(MixedUnknown) && s.Mixed.Count == 0) s.Mixed.Add(MixedUnknown);
            s.Token = Get(h, "target-token");
            s.Samples = Get(h, "target-samples");
            s.Grow = Get(h, "grow") == "yes";
            int ts;
            if (int.TryParse(Get(h, "target-sector"), NumberStyles.None, CultureInfo.InvariantCulture, out ts) && ts >= 512 && ts <= 65536) s.TargetSector = ts;
            string hm = Get(h, "head");
            s.HeadMode = hm == "read" ? 1 : hm == "pieces" ? 2 : 0;
            s.headShaInFile = Get(h, "head-sha");
            return s;
        }

        string headShaInFile = "";

        /// <summary>
        /// Before a resumed run touches the target: is there an unfinished copy of this source to this target, and does everything
        /// still fit? Order: the checks of the target disk (identity, protection) before anything is read from it; then the map;
        /// then the target's marker and sampled blocks (reads only); then the source (its first 64 KiB, its change markers).
        /// Null when there is no unfinished copy. Throws when the target disk itself is refused. Writes nothing anywhere.
        /// </summary>
        public static ResumeCheck Check(JobSpec spec, DiskSource src, string markersNow)
        {
            TargetGate(spec);
            ResumeCheck rc = Find(spec, src.DiskNumber);
            if (rc == null || !rc.Ok) return rc;
            RescueSession s = rc.Session;
            if (s.Size != src.Length) return Refuse(rc, "the source size differs (" + s.Size + " in the map, " + src.Length + " now)", L.T("rescue.why.source"));
            string bad = TargetCheck(spec, s, Jobs.IsDisk(spec.Source) ? src.SectorSize : 0);
            if (bad != null) return Refuse(rc, "target: " + bad, L.T("rescue.why.target"));
            string why = SourceCheck(src, s);
            if (why != null) return Refuse(rc, why, L.T("rescue.why.source"));
            string diff = SourceMarkers.Diff(s.Markers, markersNow, SourceMarkers.Namer(src.Volumes));
            if (diff == null) DiagLog.Info("resume check: change markers of the source volumes unchanged: " + SourceMarkers.Summary(markersNow));
            else
            {
                rc.SourceChanged = true;
                DiagLog.Warn("resume check: the source was written to since the copy was interrupted: " + diff);
            }
            s.Markers = SourceMarkers.Merge(s.Markers, markersNow);
            return rc;
        }

        static ResumeCheck Refuse(ResumeCheck rc, string log, string reason)
        {
            DiagLog.Warn("resume check: not possible: " + log);
            rc.Ok = false; rc.Reason = reason;
            return rc;
        }

        /// <summary>The checks of the target that come before anything is read from it: the protection rules and the disk identity.</summary>
        static void TargetGate(JobSpec spec)
        {
            if (Jobs.IsDisk(spec.Target)) { Jobs.CheckTargetDisk(spec); return; }
#if VERIFYTEST
            string refused = RescueTestHooks.TargetRefusal();
            if (refused != null) { DiagLog.Warn("resume: target refused by the protection rules (test hook): " + refused); throw new IOException(refused); }
#endif
        }

        /// <summary>The map of this source and target, read and checked against the job; null when there is none.</summary>
        static ResumeCheck Find(JobSpec spec, int sourceDisk)
        {
            string st, tt;
            string sKey = SourceKeyOf(spec, spec.SourceId, out st), tKey = TargetKeyOf(spec, spec.TargetId, out tt);
            // T29: read-only: only folders that exist are searched; nothing is created.
            List<string> dirs = DiagLog.ExistingRescueFolders(sourceDisk);
            if (dirs.Count == 0) { DiagLog.Info("resume: no folder of rescue maps outside the source disk exists"); return null; }
            // T30: every candidate in every folder (rescue-<id>.map and, for a target without a serial number, rescue-<id>-<token>.map);
            // the one that can be continued wins, and among several the one whose marker is in sector 0 of the target.
            string id = Id(sKey, tKey);
            string path = Pick(Candidates(dirs, id), sKey, tKey, delegate { return TargetToken(spec); });
            if (path == null)
            {
                DiagLog.Info("resume: no map of an unfinished copy of this source and target (" + DiagLog.Clean(Path.Combine(dirs[0], MapName(id, "", false))) + ")");
                return null;
            }
            string status, problem;
            RescueSession s;
            try { s = Load(path, out status, out problem); }
            catch (Exception ex) { DiagLog.Warn("resume: the map could not be read: " + ex.Message); return null; }
            if (s == null)
            {
                DiagLog.Info("resume: " + (problem != null ? "map " + DiagLog.Clean(path) + " ignored: " + problem : "no map for this source and target (" + DiagLog.Clean(path) + ")"));
                return null;
            }
            if (status != "running" && status != "stopped") { DiagLog.Info("resume: the map has status " + status + ": nothing to continue"); return null; }
            if (s.SourceKey != sKey || s.TargetKey != tKey) { DiagLog.Warn("resume: the map belongs to another source or target"); return null; }
            ResumeCheck rc = new ResumeCheck();
            rc.Session = s; rc.MapPath = path;
            rc.Done = s.Map.Settled; rc.Left = s.Size - s.Map.Settled;
            s.SourceText = st; s.TargetText = tt;
            if (s.Grow != spec.Grow) return Refuse(rc, "options differ (grow " + s.Grow + " in the map)", L.T("rescue.why.options"));
            if (s.HeadMode == 0 || s.Token.Length != 64) return Refuse(rc, "the map has no first chunk or no marker", L.T("rescue.why.head"));
            byte[] head = File.Exists(s.HeadPath) ? File.ReadAllBytes(s.HeadPath) : null;
            if (head == null || head.Length != (int)Math.Min(Engine.ChunkSize, s.Size) || Sha(head, 0, head.Length) != s.headShaInFile)
                return Refuse(rc, "the saved first chunk is missing or damaged", L.T("rescue.why.head"));
            s.Head = head;
            rc.Ok = true;
            return rc;
        }

        /// <summary>T30: every map file of this id in these folders (rescue-&lt;id&gt;.map, rescue-&lt;id&gt;-*.map), folder order kept.</summary>
        internal static List<string> Candidates(List<string> dirs, string id)
        {
            List<string> res = new List<string>();
            string plain = "rescue-" + id + ".map", prefix = "rescue-" + id + "-";
            foreach (string dir in dirs)
            {
                try
                {
                    List<string> here = new List<string>();
                    foreach (string f in Directory.GetFiles(dir, "rescue-" + id + "*"))
                    {
                        string n = Path.GetFileName(f);
                        if (!n.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(n, plain, StringComparison.OrdinalIgnoreCase) || n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) here.Add(f);
                    }
                    here.Sort(StringComparer.OrdinalIgnoreCase);
                    res.AddRange(here);
                }
                catch (Exception ex) { DiagLog.Warn("resume: folder " + DiagLog.Clean(dir) + " could not be listed: " + ex.Message); }
            }
            return res;
        }

        /// <summary>
        /// T30: the map to continue among the candidates: only one of status running or stopped, of this source and target, counts
        /// (finished, damaged or unreadable ones never hide it, whichever folder they are in). Among several, the one whose token
        /// is in sector 0 of the target (targetToken: asked only then, may give null); else the first. Null when none counts.
        /// </summary>
        internal static string Pick(List<string> paths, string sKey, string tKey, Func<string> targetToken)
        {
            List<string> ok = new List<string>();
            List<string> tokens = new List<string>();
            foreach (string p in paths)
            {
                string status, problem;
                RescueSession s;
                try { s = Load(p, out status, out problem); }
                catch (Exception ex) { DiagLog.Warn("resume: map " + DiagLog.Clean(p) + " could not be read: " + ex.Message); continue; }
                if (s == null) { DiagLog.Info("resume: map " + DiagLog.Clean(p) + " ignored: " + (problem ?? "not readable")); continue; }
                if (status != "running" && status != "stopped") { DiagLog.Info("resume: map " + DiagLog.Clean(p) + " has status " + status + ": nothing to continue"); continue; }
                if (s.SourceKey != sKey || s.TargetKey != tKey) { DiagLog.Warn("resume: map " + DiagLog.Clean(p) + " belongs to another source or target"); continue; }
                ok.Add(p); tokens.Add(s.Token);
            }
            if (ok.Count == 0) return null;
            if (ok.Count == 1) return ok[0];
            string t = null;
            try { t = targetToken != null ? targetToken() : null; } catch (Exception) { t = null; }
            for (int i = 0; i < ok.Count; i++)
                if (t != null && tokens[i] == t) { DiagLog.Info("resume: " + ok.Count + " maps of this source and target; the one whose marker is in sector 0 of the target is used"); return ok[i]; }
            DiagLog.Warn("resume: " + ok.Count + " maps of this source and target, none with the marker found in sector 0 of the target; the first is checked");
            return ok[0];
        }

        /// <summary>T30: the token of the rescue marker in sector 0 of the job's target, read-only; null when none or unreadable.</summary>
        static string TargetToken(JobSpec spec)
        {
            try
            {
                byte[] b;
                if (Jobs.IsDisk(spec.Target))
                {
                    DiskInfo d = Jobs.FindDisk(spec.Target, spec.TargetId);
                    using (RawDevice dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number))
                    {
                        b = new byte[Math.Max(512, dev.SectorSize)];
                        dev.ReadAt(0, b, 0, b.Length);
                    }
                }
                else
                {
                    if (!File.Exists(spec.Target)) return null;
                    b = new byte[512];
                    using (FileStream f = new FileStream(spec.Target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        if (f.Read(b, 0, 512) != 512) return null;
                }
                return TokenIn(b);
            }
            catch (Exception) { return null; }
        }

        /// <summary>The target must still carry this copy's marker in sector 0 and the sampled blocks. Reads only. Returns what differs, or null.</summary>
        static string TargetCheck(JobSpec spec, RescueSession s, int sourceSector)
        {
            try
            {
                RawDevice dev;
                if (Jobs.IsDisk(spec.Target))
                {
                    DiskInfo d = Jobs.FindDisk(spec.Target, spec.TargetId);
                    dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number);
                    DiskInfo now = DiskEnumerator.Query(dev.Handle);
                    now.Number = d.Number;
                    if (!DiskIdentity.MatchesHandle(spec.TargetId, now, dev.Length)) { dev.Dispose(); return "the disk behind the handle is not the disk that was chosen"; }
                    string sp = DiskIdentity.SectorProblem(sourceSector, now.SectorSize);
                    if (sp != null) { dev.Dispose(); return "sector size: " + sp; }
                }
                else
                {
                    if (!File.Exists(spec.Target)) return "the target file does not exist";
                    dev = RawDevice.OpenRead(spec.Target);
                }
                using (dev)
                {
                    if (dev.IsDevice && dev.SectorSize != s.TargetSector) return "sector size differs from the earlier run";
                    if (dev.Length < s.Size) return "the target is smaller than the source";
                    byte[] want = TokenSector(s.Token, s.TargetSector);
                    byte[] got = new byte[want.Length];
                    dev.ReadAt(0, got, 0, got.Length);
                    for (int i = 0; i < want.Length; i++) if (got[i] != want[i]) return "sector 0 does not hold this copy's marker";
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
                    DiagLog.Info("resume check: the target holds this copy's marker and " + n + " sampled blocks");
                    return null;
                }
            }
            catch (Exception ex) { return "the target could not be read: " + ex.Message; }
        }

        /// <summary>
        /// The start of the source (its partition table area, the first 64 KiB) must still be what the earlier run read.
        /// Returns the reason when it is not, or when it cannot be read and the source has no serial number that names it.
        /// </summary>
        static string SourceCheck(DiskSource src, RescueSession s)
        {
            int n = (int)Math.Min(65536, s.Head.Length);
            byte[] now = new byte[n];
            bool prev = src.StopAtMedia;
            bool readable;
            src.StopAtMedia = true;
            try { src.ReadSpan(0, now, 0, n); readable = true; }       // free space reads as zeros, as it was kept
            catch (MediaErrorException) { readable = false; }
            finally { src.StopAtMedia = prev; }
            long compared = 0;
            if (readable)
            {
                List<long[]> parts = new List<long[]>();
                if (s.HeadMode == 1) parts.Add(new long[] { 0, n });
                else parts = s.Map.Ranges(RState.Copied, 0, n);
                foreach (long[] p in parts)
                    for (long i = p[0]; i < p[1]; i++)
                    {
                        compared++;
                        if (now[i] != s.Head[i]) return "the start of the source differs from what the earlier run read (offset " + i + ")";
                    }
            }
            if (compared > 0) { DiagLog.Info("resume check: " + compared + " bytes at the start of the source match what the earlier run read"); return null; }
            if (s.SourceKey.StartsWith("file|", StringComparison.Ordinal) || !s.SourceKey.StartsWith("disk||", StringComparison.Ordinal))
            {
                DiagLog.Info("resume check: the start of the source could not be compared; the source is identified by its serial number (or path)");
                return null;
            }
            return "the start of the source could not be compared and the source has no serial number";
        }

        /// <summary>
        /// For the window: is there an unfinished copy of this clone that can be continued? Null when there is none. Read-only;
        /// slow (disk list, target reads): not on the UI thread. The start of the source is compared only when the job runs.
        /// </summary>
        public static ResumeCheck ProbeClone(JobSpec spec)
        {
            try
            {
                if (spec == null || spec.Mode != JobMode.Clone) return null;
                JobSpec p = new JobSpec();
                p.Mode = spec.Mode; p.Source = spec.Source; p.Target = spec.Target; p.Grow = spec.Grow;
                p.SourceId = spec.SourceId; p.TargetId = spec.TargetId;
                int sourceDisk = -1;
                List<VolumeInfo> vols = null;
                if (Jobs.IsDisk(p.Source))
                {
                    DiskInfo d = Jobs.FindDisk(p.Source, p.SourceId);
                    if (p.SourceId == null) p.SourceId = DiskIdentity.Of(d);
                    sourceDisk = d.Number;
                    vols = d.Volumes;
                }
                if (Jobs.IsDisk(p.Target) && p.TargetId == null) p.TargetId = DiskIdentity.Of(Jobs.FindDisk(p.Target, null));
                TargetGate(p);
                ResumeCheck rc = Find(p, sourceDisk);
                if (rc == null || !rc.Ok) return rc;
                string bad = TargetCheck(p, rc.Session, 0);
                if (bad != null) return Refuse(rc, "target: " + bad, L.T("rescue.why.target"));
                string diff = SourceMarkers.Diff(rc.Session.Markers, MarkersBeforeOpen(p), SourceMarkers.Namer(vols));
                if (diff != null) { rc.SourceChanged = true; DiagLog.Info("resume offer: the source was written to since the copy was interrupted: " + diff); }
                return rc;
            }
            catch (Exception ex)
            {
                DiagLog.Warn("resume offer: not possible: " + ex.Message);
                ResumeCheck rc = new ResumeCheck();
                rc.Reason = ex.Message;
                return rc;
            }
        }
    }

    /// <summary>The rescue copy of a disk to a disk: switching from the ordinary clone, resuming, the end of the job.</summary>
    internal static class RescueRun
    {
        /// <summary>
        /// Called by Engine.Clone at the first media error of the source, at chunk offset <paramref name="off"/>: everything before
        /// was copied by the ordinary clone (free chunks skipped). head: the first chunk as read, or null when it is the failed one.
        /// The target has passed every check when it was opened; nothing is written here before the marker is.
        /// </summary>
        public static void FromClone(DiskSource src, DiskTarget dst, JobSpec spec, JobContext ctx, long off, MediaErrorException first, byte[] head, int reconnects)
        {
            long size = src.Length;
            int firstLen = (int)Math.Min(Engine.ChunkSize, size);
            int len = (int)Math.Min(Engine.ChunkSize, size - off);
            DiagLog.Warn("rescue mode: media error at offset " + off + " (error " + first.Code + ", " + first.ElapsedMs + " ms); the rest of the clone is a rescue copy, budget " +
                         spec.RescueBudget + " min of failed reads");
            ctx.Log(L.F("log.rescue.start", Fmt.Size(off)));
            if (spec.RescueBudget == 0) ctx.Log(L.T("log.rescue.budget0"));
            RescueSession rs = RescueSession.Create(spec, src, dst, ctx);
            RescueMap map = new RescueMap(size);
            if (off > 0)
            {
                // What the ordinary clone did: [0, off) written, except whole chunks of free space, which it skipped.
                map.Set(0, off, RState.Copied);
                long pos = 0;
                foreach (long[] u in src.UsedRuns(0, off))
                {
                    MarkFree(map, pos, u[0]);
                    pos = u[1];
                }
                MarkFree(map, pos, off);
            }
            // T23, rule B (T26: lock first): the volumes are locked and their snapshots removed now (they write to the failing disk),
            // the bitmaps read again from the live volumes; what the snapshot bitmaps called free but the live ones call used is read
            // after all. A volume that cannot be locked keeps its snapshot and its bitmap.
            rs.Snapshots = src.UsedSnapshots;
            if (src.LeaveSnapshots(ctx))
            {
                long requeued = Requeue(map, firstLen, src.UsedRuns);
                DiagLog.Info("rescue: the bitmaps were read again from the live volumes: " + requeued + " bytes skipped as free before are used now and go back to untried");
                if (requeued > 0) ctx.Log(L.F("log.vss.requeued", Fmt.Size(requeued)));
            }
            rs.Map = map;
            if (head != null) { rs.Head = head; rs.HeadMode = 1; }
            else { rs.Head = new byte[firstLen]; rs.HeadMode = 2; ctx.Log(L.T("log.rescue.notable")); }
            dst.EnterRescue(head, firstLen);
            RescueJob rj = NewJob(new DiskRescueSource(src), map, spec, ctx);
            rj.Failed1(off, len, first);
            if (off + len < size) rj.SkipAfter(off + len);
            Run(rs, rj, src, dst, spec, ctx, reconnects);
        }

        static void MarkFree(RescueMap map, long a, long b)
        {
            long c0 = (a + Engine.ChunkSize - 1) / Engine.ChunkSize * Engine.ChunkSize, c1 = b / Engine.ChunkSize * Engine.ChunkSize;
            if (c1 > c0) map.Set(c0, c1 - c0, RState.Free);
        }

        internal static RescueJob NewJob(IRescueSource src, RescueMap map, JobSpec spec, JobContext ctx)
        {
            RescueJob rj = new RescueJob(src, map, ctx, Math.Max(0, spec.RescueBudget) * 60000L);
#if VERIFYTEST
            rj.CancelAt = RescueTestHooks.Long("DDUP_TEST_CANCEL_AT", -1);
            rj.PersistInterval = (int)RescueTestHooks.Long("DDUP_TEST_PERSISTMS", RescueJob.PersistMs);
            long budgetMs = RescueTestHooks.Long("DDUP_TEST_BUDGET_MS", -1);
            if (budgetMs >= 0) rj = new RescueJob(src, map, ctx, budgetMs) { CancelAt = rj.CancelAt, PersistInterval = rj.PersistInterval };
#endif
            return rj;
        }

        /// <summary>
        /// --resume: continues an unfinished rescue copy. Every check (target: protection, identity, marker, samples; source:
        /// size, start, change markers) is done before the target is opened for writing; a refusal writes nothing.
        /// </summary>
        public static void Resume(JobSpec spec, DiskSource src, string markersNow, JobContext ctx)
        {
            ResumeCheck rc = src.RescueCapable ? RescueSession.Check(spec, src, markersNow ?? "") : null;
            if (rc == null) { DiagLog.Warn("resume: refused: no unfinished copy of this source to this target"); throw new IOException(L.T("err.rescue.nothing")); }
            if (!rc.Ok) throw new IOException(L.F("err.rescue.cannot", rc.Reason));
            if (rc.SourceChanged && !spec.ResumeChanged)
            {
                DiagLog.Warn("resume: refused: the source changed and --resume-changed was not given; nothing was written" +
                             (rc.Session.Snapshots ? " (the first run read volumes through snapshots, so a change is to be expected)" : ""));
                throw new IOException(L.T(rc.Session.Snapshots ? "err.rescue.changedsnap" : "err.rescue.changed"));
            }
            RescueSession rs = rc.Session;
            long size = src.Length;
            int firstLen = (int)Math.Min(Engine.ChunkSize, size);
            rs.Resumed = true;
            if (rc.SourceChanged)
            {
                rs.SourceChanged = true;
                ctx.Log(L.T("log.rescue.changedgo"));
                DiagLog.Warn("resume: continued at the user's request (--resume-changed) although the source changed; the copy may be inconsistent and the job ends with a warning");
            }
            else if (rs.SourceChanged) DiagLog.Warn("resume: an earlier run of this copy was already continued after the source changed; the job ends with a warning");
            ctx.Log(L.F("log.rescue.resume", Fmt.Size(rc.Done), Fmt.Size(rc.Left)));
            DiagLog.Info("resume: continuing the copy; " + rc.Done + " bytes already settled are neither read nor written again; map: " + rs.Map.Summary());
            // T26 (F2): what the source said when it was opened (a volume not locked, a non-NTFS volume) belongs to this job's summary.
            foreach (string w in src.OpenWarnings) ctx.Remember(w);
            src.ForgetReads();              // T29: the check read the start of the source; what this run copies is counted from here
            // T29: the volumes an earlier run read from a snapshot or unguarded are watched by their extent on the disk, whatever
            // this run does with them (lock, snapshot, no snapshots at all, another letter or language).
            foreach (VolExtent e in rs.EarlierSnap) src.Watch(e.Start, e.Length);
            foreach (VolExtent e in rs.EarlierLive) src.Watch(e.Start, e.Length);
#if VERIFYTEST
            src.ResetTestCounters();        // the check read the start of the source; the copy's own reads are counted from here
            // T26: DDUP_TEST_MARKER_SWAP=1: another program overwrites sector 0 of the target between the check and the open.
            if (Environment.GetEnvironmentVariable("DDUP_TEST_MARKER_SWAP") == "1" && !Jobs.IsDisk(spec.Target))
            {
                using (FileStream f = new FileStream(spec.Target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) f.Write(new byte[512], 0, 512);
                DiagLog.Info("test hook: sector 0 of the target overwritten after the resume check");
            }
#endif
            using (DiskTarget dst = Jobs.OpenTarget(spec, size, Jobs.IsDisk(spec.Source) ? src.SectorSize : 0, true, ctx))
            {
                // T26 (F8): the marker was checked on a separate read handle; before anything is written, it is read again
                // through the handle that writes (for a disk also its identity and the protection rules).
                string again = dst.RecheckAfterReturn(rs.MarkerSector);
                if (again != null)
                {
                    DiagLog.Warn("resume: refused after the target was opened for writing: " + again + "; nothing was written");
                    throw new IOException(L.F("err.rescue.cannot", L.T("rescue.why.target")));
                }
                if (spec.VerifyWrite) { dst.EnableVerify(); ctx.Log(L.T("log.rescue.verifyresume")); }
                dst.BeginResume();
                if (rs.HeadMode == 2) dst.PlainCopy();
                else dst.SetHead(rs.Head, firstLen);
                rs.Target = dst; rs.Source = src; rs.Ctx = ctx;
                rs.PrimeConfirmed();
                Revalidate(rs.Map, src, firstLen);
                RescueJob rj = NewJob(new DiskRescueSource(src), rs.Map, spec, ctx);
                ctx.Report(rs.Map.Settled, size);
                Run(rs, rj, src, dst, spec, ctx, 0);
            }
        }

        /// <summary>
        /// Free space (skipped as free) from <paramref name="from"/> on that the given bitmaps call used is set back to untried. One
        /// pass over the ordered free ranges, each looked up once (usedRuns: the used parts of [a, b), ascending); the map is
        /// changed in ascending order, which is cheap. Returns the bytes set back.
        /// </summary>
        internal static long Requeue(RescueMap map, long from, Func<long, long, List<long[]>> usedRuns)
        {
            long n = 0;
            foreach (long[] f in map.Ranges(RState.Free, from, map.Size))
                foreach (long[] u in usedRuns(f[0], f[1]))
                {
                    map.Set(u[0], u[1] - u[0], RState.Untried);
                    n += u[1] - u[0];
                }
            return n;
        }

        /// <summary>A resumed copy: free space of the earlier run that may hold data now (this run's bitmaps) is copied after all.</summary>
        static void Revalidate(RescueMap map, DiskSource src, int firstLen)
        {
            long n = Requeue(map, firstLen, src.UsedRuns);
            DiagLog.Info("resume: free space re-checked against this run's allocation bitmaps: " + n + " bytes classed free before may hold data now and are copied");
        }

        /// <summary>
        /// The passes, the zeros, the first chunk and the end, with the wait for a target that drops out: it must come back as the
        /// same disk with this copy's marker (identity, protection, marker checked before anything more is written); then the map
        /// goes back to the last confirmed state and the passes go on from there. Any stop ends in Stopped (map kept or deleted).
        /// </summary>
        static void Run(RescueSession rs, RescueJob rj, DiskSource src, DiskTarget dst, JobSpec spec, JobContext ctx, int reconnects)
        {
            long size = src.Length;
            int firstLen = (int)Math.Min(Engine.ChunkSize, size);
            byte[] buf = new byte[Engine.ChunkSize];
            rs.Target = dst; rs.Source = src; rs.Ctx = ctx;
            rj.Persist = delegate { rs.Checkpoint("running"); };
            RescueSink sink = delegate(long o, byte[] b, int bo, int n)
            {
                if (o < firstLen)
                {
                    // Only a first chunk put together piece by piece takes pieces; anything else would be marked copied unwritten.
                    if (rs.HeadMode != 2) throw new InvalidOperationException("rescue copy: a piece at offset " + o + " of the first chunk arrived in head mode " + rs.HeadMode);
                    int h = (int)Math.Min(n, firstLen - o);
                    Buffer.BlockCopy(b, bo, rs.Head, (int)o, h);
                    o += h; bo += h; n -= h;
                    if (n == 0) return;
                }
                dst.WriteRange(o, b, bo, n);
            };
            try
            {
                bool marker = false;
                while (true)
                {
                    try
                    {
                        if (!marker)
                        {
                            // Sector 0 names this copy before any rescue write; confirmed with everything written before it.
                            dst.WriteToken(rs.MarkerSector);
                            rs.Checkpoint("running");
                            marker = true;
                            DiagLog.Info("target: sector 0 marks this copy as in progress (marker written" + (rs.Unconfirmed ? ", not confirmed" : " and flushed") + ")");
                        }
                        rj.Pass1(sink, buf);
                        rj.Pass2(sink);
                        rj.Pass3(sink);
                        rj.End();
                        ZeroFill(rs, dst, firstLen, ctx);
                        if (rs.HeadMode == 2) dst.SetHead(rs.Head, firstLen);
                        rs.Checkpoint("running");
                        break;
                    }
                    catch (DiskIOException ex)
                    {
                        if (!ex.Target || !ex.Gone || !dst.CanReconnect) throw;
                        if (!rs.CanRollBack) { DiagLog.Error("rescue: the target dropped out and there is no confirmed state to go back to"); throw ex.With(L.T("err.rescue.noconfirmgone")); }
                        if (reconnects >= DiskTarget.MaxReconnects) throw ex.With(L.F("err.gone.limit", reconnects));
                        reconnects++;
                        dst.WaitForReturn(ex, reconnects, ctx);
                        string why = dst.RecheckAfterReturn(rs.MarkerSector);
                        if (why != null)
                        {
                            DiagLog.Error("rescue: the target came back but nothing more is written to it: " + why);
                            throw new RescueStopException(L.T("err.rescue.notsame"), ex);
                        }
                        rs.RollBack();
                        marker = true;
                        ctx.Log(L.T("log.rescue.back"));
                        DiagLog.Warn("rescue: the target is back with this copy's marker; map rolled back to the last confirmed state (" + rs.Map.Summary() + "); the passes go on from there");
                    }
                }
                dst.Finish(ctx);
                if (ctx.Phase == 0) ctx.Report(size, size);
                Finish(rj, rs, src, dst, ctx, reconnects);
            }
            catch (Exception ex)
            {
                Stopped(rs, src, dst, ex, ctx, spec);
                throw;
            }
#if VERIFYTEST
            finally { DiagLog.Info("test hook: source reads: " + src.TestCounters); }
#endif
        }

        /// <summary>What could not be read becomes explicit zeros on the target, so nothing of its earlier contents shows through.</summary>
        static void ZeroFill(RescueSession rs, DiskTarget dst, int firstLen, JobContext ctx)
        {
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
        }

        /// <summary>
        /// A rescue copy that did not finish. Cancelled, the source gone, or the target gone and not back (or back but not the
        /// same): the map of what the target has confirmed stays, and the log says how to resume. Anything else (a verification
        /// or write error, an unknown read error, the target lost while the partition table was written at the end): the target's
        /// state is not known, so the map is deleted and the next run starts over.
        /// </summary>
        static void Stopped(RescueSession rs, DiskSource src, DiskTarget dst, Exception ex, JobContext ctx, JobSpec spec)
        {
            try
            {
                bool cancelled = ex is OperationCanceledException;
                DiskIOException io = ex as DiskIOException;
                bool targetGone = io != null && io.Target && io.Gone;
                bool sourceGone = io != null && !io.Target && io.Gone;
                bool notSame = ex is RescueStopException;
                if (dst.Completing)
                {
                    rs.Discard("stopped while the partition table was being written (" + ex.Message + ")");
                    ctx.Log(L.T("log.rescue.lostfinal"));
                    return;
                }
                if (rs.Unconfirmed || rs.MapPath == null) { ctx.Log(L.T("log.rescue.notsaved")); return; }
                if (!cancelled && !targetGone && !sourceGone && !notSame)
                {
                    rs.Discard(ex.GetType().Name + ": " + ex.Message);
                    ctx.Log(L.T("log.rescue.discarded"));
                    return;
                }
                rs.NoteMixed();             // T26: the map keeps the mixed volumes; ReleaseSnapshots forgets them
                rs.NoteReads();             // T29: and the volumes read from a snapshot or unguarded, for the runs after this one
                src.ReleaseSnapshots();    // before the change markers of the stopped state are taken
                bool saved;
                if (targetGone || notSame) saved = rs.WriteLastGood("stopped");
                else
                {
                    try { saved = rs.Checkpoint("stopped"); }
                    catch (Exception e2)
                    {
                        DiagLog.Warn("rescue: the target did not confirm the state at the stop (" + e2.Message + "); the last confirmed state is kept");
                        saved = false;
                    }
                    if (!saved) saved = rs.WriteLastGood("stopped");
                }
                DiagLog.Info("rescue: stopped (" + (cancelled ? "cancelled" : targetGone ? "target gone" : sourceGone ? "source gone" : "target not confirmed") + "); map " + (saved ? "kept for --resume" : "not saved"));
                // T26: the command line names --resume; the window offers to continue by itself.
                ctx.Log(L.T(!saved ? "log.rescue.notsaved" : spec != null && spec.FromCli ? "log.rescue.saved" : "log.rescue.saved.window"));
            }
            catch (Exception e3) { DiagLog.Warn("rescue: stop handling failed: " + e3.Message); }
        }

        /// <summary>End of a rescue copy that finished: result, warnings (losses, inconsistency), the list of lost areas, the map kept or deleted.</summary>
        static void Finish(RescueJob rj, RescueSession rs, DiskSource src, DiskTarget dst, JobContext ctx, int reconnects)
        {
            RescueResult r = rj.Result();
            if (rs.SourceChanged) r.AddInconsistent("the source changed between runs");
            DiagLog.Info("rescue result: unreadable " + r.Lost + " bytes (bad " + r.BadBytes + ", not read because of the time limit " + r.BudgetBytes + ") in " +
                         r.Areas + " areas, largest " + r.Largest + " bytes; failed-read time " + rj.SpentMs + " ms; target reconnects " + reconnects);
            ctx.Log(L.F("log.clonesummary", Fmt.Size(r.CopiedBytes), Fmt.Size(r.FreeBytes)));
            src.ReportFallbacks(ctx);
            // T23, rule C: a volume read partly from its snapshot and partly directly may be inconsistent. T26: also when that
            // happened in an earlier run of this copy (the map keeps it).
            rs.NoteMixed();
            foreach (string v in rs.Mixed)
            {
                ctx.Warn(L.F("warn.vss.mixed", v == RescueSession.MixedUnknown ? L.T("vol.some") : v));
                DiagLog.Warn("result: " + (v == RescueSession.MixedUnknown ? "a volume (not recorded by the earlier run)" : "volume " + v) +
                             " was read partly from its snapshot and partly directly from the disk; the copy of this volume may be inconsistent");
            }
            if (rs.Mixed.Count > 0) r.AddInconsistent("a volume was read partly from a snapshot and partly directly");
            // T29: a volume an earlier run read from a snapshot or unguarded, and of which this run read anything (by any means):
            // its copy comes from two moments in time that the change markers cannot connect.
            if (AcrossRuns(rs, src.ReadFrom, ctx) > 0)
                r.AddInconsistent("a volume was copied partly in an earlier run (from a snapshot or unguarded) and partly in this run");
            // T26, rule F: a volume read live with neither a lock nor a snapshot.
            string unguarded = src.UnguardedWhy(true);
            if (unguarded != null)
            {
                r.AddInconsistent(unguarded);
                DiagLog.Warn("result: " + unguarded + "; the copy may be inconsistent");
            }
            if (r.HasLoss)
            {
                if (rs.SaveFinal()) r.MapPath = rs.MapPath;
                ctx.Warn(L.F("warn.rescue.lost", Fmt.Size(r.Lost), r.Lost, r.Areas, Fmt.Size(r.Largest)));
                foreach (string line in ReportLines(r, src.Where)) ctx.Log(line);
                int n = 0;
                foreach (long[] l in r.Losses) { if (n++ >= 200) break; DiagLog.Warn("unreadable area: offset " + l[0] + ", " + l[1] + " bytes" + (src.Where(l[0]).Length > 0 ? " (volume " + src.Where(l[0]) + ")" : "")); }
            }
            else
            {
                rs.Delete();
                ctx.Log(L.T("log.rescue.allread"));
            }
            if (reconnects > 0)
            {
                // As after an ordinary clone: without verification, what the drive lost when it dropped out is not known for sure.
                if (dst.Verified) ctx.Log(L.F("log.gone.verified", reconnects));
                else ctx.Warn(L.F("log.gone.noverify", reconnects));
            }
            if (rs.SourceChanged)
            {
                ctx.Warn(L.T("warn.rescue.inconsistent"));
                DiagLog.Warn("result: the source changed between runs; the copy may be inconsistent");
            }
            ctx.Rescue = r;
        }

        /// <summary>
        /// T29: one warning per volume that an earlier run of this copy read from a snapshot or unguarded and of which this run
        /// read at least one byte: readNow(start, length) gives the bytes of that extent of the disk this run read (watched since
        /// the resume began; DiskSource.ReadFrom). Volumes are matched by extent, never by name (letters and languages change).
        /// A volume already warned as mixed (same name from the same map) is not warned twice. Returns the number warned.
        /// T30: also, whether this run reads them or not: every volume an earlier run read unguarded (such a copy may be
        /// inconsistent in itself, rule F, and the run that read it never finished), and every volume read from a snapshot by one
        /// run and read (or settled as free) by a later one (EarlierAcross: two moments in time already).
        /// </summary>
        internal static int AcrossRuns(RescueSession rs, Func<long, long, long> readNow, JobContext ctx)
        {
            int n = 0;
            List<VolExtent> earlier = new List<VolExtent>(rs.EarlierSnap);
            foreach (VolExtent v in rs.EarlierLive) VolExtent.AddTo(earlier, v);
            foreach (VolExtent v in rs.EarlierAcross) VolExtent.AddTo(earlier, v);
            foreach (VolExtent v in earlier)
            {
                bool snap = Has(rs.EarlierSnap, v), live = Has(rs.EarlierLive, v), across = Has(rs.EarlierAcross, v);
                bool now = readNow(v.Start, v.Length) > 0;
                if (!now && !live && !across) continue;
                if (v.Name.Length > 0 && rs.Mixed.Contains(v.Name)) continue;
                string name = v.Name.Length > 0 ? v.Name : L.F("vol.at", Fmt.Size(v.Start));
                string key, why;
                if (snap && now) { key = "warn.vss.across.snap"; why = "from a snapshot in an earlier run, partly in this run"; }
                else if (across) { key = "warn.vss.across.later"; why = "from a snapshot in an earlier run, partly in a later run"; }
                else if (now) { key = "warn.vss.across.live"; why = "live with neither a lock nor a snapshot in an earlier run, partly in this run"; }
                else { key = "warn.vss.earlier.live"; why = "live with neither a lock nor a snapshot in an earlier run"; }
                ctx.Warn(L.F(key, name));
                DiagLog.Warn("result: the volume at disk offset " + v.Start.ToString(CultureInfo.InvariantCulture) + " (" + v.Length.ToString(CultureInfo.InvariantCulture) +
                             " bytes) was copied " + why + "; the copy of this volume may be inconsistent");
                n++;
            }
            return n;
        }

        static bool Has(List<VolExtent> list, VolExtent e)
        {
            foreach (VolExtent x in list) if (x.Start == e.Start && x.Length == e.Length) return true;
            return false;
        }

        /// <summary>The lines after the loss warning: the time-limit part, up to 20 areas with their volumes, the map file.</summary>
        public static List<string> ReportLines(RescueResult r, Func<long, string> where) { return ReportLines(r, where, false); }

        /// <summary>As above; image (T24): the lost areas are zeros in an image, and there is no map file.</summary>
        public static List<string> ReportLines(RescueResult r, Func<long, string> where, bool image)
        {
            List<string> lines = new List<string>();
            if (r.BudgetBytes > 0) lines.Add(L.F("log.rescue.budget", Fmt.Size(r.BudgetBytes)));
            lines.Add(L.T(image ? "log.rescue.list.image" : "log.rescue.list"));
            for (int i = 0; i < r.Losses.Count && i < 20; i++)
            {
                long[] l = r.Losses[i];
                string w = where != null ? where(l[0]) : "";
                lines.Add(w.Length > 0 ? L.F("log.rescue.itemvol", l[0], Fmt.Size(l[1]), l[1], w) : L.F("log.rescue.item", l[0], Fmt.Size(l[1]), l[1]));
            }
            if (r.Losses.Count > 20) lines.Add(L.F(image ? "log.rescue.more.image" : "log.rescue.more", r.Losses.Count - 20));
            if (r.MapPath != null) lines.Add(L.F("log.rescue.map", r.MapPath));
            return lines;
        }
    }

    /// <summary>
    /// T24: the rest of a backup (disk to image) from its first media error on. An image is written in chunk order, but passes 2
    /// and 3 come back to earlier places, so:
    ///  - The chunks before the failed one are in the image already (read once, as by an ordinary backup). They are never read again.
    ///  - With room for it, the rest of the disk goes through a sparse temporary file next to the image (&lt;image&gt;.partial.rescue.tmp):
    ///    pass 1 writes what it reads there (all-zero 64 KiB blocks and free space stay holes), passes 2 and 3 fill in what they
    ///    recover, lost areas stay holes (zeros). Then the image is written on from that file, chunk after chunk, and the file is
    ///    deleted. Each area is read from the disk once; only failed areas are read again (by passes 2 and 3). Room needed: the
    ///    used data of the rest of the disk (allocation bitmaps where known, everything else in full), plus the rest of the image.
    ///  - Without that room (or when the file cannot be made): one pass in order straight into the image. A failed chunk is
    ///    trimmed and scraped at once (passes 2 and 3 on that chunk alone) while time for failed reads is left; after that a
    ///    failure skips ahead as pass 1 does. Lost areas are zeros in the image. The user is warned.
    /// Snapshots (T23, T26): when rescue mode starts each volume is locked and only then its snapshot removed (DiskSource.LeaveSnapshots),
    /// as a clone does; a volume that cannot be locked keeps its snapshot. The lock keeps the re-read live bitmap true while the
    /// rest of the volume is read directly. What the image holds
    /// from before the error stays as read from the snapshot (it cannot be read again); a volume read both ways is rule C (warning,
    /// may be inconsistent, exit code 3). A snapshot that Windows deleted stops the job (SnapshotLostException) as before.
    /// The image format is not changed: its metadata record comes first, before the losses are known.
    /// </summary>
    internal sealed class BackupRescue
    {
        /// <summary>Kept free on the drive of the image beyond the estimate (file system, index, a misjudged estimate).</summary>
        public const long Margin = 64L << 20;

        readonly DiskSource src;
        readonly JobSpec spec;
        readonly JobContext ctx;
        readonly Engine.ChunkWriter cw;
        readonly FileStream image;
        readonly string sidePath;
        RescueJob rj;
        FileStream side;
        long sideBase;
        // direct mode: the chunk being put together
        byte[] cur;
        long curBase;
        int curLen;

        public BackupRescue(DiskSource src, JobSpec spec, JobContext ctx, Engine.ChunkWriter cw, FileStream image, string sidePath)
        {
            this.src = src; this.spec = spec; this.ctx = ctx; this.cw = cw; this.image = image; this.sidePath = sidePath;
        }

        /// <summary>True when the side file was used (test and log).</summary>
        public bool UsedSide { get; private set; }

        /// <summary>Writes the chunks [firstIdx, end) of the image; the chunk firstIdx failed with <paramref name="first"/>.</summary>
        public void Run(long firstIdx, MediaErrorException first)
        {
            long size = src.Length, total = (size + Engine.ChunkSize - 1) / Engine.ChunkSize;
            long off = firstIdx * Engine.ChunkSize;
            int len = (int)Math.Min(Engine.ChunkSize, size - off);
            DiagLog.Warn("rescue mode (backup): media error at offset " + off + " (error " + first.Code + ", " + first.ElapsedMs + " ms); the rest of the backup is a rescue copy, budget " +
                         spec.RescueBudget + " min of failed reads; the image holds the " + firstIdx + " chunks before it");
            ctx.Log(L.F("log.rescue.start", Fmt.Size(off)));
            if (spec.RescueBudget == 0) ctx.Log(L.T("log.rescue.budget0"));
            RescueMap map = new RescueMap(size);
            if (off > 0) map.Set(0, off, RState.Copied);        // in the image already; nothing there is read again
            // T23, rule B (T26: lock first): the volumes are locked, their snapshots removed (they write to the failing disk), their
            // bitmaps read again from the live volumes; a volume that cannot be locked keeps its snapshot. Nothing is re-queued:
            // the image before the error holds the snapshot's view and cannot change.
            if (src.LeaveSnapshots(ctx))
                DiagLog.Info("rescue (backup): the snapshots were removed; the image before offset " + off + " stays as read from them, the rest is read directly with the live bitmaps");
            rj = RescueRun.NewJob(new DiskRescueSource(src), map, spec, ctx);
            rj.Failed1(off, len, first);
            if (OpenSide(off, size))
            {
                UsedSide = true;
                if (off + len < size) rj.SkipAfter(off + len);
                RescueSink sink = SideWrite;
                rj.Pass1(sink, new byte[Engine.ChunkSize]);
                rj.Pass2(sink);
                rj.Pass3(sink);
                rj.End();
                ctx.RescueStep = 4;
                ctx.Log(L.T("log.rescue.toimage"));
                DiagLog.Info("rescue (backup): writing the image from the temporary file, chunks " + firstIdx + " to " + (total - 1));
                FromSide(firstIdx, total);
                DiagLog.Info("rescue (backup): image written from the temporary file");
            }
            else
            {
                if (!rj.BudgetLeft && off + len < size) rj.SkipAfter(off + len);
                Direct(firstIdx, total);
                rj.End();
            }
            Close();
            if (ctx.Phase == 0) ctx.Report(size, size);
        }

        /// <summary>The free bytes for the temporary file on the drive of the image, or -1 when Windows does not say.</summary>
        static long FreeBytes(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                long toCaller, total, totalFree;
                if (!Native.GetDiskFreeSpaceExW(dir, out toCaller, out total, out totalFree)) return -1;
                return toCaller;
            }
            catch (Exception) { return -1; }
        }

        /// <summary>
        /// Creates the sparse temporary file for [off, size) if the drive has room for it and for the rest of the image. Without
        /// sparse files (exFAT) the file takes its full length. False, with a warning: the backup goes on without it.
        /// </summary>
        bool OpenSide(long off, long size)
        {
            long used = 0;
            foreach (long[] u in src.UsedRuns(off, size)) used += u[1] - u[0];
            // The rest of the image: the data at the rate the image has taken so far (compression), never more than raw.
            double rate = 1.0;
            long written = 0;
            try { written = image.Position; } catch (Exception) { }
            if (cw.DataBytes >= (16L << 20)) rate = Math.Min(1.0, (double)written / cw.DataBytes * 1.25);
            long rest = (long)(used * rate);
            long free = FreeBytes(sidePath);
#if VERIFYTEST
            long testFree = RescueTestHooks.Long("DDUP_TEST_SIDE_FREE", -2);
            if (testFree >= -1) { free = testFree; DiagLog.Info("test hook: free space on the drive of the image taken as " + free); }
#endif
            long need = used + rest + Margin;
            DiagLog.Info("rescue (backup): temporary file needs up to " + used + " bytes (used data from offset " + off + "), the rest of the image about " + rest +
                         " bytes, margin " + Margin + "; free on the drive of the image " + free);
            if (free < need)
            {
                DiagLog.Warn("rescue (backup): no temporary file (" + (free < 0 ? "free space unknown" : "not enough room") + "); one pass in order straight into the image");
                ctx.Warn(L.F("warn.rescue.noside", Fmt.Size(need), free < 0 ? "?" : Fmt.Size(free)));
                return false;
            }
            try
            {
                side = new FileStream(sidePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                bool sparse = Native.Ioctl(side.SafeFileHandle, Native.FSCTL_SET_SPARSE);
#if VERIFYTEST
                if (Environment.GetEnvironmentVariable("DDUP_TEST_SIDE_NOSPARSE") == "1") sparse = false;
#endif
                if (!sparse)
                {
                    // Without sparse files every byte of the file is taken.
                    long fullNeed = (size - off) + rest + Margin;
                    DiagLog.Warn("rescue (backup): the drive of the image has no sparse files; the temporary file takes " + (size - off) + " bytes");
                    if (free < fullNeed)
                    {
                        Close();
                        DiagLog.Warn("rescue (backup): no temporary file (not enough room without sparse files); one pass in order straight into the image");
                        ctx.Warn(L.F("warn.rescue.noside", Fmt.Size(fullNeed), Fmt.Size(free)));
                        return false;
                    }
                }
                side.SetLength(size - off);
                sideBase = off;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException) && !(ex is NotSupportedException)) throw;
                Close();
                DiagLog.Warn("rescue (backup): the temporary file could not be created (" + ex.GetType().Name + ": " + ex.Message + "); one pass in order straight into the image");
                ctx.Warn(L.F("warn.rescue.noside.create", ex.Message.Trim()));
                return false;
            }
            DiagLog.Info("rescue (backup): temporary file created: " + sidePath + ", " + (size - off) + " bytes from disk offset " + off);
            ctx.Log(L.F("log.rescue.side", Fmt.Size(used)));
            return true;
        }

        /// <summary>The sink of the passes with the temporary file: data blocks are written, all-zero 64 KiB blocks stay holes.</summary>
        void SideWrite(long o, byte[] b, int bo, int n)
        {
            if (o < sideBase) throw new InvalidOperationException("rescue backup: a piece at offset " + o + " lies before the temporary file (" + sideBase + ")");
            int i = 0;
            while (i < n)
            {
                int m = (int)Math.Min(n - i, RescueJob.Piece - (o + i) % RescueJob.Piece);
                if (Engine.IsZero(b, bo + i, m)) { i += m; continue; }
                int j = i + m;
                while (j < n)
                {
                    int m2 = (int)Math.Min(n - j, RescueJob.Piece - (o + j) % RescueJob.Piece);
                    if (Engine.IsZero(b, bo + j, m2)) break;
                    j += m2;
                }
                side.Seek(o + i - sideBase, SeekOrigin.Begin);
                side.Write(b, bo + i, j - i);
                i = j;
            }
        }

        bool AllFree(long c0, int len)
        {
            long free = 0;
            foreach (long[] f in rj.Map.Ranges(RState.Free, c0, c0 + len)) free += f[1] - f[0];
            return free == len;
        }

        /// <summary>The image from chunk firstIdx on, read back from the temporary file (holes read as zeros).</summary>
        void FromSide(long firstIdx, long total)
        {
            long size = src.Length, idx = firstIdx;
            side.Flush();
            while (idx < total)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                int n = 0;
                while (n < cw.Capacity && idx < total)
                {
                    long c0 = idx * Engine.ChunkSize;
                    int len = (int)Math.Min(Engine.ChunkSize, size - c0);
                    int kind = 2;
                    if (!AllFree(c0, len))
                    {
                        byte[] buf = cw.Buffer(n);
                        side.Seek(c0 - sideBase, SeekOrigin.Begin);
                        int got = 0;
                        while (got < len)
                        {
                            int k = side.Read(buf, got, len - got);
                            if (k <= 0) break;
                            got += k;
                        }
                        if (got < len) Array.Clear(buf, got, len - got);
                        kind = 0;
                    }
                    cw.Set(n, idx, len, kind);
                    n++; idx++;
                }
                cw.Put(n);
            }
        }

        /// <summary>Direct mode: the chunk being put together receives what the passes read.</summary>
        void DirectWrite(long o, byte[] b, int bo, int n)
        {
            if (o < curBase || o + n > curBase + curLen) throw new InvalidOperationException("rescue backup: a piece at offset " + o + " lies outside the chunk at " + curBase);
            Buffer.BlockCopy(b, bo, cur, (int)(o - curBase), n);
        }

        /// <summary>No temporary file: chunk after chunk in order, each one finished (read, trimmed, scraped) before it goes to the image.</summary>
        void Direct(long firstIdx, long total)
        {
            long size = src.Length, idx = firstIdx;
            byte[] rbuf = new byte[Engine.ChunkSize];
            RescueSink sink = DirectWrite;
            DiagLog.Info("rescue (backup): no temporary file; each failed chunk is read again at once while time for failed reads is left, then written to the image");
            while (idx < total)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                int n = 0;
                while (n < cw.Capacity && idx < total)
                {
                    long c0 = idx * Engine.ChunkSize;
                    int len = (int)Math.Min(Engine.ChunkSize, size - c0);
                    cur = cw.Buffer(n); curBase = c0; curLen = len;
                    Array.Clear(cur, 0, len);
                    rj.Pass1Range(sink, rbuf, c0, c0 + len);
                    rj.Pass2(sink, c0, c0 + len, true);
                    rj.Pass3(sink, c0, c0 + len, true);
                    cw.Set(n, idx, len, AllFree(c0, len) ? 2 : 0);
                    n++; idx++;
                }
                cw.Put(n);
            }
            cur = null;
        }

        /// <summary>After the image took its final name: the result, the warnings, the lost areas (the same as a clone's).</summary>
        public void Report()
        {
            if (rj == null) return;
            RescueResult r = rj.Result();
            DiagLog.Info("rescue result (backup): unreadable " + r.Lost + " bytes (bad " + r.BadBytes + ", not read because of the time limit " + r.BudgetBytes + ") in " +
                         r.Areas + " areas, largest " + r.Largest + " bytes; failed-read time " + rj.SpentMs + " ms; temporary file " + (UsedSide ? "used" : "not used"));
            // T23, rule C: a volume read partly from its snapshot and partly directly may be inconsistent.
            List<string> mixed = src.MixedVolumes();
            foreach (string v in mixed)
            {
                ctx.Warn(L.F("warn.vss.mixed", v));
                DiagLog.Warn("result: volume " + v + " was read partly from its snapshot and partly directly from the disk; the image of this volume may be inconsistent");
            }
            if (mixed.Count > 0) r.AddInconsistent("a volume was read partly from a snapshot and partly directly");
            // T26, rule F: a volume read live with neither a lock nor a snapshot.
            string unguarded = src.UnguardedWhy(true);
            if (unguarded != null)
            {
                r.AddInconsistent(unguarded);
                DiagLog.Warn("result: " + unguarded + "; the image may be inconsistent");
            }
            if (r.HasLoss)
            {
                ctx.Warn(L.F("warn.rescue.lost.image", Fmt.Size(r.Lost), r.Lost, r.Areas, Fmt.Size(r.Largest)));
                foreach (string line in RescueRun.ReportLines(r, src.Where, true)) ctx.Log(line);
                int k = 0;
                foreach (long[] l in r.Losses) { if (k++ >= 200) break; DiagLog.Warn("unreadable area: offset " + l[0] + ", " + l[1] + " bytes" + (src.Where(l[0]).Length > 0 ? " (volume " + src.Where(l[0]) + ")" : "")); }
            }
            else ctx.Log(L.T("log.rescue.allread"));
            ctx.Rescue = r;
        }

        /// <summary>Closes and deletes the temporary file. Never throws; safe to call again.</summary>
        public void Close()
        {
            FileStream f = side;
            side = null;
            if (f != null) { try { f.Dispose(); } catch (Exception) { } }
            try { if (File.Exists(sidePath)) File.Delete(sidePath); } catch (Exception) { }
        }
    }

#if VERIFYTEST
    /// <summary>Test builds only (build\test-engine.ps1): simple switches read from the environment.</summary>
    internal static class RescueTestHooks
    {
        public static long Long(string name, long def)
        {
            long v;
            string s = Environment.GetEnvironmentVariable(name);
            return s != null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        /// <summary>DDUP_TEST_TARGET_PROTECTED=1: a file target pretends to be a disk the protection rules refuse.</summary>
        public static string TargetRefusal()
        {
            return Environment.GetEnvironmentVariable("DDUP_TEST_TARGET_PROTECTED") == "1" ? L.T("err.systemtarget") : null;
        }

        /// <summary>DDUP_TEST_TARGET_SERIAL: a file target pretends to be a disk with this serial number (another one: another disk).</summary>
        public static string TargetSerial()
        {
            string s = Environment.GetEnvironmentVariable("DDUP_TEST_TARGET_SERIAL");
            return string.IsNullOrEmpty(s) ? null : s;
        }
    }

    /// <summary>
    /// Test builds only: simulated faults of a file source standing in for a failing disk.
    ///   DDUP_TEST_BAD = offset:length[:ms][,...]   reads overlapping a range fail with error 23 (CRC; DDUP_TEST_BAD_CODE for
    ///                                               another); ms is the reported duration of the failed read (nothing sleeps)
    ///   DDUP_TEST_LOST = offset                     from the first read reaching it every read fails with 1167 (device gone)
    ///   DDUP_TEST_FRAGMENTS = cluster:used:free     the file is one volume whose clusters alternate used / free (a bitmap)
    /// </summary>
    internal sealed class RescueTestFaults
    {
        readonly List<long[]> bad = new List<long[]>();     // { offset, length, ms, failed once }
        bool once;                                          // T23: DDUP_TEST_BAD_ONCE=1: a range fails the first read touching it only
        long lostAt = -1;
        int code = 23;
        bool lost;
        long lowest = long.MaxValue, readBytes;
        int reads;

        public static RescueTestFaults FromEnvironment()
        {
            string b = Environment.GetEnvironmentVariable("DDUP_TEST_BAD"), l = Environment.GetEnvironmentVariable("DDUP_TEST_LOST");
            RescueTestFaults f = new RescueTestFaults();
            if (!string.IsNullOrEmpty(b) && b != "none")
                foreach (string part in b.Split(','))
                {
                    string[] p = part.Split(':');
                    long[] r = new long[4];
                    for (int i = 0; i < p.Length && i < 3; i++) r[i] = long.Parse(p[i], CultureInfo.InvariantCulture);
                    f.bad.Add(r);
                }
            if (!string.IsNullOrEmpty(l)) f.lostAt = long.Parse(l, CultureInfo.InvariantCulture);
            f.code = (int)RescueTestHooks.Long("DDUP_TEST_BAD_CODE", 23);
            f.once = Environment.GetEnvironmentVariable("DDUP_TEST_BAD_ONCE") == "1";
            return f;
        }

        public static void AddFragments(DiskSource s)
        {
            string fr = Environment.GetEnvironmentVariable("DDUP_TEST_FRAGMENTS");
            if (string.IsNullOrEmpty(fr)) return;
            string[] p = fr.Split(':');
            s.TestBitmap(long.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture), int.Parse(p[2], CultureInfo.InvariantCulture));
        }

        public bool Fail(long off, int n, out int err, out int ms)
        {
            reads++; readBytes += n;
            if (off < lowest) lowest = off;
            err = 0; ms = 0;
            if (lost || (lostAt >= 0 && off + n > lostAt)) { lost = true; err = 1167; return true; }
            foreach (long[] r in bad)
                if (off < r[0] + r[1] && off + n > r[0])
                {
                    if (once && r[3] != 0) continue;
                    r[3] = 1;
                    err = code; ms = (int)r[2];
                    return true;
                }
            return false;
        }

        public void ResetCounters() { reads = 0; readBytes = 0; lowest = long.MaxValue; }

        public string Counters() { return reads + " reads, " + readBytes + " bytes, lowest offset " + (lowest == long.MaxValue ? -1 : lowest); }
    }

    /// <summary>
    /// Test builds only: a file target whose write cache is lost.
    ///   DDUP_TEST_TLOST = offset   from the first write reaching it, writes are acknowledged but not stored; the next flush, or the
    ///                              write after 4 MiB more, fails with 1167 (device gone), and so does everything after it. The device
    ///                              that is opened again after that is healthy (DDUP_TEST_TLOST_STAY=1: it stays broken).
    /// </summary>
    internal sealed class RescueTestTargetFaults
    {
        static RescueTestTargetFaults shared;
        long lostAt = long.MaxValue, discarded;
        bool caching;
        public bool Failed;

        public static bool Configured { get { return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DDUP_TEST_TLOST")); } }

        /// <summary>The faults of a newly opened target device; reopened: after the target came back.</summary>
        public static RescueTestTargetFaults ForDevice(bool reopened)
        {
            if (!Configured) return null;
            if (shared == null)
            {
                shared = new RescueTestTargetFaults();
                shared.lostAt = long.Parse(Environment.GetEnvironmentVariable("DDUP_TEST_TLOST"), CultureInfo.InvariantCulture);
            }
            if (reopened && Environment.GetEnvironmentVariable("DDUP_TEST_TLOST_STAY") != "1") return null;
            return shared;
        }

        void Fail(long off)
        {
            if (!Failed) DiagLog.Warn("test hook: target lost at offset " + off + "; " + discarded + " bytes acknowledged since offset " + lostAt + " were never stored");
            Failed = true;
            throw new RawIOException(1167, Math.Max(0, off));
        }

        /// <summary>True: the write is swallowed.</summary>
        public bool Write(long off, int n)
        {
            if (Failed) Fail(off);
            if (!caching && off + n > lostAt && off > 0) caching = true;
            if (!caching) return false;
            discarded += n;
            if (discarded > (4L << 20)) Fail(off);
            return true;
        }

        /// <summary>0, or the error of the flush.</summary>
        public int Flush()
        {
            if (caching || Failed)
            {
                if (!Failed) DiagLog.Warn("test hook: target lost at a flush; " + discarded + " bytes acknowledged since offset " + lostAt + " were never stored");
                Failed = true;
                return 1167;
            }
            return 0;
        }
    }
#endif
}
