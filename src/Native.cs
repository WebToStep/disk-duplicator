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
        public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
        public const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;
        public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;
        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        public const uint IOCTL_DISK_DELETE_DRIVE_LAYOUT = 0x0007C100;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        public const uint IOCTL_STORAGE_CHECK_VERIFY = 0x002D4800;
        public const uint FSCTL_SET_SPARSE = 0x000900C4;
        public const uint FSCTL_SET_ZERO_DATA = 0x000980C8;

        public const int ERROR_MORE_DATA = 234;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetDiskFreeSpaceExW(string dir, out long freeToCaller, out long total, out long totalFree);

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
        public static extern bool GetVolumePathNameW(string path, StringBuilder volumePath, int len);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int len);

        /// <summary>The volume (\\?\Volume{guid}\) holding a path, or null. Never throws.</summary>
        public static string VolumeOf(string path)
        {
            try
            {
                StringBuilder mp = new StringBuilder(1024), vn = new StringBuilder(260);
                if (!GetVolumePathNameW(System.IO.Path.GetFullPath(path), mp, mp.Capacity)) return null;
                string m = mp.ToString();
                if (!m.EndsWith("\\")) m += "\\";
                if (!GetVolumeNameForVolumeMountPointW(m, vn, vn.Capacity)) return null;
                return vn.ToString();
            }
            catch (Exception) { return null; }
        }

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

    /// <summary>What a Win32 error on raw-device I/O says about the device.</summary>
    internal enum IoClass { Media, Lost, Unknown }

    internal static class IoErrors
    {
        /// <summary>
        /// Media: a damaged spot, the rest of the device is fine. Lost: the device is gone or does not answer.
        /// Unknown: anything else; never treated as a bad spot.
        /// </summary>
        public static IoClass Classify(int code)
        {
            switch (code)
            {
                case 23:    // ERROR_CRC
                case 25:    // ERROR_SEEK
                case 27:    // ERROR_SECTOR_NOT_FOUND
                case 30:    // ERROR_READ_FAULT
                case 1117:  // ERROR_IO_DEVICE (also seen after a bus reset; the probe that follows every error tells them apart)
                case 1127:  // ERROR_DISK_OPERATION_FAILED
                    return IoClass.Media;
                case 6:     // ERROR_INVALID_HANDLE
                case 20:    // ERROR_BAD_UNIT
                case 21:    // ERROR_NOT_READY
                case 22:    // ERROR_BAD_COMMAND
                case 31:    // ERROR_GEN_FAILURE
                case 55:    // ERROR_DEV_NOT_EXIST
                case 121:   // ERROR_SEM_TIMEOUT
                case 433:   // ERROR_NO_SUCH_DEVICE
                case 995:   // ERROR_OPERATION_ABORTED
                case 1006:  // ERROR_FILE_INVALID
                case 1110:  // ERROR_MEDIA_CHANGED
                case 1112:  // ERROR_NO_MEDIA_IN_DRIVE
                case 1167:  // ERROR_DEVICE_NOT_CONNECTED
                case 1617:  // ERROR_DEVICE_REMOVED
                    return IoClass.Lost;
                default:
                    return IoClass.Unknown;
            }
        }

        public static string SystemMessage(int code)
        {
            try { return new Win32Exception(code).Message; }
            catch (Exception) { return "error " + code; }
        }
    }

    /// <summary>A failed read, write or flush on a RawDevice. A Win32Exception, so existing handlers keep working.</summary>
    internal sealed class RawIoException : Win32Exception
    {
        public readonly string Op;
        public readonly long Offset;
        public readonly int Count;
        public readonly int ElapsedMs;

        public RawIoException(int code, string message, string op, long offset, int count, int elapsedMs) : base(code, message)
        {
            Op = op; Offset = offset; Count = count; ElapsedMs = elapsedMs;
        }
    }

    /// <summary>The disk stopped answering in the middle of a job (unplugged, link reset, power): never a bad sector.</summary>
    internal sealed class DeviceLostException : IOException
    {
        public readonly string Role;
        public readonly long Offset;
        public readonly int Code;

        public DeviceLostException(string role, long offset, int code)
            : base(Text(role, offset, code))
        {
            Role = role; Offset = offset; Code = code;
        }

        static string Text(string role, long offset, int code)
        {
            long at = Math.Max(0, offset);
            return L.F(role == "target" ? "err.lost.target" : "err.lost.source", Fmt.Size(at), at, code, IoErrors.SystemMessage(code));
        }
    }

    /// <summary>A media error on a source that still answers, raised instead of zero-filling (rescue copy, see RescueJob).</summary>
    internal sealed class MediaErrorException : IOException
    {
        public readonly long Offset;
        public readonly int Count, ElapsedMs, Code;

        public MediaErrorException(RawIoException e) : base(e.Message, e)
        {
            Offset = e.Offset; Count = e.Count; ElapsedMs = e.ElapsedMs; Code = e.NativeErrorCode;
        }
    }

    internal delegate void RawRead(long offset, byte[] buf, int bufOffset, int count);
    internal delegate bool RawProbe(out int code);

    /// <summary>Unreadable areas of one source device that were replaced with zeros.</summary>
    internal sealed class BadStats
    {
        public long Bytes, First = -1, LastEnd;
        public int Areas;
        public bool Warned;     // more than TolerantRead.WarnBytes zero-filled

        public void Add(string role, long offset, int len, string why)
        {
            Bytes += len; Areas++;
            if (First < 0 || offset < First) First = offset;
            if (offset + len > LastEnd) LastEnd = offset + len;
            if (Areas <= 50) DiagLog.Warn(role + ": zero-filled " + len + " bytes at offset " + offset + " (" + why + ")");
            else if (Areas == 51) DiagLog.Warn(role + ": more zero-filled areas follow; from now on only the summary is logged");
            if (!Warned && Bytes > TolerantRead.WarnBytes)
            {
                Warned = true;
                DiagLog.Warn(role + ": more than " + (TolerantRead.WarnBytes >> 20) + " MiB zero-filled so far; the disk is badly damaged, continuing");
            }
        }

        public void Summary(string role, int sectorSize)
        {
            if (Bytes == 0) return;
            DiagLog.Warn(role + ": bad-sector summary: " + (Bytes + sectorSize - 1) / sectorSize + " unreadable sectors (" + Bytes + " bytes) in " + Areas +
                         " zero-filled areas, first at offset " + First + ", last area ends at offset " + LastEnd);
        }
    }

    /// <summary>
    /// Reading a source that may have damaged areas. Only a media error (IoErrors.Media) on a device that still answers
    /// becomes zeros; a vanished device or an unexplained error stops the job, so a copy is never silently wrong.
    /// </summary>
    internal static class TolerantRead
    {
        public const int Piece = 65536;
        public const int SlowFailMs = 10000;
        public const int MaxFailedRun = 16;
        public const long WarnBytes = 64L << 20;

        static RawIoException Try(RawRead read, long offset, byte[] buf, int bo, int n)
        {
            try { read(offset, buf, bo, n); return null; }
            catch (RawIoException e) { return e; }
        }

        /// <summary>Throws unless the error is a media error and the device still answers.</summary>
        public static void Judge(RawIoException e, RawProbe probe, string role)
        {
            int code = e.NativeErrorCode;
            IoClass c = IoErrors.Classify(code);
            if (c == IoClass.Lost)
            {
                DiagLog.Error(role + ": error " + code + " at offset " + e.Offset + " means the device is gone or not responding: aborted, nothing zero-filled");
                throw new DeviceLostException(role, e.Offset, code);
            }
            int pc;
            int t0 = Environment.TickCount;
            bool alive = probe(out pc);
            int el = Environment.TickCount - t0;
            if (!alive)
            {
                DiagLog.Error(role + ": the device does not answer after error " + code + " at offset " + e.Offset + " (probe error " + pc + " " + IoErrors.SystemMessage(pc) + ", " + el + " ms): aborted, nothing zero-filled");
                throw new DeviceLostException(role, e.Offset, code);
            }
            if (c == IoClass.Unknown)
            {
                DiagLog.Error(role + ": error " + code + " at offset " + e.Offset + " is not a known media error (the device still answers): aborted, nothing zero-filled");
                throw new IOException(L.F("err.readat", e.Offset, code, IoErrors.SystemMessage(code)), e);
            }
        }

        static void Fill(byte[] buf, int bo, int n, long offset, BadStats bad, string role, string why)
        {
            Array.Clear(buf, bo, n);
            bad.Add(role, offset, n, why);
        }

        /// <summary>
        /// One read; on a media error the range is read again in 64 KiB pieces and then sector by sector, and what stays
        /// unreadable becomes zeros. Limits, so a damaged area is not hammered with thousands of slow failing reads (that can
        /// make the controller reset the link and drop the drive):
        ///  - a failed read that took over 10 s: the rest of that 64 KiB piece is zero-filled without further reads;
        ///  - 16 failed sector reads in a row: the rest of that piece is zero-filled without further reads;
        ///  - over 64 MiB zero-filled in total: one warning in the diagnostic log, then the copy goes on.
        /// </summary>
        public static void Read(RawRead read, RawProbe probe, string role, int sector, long offset, byte[] buf, int bo, int count, BadStats bad)
        {
            RawIoException e = Try(read, offset, buf, bo, count);
            if (e == null) return;
            Judge(e, probe, role);
            DiagLog.Warn(role + ": media error in " + count + " bytes at offset " + offset + "; retrying in 64 KiB pieces");
            for (int o = 0; o < count; o += Piece)
            {
                int n = Math.Min(Piece, count - o);
                e = Try(read, offset + o, buf, bo + o, n);
                if (e == null) continue;
                Judge(e, probe, role);
                if (e.ElapsedMs > SlowFailMs)
                {
                    Fill(buf, bo + o, n, offset + o, bad, role, "the failed read took " + e.ElapsedMs + " ms; no sector-by-sector retries");
                    continue;
                }
                int run = 0;
                for (int s = 0; s < n; s += sector)
                {
                    if (run >= MaxFailedRun)
                    {
                        Fill(buf, bo + o + s, n - s, offset + o + s, bad, role, MaxFailedRun + " sector reads in a row failed; rest of the piece not read");
                        break;
                    }
                    int m = Math.Min(sector, n - s);
                    e = Try(read, offset + o + s, buf, bo + o + s, m);
                    if (e == null) { run = 0; continue; }
                    Judge(e, probe, role);
                    Fill(buf, bo + o + s, m, offset + o + s, bad, role, "unreadable sector, error " + e.NativeErrorCode);
                    run++;
                    if (e.ElapsedMs > SlowFailMs && s + m < n)
                    {
                        Fill(buf, bo + o + s + m, n - s - m, offset + o + s + m, bad, role, "the failed sector read took " + e.ElapsedMs + " ms; rest of the piece not read");
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Positional, sector-aligned access to a physical disk, a volume, a snapshot or a plain file.</summary>
    internal sealed unsafe class RawDevice : IDisposable
    {
        public SafeFileHandle Handle;
        public long Length;
        public int SectorSize = 512;
        public bool IsDevice;
        public string Path;
        public string Role = "device";      // "source", "target", "source snapshot": for messages and the diagnostic log
        public bool WatchLoss;              // physical disk of a job: a vanished device is reported as DeviceLostException
        public readonly BadStats Bad = new BadStats();
        public long BadBytes { get { return Bad.Bytes; } }
#if VERIFYTEST
        public TestFaults Faults;           // test builds only: simulated bad areas and a vanishing device (build\test-engine.ps1)
        public TestTargetFaults TFaults;    // test builds only: a target whose write cache is lost (build\test-engine.ps1)
#endif

        const int SlowMs = 2000;
        int errorsLogged, errorsTotal;
        RawRead rawRead;
        RawProbe probe;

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

        // Timing uses Environment.TickCount around each call: no extra system call in the normal path.
        void ReadRaw(long offset, byte[] buf, int bufOffset, int count)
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
#if VERIFYTEST
                    int fc, fms;
                    if (Faults != null && Faults.Fail(o, count - done, out fc, out fms)) throw Failed("read", o, count - done, fc, fms, IoErrors.SystemMessage(fc));
                    if (TFaults != null) TFaults.Read(Role, o);
#endif
                    int t0 = Environment.TickCount;
                    bool ok = Native.ReadFile(Handle, p + bufOffset + done, count - done, out got, &ov);
                    int el = Environment.TickCount - t0;
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw Failed("read", o, count - done, err, el, IoErrors.SystemMessage(err));
                    }
                    if (el > SlowMs) Slow("read", o, count - done, el);
                    if (got == 0) throw new EndOfStreamException();
                    done += got;
                }
            }
        }

        RawIoException Failed(string op, long offset, int count, int err, int el, string message)
        {
            errorsTotal++;
            if (errorsLogged < 100)
            {
                errorsLogged++;
                DiagLog.Warn(Role + ": " + op + " failed at offset " + offset + ", " + count + " bytes: Win32 error " + err + " (" + IoErrors.SystemMessage(err) + "), " +
                             el + " ms, class " + IoErrors.Classify(err).ToString().ToLowerInvariant() + (IsDevice ? "" : " (plain file)"));
                if (errorsLogged == 100) DiagLog.Warn(Role + ": further I/O errors on this device are only counted");
            }
            return new RawIoException(err, message, op, offset, count, el);
        }

        void Slow(string op, long offset, int count, int el)
        {
            DiagLog.Warn(Role + ": slow " + op + " at offset " + offset + ", " + count + " bytes: " + el + " ms");
        }

        /// <summary>Asks the device whether it still answers (after an error only). Never throws.</summary>
        public bool Answers(out int code)
        {
            code = 0;
            try
            {
                if (Handle == null || Handle.IsInvalid || Handle.IsClosed) { code = 6; return false; }
#if VERIFYTEST
                if (Faults != null && Faults.Lost) { code = 1167; return false; }
#endif
                if (!IsDevice) return true;
                if (Native.Ioctl(Handle, Native.IOCTL_STORAGE_CHECK_VERIFY)) return true;
                code = Marshal.GetLastWin32Error();
                if (IoErrors.Classify(code) == IoClass.Lost) return false;
                // Not supported, or some other answer: the stack still talks to us; the length query must work too.
                byte[] len = new byte[8];
                if (Native.IoctlOut(Handle, Native.IOCTL_DISK_GET_LENGTH_INFO, len)) return true;
                code = Marshal.GetLastWin32Error();
                return false;
            }
            catch (Exception) { return false; }
        }

        /// <summary>For a watched disk: throws DeviceLostException when the error says the device is gone or it no longer answers.</summary>
        void CheckLost(RawIoException e)
        {
            int code = e.NativeErrorCode;
            if (IoErrors.Classify(code) == IoClass.Lost)
            {
                DiagLog.Error(Role + ": error " + code + " during " + e.Op + " means the device is gone or not responding: aborted");
                throw new DeviceLostException(Role, e.Offset, code);
            }
            int pc;
            if (!Answers(out pc))
            {
                DiagLog.Error(Role + ": the device does not answer after error " + code + " during " + e.Op + " (probe error " + pc + "): aborted");
                throw new DeviceLostException(Role, e.Offset, code);
            }
        }

        public void ReadAt(long offset, byte[] buf, int bufOffset, int count)
        {
            try { ReadRaw(offset, buf, bufOffset, count); }
            catch (RawIoException e)
            {
                if (WatchLoss) CheckLost(e);
                throw;
            }
        }

        /// <summary>
        /// Reads like ReadAt; a media error on a device that still answers becomes a MediaErrorException (nothing is retried
        /// or zero-filled here: the rescue copy decides when to come back). A vanished device or an unknown error throws as in TolerantRead.Judge.
        /// </summary>
        public void ReadAtStrict(long offset, byte[] buf, int bufOffset, int count)
        {
            try { ReadRaw(offset, buf, bufOffset, count); }
            catch (RawIoException e)
            {
                if (rawRead == null) { rawRead = ReadRaw; probe = Answers; }
                TolerantRead.Judge(e, probe, Role);
                throw new MediaErrorException(e);
            }
        }

        /// <summary>Creates (or replaces) a sparse file of the given length; null when the file system has no sparse files.</summary>
        public static RawDevice OpenSparse(string path, long length)
        {
            RawDevice d = new RawDevice();
            d.Path = path;
            d.Role = "rescue side file";
            d.Handle = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE, 0, IntPtr.Zero, 2 /* CREATE_ALWAYS */, 0, IntPtr.Zero);
            if (d.Handle.IsInvalid) throw OpenError(path);
            long pos;
            if (!Native.Ioctl(d.Handle, Native.FSCTL_SET_SPARSE))
            {
                d.Handle.Dispose(); d.Handle = null;
                try { File.Delete(path); } catch (Exception) { }
                return null;
            }
            if (!Native.SetFilePointerEx(d.Handle, length, out pos, 0) || !Native.SetEndOfFile(d.Handle))
            {
                int err = Marshal.GetLastWin32Error();
                d.Dispose();
                throw new IOException(L.F("err.open", path, new Win32Exception(err).Message));
            }
            d.Length = length;
            return d;
        }

        /// <summary>Sparse files: gives the space of a range back to the file system (it reads as zeros). Returns whether that worked. Never throws.</summary>
        public bool ZeroData(long offset, long length)
        {
            try
            {
                long* z = stackalloc long[2];
                z[0] = offset; z[1] = offset + length;
                int ret;
                return Native.DeviceIoControl(Handle, Native.FSCTL_SET_ZERO_DATA, (byte*)z, 16, null, 0, out ret, IntPtr.Zero);
            }
            catch (Exception) { return false; }
        }

        /// <summary>Reads like ReadAt, but on a disk unreadable sectors are replaced with zeros and counted (see TolerantRead).</summary>
        public void ReadAtTolerant(long offset, byte[] buf, int bufOffset, int count)
        {
            if (!IsDevice) { ReadAt(offset, buf, bufOffset, count); return; }
            if (rawRead == null) { rawRead = ReadRaw; probe = Answers; }
            TolerantRead.Read(rawRead, probe, Role, SectorSize, offset, buf, bufOffset, count, Bad);
        }

        public void WriteAt(long offset, byte[] buf, int bufOffset, int count)
        {
#if VERIFYTEST
            if (TFaults != null && TFaults.Write(Role, offset, count)) return;      // "acknowledged" by the simulated cache, never stored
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
                    int put;
                    int t0 = Environment.TickCount;
                    bool ok = Native.WriteFile(Handle, p + bufOffset + done, count - done, out put, &ov);
                    int el = Environment.TickCount - t0;
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        RawIoException e = Failed("write", o, count - done, err, el, L.F("err.writeat", o, err, IoErrors.SystemMessage(err)));
                        if (WatchLoss) CheckLost(e);
                        DiagLog.Error(Role + ": write error at offset " + o + ": aborted (no retries)");
                        throw e;
                    }
                    if (el > SlowMs) Slow("write", o, count - done, el);
                    if (put == 0) throw new IOException("write returned 0");
                    done += put;
                }
            }
        }

        /// <summary>Flushes; a failure is logged and, as before, otherwise ignored, unless a watched disk has vanished.</summary>
        public void Flush()
        {
            int t0 = Environment.TickCount;
            bool ok = Native.FlushFileBuffers(Handle);
            int el = Environment.TickCount - t0;
            if (ok) { if (el > SlowMs) Slow("flush", 0, 0, el); return; }
            int err = Marshal.GetLastWin32Error();
            RawIoException e = Failed("flush", -1, 0, err, el, IoErrors.SystemMessage(err));
            if (WatchLoss) CheckLost(e);
            DiagLog.Warn(Role + ": flush error ignored (the device still answers)");
        }

        /// <summary>Flushes and throws when that fails (DeviceLostException for a vanished watched disk, otherwise an IOException).</summary>
        public void FlushStrict()
        {
#if VERIFYTEST
            if (TFaults != null) TFaults.Flush(Role);
#endif
            int t0 = Environment.TickCount;
            bool ok = Native.FlushFileBuffers(Handle);
            int el = Environment.TickCount - t0;
            if (ok) { if (el > SlowMs) Slow("flush", 0, 0, el); return; }
            int err = Marshal.GetLastWin32Error();
            RawIoException e = Failed("flush", -1, 0, err, el, IoErrors.SystemMessage(err));
            if (WatchLoss) CheckLost(e);
            throw new IOException(Role + ": flush failed: " + IoErrors.SystemMessage(err) + " (error " + err + ")");
        }

        /// <summary>A control call whose failure is only logged (the caller ignored it before too). Returns whether it worked.</summary>
        public bool Ioctl(uint code, string name)
        {
            int t0 = Environment.TickCount;
            if (Native.Ioctl(Handle, code)) return true;
            int err = Marshal.GetLastWin32Error();
            Failed(name, -1, 0, err, Environment.TickCount - t0, IoErrors.SystemMessage(err));
            return false;
        }

        public void Dispose()
        {
            if (Handle == null) return;
#if VERIFYTEST
            if (Faults != null) DiagLog.Info("test hook: " + Role + " reads: " + Faults.Reads + " calls, " + Faults.ReadBytes + " bytes, lowest offset read " + (Faults.Reads > 0 ? Faults.Lowest : -1));
#endif
            if (Bad.Bytes > 0) Bad.Summary(Role, SectorSize);
            if (errorsTotal > errorsLogged) DiagLog.Warn(Role + ": " + errorsTotal + " I/O errors in total, " + errorsLogged + " logged one by one");
            Handle.Dispose(); Handle = null;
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
