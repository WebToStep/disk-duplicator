using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    internal static unsafe class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint SHARE_RW = 3;
        public const uint OPEN_EXISTING = 3;
        public const uint OPEN_ALWAYS = 4;

        public const uint FSCTL_LOCK_VOLUME = 0x00090018;
        public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        public const uint FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064;
        public const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;
        public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;
        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        public const uint IOCTL_DISK_DELETE_DRIVE_LAYOUT = 0x0007C100;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

        public const int ERROR_MORE_DATA = 234;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, byte* buf, int count, out int read, NativeOverlapped* ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle h, byte* buf, int count, out int written, NativeOverlapped* ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte* inBuf, int inSize, byte* outBuf, int outSize, out int returned, IntPtr ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileSizeEx(SafeFileHandle h, out long size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetEndOfFile(SafeFileHandle h);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle h);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr FindFirstVolumeW(StringBuilder name, int len);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool FindNextVolumeW(IntPtr h, StringBuilder name, int len);

        [DllImport("kernel32.dll")]
        public static extern bool FindVolumeClose(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, int len, out int returned);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetVolumeInformationW(string root, StringBuilder label, int labelLen, out uint serial, out uint maxComp, out uint flags, StringBuilder fs, int fsLen);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetDiskFreeSpaceExW(string dir, out long freeToCaller, out long total, out long totalFree);

        [DllImport("kernel32.dll")]
        public static extern uint SetErrorMode(uint mode);

        [DllImport("kernel32.dll")]
        public static extern bool AttachConsole(int pid);

        // Dropping files from a non-elevated Explorer onto this elevated window: OLE drag-and-drop is blocked, the old WM_DROPFILES way is not.
        public const int WM_DROPFILES = 0x0233;

        [DllImport("ole32.dll")]
        public static extern int RevokeDragDrop(IntPtr hwnd);

        [DllImport("shell32.dll")]
        public static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern uint DragQueryFileW(IntPtr hDrop, uint index, StringBuilder file, uint size);

        [DllImport("shell32.dll")]
        public static extern void DragFinish(IntPtr hDrop);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr change);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PowerSetRequest(IntPtr request, int type);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PowerClearRequest(IntPtr request, int type);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        public struct ReasonContext
        {
            public uint Version, Flags;
            public IntPtr SimpleReason;
        }

        /// <summary>Lets the window receive file drops although it runs elevated. Never throws.</summary>
        public static void AllowFileDrops(IntPtr hwnd)
        {
            try
            {
                RevokeDragDrop(hwnd);                       // WPF's OLE drop target would swallow the drop
                foreach (uint msg in new uint[] { WM_DROPFILES, 0x004A, 0x0049 })
                    ChangeWindowMessageFilterEx(hwnd, msg, 1, IntPtr.Zero);
                DragAcceptFiles(hwnd, true);
            }
            catch (Exception) { }
        }

        /// <summary>The first file of a WM_DROPFILES message, or null.</summary>
        public static string FirstDroppedFile(IntPtr hDrop)
        {
            try
            {
                uint len = DragQueryFileW(hDrop, 0, null, 0);
                if (len == 0) return null;
                StringBuilder sb = new StringBuilder((int)len + 1);
                DragQueryFileW(hDrop, 0, sb, len + 1);
                return sb.ToString();
            }
            catch (Exception) { return null; }
            finally { try { DragFinish(hDrop); } catch (Exception) { } }
        }

        public static bool Ioctl(SafeFileHandle h, uint code)
        {
            int ret;
            return DeviceIoControl(h, code, null, 0, null, 0, out ret, IntPtr.Zero);
        }

        public static bool IoctlOut(SafeFileHandle h, uint code, byte[] output)
        {
            int ret;
            fixed (byte* p = output)
                return DeviceIoControl(h, code, null, 0, p, output.Length, out ret, IntPtr.Zero);
        }

        // T9: where a file physically lives, and which file backs a virtual disk.
        public const uint FILE_READ_ATTRIBUTES = 0x80;
        public const uint SHARE_ALL = 7;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        public const uint VOLUME_NAME_DOS = 0, VOLUME_NAME_GUID = 1;
        public const int WM_DEVICECHANGE = 0x0219;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern int GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, int len, uint flags);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        public static extern int GetStorageDependencyInformation(SafeFileHandle h, int flags, int infoSize, IntPtr info, out int sizeUsed);
    }

    /// <summary>Win32 errors that mean the device itself is gone (unplugged, reset, powered off), not that a sector is bad.</summary>
    internal static class DeviceErrors
    {
        // 21 NOT_READY, 55 DEV_NOT_EXIST, 433 NO_SUCH_DEVICE, 483 DEVICE_HARDWARE_ERROR, 1110 MEDIA_CHANGED,
        // 1167 DEVICE_NOT_CONNECTED, 1617 DEVICE_REMOVED
        static readonly int[] Gone = { 21, 55, 433, 483, 1110, 1167, 1617 };

        public static bool IsGone(int code) { return Array.IndexOf(Gone, code) >= 0; }

        public static bool IsGone(Exception ex)
        {
            Win32Exception w = ex as Win32Exception;
            return w != null && IsGone(w.NativeErrorCode);
        }

        // Shortages of kernel resources that usually pass by themselves: 8 NOT_ENOUGH_MEMORY, 14 OUTOFMEMORY,
        // 1450 NO_SYSTEM_RESOURCES, 1453 WORKING_SET_QUOTA, 1454 PAGEFILE_QUOTA. The same request is repeated after a pause.
        static readonly int[] Transient = { 8, 14, 1450, 1453, 1454 };

        public static bool IsTransient(int code) { return Array.IndexOf(Transient, code) >= 0; }

        public static bool IsTransient(Exception ex)
        {
            Win32Exception w = ex as Win32Exception;
            return w != null && IsTransient(w.NativeErrorCode);
        }

        /// <summary>Pauses (ms) before each repeat of a request that failed for a transient reason: about 15 s in all.</summary>
        public static readonly int[] RetryPauses = { 500, 1000, 2000, 4000, 8000 };

        /// <summary>An IOException from a FileStream whose Windows error is 112 DISK_FULL or 39 HANDLE_DISK_FULL.</summary>
        public static bool IsDiskFull(Exception ex)
        {
            IOException io = ex as IOException;
            if (io == null) return false;
            uint hr = unchecked((uint)io.HResult);
            return (hr & 0xFFFF0000u) == 0x80070000u && ((hr & 0xFFFFu) == 112 || (hr & 0xFFFFu) == 39);
        }
    }

    /// <summary>A failed read or write of a RawDevice; Offset is where the failed request started.</summary>
    internal sealed class RawIOException : Win32Exception
    {
        public readonly long Offset;
        public readonly int Attempts;       // how many times the request was tried; more than 1 only for transient errors
        public RawIOException(int code, long offset) : this(code, offset, 1) { }
        public RawIOException(int code, long offset, int attempts) : base(code) { Offset = offset; Attempts = attempts; }
    }

    /// <summary>A read of the source or a write to the target failed. The message says which side, where, and for a lost device what to do.</summary>
    internal sealed class DiskIOException : IOException
    {
        public readonly bool Target, Gone;
        public readonly long Offset;
        readonly string name;

        DiskIOException(string message, Win32Exception inner, bool target, bool gone, long offset, string name) : base(message, inner)
        {
            Target = target; Gone = gone; Offset = offset; this.name = name;
        }

        public static DiskIOException Make(bool target, string name, long offset, Win32Exception ex)
        {
            return Make(target, name, offset, ex, null);
        }

        static DiskIOException Make(bool target, string name, long offset, Win32Exception ex, string reason)
        {
            RawIOException r = ex as RawIOException;
            if (r != null) offset = r.Offset;
            bool gone = DeviceErrors.IsGone(ex.NativeErrorCode);
            string msg = L.F(target ? "err.io.write" : "err.io.read", name, Fmt.Size(offset), ex.Message.Trim());
            if (!msg.EndsWith(".")) msg += ".";
            if (r != null && r.Attempts > 1) msg += " " + L.F("err.retried", r.Attempts);
            if (reason != null) msg += " " + reason;
            if (gone) msg += " " + L.T("err.gone.hint");
            return new DiskIOException(msg, ex, target, gone, offset, name);
        }

        /// <summary>The same error with a sentence on why the job could not go on.</summary>
        public DiskIOException With(string reason)
        {
            return Make(Target, name, Offset, (Win32Exception)InnerException, reason);
        }
    }

    /// <summary>The source gave no more data before its reported size: the device is shorter than it said, or the file shrank. A source-side error, never an image write error.</summary>
    internal sealed class SourceEndedException : IOException
    {
        public SourceEndedException(string message, Exception inner) : base(message, inner) { }
    }

