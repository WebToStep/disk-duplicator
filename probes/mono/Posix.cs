// T-U04 probe: the libc calls a Linux platform layer needs for raw I/O, as Mono P/Invoke declarations (C# 5).
// "libc" resolves to libc.so.6 under Mono on Debian (glibc); on 64-bit glibc off_t is 64-bit, so pread/pwrite take long offsets
// (pread64/pwrite64 are the same symbols' aliases there).
using System;
using System.Runtime.InteropServices;

namespace DiskDuplicator.Probe
{
    internal static unsafe class Posix
    {
        // open(2) flags, x86_64 Linux values
        public const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_CREAT = 0x40, O_EXCL = 0x80, O_TRUNC = 0x200;
        public const int O_DIRECT = 0x4000, O_SYNC = 0x101000, O_CLOEXEC = 0x80000, O_LARGEFILE = 0;   // O_LARGEFILE is 0 on x86_64

        // errno values that the engine's error classes would map from (asm-generic/errno-base.h, errno.h)
        public const int EPERM = 1, ENOENT = 2, EIO = 5, ENXIO = 6, EBADF = 9, EAGAIN = 11, ENOMEM = 12, EACCES = 13, EBUSY = 16,
                         ENODEV = 19, EINVAL = 22, EFBIG = 27, ENOSPC = 28, EROFS = 30, ETIMEDOUT = 110, ENOMEDIUM = 123, EMEDIUMTYPE = 124;

        // ioctls for block devices (linux/fs.h, scsi/sg.h, linux/hdreg.h)
        public const uint BLKGETSIZE64 = 0x80081272;    // u64 size in bytes
        public const uint BLKSSZGET = 0x1268;            // int logical sector size
        public const uint BLKPBSZGET = 0x127B;           // uint physical sector size
        public const uint BLKFLSBUF = 0x1261;            // flush buffer cache
        public const uint BLKRRPART = 0x125F;            // re-read partition table
        public const uint BLKROGET = 0x125E;             // int read-only flag
        public const uint BLKDISCARD = 0x1277;           // u64[2] range
        public const uint SG_IO = 0x2285;                // SCSI pass-through (SMART / identify through sg)
        public const uint HDIO_GET_IDENTITY = 0x030D;    // ATA identify (legacy)

        [DllImport("libc", SetLastError = true)] public static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags, int mode);
        [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] public static extern IntPtr pread(int fd, byte* buf, UIntPtr count, long offset);
        [DllImport("libc", SetLastError = true)] public static extern IntPtr pwrite(int fd, byte* buf, UIntPtr count, long offset);
        [DllImport("libc", SetLastError = true, EntryPoint = "pread64")] public static extern IntPtr pread64(int fd, byte* buf, UIntPtr count, long offset);
        [DllImport("libc", SetLastError = true, EntryPoint = "pwrite64")] public static extern IntPtr pwrite64(int fd, byte* buf, UIntPtr count, long offset);
        [DllImport("libc", SetLastError = true)] public static extern long lseek(int fd, long offset, int whence);
        [DllImport("libc", SetLastError = true)] public static extern int ftruncate(int fd, long length);
        [DllImport("libc", SetLastError = true)] public static extern int fsync(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int fdatasync(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int ioctl(int fd, uint request, byte* arg);
        [DllImport("libc", SetLastError = true)] public static extern int posix_memalign(out IntPtr p, UIntPtr align, UIntPtr size);
        [DllImport("libc")] public static extern void free(IntPtr p);
        [DllImport("libc")] public static extern IntPtr strerror(int errnum);

        public static string Error(int errno) { return Marshal.PtrToStringAnsi(strerror(errno)) + " (errno " + errno + ")"; }
    }
}
