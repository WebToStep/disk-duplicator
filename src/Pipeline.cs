using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>P2: one chunk (or one record of an image) on its way through a Pipeline.</summary>
    internal sealed class PipeItem
    {
        public byte[] Buf;          // a buffer of the pool (null in an item that only carries an error)
        public long Index;          // chunk index (restore: the first chunk of a run)
        public int Len;
        public int Kind;            // what the job makes of it (backup: 0 data, 1 zero, 2 free; ...)
        public long Count;          // restore: chunks of a run
        public byte[] Rec;          // backup: the encoded record
        public RawRecord Raw;       // restore: the record to decode
        /// <summary>The stage that made this item failed with this; the consumer throws it when the item's turn comes.</summary>
        public Exception Error;
        internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);

        internal void Clear()
        {
            Index = 0; Len = 0; Kind = 0; Count = 0; Rec = null; Raw = null; Error = null;
            Done.Reset();
        }
    }

    /// <summary>
    /// P2: a bounded pipeline of three stages. One producer thread (reads the source or the image), up to N worker threads
    /// (encode or decode; none for a clone) and the consumer, which is the thread of the job itself (writes the target or the
    /// image). The consumer gets the items strictly in the order the producer posted them, each once its work is done.
    ///  - Bounded: every item comes from a pool of a fixed number of items; the producer waits for a free one, so no more than
    ///    that many chunks are read ahead, in work or waiting to be written. The queues need no other bound.
    ///  - Devices: the producer is the only thread that touches the source while the pipeline runs, the consumer the only one
    ///    that touches the target. Workers only compute. After Dispose (which stops and joins every thread) the job thread owns
    ///    both again.
    ///  - Errors: an exception of the producer or of a worker is attached to the item where it happened (the producer's to a new
    ///    item after the last one it posted) and the producer stops; the consumer throws it, the same object, when that item's
    ///    turn comes. So the error that wins is always the first in chunk order, and whatever was before it is written first.
    ///    An exception of the consumer ends the job: Dispose stops and joins the rest.
    ///  - Cancel: the consumer's waits end with OperationCanceledException as soon as the job is cancelled.
    ///  - No deadlock: only the consumer waits for the others; the producer waits for free items and the workers for work, and
    ///    both of these waits end when the pipeline is stopped.
    /// </summary>
    internal sealed class Pipeline : IDisposable
    {
        static int live;
        /// <summary>Threads of all pipelines that have not ended yet (tests: 0 once a job has returned).</summary>
        public static int LiveThreads { get { return Volatile.Read(ref live); } }

        readonly BlockingCollection<PipeItem> pool = new BlockingCollection<PipeItem>();
        readonly BlockingCollection<PipeItem> work = new BlockingCollection<PipeItem>();
        readonly BlockingCollection<PipeItem> order = new BlockingCollection<PipeItem>();
        readonly List<PipeItem> all = new List<PipeItem>();
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly CancellationToken cancel;
        readonly List<Thread> threads = new List<Thread>();
        volatile bool failed;       // an item carries an error: the producer stops
        bool disposed;

        /// <summary><paramref name="items"/> items with a buffer of <paramref name="bufSize"/> bytes each.</summary>
        public Pipeline(int items, int bufSize, CancellationToken cancel)
        {
            this.cancel = cancel;
            for (int i = 0; i < items; i++)
            {
                PipeItem it = new PipeItem();
                it.Buf = new byte[bufSize];
                all.Add(it);
                pool.Add(it);
            }
        }

        /// <summary>
        /// Starts the producer and <paramref name="workers"/> worker threads. produce posts the items in order (Rent, fill, Post)
        /// and returns when it is done or when Rent gives null; an exception it throws becomes an item of its own. work is
        /// called for every item posted with work = true, on a worker thread.
        /// </summary>
        public void Start(string name, Action produce, int workers, Action<PipeItem> body)
        {
            Spawn(name + " reader", delegate { Producer(produce); });
            for (int i = 0; i < workers; i++) Spawn(name + " worker " + (i + 1), delegate { Worker(body); });
        }

        void Spawn(string name, ThreadStart run)
        {
            Thread t = new Thread(delegate()
            {
                try { run(); }
                finally { Interlocked.Decrement(ref live); }
            });
            t.Name = name;
            t.IsBackground = true;
            Interlocked.Increment(ref live);
            threads.Add(t);
            try { t.Start(); }
            catch { Interlocked.Decrement(ref live); threads.Remove(t); throw; }
        }

        void Producer(Action produce)
        {
            try { produce(); }
            catch (Exception ex)
            {
                // Stopped by the consumer: nobody waits for anything any more. Otherwise the error takes the next place in the order.
                if (!stop.IsCancellationRequested)
                {
                    PipeItem e = new PipeItem();
                    e.Error = ex;
                    e.Done.Set();
                    failed = true;
                    order.Add(e);
                }
            }
            finally
            {
                work.CompleteAdding();
                order.CompleteAdding();
            }
        }

        void Worker(Action<PipeItem> body)
        {
            try
            {
                foreach (PipeItem it in work.GetConsumingEnumerable(stop.Token))
                {
                    try { body(it); }
                    catch (Exception ex) { it.Error = ex; failed = true; }
                    it.Done.Set();
                }
            }
            catch (OperationCanceledException) { }      // stopped
        }

        /// <summary>Producer: a free item (its buffer holds old data), or null when the pipeline stops (an error, or the consumer gave up).</summary>
        public PipeItem Rent()
        {
            if (failed || stop.IsCancellationRequested) return null;
            PipeItem it;
            try { it = pool.Take(stop.Token); }
            catch (OperationCanceledException) { return null; }
            if (failed) { pool.Add(it); return null; }
            return it;
        }

        /// <summary>Producer: the next item in order; with work it goes through a worker first.</summary>
        public void Post(PipeItem it, bool withWork)
        {
            if (!withWork) it.Done.Set();
            order.Add(it);
            if (withWork) work.Add(it);
        }

        /// <summary>
        /// Consumer: the next item in order, once its work is done; null when the producer has posted everything. Throws
        /// OperationCanceledException when the job is cancelled. An item with Error set is for the consumer to throw (Throw).
        /// </summary>
        public PipeItem Next()
        {
            PipeItem it;
            if (!order.TryTake(out it, Timeout.Infinite, cancel)) return null;
            it.Done.Wait(cancel);
            return it;
        }

        /// <summary>Consumer: the item is written; its buffer goes back to the pool.</summary>
        public void Return(PipeItem it)
        {
            if (it.Buf == null) return;
            it.Clear();
            pool.Add(it);
        }

        /// <summary>
        /// Throws the exception of another stage as it is: the same object (no AggregateException, no wrapping), its stack trace
        /// kept. Never returns; written "throw Pipeline.Rethrow(ex)" so the compiler knows.
        /// </summary>
        public static Exception Rethrow(Exception ex)
        {
            ExceptionDispatchInfo.Capture(ex).Throw();
            return ex;
        }

        /// <summary>Stops every thread of the pipeline and waits for each to end. Afterwards no thread of it touches a device.</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            stop.Cancel();
            // A thread in the middle of a read or of an encode finishes that one step, then sees the stop.
            foreach (Thread t in threads) t.Join();
            threads.Clear();
            stop.Dispose();
            pool.Dispose(); work.Dispose(); order.Dispose();
            foreach (PipeItem it in all) it.Done.Dispose();
        }
    }

