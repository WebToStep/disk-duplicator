#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only: backup of a failing disk (T24). Which errors count as the source's, the zero test of the side file sink,
    /// the space a temporary file needs (bad health only), the one-window pass 1 of a backup without the temporary file, and the
    /// free space of a leftover temporary file.
    /// </summary>
    internal static class T24SelfTest
    {
        static string failed;
        static Action<string> log;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        /// <summary>A source in memory: bytes are (offset * 7) &amp; 255, bad ranges fail with error 23 and a chosen duration.</summary>
        sealed class FakeSource : IRescueSource
        {
            public readonly List<long[]> Bad = new List<long[]>();     // { start, end, ms }
            public readonly List<long[]> Reads = new List<long[]>();   // { offset, length }
            public bool Read(long off, byte[] buf, int bo, int n)
            {
                Reads.Add(new long[] { off, n });
                foreach (long[] b in Bad)
                    if (off < b[1] && off + n > b[0]) throw new MediaErrorException(23, off, (int)b[2], null);
                for (int i = 0; i < n; i++) buf[bo + i] = (byte)((off + i) * 7);
                return true;
            }
            public int SectorSize { get { return 512; } }
        }

        static JobContext Ctx()
        {
            JobContext c = new JobContext();
            c.Cancel = CancellationToken.None;
            c.Log = delegate(string s) { };
            return c;
        }

        public static int Run(string dir, Action<string> output)
        {
            log = output; failed = null;
            L.Ru = false;
            try
            {
                SourceErrors();
                ZeroWindow();
                SideSpace();
                DirectWindow();
                Leftover(dir);
            }
            catch (Exception ex) { Expect("no exception: " + ex, false); }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        /// <summary>Item 6: errors of the source pass through the image-write handler unchanged; a write error of the image file does not.</summary>
        static void SourceErrors()
        {
            Expect("source: media error", Engine.FromSource(new MediaErrorException(23, 0, 5, null)));
            Expect("source: disk gone (read)", Engine.FromSource(DiskIOException.Make(false, "src", 4096, new RawIOException(1167, 4096))));
            Expect("source: a target error is not the source's", !Engine.FromSource(DiskIOException.Make(true, "dst", 4096, new RawIOException(1167, 4096))));
            Expect("source: ended early", Engine.FromSource(new SourceEndedException("x", null)));
            Expect("source: snapshot lost", Engine.FromSource(new SnapshotLostException("x", null)));
            Expect("source: raw read error", Engine.FromSource(new RawIOException(1167, 0)));
            Expect("source: disk full is not", !Engine.FromSource(new IOException("full", unchecked((int)0x80070070))));
            Expect("source: plain IOException is not", !Engine.FromSource(new IOException("x")));
        }

        /// <summary>The zero test of a window inside a buffer (holes of the temporary file).</summary>
        static void ZeroWindow()
        {
            byte[] b = new byte[100];
            b[3] = 1; b[50] = 2;
            Expect("zero window: before the byte", Engine.IsZero(b, 4, 46));
            Expect("zero window: holds the byte", !Engine.IsZero(b, 0, 4) && !Engine.IsZero(b, 49, 2));
            Expect("zero window: odd lengths and the end", Engine.IsZero(b, 51, 49) && Engine.IsZero(b, 99, 1) && Engine.IsZero(b, 100, 0));
            bool threw = false;
            try { Engine.IsZero(b, 90, 11); } catch (ArgumentOutOfRangeException) { threw = true; }
            Expect("zero window: past the end refused", threw);
        }

        /// <summary>Item 5: the temporary file counts only for a source whose health is known to be bad.</summary>
        static void SideSpace()
        {
            Space.SizeEstimate e = new Space.SizeEstimate();
            e.Used = 1000; e.Compressed = 400;
            JobSpec s = new JobSpec();
            Expect("space: health unknown, nothing more", Space.RescueSide(e, -1, s) == 0 && Space.RescueSide(e, -1, null) == 0);
            s.HealthRead = true; s.HealthStatus = 0; s.HealthScore = 95;
            Expect("space: good health, nothing more", Space.RescueSide(e, -1, s) == 0);
            s.HealthStatus = 1; s.HealthScore = 60;
            Expect("space: caution, nothing more", Space.RescueSide(e, -1, s) == 0);
            s.HealthStatus = 2; s.HealthScore = 20;
            Expect("space: bad health, the data read", Space.RescueSide(e, -1, s) == 1000);
            s.HealthStatus = 0; s.HealthScore = 30;
            Expect("space: a red score is bad", Space.RescueSide(e, -1, s) == 1000);
            Expect("space: the image estimate itself unchanged", e.Expected(true) == 400 && e.Expected(false) == 1000);
        }

        /// <summary>
        /// Pass 1 limited to one chunk (a backup without the temporary file): nothing outside the window is read; while time is
        /// left a failure skips nothing (the window is trimmed and scraped at once); after the budget is used up a failure skips ahead.
        /// </summary>
        static void DirectWindow()
        {
            const long MiB = 1L << 20;
            long size = 8 * MiB;
            FakeSource f = new FakeSource();
            f.Bad.Add(new long[] { MiB + 1000, MiB + 1500, 5 });
            RescueMap map = new RescueMap(size);
            RescueJob rj = new RescueJob(f, map, Ctx(), 60000);
            byte[] chunk = new byte[MiB], rbuf = new byte[MiB];
            long seen = 0;
            RescueSink sink = delegate(long o, byte[] b, int bo, int n) { Buffer.BlockCopy(b, bo, chunk, (int)(o - MiB), n); seen += n; };
            rj.Pass1Range(sink, rbuf, MiB, 2 * MiB);
            bool inside = true;
            foreach (long[] r in f.Reads) if (r[0] < MiB || r[0] + r[1] > 2 * MiB) inside = false;
            Expect("window: pass 1 reads only the window", inside && f.Reads.Count == 1);
            Expect("window: with time left a failure skips nothing", map.Bytes(RState.Unread) == MiB && map.Bytes(RState.Untried) == size - MiB);
            rj.Pass2(sink, MiB, 2 * MiB, true);
            rj.Pass3(sink, MiB, 2 * MiB, true);
            long lost = map.Bytes(RState.Bad) + map.Bytes(RState.Unread);
            Expect("window: trimmed and scraped at once, one sector lost per bad sector", lost == 1024 && map.Bytes(RState.Copied) == MiB - 1024);
            bool same = true;
            for (int i = 0; i < MiB; i++)
            {
                long o = MiB + i;
                byte want = (o >= MiB + 512 && o < MiB + 1536) ? (byte)0 : (byte)(o * 7);
                if (chunk[i] != want) { same = false; break; }
            }
            Expect("window: the chunk holds the data, zeros at the lost sectors", same);
            Expect("window: the rest of the disk is untouched", map.Bytes(RState.Untried) == size - MiB);

            // Budget 0: no time for failed reads; a failure leaves the next skip unread (zeros), as pass 1 does. T26: the skip is
            // the largest size (64 MiB) at once.
            FakeSource g = new FakeSource();
            g.Bad.Add(new long[] { 2 * MiB, 2 * MiB + 10, 5 });
            long size2 = 128 * MiB;
            RescueMap m2 = new RescueMap(size2);
            RescueJob r2 = new RescueJob(g, m2, Ctx(), 0);
            Expect("budget 0: no time left", !r2.BudgetLeft);
            RescueSink none = delegate(long o, byte[] b, int bo, int n) { };
            r2.Pass1Range(none, rbuf, 2 * MiB, 3 * MiB);
            Expect("budget 0: the failed chunk and the 64 MiB after it unread", m2.Bytes(RState.Unread) == 65 * MiB && m2.Ranges(RState.Unread, 0, size2)[0][0] == 2 * MiB);
            r2.Pass1Range(none, rbuf, 3 * MiB, 4 * MiB);
            Expect("budget 0: the skipped chunk is not read", g.Reads.Count == 1);
            r2.Pass1Range(none, rbuf, 67 * MiB, 68 * MiB);
            Expect("budget 0: reading goes on after the skip", g.Reads.Count == 2 && m2.Bytes(RState.Copied) == MiB);
        }

        /// <summary>A temporary file left by a crash counts as free space by what it really takes (sparse), not by its length.</summary>
        static void Leftover(string dir)
        {
            string img = Path.Combine(dir, "t24-selftest.ddup"), side = Engine.SidePath(img);
            Expect("leftover: the name of the temporary file", side == img + ".partial.rescue.tmp");
            long before, after;
            string drive;
            try
            {
                if (File.Exists(side)) File.Delete(side);
                bool ok1 = Space.FreeFor(img, out before, out drive);
                using (FileStream fs = new FileStream(side, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    bool sparse = Native.Ioctl(fs.SafeFileHandle, Native.FSCTL_SET_SPARSE);
                    fs.SetLength(1L << 30);
                    Expect("leftover: sparse file made", sparse);
                }
                bool ok2 = Space.FreeFor(img, out after, out drive);
                Expect("leftover: counted by what it takes, not by its 1 GiB length", ok1 && ok2 && Math.Abs(after - before) < (64L << 20));
                Expect("leftover: allocated size of the sparse file is small", Native.AllocatedSize(side) < (1L << 20));
            }
            finally { try { File.Delete(side); } catch (Exception) { } }
        }
    }
}
#endif
