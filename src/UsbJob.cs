using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    // Bootable USB module, stage 1 (T-U14): the one-button job of docs/BOOT_USB.md section 4, as one runner with events.
    //   1 check the stick   2 download   3 check the image   4 prepare   5 write the system   6 check what was written
    //   7 add the program   8 clean up   9 done
    // T-U33: the check (6) comes before the program (7). In a create the partition table is written only after the check, in step 7,
    // so that Windows cannot mount the system partition and write to it before it has been read back.
    // Every outcome (success, error, cancel) goes through step 8. The temporary folder of the download is removed after a success
    // and after a failed check of the image; otherwise what was downloaded stays for the next attempt (T-U34). Offline files (the
    // user's own) are never deleted. Leftover temporary folders that cannot be continued are removed at the start.

    internal enum UsbJobMode
    {
        /// <summary>A new stick: the whole disk is written.</summary>
        Create,
        /// <summary>Update of the system on a stick made by this program (head and p1; p2 kept), then the program files.</summary>
        UpdateSystem,
        /// <summary>Only the program files of step 7: DiskDuplicator.exe and stick.json replaced, drivers and logs kept. No raw write.</summary>
        UpdateProgram,
    }

    internal enum UsbJobStep { None = 0, Check = 1, Download = 2, CheckImage = 3, Prepare = 4, WriteSystem = 5, VerifyWrite = 6, AddProgram = 7, Cleanup = 8, Done = 9 }

    internal enum UsbStepEnd { Done, Skipped, Failed, Cancelled }

    internal enum UsbJobOutcome { Success, Failed, Cancelled }

    internal sealed class UsbJobSpec
    {
        public UsbJobMode Mode;
        /// <summary>The disk the user chose, and its identity as the user saw it.</summary>
        public DiskInfo Disk;
        public DiskIdentity Identity;
        /// <summary>The offline variant: folders or files with usb-manifest.json, head.bin and p1.img.gz. Null or empty: download.</summary>
        public string[] OfflinePaths;
        /// <summary>The folder that gets DiskDuplicator\usb-&lt;id&gt;; null: %TEMP%.</summary>
        public string TempBase;
        /// <summary>Pin and transport of the download (Cancel, Progress and Log are set by the job). Null: the defaults.</summary>
        public UsbFetchOptions Fetch;
        /// <summary>The program copied to the stick; null: the running DiskDuplicator.exe (held open since the start, UsbProgramFile.Running).</summary>
        public string ProgramPath;
        /// <summary>The version written to stick.json; null: Program.Version.</summary>
        public string AppVersion;

        // Seams for the self-test; null means the real thing.
        /// <summary>Opens the stick. Null: UsbDiskDevice.Open.</summary>
        public Func<DiskInfo, DiskIdentity, IUsbDevice> OpenDevice;
        /// <summary>The disk as Windows lists it now (for the eligibility check right before writing). Null: DiskEnumerator.List by number.</summary>
        public Func<DiskInfo> RefreshDisk;
        /// <summary>Where the files of the job are (temporary folder, image files). Null: UsbPlan.Context.Of.</summary>
        public Func<UsbImageSet, UsbPlan.Context> Context;
    }

    internal sealed class UsbJobProgress
    {
        public UsbJobStep Step;
        /// <summary>Bytes of the running step.</summary>
        public long Done, Total;
        /// <summary>Bytes per second over the last seconds; 0 when unknown.</summary>
        public double BytesPerSecond;
        /// <summary>Seconds left for the running step; -1 when unknown.</summary>
        public double SecondsLeft;
        /// <summary>The whole job, 0..1.</summary>
        public double Overall;
        /// <summary>T-U34: the download is waiting for the network to come back.</summary>
        public bool WaitingForNetwork;
    }

    internal sealed class UsbJobResult
    {
        public UsbJobOutcome Outcome;
        /// <summary>Localized error message, null on success.</summary>
        public string Error;
        /// <summary>The code of the error (UsbWriteException, UsbFetchException codes; "io", "error"), null on success.</summary>
        public string Code;
        public UsbJobStep FailedStep;
        /// <summary>What the stick holds now.</summary>
        public UsbStickState Left;
        public string LeftText;
        /// <summary>T-U34: downloaded data stays in the temporary folder, and the next attempt continues from it.</summary>
        public bool KeptDownload;
        public TimeSpan Elapsed;
    }

    internal sealed class UsbJob
    {
        public Action<UsbJobStep> StepStarted;
        public Action<UsbJobStep, UsbStepEnd> StepEnded;
        public Action<UsbJobProgress> Progress;
        public Action<string> Log;
        public Action<UsbJobResult> Finished;

        readonly UsbJobSpec spec;
        CancellationToken cancel;
        UsbJobStep current = UsbJobStep.None;
        bool currentEnded = true;
        readonly double[] weights = new double[10];
        double weightDone;
        UsbStickState left = UsbStickState.Unchanged;
        Stopwatch clock;
        readonly Queue<double[]> samples = new Queue<double[]>();
        long lastReport = -1000;

        IUsbDevice dev;
        UsbImageSet image;
        UsbP2Root p2;
        UsbPlan.StickInfo stick;
        UsbProgramFile program;
        bool ownProgram;
        bool networkWait;
        long lastDone, lastTotal;
        /// <summary>downloading: this run downloads the image; imageBad: what it downloaded turned out wrong.</summary>
        bool downloading, imageBad, succeeded;

        public UsbJob(UsbJobSpec spec)
        {
            if (spec == null || spec.Disk == null) throw new ArgumentNullException("spec");
            this.spec = spec;
            bool offline = IsOffline;
            if (spec.Mode == UsbJobMode.UpdateProgram)
            {
                weights[1] = 5; weights[4] = 5; weights[7] = 85; weights[8] = 5;
            }
            else
            {
                weights[1] = 1; weights[2] = offline ? 0 : 35; weights[3] = offline ? 12 : 2; weights[4] = 1;
                weights[5] = 35; weights[6] = 20; weights[7] = 4; weights[8] = 1;
            }
        }

        bool IsOffline
        {
            get
            {
                if (spec.OfflinePaths == null) return false;
                foreach (string p in spec.OfflinePaths) if (!string.IsNullOrEmpty(p)) return true;
                return false;
            }
        }

        void Say(string s) { if (Log != null) Log(s); }

        // ------------------------------------------------------------------ steps and progress

        void Begin(UsbJobStep step)
        {
            if (current == step && !currentEnded) return;
            End(UsbStepEnd.Done);
            current = step;
            currentEnded = false;
            networkWait = false;
            samples.Clear();
            lastReport = -1000;
            if (StepStarted != null) StepStarted(step);
            Report(0, 0, true);
        }

        void End(UsbStepEnd how)
        {
            if (current == UsbJobStep.None || currentEnded) return;
            currentEnded = true;
            if (how == UsbStepEnd.Done) weightDone += weights[(int)current];
            if (StepEnded != null) StepEnded(current, how);
        }

        void Skip(UsbJobStep step)
        {
            End(UsbStepEnd.Done);
            if (StepEnded != null) StepEnded(step, UsbStepEnd.Skipped);
        }

        double TotalWeight
        {
            get { double t = 0; foreach (double w in weights) t += w; return t; }
        }

        void Report(long done, long total, bool force)
        {
            if (Progress == null || current == UsbJobStep.None) return;
            long now = clock.ElapsedMilliseconds;
            if (!force && now - lastReport < 100 && done < total) return;
            lastReport = now;
            samples.Enqueue(new double[] { now, done });
            while (samples.Count > 2 && now - samples.Peek()[0] > 5000) samples.Dequeue();
            double[] first = samples.Peek();
            double speed = now > first[0] ? (done - first[1]) * 1000.0 / (now - first[0]) : 0;
            if (speed < 0) speed = 0;
            UsbJobProgress p = new UsbJobProgress();
            p.Step = current; p.Done = done; p.Total = total; p.BytesPerSecond = speed;
            p.SecondsLeft = speed > 0 && total > done ? (total - done) / speed : (total > 0 && done >= total ? 0 : -1);
            lastDone = done; lastTotal = total;
            p.WaitingForNetwork = networkWait;
            if (networkWait) { p.BytesPerSecond = 0; p.SecondsLeft = -1; }
            double frac = total > 0 ? Math.Min(1.0, (double)done / total) : 0;
            p.Overall = Math.Min(1.0, (weightDone + (currentEnded ? 0 : weights[(int)current] * frac)) / TotalWeight);
            Progress(p);
        }

        static UsbJobStep JobStepOf(UsbPlan.StepKind k)
        {
            switch (k)
            {
                case UsbPlan.StepKind.CheckOurs:
                case UsbPlan.StepKind.LockDismount:
                case UsbPlan.StepKind.ZeroSector0: return UsbJobStep.Prepare;
                case UsbPlan.StepKind.WriteP1:
                case UsbPlan.StepKind.WriteHeadGap:
                case UsbPlan.StepKind.WriteBootCode: return UsbJobStep.WriteSystem;
                case UsbPlan.StepKind.WriteSector0:
                case UsbPlan.StepKind.UpdateProperties:
                case UsbPlan.StepKind.FormatP2: return UsbJobStep.AddProgram;
                default: return UsbJobStep.VerifyWrite;
            }
        }

        // ------------------------------------------------------------------ the run

        /// <summary>Runs the whole job on the calling thread. Never throws; the result says what happened and what the stick holds now.</summary>
        public UsbJobResult Run(CancellationToken cancel)
        {
            this.cancel = cancel;
            clock = Stopwatch.StartNew();
            UsbJobResult res = new UsbJobResult();
            CancellationToken savedToken = RawDevice.CancelToken;
            RawDevice.CancelToken = cancel;
            try
            {
                using (new KeepAwake())
                {
                    try
                    {
                        Work();
                        res.Outcome = UsbJobOutcome.Success;
                        succeeded = true;
                    }
                    catch (Exception ex)
                    {
                        bool cancelled = ex is OperationCanceledException || cancel.IsCancellationRequested && !(ex is UsbWriteException || ex is UsbFetchException);
                        res.Outcome = cancelled ? UsbJobOutcome.Cancelled : UsbJobOutcome.Failed;
                        res.FailedStep = current;
                        UsbFetchException fx = ex as UsbFetchException;
                        imageBad = fx != null && (fx.Code == "verify" || fx.Code == "raw");
                        if (!cancelled)
                        {
                            res.Error = ex.Message;
                            res.Code = ex is UsbWriteException ? ((UsbWriteException)ex).Code : ex is UsbFetchException ? ((UsbFetchException)ex).Code :
                                       ex is IOException ? "io" : "error";
                            DiagLog.Warn("usb job failed in step " + current + ": " + ex);
                        }
                        End(cancelled ? UsbStepEnd.Cancelled : UsbStepEnd.Failed);
                        Say(cancelled ? L.T("usb.job.log.cancelled") : L.F("usb.job.log.failed", ex.Message));
                    }
                    finally
                    {
                        Begin(UsbJobStep.Cleanup);
                        CleanUp();
                        res.KeptDownload = downloading && !succeeded && UsbTemp.HasResumable(Bases(), PinTag);
                        if (res.KeptDownload) Say(L.T("usb.job.log.kept"));
                        End(UsbStepEnd.Done);
                    }
                }
            }
            finally { RawDevice.CancelToken = savedToken; }

            if (res.Outcome == UsbJobOutcome.Success)
            {
                left = UsbStickState.Ours;
                Begin(UsbJobStep.Done);
                Say(L.T(spec.Mode == UsbJobMode.Create ? "usb.job.log.done.create" : "usb.job.log.done.update"));
                if (spec.Mode == UsbJobMode.Create) Say(L.T("usb.job.hint"));
                End(UsbStepEnd.Done);
                Report(1, 1, true);
            }
            else if (StepEnded != null) StepEnded(UsbJobStep.Done, UsbStepEnd.Skipped);
            res.Left = left;
            res.LeftText = UsbStick.StateText(left);
            if (res.Outcome != UsbJobOutcome.Success) Say(res.LeftText);
            res.Elapsed = clock.Elapsed;
            if (Finished != null) Finished(res);
            return res;
        }

        void CleanUp()
        {
            p2 = null;
            try { if (ownProgram && program != null) program.Dispose(); } catch (Exception ex) { Say(ex.Message); }
            program = null;
            try { if (dev != null) dev.Dispose(); } catch (Exception ex) { Say(ex.Message); }
            dev = null;
            if (image != null)
            {
                bool temp = image.IsTemporary;
                image.Keep = !succeeded && !imageBad;
                image.Dispose();            // removes (or keeps) the temporary folder; the user's offline files are never touched
                if (temp && !image.Keep) Say(L.T("usb.job.log.temp"));
            }
            image = null;
            // After a successful download job nothing of earlier attempts is needed any more.
            if (downloading && succeeded)
                foreach (string b in Bases())
                    try { UsbTemp.CleanupStale(b, Say, null); } catch (Exception) { }
        }

        string PinTag { get { return (spec.Fetch != null ? spec.Fetch.Pin : UsbFetch.DefaultPin).Tag; } }

        /// <summary>The base folders that may hold download data: the one of this job first.</summary>
        List<string> Bases()
        {
            List<string> b = new List<string>();
            b.Add(spec.TempBase);
            string[] more = ResumeBases();
            if (more != null) b.AddRange(more);
            return b;
        }

        /// <summary>The program also looks in %TEMP% and in the folder chosen last; a caller with its own options says where.</summary>
        string[] ResumeBases()
        {
            if (spec.Fetch != null) return spec.Fetch.ResumeBases;
            List<string> b = new List<string>();
            b.Add(null);
            string chosen = UsbStartup.SavedTempBase();
            if (chosen != null) b.Add(chosen);
            return b.ToArray();
        }

        void Work()
        {
            int n = spec.Disk.Number;
            Say(L.F(spec.Mode == UsbJobMode.Create ? "usb.job.log.start.create" : spec.Mode == UsbJobMode.UpdateSystem ? "usb.job.log.start.system" : "usb.job.log.start.program",
                    n, DiskIdentity.Describe(spec.Disk)));
            UsbTemp.CleanupStale(spec.TempBase, Say, PinTag);

            // 1. The stick: the rules of section 4 against the disk as Windows lists it now, then the disk opened (nothing changes) and
            // checked against the identity the user confirmed. An update needs a stick made by this program.
            Begin(UsbJobStep.Check);
            OpenProgram();
            CheckEligible(null);
            dev = spec.OpenDevice != null ? spec.OpenDevice(spec.Disk, spec.Identity) : UsbDiskDevice.Open(spec.Disk, spec.Identity);
            dev.Log = Say;
            dev.CheckIdentity();
            if (spec.Mode != UsbJobMode.Create) stick = ReadOurs();
            cancel.ThrowIfCancellationRequested();

            if (spec.Mode == UsbJobMode.UpdateProgram)
            {
                Skip(UsbJobStep.Download);
                Skip(UsbJobStep.CheckImage);
                Begin(UsbJobStep.Prepare);
                CheckEligible(null);
                dev.CheckIdentity();
                stick = ReadOurs();
                p2 = dev.OpenP2Root(stick.P2Lba * UsbPlan.Sector, stick.P2Sectors * UsbPlan.Sector, cancel);
                CheckP2Ours();
                // Only the program files of a complete stick: an unfinished create or update of the system needs Finish instead.
                UsbStickInfo now = new UsbStickInfo();
                string marker;
                if (!UsbStick.TryReadMarker(Dir, out marker)) throw new UsbWriteException("unfinished", L.T("usb.job.err.unchecked"));
                UsbStick.ReadStickJson(UsbFs.Join(Dir, UsbStick.StickJson), now);
                if ((marker != null && marker != "program") || now.Base == null) throw new UsbWriteException("unfinished", L.T("usb.job.err.unfinished"));
                Skip(UsbJobStep.WriteSystem);
                Skip(UsbJobStep.VerifyWrite);
                Begin(UsbJobStep.AddProgram);
                WriteMarker("program");
                left = UsbStickState.OursProgramIncomplete;
                AddProgram(false);
                RemoveMarker();
                End(UsbStepEnd.Done);
                return;
            }

            // 2 and 3. The image: downloaded and verified into a temporary folder, or the user's files verified where they are.
            UsbFetchOptions fo = FetchOptions();
            if (!IsOffline)
            {
                Begin(UsbJobStep.Download);
                downloading = true;
                image = UsbFetch.Download(fo, spec.TempBase);
                Begin(UsbJobStep.CheckImage);
                // The downloaded files are checked again through handles that stay open until the end (nobody can change them meanwhile).
                UsbFetch.Hold(fo, image, false);
            }
            else
            {
                Skip(UsbJobStep.Download);
                Begin(UsbJobStep.CheckImage);
                Say(L.F("usb.job.log.offline", string.Join(", ", spec.OfflinePaths)));
                image = UsbFetch.OpenOffline(fo, spec.OfflinePaths);
            }
            // Cheap checks now, so that a bad image is refused before the stick is touched; UsbWriter hashes head.bin again before writing.
            // From here on head.bin and p1.img.gz are read only through the handles the image set holds.
            UsbSource.Load(image);
            cancel.ThrowIfCancellationRequested();

            // 4..7. The plan, executed.
            Begin(UsbJobStep.Prepare);
            CheckEligible(image);
            UsbPlan.WritePlan plan;
            uint sig = 0;
            if (spec.Mode == UsbJobMode.Create)
            {
                plan = UsbPlan.CreatePlan(dev.Length / UsbPlan.Sector);
                sig = UsbPlan.NewDiskSignature();
            }
            else
            {
                stick = ReadOurs();
                plan = UsbPlan.UpdatePlan(stick);
            }
            DiagLog.Info("usb job plan: " + plan.ToString().Replace("\n", " |"));

            UsbWriteOptions wo = new UsbWriteOptions();
            wo.Cancel = cancel;
            wo.Log = Say;
            wo.StepStarted = delegate(UsbPlan.Step s) { Begin(JobStepOf(s.Kind)); };
            wo.StepDone = delegate(UsbPlan.Step s)
            {
                if (!plan.Create) return;
                if (s.Kind == UsbPlan.StepKind.ZeroSector0) left = UsbStickState.Blank;
                else if (s.Kind == UsbPlan.StepKind.WriteSector0) left = UsbStickState.OursNoData;
                else if (s.Kind == UsbPlan.StepKind.FormatP2) left = UsbStickState.OursIncomplete;
            };
            wo.Progress = delegate(UsbPlan.Step s, long done, long total) { Report(done, total, false); };
            wo.BeforeFirstWrite = delegate
            {
                if (plan.Create) return;
                // The update needs p2 for its marker and for step 7; when Windows does not show p2, or it is not exFAT, nothing is written.
                p2 = dev.OpenP2Root(stick.P2Lba * UsbPlan.Sector, stick.P2Sectors * UsbPlan.Sector, cancel);
                CheckP2Ours();
                WriteMarker("update");
                left = UsbStickState.OursUpdateInterrupted;
            };
            // T-U33: after the last step of the plan: p1 has been read back (a create: before its table was written), the locks are
            // still held. The program is copied (each file read back) and the marker removed only after that.
            wo.AfterSteps = delegate
            {
                Begin(UsbJobStep.AddProgram);
                if (plan.Create)
                {
                    p2 = dev.OpenP2Root(UsbPlan.P2Offset, plan.P2Sectors * UsbPlan.Sector, cancel);
                    CheckP2Ours();
                    WriteMarker("create");
                }
                AddProgram(plan.Create);
            };
            UsbWriter.Execute(dev, plan, image, sig, wo);
            RemoveMarker();
            End(UsbStepEnd.Done);
        }

        UsbFetchOptions FetchOptions()
        {
            UsbFetchOptions src = spec.Fetch ?? new UsbFetchOptions();
            UsbFetchOptions o = new UsbFetchOptions();
            o.Pin = src.Pin; o.Transport = src.Transport; o.FreeSpace = src.FreeSpace; o.RetryDelayMs = src.RetryDelayMs; o.RetryWindowMs = src.RetryWindowMs; o.Clock = src.Clock;
            o.ResumeBases = ResumeBases();
            o.NetworkWait = delegate(bool on)
            {
                if (on == networkWait) return;
                networkWait = on;
                Report(lastDone, lastTotal, true);
            };
            o.Cancel = cancel;
            o.Log = Say;
            o.Progress = delegate(long done, long total, double speed) { Report(done, total, false); };
            return o;
        }

        /// <summary>Reads sector 0 from the stick; throws "ours" unless it is a stick made by this program.</summary>
        UsbPlan.StickInfo ReadOurs()
        {
            byte[] s0 = new byte[UsbPlan.Sector];
            dev.ReadAt(0, s0, 0, s0.Length);
            UsbPlan.StickInfo si = UsbPlan.ParseSector0(s0, dev.Length / UsbPlan.Sector);
            if (!si.Ours) throw new UsbWriteException("ours", L.F("usb.job.err.notours", spec.Disk.Number, si.Reason));
            return si;
        }

        /// <summary>The rules of UsbPlan.Check on the disk as it is listed now; also its identity. Throws "disk", "identity" or "eligibility".</summary>
        void CheckEligible(UsbImageSet set)
        {
            int n = spec.Disk.Number;
            DiskInfo now;
            UsbIoTrace.Begin("disk list (eligibility check)", -1, 0);
            try { now = spec.RefreshDisk != null ? spec.RefreshDisk() : FindDisk(n); }
            finally { UsbIoTrace.End(0); }
            if (now == null) throw new UsbWriteException("disk", L.F("err.diskgone", n));
            if (!DiskIdentity.Matches(spec.Identity, DiskIdentity.Of(now))) throw UsbWriter.IdentityError(n, now);
            UsbPlan.Context ctx = spec.Context != null ? spec.Context(set) : MakeContext(set);
            UsbPlan.Eligibility e = UsbPlan.Check(now, ctx);
            if (!e.Ok) throw new UsbWriteException("eligibility", L.F("usb.job.err.eligibility", n, string.Join(" ", e.Reasons.ToArray())));
        }

        static DiskInfo FindDisk(int n)
        {
            foreach (DiskInfo d in DiskEnumerator.List()) if (d.Number == n) return d;
            return null;
        }

        UsbPlan.Context MakeContext(UsbImageSet set)
        {
            string temp = UsbTemp.RootOf(spec.TempBase);
            string img = null;
            if (set != null && !set.IsTemporary) img = set.P1Path;
            else if (set == null && IsOffline) foreach (string p in spec.OfflinePaths) if (!string.IsNullOrEmpty(p)) { img = p; break; }
            UsbPlan.Context c = UsbPlan.Context.Of(temp, img);
            if (set != null && !set.IsTemporary)
            {
                // head.bin may lie elsewhere than p1.img.gz: its disks count as well.
                FileLocation.Where w = FileLocation.DisksOf(set.HeadPath);
                c.ImageKnown = c.ImageKnown && w.Known;
                foreach (int d in w.Disks) if (!c.ImageDisks.Contains(d)) c.ImageDisks.Add(d);
            }
            return c;
        }

        // ------------------------------------------------------------------ step 7: the program on p2
        // T-U19: every file and folder on p2 is used through UsbFs: the volume path (no drive letter), no link followed or accepted.

        string Dir { get { return UsbFs.Join(p2.Path, UsbStick.Folder); } }

        /// <summary>The program to copy, opened now: the running one is held since the program started (UsbProgramFile.Running).</summary>
        void OpenProgram()
        {
            if (spec.ProgramPath != null) { program = UsbProgramFile.Open(spec.ProgramPath, true); ownProgram = true; }
            else if (UsbProgramFile.Running != null) { program = UsbProgramFile.Running; ownProgram = false; }
            else { program = UsbProgramFile.Open(Protect.ProgramPath, true); ownProgram = true; }
        }

        /// <summary>F8: p2 of a stick made by this program is exFAT; anything else is refused before it is changed.</summary>
        void CheckP2Ours()
        {
            if (!p2.IsExFat) throw new UsbWriteException("p2fs", L.F("usb.write.err.p2fs", p2.FileSystem.Length > 0 ? p2.FileSystem : "?"));
        }

        void WriteMarker(string kind)
        {
            UsbFs.EnsureDir(Dir);
            WriteFile(UsbFs.Join(Dir, UsbStick.Marker), Encoding.ASCII.GetBytes(kind + "\r\n" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + "\r\n"));
        }

        void RemoveMarker()
        {
            if (p2 == null) return;
            UsbIoTrace.Begin("p2 file delete " + UsbStick.Marker, -1, 0);
            try { UsbFs.Delete(UsbFs.Join(Dir, UsbStick.Marker)); }
            catch (Exception ex) { throw new UsbWriteException("copy", L.F("usb.write.err.copy", UsbStick.Marker, ex.Message), ex); }
            finally { UsbIoTrace.End(0); }
        }

        /// <summary>
        /// DiskDuplicator\ on p2: the running program, stick.json, drivers\firmware\, logs\ and drivers\README.txt. fresh (a new stick):
        /// everything is written; otherwise the program and stick.json are replaced and drivers\ and logs\ are kept as they are.
        /// Each file is written under a temporary name, read back from the device and compared, then put in place (UsbFs.WriteReplace).
        /// </summary>
        void AddProgram(bool fresh)
        {
            cancel.ThrowIfCancellationRequested();
            string dir = Dir;
            string drivers = UsbFs.Join(dir, "drivers");
            UsbFs.EnsureDir(dir);
            UsbFs.EnsureDir(drivers);
            UsbFs.EnsureDir(UsbFs.Join(drivers, "firmware"));
            UsbFs.EnsureDir(UsbFs.Join(dir, "logs"));
            string readme = UsbFs.Join(drivers, "README.txt");
            if (fresh || !UsbFs.Exists(readme)) WriteFile(readme, new UTF8Encoding(true).GetBytes(L.T("usb.write.readme").Replace("\n", "\r\n")));

            byte[] bytes;
            try { bytes = program.ReadAll(); }
            catch (UsbWriteException) { throw; }
            catch (Exception ex) { throw new UsbWriteException("copy", L.F("usb.write.err.copy", "DiskDuplicator.exe", ex.Message), ex); }
            cancel.ThrowIfCancellationRequested();
            WriteFile(UsbFs.Join(dir, "DiskDuplicator.exe"), bytes);
            Say(L.F("usb.job.log.copied", "DiskDuplicator.exe"));

            UsbStickInfo old = new UsbStickInfo();
            string json = UsbFs.Join(dir, UsbStick.StickJson);
            if (!fresh) UsbStick.ReadStickJson(json, old);
            string tag = image != null ? image.Manifest.Base : (old.Base ?? "");
            string created = !fresh && !string.IsNullOrEmpty(old.Created) ? old.Created : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            WriteFile(json, new UTF8Encoding(false).GetBytes(StickJson(L.Ru ? "ru" : "en", tag, spec.AppVersion ?? Program.Version, created)));
            Say(L.F("usb.job.log.copied", UsbStick.StickJson));
        }

        /// <summary>{"format":1,"lang":"en|ru","base":"&lt;tag&gt;","app":"&lt;version&gt;","created":"&lt;ISO 8601 UTC&gt;"}</summary>
        public static string StickJson(string lang, string tag, string app, string created)
        {
            return "{\"format\":1,\"lang\":" + Js(lang) + ",\"base\":" + Js(tag) + ",\"app\":" + Js(app) + ",\"created\":" + Js(created) + "}";
        }

        static string Js(string s)
        {
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>UsbFs.WriteReplace with the errors of the job ("copy", "reparse", cancellation).</summary>
        void WriteFile(string path, byte[] data)
        {
            UsbIoTrace.Begin("p2 file write, read back and rename " + UsbFs.NameOf(path), -1, data.Length);
            try { UsbFs.WriteReplace(path, data, cancel); }
            catch (OperationCanceledException) { throw; }
            catch (UsbWriteException) { throw; }
            catch (Exception ex) { throw new UsbWriteException("copy", L.F("usb.write.err.copy", UsbFs.NameOf(path), ex.Message), ex); }
            finally { UsbIoTrace.End(0); }
        }
    }

    /// <summary>
    /// T-U19 (F6): the program file that step 7 copies to the stick. Normally it is held open from the start of the program with
    /// FileShare.Read | FileShare.Delete and read through that handle: nobody can change its bytes while it is open, and a file put at
    /// its path later is not the one copied. Delete sharing is allowed on purpose: the program's own updater renames the running exe
    /// (DiskDuplicator.exe.old); a rename does not change what the handle reads. When the file cannot be held, its SHA-256 is taken at
    /// once and the bytes read later must match it ("program" otherwise).
    /// </summary>
    internal sealed class UsbProgramFile : IDisposable
    {
        /// <summary>The running program, held since the start of the window (UsbStartup); null before that and in other modes.</summary>
        public static UsbProgramFile Running;

        public readonly string Path;
        FileStream held;
        string sha;

        UsbProgramFile(string path) { Path = path; }

        public bool IsHeld { get { return held != null; } }

        /// <summary>Holds the file (hold true and it can be opened), or else records its SHA-256 now.</summary>
        public static UsbProgramFile Open(string path, bool hold)
        {
            UsbProgramFile p = new UsbProgramFile(path);
            if (hold)
            {
                try { p.held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16); return p; }
                catch (Exception) { }
            }
            p.sha = UsbFetch.Sha256Hex(File.ReadAllBytes(path));
            return p;
        }

        /// <summary>The bytes of the program: from the held handle, or read again and compared with the SHA-256 taken when it was opened.</summary>
        public byte[] ReadAll()
        {
            FileStream f = held;
            if (f != null)
            {
                lock (f)
                {
                    if (f.Length > int.MaxValue) throw new IOException(Path);
                    byte[] b = new byte[f.Length];
                    f.Position = 0;
                    int got = 0;
                    while (got < b.Length)
                    {
                        int n = f.Read(b, got, b.Length - got);
                        if (n <= 0) throw new EndOfStreamException();
                        got += n;
                    }
                    return b;
                }
            }
            byte[] data = File.ReadAllBytes(Path);
            if (!string.Equals(UsbFetch.Sha256Hex(data), sha, StringComparison.Ordinal)) throw new UsbWriteException("program", L.T("usb.write.err.program"));
            return data;
        }

        public void Dispose()
        {
            FileStream f = held;
            held = null;
            if (f != null) f.Dispose();
        }
    }

    /// <summary>T-U19: what the bootable USB feature does when the window starts (not in --screenshot or command-line modes).</summary>
    internal static class UsbStartup
    {
        const string Key = @"Software\DiskDuplicator", TempBaseValue = "UsbTempBase";

        /// <summary>Holds the running exe (F6) and, in the background, removes leftover temporary folders in %TEMP% and in the folder the user chose last (F5).</summary>
        public static void Run()
        {
            try { UsbProgramFile.Running = UsbProgramFile.Open(Protect.ProgramPath, true); }
            catch (Exception ex) { DiagLog.Early("usb: the program file could not be opened: " + ex.Message); }
            string chosen = SavedTempBase();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    UsbTemp.CleanupStale(null, DiagLog.Early);
                    if (!string.IsNullOrEmpty(chosen)) UsbTemp.CleanupStale(chosen, DiagLog.Early);
                }
                catch (Exception) { }
            });
        }

        /// <summary>The temporary folder base the user chose last (HKCU\Software\DiskDuplicator, UsbTempBase), or null.</summary>
        public static string SavedTempBase()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key))
                {
                    string v = k != null ? k.GetValue(TempBaseValue) as string : null;
                    return !string.IsNullOrEmpty(v) && System.IO.Path.IsPathRooted(v) ? v : null;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>Remembers a temporary folder base the user chose, so that the next start cleans it as well.</summary>
        public static void SaveTempBase(string dir)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
                    if (k != null) k.SetValue(TempBaseValue, dir ?? "");
            }
            catch (Exception) { }
        }
    }
}
