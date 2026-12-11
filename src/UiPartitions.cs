using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskDuplicator
{
    // The "Partitions" page (T17): a preview. It reads partition tables (read-only), shows them as a map, lets the user build a plan
    // on a virtual copy (PartPlan), check it (Safety) and simulate it (DryRun). There is no path from here to a disk write:
    // this file only calls PartLayout.Read, DiskEnumerator.List, Health.ReadAll and the pure planner classes.
    internal sealed partial class MainUi
    {
        enum PartSel { None, Part, Free, Disk }

        /// <summary>Everything the page keeps for one disk: the layout as read, the plan on its virtual copy, the selection and the last results.</summary>
        sealed class PartState
        {
            public DiskInfo Disk;
            public DiskLayout Layout;
            public DiskContext Ctx;
            public PartPlan Plan;
            public PlanState Base;              // the layout as read, with labels and letters
            public PartSel Sel = PartSel.None;
            public long SelStart = -1;
            public bool HasForm;
            public OpKind Form;
            public string Message = "";
            public SafetyReport Safety;
            public DryRunReport Dry;
            public bool Checking;
        }

        sealed class Seg
        {
            public long Start, Length;
            public PartEntry P;
            public FreeSpan F;
            public double Weight;
        }

        RadioButton navParts;
        FrameworkElement partsPanel;
        StackPanel partsList;
        TextBlock txtPartsTitle, txtPartsSub, txtPartsBanner;
        Button btnPartsRefresh;
        WrapPanel partsLegend;
        bool partsView, partsLoading;
        int partsReads;                 // background reads of the Partitions page still running (load and checks, also superseded ones); no job starts meanwhile
        bool PartsReading { get { return partsReads > 0; } }
        string partsError;              // why the disks could not be listed (shown instead of "no disks"), null when they were
        int partsRequest, partsSel = -1;
        readonly List<PartState> partStates = new List<PartState>();

        const long PGiB = 1024L * 1024 * 1024;
        static readonly Brush SysFill = FrozenBrush(0x4B, 0x38, 0x30), DataFill = FrozenBrush(0x31, 0x45, 0x3A), OtherFill = FrozenBrush(0x33, 0x3C, 0x50),
            UnknownFill = FrozenBrush(0x45, 0x40, 0x30), FreeFill = FrozenBrush(0x22, 0x21, 0x1F), OtherLine = FrozenBrush(0x7F, 0x9C, 0xD6),
            SelLine = FrozenBrush(0xEC, 0xE9, 0xE1);

        static Brush FrozenBrush(byte r, byte g, byte b)
        {
            SolidColorBrush br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        void InitParts()
        {
            navParts = Get<RadioButton>("NavParts"); partsPanel = Get<FrameworkElement>("PartitionsPanel");
            partsList = Get<StackPanel>("PartsList");
            txtPartsTitle = Get<TextBlock>("TxtPartsTitle"); txtPartsSub = Get<TextBlock>("TxtPartsSub"); txtPartsBanner = Get<TextBlock>("TxtPartsBanner");
            btnPartsRefresh = Get<Button>("BtnPartsRefresh");
            partsLegend = Get<WrapPanel>("PartsLegend");
            navParts.Checked += delegate
            {
                healthView = false; partsView = true;
                setupPanel.Visibility = Visibility.Collapsed; healthPanel.Visibility = Visibility.Collapsed;
                partsPanel.Visibility = Visibility.Visible;
                LoadParts();
            };
            btnPartsRefresh.Click += delegate { LoadParts(); };
            ApplyPartTexts();
        }

        public void SelectPartitions() { navParts.IsChecked = true; }

        void ApplyPartTexts()
        {
            if (navParts == null) return;
            navParts.Content = L.T("nav.parts");
            txtPartsTitle.Text = L.T("title.parts"); txtPartsSub.Text = L.T("sub.parts"); txtPartsBanner.Text = L.T("part.banner");
            btnPartsRefresh.Content = L.T("part.refresh");
            BuildLegend();
            if (partsView) RenderParts();
        }

        // ------------------------------------------------------------ loading

        void LoadParts()
        {
            int request = ++partsRequest;
            partsLoading = true;
            partsError = null;
            partStates.Clear();
            partsSel = -1;
            RenderParts();
            if (Program.Demo)
            {
                FinishLoadParts(PartDemoStates());
                return;
            }
            bool busy = running;
            partsReads++;
            Task<List<PartState>> t = Task.Factory.StartNew<List<PartState>>(delegate { return ReadPartStates(busy); });
            t.ContinueWith(delegate(Task<List<PartState>> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    partsReads--;
                    if (request != partsRequest) return;
                    if (done.Exception != null) partsError = done.Exception.GetBaseException().Message;
                    FinishLoadParts(done.Exception == null ? done.Result : new List<PartState>());
                }));
            });
        }

        void FinishLoadParts(List<PartState> states)
        {
            partsLoading = false;
            partStates.Clear();
            partStates.AddRange(states);
            partsSel = partStates.Count > 0 ? 0 : -1;
            RenderParts();
        }

        /// <summary>Background thread: lists the disks, reads each partition table (read-only) and the health of the drives.</summary>
        static List<PartState> ReadPartStates(bool busy)
        {
            List<DiskInfo> disks = DiskEnumerator.List();
            Dictionary<int, HealthReport> health = new Dictionary<int, HealthReport>();
            try { foreach (HealthReport r in Health.ReadAll()) if (r.Disk != null) health[r.Disk.Number] = r; }
            catch (Exception) { }
            List<string> letters = new List<string>();
            foreach (DiskInfo d in disks)
                foreach (VolumeInfo v in d.Volumes)
                    foreach (string l in FsRules.SplitLetters(v.Letters)) if (!letters.Contains(l)) letters.Add(l);
            try
            {
                foreach (System.IO.DriveInfo di in System.IO.DriveInfo.GetDrives())
                {
                    string l = FsRules.NormLetter(di.Name.Substring(0, 1));
                    if (l.Length > 0 && !letters.Contains(l)) letters.Add(l);
                }
            }
            catch (Exception) { }
            List<PartState> list = new List<PartState>();
            foreach (DiskInfo d in disks)
            {
                HealthReport h;
                health.TryGetValue(d.Number, out h);
                DiskLayout layout = PartLayout.Read(d);
                DiskContext ctx = DiskContext.Of(layout, d, h);
                ctx.JobRunning = busy; ctx.LettersInUse = letters;
                list.Add(NewPartState(d, layout, ctx));
            }
            List<DiskLayout> layouts = new List<DiskLayout>();
            foreach (PartState s in list) layouts.Add(s.Layout);
            for (int i = 0; i < list.Count; i++) list[i].Ctx.OtherSignatures = OtherSignatures(layouts, i);
            return list;
        }

        /// <summary>The signatures of every layout but the one at <paramref name="self"/>; null when one of them could not be read
        /// (its signature is unknown, so a duplicate could not be ruled out).</summary>
        static List<string> OtherSignatures(List<DiskLayout> layouts, int self)
        {
            List<string> r = new List<string>();
            for (int i = 0; i < layouts.Count; i++)
            {
                if (i == self) continue;
                if (layouts[i] == null || layouts[i].Style == TableStyle.Unknown) return null;
                string sig = DiskContext.SignatureOf(layouts[i]);
                if (sig != null && !r.Contains(sig)) r.Add(sig);
            }
            return r;
        }

        static PartState NewPartState(DiskInfo d, DiskLayout layout, DiskContext ctx)
        {
            PartState s = new PartState();
            s.Disk = d; s.Layout = layout; s.Ctx = ctx;
            s.Plan = new PartPlan(ctx);
            s.Base = PlanState.From(ctx);
            return s;
        }

        static List<PartState> PartDemoStates()
        {
            List<PartDemoDisk> demo = PartDemo.Disks();
            List<string> letters = new List<string>(new string[] { "C:", "D:", "E:" });
            // The same health scores as the disk list and the Disk health page show for these sample disks.
            foreach (HealthReport r in DemoHealth())
                foreach (PartDemoDisk x in demo)
                    if (r.Disk != null && r.Disk.Number == x.Disk.Number) { r.Disk = x.Disk; x.Health = r; }
            List<PartState> list = new List<PartState>();
            List<DiskLayout> layouts = new List<DiskLayout>();
            foreach (PartDemoDisk x in demo) layouts.Add(x.Layout);
            for (int i = 0; i < demo.Count; i++)
            {
                PartDemoDisk x = demo[i];
                DiskContext ctx = DiskContext.Of(x.Layout, x.Disk, x.Health);
                ctx.SystemLetter = "C:"; ctx.ProgramLetter = "";
                ctx.StateKnown = true; ctx.LettersInUse = letters;
                ctx.OtherSignatures = OtherSignatures(layouts, i);
                list.Add(NewPartState(x.Disk, x.Layout, ctx));
            }
            return list;
        }

        // ------------------------------------------------------------ names and texts

        static string FsName(FsKind f)
        {
            switch (f)
            {
                case FsKind.Ntfs: return "NTFS";
                case FsKind.Fat12: return "FAT12";
                case FsKind.Fat16: return "FAT16";
                case FsKind.Fat32: return "FAT32";
                case FsKind.ExFat: return "exFAT";
                case FsKind.ReFS: return "ReFS";
                case FsKind.Ext2: return "ext2";
                case FsKind.Ext3: return "ext3";
                case FsKind.Ext4: return "ext4";
                case FsKind.Xfs: return "XFS";
                case FsKind.Btrfs: return "Btrfs";
                case FsKind.Swap: return "swap";
                case FsKind.BitLocker: return "BitLocker";
                case FsKind.Luks: return "LUKS";
                default: return L.T("part.fs." + f);        // Unknown, Raw ("unformatted"), UnknownData ("unknown contents")
            }
        }

        static string StyleName(DiskLayout l)
        {
            if (l.Style == TableStyle.Raw && l.WholeDiskFs != FsKind.Unknown) return L.F("part.style.whole", FsName(l.WholeDiskFs));
            if (l.Style == TableStyle.Raw && l.HasUnknownData) return L.T("part.style.rawdata");
            return L.T("part.style." + l.Style);
        }

        /// <summary>What the map shows for a disk without a partition table: a file system on the whole disk, unknown data, or nothing.</summary>
        static string RawDiskName(DiskLayout l)
        {
            if (l.WholeDiskFs != FsKind.Unknown) return L.F("part.rawdisk.fs", FsName(l.WholeDiskFs));
            if (l.HasUnknownData) return L.T("part.rawdisk.data");
            return L.T("part.rawdisk");
        }

        static string RiskName(Risk r) { return L.T("part.risk." + r); }

        Brush RiskBrush(Risk r)
        {
            return r == Risk.Info ? Res("Muted") : r == Risk.Low ? Res("Good") : r == Risk.Elevated ? Res("Warn") : Res("Danger");
        }

        static string ShortKind(PartKind k)
        {
            string key = "part.short." + k;
            string v = L.T(key);
            return v == key ? "" : v;
        }

        static string FirstLetter(string letters)
        {
            List<string> l = FsRules.SplitLetters(letters ?? "");
            return l.Count > 0 ? l[0] : "";
        }

        /// <summary>How the partition is named in the queue and on the map: its letter, else its short type, else its number.</summary>
        string PartName(PlanState st, PartEntry p)
        {
            if (p == null) return "?";
            string letter = FirstLetter(st.LetterOf(p));
            if (letter.Length > 0) return letter;
            string sk = ShortKind(p.Kind);
            if (sk.Length > 0) return sk;
            return L.F("part.partno", p.Index) + " (" + Fmt.Size(p.Length) + ")";
        }

        bool IsProtectedSeg(PartState s, PlanState st, PartEntry p)
        {
            PartKind k = p.Kind;
            if (k == PartKind.Efi || k == PartKind.Msr || k == PartKind.Recovery || k == PartKind.Oem || k == PartKind.BiosBoot) return true;
            return !st.Created.Contains(p.Start) && s.Ctx.ProtectedReason(p) != null;
        }

        /// <summary>0 system or protected, 1 data, 2 other system (read-only), 3 unknown.</summary>
        int SegClass(PartState s, PlanState st, PartEntry p)
        {
            if (IsProtectedSeg(s, st, p)) return 0;
            switch (p.Kind)
            {
                case PartKind.BasicData: return p.Fs == FsKind.Unknown ? 3 : 1;
                case PartKind.Unknown: return 3;
                default: return 2;
            }
        }

        static void ClassBrushes(int c, Brush accent, Brush good, Brush warn, Brush line, out Brush fill, out Brush stroke)
        {
            switch (c)
            {
                case 0: fill = SysFill; stroke = accent; break;
                case 1: fill = DataFill; stroke = good; break;
                case 2: fill = OtherFill; stroke = OtherLine; break;
                default: fill = UnknownFill; stroke = warn; break;
            }
        }

        // ------------------------------------------------------------ page

        void BuildLegend()
        {
            if (partsLegend == null) return;
            partsLegend.Children.Clear();
            string[] keys = { "part.leg.system", "part.leg.data", "part.leg.other", "part.leg.unknown", "part.leg.free" };
            Brush[] fills = { SysFill, DataFill, OtherFill, UnknownFill, FreeFill };
            Brush[] lines = { Res("Accent"), Res("Good"), OtherLine, Res("Warn"), Res("Line") };
            for (int i = 0; i < keys.Length; i++)
            {
                StackPanel item = new StackPanel();
                item.Orientation = Orientation.Horizontal; item.Margin = new Thickness(0, 0, 18, 6);
                Border sw = new Border();
                sw.Width = 14; sw.Height = 10; sw.CornerRadius = new CornerRadius(3); sw.Background = fills[i];
                sw.BorderBrush = lines[i]; sw.BorderThickness = new Thickness(1); sw.Margin = new Thickness(0, 0, 6, 0); sw.VerticalAlignment = VerticalAlignment.Center;
                item.Children.Add(sw);
                item.Children.Add(Tb(L.T(keys[i]), Res("Muted"), 11.5, false, false));
                partsLegend.Children.Add(item);
            }
        }

        void RenderParts()
        {
            if (partsList == null) return;
            partsList.Children.Clear();
            if (partsLoading) { partsList.Children.Add(Tb(L.T("part.loading"), Res("Muted"), 13.5, false, false)); return; }
            if (partStates.Count == 0)
            {
                TextBlock none = Tb(partsError != null ? L.F("part.loadfail", partsError) : L.T("nodisks"), partsError != null ? Res("Danger") : Res("Muted"), 13.5, false, false);
                none.TextWrapping = TextWrapping.Wrap;
                partsList.Children.Add(none);
                return;
            }
            for (int i = 0; i < partStates.Count; i++) partsList.Children.Add(DiskCard(i));
        }

        UIElement DiskCard(int index)
        {
            PartState s = partStates[index];
            bool selected = index == partsSel;
            Brush text = Res("Text"), muted = Res("Muted");
            Border card = new Border();
            card.Background = Res("Card"); card.BorderBrush = selected && partStates.Count > 1 ? Res("Accent") : Res("Line"); card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(12); card.Padding = new Thickness(18, 16, 18, 16); card.Margin = new Thickness(0, 0, 0, 12);
            StackPanel sp = new StackPanel();
            card.Child = sp;

            // header
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinition auto = new ColumnDefinition(); auto.Width = GridLength.Auto; head.ColumnDefinitions.Add(auto);
            head.Cursor = Cursors.Hand;
            head.Background = Brushes.Transparent;
            head.ToolTip = L.T("part.disk.select");
            StackPanel left = new StackPanel();
            TextBlock title = Tb(s.Disk.Title, text, 14.5, true, false);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(title);
            long size = s.Layout.DiskSize > 0 ? s.Layout.DiskSize : s.Disk.Size;
            // Size, bus and style as separate pieces (a narrow window wraps between them, never inside one); the sector sizes on a
            // line of their own, so the header never breaks in the middle of them.
            List<string> facts = new List<string>();
            facts.Add(Fmt.Size(size));
            if (s.Disk.Bus.Length > 0) facts.Add(s.Disk.Bus);
            facts.Add(StyleName(s.Layout));
            WrapPanel subPanel = new WrapPanel();
            subPanel.Margin = new Thickness(0, 4, 0, 0);
            for (int i = 0; i < facts.Count; i++)
                subPanel.Children.Add(Tb((i > 0 ? "  ·  " : "") + facts[i], muted, 12, false, true));
            left.Children.Add(subPanel);
            if (s.Layout.Style != TableStyle.Unknown)
            {
                TextBlock sect = Tb(L.F("part.sectors", s.Layout.LogicalSector, s.Layout.PhysicalSector), muted, 12, false, true);
                sect.Margin = new Thickness(0, 2, 0, 0); sect.TextTrimming = TextTrimming.CharacterEllipsis;
                left.Children.Add(sect);
            }
            head.Children.Add(left);
            StackPanel badges = new StackPanel();
            badges.Orientation = Orientation.Horizontal; badges.VerticalAlignment = VerticalAlignment.Top; badges.Margin = new Thickness(12, 0, 0, 0);
            if (s.Disk.Protected)
            {
                Border pb = Badge(s.Disk.Badge, Res("Accent"));
                pb.ToolTip = s.Disk.BadgeTip;
                badges.Children.Add(pb);
            }
            if (!s.Disk.ProtectionKnown)
            {
                Border ub = Badge(L.T("badge.protunknown"), Res("Warn"));
                ub.ToolTip = L.Code("volume.protection-unknown", "");
                badges.Children.Add(ub);
            }
            int score = s.Ctx.Health != null ? s.Ctx.Health.Score : -1;
            if (score >= 0)
            {
                int band = Health.Band(score);
                badges.Children.Add(Badge(L.F("part.health", score), Res(band == 0 ? "Good" : band == 1 ? "Warn" : "Danger")));
            }
            else badges.Children.Add(Badge(L.T("part.health.unknown"), muted));
            Grid.SetColumn(badges, 1);
            head.Children.Add(badges);
            int idx = index;
            head.MouseLeftButtonUp += delegate { SelectPart(idx, PartSel.Disk, -1); };
            sp.Children.Add(head);

            // problems found in the table
            int errs = 0, warns = 0, infos = 0;
            foreach (LayoutIssue i in s.Layout.Issues)
            {
                if (i.Severity == IssueSeverity.Error) errs++; else if (i.Severity == IssueSeverity.Warning) warns++; else infos++;
            }
            Brush issueBrush = errs > 0 ? Res("Danger") : warns > 0 ? Res("Warn") : Res("Muted");
            TextBlock sum = Tb(errs + warns + infos == 0 ? L.T("part.issues.none") : L.F("part.issues.sum", errs, warns, infos), issueBrush, 12, false, false);
            sum.Margin = new Thickness(0, 10, 0, 0); sum.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(sum);
            int shown = 0, hidden = 0;
            foreach (LayoutIssue i in s.Layout.Issues)
            {
                if (i.Severity == IssueSeverity.Info) continue;
                if (shown >= 4) { hidden++; continue; }
                shown++;
                TextBlock n = Tb("•  " + L.Code(i.Code, i.Text), i.Severity == IssueSeverity.Error ? Res("Danger") : Res("Warn"), 12, false, false);
                n.TextWrapping = TextWrapping.Wrap; n.Margin = new Thickness(0, 4, 0, 0);
                sp.Children.Add(n);
            }
            if (hidden > 0) sp.Children.Add(Tb(L.F("part.issues.more", hidden), muted, 12, false, false));

            // maps
            if (s.Layout.Style != TableStyle.Unknown)
            {
                sp.Children.Add(MapBar(index, s, s.Base, L.T("part.map.now")));
                if (s.Plan.Ops.Count > 0) sp.Children.Add(MapBar(index, s, s.Plan.After, L.T("part.map.after")));
            }
            else
            {
                TextBlock fail = Tb(L.T("part.readfail"), Res("Danger"), 12.5, false, false);
                fail.Margin = new Thickness(0, 12, 0, 0);
                sp.Children.Add(fail);
            }

            if (selected && s.Layout.Style != TableStyle.Unknown)
            {
                sp.Children.Add(DetailsPanel(index, s));
                sp.Children.Add(QueuePanel(index, s));
            }
            return card;
        }

        Border Badge(string text, Brush brush)
        {
            Border b = new Border();
            b.BorderBrush = brush; b.BorderThickness = new Thickness(1); b.CornerRadius = new CornerRadius(6);
            b.Padding = new Thickness(10, 4, 10, 4); b.Margin = new Thickness(6, 0, 0, 0);
            b.Child = Tb(text, brush, 11.5, true, false);
            return b;
        }

        void SelectPart(int index, PartSel kind, long start)
        {
            if (index < 0 || index >= partStates.Count) return;
            PartState s = partStates[index];
            partsSel = index;
            s.Sel = kind; s.SelStart = start; s.HasForm = false; s.Message = "";
            RenderParts();
        }

        // ------------------------------------------------------------ map

        List<Seg> Segments(PlanState st)
        {
            List<Seg> list = new List<Seg>();
            foreach (PartEntry p in st.Layout.Partitions)
            {
                if (!p.Valid || p.IsExtended) continue;
                Seg g = new Seg(); g.Start = p.Start; g.Length = p.Length; g.P = p;
                list.Add(g);
            }
            foreach (FreeSpan f in st.Layout.Free)
            {
                Seg g = new Seg(); g.Start = f.Start; g.Length = f.Length; g.F = f;
                list.Add(g);
            }
            list.Sort(delegate(Seg a, Seg b) { return a.Start.CompareTo(b.Start); });
            return list;
        }

        UIElement MapBar(int diskIndex, PartState s, PlanState st, string caption)
        {
            StackPanel box = new StackPanel();
            box.Margin = new Thickness(0, 14, 0, 0);
            TextBlock cap = Tb(caption, Res("Muted"), 11.5, false, false);
            cap.Margin = new Thickness(0, 0, 0, 6);
            box.Children.Add(cap);
            Grid g = new Grid();
            g.Height = 68;
            long total = st.Layout.SectorCount * st.Layout.LogicalSector;
            if (total <= 0) total = s.Disk.Size;
            List<Seg> segs = st.Layout.Style == TableStyle.Raw && st.Layout.Partitions.Count == 0 ? new List<Seg>() : Segments(st);
            if (segs.Count == 0)
            {
                // a disk without a partition table: one box for the whole disk
                Border raw = new Border();
                raw.CornerRadius = new CornerRadius(6); raw.Background = FreeFill; raw.BorderBrush = Res("Line"); raw.BorderThickness = new Thickness(1);
                raw.Margin = new Thickness(1.5); raw.Cursor = Cursors.Hand;
                StackPanel rp = new StackPanel(); rp.VerticalAlignment = VerticalAlignment.Center; rp.Margin = new Thickness(10, 0, 10, 0);
                rp.Children.Add(Tb(RawDiskName(st.Layout), Res("Text"), 12, true, false));
                rp.Children.Add(Tb(Fmt.Size(total), Res("Muted"), 11.5, false, false));
                raw.Child = rp;
                int di = diskIndex;
                raw.MouseLeftButtonUp += delegate { SelectPart(di, PartSel.Disk, -1); };
                g.Children.Add(raw);
                box.Children.Add(g);
                return box;
            }
            double sum = 0;
            foreach (Seg x in segs) { x.Weight = Math.Max((double)x.Length / total, 0.035); sum += x.Weight; }
            for (int i = 0; i < segs.Count; i++)
            {
                ColumnDefinition cd = new ColumnDefinition();
                cd.Width = new GridLength(segs[i].Weight, GridUnitType.Star);
                g.ColumnDefinitions.Add(cd);
                UIElement el = SegmentBox(diskIndex, s, st, segs[i], segs[i].Weight / sum * 640);
                Grid.SetColumn(el, i);
                g.Children.Add(el);
            }
            box.Children.Add(g);
            return box;
        }

        FrameworkElement Lock(Brush brush)
        {
            Grid g = new Grid();
            g.Width = 9; g.Height = 11; g.IsHitTestVisible = false;
            System.Windows.Shapes.Path shackle = new System.Windows.Shapes.Path();
            shackle.Data = Geometry.Parse("M2.5,5 V3.5 A2,2 0 0 1 6.5,3.5 V5");
            shackle.Stroke = brush; shackle.StrokeThickness = 1.2;
            System.Windows.Shapes.Path body = new System.Windows.Shapes.Path();
            body.Data = Geometry.Parse("M1,5 H8 V10.5 H1 Z");
            body.Fill = brush;
            g.Children.Add(shackle); g.Children.Add(body);
            return g;
        }

        UIElement SegmentBox(int diskIndex, PartState s, PlanState st, Seg seg, double px)
        {
            bool selected = s.Sel != PartSel.None && s.Sel != PartSel.Disk && s.SelStart == seg.Start && (s.Sel == PartSel.Free) == (seg.F != null);
            Brush fill, stroke;
            bool prot = false;
            string l1, l2 = "", l3 = "", tip;
            if (seg.F != null)
            {
                fill = FreeFill; stroke = Res("Line");
                l1 = L.T("part.free.short"); l2 = Fmt.Size(seg.Length);
                string full = L.T("part.free");
                tip = full + "\n" + Fmt.Size(seg.Length) + "\n" + L.T("part.d.offset") + ": " + Fmt.Size(seg.Start);
            }
            else
            {
                PartEntry p = seg.P;
                int c = SegClass(s, st, p);
                ClassBrushes(c, Res("Accent"), Res("Good"), Res("Warn"), Res("Line"), out fill, out stroke);
                prot = IsProtectedSeg(s, st, p);
                l1 = PartName(st, p);
                if (st.Created.Contains(p.Start)) l3 = L.T("part.created");
                l2 = FsName(p.Fs);
                if (l3.Length == 0) l3 = Fmt.Size(p.Length); else l3 = Fmt.Size(p.Length) + " · " + l3;
                tip = l1 + "\n" + L.T("part.kind." + p.Kind) + "\n" + FsName(p.Fs) + "\n" + Fmt.Size(p.Length) + "\n" + L.T("part.d.offset") + ": " + Fmt.Size(p.Start) +
                      (prot ? "\n" + L.T("part.protected") : "");
            }
            Border b = new Border();
            b.CornerRadius = new CornerRadius(6); b.Background = fill; b.BorderBrush = selected ? SelLine : stroke; b.BorderThickness = new Thickness(selected ? 2 : 1);
            b.Margin = new Thickness(1.5); b.Cursor = Cursors.Hand; b.ToolTip = tip;
            if (seg.F != null) b.BorderBrush = selected ? SelLine : Res("Line");
            Grid inner = new Grid();
            b.Child = inner;
            if (px >= 46)
            {
                StackPanel tp = new StackPanel();
                tp.Margin = new Thickness(7, 6, 7, 5); tp.VerticalAlignment = VerticalAlignment.Center; tp.IsHitTestVisible = false;
                TextBlock t1 = Tb(l1, Res("Text"), 12.5, true, false); t1.TextTrimming = TextTrimming.CharacterEllipsis;
                tp.Children.Add(t1);
                if (px >= 70 && l2.Length > 0) { TextBlock t2 = Tb(l2, Res("Text"), 11, false, false); t2.TextTrimming = TextTrimming.CharacterEllipsis; tp.Children.Add(t2); }
                if (px >= 70 && l3.Length > 0) { TextBlock t3 = Tb(l3, Res("Muted"), 11, false, false); t3.TextTrimming = TextTrimming.CharacterEllipsis; tp.Children.Add(t3); }
                inner.Children.Add(tp);
                if (prot && px >= 70)
                {
                    FrameworkElement lk = Lock(Res("Muted"));
                    lk.HorizontalAlignment = HorizontalAlignment.Right; lk.VerticalAlignment = VerticalAlignment.Top; lk.Margin = new Thickness(0, 6, 7, 0);
                    inner.Children.Add(lk);
                }
            }
            else if (prot)
            {
                FrameworkElement lk = Lock(Res("Muted"));
                lk.HorizontalAlignment = HorizontalAlignment.Center; lk.VerticalAlignment = VerticalAlignment.Center;
                inner.Children.Add(lk);
            }
            int di = diskIndex; long start = seg.Start; bool free = seg.F != null;
            b.MouseLeftButtonUp += delegate { SelectPart(di, free ? PartSel.Free : PartSel.Part, start); };
            b.MouseEnter += delegate { b.Opacity = 0.86; };
            b.MouseLeave += delegate { b.Opacity = 1; };
            return b;
        }

        // ------------------------------------------------------------ details and operations

        static FreeSpan FindFree(PlanState st, long start)
        {
            foreach (FreeSpan f in st.Layout.Free) if (start >= f.Start && start < f.End) return f;
            return null;
        }

        UIElement DetailsPanel(int index, PartState s)
        {
            PlanState st = s.Plan.After;
            Border box = new Border();
            box.Background = Res("Input"); box.BorderBrush = Res("Line"); box.BorderThickness = new Thickness(1);
            box.CornerRadius = new CornerRadius(10); box.Padding = new Thickness(16, 14, 16, 12); box.Margin = new Thickness(0, 16, 0, 0);
            StackPanel sp = new StackPanel();
            box.Child = sp;

            PartEntry p = null, container = null; FreeSpan f = null;
            if (s.Sel == PartSel.Part) p = st.FindAt(s.SelStart);
            else if (s.Sel == PartSel.Free) f = FindFree(st, s.SelStart);
            bool gone = (s.Sel == PartSel.Part && p == null) || (s.Sel == PartSel.Free && f == null);
            if (s.Sel == PartSel.None || gone)
            {
                sp.Children.Add(Tb(L.T("part.ops.pick"), Res("Muted"), 12.5, false, false));
                ((TextBlock)sp.Children[0]).TextWrapping = TextWrapping.Wrap;
                return box;
            }

            List<OpCheck> checks;
            if (p != null)
            {
                string pn = PartName(st, p);
                sp.Children.Add(Tb(L.F("part.d.part.title", pn), Res("Text"), 14, true, false));
                WrapPanel facts = new WrapPanel(); facts.Margin = new Thickness(0, 10, 0, 0);
                AddFact(facts, "part.d.kind", L.T("part.kind." + p.Kind));
                AddFact(facts, "part.d.fs", FsName(p.Fs));
                string letter = st.LetterOf(p), label = st.LabelOf(p);
                AddFact(facts, "part.d.letter", letter == null ? L.T("part.d.unknown") : letter.Length == 0 ? L.T("part.d.none") : letter);
                AddFact(facts, "part.d.label", label == null ? L.T("part.d.unknown") : label.Length == 0 ? L.T("part.d.none") : label);
                AddFact(facts, "part.d.offset", Fmt.Size(p.Start));
                AddFact(facts, "part.d.size", Fmt.Size(p.Length));
                AddFact(facts, "part.d.aligned", p.Aligned1MiB ? L.T("part.d.yes") : L.T("part.d.no"));
                if (st.Layout.Style == TableStyle.Mbr && p.Active) AddFact(facts, "part.d.table", L.T("part.d.active"));
                sp.Children.Add(facts);
                string why = st.Created.Contains(p.Start) ? null : s.Ctx.ProtectedReason(p);
                string prot = why == "volume.protection-unknown" ? L.T("part.d.protunknown") : why != null ? L.Code(why, why) :
                    IsProtectedSeg(s, st, p) ? L.Code("part.protected-kind", "") : (s.Ctx.Disk == null ? L.T("part.d.unknown") : L.T("part.d.notprot"));
                TextBlock pt = Tb(L.T("part.d.protect") + ": " + prot, why != null || IsProtectedSeg(s, st, p) ? Res("Warn") : Res("Muted"), 12, false, false);
                pt.TextWrapping = TextWrapping.Wrap; pt.Margin = new Thickness(0, 2, 0, 0);
                sp.Children.Add(pt);
                checks = Capabilities.For(s.Ctx, st, p);
            }
            else if (f != null)
            {
                sp.Children.Add(Tb(L.T(f.InsideExtended ? "part.d.free.ext.title" : "part.d.free.title"), Res("Text"), 14, true, false));
                WrapPanel facts = new WrapPanel(); facts.Margin = new Thickness(0, 10, 0, 0);
                AddFact(facts, "part.d.offset", Fmt.Size(f.Start));
                AddFact(facts, "part.d.size", Fmt.Size(f.Length));
                sp.Children.Add(facts);
                checks = Capabilities.For(s.Ctx, st, f);
                // The extended container itself is not drawn on the map; when it is empty, its free space is where it can be deleted (T18, L10).
                container = f.InsideExtended ? ContainerOf(st, f) : null;
                if (container != null && PartGeometry.Logicals(st.Layout) == 0)
                    checks.Add(Capabilities.Check(s.Ctx, st, PartOp.Delete(container)));
                else container = null;
            }
            else
            {
                sp.Children.Add(Tb(L.T("part.d.disk.title"), Res("Text"), 14, true, false));
                checks = Capabilities.ForDisk(s.Ctx, st);
            }

            TextBlock opsHead = Tb(L.T("part.ops"), Res("Muted"), 11.5, false, false);
            opsHead.Margin = new Thickness(0, 14, 0, 8);
            sp.Children.Add(opsHead);
            WrapPanel ops = new WrapPanel();
            bool later = false, formValid = false;
            foreach (OpCheck oc in checks)
            {
                if (Capabilities.IsStageLater(oc.Op)) { later = true; continue; }
                if (s.HasForm && s.Form == oc.Op && oc.Allowed) formValid = true;
                bool onContainer = container != null && oc.Op == OpKind.DeletePartition;
                ops.Children.Add(OpButton(index, s, oc, onContainer ? container : p, onContainer ? null : f, onContainer ? "part.op.DeleteExtended" : null));
            }
            sp.Children.Add(ops);
            if (later)
            {
                TextBlock lt = Tb(L.T("part.ops.later"), Res("Muted"), 11.5, false, false);
                lt.TextWrapping = TextWrapping.Wrap; lt.Margin = new Thickness(0, 0, 0, 4);
                sp.Children.Add(lt);
            }
            if (s.HasForm && !formValid) s.HasForm = false;
            if (s.HasForm) sp.Children.Add(OpForm(index, s, st, p, f));
            if (s.Message.Length > 0)
            {
                TextBlock m = Tb(s.Message, Res("Danger"), 12.5, false, false);
                m.TextWrapping = TextWrapping.Wrap; m.Margin = new Thickness(0, 10, 0, 0);
                sp.Children.Add(m);
            }
            return box;
        }

        /// <summary>The MBR extended container that holds the free span; null when none.</summary>
        static PartEntry ContainerOf(PlanState st, FreeSpan f)
        {
            foreach (PartEntry q in st.Layout.Partitions)
                if (q.IsExtended && q.Valid && f.Start >= q.Start && f.End <= q.End) return q;
            return null;
        }

        void AddFact(WrapPanel wp, string captionKey, string value)
        {
            StackPanel f = new StackPanel();
            f.Width = 140; f.Margin = new Thickness(0, 0, 8, 10);
            f.Children.Add(Tb(L.T(captionKey), Res("Muted"), 11.5, false, false));
            TextBlock v = Tb(value, Res("Text"), 13, true, false);
            v.TextTrimming = TextTrimming.CharacterEllipsis; v.Margin = new Thickness(0, 2, 0, 0); v.ToolTip = value;
            f.Children.Add(v);
            wp.Children.Add(f);
        }

        UIElement OpButton(int index, PartState s, OpCheck oc, PartEntry p, FreeSpan f, string labelKey)
        {
            StackPanel item = new StackPanel();
            item.Width = 190; item.Margin = new Thickness(0, 0, 10, 10);
            Button b = new Button();
            b.Style = (Style)Window.FindResource("Ghost");
            b.Padding = new Thickness(10, 6, 10, 6); b.FontSize = 12.5;
            b.Content = L.T(labelKey ?? "part.op." + oc.Op);
            b.IsEnabled = oc.Allowed && !s.Checking;        // nothing changes the plan while a check of it runs
            ToolTipService.SetShowOnDisabled(b, true);
            string reason = L.Code(oc.Code, oc.Text);
            if (!oc.Allowed) b.ToolTip = reason;
            item.Children.Add(b);
            TextBlock note = oc.Allowed ? Tb(L.F("part.r.risk", RiskName(oc.Risk)), RiskBrush(oc.Risk), 11, false, false) : Tb(reason, Res("Muted"), 11, false, false);
            note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(2, 3, 2, 0);
            item.Children.Add(note);
            OpKind k = oc.Op;
            b.Click += delegate { OnOpClick(index, s, k, p, f); };
            return item;
        }

        void OnOpClick(int index, PartState s, OpKind k, PartEntry p, FreeSpan f)
        {
            s.Message = "";
            switch (k)
            {
                case OpKind.DeletePartition: AddOp(s, PartOp.Delete(p)); return;
                case OpKind.RemoveLetter: AddOp(s, PartOp.RemoveLetter(p)); return;
                case OpKind.SetActive: AddOp(s, PartOp.SetActive(p)); return;
                case OpKind.Hide: AddOp(s, PartOp.Hide(p)); return;
                case OpKind.Unhide: AddOp(s, PartOp.Unhide(p)); return;
            }
            s.HasForm = true; s.Form = k;
            RenderParts();
        }

        /// <summary>Queues the operation on the virtual copy. A refusal is shown to the user and nothing is queued.</summary>
        bool AddOp(PartState s, PartOp op)
        {
            if (s.Checking) return false;
            OpCheck c = s.Plan.Add(op);
            s.Safety = null; s.Dry = null;
            if (!c.Allowed)
            {
                s.Message = L.F("part.f.refused", L.Code(c.Code, c.Text));
                RenderParts();
                return false;
            }
            s.Message = ""; s.HasForm = false;
            RenderParts();
            return true;
        }

        static readonly FsKind[] FormatFs = { FsKind.Ntfs, FsKind.Fat32, FsKind.ExFat, FsKind.Fat16, FsKind.ReFS };

        ComboBox Combo(string[] items, int selected, double width)
        {
            ComboBox c = new ComboBox();
            c.Width = width; c.Height = 32; c.FontSize = 12.5; c.Margin = new Thickness(0, 0, 8, 0);
            foreach (string it in items) c.Items.Add(it);
            c.SelectedIndex = selected;
            return c;
        }

        TextBox Input(string text, double width)
        {
            TextBox t = new TextBox();
            t.Width = width; t.Height = 32; t.FontSize = 12.5; t.Margin = new Thickness(0, 0, 8, 0); t.Text = text;
            return t;
        }

        static string SizeText(long bytes, out int unit)
        {
            if (bytes >= PGiB) { unit = 1; return (Math.Floor(bytes / (double)PGiB * 100) / 100).ToString("0.##", CultureInfo.InvariantCulture); }
            unit = 0; return (bytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
        }

        static bool ReadSize(TextBox tb, ComboBox unit, out long bytes, out string code)
        {
            string u = unit.SelectedIndex == 0 ? "MB" : unit.SelectedIndex == 1 ? "GB" : "B";
            return PartSize.TryParse(tb.Text.Trim() + " " + u, out bytes, out code);
        }

        StackPanel Field(string captionKey, UIElement control)
        {
            StackPanel f = new StackPanel();
            f.Margin = new Thickness(0, 0, 14, 8);
            f.Children.Add(Tb(L.T(captionKey), Res("Muted"), 11.5, false, false));
            ((FrameworkElement)control).Margin = new Thickness(0, 4, 0, 0);
            f.Children.Add(control);
            return f;
        }

        /// <summary>The parameters of the chosen operation. Adding calls the planner, which checks the rules again; nothing is written.</summary>
        UIElement OpForm(int index, PartState s, PlanState st, PartEntry p, FreeSpan f)
        {
            OpKind k = s.Form;
            Border box = new Border();
            box.BorderBrush = Res("Line"); box.BorderThickness = new Thickness(0, 1, 0, 0); box.Margin = new Thickness(0, 4, 0, 0); box.Padding = new Thickness(0, 12, 0, 0);
            StackPanel sp = new StackPanel();
            box.Child = sp;
            sp.Children.Add(Tb(L.T("part.op." + k).TrimEnd('…'), Res("Text"), 13, true, false));
            WrapPanel row = new WrapPanel(); row.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(row);

            TextBox size = null, label = null;
            ComboBox unit = null, fs = null, letter = null, style = null;
            long maxBytes = 0;
            string[] units = { L.T("part.f.mb"), L.T("part.f.gb"), L.T("part.f.bytes") };

            if (k == OpKind.Shrink || k == OpKind.Extend || k == OpKind.CreatePartition)
            {
                long cur = p != null ? p.Length : f != null ? f.AlignedLength : 0;
                if (k == OpKind.Extend && p != null) maxBytes = PartGeometry.MaxExtendLength(st.Layout, p);
                else if (k == OpKind.CreatePartition && f != null) maxBytes = f.AlignedLength;
                int u;
                string t = SizeText(cur, out u);
                size = Input(t, 110); unit = Combo(units, u, 84);
                StackPanel sz = new StackPanel(); sz.Orientation = Orientation.Horizontal;
                sz.Children.Add(size); sz.Children.Add(unit);
                if (maxBytes > 0)
                {
                    Button mx = new Button();
                    mx.Style = (Style)Window.FindResource("Ghost");
                    mx.Padding = new Thickness(10, 4, 10, 4); mx.FontSize = 11.5; mx.Height = 32; mx.Content = L.T("part.f.max");
                    mx.ToolTip = L.F("part.f.maxinfo", Fmt.Size(maxBytes));
                    long mb = maxBytes; TextBox tbx = size; ComboBox cbx = unit;
                    mx.Click += delegate { tbx.Text = mb.ToString(CultureInfo.InvariantCulture); cbx.SelectedIndex = 2; };
                    sz.Children.Add(mx);
                }
                row.Children.Add(Field(k == OpKind.CreatePartition ? "part.f.size" : "part.f.newsize", sz));
                if (p != null)
                {
                    TextBlock nowt = Tb(L.F("part.f.now", Fmt.Size(p.Length)) + (maxBytes > 0 ? "  ·  " + L.F("part.f.maxinfo", Fmt.Size(maxBytes)) : ""), Res("Muted"), 11.5, false, false);
                    nowt.Margin = new Thickness(0, 0, 0, 6);
                    sp.Children.Add(nowt);
                }
                else if (maxBytes > 0)
                {
                    TextBlock nowt = Tb(L.F("part.f.maxinfo", Fmt.Size(maxBytes)), Res("Muted"), 11.5, false, false);
                    nowt.Margin = new Thickness(0, 0, 0, 6);
                    sp.Children.Add(nowt);
                }
            }
            if (k == OpKind.Format || k == OpKind.CreatePartition)
            {
                List<string> names = new List<string>();
                if (k == OpKind.CreatePartition) names.Add(L.T("part.f.nofmt"));
                foreach (FsKind x in FormatFs) names.Add(FsName(x));
                fs = Combo(names.ToArray(), k == OpKind.CreatePartition ? 1 : 0, 150);
                row.Children.Add(Field("part.f.fs", fs));
            }
            if (k == OpKind.Format || k == OpKind.CreatePartition || k == OpKind.SetLabel)
            {
                string cur = k == OpKind.SetLabel && p != null ? (st.LabelOf(p) ?? "") : "";
                label = Input(cur, 190);
                row.Children.Add(Field("part.f.label", label));
            }
            string[] letterNames = null;
            if (k == OpKind.SetLetter)
            {
                List<string> free = new List<string>();
                for (char c = 'C'; c <= 'Z'; c++)
                {
                    string l = c + ":";
                    bool used = s.Ctx.LettersInUse.Contains(l);
                    foreach (string v in st.Letters.Values) if (FsRules.SplitLetters(v).Contains(l)) used = true;
                    if (!used) free.Add(l);
                }
                letterNames = free.ToArray();
                if (letterNames.Length > 0) { letter = Combo(letterNames, 0, 90); row.Children.Add(Field("part.f.letter", letter)); }
                else sp.Children.Add(Tb(L.T("part.f.noletter"), Res("Warn"), 12, false, false));
            }
            if (k == OpKind.InitializeDisk)
            {
                style = Combo(new string[] { "GPT", "MBR" }, 0, 100);
                row.Children.Add(Field("part.f.style", style));
            }
            if (k == OpKind.Format)
            {
                TextBlock warn = Tb(L.T("part.f.dataloss"), Res("Warn"), 12, false, false);
                warn.Margin = new Thickness(0, 0, 0, 6);
                sp.Children.Add(warn);
            }

            StackPanel btns = new StackPanel(); btns.Orientation = Orientation.Horizontal; btns.Margin = new Thickness(0, 4, 0, 0);
            Button add = new Button();
            add.Style = (Style)Window.FindResource("Primary");
            add.Padding = new Thickness(16, 7, 16, 7); add.FontSize = 12.5; add.Content = L.T("part.f.add"); add.Margin = new Thickness(0, 0, 8, 0);
            add.IsEnabled = !(k == OpKind.SetLetter && letter == null) && !s.Checking;
            Button cancel = new Button();
            cancel.Style = (Style)Window.FindResource("Ghost");
            cancel.Padding = new Thickness(14, 7, 14, 7); cancel.FontSize = 12.5; cancel.Content = L.T("part.f.cancel");
            btns.Children.Add(add); btns.Children.Add(cancel);
            sp.Children.Add(btns);
            cancel.Click += delegate { s.HasForm = false; s.Message = ""; RenderParts(); };

            TextBox fSize = size, fLabel = label; ComboBox fUnit = unit, fFs = fs, fLetter = letter, fStyle = style;
            add.Click += delegate
            {
                long bytes = 0; string code;
                if (fSize != null && !ReadSize(fSize, fUnit, out bytes, out code))
                {
                    s.Message = L.F("part.f.refused", L.Code(code, PartSize.Message(code)));
                    RenderParts();
                    return;
                }
                string lab = fLabel != null ? fLabel.Text : "";
                switch (k)
                {
                    case OpKind.Shrink: AddOp(s, PartOp.Shrink(p, bytes)); break;
                    case OpKind.Extend: AddOp(s, PartOp.Extend(p, bytes)); break;
                    case OpKind.SetLabel: AddOp(s, PartOp.SetLabel(p, lab)); break;
                    case OpKind.SetLetter: if (fLetter != null) AddOp(s, PartOp.SetLetter(p, letterNames[fLetter.SelectedIndex])); break;
                    case OpKind.InitializeDisk: AddOp(s, PartOp.Initialize(fStyle.SelectedIndex == 0 ? TableStyle.Gpt : TableStyle.Mbr)); break;
                    case OpKind.Format: AddOp(s, PartOp.FormatAs(p, FormatFs[fFs.SelectedIndex], 0, lab)); break;
                    case OpKind.CreatePartition:
                    {
                        long newStart = f != null ? f.AlignedStart : -1;
                        if (!AddOp(s, PartOp.CreateIn(f, bytes))) break;
                        if (fFs.SelectedIndex > 0)
                        {
                            PartEntry created = s.Plan.After.FindAt(newStart);
                            if (created != null)
                            {
                                // The label is set by the format; the partition is new, so the format is checked on the virtual copy like any other step.
                                AddOp(s, PartOp.FormatAs(created, FormatFs[fFs.SelectedIndex - 1], 0, lab));
                            }
                        }
                        break;
                    }
                }
            };
            return box;
        }

        // ------------------------------------------------------------ queue

        string OpLine(PartState s, int i)
        {
            PartOp op = s.Plan.Ops[i];
            PlanState before = s.Plan.StateAt(i);
            PartEntry p = op.TargetsPartition ? before.Find(op.TargetStart, op.TargetLength) : null;
            string name = PartName(before, p);
            switch (op.Kind)
            {
                case OpKind.CreatePartition: return L.F("part.opd.CreatePartition", Fmt.Size(op.TargetStart), Fmt.Size(op.TargetLength));
                case OpKind.DeletePartition: return L.F("part.opd.DeletePartition", name);
                case OpKind.Format:
                    return op.Label.Length > 0 ? L.F("part.opd.Format.label", name, FsName(op.Fs), op.Label) : L.F("part.opd.Format", name, FsName(op.Fs));
                case OpKind.Shrink: return L.F("part.opd.Shrink", name, Fmt.Size(op.Size));
                case OpKind.Extend: return L.F("part.opd.Extend", name, Fmt.Size(op.Size));
                case OpKind.SetLabel: return L.F("part.opd.SetLabel", name, op.Label);
                case OpKind.SetLetter: return L.F("part.opd.SetLetter", name, op.Letter);
                case OpKind.RemoveLetter: return L.F("part.opd.RemoveLetter", name);
                case OpKind.SetActive: return L.F("part.opd.SetActive", name);
                case OpKind.Hide: return L.F("part.opd.Hide", name);
                case OpKind.Unhide: return L.F("part.opd.Unhide", name);
                case OpKind.InitializeDisk: return L.F("part.opd.InitializeDisk", L.T("part.style." + op.Style));
                default: return L.T("part.op." + op.Kind);
            }
        }

        Button SmallButton(string text, bool enabled, RoutedEventHandler click)
        {
            Button b = new Button();
            b.Style = (Style)Window.FindResource("Ghost");
            b.Padding = new Thickness(12, 6, 12, 6); b.FontSize = 12; b.Margin = new Thickness(0, 0, 8, 6);
            b.Content = text; b.IsEnabled = enabled;
            if (click != null) b.Click += click;
            return b;
        }

        UIElement QueuePanel(int index, PartState s)
        {
            Border box = new Border();
            box.BorderBrush = Res("Line"); box.BorderThickness = new Thickness(0, 1, 0, 0); box.Margin = new Thickness(0, 18, 0, 0); box.Padding = new Thickness(0, 14, 0, 0);
            StackPanel sp = new StackPanel();
            box.Child = sp;
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinition auto = new ColumnDefinition(); auto.Width = GridLength.Auto; head.ColumnDefinitions.Add(auto);
            head.Children.Add(Tb(L.T("part.q.title"), Res("Text"), 14, true, false));
            int n = s.Plan.Ops.Count;
            if (n > 0)
            {
                Risk total = s.Plan.TotalRisk;
                TextBlock tr = Tb(L.F("part.q.risk", RiskName(total)), RiskBrush(total), 12, true, false);
                tr.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(tr, 1);
                head.Children.Add(tr);
            }
            sp.Children.Add(head);

            if (n == 0)
            {
                TextBlock e = Tb(L.T("part.q.empty"), Res("Muted"), 12.5, false, false);
                e.TextWrapping = TextWrapping.Wrap; e.Margin = new Thickness(0, 8, 0, 4);
                sp.Children.Add(e);
            }
            for (int i = 0; i < n; i++)
            {
                PlanState before = s.Plan.StateAt(i);
                Risk r = Capabilities.Check(s.Ctx, before, s.Plan.Ops[i]).Risk;
                Grid row = new Grid(); row.Margin = new Thickness(0, 8, 0, 0);
                ColumnDefinition c0 = new ColumnDefinition(); c0.Width = new GridLength(30);
                ColumnDefinition c1 = new ColumnDefinition();
                ColumnDefinition c2 = new ColumnDefinition(); c2.Width = GridLength.Auto;
                row.ColumnDefinitions.Add(c0); row.ColumnDefinitions.Add(c1); row.ColumnDefinitions.Add(c2);
                TextBlock num = Tb((i + 1) + ".", Res("Muted"), 12.5, false, true);
                row.Children.Add(num);
                TextBlock line = Tb(OpLine(s, i), Res("Text"), 12.5, false, false);
                line.TextWrapping = TextWrapping.Wrap;
                Grid.SetColumn(line, 1); row.Children.Add(line);
                Border rb = Badge(RiskName(r), RiskBrush(r));
                rb.Padding = new Thickness(8, 2, 8, 2); rb.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetColumn(rb, 2); row.Children.Add(rb);
                sp.Children.Add(row);
            }

            WrapPanel btns = new WrapPanel(); btns.Margin = new Thickness(0, 14, 0, 0);
            // While a check runs the plan stays as it was handed to the check (T18, H5).
            bool idle = !s.Checking;
            btns.Children.Add(SmallButton(L.T("part.q.undo"), s.Plan.CanUndo && idle, delegate { if (!s.Checking) { s.Plan.Undo(); PlanChanged(s); } }));
            btns.Children.Add(SmallButton(L.T("part.q.redo"), s.Plan.CanRedo && idle, delegate { if (!s.Checking) { s.Plan.Redo(); PlanChanged(s); } }));
            btns.Children.Add(SmallButton(L.T("part.q.undoall"), (s.Plan.CanUndo || s.Plan.CanRedo) && idle, delegate { if (!s.Checking) { s.Plan.UndoAll(); PlanChanged(s); } }));
            btns.Children.Add(SmallButton(L.T("part.q.check"), n > 0 && idle, delegate { RunCheck(s); }));
            btns.Children.Add(SmallButton(L.T("part.q.simulate"), n > 0 && idle, delegate { if (!s.Checking) { s.Safety = null; s.Dry = DryRun.Run(s.Plan); RenderParts(); } }));
            sp.Children.Add(btns);

            // Apply stays off in this version: there is no code path that writes to a disk.
            StackPanel ap = new StackPanel(); ap.Orientation = Orientation.Horizontal; ap.Margin = new Thickness(0, 4, 0, 0);
            Button apply = new Button();
            apply.Style = (Style)Window.FindResource("Primary");
            apply.Padding = new Thickness(18, 8, 18, 8); apply.FontSize = 12.5; apply.Content = L.T("part.q.apply"); apply.IsEnabled = false;
            apply.VerticalAlignment = VerticalAlignment.Top;
            ap.Children.Add(apply);
            TextBlock off = Tb(L.T("part.q.apply.off"), Res("Warn"), 12, false, false);
            off.TextWrapping = TextWrapping.Wrap; off.Margin = new Thickness(12, 0, 0, 0); off.VerticalAlignment = VerticalAlignment.Center; off.MaxWidth = 460;
            ap.Children.Add(off);
            sp.Children.Add(ap);

            if (s.Checking) sp.Children.Add(Tb(L.T("part.r.checking"), Res("Muted"), 12.5, false, false));
            if (s.Safety != null) sp.Children.Add(SafetyView(s));
            if (s.Dry != null) sp.Children.Add(DryView(s));
            return box;
        }

        void PlanChanged(PartState s)
        {
            s.Safety = null; s.Dry = null; s.Message = "";
            RenderParts();
        }

        // ------------------------------------------------------------ check and simulate

        void RunCheck(PartState s)
        {
            if (s.Checking) return;
            s.Dry = null; s.Safety = null; s.Message = "";
            if (Program.Demo)
            {
                // The sample disks cannot change: "the disk now" is the same layout.
                s.Safety = Safety.Check(s.Plan, s.Ctx, DiskIdentity.Of(s.Ctx.Disk));
                RenderParts();
                return;
            }
            // The background works on a frozen copy of the plan, taken here on the UI thread; the result is dropped if the plan
            // changed meanwhile (T18, H5). The operation buttons and Undo / Redo stay off while it runs.
            PartPlan plan = s.Plan;
            PartPlan frozen = plan.Snapshot();
            int version = plan.Version;
            int number = s.Disk.Number;
            HealthReport health = s.Ctx.Health;
            List<string> letters = new List<string>(s.Ctx.LettersInUse);
            bool busy = running;
            s.Checking = true;
            RenderParts();
            partsReads++;
            Task<SafetyReport> t = Task.Factory.StartNew<SafetyReport>(delegate { return CheckNow(frozen, number, health, letters, busy); });
            t.ContinueWith(delegate(Task<SafetyReport> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    partsReads--;
                    s.Checking = false;
                    if (plan != s.Plan || plan.Version != version) { RenderParts(); return; }
                    if (done.Exception == null) s.Safety = done.Result;
                    else s.Message = L.F("part.r.checkfail", done.Exception.GetBaseException().Message);
                    RenderParts();
                }));
            });
        }

        /// <summary>Background: reads the disks again (read-only) and runs the safety checks of the frozen plan against what is there now.</summary>
        static SafetyReport CheckNow(PartPlan plan, int number, HealthReport health, List<string> letters, bool busy)
        {
            List<DiskInfo> disks = DiskEnumerator.List();
            DiskInfo fresh = null;
            foreach (DiskInfo d in disks) if (d.Number == number) fresh = d;
            DiskContext now = null;
            DiskIdentity id = null;
            if (fresh != null)
            {
                List<DiskLayout> layouts = new List<DiskLayout>();
                int self = -1;
                foreach (DiskInfo d in disks)
                {
                    if (d == fresh) self = layouts.Count;
                    layouts.Add(PartLayout.Read(d));
                }
                now = DiskContext.Of(layouts[self], fresh, health);
                now.JobRunning = busy; now.LettersInUse = letters;
                now.OtherSignatures = OtherSignatures(layouts, self);
                id = DiskIdentity.Of(fresh);
            }
            return Safety.Check(plan, now, id);
        }

        Brush StateBrush(CheckState c) { return c == CheckState.Passed ? Res("Good") : c == CheckState.Failed ? Res("Danger") : Res("Warn"); }

        string StateWord(CheckState c) { return L.T(c == CheckState.Passed ? "part.r.passed" : c == CheckState.Failed ? "part.r.failed" : "part.r.cannot"); }

        UIElement CheckRow(PlanCheck c)
        {
            Grid row = new Grid(); row.Margin = new Thickness(0, 5, 0, 0);
            ColumnDefinition c0 = new ColumnDefinition(); c0.Width = new GridLength(112);
            row.ColumnDefinitions.Add(c0); row.ColumnDefinitions.Add(new ColumnDefinition());
            StackPanel st = new StackPanel(); st.Orientation = Orientation.Horizontal;
            Border dot = new Border(); dot.Width = 8; dot.Height = 8; dot.CornerRadius = new CornerRadius(4); dot.Background = StateBrush(c.State); dot.Margin = new Thickness(0, 1, 7, 0);
            st.Children.Add(dot);
            st.Children.Add(Tb(StateWord(c.State), StateBrush(c.State), 11.5, true, false));
            row.Children.Add(st);
            TextBlock t = Tb(L.Code(c.TextCode ?? c.Code, c.Text), Res("Text"), 12, false, false);
            t.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(t, 1); row.Children.Add(t);
            return row;
        }

        UIElement ResultBox(string titleKey)
        {
            Border box = new Border();
            box.Background = Res("Input"); box.BorderBrush = Res("Line"); box.BorderThickness = new Thickness(1);
            box.CornerRadius = new CornerRadius(10); box.Padding = new Thickness(14, 12, 14, 12); box.Margin = new Thickness(0, 12, 0, 0);
            StackPanel sp = new StackPanel();
            box.Child = sp;
            sp.Children.Add(Tb(L.T(titleKey), Res("Text"), 13, true, false));
            return box;
        }

        UIElement SafetyView(PartState s)
        {
            Border box = (Border)ResultBox("part.r.check.title");
            StackPanel sp = (StackPanel)box.Child;
            Brush vb = s.Safety.Verdict == SafetyVerdict.Failed ? Res("Danger") : s.Safety.Verdict == SafetyVerdict.NotEnabled ? Res("Warn") : Res("Good");
            TextBlock v = Tb(L.T("part.r.verdict." + s.Safety.Verdict), vb, 12.5, false, false);
            v.TextWrapping = TextWrapping.Wrap; v.Margin = new Thickness(0, 4, 0, 4);
            sp.Children.Add(v);
            foreach (PlanCheck c in s.Safety.Checks) sp.Children.Add(CheckRow(c));
            return box;
        }

        UIElement DryView(PartState s)
        {
            DryRunReport r = s.Dry;
            Border box = (Border)ResultBox("part.r.sim.title");
            StackPanel sp = (StackPanel)box.Child;
            TextBlock v = Tb(L.T(r.Ok ? "part.r.sim.ok" : "part.r.sim.bad"), r.Ok ? Res("Good") : Res("Danger"), 12.5, false, false);
            v.TextWrapping = TextWrapping.Wrap; v.Margin = new Thickness(0, 4, 0, 4);
            sp.Children.Add(v);
            foreach (DryStep st in r.Steps)
            {
                int i = st.Number - 1;
                string line = st.Number + ".  " + (i >= 0 && i < s.Plan.Ops.Count ? OpLine(s, i) : "?");
                if (st.AfterStart >= 0 && st.BeforeLength > 0 && st.AfterLength > 0 && st.BeforeLength != st.AfterLength)
                    line += "  (" + L.F("part.r.step.size", Fmt.Size(st.BeforeLength), Fmt.Size(st.AfterLength)) + ")";
                Grid row = new Grid(); row.Margin = new Thickness(0, 6, 0, 0);
                row.ColumnDefinitions.Add(new ColumnDefinition());
                ColumnDefinition c1 = new ColumnDefinition(); c1.Width = GridLength.Auto; row.ColumnDefinitions.Add(c1);
                TextBlock t = Tb(line, Res("Text"), 12.5, false, false);
                t.TextWrapping = TextWrapping.Wrap;
                row.Children.Add(t);
                StackPanel tags = new StackPanel(); tags.Orientation = Orientation.Horizontal; tags.VerticalAlignment = VerticalAlignment.Top;
                tags.Children.Add(Tb(L.T(st.Ok ? "part.r.step.ok" : "part.r.step.bad"), st.Ok ? Res("Good") : Res("Danger"), 11.5, true, false));
                TextBlock rk = Tb("  ·  " + RiskName(st.Risk), RiskBrush(st.Risk), 11.5, false, false);
                tags.Children.Add(rk);
                tags.Margin = new Thickness(10, 1, 0, 0);
                Grid.SetColumn(tags, 1); row.Children.Add(tags);
                sp.Children.Add(row);
                foreach (PlanCheck c in st.Checks) if (!c.Passed) sp.Children.Add(CheckRow(c));
            }
            TextBlock rh = Tb(L.T("part.r.result"), Res("Muted"), 11.5, false, false);
            rh.Margin = new Thickness(0, 12, 0, 0);
            sp.Children.Add(rh);
            foreach (PlanCheck c in r.Checks) sp.Children.Add(CheckRow(c));
            if (r.Preconditions.Count > 0)
            {
                TextBlock ph = Tb(L.T("part.r.pre"), Res("Muted"), 11.5, false, false);
                ph.Margin = new Thickness(0, 12, 0, 2);
                sp.Children.Add(ph);
                foreach (Precondition p in r.Preconditions)
                {
                    TextBlock pt = Tb("•  " + L.Code(p.Code, p.Text), Res("Text"), 12, false, false);
                    pt.TextWrapping = TextWrapping.Wrap; pt.Margin = new Thickness(0, 3, 0, 0);
                    sp.Children.Add(pt);
                }
            }
            return box;
        }

        // ------------------------------------------------------------ screenshot

        /// <summary>For the documentation screenshot: the sample data disk (Disk 1), D: selected and "shrink D by 100 GB" already queued.</summary>
        void PreparePartsScreenshot()
        {
            if (partStates.Count < 2) return;
            PartState s = partStates[1];
            foreach (PartEntry p in s.Base.Layout.Partitions)
            {
                if (!"D:".Equals(s.Base.LetterOf(p))) continue;
                s.Plan.Add(PartOp.Shrink(p, p.Length - 100L * PGiB));
                partsSel = 1; s.Sel = PartSel.Part; s.SelStart = p.Start;
            }
            if (Program.DemoPartsMore)
            {
                // a variant for checking the page by eye: the shrink form open, the safety checks and the simulation shown
                s.HasForm = true; s.Form = OpKind.Extend;
                RunCheck(s);
                s.Dry = DryRun.Run(s.Plan);
            }
            RenderParts();
        }
    }
}
