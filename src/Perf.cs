using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// P1: wall time and bytes per stage of a job (read, encode, decode, write, image read). Thread-safe (Interlocked on ticks);
    /// callers take one timestamp pair per chunk or per batch, never per byte. Parallel stages are measured as the wall time of
    /// the whole parallel call, not the sum over workers.
    /// </summary>
    internal sealed class StageTimes
    {
        public const int Read = 0, Encode = 1, Decode = 2, Write = 3, ImageRead = 4, Count = 5;
        readonly long[] ticks = new long[Count], bytes = new long[Count];
        long started;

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
        /// lists the stages that apply; <paramref name="jobBytes"/> is the size of the data for the total speed.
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
