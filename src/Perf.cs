using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// P1: busy time and bytes per stage of a job (read, encode, decode, write, image read). Thread-safe; callers take one
    /// timestamp pair per chunk or per batch, never per byte. P2: the stages run at the same time (a pipeline), so each stage's
    /// time is the time during which it was busy, and its share of the job's wall time is shown; the shares together may exceed
    /// 100 %. A stage done by several workers at once (Enter/Leave) counts the time during which at least one of them was busy,
    /// not the sum over workers, so its share stays within 100 % as well.
    /// </summary>
    internal sealed class StageTimes
    {
        public const int Read = 0, Encode = 1, Decode = 2, Write = 3, ImageRead = 4, Count = 5;
        readonly long[] ticks = new long[Count], bytes = new long[Count];
        long started;
        readonly object gate = new object();
        readonly int[] active = new int[Count];     // workers of the stage busy right now
        readonly long[] since = new long[Count];    // since when at least one of them is busy

        /// <summary>Clears the stages and starts the wall clock of the job.</summary>
        public void Begin()
        {
            for (int i = 0; i < Count; i++) { Volatile.Write(ref ticks[i], 0); Volatile.Write(ref bytes[i], 0); }
            Volatile.Write(ref started, Stopwatch.GetTimestamp());
        }

        public static long Now() { return Stopwatch.GetTimestamp(); }

        /// <summary>Adds the time since <paramref name="t0"/> (from Now) and <paramref name="n"/> bytes to the stage.</summary>
        public void Add(int stage, long t0, long n)
        {
            Interlocked.Add(ref ticks[stage], Stopwatch.GetTimestamp() - t0);
            if (n != 0) Interlocked.Add(ref bytes[stage], n);
        }

        /// <summary>P2: a worker of a parallel stage starts on one item (pair with Leave, also on an exception).</summary>
        public void Enter(int stage)
        {
            lock (gate) { if (active[stage]++ == 0) since[stage] = Stopwatch.GetTimestamp(); }
        }

        /// <summary>P2: the worker is done with the item of <paramref name="n"/> bytes.</summary>
        public void Leave(int stage, long n)
        {
            lock (gate) { if (--active[stage] == 0) Interlocked.Add(ref ticks[stage], Stopwatch.GetTimestamp() - since[stage]); }
            if (n != 0) Interlocked.Add(ref bytes[stage], n);
        }

        public double Seconds(int stage) { return (double)Volatile.Read(ref ticks[stage]) / Stopwatch.Frequency; }
        public long Bytes(int stage) { return Volatile.Read(ref bytes[stage]); }
        public double TotalSeconds { get { return (double)(Stopwatch.GetTimestamp() - Volatile.Read(ref started)) / Stopwatch.Frequency; } }

        static string Secs(double s) { return s < 10 ? s.ToString("0.0") : s.ToString("0"); }

        string One(string key, int stage, double total, bool speed)
        {
            double s = Seconds(stage);
            string pct = (total > 0 ? s * 100 / total : 0).ToString("0");
            if (speed && s > 0 && Bytes(stage) > 0) return L.F(key + ".sp", Secs(s), pct, Fmt.Size((long)(Bytes(stage) / s)));
            return L.F(key, Secs(s), pct);
        }

        /// <summary>
        /// The "time by stage" line for the stages of the job and the same facts for the diagnostic log. <paramref name="stages"/>
        /// lists the stages that apply; <paramref name="jobBytes"/> is the size of the data for the total speed. Each percentage
        /// is the stage's busy time as a share of the job's wall time (P2: the stages overlap, so they may add up to over 100).
        /// </summary>
        public void Report(JobContext ctx, string job, long jobBytes, params int[] stages)
        {
            double total = TotalSeconds;
            StringBuilder sb = new StringBuilder(), d = new StringBuilder();
            string[] names = { "read", "encode", "decode", "write", "imageread" };
            foreach (int st in stages)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(One("perf." + names[st], st, total, st != Encode && st != Decode));
                d.Append(" ").Append(names[st]).Append("=").Append(Seconds(st).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
                 .Append("s/").Append(Bytes(st)).Append("B");
            }
            string rate = total > 0 ? Fmt.Size((long)(jobBytes / total)) : "-";
            ctx.Log(L.F("perf.line", sb.ToString(), Secs(total), rate));
            DiagLog.Info("perf: " + job + ": total=" + total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "s data=" + jobBytes + "B" + d);
        }
    }
}
