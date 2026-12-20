using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    // Bootable USB module, stage 1 (T-U14): executes a write plan of UsbPlan on a stick.
    //   IUsbDevice        what the executor needs from a disk: positional I/O, locks, the properties update, the p2 format, the p2 root
    //   UsbDiskDevice     the real disk: RawDevice on \\.\PhysicalDriveN, volume locks, WMI MSFT_Volume.Format, the p2 volume path
    //   UsbWriter         runs the steps of a plan in order, checks before each one, reports progress, honours cancellation
    //   UsbStick          what a stick holds now (ours, blank, foreign, an interrupted create or update), for the UI and the job result
    //
    // What an interruption leaves on the stick (create plan, in step order):
    //   before ZeroSector0                    nothing changed (volumes may be dismounted; Windows mounts them again on release)
    //   ZeroSector0 .. VerifyP1               LBA 0 is all zero: no partition table, Windows shows an empty disk (Blank).
    //                                         The old contents are partly overwritten. Safe and recognisable; Create again.
    //                                         T-U33: p1 and the gap are read back here, before the table: with no partition entry
    //                                         nothing can mount p1, so the check sees exactly what was written (the old order checked
    //                                         p1 after the table, and Windows had mounted p1 and written to it in between).
    //   WriteSector0 .. FormatP2              the table is ours, p1 is complete and checked, p2 has no file system (OursNoData)
    //   after FormatP2, until the job ends    the table is ours, p2 is exFAT, the marker DiskDuplicator\unfinished.txt says "create"
    //                                         (or stick.json is missing): OursIncomplete; Update or Create finishes it. The job adds the
    //                                         program in UsbWriteOptions.AfterSteps (each file read back) and removes the marker last.
    // Update plan:
    //   CheckOurs, LockDismount               nothing changed
    //   (the marker "update" is written to p2 before the first raw write)
    //   WriteP1 .. VerifyP1                   table, signature and p2 untouched. p1 is written first (T-U19): its stream is checked
    //                                         against the manifest at its end, so a bad p1 stops the update before the gap and the boot
    //                                         code change. Until VerifyP1 ends p1 (and then core.img and the boot code) are a mix of old
    //                                         and new: BIOS boot fails, UEFI boot probably too. Still recognised as ours, the marker
    //                                         says "update": OursUpdateInterrupted; Finish (an update of the system) completes it.
    //                                         p1 stays locked (LockDismount) from before the first write until the job ends, so Windows
    //                                         cannot mount it meanwhile; when the lock cannot be taken the update is refused (T-U33).
    //   after VerifyP1                        the program is added (AfterSteps), then the marker is removed: Ours

    /// <summary>
    /// T-U32: the disk and file operation of the bootable USB job that runs now, for the no-progress watchdog of the test build
    /// (usb-run). Every call is removed from the release exe by [Conditional]; only the test build records anything.
    /// </summary>
    internal static class UsbIoTrace
    {
#if VERIFYTEST
        static readonly object gate = new object();
        static string op = "";
        static long offset = -1, count, started, ended, ops, bytes;
        static bool inFlight;
#endif

        /// <summary>An operation starts: what it is, the byte offset on the disk (-1 when none) and its length.</summary>
        [Conditional("VERIFYTEST")]
        public static void Begin(string what, long off, long length)
        {
#if VERIFYTEST
            lock (gate) { op = what; offset = off; count = length; started = Stopwatch.GetTimestamp(); inFlight = true; ops++; }
#endif
        }

        /// <summary>The operation that started last has ended; moved: the bytes it read or wrote (0 for the others).</summary>
        [Conditional("VERIFYTEST")]
        public static void End(long moved)
        {
#if VERIFYTEST
            lock (gate) { inFlight = false; ended = Stopwatch.GetTimestamp(); ops++; bytes += moved; }
#endif
        }

#if VERIFYTEST
        public sealed class Snap
        {
            public string Op;
            public long Offset, Count, Ops, Bytes;
            public bool InFlight;
            /// <summary>Seconds since it started (in flight) or since it ended.</summary>
            public double Seconds;

            public override string ToString()
            {
                if (Ops == 0) return "none yet";
                return Op + (Offset >= 0 ? " offset " + Offset + " length " + Count : "") +
                       (InFlight ? ", still running after " : ", ended ") + Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                       (InFlight ? " s" : " s ago");
            }
        }

        public static Snap Take()
        {
            Snap s = new Snap();
            lock (gate)
            {
                s.Op = op; s.Offset = offset; s.Count = count; s.Ops = ops; s.Bytes = bytes; s.InFlight = inFlight;
                long since = inFlight ? started : ended;
                s.Seconds = ops == 0 ? 0 : (Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency;
            }
            return s;
        }
#endif
    }

    /// <summary>An error of the writer with a stable code. The message is localized.</summary>
    internal sealed class UsbWriteException : IOException
    {
        /// <summary>identity, sector, size, ours, changed, head, rawsize, p1, verify, readback, invariant, beyond, nop2, volume, format,
        /// copy, eligibility, disk, reparse, p2fs, unfinished, program, lock (T-U33: p1 of an update could not be locked).</summary>
        public readonly string Code;

        public UsbWriteException(string code, string message) : base(message) { Code = code; }
        public UsbWriteException(string code, string message, Exception inner) : base(message, inner) { Code = code; }
    }

    /// <summary>
    /// The root folder of the data partition, for copying files. On a real stick it is the volume path \\?\Volume{guid}\ (T-U19: no
    /// drive letter is needed or assigned); files there are used through UsbFs only.
    /// </summary>
    internal sealed class UsbP2Root
    {
        public readonly string Path;
        /// <summary>The file system Windows reports for the volume ("exFAT" on a stick made by this program), "" when unknown.</summary>
        public readonly string FileSystem;

        public UsbP2Root(string path, string fileSystem) { Path = path; FileSystem = fileSystem ?? ""; }

        public bool IsExFat { get { return string.Equals(FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase); } }
    }

    /// <summary>What the executor needs from the stick. Offsets and lengths are bytes; all I/O is sector-aligned.</summary>
    internal interface IUsbDevice : IDisposable
    {
        string Title { get; }
        /// <summary>Length in bytes.</summary>
        long Length { get; }
        int SectorSize { get; }
        Action<string> Log { get; set; }
        /// <summary>Throws UsbWriteException "identity" when the device is no longer the disk the user chose.</summary>
        void CheckIdentity();
        void ReadAt(long offset, byte[] buf, int bufOffset, int count);
        void WriteAt(long offset, byte[] buf, int bufOffset, int count);
        void Flush();
        /// <summary>
        /// Locks and dismounts every volume that overlaps [offset, offset + length) and keeps it so. Returns how many; notLocked: how
        /// many of them were dismounted without a lock (Windows may mount those again at any time).
        /// </summary>
        int LockDismount(long offset, long length, out int notLocked);
        /// <summary>Waits up to waitMs for the volume that covers exactly [offset, offset + length), then locks and dismounts it. False when there is none or it cannot be locked.</summary>
        bool HoldVolume(long offset, long length, int waitMs, CancellationToken cancel);
        /// <summary>Releases every lock taken so far.</summary>
        void ReleaseLocks();
        /// <summary>IOCTL_DISK_UPDATE_PROPERTIES: Windows reads the partition table again.</summary>
        void UpdateProperties();
        /// <summary>Formats the volume that covers exactly [offset, offset + length) as exFAT with the label.</summary>
        void FormatP2(long offset, long length, string label, CancellationToken cancel);
        /// <summary>The root folder of the volume that covers exactly [offset, offset + length). Throws "nop2" when there is none.</summary>
        UsbP2Root OpenP2Root(long offset, long length, CancellationToken cancel);
    }

    internal sealed class UsbWriteOptions
    {
        public CancellationToken Cancel;
        public Action<string> Log;
        /// <summary>A step begins (called before the checks of the step).</summary>
        public Action<UsbPlan.Step> StepStarted;
        /// <summary>A step completed.</summary>
        public Action<UsbPlan.Step> StepDone;
        /// <summary>Bytes done and bytes in all of the running step (WriteP1, VerifyP1). A few times a second.</summary>
        public Action<UsbPlan.Step, long, long> Progress;
        /// <summary>Called once, after every check and right before the first write of the plan (the update writes its marker here).</summary>
        public Action BeforeFirstWrite;
        /// <summary>Called right before VerifyP1 (the self-test damages the stick here).</summary>
        public Action BeforeVerify;
        /// <summary>T-U33: called after the last step of the plan, with the locks still held (the job adds the program to p2 here).</summary>
        public Action AfterSteps;
    }

    /// <summary>The checked bytes and files of a system image, ready to be written.</summary>
    internal sealed class UsbSource
    {
        public byte[] Head;
        public UsbManifest Manifest;
        /// <summary>The image set, with head.bin and p1.img.gz held open (UsbImageSet.Held); p1 is read from its handle.</summary>
        public UsbImageSet Set;

        /// <summary>
        /// Reads head.bin again through its held handle and compares its length and SHA-256 with the manifest: from here on only these
        /// bytes in memory are written. Also checks the boot code (UsbPlan.HeadProblem) and that the unpacked p1 has the size of
        /// partition 1. A set that is not held yet is held (and checked) first. Throws "head" or "rawsize".
        /// </summary>
        public static UsbSource Load(UsbImageSet set)
        {
            if (set == null || set.Manifest == null) throw new ArgumentNullException("set");
            UsbSource s = new UsbSource();
            s.Manifest = set.Manifest; s.Set = set;
            byte[] head;
            try
            {
                if (!set.Held) UsbFetch.Hold(null, set, !set.IsTemporary);
                if (set.Manifest.Head.Size != UsbPlan.HeadBytes) throw new UsbWriteException("head", L.T("usb.write.err.head"));
                head = UsbFetch.ReadHead(set);
                if (head == null) throw new UsbWriteException("head", L.T("usb.write.err.head"));
            }
            catch (UsbWriteException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { throw new UsbWriteException("head", L.T("usb.write.err.head"), ex); }
            if (head.Length != set.Manifest.Head.Size || !string.Equals(UsbFetch.Sha256Hex(head), set.Manifest.Head.Sha256, StringComparison.Ordinal))
                throw new UsbWriteException("head", L.T("usb.write.err.head"));
            string hp = UsbPlan.HeadProblem(head);
            if (hp != null) throw new UsbWriteException("head", hp);
            long want = UsbWriter.P1Length(UsbPlan.P1Bytes);
            if (set.Manifest.P1 == null || set.Manifest.P1.RawSize != want) throw new UsbWriteException("rawsize", L.F("usb.write.err.rawsize", set.Manifest.P1 == null ? 0 : set.Manifest.P1.RawSize, want));
            s.Head = head;
            return s;
        }
    }

    internal static class UsbWriter
    {
        /// <summary>Bytes per read and write of p1 (a multiple of every sector size).</summary>
        public const int Chunk = 1 << 20;

#if VERIFYTEST
        /// <summary>
        /// Test builds only: when above zero, p1 is this many bytes instead of 2 GiB in WriteP1, VerifyP1 and UsbSource.Load (the
        /// manifest of the test image then describes a raw image of this size). The plan, its checks and every code path stay the same;
        /// only the loop bound changes. Lets the self-test run many scenarios without a 2 GiB pass each.
        /// </summary>
        public static long TestP1Bytes;
#endif

        /// <summary>The bytes of p1 that are written and read back: the length of the plan step (2 GiB), or the test override.</summary>
        public static long P1Length(long planLength)
        {
#if VERIFYTEST
            if (TestP1Bytes > 0) return TestP1Bytes;
#endif
            return planLength;
        }

        static void Say(UsbWriteOptions o, string text) { if (o.Log != null) o.Log(text); }

        /// <summary>SHA-256 through CNG when available (several times faster than SHA256Managed on .NET 4), else the default one.</summary>
        public static HashAlgorithm NewSha256()
        {
            try { return NewCng(); }
            catch (Exception) { return SHA256.Create(); }
        }

        static HashAlgorithm NewCng() { return new SHA256Cng(); }

        sealed class Run
        {
            public IUsbDevice Dev;
            public UsbPlan.WritePlan Plan;
            public UsbSource Src;
            public uint Signature;
            public UsbWriteOptions O;
            public byte[] Seen0;                // sector 0 as CheckOurs read it (update)
            public bool Wrote, Checked;
        }

        /// <summary>
        /// Executes the plan on the device. Before anything: the plan's invariants, the sector size, the plan's disk size against the
        /// device, and head.bin read again against the manifest (UsbSource.Load). Before each step: UsbPlan.CheckInvariants and the bounds
        /// of the step. Before the first write: the identity of the device (DiskIdentity). Cancellation (OperationCanceledException) is
        /// honoured between steps and inside the long ones, chunk by chunk. After an update: IOCTL_DISK_UPDATE_PROPERTIES.
        /// diskSignature is used by WriteSector0 (create) only.
        /// </summary>
        public static void Execute(IUsbDevice dev, UsbPlan.WritePlan plan, UsbImageSet image, uint diskSignature, UsbWriteOptions o)
        {
            if (dev == null) throw new ArgumentNullException("dev");
            if (o == null) o = new UsbWriteOptions();
            string bad = UsbPlan.CheckInvariants(plan);
            if (bad != null) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", bad));
            if (dev.SectorSize != UsbPlan.Sector) throw new UsbWriteException("sector", L.F("usb.write.err.sector", dev.Title, dev.SectorSize));
            long total = dev.Length / UsbPlan.Sector;
            if (plan.Create ? plan.DiskBytes != total * UsbPlan.Sector : plan.DiskBytes > total * UsbPlan.Sector)
                throw new UsbWriteException("size", L.T("usb.write.err.size"));
            o.Cancel.ThrowIfCancellationRequested();

            Run r = new Run();
            r.Dev = dev; r.Plan = plan; r.O = o; r.Signature = diskSignature;
            r.Src = UsbSource.Load(image);      // head.bin hashed again just before it is used; refused before any write

            foreach (UsbPlan.Step s in plan.Steps)
            {
                o.Cancel.ThrowIfCancellationRequested();
                bad = UsbPlan.CheckInvariants(plan);
                if (bad != null) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", bad));
                if (s.Writes && s.End > total * UsbPlan.Sector) throw new UsbWriteException("beyond", L.F("usb.write.err.beyond", s.Kind));
                if (s.Kind == UsbPlan.StepKind.VerifyP1 && o.BeforeVerify != null)
                {
                    o.BeforeVerify();
                    o.Cancel.ThrowIfCancellationRequested();
                }
                if (o.StepStarted != null) o.StepStarted(s);
                // The stick must still be the one the user chose before anything on it changes (a dismount included).
                if ((s.Writes || s.Kind == UsbPlan.StepKind.LockDismount) && !r.Checked) { dev.CheckIdentity(); r.Checked = true; }
                if (s.Writes && !r.Wrote)
                {
                    dev.CheckIdentity();
                    if (o.BeforeFirstWrite != null) o.BeforeFirstWrite();
                    o.Cancel.ThrowIfCancellationRequested();
                    r.Wrote = true;
                }
                Do(r, s);
                if (o.StepDone != null) o.StepDone(s);
            }
            if (o.AfterSteps != null)
            {
                o.Cancel.ThrowIfCancellationRequested();
                o.AfterSteps();
            }
            if (!plan.Create)
            {
                dev.UpdateProperties();         // harmless: the table did not change
                Say(o, L.T("usb.write.log.props"));
            }
        }

        static void Do(Run r, UsbPlan.Step s)
        {
            IUsbDevice dev = r.Dev;
            UsbWriteOptions o = r.O;
            switch (s.Kind)
            {
                case UsbPlan.StepKind.CheckOurs:
                    {
                        dev.CheckIdentity();
                        byte[] s0 = ReadSector0(dev);
                        UsbPlan.StickInfo si = UsbPlan.ParseSector0(s0, dev.Length / UsbPlan.Sector);
                        if (!si.Ours) throw new UsbWriteException("ours", L.F("usb.write.err.notours", si.Reason));
                        if (si.P2Lba != UsbPlan.P2Lba || si.P2Sectors != r.Plan.P2Sectors) throw new UsbWriteException("ours", L.F("usb.write.err.notours", L.T("usb.write.err.tablediff")));
                        r.Seen0 = s0;
                        break;
                    }
                case UsbPlan.StepKind.LockDismount:
                    {
                        int notLocked;
                        int n = dev.LockDismount(s.Offset, s.Length, out notLocked);
                        Say(o, L.F("usb.write.log.lock", n));
                        // T-U33: an update writes p1 under its table, which stays in place: a p1 volume dismounted without a lock can be
                        // mounted again by Windows during the write or before the check. Refused while nothing has been written yet.
                        if (!r.Plan.Create && notLocked > 0) throw new UsbWriteException("lock", L.T("usb.write.err.p1lock"));
                        break;
                    }
                case UsbPlan.StepKind.ZeroSector0:
                    dev.WriteAt(0, new byte[UsbPlan.Sector], 0, UsbPlan.Sector);
                    dev.Flush();
                    Say(o, L.T("usb.write.log.zero"));
                    break;
                case UsbPlan.StepKind.WriteP1:
                    WriteP1(r, s);
                    break;
                case UsbPlan.StepKind.WriteHeadGap:
                    if (s.SourceOffset != UsbPlan.Sector || s.Length != r.Src.Head.Length - UsbPlan.Sector) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", s.ToString()));
                    Say(o, L.T("usb.write.log.gap"));
                    dev.WriteAt(s.Offset, r.Src.Head, (int)s.SourceOffset, (int)s.Length);
                    dev.Flush();
                    break;
                case UsbPlan.StepKind.WriteBootCode:
                    WriteBootCode(r, s);
                    break;
                case UsbPlan.StepKind.WriteSector0:
                    {
                        byte[] s0 = UsbPlan.BuildSector0(r.Src.Head, r.Signature, r.Plan.DiskBytes / UsbPlan.Sector);
                        UsbPlan.StickInfo si = UsbPlan.ParseSector0(s0, dev.Length / UsbPlan.Sector);
                        if (!si.Ours || si.P2Sectors != r.Plan.P2Sectors) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", "sector 0 does not describe the plan"));
                        Say(o, L.T("usb.write.log.table"));
                        dev.WriteAt(0, s0, 0, UsbPlan.Sector);
                        dev.Flush();
                        if (!Same(ReadSector0(dev), s0, 0, UsbPlan.Sector)) throw new UsbWriteException("readback", L.T("usb.write.err.readback"));
                        break;
                    }
                case UsbPlan.StepKind.UpdateProperties:
                    dev.UpdateProperties();
                    Say(o, L.T("usb.write.log.props"));
                    if (r.Plan.Create)
                    {
                        // The volumes of the old layout are gone. p1 was read back before the table (T-U33), so what Windows may write
                        // there once it mounts the new volume (FSInfo, System Volume Information) no longer matters to the check. The
                        // volume is still held while the job runs (Windows touches it less), but a failure to hold it is only logged.
                        dev.ReleaseLocks();
                        bool held = dev.HoldVolume(UsbPlan.P1Offset, UsbPlan.P1Bytes, 15000, o.Cancel);
                        Say(o, L.T(held ? "usb.write.log.hold" : "usb.write.log.holdfail"));
                    }
                    break;
                case UsbPlan.StepKind.FormatP2:
                    if (s.Offset != UsbPlan.P2Offset || s.Length != r.Plan.P2Sectors * UsbPlan.Sector) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", s.ToString()));
                    dev.CheckIdentity();
                    Say(o, L.T("usb.write.log.format"));
                    dev.FormatP2(s.Offset, s.Length, UsbPlan.DataLabel, o.Cancel);
                    Say(o, L.T("usb.write.log.formatted"));
                    break;
                case UsbPlan.StepKind.VerifyP1:
                    VerifyP1(r, s);
                    break;
                default:
                    throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", s.Kind.ToString()));
            }
        }

        static byte[] ReadSector0(IUsbDevice dev)
        {
            byte[] b = new byte[UsbPlan.Sector];
            dev.ReadAt(0, b, 0, b.Length);
            return b;
        }

        static bool Same(byte[] a, byte[] b, int from, int count)
        {
            for (int i = from; i < from + count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>Fills buf with count bytes from the stream; fewer only at its end.</summary>
        static int ReadFull(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) break;
                got += n;
            }
            return got;
        }

        static void WriteP1(Run r, UsbPlan.Step s)
        {
            long len = P1Length(s.Length);
            UsbWriteOptions o = r.O;
            Say(o, L.F("usb.write.log.p1", Fmt.Size(len)));
            byte[] buf = new byte[Chunk];
            using (UsbFetch.RawStream rs = UsbFetch.OpenRaw(r.Src.Set))
            {
                long done = 0;
                Stopwatch tick = Stopwatch.StartNew();
                while (done < len)
                {
                    o.Cancel.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(buf.Length, len - done);
                    UsbIoTrace.Begin("read of the image p1.img.gz (unpacked offset)", done, want);
                    int got;
                    try { got = ReadFull(rs, buf, want); }
                    finally { UsbIoTrace.End(0); }
                    if (got < want) throw new UsbWriteException("p1", L.T("usb.write.err.p1short"));
                    r.Dev.WriteAt(s.Offset + done, buf, 0, want);
                    done += want;
                    if (o.Progress != null && (tick.ElapsedMilliseconds >= 100 || done == len)) { tick.Restart(); o.Progress(s, done, len); }
                }
                // The stream must end exactly here; its last read compares the size and the SHA-256 of all the raw bytes with the
                // manifest and throws UsbFetchException "raw" when they differ.
                UsbIoTrace.Begin("end of the image p1.img.gz", len, 0);
                int extra;
                try { extra = rs.Read(buf, 0, buf.Length); }
                finally { UsbIoTrace.End(0); }
                if (extra != 0 || !rs.Verified) throw new UsbWriteException("p1", L.T("usb.fetch.err.raw"));
            }
            r.Dev.Flush();
        }

        static void WriteBootCode(Run r, UsbPlan.Step s)
        {
            if (s.Offset != 0 || s.Length != UsbPlan.BootCodeBytes || s.SourceOffset != 0) throw new UsbWriteException("invariant", L.F("usb.write.err.invariant", s.ToString()));
            // A partial-sector write: sector 0 is read, checked to be still ours and unchanged since CheckOurs, patched in bytes 0..439,
            // and written back whole. Bytes 440..511 (signature, table, 55 AA) are the ones just read.
            byte[] s0 = ReadSector0(r.Dev);
            UsbPlan.StickInfo si = UsbPlan.ParseSector0(s0, r.Dev.Length / UsbPlan.Sector);
            if (!si.Ours) throw new UsbWriteException("ours", L.F("usb.write.err.notours", si.Reason));
            if (r.Seen0 == null || !Same(s0, r.Seen0, UsbPlan.BootCodeBytes, UsbPlan.Sector - UsbPlan.BootCodeBytes))
                throw new UsbWriteException("changed", L.T("usb.write.err.changed"));
            byte[] tail = new byte[UsbPlan.Sector - UsbPlan.BootCodeBytes];
            Array.Copy(s0, UsbPlan.BootCodeBytes, tail, 0, tail.Length);
            Array.Copy(r.Src.Head, 0, s0, 0, UsbPlan.BootCodeBytes);
            Say(r.O, L.T("usb.write.log.bootcode"));
            r.Dev.WriteAt(0, s0, 0, UsbPlan.Sector);
            r.Dev.Flush();
            byte[] back = ReadSector0(r.Dev);
            if (!Same(back, s0, 0, UsbPlan.Sector)) throw new UsbWriteException("readback", L.T("usb.write.err.readback"));
        }

        /// <summary>
        /// Reads p1 back and compares its SHA-256 with the manifest; T-U33: also LBA 1..2047 (core.img) against head[512..], which
        /// nothing else reads back. Create: runs before the partition table is written, so nothing can have mounted p1.
        /// </summary>
        static void VerifyP1(Run r, UsbPlan.Step s)
        {
            long len = P1Length(s.Length);
            UsbWriteOptions o = r.O;
            Say(o, L.F("usb.write.log.verify", Fmt.Size(len)));
            byte[] gap = new byte[UsbPlan.HeadBytes - UsbPlan.Sector];
            r.Dev.ReadAt(UsbPlan.Sector, gap, 0, gap.Length);
            bool gapOk = r.Src.Head.Length == UsbPlan.HeadBytes;
            for (int i = 0; gapOk && i < gap.Length; i++) gapOk = gap[i] == r.Src.Head[UsbPlan.Sector + i];
            if (!gapOk) throw new UsbWriteException("verify", L.T("usb.write.err.verify"));
            byte[] buf = new byte[Chunk];
            string got;
            using (HashAlgorithm sha = NewSha256())
            {
                long done = 0;
                Stopwatch tick = Stopwatch.StartNew();
                while (done < len)
                {
                    o.Cancel.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(buf.Length, len - done);
                    r.Dev.ReadAt(s.Offset + done, buf, 0, n);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if (o.Progress != null && (tick.ElapsedMilliseconds >= 100 || done == len)) { tick.Restart(); o.Progress(s, done, len); }
                }
                sha.TransformFinalBlock(buf, 0, 0);
                got = UsbFetch.Hex(sha.Hash);
            }
            if (!string.Equals(got, r.Src.Manifest.P1.RawSha256, StringComparison.Ordinal)) throw new UsbWriteException("verify", L.T("usb.write.err.verify"));
            Say(o, L.T("usb.write.log.verified"));
        }

        /// <summary>The refusal when the disk behind a handle is not the one that was chosen (the texts of DiskIdentity).</summary>
        public static UsbWriteException IdentityError(int number, DiskInfo now)
        {
            return new UsbWriteException("identity", DiskIdentity.ChangedMessage(number, now));
        }
    }

    // ---------------------------------------------------------------------------------------------------------- what a stick holds

    internal enum UsbStickState
    {
        /// <summary>Job results only: nothing on the stick was changed.</summary>
        Unchanged,
        /// <summary>Sector 0 could not be read.</summary>
        Unknown,
        /// <summary>Sector 0 is all zero: no partition table (a create stopped before the table was written, or a new disk).</summary>
        Blank,
        /// <summary>Another layout or data: creating a stick erases it.</summary>
        Foreign,
        /// <summary>A stick made by this program, its data partition checked; update offered.</summary>
        Ours,
        /// <summary>Our table, but p2 has no file system, or not exFAT (a create stopped before or during the format, or p2 was formatted again).</summary>
        OursNoData,
        /// <summary>Our table and p2, but the create did not finish (marker "create", or no stick.json): Finish completes it.</summary>
        OursIncomplete,
        /// <summary>An update of the system stopped between the first write and the end of the check: Finish completes it.</summary>
        OursUpdateInterrupted,
        /// <summary>T-U19: our table, but p2 could not be looked at (not visible, not readable): it may be unfinished; Finish is recommended.</summary>
        OursUnchecked,
        /// <summary>T-U19: an update of the program files stopped half way (marker "program"); the system is intact. Update the program again.</summary>
        OursProgramIncomplete,
    }

    internal sealed class UsbStickInfo
    {
        public UsbStickState State;
        /// <summary>The parsed sector 0 (null when it could not be read).</summary>
        public UsbPlan.StickInfo Sector0;
        /// <summary>From DiskDuplicator\stick.json on p2, when it could be read; otherwise null.</summary>
        public string Base, App, Lang, Created;
        /// <summary>The root folder of p2 that was looked at (a volume path on a real stick), or null.</summary>
        public string P2Root;

        /// <summary>An update of the system (Update or Finish) is possible: the table is ours and p2 holds our file system or could not be looked at.</summary>
        public bool CanUpdate
        {
            get
            {
                return State == UsbStickState.Ours || State == UsbStickState.OursIncomplete || State == UsbStickState.OursUpdateInterrupted ||
                       State == UsbStickState.OursUnchecked || State == UsbStickState.OursProgramIncomplete;
            }
        }

        /// <summary>Only the program files may be updated: the system on the stick is complete (no unfinished create or update).</summary>
        public bool CanUpdateProgram { get { return State == UsbStickState.Ours || State == UsbStickState.OursProgramIncomplete; } }

        /// <summary>A localized explanation of the state, for the UI.</summary>
        public string Text { get { return UsbStick.StateText(State); } }
    }

    internal static class UsbStick
    {
        public const string Folder = "DiskDuplicator";
        public const string StickJson = "stick.json";
        /// <summary>DiskDuplicator\unfinished.txt on p2: "create", "update" or "program" while that job runs; removed when it succeeds.</summary>
        public const string Marker = "unfinished.txt";
        /// <summary>T-U19: the marker and stick.json are read only up to this size; a longer file counts as not valid.</summary>
        public const int MaxSmallFile = 4096;

        public static string StateText(UsbStickState s)
        {
            switch (s)
            {
                case UsbStickState.Unchanged: return L.T("usb.write.state.unchanged");
                case UsbStickState.Blank: return L.T("usb.write.state.blank");
                case UsbStickState.Foreign: return L.T("usb.write.state.foreign");
                case UsbStickState.Ours: return L.T("usb.write.state.ours");
                case UsbStickState.OursNoData: return L.T("usb.write.state.nodata");
                case UsbStickState.OursIncomplete: return L.T("usb.write.state.incomplete");
                case UsbStickState.OursUpdateInterrupted: return L.T("usb.write.state.updateinterrupted");
                case UsbStickState.OursUnchecked: return L.T("usb.write.state.unchecked");
                case UsbStickState.OursProgramIncomplete: return L.T("usb.write.state.programincomplete");
                default: return L.T("usb.write.state.unknown");
            }
        }

        /// <summary>
        /// The state from sector 0 and, when the caller can see it, the root folder of p2. p2Root null: p2Formatted false means p2 holds
        /// no file system (OursNoData); otherwise p2 could not be looked at (OursUnchecked, never Ours). With a root, the marker and
        /// stick.json are read without following links and at most 4 KB each; when they cannot be read, the state is OursUnchecked.
        /// </summary>
        public static UsbStickInfo Inspect(byte[] sector0, long totalSectors, string p2Root, bool? p2Formatted)
        {
            UsbStickInfo r = new UsbStickInfo();
            if (sector0 == null || sector0.Length < UsbPlan.Sector) { r.State = UsbStickState.Unknown; return r; }
            bool zero = true;
            for (int i = 0; i < UsbPlan.Sector; i++) if (sector0[i] != 0) { zero = false; break; }
            if (zero) { r.State = UsbStickState.Blank; return r; }
            r.Sector0 = UsbPlan.ParseSector0(sector0, totalSectors);
            if (!r.Sector0.Ours) { r.State = UsbStickState.Foreign; return r; }
            if (string.IsNullOrEmpty(p2Root))
            {
                r.State = p2Formatted.HasValue && !p2Formatted.Value ? UsbStickState.OursNoData : UsbStickState.OursUnchecked;
                return r;
            }
            r.P2Root = p2Root;
            InspectP2(p2Root, r);
            return r;
        }

        /// <summary>Sets the state of a stick whose table is ours from the marker and stick.json under p2Root.</summary>
        static void InspectP2(string p2Root, UsbStickInfo r)
        {
            string marker;
            string dir = UsbFs.Join(p2Root, Folder);
            if (!TryReadMarker(dir, out marker) || !TryReadStickJson(UsbFs.Join(dir, StickJson), r))
            {
                r.Base = null; r.App = null; r.Lang = null; r.Created = null;
                r.State = UsbStickState.OursUnchecked;
                return;
            }
            if (marker == "update") r.State = UsbStickState.OursUpdateInterrupted;
            else if (marker == "program" && r.Base != null) r.State = UsbStickState.OursProgramIncomplete;
            else if (marker != null || r.Base == null) r.State = UsbStickState.OursIncomplete;
            else r.State = UsbStickState.Ours;
        }

        /// <summary>The state of an opened device (sector 0 read from it) with the root folder of p2, if known.</summary>
        public static UsbStickInfo Inspect(IUsbDevice dev, string p2Root, bool? p2Formatted)
        {
            byte[] s0 = new byte[UsbPlan.Sector];
            try { dev.ReadAt(0, s0, 0, s0.Length); }
            catch (Exception) { return Inspect(null, 0, null, null); }
            return Inspect(s0, dev.Length / UsbPlan.Sector, p2Root, p2Formatted);
        }

        /// <summary>
        /// For the UI: reads sector 0 of a disk (read-only; needs the rights the program runs with) and looks at p2 through its volume
        /// path \\?\Volume{guid}\ (T-U19: no drive letter is needed, and none is assigned). The volume is the one that is exactly p2 of
        /// this disk. p2 not visible or not readable: OursUnchecked; no file system: OursNoData; a file system other than exFAT:
        /// OursNoData (it is not the data partition this program made).
        /// </summary>
        public static UsbStickInfo Inspect(DiskInfo d)
        {
            byte[] s0 = new byte[UsbPlan.Sector];
            long total;
            try
            {
                using (RawDevice dev = RawDevice.OpenRead(@"\\.\PhysicalDrive" + d.Number))
                {
                    dev.ReadAt(0, s0, 0, s0.Length);
                    total = dev.Length / UsbPlan.Sector;
                }
            }
            catch (Exception) { return Inspect(null, 0, null, null); }
            UsbPlan.StickInfo si = UsbPlan.ParseSector0(s0, total);
            if (!si.Ours) return Inspect(s0, total, null, null);
            long off = si.P2Lba * UsbPlan.Sector, len = si.P2Sectors * UsbPlan.Sector;
            UsbVolume v = null;
            try { v = UsbVolumes.Exact(d.Number, off, len); }
            catch (Exception) { }
            if (v == null)
            {
                bool? formatted = null;
                foreach (VolumeInfo vi in d.Volumes)
                    if (vi.DiskNumber == d.Number && vi.Offset == off) formatted = (vi.FileSystem ?? "").Length > 0;
                return Inspect(s0, total, null, formatted == false ? (bool?)false : null);
            }
            int err;
            string fs = UsbFs.FileSystem(v.Name, out err);
            if (fs == null) return Inspect(s0, total, null, err == Native.ERROR_UNRECOGNIZED_VOLUME ? (bool?)false : null);
            if (!string.Equals(fs, "exFAT", StringComparison.OrdinalIgnoreCase)) return Inspect(s0, total, null, false);
            return Inspect(s0, total, v.Name, true);
        }

        /// <summary>
        /// The first line of DiskDuplicator\unfinished.txt: null when there is no marker ("create" when it is empty or too long).
        /// False when it could not be read (an I/O error, or a link in its place).
        /// </summary>
        public static bool TryReadMarker(string dir, out string marker)
        {
            marker = null;
            try
            {
                if (!UsbFs.Exists(dir)) return true;
                bool tooBig;
                byte[] b = UsbFs.ReadSmall(UsbFs.Join(dir, Marker), MaxSmallFile, out tooBig);
                if (tooBig) { marker = "create"; return true; }
                if (b == null) return true;
                string t = Encoding.ASCII.GetString(b).Trim();
                int nl = t.IndexOfAny(new char[] { '\r', '\n' });
                if (nl >= 0) t = t.Substring(0, nl).Trim();
                marker = t.Length > 0 ? t : "create";
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Fills Base, App, Lang and Created from stick.json; leaves them null when the file is missing, longer than 4 KB, unreadable or not valid.</summary>
        public static void ReadStickJson(string path, UsbStickInfo r)
        {
            if (!TryReadStickJson(path, r)) { r.Base = null; r.App = null; r.Lang = null; r.Created = null; }
        }

        /// <summary>As ReadStickJson; false when the file could not be read at all (an I/O error, or a link in its place).</summary>
        static bool TryReadStickJson(string path, UsbStickInfo r)
        {
            r.Base = null; r.App = null; r.Lang = null; r.Created = null;
            byte[] b;
            try
            {
                bool tooBig;
                string dir = path.Substring(0, path.TrimEnd('\\').LastIndexOf('\\'));
                if (!UsbFs.Exists(dir)) return true;
                b = UsbFs.ReadSmall(path, MaxSmallFile, out tooBig);
            }
            catch (Exception) { return false; }
            if (b == null) return true;
            try
            {
                string json = new UTF8Encoding(false).GetString(b).TrimStart('\uFEFF');
                System.Web.Script.Serialization.JavaScriptSerializer js = new System.Web.Script.Serialization.JavaScriptSerializer();
                js.RecursionLimit = 8;
                Dictionary<string, object> d = js.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return true;
                object v;
                r.Base = d.TryGetValue("base", out v) ? (v as string ?? "") : "";
                r.App = d.TryGetValue("app", out v) ? v as string : null;
                r.Lang = d.TryGetValue("lang", out v) ? v as string : null;
                r.Created = d.TryGetValue("created", out v) ? v as string : null;
            }
            catch (Exception) { r.Base = null; r.App = null; r.Lang = null; r.Created = null; }
            return true;
        }
    }

    // ---------------------------------------------------------------------------------------------------------- the real disk

    /// <summary>A volume extent on one disk.</summary>
    internal sealed class UsbVolume
    {
        public string Name;         // \\?\Volume{guid}\
        public long Offset, Length;
        public int Extents;         // extents of the whole volume (1 for a plain partition)
        public string Letters = ""; // "E:" or mount points, space separated
    }

    internal static class UsbVolumes
    {
        /// <summary>Every volume extent on the disk (FindFirstVolumeW, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS). Read-only queries.</summary>
        public static List<UsbVolume> OnDisk(int disk)
        {
            UsbIoTrace.Begin("volume list (FindFirstVolume, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS)", -1, 0);
            try { return OnDiskNow(disk); }
            finally { UsbIoTrace.End(0); }
        }

        static List<UsbVolume> OnDiskNow(int disk)
        {
            List<UsbVolume> list = new List<UsbVolume>();
            StringBuilder name = new StringBuilder(260);
            IntPtr find = Native.FindFirstVolumeW(name, name.Capacity);
            if (find == new IntPtr(-1)) return list;
            try
            {
                do
                {
                    string vol = name.ToString();
                    byte[] ext = new byte[8 + 24 * 16];
                    bool ok;
                    using (SafeFileHandle h = Native.CreateFileW(vol.TrimEnd('\\'), 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                        ok = !h.IsInvalid && Native.IoctlOut(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, ext);
                    if (!ok) continue;
                    int count = BitConverter.ToInt32(ext, 0);
                    if (count < 1 || count > 16) continue;
                    for (int i = 0; i < count; i++)
                    {
                        if (BitConverter.ToInt32(ext, 8 + i * 24) != disk) continue;
                        UsbVolume v = new UsbVolume();
                        v.Name = vol;
                        v.Offset = BitConverter.ToInt64(ext, 8 + i * 24 + 8);
                        v.Length = BitConverter.ToInt64(ext, 8 + i * 24 + 16);
                        v.Extents = count;
                        v.Letters = Letters(vol);
                        list.Add(v);
                    }
                }
                while (Native.FindNextVolumeW(find, name, name.Capacity));
            }
            finally { Native.FindVolumeClose(find); }
            return list;
        }

        public static string Letters(string vol)
        {
            char[] paths = new char[1024];
            int len;
            if (!Native.GetVolumePathNamesForVolumeNameW(vol, paths, paths.Length, out len)) return "";
            string s = "";
            foreach (string p in new string(paths, 0, Math.Max(0, Math.Min(len, paths.Length))).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                s += (s.Length > 0 ? " " : "") + p.TrimEnd('\\');
            return s;
        }

        /// <summary>The volume that is exactly one partition [offset, offset + length) of the disk, or null.</summary>
        public static UsbVolume Exact(int disk, long offset, long length)
        {
            foreach (UsbVolume v in OnDisk(disk))
                if (v.Offset == offset && v.Length == length && v.Extents == 1) return v;
            return null;
        }

        /// <summary>Waits up to ms for Exact to find the volume (Windows creates it a moment after the partition table is read).</summary>
        public static UsbVolume Wait(int disk, long offset, long length, int ms, CancellationToken cancel)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                UsbVolume v = Exact(disk, offset, length);
                if (v != null || sw.ElapsedMilliseconds >= ms) return v;
                if (cancel.WaitHandle.WaitOne(300)) cancel.ThrowIfCancellationRequested();
            }
        }

        public static bool SameName(string a, string b)
        {
            return a != null && b != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The stick as a physical disk. Opening changes nothing: the handle is opened and the disk behind it is checked against the
    /// identity the user confirmed (DiskIdentity.MatchesHandle, as DiskTarget.OpenDisk) and against its number
    /// (IOCTL_STORAGE_GET_DEVICE_NUMBER), and must have 512-byte sectors. The same checks run again in CheckIdentity.
    /// </summary>
    internal sealed class UsbDiskDevice : IUsbDevice
    {
        RawDevice dev;
        readonly int number;
        readonly DiskIdentity expected;
        readonly List<SafeFileHandle> locks = new List<SafeFileHandle>();
        string title;

        public Action<string> Log { get; set; }
        public string Title { get { return title; } }
        public long Length { get { return dev.Length; } }
        public int SectorSize { get { return dev.SectorSize; } }

        UsbDiskDevice(int number, DiskIdentity expected) { this.number = number; this.expected = expected; }

        public static UsbDiskDevice Open(DiskInfo d, DiskIdentity expected)
        {
            if (d == null) throw new ArgumentNullException("d");
            if (expected == null) throw new UsbWriteException("identity", DiskIdentity.ChangedMessage(d.Number, null));
            UsbDiskDevice u = new UsbDiskDevice(d.Number, expected);
            try
            {
                u.title = d.Title;
                u.dev = RawDevice.OpenWrite(@"\\.\PhysicalDrive" + d.Number, 0);
                u.dev.Title = u.title;
                u.CheckIdentity();
                return u;
            }
            catch { u.Dispose(); throw; }
        }

        void Say(string s) { if (Log != null) Log(s); }

        public void CheckIdentity()
        {
            UsbIoTrace.Begin("identity queries of the disk (IOCTL)", -1, 0);
            try { CheckIdentityNow(); }
            finally { UsbIoTrace.End(0); }
        }

        void CheckIdentityNow()
        {
            DiskInfo now = DiskEnumerator.Query(dev.Handle);
            now.Number = number;
            if (!DiskIdentity.MatchesHandle(expected, now, dev.Length)) throw UsbWriter.IdentityError(number, now);
            // The handle still belongs to the disk under this number (the number is what the volume and WMI queries use).
            byte[] dn = new byte[12];
            if (!Native.IoctlOut(dev.Handle, Native.IOCTL_STORAGE_GET_DEVICE_NUMBER, dn) || BitConverter.ToInt32(dn, 4) != number)
                throw UsbWriter.IdentityError(number, now);
            if (now.SectorSize != UsbPlan.Sector || dev.SectorSize != UsbPlan.Sector)
                throw new UsbWriteException("sector", L.F("usb.write.err.sector", title, now.SectorSize));
        }

        public void ReadAt(long offset, byte[] buf, int bufOffset, int count)
        {
            UsbIoTrace.Begin("disk read", offset, count);
            try { dev.ReadAt(offset, buf, bufOffset, count); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, offset, ex); }
            finally { UsbIoTrace.End(count); }
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
            UsbIoTrace.Begin("disk write", offset, count);
            try { dev.WriteAt(offset, buf, bufOffset, count); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, offset, ex); }
            finally { UsbIoTrace.End(count); }
        }

        public void Flush()
        {
            UsbIoTrace.Begin("disk flush (FlushFileBuffers)", -1, 0);
            try { dev.FlushStrict(); }
            finally { UsbIoTrace.End(0); }
        }

        /// <summary>Locks (a few attempts) and dismounts the volume; dismounted anyway when the lock fails (as DiskTarget does), with a log line.</summary>
        bool LockOne(UsbVolume v)
        {
            UsbIoTrace.Begin("volume open and lock (FSCTL_LOCK_VOLUME) of " + v.Name + " at " + v.Offset, v.Offset, v.Length);
            SafeFileHandle h;
            bool locked = false;
            try
            {
                h = Native.CreateFileW(v.Name.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); return false; }
                for (int i = 0; i < 5 && !locked; i++)
                {
                    locked = Native.LockVolume(h);
                    if (!locked) Thread.Sleep(300);
                }
            }
            finally { UsbIoTrace.End(0); }
            UsbIoTrace.Begin("volume dismount (FSCTL_DISMOUNT_VOLUME) of " + v.Name, v.Offset, v.Length);
            try { Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME); }
            finally { UsbIoTrace.End(0); }
            // T-U33: a forced dismount invalidates the handles that kept the lock from being taken; try once more, so that the volume
            // stays dismounted (an unlocked dismounted volume is mounted again by the next open).
            if (!locked)
            {
                UsbIoTrace.Begin("volume lock after the dismount (FSCTL_LOCK_VOLUME) of " + v.Name, v.Offset, v.Length);
                try { locked = Native.LockVolume(h); }
                finally { UsbIoTrace.End(0); }
            }
            if (!locked) Say(L.F("usb.write.log.lockfailed", v.Letters.Length > 0 ? v.Letters : v.Name.TrimEnd('\\')));
            locks.Add(h);
            return locked;
        }

        public int LockDismount(long offset, long length, out int notLocked)
        {
            int n = 0;
            notLocked = 0;
            List<string> done = new List<string>();
            foreach (UsbVolume v in UsbVolumes.OnDisk(number))
            {
                if (v.Offset >= offset + length || v.Offset + v.Length <= offset) continue;
                if (done.Contains(v.Name.ToLowerInvariant())) continue;
                done.Add(v.Name.ToLowerInvariant());
                if (!LockOne(v)) notLocked++;
                n++;
            }
            return n;
        }

        public bool HoldVolume(long offset, long length, int waitMs, CancellationToken cancel)
        {
            UsbVolume v = UsbVolumes.Wait(number, offset, length, waitMs, cancel);
            return v != null && LockOne(v);
        }

        public void ReleaseLocks()
        {
            UsbIoTrace.Begin("volume unlock and close (" + locks.Count + ")", -1, 0);
            try
            {
                foreach (SafeFileHandle h in locks)
                {
                    try { Native.UnlockVolume(h); } catch (Exception) { }
                    try { h.Dispose(); } catch (Exception) { }
                }
                locks.Clear();
            }
            finally { UsbIoTrace.End(0); }
        }

        public void UpdateProperties()
        {
            UsbIoTrace.Begin("IOCTL_DISK_UPDATE_PROPERTIES", -1, 0);
            try { Native.Ioctl(dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES); }
            finally { UsbIoTrace.End(0); }
        }

        /// <summary>
        /// The volume is found strictly by disk number and offset: IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS must show exactly one extent,
        /// this disk, this offset and length; the WMI partition (MSFT_Partition by DiskNumber and Offset) must have this size, and the
        /// MSFT_Volume related to it must have the same \\?\Volume{guid} path. Only then MSFT_Volume.Format (exFAT, quick, the label).
        /// </summary>
        public void FormatP2(long offset, long length, string label, CancellationToken cancel)
        {
            if (offset != UsbPlan.P2Offset) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
            UsbVolume v = UsbVolumes.Wait(number, offset, length, 30000, cancel);
            if (v == null) throw new UsbWriteException("nop2", L.T("usb.write.err.nop2"));
            CheckIdentity();
            ManagementObject vol = FindWmiVolume(offset, length, v.Name, cancel);
            // Checked once more right before the call: the same single extent on this disk.
            UsbVolume again = UsbVolumes.Exact(number, offset, length);
            if (again == null || !UsbVolumes.SameName(again.Name, v.Name)) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
            uint rv;
            UsbIoTrace.Begin("WMI MSFT_Volume.Format of p2", offset, length);
            try
            {
                using (vol)
                {
                    ManagementBaseObject inp = vol.GetMethodParameters("Format");
                    inp["FileSystem"] = "exFAT";
                    inp["FileSystemLabel"] = label;
                    inp["Full"] = false;
                    inp["Force"] = true;
                    using (ManagementBaseObject outp = vol.InvokeMethod("Format", inp, null))
                        rv = Convert.ToUInt32(outp["ReturnValue"]);
                }
            }
            finally { UsbIoTrace.End(0); }
            if (rv != 0) throw new UsbWriteException("format", L.F("usb.write.err.format", rv));
            // The file system is visible a moment later.
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15000)
            {
                StringBuilder lb = new StringBuilder(261), fs = new StringBuilder(261);
                uint serial, maxComp, flags;
                if (Native.GetVolumeInformationW(v.Name, lb, lb.Capacity, out serial, out maxComp, out flags, fs, fs.Capacity) &&
                    string.Equals(fs.ToString(), "exFAT", StringComparison.OrdinalIgnoreCase)) return;
                if (cancel.WaitHandle.WaitOne(300)) cancel.ThrowIfCancellationRequested();
            }
            throw new UsbWriteException("format", L.F("usb.write.err.format", "exFAT"));
        }

        ManagementObject FindWmiVolume(long offset, long length, string volName, CancellationToken cancel)
        {
            ManagementScope scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                UsbIoTrace.Begin("WMI query MSFT_Partition / MSFT_Volume of p2", offset, length);
                try
                {
                    using (ManagementObjectSearcher q = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Partition WHERE DiskNumber = " + number + " AND Offset = " + offset)))
                        foreach (ManagementObject part in q.Get())
                        {
                            using (part)
                            {
                                if (Convert.ToInt64(part["Size"]) != length) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
                                foreach (ManagementObject vol in part.GetRelated("MSFT_Volume"))
                                {
                                    if (UsbVolumes.SameName(vol["Path"] as string, volName)) return vol;
                                    vol.Dispose();
                                }
                            }
                        }
                }
                finally { UsbIoTrace.End(0); }
                if (sw.ElapsedMilliseconds > 30000) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
                if (cancel.WaitHandle.WaitOne(500)) cancel.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// T-U19: the volume path \\?\Volume{guid}\ of the volume that is exactly [offset, offset + length) of this disk (one extent),
        /// with its file system. Files are written through this path (UsbFs), so no drive letter is needed or assigned.
        /// </summary>
        public UsbP2Root OpenP2Root(long offset, long length, CancellationToken cancel)
        {
            UsbVolume v = UsbVolumes.Wait(number, offset, length, 30000, cancel);
            if (v == null) throw new UsbWriteException("nop2", L.T("usb.write.err.nop2"));
            CheckIdentity();
            // The file system shows a moment after the volume appears (right after a format, for example).
            string fs = null;
            int err = 0;
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                UsbIoTrace.Begin("file system query of p2 (" + v.Name + ")", offset, length);
                try { fs = UsbFs.FileSystem(v.Name, out err); }
                finally { UsbIoTrace.End(0); }
                if (fs != null || sw.ElapsedMilliseconds >= 10000) break;
                if (cancel.WaitHandle.WaitOne(300)) cancel.ThrowIfCancellationRequested();
            }
            // Checked once more: the same single extent on this disk.
            UsbVolume again = UsbVolumes.Exact(number, offset, length);
            if (again == null || !UsbVolumes.SameName(again.Name, v.Name)) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
            return new UsbP2Root(v.Name.EndsWith("\\", StringComparison.Ordinal) ? v.Name : v.Name + "\\", fs);
        }

        public void Dispose()
        {
            ReleaseLocks();
            if (dev != null) { dev.Dispose(); dev = null; }
        }
    }
}
