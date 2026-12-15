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
    //   UsbDiskDevice     the real disk: RawDevice on \\.\PhysicalDriveN, volume locks, WMI MSFT_Volume.Format, a temporary drive letter
    //   UsbWriter         runs the steps of a plan in order, checks before each one, reports progress, honours cancellation
    //   UsbStick          what a stick holds now (ours, blank, foreign, an interrupted create or update), for the UI and the job result
    //
    // What an interruption leaves on the stick (create plan, in step order):
    //   before ZeroSector0                    nothing changed (volumes may be dismounted; Windows mounts them again on release)
    //   ZeroSector0 .. WriteHeadGap           LBA 0 is all zero: no partition table, Windows shows an empty disk (Blank).
    //                                         The old contents are partly overwritten. Safe and recognisable; Create again.
    //   WriteSector0 .. FormatP2              the table is ours, p1 is complete but not read back, p2 has no file system (OursNoData)
    //   after FormatP2, before VerifyP1 ends  the table is ours, p2 is exFAT, the marker DiskDuplicator\unfinished.txt says "create"
    //                                         (or stick.json is missing): OursIncomplete; Update or Create finishes it
    // Update plan:
    //   CheckOurs, LockDismount               nothing changed
    //   (the marker "update" is written to p2 before the first raw write)
    //   WriteBootCode .. VerifyP1             table, signature and p2 untouched; boot code, core.img and p1 are a mix of old and new:
    //                                         BIOS boot fails, UEFI boot probably too. Still recognised as ours, the marker says
    //                                         "update": OursUpdateInterrupted; Update again finishes it
    //   after VerifyP1                        the marker is removed: Ours

    /// <summary>An error of the writer with a stable code. The message is localized.</summary>
    internal sealed class UsbWriteException : IOException
    {
        /// <summary>identity, sector, size, ours, changed, head, rawsize, p1, verify, readback, invariant, beyond, nop2, volume, format,
        /// noletter, copy, eligibility, disk.</summary>
        public readonly string Code;

        public UsbWriteException(string code, string message) : base(message) { Code = code; }
        public UsbWriteException(string code, string message, Exception inner) : base(message, inner) { Code = code; }
    }

    /// <summary>The root folder of the data partition, for copying files; disposing removes a temporary drive letter, if one was assigned.</summary>
    internal sealed class UsbP2Root : IDisposable
    {
        public readonly string Path;
        Action release;

        public UsbP2Root(string path, Action release) { Path = path; this.release = release; }

        public void Dispose()
        {
            Action r = release;
            release = null;
            if (r != null) r();
        }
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
        /// <summary>Locks and dismounts every volume that overlaps [offset, offset + length) and keeps it so. Returns how many.</summary>
        int LockDismount(long offset, long length);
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
        /// <summary>Called right before VerifyP1 (the job adds the program to p2 here).</summary>
        public Action BeforeVerify;
    }

    /// <summary>The checked bytes and files of a system image, ready to be written.</summary>
    internal sealed class UsbSource
    {
        public byte[] Head;
        public UsbManifest Manifest;
        public string P1Path;

        /// <summary>
        /// Reads head.bin again and compares its length and SHA-256 with the manifest (the file was checked when it was downloaded or
        /// opened, and could have changed since): from here on only these bytes in memory are written. Also checks the boot code
        /// (UsbPlan.HeadProblem) and that the unpacked p1 has the size of partition 1. Throws "head" or "rawsize".
        /// </summary>
        public static UsbSource Load(UsbImageSet set)
        {
            if (set == null || set.Manifest == null) throw new ArgumentNullException("set");
            UsbSource s = new UsbSource();
            s.Manifest = set.Manifest; s.P1Path = set.P1Path;
            byte[] head;
            try
            {
                FileInfo fi = new FileInfo(set.HeadPath);
                if (!fi.Exists || fi.Length != set.Manifest.Head.Size || fi.Length != UsbPlan.HeadBytes) throw new UsbWriteException("head", L.T("usb.write.err.head"));
                head = File.ReadAllBytes(set.HeadPath);
            }
            catch (UsbWriteException) { throw; }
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
                        int n = dev.LockDismount(s.Offset, s.Length);
                        Say(o, L.F("usb.write.log.lock", n));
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
                        // The volumes of the old layout are gone; the new p1 is kept locked until it has been read back, so that Windows
                        // writes nothing there (for example System Volume Information) before the check.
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
            using (UsbFetch.RawStream rs = UsbFetch.OpenRaw(r.Src.P1Path, r.Src.Manifest.P1))
            {
                long done = 0;
                Stopwatch tick = Stopwatch.StartNew();
                while (done < len)
                {
                    o.Cancel.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(buf.Length, len - done);
                    int got = ReadFull(rs, buf, want);
                    if (got < want) throw new UsbWriteException("p1", L.T("usb.write.err.p1short"));
                    r.Dev.WriteAt(s.Offset + done, buf, 0, want);
                    done += want;
                    if (o.Progress != null && (tick.ElapsedMilliseconds >= 100 || done == len)) { tick.Restart(); o.Progress(s, done, len); }
                }
                // The stream must end exactly here; its last read compares the size and the SHA-256 of all the raw bytes with the
                // manifest and throws UsbFetchException "raw" when they differ.
                int extra = rs.Read(buf, 0, buf.Length);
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

        static void VerifyP1(Run r, UsbPlan.Step s)
        {
            long len = P1Length(s.Length);
            UsbWriteOptions o = r.O;
            Say(o, L.F("usb.write.log.verify", Fmt.Size(len)));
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
        /// <summary>A stick made by this program; update offered.</summary>
        Ours,
        /// <summary>Our table, but p2 has no file system (a create stopped before or during the format).</summary>
        OursNoData,
        /// <summary>Our table and p2, but the create did not finish (marker "create", or no stick.json): Update or Create finishes it.</summary>
        OursIncomplete,
        /// <summary>An update of the system stopped between the boot code and the end of the check: Update again.</summary>
        OursUpdateInterrupted,
    }

    internal sealed class UsbStickInfo
    {
        public UsbStickState State;
        /// <summary>The parsed sector 0 (null when it could not be read).</summary>
        public UsbPlan.StickInfo Sector0;
        /// <summary>From DiskDuplicator\stick.json on p2, when it could be read; otherwise null.</summary>
        public string Base, App, Lang, Created;
        /// <summary>The root folder of p2 that was looked at, or null.</summary>
        public string P2Root;

        /// <summary>Update of the system (and of the program) is possible: the table is ours and p2 holds a file system or is not visible.</summary>
        public bool CanUpdate { get { return State == UsbStickState.Ours || State == UsbStickState.OursIncomplete || State == UsbStickState.OursUpdateInterrupted; } }

        /// <summary>A localized explanation of the state, for the UI.</summary>
        public string Text { get { return UsbStick.StateText(State); } }
    }

    internal static class UsbStick
    {
        public const string Folder = "DiskDuplicator";
        public const string StickJson = "stick.json";
        /// <summary>DiskDuplicator\unfinished.txt on p2: "create" or "update" while that job runs; removed when it succeeds.</summary>
        public const string Marker = "unfinished.txt";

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
                default: return L.T("usb.write.state.unknown");
            }
        }

        /// <summary>
        /// The state from sector 0 and, when the caller can see it, the root folder of p2. p2Root null: p2Formatted tells whether p2
        /// holds a file system (false: OursNoData), null when that is not known (p2 not visible in this Windows: Ours).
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
                r.State = p2Formatted.HasValue && !p2Formatted.Value ? UsbStickState.OursNoData : UsbStickState.Ours;
                return r;
            }
            r.P2Root = p2Root;
            string dir = Path.Combine(p2Root, Folder);
            string marker = ReadMarker(dir);
            ReadStickJson(Path.Combine(dir, StickJson), r);
            if (marker == "update") r.State = UsbStickState.OursUpdateInterrupted;
            else if (marker != null || r.Base == null) r.State = UsbStickState.OursIncomplete;
            else r.State = UsbStickState.Ours;
            return r;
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
        /// For the UI: reads sector 0 of a disk (read-only; needs the rights the program runs with) and looks at p2 through the drive
        /// letter Windows already gave it (d.Volumes). No letter is assigned here.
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
            string root = null;
            bool? formatted = null;
            if (si.Ours)
                foreach (VolumeInfo v in d.Volumes)
                {
                    if (v.DiskNumber != d.Number || v.Offset != si.P2Lba * UsbPlan.Sector) continue;
                    formatted = (v.FileSystem ?? "").Length > 0;
                    foreach (string t in (v.Letters ?? "").Split(' '))
                        if (t.Length == 2 && t[1] == ':') { root = t + "\\"; break; }
                }
            return Inspect(s0, total, root, formatted);
        }

        static string ReadMarker(string dir)
        {
            try
            {
                string p = Path.Combine(dir, Marker);
                if (!File.Exists(p)) return null;
                string t = File.ReadAllText(p).Trim();
                int nl = t.IndexOfAny(new char[] { '\r', '\n' });
                if (nl >= 0) t = t.Substring(0, nl);
                return t.Length > 0 ? t : "create";
            }
            catch (Exception) { return null; }
        }

        /// <summary>Fills Base, App, Lang and Created from stick.json; leaves them null when the file is missing or unreadable.</summary>
        public static void ReadStickJson(string path, UsbStickInfo r)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return;
                Dictionary<string, object> d = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                if (d == null) return;
                object v;
                r.Base = d.TryGetValue("base", out v) ? (v as string ?? "") : "";
                r.App = d.TryGetValue("app", out v) ? v as string : null;
                r.Lang = d.TryGetValue("lang", out v) ? v as string : null;
                r.Created = d.TryGetValue("created", out v) ? v as string : null;
            }
            catch (Exception) { r.Base = null; r.App = null; r.Lang = null; r.Created = null; }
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
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetVolumeMountPointW(string mountPoint, string volumeName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool DeleteVolumeMountPointW(string mountPoint);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint GetLogicalDrives();

        /// <summary>Every volume extent on the disk (FindFirstVolumeW, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS). Read-only queries.</summary>
        public static List<UsbVolume> OnDisk(int disk)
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

        /// <summary>The first drive letter root of the volume ("E:\"), or null.</summary>
        public static string LetterRoot(string vol)
        {
            foreach (string t in Letters(vol).Split(' '))
                if (t.Length == 2 && t[1] == ':') return t + "\\";
            return null;
        }

        /// <summary>The volume mounted at a root such as "E:\", or null.</summary>
        public static string VolumeAt(string root)
        {
            StringBuilder sb = new StringBuilder(64);
            return GetVolumeNameForVolumeMountPointW(root, sb, sb.Capacity) ? sb.ToString() : null;
        }

        /// <summary>Assigns a free letter (Z: downwards) to the volume (SetVolumeMountPointW); its root, or null when none is free or it fails.</summary>
        public static string AssignLetter(string vol)
        {
            uint used = GetLogicalDrives();
            for (char c = 'Z'; c >= 'D'; c--)
            {
                if ((used & (1u << (c - 'A'))) != 0) continue;
                string root = c + ":\\";
                if (SetVolumeMountPointW(root, vol.EndsWith("\\", StringComparison.Ordinal) ? vol : vol + "\\")) return root;
            }
            return null;
        }

        public static bool RemoveLetter(string root) { return DeleteVolumeMountPointW(root); }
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
        readonly List<string> tempLetters = new List<string>();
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
            try { dev.ReadAt(offset, buf, bufOffset, count); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, offset, ex); }
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
            try { dev.WriteAt(offset, buf, bufOffset, count); }
            catch (Win32Exception ex) { throw DiskIOException.Make(true, title, offset, ex); }
        }

        public void Flush() { dev.FlushStrict(); }

        /// <summary>Locks (a few attempts) and dismounts the volume; dismounted anyway when the lock fails (as DiskTarget does), with a log line.</summary>
        bool LockOne(UsbVolume v)
        {
            SafeFileHandle h = Native.CreateFileW(v.Name.TrimEnd('\\'), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); return false; }
            bool locked = false;
            for (int i = 0; i < 5 && !locked; i++)
            {
                locked = Native.LockVolume(h);
                if (!locked) Thread.Sleep(300);
            }
            if (!locked) Say(L.F("usb.write.log.lockfailed", v.Letters.Length > 0 ? v.Letters : v.Name.TrimEnd('\\')));
            Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME);
            locks.Add(h);
            return locked;
        }

        public int LockDismount(long offset, long length)
        {
            int n = 0;
            List<string> done = new List<string>();
            foreach (UsbVolume v in UsbVolumes.OnDisk(number))
            {
                if (v.Offset >= offset + length || v.Offset + v.Length <= offset) continue;
                if (done.Contains(v.Name.ToLowerInvariant())) continue;
                done.Add(v.Name.ToLowerInvariant());
                LockOne(v);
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
            foreach (SafeFileHandle h in locks)
            {
                try { Native.UnlockVolume(h); } catch (Exception) { }
                try { h.Dispose(); } catch (Exception) { }
            }
            locks.Clear();
        }

        public void UpdateProperties() { Native.Ioctl(dev.Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES); }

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
                if (sw.ElapsedMilliseconds > 30000) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
                if (cancel.WaitHandle.WaitOne(500)) cancel.ThrowIfCancellationRequested();
            }
        }

        public UsbP2Root OpenP2Root(long offset, long length, CancellationToken cancel)
        {
            UsbVolume v = UsbVolumes.Wait(number, offset, length, 30000, cancel);
            if (v == null) throw new UsbWriteException("nop2", L.T("usb.write.err.nop2"));
            CheckIdentity();
            // Windows usually gives a new volume a letter by itself, a moment after it appears.
            string root = null;
            Stopwatch sw = Stopwatch.StartNew();
            while (root == null && sw.ElapsedMilliseconds < 10000)
            {
                root = UsbVolumes.LetterRoot(v.Name);
                if (root == null && cancel.WaitHandle.WaitOne(300)) cancel.ThrowIfCancellationRequested();
            }
            bool temporary = false;
            if (root == null)
            {
                root = UsbVolumes.AssignLetter(v.Name);
                if (root == null) throw new UsbWriteException("noletter", L.T("usb.write.err.noletter"));
                temporary = true;
                tempLetters.Add(root);
                Say(L.F("usb.write.log.letter", root.TrimEnd('\\')));
            }
            // The letter must lead to this very volume (it could have been reassigned meanwhile).
            if (!UsbVolumes.SameName(UsbVolumes.VolumeAt(root), v.Name)) throw new UsbWriteException("volume", L.T("usb.write.err.volmismatch"));
            string r = root;
            return new UsbP2Root(root, temporary ? (Action)delegate { RemoveLetter(r); } : null);
        }

        void RemoveLetter(string root)
        {
            if (!tempLetters.Contains(root)) return;
            tempLetters.Remove(root);
            if (UsbVolumes.RemoveLetter(root)) Say(L.F("usb.write.log.unletter", root.TrimEnd('\\')));
        }

        public void Dispose()
        {
            ReleaseLocks();
            foreach (string root in tempLetters.ToArray()) { try { RemoveLetter(root); } catch (Exception) { } }
            if (dev != null) { dev.Dispose(); dev = null; }
        }
    }
}
