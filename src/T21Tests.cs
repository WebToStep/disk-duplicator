#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;

namespace DiskDuplicator
{
    /// <summary>Test builds only: the I/O error layer (T21). The error table, the tolerant read on a simulated disk, and RawDevice hooks.</summary>
    internal static class T21SelfTest
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        /// <summary>A disk in memory: sectors fail with a chosen code, a failure "takes" a chosen time, the disk may stop answering.</summary>
        sealed class FakeDisk
        {
            public Func<long, int> ErrorAt = delegate(long s) { return 0; };       // sector -> Win32 error (0: readable)
            public Func<int, int> FailMs = delegate(int n) { return 5; };           // request size -> how long its failure "took"
            public bool Alive = true;
            public int Reads, Probes;
            public readonly List<long[]> Lost = new List<long[]>();

            void ReadOne(long offset, byte[] buf, int bo, int n)
            {
                Reads++;
                for (long s = offset / 512; s < (offset + n + 511) / 512; s++)
                {
                    int c = ErrorAt(s);
                    if (c != 0) throw new RawIOException(c, offset, 1, FailMs(n));
                }
                for (int i = 0; i < n; i++) buf[bo + i] = 0xA5;
            }

            bool Answers() { Probes++; return Alive; }

            void AddLost(long offset, int len)
            {
                long[] last = Lost.Count > 0 ? Lost[Lost.Count - 1] : null;
                if (last != null && last[0] + last[1] == offset) last[1] += len;
                else Lost.Add(new long[] { offset, len });
            }

            /// <summary>Reads 1 MiB at the offset like a disk chunk; returns the exception thrown, or null.</summary>
            public Exception Run(byte[] buf, long at)
            {
                for (int i = 0; i < buf.Length; i++) buf[i] = 0x11;
                try { TolerantRead.Read(ReadOne, Answers, 512, at, buf, 0, buf.Length, AddLost); return null; }
                catch (Exception ex) { return ex; }
            }

            public string LostText()
            {
                List<string> l = new List<string>();
                foreach (long[] r in Lost) l.Add(r[0] + "+" + r[1]);
                return string.Join(",", l.ToArray());
            }
        }

        /// <summary>True when buf is zero exactly in [from, to) and holds read data (0xA5) everywhere else.</summary>
        static bool ZeroOnly(byte[] buf, int from, int to)
        {
            for (int i = 0; i < buf.Length; i++)
                if (buf[i] != (i >= from && i < to ? (byte)0 : (byte)0xA5)) return false;
            return true;
        }

        static bool Is(Exception ex, int code, bool noAnswer, bool unexplained)
        {
            RawIOException r = ex as RawIOException;
            return r != null && r.NativeErrorCode == code && r.NoAnswer == noAnswer && r.Unexplained == unexplained;
        }

