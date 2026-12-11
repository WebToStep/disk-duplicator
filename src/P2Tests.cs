#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only (P2): the pipelines of backup, clone, restore and verify, run in this process so that what is left after a
    /// job can be seen. Items come out in order whatever the workers take; an error of any stage reaches the caller as the same
    /// exception object, the first in chunk order winning; cancel ends a job at once, also while it waits for a slow read;
    /// a stage that dies while another waits for it never hangs the job; progress only counts what was written; and after every
    /// job no pipeline thread is left and no file is held open.
    /// </summary>
    internal static class P2SelfTest
    {
        static string failed;
        static Action<string> log;
        const int MiB = 1 << 20;
        static string src, img, img2, dst;
        static long srcLen;

        static void Expect(string name, bool ok)
        {
            log((ok ? "ok    " : "FAIL  ") + name);
            if (!ok && failed == null) failed = "selftest FAILED: " + name;
        }

        static void Reset()
        {
            PipeHooks.ReadDelayMs = 0; PipeHooks.WriteDelayMs = 0;
            PipeHooks.WorkFailAt = -1; PipeHooks.ReadFailAt = -1; PipeHooks.WriteFailAt = -1;
            PipeHooks.AfterWrite = null;
        }

        static JobContext Ctx(CancellationToken t)
        {
            JobContext c = new JobContext();
            c.Cancel = t;
            c.Log = delegate(string s) { };
            return c;
        }

        public static int Run(string dir, Action<string> output)
        {
            log = output; failed = null;
            L.Ru = false;
            src = Path.Combine(dir, "p2src.bin"); img = Path.Combine(dir, "p2.ddup"); img2 = Path.Combine(dir, "p2b.ddup"); dst = Path.Combine(dir, "p2.out");
            try
            {
                Reset();
                Order();
                MakeSource(src, 40L * MiB + 777);
                srcLen = new FileInfo(src).Length;
                Exception e = RunJob("good backup", Ctx(CancellationToken.None), Backup(img));
                Expect("good backup: no error", e == null);
                e = RunJob("good restore", Ctx(CancellationToken.None), Restore);
                Expect("good restore: identical", e == null && Same(dst, src));
                Progress();
                Cancel();
                Stalled();
                Errors();
                Deadlocks();
            }
            catch (Exception ex) { Expect("no exception: " + ex, false); }
            finally
            {
                Reset();
                foreach (string f in new string[] { src, img, img2, img2 + ".partial", dst })
                    try { File.Delete(f); } catch (Exception) { }
            }
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }

        /// <summary>Random, zero, text and random chunks in turn; the last chunk short.</summary>
        static void MakeSource(string path, long size)
        {
            Random rnd = new Random(7);
            byte[] b = new byte[MiB];
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                long done = 0;
                for (int k = 0; done < size; k++)
                {
                    int n = (int)Math.Min(MiB, size - done);
                    if (k % 4 == 1) Array.Clear(b, 0, MiB);
                    else if (k % 4 == 2) for (int i = 0; i < MiB; i++) b[i] = (byte)"pipeline text "[(i + k) % 14];
                    else rnd.NextBytes(b);
                    fs.Write(b, 0, n);
                    done += n;
                }
            }
        }

        static string HashOf(string path, long length)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] b = new byte[MiB];
                long left = length;
                while (left > 0)
                {
                    int n = fs.Read(b, 0, (int)Math.Min(b.Length, left));
                    if (n <= 0) break;
                    sha.TransformBlock(b, 0, n, null, 0);
                    left -= n;
                }
                sha.TransformFinalBlock(b, 0, 0);
                return Convert.ToBase64String(sha.Hash) + (left > 0 ? "short" : "");
            }
        }

        static bool Same(string a, string b) { return new FileInfo(a).Length == new FileInfo(b).Length && HashOf(a, srcLen) == HashOf(b, srcLen); }

        /// <summary>The file holds the source's first <paramref name="chunks"/> chunks and only zeros after them.</summary>
        static bool PrefixOnly(string file, long chunks)
        {
            long cut = Math.Min(chunks * Engine.ChunkSize, srcLen);
            if (HashOf(file, cut) != HashOf(src, cut)) return false;
            using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = cut;
                byte[] b = new byte[MiB];
                int n;
                while ((n = fs.Read(b, 0, b.Length)) > 0)
                    if (!Engine.IsZero(b, n)) return false;
            }
            return true;
        }

        /// <summary>No handle of the job is left: the file can be opened exclusively (or is gone).</summary>
        static bool Free(string path)
        {
            if (!File.Exists(path)) return true;
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } return true; }
            catch (IOException) { return false; }
        }

        static Action<JobContext> Backup(string image)
        {
            if (image != img && File.Exists(image)) File.Delete(image);       // a failed backup keeps an older image: start without one
            return delegate(JobContext ctx)
            {
                using (DiskSource s = DiskSource.OpenFile(src)) Engine.Backup(s, image, null, true, null, ctx);
            };
        }

        static void Clone(JobContext ctx)
        {
            File.Delete(dst);       // a file target keeps what it held: start from an empty one
            using (DiskSource s = DiskSource.OpenFile(src))
            using (DiskTarget d = DiskTarget.OpenFile(dst, s.Length))
                Engine.Clone(s, d, null, ctx);
        }

        static void Restore(JobContext ctx)
        {
            File.Delete(dst);
            Engine.Restore(img, null, delegate(long size) { return DiskTarget.OpenFile(dst, size); }, ctx);
        }

        static void Verify(JobContext ctx) { Engine.Restore(img, null, null, ctx); }

        /// <summary>
        /// Runs a job on a thread of its own, as the window does, with a watchdog. Returns what it threw (null: it finished).
        /// After it: it returned (no deadlock), no pipeline thread is left, and its files are not held open.
        /// </summary>
        static Exception RunJob(string name, JobContext ctx, Action<JobContext> job)
        {
            long ms;
            return RunJob(name, ctx, job, out ms);
        }

        static Exception RunJob(string name, JobContext ctx, Action<JobContext> job, out long ms)
        {
            Exception thrown = null;
            PipeHooks.ReadThrown = null; PipeHooks.WorkThrown = null; PipeHooks.WriteThrown = null;
            Stopwatch sw = Stopwatch.StartNew();
            Thread t = new Thread(delegate() { try { job(ctx); } catch (Exception ex) { thrown = ex; } });
            t.IsBackground = true;
            t.Start();
            bool ended = t.Join(60000);
            ms = sw.ElapsedMilliseconds;
            Expect(name + ": the job returned (no deadlock)", ended);
            if (!ended) throw new TimeoutException(name + ": the job hangs");
            Expect(name + ": no pipeline thread left", Pipeline.LiveThreads == 0);
            Expect(name + ": no file held open", Free(src) && Free(img) && Free(img2) && Free(img2 + ".partial") && Free(dst));
            Reset();        // the fault points; what the hooks threw stays for the caller to compare
            return thrown;
        }

        /// <summary>The Pipeline itself: 300 items through 8 workers that take random times come out in order, each once.</summary>
        static void Order()
        {
            int next = 0, errors = 0;
            using (Pipeline p = new Pipeline(10, 16, CancellationToken.None))
            {
                p.Start("order", delegate
                {
                    for (int i = 0; i < 300; i++)
                    {
                        PipeItem it = p.Rent();
                        if (it == null) return;
                        it.Index = i;
                        p.Post(it, i % 3 != 0);
                    }
                }, 8, delegate(PipeItem it)
                {
                    Thread.Sleep((int)((it.Index * 7919) % 4));
                    it.Kind = 1;
                });
                PipeItem x;
                while ((x = p.Next()) != null)
                {
                    if (x.Index != next || x.Kind != (x.Index % 3 != 0 ? 1 : 0)) errors++;
                    next++;
                    p.Return(x);
                }
            }
            Expect("pipeline: 300 items in order, each once, worked where asked", next == 300 && errors == 0);
            Expect("pipeline: its threads have ended", Pipeline.LiveThreads == 0);
        }

        /// <summary>Progress only counts what was written, never what was read ahead, and never goes back.</summary>
        static void Progress()
        {
            foreach (string mode in new string[] { "backup", "clone", "restore" })
            {
                JobContext ctx = Ctx(CancellationToken.None);
                long last = 0;
                int bad = 0;
                PipeHooks.WriteDelayMs = 3;     // the reader gets well ahead of the writer
                PipeHooks.AfterWrite = delegate(long index)
                {
                    long d = ctx.Done;
                    if (d < last || d > Math.Min((index + 1) * (long)Engine.ChunkSize, srcLen) + (mode == "restore" ? 64L * MiB : 0)) bad++;
                    last = d;
                };
                Exception e = RunJob("progress " + mode, ctx, mode == "backup" ? Backup(img2) : mode == "clone" ? (Action<JobContext>)Clone : Restore);
                Expect("progress " + mode + ": finished, monotonic, never ahead of what was written", e == null && bad == 0 && ctx.Done == srcLen);
            }
        }

        /// <summary>Cancel in the middle (from the writer's side): OperationCanceledException, nothing left behind.</summary>
        static void Cancel()
        {
            foreach (string mode in new string[] { "backup", "clone", "restore", "verify" })
            {
                CancellationTokenSource cts = new CancellationTokenSource();
                PipeHooks.AfterWrite = delegate(long index) { if (index >= 10) cts.Cancel(); };
                Exception e = RunJob("cancel " + mode, Ctx(cts.Token), mode == "backup" ? Backup(img2) : mode == "clone" ? (Action<JobContext>)Clone : mode == "restore" ? (Action<JobContext>)Restore : Verify);
                Expect("cancel " + mode + ": OperationCanceledException", e is OperationCanceledException);
                if (mode == "backup") Expect("cancel backup: no image, no .partial", !File.Exists(img2) && !File.Exists(img2 + ".partial"));
                cts.Dispose();
            }
        }

        /// <summary>Cancel while the writer waits for a slow read: the job ends once the read in progress is done, not later.</summary>
        static void Stalled()
        {
            foreach (string mode in new string[] { "backup", "clone", "restore" })
            {
                using (CancellationTokenSource cts = new CancellationTokenSource())
                {
                    PipeHooks.ReadDelayMs = 400;
                    cts.CancelAfter(1000);
                    long ms;
                    Exception e = RunJob("cancel during slow reads " + mode, Ctx(cts.Token), mode == "backup" ? Backup(img2) : mode == "clone" ? (Action<JobContext>)Clone : Restore, out ms);
                    Expect("cancel during slow reads " + mode + ": OperationCanceledException, ended " + ms + " ms after the start (cancelled at 1000 ms, a read takes 400 ms)", e is OperationCanceledException && ms < 2000);
                }
            }
        }

        /// <summary>The job threw the very object the hook threw (text: and its message is this; null: any).</summary>
        static bool Injected(Exception e, Exception hook, string text)
        {
            return e != null && ReferenceEquals(e, hook) && (text == null || e.Message == text);
        }

        /// <summary>Errors of each stage reach the caller as they are; when several stages fail, the first in chunk order wins, every time.</summary>
        static void Errors()
        {
            Exception e;
            // The reader.
            PipeHooks.ReadFailAt = 7;
            e = RunJob("backup, read error at chunk 7", Ctx(CancellationToken.None), Backup(img2));
            Expect("backup, read error: the same exception, no image left", Injected(e, PipeHooks.ReadThrown, "injected read failure at chunk 7") && !File.Exists(img2) && !File.Exists(img2 + ".partial"));
            PipeHooks.ReadFailAt = 7;
            e = RunJob("clone, read error at chunk 7", Ctx(CancellationToken.None), Clone);
            Expect("clone, read error: the same exception; chunks 0-6 written, nothing after", Injected(e, PipeHooks.ReadThrown, "injected read failure at chunk 7") && PrefixOnly(dst, 7));
            PipeHooks.ReadFailAt = 9;
            e = RunJob("restore, read error at record 9", Ctx(CancellationToken.None), Restore);
            Expect("restore, read error: the same exception", Injected(e, PipeHooks.ReadThrown, "injected read failure at chunk 9"));
            // The workers.
            PipeHooks.WorkFailAt = 12;
            e = RunJob("backup, encode error at chunk 12", Ctx(CancellationToken.None), Backup(img2));
            Expect("backup, encode error: the same exception, no image left", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 12") && !File.Exists(img2) && !File.Exists(img2 + ".partial"));
            PipeHooks.WorkFailAt = 12;
            e = RunJob("restore, decode error at chunk 12", Ctx(CancellationToken.None), Restore);
            Expect("restore, decode error: the same exception; chunks before it written, nothing after", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 12") && PrefixOnly(dst, 12));
            PipeHooks.WorkFailAt = 12;
            e = RunJob("verify, decode error at chunk 12", Ctx(CancellationToken.None), Verify);
            Expect("verify, decode error: the same exception", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 12"));
            // The writer, while the reader is far ahead: nothing read ahead is written.
            PipeHooks.WriteFailAt = 5;
            e = RunJob("clone, write error at chunk 5", Ctx(CancellationToken.None), Clone);
            Expect("clone, write error: the same exception; chunks 0-4 written, nothing after", Injected(e, PipeHooks.WriteThrown, null) && e is DiskIOException && ((DiskIOException)e).Target && PrefixOnly(dst, 5));
            PipeHooks.WriteFailAt = 5;
            e = RunJob("backup, image write error at chunk 5", Ctx(CancellationToken.None), Backup(img2));
            Expect("backup, image write error: reported as a write of the image, no image left", e != null && e.GetType() == typeof(IOException) && e.Message.Contains("Could not write the image") &&
                   ReferenceEquals(e.InnerException, PipeHooks.WriteThrown) && e.InnerException.Message == "injected write failure at chunk 5" && !File.Exists(img2) && !File.Exists(img2 + ".partial"));
            // Several stages fail: the first in chunk order wins, the same every time.
            for (int round = 0; round < 3; round++)
            {
                PipeHooks.WorkFailAt = 3; PipeHooks.ReadFailAt = 6;
                e = RunJob("backup, encode error at 3 and read error at 6", Ctx(CancellationToken.None), Backup(img2));
                Expect("backup, encode 3 + read 6: the encode error wins (round " + (round + 1) + ")", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 3"));
                PipeHooks.WorkFailAt = 6; PipeHooks.ReadFailAt = 3;
                e = RunJob("backup, encode error at 6 and read error at 3", Ctx(CancellationToken.None), Backup(img2));
                Expect("backup, read 3 + encode 6: the read error wins (round " + (round + 1) + ")", Injected(e, PipeHooks.ReadThrown, "injected read failure at chunk 3"));
                PipeHooks.WriteFailAt = 2; PipeHooks.WorkFailAt = 4;
                e = RunJob("backup, write error at 2 and encode error at 4", Ctx(CancellationToken.None), Backup(img2));
                Expect("backup, write 2 + encode 4: the write error wins (round " + (round + 1) + ")", e != null && ReferenceEquals(e.InnerException, PipeHooks.WriteThrown) && e.InnerException.Message == "injected write failure at chunk 2");
                PipeHooks.WorkFailAt = 4; PipeHooks.ReadFailAt = 9;
                e = RunJob("restore, decode error at 4 and read error at record 9", Ctx(CancellationToken.None), Restore);
                Expect("restore, decode 4 + read 9: the decode error wins (round " + (round + 1) + ")", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 4"));
            }
        }

        /// <summary>A stage dies while another one waits for it: the job still ends (the watchdog of RunJob fails it otherwise).</summary>
        static void Deadlocks()
        {
            Exception e;
            // The writer dies while the reader waits for a free item (all of them read ahead) and the workers wait for work.
            PipeHooks.WriteDelayMs = 20; PipeHooks.WriteFailAt = 30;
            e = RunJob("backup, writer dies while the reader waits for a free item", Ctx(CancellationToken.None), Backup(img2));
            Expect("backup, writer dies: its error, nothing hangs", e != null && ReferenceEquals(e.InnerException, PipeHooks.WriteThrown) && e.InnerException.Message == "injected write failure at chunk 30");
            PipeHooks.WriteDelayMs = 20; PipeHooks.WriteFailAt = 30;
            e = RunJob("clone, writer dies while the reader waits for a free item", Ctx(CancellationToken.None), Clone);
            Expect("clone, writer dies: its error, nothing hangs", Injected(e, PipeHooks.WriteThrown, null) && e is DiskIOException && ((DiskIOException)e).Target);
            PipeHooks.WriteDelayMs = 20; PipeHooks.WriteFailAt = 30;
            e = RunJob("restore, writer dies while the reader waits for a free item", Ctx(CancellationToken.None), Restore);
            Expect("restore, writer dies: its error, nothing hangs", Injected(e, PipeHooks.WriteThrown, null) && e is DiskIOException && ((DiskIOException)e).Target);
            // The reader dies while the writer waits for its next item.
            PipeHooks.ReadDelayMs = 50; PipeHooks.ReadFailAt = 3;
            e = RunJob("backup, reader dies while the writer waits", Ctx(CancellationToken.None), Backup(img2));
            Expect("backup, reader dies: its error, nothing hangs", Injected(e, PipeHooks.ReadThrown, "injected read failure at chunk 3"));
            // A worker dies while the writer waits for its item, which comes first in the order.
            PipeHooks.WriteDelayMs = 5; PipeHooks.WorkFailAt = 0;
            e = RunJob("restore, worker dies on the first item", Ctx(CancellationToken.None), Restore);
            Expect("restore, worker dies on the first item: its error, nothing hangs", Injected(e, PipeHooks.WorkThrown, "injected work failure at chunk 0"));
        }
    }
}
#endif
