using System;
using System.IO;
using System.Media;

namespace DiskDuplicator
{
    /// <summary>
    /// The two signals of the program, synthesized at run time: soft bell-like notes in A major.
    /// "Start" is two quiet notes; "done" opens with the same two notes, then the chord rises and rings out for five seconds.
    /// </summary>
    internal static class Sounds
    {
        const int Rate = 44100;
        const double A3 = 220, E4 = 329.63, A4 = 440, Cs5 = 554.37, E5 = 659.25, A5 = 880;

        // { start time, frequency, decay time, amplitude }
        static readonly double[][] StartNotes = {
            new double[] { 0, A4, 0.35, 1 }, new double[] { 0.16, E5, 0.45, 0.9 } };
        static readonly double[][] DoneNotes = {
            new double[] { 0, A4, 0.5, 1 }, new double[] { 0.16, E5, 0.6, 0.9 },
            new double[] { 0.55, A4, 0.7, 0.9 }, new double[] { 0.75, Cs5, 0.8, 0.9 }, new double[] { 0.95, E5, 0.9, 0.9 }, new double[] { 1.15, A5, 1.3, 1.0 },
            new double[] { 1.9, A3, 1.4, 0.7 }, new double[] { 1.9, E4, 1.4, 0.6 }, new double[] { 1.9, A4, 1.5, 0.8 },
            new double[] { 1.9, Cs5, 1.5, 0.7 }, new double[] { 1.9, E5, 1.6, 0.7 }, new double[] { 2.1, A5, 1.7, 0.8 } };

        static SoundPlayer start, done;

        public static void PlayStart() { Play(ref start, StartNotes, 1.2, 0.30); }
        public static void PlayDone() { Play(ref done, DoneNotes, 5.0, 0.62); }

        /// <summary>Blocking: returns when the finish signal has ended (call from a thread of its own).</summary>
        public static void PlayDoneAndWait() { Play(ref done, DoneNotes, 5.0, 0.62, true); }

        static void Play(ref SoundPlayer player, double[][] notes, double seconds, double peak) { Play(ref player, notes, seconds, peak, false); }

        static void Play(ref SoundPlayer player, double[][] notes, double seconds, double peak, bool wait)
        {
            try
            {
                if (player == null)
                {
                    player = new SoundPlayer(new MemoryStream(Render(notes, seconds, peak)));
                    player.Load();
                }
                if (wait) player.PlaySync(); else player.Play();
            }
            catch (Exception) { }       // no audio device: stay silent
        }

        static byte[] Render(double[][] notes, double seconds, double peak)
        {
            int n = (int)Math.Round(seconds * Rate);
            double[] b = new double[n];
            foreach (double[] note in notes)
            {
                int s0 = (int)Math.Round(note[0] * Rate);
                double f = note[1], tau = note[2], amp = note[3];
                for (int i = s0; i < n; i++)
                {
                    double t = (double)(i - s0) / Rate;
                    double env = (1 - Math.Exp(-t / 0.012)) * Math.Exp(-t / tau);       // soft attack, long decay
                    if (t > 0.1 && env < 1e-4) break;
                    double w = 2 * Math.PI * f * t;
                    b[i] += amp * env * (Math.Sin(w) + 0.30 * Math.Exp(-t / (tau * 0.5)) * Math.Sin(2 * w) + 0.08 * Math.Exp(-t / (tau * 0.3)) * Math.Sin(3 * w));
                }
            }
            int echo = (int)Math.Round(0.19 * Rate);
            for (int i = echo; i < n; i++) b[i] += 0.22 * b[i - echo];
            double max = 1e-9;
            foreach (double v in b) max = Math.Max(max, Math.Abs(v));
            int fade = (int)Math.Round(0.35 * Rate);

            MemoryStream ms = new MemoryStream(44 + n * 2);
            BinaryWriter w2 = new BinaryWriter(ms);
            w2.Write(new char[] { 'R', 'I', 'F', 'F' }); w2.Write(36 + n * 2);
            w2.Write(new char[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' }); w2.Write(16);
            w2.Write((short)1); w2.Write((short)1); w2.Write(Rate); w2.Write(Rate * 2); w2.Write((short)2); w2.Write((short)16);
            w2.Write(new char[] { 'd', 'a', 't', 'a' }); w2.Write(n * 2);
            for (int i = 0; i < n; i++)
            {
                double v = b[i] / max * peak;
                if (i > n - fade) v *= (double)(n - i) / fade;
                w2.Write((short)Math.Round(v * 32767));
            }
            w2.Flush();
            return ms.ToArray();
        }
    }
}
