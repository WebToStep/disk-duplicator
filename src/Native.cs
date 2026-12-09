using System;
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

        [DllImport("kernel32.dll")]
        public static extern uint SetErrorMode(uint mode);

        [DllImport("kernel32.dll")]
        public static extern bool AttachConsole(int pid);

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
    }

    /// <summary>Positional, sector-aligned access to a physical disk, a volume, a snapshot or a plain file.</summary>
    internal sealed unsafe class RawDevice : IDisposable
    {
        public SafeFileHandle Handle;
        public long Length;
        public int SectorSize = 512;
        public bool IsDevice;
        public long BadBytes;
        public string Path;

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

        public void ReadAt(long offset, byte[] buf, int bufOffset, int count)
        {
            int done = 0;
            fixed (byte* p = buf)
            {
                while (done < count)
                {
                    NativeOverlapped ov = new NativeOverlapped();
                    long o = offset + done;
                    ov.OffsetLow = (int)(o & 0xFFFFFFFF);
                    ov.OffsetHigh = (int)(o >> 32);
                    int got;
                    if (!Native.ReadFile(Handle, p + bufOffset + done, count - done, out got, &ov))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (got == 0) throw new EndOfStreamException();
                    done += got;
                }
            }
        }

        /// <summary>Reads like ReadAt, but unreadable sectors are replaced with zeros and counted.</summary>
        public void ReadAtTolerant(long offset, byte[] buf, int bufOffset, int count)
        {
            try { ReadAt(offset, buf, bufOffset, count); return; }
            catch (Win32Exception) { if (!IsDevice) throw; }
            const int Piece = 65536;
            for (int o = 0; o < count; o += Piece)
            {
                int n = Math.Min(Piece, count - o);
                try { ReadAt(offset + o, buf, bufOffset + o, n); continue; }
                catch (Win32Exception) { }
                for (int s = 0; s < n; s += SectorSize)
                {
                    int m = Math.Min(SectorSize, n - s);
                    try { ReadAt(offset + o + s, buf, bufOffset + o + s, m); }
                    catch (Win32Exception)
                    {
                        Array.Clear(buf, bufOffset + o + s, m);
                        BadBytes += m;
                    }
                }
            }
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
            int done = 0;
            fixed (byte* p = buf)
            {
                while (done < count)
                {
                    NativeOverlapped ov = new NativeOverlapped();
                    long o = offset + done;
                    ov.OffsetLow = (int)(o & 0xFFFFFFFF);
                    ov.OffsetHigh = (int)(o >> 32);
                    int put;
                    if (!Native.WriteFile(Handle, p + bufOffset + done, count - done, out put, &ov))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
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
}