#if VERIFYTEST
    /// <summary>Test builds only: fault injection for build\test-engine.ps1, driven by environment variables.</summary>
    internal static class TestHooks
    {
        public static readonly long FailWriteAt = Env("DDUP_TEST_FAIL_WRITE", -1);         // a write covering this byte fails with error 433...
        public static int FailWriteTimes = (int)Env("DDUP_TEST_FAIL_WRITE_TIMES", 1);      // ...this many times
        public static readonly long FailReadAt = Env("DDUP_TEST_FAIL_READ", -1);           // every source read covering this byte fails...
        public static readonly int FailReadCode = (int)Env("DDUP_TEST_FAIL_READ_CODE", 433); // ...with this error
        public static readonly bool FailReopen = Env("DDUP_TEST_FAIL_REOPEN", 0) != 0;      // the lost target never comes back
        public static readonly long ReopenLengthDelta = Env("DDUP_TEST_REOPEN_LENGTH", 0);  // the target comes back with another length
        public static readonly int WaitMs = (int)Env("DDUP_TEST_WAIT_MS", 2000);            // interval of the reconnect attempts
        public static readonly long TransientReadAt = Env("DDUP_TEST_TRANSIENT_READ", -1);  // a source read covering this byte fails with error 1450...
        static int transientReads = (int)Env("DDUP_TEST_TRANSIENT_READ_TIMES", 1);          // ...this many times (a huge number: never goes away)
        public static readonly long TransientWriteAt = Env("DDUP_TEST_TRANSIENT_WRITE", -1);
        static int transientWrites = (int)Env("DDUP_TEST_TRANSIENT_WRITE_TIMES", 1);
        public static readonly int RetryMs = (int)Env("DDUP_TEST_RETRY_MS", -1);            // pause before a repeat, instead of 0.5 .. 8 s
        public static readonly long ImageFailAt = Env("DDUP_TEST_IMAGE_FAIL", -1);          // the image file write fails once it has reached this size...
        public static readonly long SourceExtra = Env("DDUP_TEST_SRC_EXTRA", 0);            // a file source reports this many bytes more than the file has (T12)
        public static readonly string SnapFile = Environment.GetEnvironmentVariable("DDUP_TEST_SNAPFILE");   // T12: the snapshot registry file
        public static readonly int ImageFailCode = (int)Env("DDUP_TEST_IMAGE_FAIL_CODE", 112);   // ...with this Windows error (112 = disk full)

        public static bool TakeTransientRead() { return Take(ref transientReads); }
        public static bool TakeTransientWrite() { return Take(ref transientWrites); }

        static bool Take(ref int counter)
        {
            while (true)
            {
                int c = counter;
                if (c <= 0) return false;
                if (Interlocked.CompareExchange(ref counter, c - 1, c) == c) return true;
            }
        }

        static long Env(string name, long def)
        {
            long v;
            string s = Environment.GetEnvironmentVariable(name);
            return s != null && long.TryParse(s, out v) ? v : def;
        }
    }
