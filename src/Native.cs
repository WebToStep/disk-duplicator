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