        public static int Run(string file, Action<string> logTo)
        {
            log = logTo;
            failed = null;
            if (file != null) Device(file);
            else Units();
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        static void Units()
        {
            bool all = true;
            foreach (int c in new int[] { 23, 25, 27, 30, 1117, 1127 }) all &= DeviceErrors.Classify(c) == IoClass.Media && !DeviceErrors.DecidedByAnswer(c);
            Expect("table: media errors", all);
            all = true;
            foreach (int c in new int[] { 21, 55, 433, 483, 1110, 1167, 1617 }) all &= DeviceErrors.Classify(c) == IoClass.Gone && DeviceErrors.IsGone(c);
            Expect("table: device gone (the 2.3.3 list)", all);
            all = true;
            foreach (int c in new int[] { 31, 121, 995 }) all &= DeviceErrors.Classify(c) == IoClass.Unknown && DeviceErrors.DecidedByAnswer(c) && !DeviceErrors.IsGone(c);
            Expect("table: 31, 121, 995 neither gone nor media, decided by the answer", all);
            // T26 (F9): a failed CHECK_VERIFY falls through to the length query only for "not supported" (1, 50).
            all = DeviceErrors.CheckVerifyUnsupported(1) && DeviceErrors.CheckVerifyUnsupported(50);
            foreach (int c in new int[] { 0, 5, 6, 21, 23, 31, 87, 121, 433, 995, 1117, 1167, 1784 }) all &= !DeviceErrors.CheckVerifyUnsupported(c);
            Expect("table: CHECK_VERIFY failure: only 1 and 50 leave the answer to the length query", all);
            all = true;
            foreach (int c in new int[] { 0, 1, 5, 6, 87, 112, 1784, 8, 14, 1450, 1453, 1454 }) all &= DeviceErrors.Classify(c) == IoClass.Unknown && !DeviceErrors.DecidedByAnswer(c);
            Expect("table: unknown (transient codes are repeated before, never classified as media)", all);
            all = true;
            foreach (int c in new int[] { 8, 14, 1450, 1453, 1454 }) all &= DeviceErrors.IsTransient(c);
            Expect("table: transient codes kept", all);
            Expect("IsGone: a read error after which the device did not answer", DeviceErrors.IsGone(new RawIOException(23, 0).Judged(true, false)) && !DeviceErrors.IsGone(new RawIOException(23, 0)));

            // The snapshot side uses the same table.
            all = true;
            foreach (int c in new int[] { 23, 25, 27, 30, 1117, 1127 }) all &= DiskSource.Classify(new RawIOException(c, 0), false) == DiskSource.SnapshotError.Medium;
            Expect("snapshot classify: media errors -> Medium", all);
            all = true;
            foreach (int c in new int[] { 21, 433, 1167, 1617 }) all &= DiskSource.Classify(new RawIOException(c, 0), false) == DiskSource.SnapshotError.Lost;
            Expect("snapshot classify: device gone -> Lost", all);
            all = true;
            foreach (int c in new int[] { 31, 121, 995, 87, 5 }) all &= DiskSource.Classify(new RawIOException(c, 0), false) == DiskSource.SnapshotError.Other;
            Expect("snapshot classify: 31, 121, 995 and unknown -> Other", all);
            Expect("snapshot classify: end of stream", DiskSource.Classify(new EndOfStreamException(), true) == DiskSource.SnapshotError.Tail &&
                                                      DiskSource.Classify(new EndOfStreamException(), false) == DiskSource.SnapshotError.Other);

            // Messages: Win32 code and byte offset, in both languages; the hint and flags of a device that stopped answering.
            bool ru = L.Ru;
            foreach (bool lang in new bool[] { false, true })
            {
                L.Ru = lang;
                string m = DiskIOException.Make(false, "X", 0, new RawIOException(23, 5242880)).Message;
                Expect("message (" + (lang ? "ru" : "en") + "): code and offset", m.Contains(L.F("err.io.code", 23, 5242880L)) && m.Contains("23") && m.Contains("5242880"));
                DiskIOException g = DiskIOException.Make(false, "X", 0, new RawIOException(121, 4096).Judged(true, false));
                Expect("message (" + (lang ? "ru" : "en") + "): no answer -> Gone, hint", g.Gone && g.Offset == 4096 && g.Message.Contains(L.T("err.io.noanswer")) && g.Message.Contains(L.T("err.gone.hint")));
                DiskIOException u = DiskIOException.Make(false, "X", 0, new RawIOException(87, 4096).Judged(false, true));
                Expect("message (" + (lang ? "ru" : "en") + "): unknown -> not Gone, explained", !u.Gone && u.Message.Contains(L.T("err.io.unknown")) && !u.Message.Contains(L.T("err.gone.hint")));
                DiskIOException w = DiskIOException.Make(true, "Y", 0, new RawIOException(433, 52428800));
                Expect("message (" + (lang ? "ru" : "en") + "): write, gone by code", w.Gone && w.Target && w.Message.Contains(L.F("err.io.code", 433, 52428800L)) && w.With("r").Gone);
            }
            L.Ru = ru;

            const int MiB = 1 << 20;
            byte[] buf = new byte[MiB];
            long at = 7L * MiB, s0 = at / 512;

            FakeDisk d = new FakeDisk();
            Expect("healthy disk: one read, no probe", d.Run(buf, at) == null && d.Reads == 1 && d.Probes == 0 && d.Lost.Count == 0 && ZeroOnly(buf, 0, 0));

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 + 10 && s <= s0 + 12 ? 23 : 0; };
            Exception ex = d.Run(buf, at);
            Expect("media error, answering: no exception", ex == null);
            Expect("media error, answering: the 3 sectors zero-filled, range reported (" + d.LostText() + ")", d.LostText() == (at + 5120) + "+1536" && ZeroOnly(buf, 5120, 6656));
            Expect("media error, answering: 1 + 16 + 128 reads (" + d.Reads + ")", d.Reads == 145);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 + 10 && s <= s0 + 12 ? 23 : 0; };
            d.Alive = false;
            ex = d.Run(buf, at);
            Expect("media error, not answering: thrown as no answer, nothing zero-filled", Is(ex, 23, true, false) && d.Lost.Count == 0 && DeviceErrors.IsGone(ex) && d.Reads == 1);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 1167 : 0; };
            ex = d.Run(buf, at);
            Expect("device gone by code: thrown at once, no probe, nothing zero-filled", Is(ex, 1167, false, false) && d.Probes == 0 && d.Reads == 1 && d.Lost.Count == 0);

            foreach (int code in new int[] { 31, 121, 995 })
            {
                int c = code;
                d = new FakeDisk();
                d.ErrorAt = delegate(long s) { return s == s0 + 10 ? c : 0; };
                ex = d.Run(buf, at);
                Expect("error " + c + ", answering: bad sector, zero-filled", ex == null && d.LostText() == (at + 5120) + "+512" && d.Probes > 0);
                d = new FakeDisk();
                d.ErrorAt = delegate(long s) { return s == s0 + 10 ? c : 0; };
                d.Alive = false;
                ex = d.Run(buf, at);
                Expect("error " + c + ", not answering: device gone, nothing zero-filled", Is(ex, c, true, false) && DeviceErrors.IsGone(ex) && d.Lost.Count == 0);
            }

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 87 : 0; };
            ex = d.Run(buf, at);
            Expect("unknown error, answering: job fails, not gone, nothing zero-filled", Is(ex, 87, false, true) && !DeviceErrors.IsGone(ex) && d.Lost.Count == 0 && d.Reads == 1);
            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 87 : 0; };
            d.Alive = false;
            ex = d.Run(buf, at);
            Expect("unknown error, not answering: device gone", Is(ex, 87, true, false) && d.Lost.Count == 0);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 1450 : 0; };
            ex = d.Run(buf, at);
            Expect("transient error left after the repeats: thrown as it is, no probe, nothing zero-filled", Is(ex, 1450, false, false) && d.Probes == 0 && d.Lost.Count == 0);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 && s < s0 + 40 ? 27 : 0; };
            ex = d.Run(buf, at);
            Expect("16 bad sectors in a row: rest of the 64 KiB piece given up (" + d.LostText() + ")", ex == null && d.LostText() == at + "+65536" && ZeroOnly(buf, 0, 65536));
            Expect("16 bad sectors in a row: 1 + 1 + 16 + 15 reads (" + d.Reads + ")", d.Reads == 33);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s >= s0 && s < s0 + 15 ? 27 : 0; };
            ex = d.Run(buf, at);
            Expect("15 bad sectors in a row: only they are lost (" + d.LostText() + ")", ex == null && d.LostText() == at + "+7680" && ZeroOnly(buf, 0, 7680) && d.Reads == 145);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return (s >= s0 && s < s0 + 10) || (s >= s0 + 11 && s < s0 + 21) ? 27 : 0; };
            ex = d.Run(buf, at);
            Expect("a good sector resets the run: 20 bad sectors, none given up", ex == null && d.LostText() == at + "+5120," + (at + 5632) + "+5120");

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 170 ? 23 : 0; };     // in the second 64 KiB piece (sectors 128..255)
            d.FailMs = delegate(int n) { return 12000; };
            ex = d.Run(buf, at);
            Expect("failed piece read over 10 s: whole piece given up unread (" + d.LostText() + ")", ex == null && d.LostText() == (at + 65536) + "+65536" && ZeroOnly(buf, 65536, 131072) && d.Reads == 17);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 23 : 0; };
            d.FailMs = delegate(int n) { return n == 512 ? 12000 : 100; };
            ex = d.Run(buf, at);
            Expect("failed sector read over 10 s: rest of the piece given up (" + d.LostText() + ")", ex == null && d.LostText() == (at + 5120) + "+" + (65536 - 5120) && ZeroOnly(buf, 5120, 65536) && d.Reads == 28);

            d = new FakeDisk();
            d.ErrorAt = delegate(long s) { return s == s0 + 10 ? 23 : 0; };
            d.FailMs = delegate(int n) { return 10000; };
            ex = d.Run(buf, at);
            Expect("failed reads of exactly 10 s: no limit yet", ex == null && d.LostText() == (at + 5120) + "+512");

            // Flush of a healthy file: the strict form does not throw.
            string tmp = Path.Combine(Path.GetTempPath(), "ddup-t21-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (RawDevice f = RawDevice.OpenWrite(tmp, 4096))
                {
                    bool threw = false;
                    try { f.Flush(); f.FlushStrict(); } catch (Exception) { threw = true; }
                    Expect("healthy file: Flush and FlushStrict do not throw", !threw || TestHooks.FailFlushCode != 0);
                }
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
        }

        /// <summary>
        /// RawDevice with the hooks of the environment (set by build\test-engine.ps1): DDUP_TEST_TRANSIENT_READ=0 ..._TIMES=2
        /// DDUP_TEST_TRANSIENT_MS=8000, DDUP_TEST_FAIL_READ=0 ..._CODE=23 ..._MS=100, DDUP_TEST_FAIL_FLUSH=1784, DDUP_TEST_RETRY_MS=1.
        /// </summary>
        static void Device(string file)
        {
            using (RawDevice d = RawDevice.OpenRead(file))
            {
                RawIOException e = null;
                try { d.ReadAt(0, new byte[4096], 0, 4096); } catch (RawIOException x) { e = x; }
                Expect("transient repeats first, then the error: 3 attempts, code 23", e != null && e.Attempts == 3 && e.NativeErrorCode == 23);
                Expect("the time of the last attempt only (" + (e != null ? e.ElapsedMs : -1) + " ms), not the sum with the transient ones", e != null && e.ElapsedMs == 100);
                Expect("a file stands in for a disk: it answers", d.Answers());
                byte[] buf = new byte[1 << 20];
                bool threw = false;
                try { d.ReadAtTolerant(0, buf, 0, buf.Length); } catch (Exception) { threw = true; }
                List<long[]> r = d.BadRanges;
                Expect("tolerant read: the bad sector is zero-filled, its range reported", !threw && r.Count == 1 && r[0][0] == 0 && r[0][1] == 512 && d.BadBytes == 512 && buf[0] == 0 && buf[511] == 0);
            }
            string tmp = file + ".t21flush";
            try
            {
                using (RawDevice f = RawDevice.OpenWrite(tmp, 4096))
                {
                    bool soft = false;
                    try { f.Flush(); } catch (Exception) { soft = true; }
                    Expect("failing flush: Flush ignores it as before", !soft);
                    RawIOException e = null;
                    try { f.FlushStrict(); } catch (RawIOException x) { e = x; }
                    Expect("failing flush: FlushStrict throws with the Windows error", e != null && e.NativeErrorCode == TestHooks.FailFlushCode && TestHooks.FailFlushCode != 0);
                }
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
        }
    }
}
#endif
