using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;

namespace DiskDuplicator
{
    // ------------------------------------------------------------------------------------------
    //  T-S02: "Shrink C: by N" for the planner's "move" refusal (the data of a source volume lies close to its end).
    //
    //  The volume is shrunk by Windows itself (the same online resize as Disk Management): MSFT_Partition.GetSupportedSize and
    //  MSFT_Partition.Resize. This program writes nothing to the source disk, neither NTFS structures nor the partition table.
    //  Decide() is the whole decision and needs no WMI (checked by the shrink self-test).
    // ------------------------------------------------------------------------------------------

    /// <summary>What to do about a volume that has to give up Needed bytes.</summary>
    internal sealed class ShrinkDecision
    {
        public bool Can;
        public long Needed, Current;
        public long NewSize, By;        // Can: the size to resize to and what that frees
        public long CanFree;            // the most Windows can free now
    }

    internal static class VolumeShrink
    {
        const long MiB = 1L << 20;

        /// <summary>
        /// Taken off on top of what the plan needs: Windows may round the size of a partition up to its own alignment, and the plan
        /// that follows has no other slack (a volume shrunk right to its data must not be a few sectors too long). Given up when
        /// Windows cannot go that far but can free exactly what is needed.
        /// </summary>
        public const long Headroom = 64 * MiB;

        /// <summary>current: the partition now; min, max: what GetSupportedSize answered; needed: bytes the plan wants freed.</summary>
        public static ShrinkDecision Decide(long current, long min, long max, long needed)
        {
            ShrinkDecision d = new ShrinkDecision();
            d.Current = current; d.Needed = needed;
            if (min <= 0 || current <= 0) return d;
            d.CanFree = Math.Max(0, current - min);
            long most = current - needed;               // the longest the volume may stay
            if (needed <= 0 || most <= 0 || min > most) return d;
            long size = (most - Headroom) / MiB * MiB;
            if (size < min) size = most / MiB * MiB;
            if (size < min) size = min;
            if (size <= 0 || size >= current || size > max) return d;
            d.Can = true; d.NewSize = size; d.By = current - size;
            return d;
        }

        // ---- Windows ----

        /// <summary>Asks Windows how far the partition at this offset can shrink. Read-only. Throws IOException with the reason.</summary>
        public static ShrinkDecision Query(int disk, long offset, long length, long needed)
        {
            try
            {
                using (ManagementObject part = Find(disk, offset, length))
                {
                    long min, max;
                    Supported(part, out min, out max);
                    ShrinkDecision d = Decide(length, min, max, needed);
                    DiagLog.Info("volume shrink: disk " + disk + " offset " + offset + " size " + length + ": Windows supports " + min + ".." + max +
                                 ", needed " + needed + " -> " + (d.Can ? "new size " + d.NewSize : "cannot"));
                    return d;
                }
            }
            catch (ManagementException e) { throw new IOException(e.Message.Trim(), e); }
            catch (System.Runtime.InteropServices.COMException e) { throw new IOException(e.Message.Trim(), e); }
        }

        /// <summary>
        /// Shrinks the planner's volume to newSize bytes, after the user has confirmed exactly that. Everything is read again first:
        /// the disks (a swapped disk is never resized), the plan, the partition and what Windows supports. target may be null (the
        /// test hook gives a size only). Returns the new size of the partition. Throws IOException with the reason.
        /// </summary>
        public static long Execute(DiskInfo source, DiskInfo target, long targetSize, long offset, long length, long newSize)
        {
            DiagLog.Info("volume shrink: asked: disk " + source.Number + " (" + DiskIdentity.Describe(source) + "), partition at " + offset + ", " + length + " -> " + newSize + " bytes, for a target of " + targetSize);
            try
            {
                List<DiskInfo> disks = DiskEnumerator.List();
                DiskInfo now = Same(disks, source);
                if (target != null) Same(disks, target);
                bool ntfs = false;
                foreach (VolumeInfo v in now.Volumes) if (v.Offset == offset && v.SingleExtent && v.FileSystem == "NTFS") ntfs = true;
                if (!ntfs) throw new IOException(L.T("err.resize.changed"));
                ShrinkPlan plan = FitCheck.ForDisk(now, targetSize);
                if (plan.Case != "move" || plan.MoveVolume == null || plan.MoveVolume.Start != offset || plan.MoveVolume.Length != length ||
                    newSize >= length || newSize > length - plan.MoveBytes)
                    throw new IOException(L.T("err.resize.changed"));
                using (ManagementObject part = Find(now.Number, offset, length))
                {
                    long min, max;
                    Supported(part, out min, out max);
                    if (newSize < min || newSize > max) throw new IOException(L.F("err.resize.unsupported", Fmt.Size(Math.Max(0, length - min))));
                    using (ManagementBaseObject inp = part.GetMethodParameters("Resize"))
                    {
                        inp["Size"] = (ulong)newSize;
                        DiagLog.Info("volume shrink: MSFT_Partition.Resize(" + newSize + ")");
                        using (ManagementBaseObject outp = part.InvokeMethod("Resize", inp, null)) Status("Resize", outp);
                    }
                }
                long after = SizeAt(now.Number, offset);
                DiagLog.Info("volume shrink: done, the partition is now " + after + " bytes");
                return after;
            }
            catch (ManagementException e) { DiagLog.Error("volume shrink: " + e.Message); throw new IOException(e.Message.Trim(), e); }
            catch (System.Runtime.InteropServices.COMException e) { DiagLog.Error("volume shrink: " + e.Message); throw new IOException(e.Message.Trim(), e); }
            catch (Exception e) { DiagLog.Error("volume shrink: " + e.Message); throw; }
        }

