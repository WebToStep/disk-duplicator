#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only (T29, audit A3), run as part of rescue-selftest: the map keys of volumes read across runs, the
    /// across-runs warning, the marker in sector 0, the maps of a target without a serial number, the read-only resume probe.
    /// </summary>
    internal static class T29SelfTest
    {
        static Action<string, bool> expect;

        public static void Run(Action<string, bool> check)
        {
            expect = check;
            MapKeys();
            Across();
            Marker();
            Twins();
            Probe();
        }

        static JobContext Ctx()
        {
            JobContext c = new JobContext();
            c.Cancel = CancellationToken.None;
            c.Log = delegate(string s) { };
            return c;
        }

        static RescueSession Session()
        {
            RescueSession s = new RescueSession();
            s.Size = 4L << 20; s.Token = RescueSession.NewToken();
            s.SourceKey = "disk|S1|M|1"; s.TargetKey = "disk|S2|M|2";
            s.Map = new RescueMap(s.Size);
            s.Map.Set(0, 1L << 20, RState.Copied);
            return s;
        }

        static RescueSession Reload(string path, string text)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
            string st, prob;
            return RescueSession.Load(path, out st, out prob);
        }

        static void MapKeys()
        {
            string path = Path.Combine(Path.GetTempPath(), "ddup-t29-" + Guid.NewGuid().ToString("N") + ".map");
            try
            {
                RescueSession s = Session();
                byte[] head = new byte[Engine.ChunkSize];
                string text = s.MapText("stopped", s.Map, head, 1, "");
                expect("t29 map: the new keys are written (empty)", text.Contains("\nsource-snapread=\n") && text.Contains("\nsource-unguarded=\n"));
                RescueSession r = Reload(path, text);
                expect("t29 map: empty keys load as empty lists", r != null && r.EarlierSnap.Count == 0 && r.EarlierLive.Count == 0 && r.Mixed.Count == 0);
                s.EarlierSnap.Add(new VolExtent(1048576, 536870912, "T:")); s.EarlierSnap.Add(new VolExtent(1L << 40, 4096, "по смещению 1 ТБ|x\ny"));
                s.EarlierLive.Add(new VolExtent(0, 512, "U:"));
                text = s.MapText("stopped", s.Map, head, 1, "");
                expect("t29 map: format start+length:name, name without | and line breaks",
                       text.Contains("\nsource-snapread=1048576+536870912:T:|1099511627776+4096:по смещению 1 ТБ x y\n") && text.Contains("\nsource-unguarded=0+512:U:\n"));
                r = Reload(path, text);
                expect("t29 map: round trip of the extents read from a snapshot / unguarded", r != null && r.EarlierSnap.Count == 2 && r.EarlierSnap[0].Start == 1048576 && r.EarlierSnap[0].Length == 536870912 &&
                       r.EarlierSnap[0].Name == "T:" && r.EarlierSnap[1].Start == (1L << 40) && r.EarlierSnap[1].Name == "по смещению 1 ТБ x y" &&
                       r.EarlierLive.Count == 1 && r.EarlierLive[0].Length == 512 && r.Mixed.Count == 0);
                // An entry without an extent (the first T29 format) or a damaged one: mixed, the safe side.
                r = Reload(path, text.Replace("source-unguarded=0+512:U:", "source-unguarded=U:"));
                expect("t29 map: an entry without an extent counts as mixed", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown && r.EarlierSnap.Count == 2);
                r = Reload(path, text.Replace("source-snapread=1048576+536870912:T:", "source-snapread=-5+x:T:"));
                expect("t29 map: a damaged entry counts as mixed", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown);
                expect("t29 map: parse refuses a zero length and a missing name separator", VolExtent.Parse("5+0:T:") == null && VolExtent.Parse("5+7") == null && VolExtent.Parse("5+7:") != null);
                // Old maps (keys absent): a first run with snapshots counts as mixed, as before; without snapshots nothing.
                s.EarlierSnap.Clear(); s.EarlierLive.Clear(); s.Snapshots = true;
                string old = s.MapText("stopped", s.Map, head, 1, "").Replace("source-snapread=\n", "").Replace("source-unguarded=\n", "");
                r = Reload(path, old);
                expect("t29 map: an older map with snapshots and no new keys counts as mixed", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown && r.EarlierSnap.Count == 0);
                r = Reload(path, old.Replace("source-mixed=\n", ""));
                expect("t29 map: a 2.4 map (no source-mixed either) still counts as mixed once", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown);
                s.Mixed.Add("T:");
                r = Reload(path, s.MapText("stopped", s.Map, head, 1, "").Replace("source-snapread=\n", "").Replace("source-unguarded=\n", ""));
                expect("t29 map: an older map that names its mixed volume keeps just that name", r != null && r.Mixed.Count == 1 && r.Mixed[0] == "T:");
                s.Mixed.Clear(); s.Snapshots = false;
                r = Reload(path, s.MapText("stopped", s.Map, head, 1, "").Replace("source-snapread=\n", "").Replace("source-unguarded=\n", ""));
                expect("t29 map: an older map without snapshots is not mixed", r != null && r.Mixed.Count == 0);
                s.Snapshots = true;
                r = Reload(path, s.MapText("stopped", s.Map, head, 1, ""));
                expect("t29 map: with the new keys, snapshots alone do not make a volume mixed", r != null && r.Mixed.Count == 0);
            }
            finally { try { File.Delete(path); } catch (Exception) { } }
        }

        static void Across()
        {
            RescueSession s = Session();
            s.EarlierSnap.Add(new VolExtent(0, 100, "T:")); s.EarlierLive.Add(new VolExtent(200, 100, "U:")); s.EarlierLive.Add(new VolExtent(0, 100, "T:"));
            JobContext c = Ctx();
            // T30: an extent an earlier run read unguarded (U:, and T: which was also read live) is warned whether or not this run reads it.
            expect("t29 across: nothing read now, only the unguarded ones warned", RescueRun.AcrossRuns(s, delegate(long a, long n0) { return 0; }, c) == 2 && c.Warnings.Count == 2 &&
                   c.Warnings[0] == L.F("warn.vss.earlier.live", "T:") && c.Warnings[1] == L.F("warn.vss.earlier.live", "U:"));
            c = Ctx();
            int n = RescueRun.AcrossRuns(s, delegate(long a, long n0) { return 1; }, c);
            expect("t29 across: one warning per extent read again (" + n + ")", n == 2 && c.Warnings.Count == 2 && c.Warnings[0] == L.F("warn.vss.across.snap", "T:") && c.Warnings[1] == L.F("warn.vss.across.live", "U:"));
            c = Ctx();
            s.Mixed.Add("T:");
            expect("t29 across: a volume already warned as mixed is not warned twice", RescueRun.AcrossRuns(s, delegate(long a, long n0) { return 1; }, c) == 1 && c.Warnings.Count == 1 && c.Warnings[0].Contains("U:"));
            c = Ctx();
            s.EarlierLive.Clear();
            expect("t29 across: an extent read from a snapshot and not read now stays clean", RescueRun.AcrossRuns(s, delegate(long a, long n0) { return a == 0 ? 0 : 1; }, c) == 0);
            // Matched by extent, not by name: another name for the same extent is still caught.
            s.Mixed.Clear(); s.EarlierLive.Clear(); s.EarlierSnap.Clear(); s.EarlierSnap.Add(new VolExtent(4096, 100, ""));
            c = Ctx();
            expect("t29 across: an extent without a name is warned with its offset", RescueRun.AcrossRuns(s, delegate(long a, long n0) { return a == 4096 && n0 == 100 ? 7 : 0; }, c) == 1 && c.Warnings[0] == L.F("warn.vss.across.snap", L.F("vol.at", Fmt.Size(4096))));

            // DiskSource.Watch counts every read of the extent, with no volume at all (no Guard).
            string f = Path.Combine(Path.GetTempPath(), "ddup-t29-src-" + Guid.NewGuid().ToString("N") + ".img");
            try
            {
                File.WriteAllBytes(f, new byte[4L << 20]);
                using (DiskSource src = DiskSource.OpenFile(f))
                {
                    src.Watch(1L << 20, 1L << 20);
                    byte[] b = new byte[1 << 20];
                    src.ReadChunk(0, b, b.Length);
                    expect("t29 watch: a read beside the extent is not counted", src.ReadFrom(1L << 20, 1L << 20) == 0);
                    src.ReadChunk(1L << 20, b, 4096);
                    expect("t29 watch: a read of the extent is counted without any volume", src.ReadFrom(1L << 20, 1L << 20) >= 4096);     // T30: the decision and the device read both count
                    src.ForgetReads();
                    expect("t29 watch: ForgetReads starts it again", src.ReadFrom(1L << 20, 1L << 20) == 0);
                }
            }
            finally { try { File.Delete(f); } catch (Exception) { } }
        }

        static void Marker()
        {
            string t = RescueSession.NewToken();
            expect("t29 marker: the token is found in its sector", RescueSession.TokenIn(RescueSession.TokenSector(t, 512)) == t && RescueSession.TokenIn(RescueSession.TokenSector(t, 4096)) == t);
            expect("t29 marker: zeros, null, a short buffer hold none", RescueSession.TokenIn(new byte[512]) == null && RescueSession.TokenIn(null) == null && RescueSession.TokenIn(new byte[100]) == null);
            byte[] bad = RescueSession.TokenSector(t, 512); bad[70] = (byte)'Z';
            expect("t29 marker: a damaged token is none", RescueSession.TokenIn(bad) == null);
        }

        static string MapWith(string dir, string targetKey, string token)
        {
            RescueSession s = Session();
            s.TargetKey = targetKey; s.Token = token;
            string p = Path.Combine(dir, "rescue-" + Guid.NewGuid().ToString("N").Substring(0, 16) + ".map");
            File.WriteAllText(p, s.MapText("stopped", s.Map, new byte[Engine.ChunkSize], 1, ""), new UTF8Encoding(false));
            File.WriteAllBytes(Path.ChangeExtension(p, ".head"), new byte[16]);
            return p;
        }

        static void Twins()
        {
            string old = Environment.GetEnvironmentVariable("DDUP_TEST_MAPDIR");
            string dir = Path.Combine(Path.GetTempPath(), "ddup-t29-maps-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                Environment.SetEnvironmentVariable("DDUP_TEST_MAPDIR", dir);
                JobSpec spec = new JobSpec();
                spec.Mode = JobMode.Clone; spec.Source = "disk:91"; spec.Target = "disk:92";
                DiskIdentity id = new DiskIdentity();
                id.Serial = ""; id.Model = "T29 TWIN MODEL"; id.Size = 123456789;
                string text;
                string key = RescueSession.TargetKeyOf(spec, id, out text);
                string ta = RescueSession.NewToken(), tb = RescueSession.NewToken();
                string a = MapWith(dir, key, ta), b = MapWith(dir, key, tb);
                RescueSession.ForgetTarget(spec, id, new byte[512]);
                expect("t29 twins: no serial, no marker in sector 0: no map deleted", File.Exists(a) && File.Exists(b));
                RescueSession.ForgetTarget(spec, id, null);
                expect("t29 twins: no serial, sector 0 unknown: no map deleted", File.Exists(a) && File.Exists(b));
                RescueSession.ForgetTarget(spec, id, RescueSession.TokenSector(ta, 512));
                expect("t29 twins: no serial: only the map whose marker is in sector 0 is deleted", !File.Exists(a) && !File.Exists(Path.ChangeExtension(a, ".head")) && File.Exists(b) && File.Exists(Path.ChangeExtension(b, ".head")));
                // With a serial number the key names the disk: every map of it goes, whatever sector 0 holds (as before).
                id.Serial = "T29SER";
                string key2 = RescueSession.TargetKeyOf(spec, id, out text);
                string c = MapWith(dir, key2, ta), e = MapWith(dir, key2, tb);
                RescueSession.ForgetTarget(spec, id, new byte[512]);
                expect("t29 twins: with a serial number every map of the disk is deleted", !File.Exists(c) && !File.Exists(e) && File.Exists(b));
            }
            finally
            {
                Environment.SetEnvironmentVariable("DDUP_TEST_MAPDIR", old);
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        }

        static void Probe()
        {
            string old = Environment.GetEnvironmentVariable("DDUP_TEST_MAPDIR");
            string root = Path.Combine(Path.GetTempPath(), "ddup-t29-probe-" + Guid.NewGuid().ToString("N"));
            string mapDir = Path.Combine(root, "maps");
            try
            {
                Directory.CreateDirectory(root);
                Environment.SetEnvironmentVariable("DDUP_TEST_MAPDIR", mapDir);
                List<string> all = DiagLog.RescueFolders();
                bool[] before = new bool[all.Count];
                for (int i = 0; i < all.Count; i++) before[i] = Directory.Exists(all[i]);
                JobSpec spec = new JobSpec();
                spec.Mode = JobMode.Clone; spec.Source = Path.Combine(root, "src.img"); spec.Target = Path.Combine(root, "dst.img");
                ResumeCheck rc = RescueSession.ProbeClone(spec);
                bool same = true;
                for (int i = 0; i < all.Count; i++) if (Directory.Exists(all[i]) != before[i]) same = false;
                expect("t29 probe: no map, nothing to offer", rc == null);
                expect("t29 probe: no folder of rescue maps created", !Directory.Exists(mapDir) && same);
                expect("t29 probe: no file left behind", Directory.GetFileSystemEntries(root).Length == 0);
                // A map in the second folder that exists is still found (the first one is not created for it).
                Directory.CreateDirectory(mapDir);
                List<string> found = DiagLog.ExistingRescueFolders(-1);
                expect("t29 probe: an existing folder is a candidate", found.Count >= 1 && found[0] == mapDir);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DDUP_TEST_MAPDIR", old);
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }
    }
}
#endif
