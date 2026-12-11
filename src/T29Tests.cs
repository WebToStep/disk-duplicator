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
                s.EarlierSnap.Add("T:"); s.EarlierSnap.Add("at offset 1 MB"); s.EarlierLive.Add("U:");
                text = s.MapText("stopped", s.Map, head, 1, "");
                expect("t29 map: format source-snapread=T:|at offset 1 MB", text.Contains("\nsource-snapread=T:|at offset 1 MB\n") && text.Contains("\nsource-unguarded=U:\n"));
                r = Reload(path, text);
                expect("t29 map: round trip of the volumes read from a snapshot / unguarded", r != null && r.EarlierSnap.Count == 2 && r.EarlierSnap[0] == "T:" && r.EarlierSnap[1] == "at offset 1 MB" &&
                                                                                           r.EarlierLive.Count == 1 && r.EarlierLive[0] == "U:" && r.Mixed.Count == 0);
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
            s.EarlierSnap.Add("T:"); s.EarlierLive.Add("U:"); s.EarlierLive.Add("T:");
            JobContext c = Ctx();
            expect("t29 across: nothing read now, no warning", RescueRun.AcrossRuns(s, new List<string>(), c) == 0 && c.Warnings.Count == 0);
            c = Ctx();
            int n = RescueRun.AcrossRuns(s, new List<string> { "T:", "U:", "V:" }, c);
            expect("t29 across: one warning per volume read again (" + n + ")", n == 2 && c.Warnings.Count == 2 && c.Warnings[0] == L.F("warn.vss.across.snap", "T:") && c.Warnings[1] == L.F("warn.vss.across.live", "U:"));
            c = Ctx();
            s.Mixed.Add("T:");
            expect("t29 across: a volume already warned as mixed is not warned twice", RescueRun.AcrossRuns(s, new List<string> { "T:", "U:" }, c) == 1 && c.Warnings.Count == 1 && c.Warnings[0].Contains("U:"));
            c = Ctx();
            expect("t29 across: a volume not read now stays clean", RescueRun.AcrossRuns(s, new List<string> { "T:" }, c) == 0);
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
