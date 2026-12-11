#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>
    /// Test builds only (T30, audit A4), run as part of rescue-selftest: the key source-across, the warnings of a copy resumed
    /// more than once, a free-space decision inside a watched extent, map names of targets without a serial number, and the
    /// choice among several maps (folders, names, status, marker).
    /// </summary>
    internal static class T30SelfTest
    {
        static Action<string, bool> expect;

        public static void Run(Action<string, bool> check)
        {
            expect = check;
            AcrossKey();
            Warnings();
            FreeDecision();
            Names();
            Choice();
        }

        static JobContext Ctx()
        {
            JobContext c = new JobContext();
            c.Cancel = CancellationToken.None;
            c.Log = delegate(string s) { };
            return c;
        }

        static RescueSession Session(string token)
        {
            RescueSession s = new RescueSession();
            s.Size = 4L << 20; s.Token = token ?? RescueSession.NewToken();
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

        static void AcrossKey()
        {
            string path = Path.Combine(Path.GetTempPath(), "ddup-t30-" + Guid.NewGuid().ToString("N") + ".map");
            try
            {
                RescueSession s = Session(null);
                byte[] head = new byte[Engine.ChunkSize];
                string text = s.MapText("stopped", s.Map, head, 1, "");
                expect("t30 map: source-across written (empty)", text.Contains("\nsource-across=\n"));
                s.EarlierAcross.Add(new VolExtent(10485760, 31457280, "T:"));
                text = s.MapText("stopped", s.Map, head, 1, "");
                expect("t30 map: source-across=start+length:name", text.Contains("\nsource-across=10485760+31457280:T:\n"));
                RescueSession r = Reload(path, text);
                expect("t30 map: source-across round trip", r != null && r.EarlierAcross.Count == 1 && r.EarlierAcross[0].Start == 10485760 && r.EarlierAcross[0].Length == 31457280 && r.EarlierAcross[0].Name == "T:" && r.Mixed.Count == 0);
                r = Reload(path, text.Replace("source-across=10485760+31457280:T:", "source-across=T:"));
                expect("t30 map: an unreadable source-across entry counts as mixed", r != null && r.Mixed.Count == 1 && r.Mixed[0] == RescueSession.MixedUnknown);
                r = Reload(path, text.Replace("source-across=10485760+31457280:T:\n", ""));
                expect("t30 map: a T29 map without source-across loads", r != null && r.EarlierAcross.Count == 0 && r.Mixed.Count == 0);
            }
            finally { try { File.Delete(path); } catch (Exception) { } }
        }

        static void Warnings()
        {
            Func<long, long, long> none = delegate(long a, long n) { return 0; };
            RescueSession s = Session(null);
            s.EarlierSnap.Add(new VolExtent(0, 100, "T:"));
            JobContext c = Ctx();
            expect("t30 warn: read from a snapshot earlier, nothing now, not across: clean", RescueRun.AcrossRuns(s, none, c) == 0);
            s.EarlierAcross.Add(new VolExtent(0, 100, "T:"));
            c = Ctx();
            expect("t30 warn: across (snapshot, then a later run), nothing read now: warned", RescueRun.AcrossRuns(s, none, c) == 1 && c.Warnings.Count == 1 && c.Warnings[0] == L.F("warn.vss.across.later", "T:"));
            s = Session(null);
            s.EarlierLive.Add(new VolExtent(200, 100, "U:"));
            c = Ctx();
            expect("t30 warn: read unguarded earlier, nothing now: warned", RescueRun.AcrossRuns(s, none, c) == 1 && c.Warnings[0] == L.F("warn.vss.earlier.live", "U:"));
            c = Ctx();
            expect("t30 warn: read unguarded earlier and now: the across wording", RescueRun.AcrossRuns(s, delegate(long a, long n) { return 5; }, c) == 1 && c.Warnings[0] == L.F("warn.vss.across.live", "U:"));
        }

        static void FreeDecision()
        {
            string f = Path.Combine(Path.GetTempPath(), "ddup-t30-src-" + Guid.NewGuid().ToString("N") + ".img");
            try
            {
                File.WriteAllBytes(f, new byte[4L << 20]);
                using (DiskSource src = DiskSource.OpenFile(f))
                {
                    src.TestBitmap(4096, 1, 1023);       // cluster 0 of every 4 MiB used, the rest free
                    src.Watch(1L << 20, 1L << 20);
                    byte[] b = new byte[1 << 20];
                    bool data = src.ReadChunk(1L << 20, b, b.Length);
                    expect("t30 free: an all-free span is not read", !data);
                    expect("t30 free: the decision about a watched extent counts", src.ReadFrom(1L << 20, 1L << 20) > 0);
                    expect("t30 free: no volume counts it as read", src.SnapshotReadVolumes().Count == 0 && src.UnguardedReadVolumes().Count == 0);
                }
            }
            finally { try { File.Delete(f); } catch (Exception) { } }
        }

        static void Names()
        {
            string t = RescueSession.NewToken();
            expect("t30 name: a target with a serial number keeps rescue-<id>.map", RescueSession.MapName("0123456789abcdef", t, false) == "rescue-0123456789abcdef.map");
            expect("t30 name: without a serial number rescue-<id>-<token16>.map", RescueSession.MapName("0123456789abcdef", t, true) == "rescue-0123456789abcdef-" + t.Substring(0, 16) + ".map");
            JobSpec spec = new JobSpec();
            spec.Mode = JobMode.Clone; spec.Source = "disk:91"; spec.Target = "disk:92";
            DiskIdentity id = new DiskIdentity(); id.Model = "M"; id.Size = 5;
            expect("t30 name: a disk target without a serial number", RescueSession.NoSerialTarget(spec, id) && RescueSession.NoSerialTarget(spec, null));
            id.Serial = "SER";
            expect("t30 name: a disk target with a serial number", !RescueSession.NoSerialTarget(spec, id));
        }

        static string Write(string dir, string name, string status, string token, string sKey)
        {
            RescueSession s = Session(token);
            if (sKey != null) s.SourceKey = sKey;
            string p = Path.Combine(dir, name);
            File.WriteAllText(p, s.MapText(status, s.Map, new byte[Engine.ChunkSize], 1, ""), new UTF8Encoding(false));
            return p;
        }

        static void Choice()
        {
            string root = Path.Combine(Path.GetTempPath(), "ddup-t30-pick-" + Guid.NewGuid().ToString("N"));
            string a = Path.Combine(root, "a"), b = Path.Combine(root, "b");
            try
            {
                Directory.CreateDirectory(a); Directory.CreateDirectory(b);
                string id = "0123456789abcdef", sk = "disk|S1|M|1", tk = "disk|S2|M|2";
                string ta = RescueSession.NewToken(), tb = RescueSession.NewToken();
                List<string> dirs = new List<string> { a, b };
                // Folder a (next to the exe, say): a finished map and a damaged one; folder b: the map of the copy to continue.
                Write(a, "rescue-" + id + ".map", "finished", ta, null);
                File.WriteAllText(Path.Combine(a, "rescue-" + id + "-" + ta.Substring(0, 16) + ".map"), "not a map", new UTF8Encoding(false));
                string good = Write(b, "rescue-" + id + ".map", "stopped", tb, null);
                Write(b, "rescue-" + id + ".map.tmp", "stopped", tb, null);
                Write(b, "rescue-fedcba9876543210.map", "stopped", tb, null);
                List<string> c = RescueSession.Candidates(dirs, id);
                expect("t30 pick: every folder and name of this id, nothing else (" + c.Count + ")", c.Count == 3);
                bool asked = false;
                expect("t30 pick: a finished or damaged map in the first folder does not hide the one to continue",
                       RescueSession.Pick(c, sk, tk, delegate { asked = true; return null; }) == good && !asked);
                // Two maps to continue (twin targets without a serial number): the marker in sector 0 decides.
                string m1 = Write(a, "rescue-" + id + "-" + ta.Substring(0, 16) + ".map", "stopped", ta, null);
                c = RescueSession.Candidates(dirs, id);
                expect("t30 pick: the map whose marker is in sector 0 (b)", RescueSession.Pick(c, sk, tk, delegate { return tb; }) == good);
                expect("t30 pick: the map whose marker is in sector 0 (a)", RescueSession.Pick(c, sk, tk, delegate { return ta; }) == m1);
                expect("t30 pick: no marker known: the first, the engine's marker check decides", RescueSession.Pick(c, sk, tk, delegate { return null; }) == m1);
                expect("t30 pick: another source never counts", RescueSession.Pick(c, "disk|OTHER|M|1", tk, null) == null);
                expect("t30 pick: no candidates", RescueSession.Pick(new List<string>(), sk, tk, null) == null);
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }
    }
}
#endif