        static DiskInfo Same(List<DiskInfo> disks, DiskInfo chosen)
        {
            DiskInfo now = null;
            foreach (DiskInfo d in disks) if (d.Number == chosen.Number) now = d;
            if (!DiskIdentity.SameDisk(chosen, now)) throw new IOException(DiskIdentity.ChangedMessage(chosen.Number, now));
            return now;
        }

        static ManagementObject At(int disk, long offset)
        {
            ManagementScope scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Options.EnablePrivileges = true;
            scope.Connect();
            using (ManagementObjectSearcher q = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Partition WHERE DiskNumber=" + disk.ToString(CultureInfo.InvariantCulture))))
                foreach (ManagementObject p in q.Get())
                {
                    if (Convert.ToInt64(p["Offset"], CultureInfo.InvariantCulture) == offset) return p;
                    p.Dispose();
                }
            throw new IOException(L.T("err.resize.nopart"));
        }

        /// <summary>The partition of this disk that starts there and has this size, and may be written to.</summary>
        static ManagementObject Find(int disk, long offset, long length)
        {
            ManagementObject p = At(disk, offset);
            if (Convert.ToInt64(p["Size"], CultureInfo.InvariantCulture) != length) { p.Dispose(); throw new IOException(L.T("err.resize.changed")); }
            if (object.Equals(p["IsReadOnly"], true)) { p.Dispose(); throw new IOException(L.T("err.resize.readonly")); }
            return p;
        }

        static long SizeAt(int disk, long offset)
        {
            using (ManagementObject p = At(disk, offset)) return Convert.ToInt64(p["Size"], CultureInfo.InvariantCulture);
        }

        static void Supported(ManagementObject part, out long min, out long max)
        {
            using (ManagementBaseObject outp = part.InvokeMethod("GetSupportedSize", null, null))
            {
                Status("GetSupportedSize", outp);
                min = Convert.ToInt64(outp["SizeMin"], CultureInfo.InvariantCulture);
                max = Convert.ToInt64(outp["SizeMax"], CultureInfo.InvariantCulture);
            }
        }

        /// <summary>Throws with the return code of a storage method and the text Windows gives with it.</summary>
        static void Status(string method, ManagementBaseObject outp)
        {
            uint code = Convert.ToUInt32(outp["ReturnValue"], CultureInfo.InvariantCulture);
            if (code == 0) return;
            string text = "";
            try
            {
                ManagementBaseObject ext = outp["ExtendedStatus"] as ManagementBaseObject;
                if (ext != null) text = Convert.ToString(ext["Message"], CultureInfo.InvariantCulture);
            }
            catch (ManagementException) { }
            text = (text ?? "").Trim();
            DiagLog.Error("volume shrink: " + method + " returned " + code + " " + text);
            throw new IOException(L.F("err.resize.status", method, code, text.Length > 0 ? ": " + text : ""));
        }

#if VERIFYTEST
        /// <summary>
        /// Test builds only (build\test-shrink-button.ps1): volume-shrink disk:N targetBytes [--yes]. The window's button without the
        /// window: the same query, decision and resize. Only on a VHD that Windows does not need. Without --yes nothing is changed.
        /// </summary>
        public static int TestCommand(string source, long targetSize, bool yes, Action<string> log)
        {
            int n;
            if (!Jobs.IsDisk(source) || !int.TryParse(source.Substring(5), out n)) { log("usage: volume-shrink disk:N targetBytes [--yes]"); return 2; }
            DiskInfo disk = null;
            foreach (DiskInfo d in DiskEnumerator.List()) if (d.Number == n) disk = d;
            if (disk == null || disk.Bus != "VHD" || disk.Protected || !disk.ProtectionKnown) { log("refused: volume-shrink works on a test VHD only"); return 2; }
            DiagLog.OpenOperation("shrink", false);
            try
            {
                ShrinkPlan plan = FitCheck.ForDisk(disk, targetSize);
                if (plan.Case != "move" || plan.MoveVolume == null) { log("nothing to shrink: " + plan.Outcome + " " + plan.Case + " " + plan.Message); return 1; }
                SrcPart p = plan.MoveVolume;
                log(plan.Message);
                ShrinkDecision dec = Query(n, p.Start, p.Length, plan.MoveBytes);
                if (!dec.Can) { log(L.F("shrinkbtn.cannot", p.Short, Fmt.Size(dec.CanFree), Fmt.Size(dec.Needed))); return 1; }
                log("decision offset=" + p.Start + " size=" + p.Length + " newsize=" + dec.NewSize + " needed=" + plan.MoveBytes);
                if (!yes) { log("dry run: nothing changed (add --yes)"); return 0; }
                log("resized size=" + Execute(disk, null, targetSize, p.Start, p.Length, dec.NewSize));
                return 0;
            }
            finally { DiagLog.Close(); }
        }
#endif
    }
}
