// T-U04 probe, question 6: libc raw I/O from Mono on a regular sparse file (no block device, no privileges).
//   mono RawIoProbe.exe <folder> [<folder> ...]
// For each folder: a 6 GiB sparse file, pwrite/pread above 4 GiB, O_DIRECT with an aligned and an unaligned buffer, errno mapping
// through Marshal.GetLastWin32Error, ioctl(BLKGETSIZE64) on a non-device, and how a libc fd behaves inside a SafeFileHandle.
// C# 5; build: csc /nologo /unsafe /target:exe /out:RawIoProbe.exe RawIoProbe.cs Posix.cs
using System;
using System.IO;
using System.Runtime.InteropServices;
using DiskDuplicator.Probe;
using Microsoft.Win32.SafeHandles;

internal static unsafe class RawIoProbe
{
    static int fails;
    static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (detail != null ? "  [" + detail + "]" : ""));
        if (!ok) fails++;
    }

    static int Main(string[] args)
    {
        Console.WriteLine("runtime: " + (Type.GetType("Mono.Runtime") != null ? "Mono" : ".NET") + ", 64-bit process: " + Environment.Is64BitProcess + ", OS: " + Environment.OSVersion);
        foreach (string dir in args) Probe(dir);
        HandleProbe(args.Length > 0 ? args[0] : "/tmp");
        Console.WriteLine(fails == 0 ? "rawio OK" : "rawio FAILED: " + fails);
        return fails == 0 ? 0 : 1;
    }

    static void Probe(string dir)
    {
        Console.WriteLine("== " + dir);
        string path = Path.Combine(dir, "rawio-probe.bin");
        long size = 6L << 30;           // 6 GiB, sparse
        long at = (5L << 30) + 4096;    // above 4 GiB: needs 64-bit off_t
        int fd = Posix.open(path, Posix.O_RDWR | Posix.O_CREAT | Posix.O_TRUNC | Posix.O_CLOEXEC, Convert.ToInt32("644", 8));
        Check("open O_RDWR|O_CREAT", fd >= 0, fd < 0 ? Posix.Error(Marshal.GetLastWin32Error()) : "fd " + fd);
        if (fd < 0) return;
        Check("ftruncate to 6 GiB (sparse)", Posix.ftruncate(fd, size) == 0, null);
        Check("lseek SEEK_END = 6 GiB", Posix.lseek(fd, 0, 2) == size, null);
        byte[] pattern = new byte[4096];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = (byte)(i * 7 + 3);
        fixed (byte* p = pattern)
        {
            long w = (long)Posix.pwrite(fd, p, (UIntPtr)pattern.Length, at);
            Check("pwrite 4096 bytes at 5 GiB + 4096", w == pattern.Length, "returned " + w);
            byte[] back = new byte[4096];
            fixed (byte* b = back)
            {
                long r = (long)Posix.pread64(fd, b, (UIntPtr)back.Length, at);
                Check("pread64 the same range back", r == back.Length && Same(pattern, back), "returned " + r);
                long e = (long)Posix.pread(fd, b, (UIntPtr)back.Length, size);
                Check("pread at end of file returns 0", e == 0, "returned " + e);
            }
        }
        Check("fsync", Posix.fsync(fd) == 0, null);
        byte[] lenBuf = new byte[8];
        fixed (byte* l = lenBuf)
        {
            int rc = Posix.ioctl(fd, Posix.BLKGETSIZE64, l);
            int err = Marshal.GetLastWin32Error();
            Check("ioctl BLKGETSIZE64 on a regular file fails with ENOTTY", rc == -1 && err == 25, "rc " + rc + ", " + Posix.Error(err));
        }
        Posix.close(fd);

        // O_DIRECT: the buffer, the offset and the length must be aligned to the logical block size
        int dfd = Posix.open(path, Posix.O_RDONLY | Posix.O_DIRECT | Posix.O_CLOEXEC, 0);
        int derr = Marshal.GetLastWin32Error();
        if (dfd < 0) { Check("open O_RDONLY|O_DIRECT", false, Posix.Error(derr) + " (the file system does not support O_DIRECT)"); }
        else
        {
            Check("open O_RDONLY|O_DIRECT", true, "fd " + dfd);
            IntPtr mem;
            Posix.posix_memalign(out mem, (UIntPtr)4096, (UIntPtr)8192);
            byte* a = (byte*)mem;
            long r = (long)Posix.pread64(dfd, a, (UIntPtr)4096, at);
            bool same = r == 4096;
            for (int i = 0; i < 4096 && same; i++) same = a[i] == (byte)(i * 7 + 3);
            Check("O_DIRECT pread64, aligned buffer, at 5 GiB + 4096", same, "returned " + r);
            long u = (long)Posix.pread64(dfd, a + 1, (UIntPtr)4096, at);
            int uerr = Marshal.GetLastWin32Error();
            // Only file systems that really bypass the page cache enforce the alignment (ext4, a block device); tmpfs and the
            // Docker Desktop host share accept O_DIRECT and ignore it. Reported, not counted.
            if (u == -1 && uerr == Posix.EINVAL) Check("O_DIRECT pread64, unaligned buffer: -1/EINVAL", true, Posix.Error(uerr));
            else Console.WriteLine("INFO  O_DIRECT pread64, unaligned buffer accepted here (alignment not enforced by this file system), returned " + u);
            Posix.free(mem);
            Posix.close(dfd);
        }

        int bad = Posix.open(Path.Combine(dir, "no-such-file"), Posix.O_RDONLY, 0);
        int nerr = Marshal.GetLastWin32Error();
        Check("open of a missing file: -1/ENOENT via GetLastWin32Error", bad == -1 && nerr == Posix.ENOENT, Posix.Error(nerr));
        byte[] one = new byte[1];
        fixed (byte* o = one)
        {
            long r = (long)Posix.pread(987654, o, (UIntPtr)1, 0);
            int berr = Marshal.GetLastWin32Error();
            Check("pread on a closed fd: -1/EBADF", r == -1 && berr == Posix.EBADF, Posix.Error(berr));
        }
        File.Delete(path);
    }

    static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    // The engine keeps device handles in SafeFileHandle. Is a libc fd safe inside one under Mono, and is the handle that Mono's own
    // FileStream returns a plain fd that pread accepts?
    static void HandleProbe(string dir)
    {
        if (!Directory.Exists("/proc/self/fd")) return;
        Console.WriteLine("== SafeFileHandle and fds");
        string path = Path.Combine(dir, "handle-probe.bin");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        int fd = Posix.open(path, Posix.O_RDONLY | Posix.O_CLOEXEC, 0);
        SafeFileHandle h = new SafeFileHandle((IntPtr)fd, true);
        h.Dispose();
        bool stillOpen = File.Exists("/proc/self/fd/" + fd);
        Check("libc fd wrapped in SafeFileHandle is closed by Dispose", !stillOpen, stillOpen ? "fd " + fd + " still open: Mono's SafeFileHandle does not close foreign fds" : null);
        if (stillOpen) Posix.close(fd);

        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read))
        {
            int mfd = (int)fs.SafeFileHandle.DangerousGetHandle();
            byte[] b = new byte[4];
            long r;
            fixed (byte* p = b) r = (long)Posix.pread(mfd, p, (UIntPtr)4, 0);
            Check("FileStream.SafeFileHandle is a plain fd usable by pread", r == 4 && b[3] == 4, "handle " + mfd + ", pread returned " + r);
        }
        // NativeLinuxShim.cs hands out FileStream.SafeFileHandle and keeps the stream alive; RawDevice disposes only the handle.
        // Is the file free for an exclusive open after that (P2Tests "no file held open")?
        FileStream kept = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        SafeFileHandle sh = kept.SafeFileHandle;
        int kfd = (int)sh.DangerousGetHandle();
        sh.Dispose();
        bool fdClosed = !File.Exists("/proc/self/fd/" + kfd);
        bool exclusive;
        try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } exclusive = true; }
        catch (IOException) { exclusive = false; }
        Check("FileStream handle disposed alone: fd closed and file opens exclusively", fdClosed && exclusive, "fd closed " + fdClosed + ", exclusive open " + exclusive);
        GC.KeepAlive(kept);
        File.Delete(path);
    }
}
