using System;
using System.Collections.Generic;
using System.Management;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskDuplicator
{
    internal sealed class HealthAttr
    {
        public string[] Cells;
        public int State;       // 0 ok, 1 caution, 2 bad
    }

    internal sealed class HealthReport
    {
        public DiskInfo Disk;
        public int Status = -1;         // -1 unknown, 0 good, 1 caution, 2 bad
        public string Kind = "";        // HDD / SSD
        public string Firmware = "";
        public int Temp = -1;           // °C
        public long Hours = -1, Cycles = -1, Written = -1;
        public int Life = -1;           // percent of SSD life left
        public int Score = -1;          // 0..100 estimate from the counters below, -1 unknown (see Health.ComputeScore)
        // Counters the score is built from (raw values; 0 when the drive does not report them)
        public long Realloc, Pending, Uncorrectable, ReallocEvents, ReportedUncorrectable, NvmeMedia;
        public bool NvmeSevere;         // spare below its threshold, or a critical warning other than temperature
        public bool Ata;                // attribute table has the six SMART columns
        public List<HealthAttr> Attrs = new List<HealthAttr>();
        public List<string> Notes = new List<string>();

        public void Raise(int state, string note)
        {
            if (state > Status) Status = state;
            if (note != null && !Notes.Contains(note)) Notes.Add(note);
        }
    }

    /// <summary>Reads drive health directly from the drives: ATA SMART, the NVMe health log, or Windows' own counters as a fallback.</summary>
    internal static unsafe class Health
    {
        const uint SMART_RCV_DRIVE_DATA = 0x0007C088;

        public static List<HealthReport> ReadAll()
        {
            List<HealthReport> list = new List<HealthReport>();
            foreach (DiskInfo d in DiskEnumerator.List())
            {
                HealthReport r = new HealthReport();
                r.Disk = d;
                try { Read(r); } catch (Exception) { }
                ComputeScore(r);
                list.Add(r);
            }
            return list;
        }

        static double Pen(long n, double b, double step, double cap)
        {
            if (n <= 0) return 0;
            return Math.Min(cap, b + step * Math.Log(n, 2));
        }

        /// <summary>The program's own 0..100 estimate from the main S.M.A.R.T. counters (-1 when health is unknown). Call once after a report is complete.</summary>
        public static void ComputeScore(HealthReport r)
        {
            if (r.Status < 0) { r.Score = -1; return; }
            double s = 100;
            if (r.Life >= 0) s = Math.Min(s, r.Life);
            s -= Pen(r.Realloc, 5, 7, 60);
            s -= Pen(r.Pending, 10, 10, 70);
            s -= Pen(r.Uncorrectable, 10, 10, 70);
            s -= Pen(r.ReallocEvents, 3, 4, 30);
            s -= Pen(r.ReportedUncorrectable, 5, 7, 50);
            s -= Pen(r.NvmeMedia, 5, 7, 60);
            if (r.NvmeSevere) s -= 40;
            s = Math.Max(0, Math.Min(100, s));
            if (r.Status == 2) s = Math.Min(s, 35);
            else if (r.Status == 1) s = Math.Min(s, 75);
            r.Score = (int)Math.Floor(s + 0.5);
        }

        /// <summary>Colour band of a score: 0 good (80 and up), 1 caution (40 to 79), 2 bad (below 40), -1 unknown.</summary>
        public static int Band(int score)
        {
            return score < 0 ? -1 : score >= 80 ? 0 : score >= 40 ? 1 : 2;
        }

        static void Read(HealthReport r)
        {
            string path = @"\\.\PhysicalDrive" + r.Disk.Number;
            SafeFileHandle h = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); h = Native.CreateFileW(path, 0, Native.SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero); }
            using (h)
            {
                bool done = false;
                if (!h.IsInvalid)
                {
                    Describe(h, r);
                    done = r.Disk.Bus == "NVMe" ? Nvme(h, r) : Ata(h, r);
                    if (!done) done = r.Disk.Bus == "NVMe" ? Ata(h, r) : Nvme(h, r);
                }
                if (!done) Wmi(r);
            }
        }

        static bool Query(SafeFileHandle h, int propertyId, byte[] output)
        {
            byte[] q = new byte[12];
            q[0] = (byte)propertyId;
            int ret;
            fixed (byte* pq = q, po = output)
                return Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, pq, 12, po, output.Length, out ret, IntPtr.Zero);
        }

        static void Describe(SafeFileHandle h, HealthReport r)
        {
            byte[] desc = new byte[1024];
            if (Query(h, 0, desc))
            {
                int off = BitConverter.ToInt32(desc, 20);
                if (off > 0 && off < desc.Length)
                {
                    int end = off;
                    while (end < desc.Length && desc[end] != 0) end++;
                    r.Firmware = Encoding.ASCII.GetString(desc, off, end - off).Trim();
                }
            }
            byte[] seek = new byte[16];
            if (r.Disk.Bus == "NVMe") r.Kind = "SSD";
            else if (Query(h, 7, seek)) r.Kind = seek[8] != 0 ? "HDD" : "SSD";
        }

        // ---------------------------------------------------------------- ATA SMART

        static bool SmartRead(SafeFileHandle h, byte feature, byte[] data)
        {
            byte[] inb = new byte[32];
            byte[] outb = new byte[16 + 512];
            inb[0] = 0; inb[1] = 2;                 // cBufferSize = 512
            inb[4] = feature; inb[5] = 1; inb[6] = 1; inb[7] = 0x4F; inb[8] = 0xC2; inb[9] = 0xA0; inb[10] = 0xB0;
            int ret;
            bool ok;
            fixed (byte* pi = inb, po = outb)
                ok = Native.DeviceIoControl(h, SMART_RCV_DRIVE_DATA, pi, inb.Length, po, outb.Length, out ret, IntPtr.Zero);
            if (!ok || ret < 16 + 362) return false;
            Buffer.BlockCopy(outb, 16, data, 0, 512);
            return true;
        }

        static bool Ata(SafeFileHandle h, HealthReport r)
        {
            byte[] data = new byte[512], thr = new byte[512];
            if (!SmartRead(h, 0xD0, data)) return false;
            bool haveThr = SmartRead(h, 0xD1, thr);
            Dictionary<int, int> thresholds = new Dictionary<int, int>();
            if (haveThr)
                for (int i = 0; i < 30; i++)
                    if (thr[2 + i * 12] != 0) thresholds[thr[2 + i * 12]] = thr[3 + i * 12];

            r.Ata = true;
            r.Status = 0;
            int life = -1, lifeRank = 0;
            for (int i = 0; i < 30; i++)
            {
                int o = 2 + i * 12;
                int id = data[o];
                if (id == 0) continue;
                int cur = data[o + 3], worst = data[o + 4];
                long raw = 0;
                for (int b = 5; b >= 0; b--) raw = (raw << 8) | data[o + 5 + b];
                int t;
                if (!thresholds.TryGetValue(id, out t)) t = 0;

                HealthAttr a = new HealthAttr();
                string rawText = raw.ToString();
                if (id == 194 || id == 190) { int c = (int)(raw & 0xFF); rawText = c + " °C"; if (id == 194 || r.Temp < 0) r.Temp = c; }
                else if (id == 9) { r.Hours = raw & 0xFFFFFFFF; rawText = r.Hours.ToString(); }
                else if (id == 12) r.Cycles = raw & 0xFFFFFFFF;
                else if (id == 241 && raw > 0 && raw < (1L << 40)) r.Written = raw * 512;
                else if (id == 5) r.Realloc = raw;
                else if (id == 187) r.ReportedUncorrectable = raw;
                else if (id == 196) r.ReallocEvents = raw;
                else if (id == 197) r.Pending = raw;
                else if (id == 198) r.Uncorrectable = raw;

                if (t > 0 && cur <= t && cur > 0) { a.State = 2; r.Raise(2, L.F("health.note.threshold", AtaName(id))); }
                else if ((id == 5 || id == 197 || id == 198) && raw > 0)
                {
                    a.State = 1;
                    r.Raise(1, L.F(id == 5 ? "health.note.realloc" : id == 197 ? "health.note.pending" : "health.note.uncorrectable", raw));
                }
                int rank = id == 231 ? 3 : id == 169 ? 2 : (id == 177 || id == 233) ? 1 : 0;
                if (rank > lifeRank && cur > 0 && cur <= 100) { lifeRank = rank; life = cur; }

                a.Cells = new string[] { id.ToString("X2"), AtaName(id), cur.ToString(), worst.ToString(), t.ToString(), rawText };
                r.Attrs.Add(a);
            }
            if (r.Kind == "SSD" && life >= 0)
            {
                r.Life = life;
                if (life <= 10) r.Raise(1, L.F("health.note.life", life));
            }
            return r.Attrs.Count > 0;
        }

        static readonly Dictionary<int, string[]> Names = new Dictionary<int, string[]>
        {
            { 1, new[] { "Read Error Rate", "Частота ошибок чтения" } },
            { 2, new[] { "Throughput Performance", "Производительность" } },
            { 3, new[] { "Spin-Up Time", "Время раскрутки" } },
            { 4, new[] { "Start/Stop Count", "Запуски и остановки шпинделя" } },
            { 5, new[] { "Reallocated Sectors Count", "Переназначенные секторы" } },
            { 7, new[] { "Seek Error Rate", "Частота ошибок позиционирования" } },
            { 8, new[] { "Seek Time Performance", "Скорость позиционирования" } },
            { 9, new[] { "Power-On Hours", "Часы работы" } },
            { 10, new[] { "Spin Retry Count", "Повторные попытки раскрутки" } },
            { 11, new[] { "Recalibration Retries", "Повторные рекалибровки" } },
            { 12, new[] { "Power Cycle Count", "Включения" } },
            { 16, new[] { "Total LBAs Read", "Всего прочитано LBA" } },
            { 22, new[] { "Helium Level", "Уровень гелия" } },
            { 169, new[] { "Remaining Life", "Оставшийся ресурс" } },
            { 170, new[] { "Available Reserved Space", "Резервное пространство" } },
            { 171, new[] { "Program Fail Count", "Ошибки программирования" } },
            { 172, new[] { "Erase Fail Count", "Ошибки стирания" } },
            { 173, new[] { "Wear Leveling Count", "Выравнивание износа" } },
            { 174, new[] { "Unexpected Power Loss", "Неожиданные отключения питания" } },
            { 175, new[] { "Program Fail Count (Chip)", "Ошибки программирования (чип)" } },
            { 176, new[] { "Erase Fail Count (Chip)", "Ошибки стирания (чип)" } },
            { 177, new[] { "Wear Leveling Count", "Выравнивание износа" } },
            { 179, new[] { "Used Reserved Block Count", "Использовано резервных блоков" } },
            { 180, new[] { "Unused Reserved Block Count", "Свободно резервных блоков" } },
            { 181, new[] { "Program Fail Count Total", "Ошибки программирования (всего)" } },
            { 182, new[] { "Erase Fail Count Total", "Ошибки стирания (всего)" } },
            { 183, new[] { "Runtime Bad Block", "Сбойные блоки при работе" } },
            { 184, new[] { "End-to-End Error", "Сквозные ошибки" } },
            { 187, new[] { "Reported Uncorrectable Errors", "Неисправимые ошибки" } },
            { 188, new[] { "Command Timeout", "Тайм-ауты команд" } },
            { 189, new[] { "High Fly Writes", "Запись при высоком полёте головки" } },
            { 190, new[] { "Airflow Temperature", "Температура воздушного потока" } },
            { 191, new[] { "G-Sense Error Rate", "Ошибки от ударов" } },
            { 192, new[] { "Power-Off Retract Count", "Аварийные парковки" } },
            { 193, new[] { "Load/Unload Cycle Count", "Циклы парковки головок" } },
            { 194, new[] { "Temperature", "Температура" } },
            { 195, new[] { "Hardware ECC Recovered", "Исправлено аппаратным ECC" } },
            { 196, new[] { "Reallocation Event Count", "События переназначения" } },
            { 197, new[] { "Current Pending Sector Count", "Нестабильные секторы" } },
            { 198, new[] { "Uncorrectable Sector Count", "Неисправимые секторы" } },
            { 199, new[] { "UltraDMA CRC Error Count", "Ошибки CRC интерфейса" } },
            { 200, new[] { "Write Error Rate", "Частота ошибок записи" } },
            { 202, new[] { "Percent Lifetime Used", "Использовано ресурса" } },
            { 206, new[] { "Flying Height", "Высота полёта головки" } },
            { 210, new[] { "RAIN Successful Recovery", "Успешные восстановления RAIN" } },
            { 220, new[] { "Disk Shift", "Смещение диска" } },
            { 222, new[] { "Loaded Hours", "Часы под нагрузкой" } },
            { 223, new[] { "Load/Unload Retry Count", "Повторы парковки" } },
            { 226, new[] { "Load-in Time", "Время загрузки головок" } },
            { 230, new[] { "Drive Life Protection Status", "Защита ресурса" } },
            { 231, new[] { "SSD Life Left", "Оставшийся ресурс SSD" } },
            { 232, new[] { "Available Reserved Space", "Резервное пространство" } },
            { 233, new[] { "Media Wearout Indicator", "Индикатор износа" } },
            { 235, new[] { "Good Block Count", "Исправные блоки" } },
            { 240, new[] { "Head Flying Hours", "Часы полёта головок" } },
            { 241, new[] { "Total LBAs Written", "Всего записано LBA" } },
            { 242, new[] { "Total LBAs Read", "Всего прочитано LBA" } },
            { 246, new[] { "Total Host Sector Writes", "Записано секторов хостом" } },
            { 247, new[] { "Host Program Page Count", "Страниц записано хостом" } },
            { 248, new[] { "Background Program Page Count", "Страниц записано в фоне" } },
            { 249, new[] { "NAND Writes (1 GiB)", "Записано в NAND (ГиБ)" } },
            { 254, new[] { "Free Fall Protection", "Срабатывания защиты от падения" } },
        };

        static string AtaName(int id)
        {
            string[] n;
            return Names.TryGetValue(id, out n) ? n[L.Ru ? 1 : 0] : L.T("health.vendor");
        }

        // ---------------------------------------------------------------- NVMe

        static void W32(byte[] b, int off, int v) { Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 4); }

        static bool Nvme(SafeFileHandle h, HealthReport r)
        {
            // STORAGE_PROPERTY_QUERY { StorageDeviceProtocolSpecificProperty } + STORAGE_PROTOCOL_SPECIFIC_DATA + 512 bytes of log page 2
            byte[] buf = new byte[8 + 40 + 512];
            W32(buf, 0, 50); W32(buf, 4, 0);
            W32(buf, 8, 3);     // ProtocolTypeNvme
            W32(buf, 12, 2);    // NVMeDataTypeLogPage
            W32(buf, 16, 2);    // SMART / Health Information
            W32(buf, 20, 0);
            W32(buf, 24, 40);   // data offset
            W32(buf, 28, 512);  // data length
            int ret;
            bool ok;
            fixed (byte* p = buf)
                ok = Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, p, buf.Length, p, buf.Length, out ret, IntPtr.Zero);
            if (!ok || ret < 48 + 192) return false;
            const int B = 48;
            int warn = buf[B];
            int kelvin = buf[B + 1] | (buf[B + 2] << 8);
            int spare = buf[B + 3], spareThr = buf[B + 4], used = buf[B + 5];
            if (kelvin == 0 && spare == 0 && used == 0 && BitConverter.ToUInt64(buf, B + 128) == 0) return false;

            r.Status = 0;
            r.Kind = "SSD";
            r.Temp = kelvin > 0 ? kelvin - 273 : -1;
            r.Life = Math.Max(0, 100 - used);
            r.Hours = (long)Math.Min(BitConverter.ToUInt64(buf, B + 128), long.MaxValue);
            r.Cycles = (long)Math.Min(BitConverter.ToUInt64(buf, B + 112), long.MaxValue);
            ulong read = BitConverter.ToUInt64(buf, B + 32), written = BitConverter.ToUInt64(buf, B + 48);
            if (written < (1UL << 50)) r.Written = (long)written * 512000;
            ulong unsafeOff = BitConverter.ToUInt64(buf, B + 144), media = BitConverter.ToUInt64(buf, B + 160), errLog = BitConverter.ToUInt64(buf, B + 176);

            r.NvmeMedia = media > long.MaxValue ? long.MaxValue : (long)media;
            r.NvmeSevere = (warn & ~2) != 0 || spare < spareThr;
            if ((warn & ~2) != 0) r.Raise(2, L.F("health.note.critical", warn.ToString("X2")));
            if ((warn & 2) != 0) r.Raise(1, L.T("health.note.hot"));
            if (spare < spareThr) r.Raise(2, L.F("health.note.spare", spare, spareThr));
            if (used >= 90) r.Raise(1, L.F("health.note.life", Math.Max(0, 100 - used)));
            if (media > 0) r.Raise(1, L.F("health.note.media", media));

            Add(r, "nvme.warning", "0x" + warn.ToString("X2"), warn == 0 ? 0 : (warn & ~2) != 0 ? 2 : 1);
            Add(r, "nvme.temp", r.Temp >= 0 ? r.Temp + " °C" : "—", (warn & 2) != 0 ? 1 : 0);
            Add(r, "nvme.spare", spare + " %", spare < spareThr ? 2 : 0);
            Add(r, "nvme.sparethr", spareThr + " %", 0);
            Add(r, "nvme.used", used + " %", used >= 100 ? 2 : used >= 90 ? 1 : 0);
            Add(r, "nvme.read", read < (1UL << 50) ? Fmt.Size((long)read * 512000) : "—", 0);
            Add(r, "nvme.written", r.Written >= 0 ? Fmt.Size(r.Written) : "—", 0);
            Add(r, "nvme.hostreads", BitConverter.ToUInt64(buf, B + 64).ToString("N0"), 0);
            Add(r, "nvme.hostwrites", BitConverter.ToUInt64(buf, B + 80).ToString("N0"), 0);
            Add(r, "nvme.cycles", r.Cycles.ToString("N0"), 0);
            Add(r, "nvme.hours", r.Hours.ToString("N0"), 0);
            Add(r, "nvme.unsafe", unsafeOff.ToString("N0"), 0);
            Add(r, "nvme.media", media.ToString("N0"), media > 0 ? 1 : 0);
            Add(r, "nvme.errlog", errLog.ToString("N0"), 0);
            return true;
        }

        static void Add(HealthReport r, string key, string value, int state)
        {
            HealthAttr a = new HealthAttr();
            a.Cells = new string[] { L.T(key), value };
            a.State = state;
            r.Attrs.Add(a);
        }

        // ---------------------------------------------------------------- Windows counters (USB enclosures and the like)

        static void Wmi(HealthReport r)
        {
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                scope.Connect();
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId='" + r.Disk.Number + "'")))
                    foreach (ManagementObject disk in q.Get())
                    {
                        int hs = Convert.ToInt32(disk["HealthStatus"] ?? 5);
                        if (hs == 0) r.Status = 0; else if (hs == 1) r.Raise(1, L.T("health.note.windows")); else if (hs == 2) r.Raise(2, L.T("health.note.windows"));
                        int mt = Convert.ToInt32(disk["MediaType"] ?? 0);
                        if (r.Kind.Length == 0) r.Kind = mt == 3 ? "HDD" : mt == 4 ? "SSD" : "";
                        foreach (ManagementObject c in disk.GetRelated("MSFT_StorageReliabilityCounter"))
                        {
                            object v;
                            if ((v = c["Temperature"]) != null && Convert.ToInt32(v) > 0) r.Temp = Convert.ToInt32(v);
                            if ((v = c["PowerOnHours"]) != null) r.Hours = Convert.ToInt64(v);
                            if ((v = c["StartStopCycleCount"]) != null) r.Cycles = Convert.ToInt64(v);
                            if ((v = c["Wear"]) != null && r.Kind == "SSD") r.Life = Math.Max(0, 100 - Convert.ToInt32(v));
                            foreach (string name in new string[] { "ReadErrorsTotal", "ReadErrorsUncorrected", "WriteErrorsTotal", "WriteErrorsUncorrected" })
                                if ((v = c[name]) != null)
                                {
                                    HealthAttr a = new HealthAttr();
                                    a.Cells = new string[] { name, Convert.ToInt64(v).ToString("N0") };
                                    r.Attrs.Add(a);
                                }
                        }
                    }
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------- text helpers

        public static string StatusText(int status)
        {
            return L.T(status == 0 ? "health.good" : status == 1 ? "health.caution" : status == 2 ? "health.bad" : "health.unknown");
        }

        public static string HoursText(long hours)
        {
            if (hours < 0) return "—";
            if (hours < 48) return hours + " " + L.T("unit.h");
            long days = hours / 24;
            if (days < 730) return days.ToString("N0") + " " + L.T("unit.d");
            return (days / 365.0).ToString("0.0") + " " + L.T("unit.y");
        }
    }
}
