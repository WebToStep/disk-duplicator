// T-U04 probe: plain-file I/O of Native/RawDevice on Linux, so the engine self-tests can run under Mono. Compiled only into the
// probe build, together with a copy of src\ patched by make-probe-src.sh (the kernel32 file calls renamed to Win_*).
// It handles plain files only; devices, volumes and every other kernel32 call stay Windows-only. Not production code: a real
// Platform.Linux needs its own SafeHandle subclass for libc fds (see FINDINGS.md, question 6) and an explicit errno mapping.
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using DiskDuplicator.Probe;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    internal static unsafe partial class Native
    {
        public static readonly bool OnWindows = Path.DirectorySeparatorChar == '\\';

        // Mono's SafeFileHandle does not close an fd it did not open itself, so the probe opens files through FileStream (whose
        // handle is a plain fd) and keeps the stream alive for as long as its handle is.
        static readonly ConditionalWeakTable<SafeFileHandle, FileStream> streams = new ConditionalWeakTable<SafeFileHandle, FileStream>();

        public static SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template)
        {
            if (OnWindows) return Win_CreateFileW(name, access, share, sa, disposition, flags, template);
            FileMode mode = disposition == 1 ? FileMode.CreateNew : disposition == 2 ? FileMode.Create : disposition == 4 ? FileMode.OpenOrCreate :
                            disposition == 5 ? FileMode.Truncate : FileMode.Open;
            FileAccess acc = (access & GENERIC_WRITE) != 0 ? FileAccess.ReadWrite : FileAccess.Read;
            FileShare sh = (FileShare)(share & 7);
            try
            {
                FileStream fs = new FileStream(name, mode, acc, sh, 1, FileOptions.None);
                streams.Add(fs.SafeFileHandle, fs);
                return fs.SafeFileHandle;
            }
            catch (Exception)
            {
                // Sets errno the way the same open(2) would, so Marshal.GetLastWin32Error() has a value for the caller's message.
                int fd = Posix.open(name, (access & GENERIC_WRITE) != 0 ? Posix.O_RDWR : Posix.O_RDONLY, 0);
                if (fd >= 0) Posix.close(fd);
                return new SafeFileHandle(new IntPtr(-1), false);
            }
        }

        static int Fd(SafeFileHandle h) { return (int)h.DangerousGetHandle(); }
        static long Offset(NativeOverlapped* ov) { return ov == null ? 0 : ((long)(uint)ov->OffsetHigh << 32) | (uint)ov->OffsetLow; }

        public static bool ReadFile(SafeFileHandle h, byte* buf, int count, out int read, NativeOverlapped* ov)
        {
            if (OnWindows) return Win_ReadFile(h, buf, count, out read, ov);
            long r = (long)Posix.pread(Fd(h), buf, (UIntPtr)count, Offset(ov));
            read = r > 0 ? (int)r : 0;
            return r >= 0;
        }

        public static bool WriteFile(SafeFileHandle h, byte* buf, int count, out int written, NativeOverlapped* ov)
        {
            if (OnWindows) return Win_WriteFile(h, buf, count, out written, ov);
            long r = (long)Posix.pwrite(Fd(h), buf, (UIntPtr)count, Offset(ov));
            written = r > 0 ? (int)r : 0;
            return r >= 0;
        }

        public static bool GetFileSizeEx(SafeFileHandle h, out long size)
        {
            if (OnWindows) return Win_GetFileSizeEx(h, out size);
            size = Posix.lseek(Fd(h), 0, 2);
            return size >= 0;
        }

        public static bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method)
        {
            if (OnWindows) return Win_SetFilePointerEx(h, distance, out newPos, method);
            newPos = Posix.lseek(Fd(h), distance, (int)method);
            return newPos >= 0;
        }

        public static bool SetEndOfFile(SafeFileHandle h)
        {
            if (OnWindows) return Win_SetEndOfFile(h);
            long pos = Posix.lseek(Fd(h), 0, 1);
            return pos >= 0 && Posix.ftruncate(Fd(h), pos) == 0;
        }

        public static bool FlushFileBuffers(SafeFileHandle h)
        {
            if (OnWindows) return Win_FlushFileBuffers(h);
            return Posix.fsync(Fd(h)) == 0;
        }

        [DllImport("libc", SetLastError = true)] static extern int rename(string from, string to);

        /// <summary>MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH) on Linux: an atomic rename(2); the caller reads errno through GetLastWin32Error.</summary>
        public static bool LinuxRename(string from, string to) { return rename(from, to) == 0; }

        public static bool DeviceIoControl(SafeFileHandle h, uint code, byte* inBuf, int inSize, byte* outBuf, int outSize, out int returned, IntPtr ov)
        {
            if (OnWindows) return Win_DeviceIoControl(h, code, inBuf, inSize, outBuf, outSize, out returned, ov);
            returned = 0;
            Posix.ioctl(-1, 0, null);       // EBADF: no Windows IOCTL has a Linux meaning; a real layer translates each one it needs
            return false;
        }
    }
}