#endif

    /// <summary>Positional, sector-aligned access to a physical disk, a volume, a snapshot or a plain file.</summary>
    internal sealed unsafe class RawDevice : IDisposable
    {
        public SafeFileHandle Handle;
        public long Length;
        public int SectorSize = 512;
        public bool IsDevice;
        public long BadBytes;
        readonly List<long[]> badRanges = new List<long[]>();       // {offset, length} of the unreadable areas, ascending (reads go forward)
        public string Path;
        public string Title;            // for messages; Path when null
        public bool Writable;           // opened for writing (a target)

        public static bool IsDevicePath(string path)
        {
            return path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                   path.StartsWith(@"\\?\GLOBALROOT", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase);
        }

        static IOException OpenError(string path)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 5 && IsDevicePath(path)) return new IOException(L.F("err.denied", path));
            return new IOException(L.F("err.open", path, new Win32Exception(err).Message));
        }

        public static RawDevice OpenRead(string path)
        {
            RawDevice d = new RawDevice();
            d.Path = path;
            d.IsDevice = IsDevicePath(path);
            d.Handle = Native.CreateFileW(path, Native.GENERIC_READ, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (d.Handle.IsInvalid) throw OpenError(path);
            d.QuerySize();
            return d;
        }

        /// <summary>Opens for writing. Plain files are created and sized to <paramref name="fileLength"/>.</summary>
        public static RawDevice OpenWrite(string path, long fileLength)
        {
            RawDevice d = new RawDevice();
            d.Path = path;
            d.IsDevice = IsDevicePath(path);
            d.Writable = true;
            d.Handle = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE, d.IsDevice ? Native.SHARE_RW : 1,
                IntPtr.Zero, d.IsDevice ? Native.OPEN_EXISTING : Native.OPEN_ALWAYS, 0, IntPtr.Zero);
            if (d.Handle.IsInvalid) throw OpenError(path);
            if (d.IsDevice) d.QuerySize();
            else
            {
                long pos;
                if (!Native.SetFilePointerEx(d.Handle, fileLength, out pos, 0) || !Native.SetEndOfFile(d.Handle))
                    throw new IOException(L.F("err.open", path, new Win32Exception(Marshal.GetLastWin32Error()).Message));
                d.Length = fileLength;
            }
            return d;
        }

