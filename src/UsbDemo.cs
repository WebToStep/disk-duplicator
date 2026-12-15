using System;
using System.Collections.Generic;

namespace DiskDuplicator
{
    /// <summary>
    /// Sample disks for the screenshots of the Bootable USB page (--screenshot ... usb ...): the same internal disk and SanDisk drive as the other
    /// demo screens, plus a drive made by this program. Nothing here touches a disk; the page runs the real UsbPlan.Check on these records and
    /// takes what UsbStick.Inspect would have said from Stick().
    /// </summary>
    internal static class UsbDemo
    {
        const long MiB = 1024 * 1024;
        const long GiB = 1024 * MiB;

        static DiskInfo Disk(int number, string model, string bus, long size, string serial)
        {
            DiskInfo d = new DiskInfo();
            d.Number = number; d.Model = model; d.Bus = bus; d.Size = size; d.Serial = serial; d.ProtectionKnown = true;
            return d;
        }

        static VolumeInfo Vol(int disk, long offset, long length, string letters, string fs, string label)
        {
            VolumeInfo v = new VolumeInfo();
            v.DiskNumber = disk; v.Offset = offset; v.Length = length; v.Letters = letters; v.FileSystem = fs; v.Label = label;
            return v;
        }

        public const int InternalNumber = 0, BlankNumber = 1, OursNumber = 2;

        /// <summary>Disk 0: the system disk. Disk 1: a SanDisk drive with an old exFAT volume (a foreign drive). Disk 2: a drive made by this program.</summary>
        public static List<DiskInfo> Disks()
        {
            List<DiskInfo> list = new List<DiskInfo>();

            DiskInfo a = Disk(InternalNumber, "Samsung SSD 990 PRO 1TB", "NVMe", 1000204886016, "S7DEMO0000000001");
            a.IsSystem = true; a.IsBoot = true;
            a.Volumes.Add(Vol(0, 1 * MiB, 100 * MiB, "", "FAT32", ""));
            a.Volumes.Add(Vol(0, 117 * MiB, 930 * GiB, "C:", "NTFS", "Windows"));
            list.Add(a);

            DiskInfo b = Disk(BlankNumber, "SanDisk Extreme 55AE", "USB", 500107862016, "DEMO-USB-0003");
            b.Volumes.Add(Vol(1, 1 * MiB, 465 * GiB, "E:", "exFAT", "SanDisk"));
            list.Add(b);

            DiskInfo c = Disk(OursNumber, "Kingston DataTraveler 3.0", "USB", 30943995904, "DEMO-USB-0007");
            c.Volumes.Add(Vol(2, 1 * MiB, 2 * GiB, "", "FAT32", "DDBOOT"));
            c.Volumes.Add(Vol(2, 2 * GiB + 1 * MiB, 26 * GiB, "F:", "exFAT", "DDDATA"));
            list.Add(c);
            return list;
        }

        /// <summary>What UsbStick.Inspect would report for a demo disk.</summary>
        public static UsbStickInfo Stick(DiskInfo d)
        {
            UsbStickInfo r = new UsbStickInfo();
            if (d.Number == OursNumber)
            {
                r.State = Program.DemoUsb == "incomplete" ? UsbStickState.OursIncomplete : Program.DemoUsb == "interrupted" ? UsbStickState.OursUpdateInterrupted : UsbStickState.Ours;
                r.Base = "base-3"; r.App = "2.5.0"; r.Lang = "en"; r.Created = "2026-10-14T09:30:00Z";
            }
            else r.State = UsbStickState.Foreign;
            return r;
        }
    }
}