#if VERIFYTEST
    /// <summary>
    /// Test builds only (P2): slow devices and failing workers for the pipeline tests. DDUP_TEST_READ_DELAY_MS: every read of
    /// the source or of the image takes this long more; DDUP_TEST_WRITE_DELAY_MS: every write of the target or of a chunk's
    /// records to the image takes this long more (both waits are exact, not rounded up to the timer tick);
    /// DDUP_TEST_WORK_FAIL = chunk index: encoding or decoding that chunk fails. The self-test sets the fields directly.
    /// </summary>
    internal static class PipeHooks
    {
        public static int ReadDelayMs = (int)Env("DDUP_TEST_READ_DELAY_MS", 0);
        public static int WriteDelayMs = (int)Env("DDUP_TEST_WRITE_DELAY_MS", 0);
        public static long WorkFailAt = Env("DDUP_TEST_WORK_FAIL", -1);
        /// <summary>Self-test: called by the writer after each chunk (restore: each item) it has written, with the chunk index.</summary>
        public static Action<long> AfterWrite;
        /// <summary>Self-test: the reader fails (SourceEndedException) before reading this chunk (restore: this record); -1 none.</summary>
        public static long ReadFailAt = -1;
        /// <summary>Self-test: the writer fails (IOException, Windows error 1117) before writing this chunk (restore: this item); -1 none.</summary>
        public static long WriteFailAt = -1;

        public static void ReadDelay() { if (ReadDelayMs > 0) Wait(ReadDelayMs); }
        public static void WriteDelay() { if (WriteDelayMs > 0) Wait(WriteDelayMs); }

        /// <summary>Self-test: the exceptions the hooks threw last, to check that the caller gets the very same object.</summary>
        public static volatile Exception ReadThrown, WorkThrown, WriteThrown;

        public static void Work(long index)
        {
            if (index != WorkFailAt) return;
            Exception e = new InvalidDataException("injected work failure at chunk " + index);
            WorkThrown = e;
            throw e;
        }

        public static void Read(long index)
        {
            if (index != ReadFailAt) return;
            Exception e = new SourceEndedException("injected read failure at chunk " + index, null);
            ReadThrown = e;
            throw e;
        }

        /// <summary>A write of the image file (backup): a plain IOException with a Windows error, as a FileStream throws.</summary>
        public static void Write(long index)
        {
            if (index != WriteFailAt) return;
            Exception e = new IOException("injected write failure at chunk " + index, unchecked((int)0x8007045D));
            WriteThrown = e;
            throw e;
        }

        /// <summary>A write of the target (clone, restore): a target error that is not "gone" (error 1117), as DiskTarget throws.</summary>
        public static void WriteTarget(long index, long offset)
        {
            if (index != WriteFailAt) return;
            Exception e = DiskIOException.Make(true, "injected target", offset, new RawIOException(1117, offset));
            WriteThrown = e;
            throw e;
        }

        public static void Written(long index)
        {
            Action<long> a = AfterWrite;
            if (a != null) a(index);
        }

        /// <summary>Waits ms milliseconds as exactly as it can: sleeps most of it, then yields until the time is up.</summary>
        static void Wait(int ms)
        {
            long end = System.Diagnostics.Stopwatch.GetTimestamp() + ms * System.Diagnostics.Stopwatch.Frequency / 1000;
            if (ms > 20) Thread.Sleep(ms - 17);
            while (System.Diagnostics.Stopwatch.GetTimestamp() < end) Thread.Yield();
        }

        static long Env(string name, long def)
        {
            long v;
            string s = Environment.GetEnvironmentVariable(name);
            return s != null && long.TryParse(s, out v) ? v : def;
        }
    }
#endif
}