#if VERIFYTEST
        /// <summary>Test builds only: reopens an existing file target as it is, like a disk that came back.</summary>
        public static RawDevice OpenExistingFile(string path)
        {
            RawDevice d = new RawDevice();
            d.Path = path;
            d.Writable = true;
            d.Handle = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE, 1, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (d.Handle.IsInvalid) throw OpenError(path);
            d.QuerySize();
            return d;
        }
#endif

        void QuerySize()
        {
            if (!IsDevice)
            {
                if (!Native.GetFileSizeEx(Handle, out Length)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return;
            }
            byte[] len = new byte[8];
            if (!Native.IoctlOut(Handle, Native.IOCTL_DISK_GET_LENGTH_INFO, len)) throw new Win32Exception(Marshal.GetLastWin32Error());
            Length = BitConverter.ToInt64(len, 0);
            byte[] geo = new byte[64];
            if (Native.IoctlOut(Handle, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, geo))
            {
                int ss = BitConverter.ToInt32(geo, 20);
                if (ss >= 512 && ss <= 65536) SectorSize = ss;
            }
        }

        /// <summary>Set by the running job: the pauses between repeats end at once when it is cancelled (OperationCanceledException).</summary>
        public static CancellationToken CancelToken;

        /// <summary>Waits ms milliseconds, or throws OperationCanceledException as soon as the job is cancelled.</summary>
        internal static void PauseFor(int ms)
        {
            CancellationToken t = CancelToken;
            t.ThrowIfCancellationRequested();
            if (t.WaitHandle.WaitOne(ms)) t.ThrowIfCancellationRequested();
        }

        /// <summary>Pause before repeating a request that failed for a transient reason; false when the attempts are used up.</summary>
        static bool Pause(int attempt)
        {
            if (attempt >= DeviceErrors.RetryPauses.Length) return false;
            int ms = DeviceErrors.RetryPauses[attempt];
#if VERIFYTEST
            if (TestHooks.RetryMs >= 0) ms = TestHooks.RetryMs;
#endif
            PauseFor(ms);
            return true;
        }

        public void ReadAt(long offset, byte[] buf, int bufOffset, int count)
        {
#if VERIFYTEST
            if (!Writable && TestHooks.FailReadAt >= offset && TestHooks.FailReadAt < offset + count)
                throw new RawIOException(TestHooks.FailReadCode, offset);
#endif
            int done = 0;
            fixed (byte* p = buf)
            {
                while (done < count)
                {
                    NativeOverlapped ov = new NativeOverlapped();
                    long o = offset + done;
                    ov.OffsetLow = (int)(o & 0xFFFFFFFF);
                    ov.OffsetHigh = (int)(o >> 32);
                    int got = 0, err = 0, attempt = 0;
                    while (true)
                    {
                        bool ok;
#if VERIFYTEST
                        if (!Writable && TestHooks.TransientReadAt >= o && TestHooks.TransientReadAt < offset + count && TestHooks.TakeTransientRead()) { ok = false; err = 1450; }
                        else
#endif
                        {
                            ok = Native.ReadFile(Handle, p + bufOffset + done, count - done, out got, &ov);
                            if (!ok) err = Marshal.GetLastWin32Error();
                        }
                        if (ok) break;
                        if (err == 38) throw new EndOfStreamException();       // ERROR_HANDLE_EOF: a file read past its end, the same as a read of 0 bytes
                        // Not a bad sector and not a lost device: the same request, the same place, once the system has recovered.
                        if (!DeviceErrors.IsTransient(err) || !Pause(attempt)) throw new RawIOException(err, o, attempt + 1);
                        attempt++;
                        DiagLog.Warn("transient error " + err + " during read at offset " + o + ": repeating, attempt " + (attempt + 1));
                    }
                    if (got == 0) throw new EndOfStreamException();
                    done += got;
                }
            }
        }

        /// <summary>
        /// Reads like ReadAt, but unreadable sectors are replaced with zeros and counted.
        /// A device that is gone is not a bad sector: that error is thrown, or the whole rest of the disk would become zeros.
        /// </summary>
        public void ReadAtTolerant(long offset, byte[] buf, int bufOffset, int count)
        {
            bool tolerant = IsDevice;
#if VERIFYTEST
            if (TestHooks.FailReadAt >= 0 || TestHooks.TransientReadAt >= 0) tolerant = true;      // a test file stands in for a disk
#endif
            try { ReadAt(offset, buf, bufOffset, count); return; }
            catch (Win32Exception ex) { if (!tolerant || DeviceErrors.IsGone(ex) || DeviceErrors.IsTransient(ex)) throw; }
            const int Piece = 65536;
            for (int o = 0; o < count; o += Piece)
            {
                int n = Math.Min(Piece, count - o);
                try { ReadAt(offset + o, buf, bufOffset + o, n); continue; }
                catch (Win32Exception ex) { if (DeviceErrors.IsGone(ex) || DeviceErrors.IsTransient(ex)) throw; }
                for (int s = 0; s < n; s += SectorSize)
                {
                    int m = Math.Min(SectorSize, n - s);
                    try { ReadAt(offset + o + s, buf, bufOffset + o + s, m); }
                    catch (Win32Exception ex)
                    {
                        if (DeviceErrors.IsGone(ex) || DeviceErrors.IsTransient(ex)) throw;
                        Array.Clear(buf, bufOffset + o + s, m);
                        AddBad(offset + o + s, m);
                    }
                }
            }
        }

        void AddBad(long offset, int length)
        {
            BadBytes += length;
            long[] last = badRanges.Count > 0 ? badRanges[badRanges.Count - 1] : null;
            if (last != null && last[0] + last[1] == offset) last[1] += length;
            else badRanges.Add(new long[] { offset, length });
        }

        /// <summary>
        /// A clone went back and will read from <paramref name="offset"/> again: what was counted as unreadable from there on is
        /// counted once more when it is read again, so it is forgotten here.
        /// </summary>
        public void ForgetBadFrom(long offset)
        {
            while (badRanges.Count > 0)
            {
                long[] last = badRanges[badRanges.Count - 1];
                long end = last[0] + last[1];
                if (end <= offset) break;
                long keep = Math.Max(0, offset - last[0]);
                BadBytes -= last[1] - keep;
                if (keep > 0) { last[1] = keep; break; }
                badRanges.RemoveAt(badRanges.Count - 1);
            }
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
#if VERIFYTEST
            if (TestHooks.FailWriteAt >= offset && TestHooks.FailWriteAt < offset + count && TestHooks.FailWriteTimes > 0)
            {
                TestHooks.FailWriteTimes--;
                throw new RawIOException(433, offset);
            }
#endif
            int done = 0;
            fixed (byte* p = buf)
            {
                while (done < count)
                {
                    NativeOverlapped ov = new NativeOverlapped();
                    long o = offset + done;
                    ov.OffsetLow = (int)(o & 0xFFFFFFFF);
                    ov.OffsetHigh = (int)(o >> 32);
                    int put = 0, err = 0, attempt = 0;
                    while (true)
                    {
                        bool ok;
#if VERIFYTEST
                        if (TestHooks.TransientWriteAt >= o && TestHooks.TransientWriteAt < offset + count && TestHooks.TakeTransientWrite()) { ok = false; err = 1450; }
                        else
#endif
                        {
                            ok = Native.WriteFile(Handle, p + bufOffset + done, count - done, out put, &ov);
                            if (!ok) err = Marshal.GetLastWin32Error();
                        }
                        if (ok) break;
                        if (!DeviceErrors.IsTransient(err) || !Pause(attempt)) throw new RawIOException(err, o, attempt + 1);
                        attempt++;
                        DiagLog.Warn("transient error " + err + " during write at offset " + o + ": repeating, attempt " + (attempt + 1));
                    }
                    if (put == 0) throw new IOException("write returned 0");
                    done += put;
                }
            }
        }

        public void Flush() { Native.FlushFileBuffers(Handle); }

        public void Dispose()
        {
            if (Handle != null) { Handle.Dispose(); Handle = null; }
        }
    }

    /// <summary>Keeps the computer from going to sleep while it exists (the display may still turn off). Never throws.</summary>
    internal sealed class KeepAwake : IDisposable
    {
        // A power request belongs to the process, not to a thread, so it survives the job running on a worker thread.
        IntPtr request = IntPtr.Zero;

        public KeepAwake()
        {
            IntPtr text = IntPtr.Zero;
            try
            {
                text = Marshal.StringToHGlobalUni("Disk Duplicator is copying");
                Native.ReasonContext rc = new Native.ReasonContext();
                rc.Version = 0; rc.Flags = 1; rc.SimpleReason = text;      // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                IntPtr h = Native.PowerCreateRequest(ref rc);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                if (Native.PowerSetRequest(h, 1)) request = h;              // PowerRequestSystemRequired
                else Native.CloseHandle(h);
            }
            catch (Exception) { request = IntPtr.Zero; }
            finally { if (text != IntPtr.Zero) Marshal.FreeHGlobal(text); }
        }

        public void Dispose()
        {
            IntPtr h = request;
            request = IntPtr.Zero;
            if (h == IntPtr.Zero) return;
            try { Native.PowerClearRequest(h, 1); Native.CloseHandle(h); }
            catch (Exception) { }
        }
    }
}
