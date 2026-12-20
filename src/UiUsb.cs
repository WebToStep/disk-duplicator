using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shp = System.Windows.Shapes;

namespace DiskDuplicator
{
    // The "Bootable USB" page (T-U15): the choice of a drive, the confirmation, the animated run screen and the result screens of
    // docs/BOOT_USB.md section 4. All logic is the engine's: UsbPlan.Check (may this disk be written), UsbStick.Inspect (what is on it),
    // UsbJob (the nine steps). This file only draws them and passes the user's choices on. In a screenshot (Program.DemoUsb) the data comes
    // from UsbDemo and no job is ever started.
    internal sealed partial class MainUi
    {
        enum UsbStepState { Waiting, Active, Done, Skipped, Failed }

        /// <summary>One disk of the choice screen: what UsbPlan.Check said about it and, for the suitable ones, what UsbStick.Inspect found on it.</summary>
        sealed class UsbCard
        {
            public DiskInfo Disk;
            public UsbPlan.Eligibility El;
            public UsbStickInfo Info;
            public bool Suitable { get { return El != null && El.Ok; } }
        }

        // ------------------------------------------------------------ fields

        RadioButton navUsb;
        FrameworkElement usbPanel, usbChoose, usbOverlay, usbDlgVolBox;
        ScrollViewer usbRun;
        StackPanel usbList, usbRunBody, usbDlgVols;
        TextBlock txtUsbTitle, txtUsbSub, txtUsbNote, txtUsbOffline, txtUsbDlgTitle, txtUsbDlgBody, txtUsbDlgExtra;
        Button btnUsbRefresh, btnUsbOffline, btnUsbOfflineClear, btnUsbDlgCancel, btnUsbDlgOk;
        CheckBox chkUsb1, chkUsb2;
        bool usbView, usbLoading, usbShowRun;
        int usbRequest, usbSelDisk = -1;
        string usbError, usbOfflinePath, usbTempBase;
        readonly List<UsbCard> usbCards = new List<UsbCard>();
        Action usbDlgAction;
        bool usbDlgIsStop;

        // the run
        bool usbRunning, usbStopping, usbClosePending;
        CancellationTokenSource usbCts;
        Task usbTask;
        UsbJobSpec usbSpec;
        UsbJobResult usbResult;
        UsbJobProgress usbLastProgress, usbQueuedProgress;
        int usbProgressQueued;
        int usbCurrentStep;
        readonly UsbStepState[] usbSteps = new UsbStepState[10];
        TextBlock usbRunTitle, usbRunStatus, usbPct, usbStepLine, usbSpeedLine;
        ProgressBar usbOverall, usbStepBar;
        FrameworkElement usbProgressBox;
        Border usbResultCard, usbSchemeCard, usbStepsCard;
        Button usbBtnStop, usbBtnBack, usbBtnFolder;
        Grid usbScheme;
        readonly Border[] usbNodeBox = new Border[3], usbNodeHalo = new Border[3];
        readonly Shp.Path[] usbNodeIcon = new Shp.Path[3];
        readonly TextBlock[] usbNodeCaption = new TextBlock[3];
        readonly int[] usbNodeState = new int[3];
        readonly bool[] usbNodeAnim = new bool[3];
        readonly UsbLink[] usbLinks = new UsbLink[2];
        readonly UsbStepRow[] usbRows = new UsbStepRow[10];

        const string UsbIcoCloud = "M6.5,19 C3.5,19 2,16.8 2,14.6 C2,12.4 3.6,10.9 5.7,10.6 C6.3,7.4 8.8,5 12,5 C15,5 17.2,7 17.8,9.6 C20.4,9.9 22,11.7 22,14 C22,16.9 19.9,19 17,19 Z";
        const string UsbIcoFolder = "M2,6 Q2,5 3,5 H9 L11.5,8 H21 Q22,8 22,9 V19 Q22,20 21,20 H3 Q2,20 2,19 Z";
        const string UsbIcoPc = "M3,4 H21 V16 H3 Z M2,20 H22 M9,16 L8,20 M15,16 L16,20";
        const string UsbIcoStick = "M9,2 H15 V7 H9 Z M7,7 H17 V21 Q17,22 16,22 H8 Q7,22 7,21 Z M11,4.5 H11.02 M13,4.5 H13.02";

        // ------------------------------------------------------------ setup

        void InitUsb()
        {
            navUsb = Get<RadioButton>("NavUsb"); usbPanel = Get<FrameworkElement>("UsbPanel"); usbChoose = Get<FrameworkElement>("UsbChoose");
            usbRun = Get<ScrollViewer>("UsbRun"); usbRunBody = Get<StackPanel>("UsbRunBody"); usbList = Get<StackPanel>("UsbList");
            txtUsbTitle = Get<TextBlock>("TxtUsbTitle"); txtUsbSub = Get<TextBlock>("TxtUsbSub"); txtUsbNote = Get<TextBlock>("TxtUsbNote");
            txtUsbOffline = Get<TextBlock>("TxtUsbOffline");
            btnUsbRefresh = Get<Button>("BtnUsbRefresh"); btnUsbOffline = Get<Button>("BtnUsbOffline"); btnUsbOfflineClear = Get<Button>("BtnUsbOfflineClear");
            usbOverlay = Get<FrameworkElement>("UsbOverlay"); usbDlgVolBox = Get<FrameworkElement>("UsbDlgVolBox"); usbDlgVols = Get<StackPanel>("UsbDlgVols");
            txtUsbDlgTitle = Get<TextBlock>("TxtUsbDlgTitle"); txtUsbDlgBody = Get<TextBlock>("TxtUsbDlgBody"); txtUsbDlgExtra = Get<TextBlock>("TxtUsbDlgExtra");
            btnUsbDlgCancel = Get<Button>("BtnUsbDlgCancel"); btnUsbDlgOk = Get<Button>("BtnUsbDlgOk");
            chkUsb1 = Get<CheckBox>("ChkUsb1"); chkUsb2 = Get<CheckBox>("ChkUsb2");

            navUsb.Checked += delegate
            {
                healthView = false; partsView = false; usbView = true;
                setupPanel.Visibility = Visibility.Collapsed; healthPanel.Visibility = Visibility.Collapsed; partsPanel.Visibility = Visibility.Collapsed;
                usbPanel.Visibility = Visibility.Visible;
                if (!usbShowRun) LoadUsb();
            };
            navParts.Checked += delegate { usbView = false; usbPanel.Visibility = Visibility.Collapsed; };
            btnUsbRefresh.Click += delegate { LoadUsb(); };
            btnUsbOffline.Click += delegate { PickUsbOffline(); };
            btnUsbOfflineClear.Click += delegate { usbOfflinePath = null; ApplyUsbTexts(); LoadUsb(); };
            chkUsb1.Checked += delegate { RefreshUsbDlgOk(); };
            chkUsb1.Unchecked += delegate { RefreshUsbDlgOk(); };
            chkUsb2.Checked += delegate { RefreshUsbDlgOk(); };
            chkUsb2.Unchecked += delegate { RefreshUsbDlgOk(); };
            btnUsbDlgCancel.Click += delegate { CloseUsbDlg(); };
            btnUsbDlgOk.Click += delegate { Action a = usbDlgAction; CloseUsbDlg(); if (a != null) a(); };
            BuildUsbRun();
            // The animations run only while they can be seen: the page is shown, the window is not minimized, the user has not turned
            // animation off in Windows. Everything else is stopped (not just paused), so a hidden page costs nothing.
            usbRun.IsVisibleChanged += delegate { ApplyUsbScheme(); };
            Window.StateChanged += delegate { ApplyUsbScheme(); };
            ApplyUsbTexts();
        }

        public void SelectUsb() { navUsb.IsChecked = true; }

        void ApplyUsbTexts()
        {
            if (navUsb == null) return;
            navUsb.Content = L.T("usb.ui.nav");
            txtUsbTitle.Text = L.T("usb.ui.title"); txtUsbSub.Text = L.T("usb.ui.sub");
            btnUsbRefresh.Content = L.T("usb.ui.refresh");
            btnUsbOffline.Content = L.T("usb.ui.offline.link");
            btnUsbOfflineClear.Content = L.T("usb.ui.offline.clear");
            btnUsbDlgCancel.Content = L.T("btn.cancel");
            bool has = !string.IsNullOrEmpty(usbOfflinePath);
            txtUsbOffline.Visibility = Vis(has); btnUsbOfflineClear.Visibility = Vis(has);
            txtUsbOffline.Text = has ? L.F("usb.ui.offline.chosen", usbOfflinePath) : "";
            if (usbShowRun) ApplyUsbRunTexts();
            else if (usbView) RenderUsb();
        }

        void ShowUsbNote(string text)
        {
            txtUsbNote.Text = text ?? "";
            txtUsbNote.Visibility = Vis(!string.IsNullOrEmpty(text));
        }

        // ------------------------------------------------------------ loading the disks

        /// <summary>A disk was plugged in or removed: the list is read again, and a confirmation about the old list is withdrawn.</summary>
        void UsbDevicesChanged()
        {
            if (usbShowRun) return;
            bool asked = usbOverlay.Visibility == Visibility.Visible && !usbDlgIsStop;
            if (asked) CloseUsbDlg();
            LoadUsb();
            if (asked) ShowUsbNote(L.T("usb.ui.note.changed"));
        }

        void LoadUsb()
        {
            int request = ++usbRequest;
            usbLoading = true; usbError = null;
            ShowUsbNote(null);
            if (Program.Demo)
            {
                List<UsbCard> demo = new List<UsbCard>();
                UsbPlan.Context ctx = new UsbPlan.Context();
                foreach (DiskInfo d in UsbDemo.Disks())
                {
                    UsbCard c = new UsbCard();
                    c.Disk = d; c.El = UsbPlan.Check(d, ctx);
                    if (c.El.Ok) c.Info = UsbDemo.Stick(d);
                    demo.Add(c);
                }
                FinishLoadUsb(demo, null);
                return;
            }
            RenderUsb();
            string tempBase = usbTempBase, image = usbOfflinePath;
            Task<List<UsbCard>> t = Task.Factory.StartNew<List<UsbCard>>(delegate { return ReadUsbCards(tempBase, image); });
            t.ContinueWith(delegate(Task<List<UsbCard>> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (request != usbRequest) return;
                    if (done.Exception != null) FinishLoadUsb(new List<UsbCard>(), done.Exception.GetBaseException().Message);
                    else FinishLoadUsb(done.Result, null);
                }));
            });
        }

        /// <summary>Background thread: lists the disks, asks the engine which may be written, and looks at what the suitable ones hold (read-only).</summary>
        static List<UsbCard> ReadUsbCards(string tempBase, string imagePath)
        {
            List<DiskInfo> disks = DiskEnumerator.List();
            UsbPlan.Context ctx = UsbPlan.Context.Of(UsbTemp.RootOf(tempBase), imagePath);
            List<UsbCard> cards = new List<UsbCard>();
            foreach (DiskInfo d in disks)
            {
                UsbCard c = new UsbCard();
                c.Disk = d;
                c.El = UsbPlan.Check(d, ctx);
                if (c.El.Ok) c.Info = UsbStick.Inspect(d);
                cards.Add(c);
            }
            return cards;
        }

        void FinishLoadUsb(List<UsbCard> cards, string error)
        {
            usbLoading = false; usbError = error;
            usbCards.Clear();
            usbCards.AddRange(cards);
            bool keep = false;
            foreach (UsbCard c in usbCards) if (c.Disk.Number == usbSelDisk && c.Suitable && c.Info != null && c.Info.CanUpdateProgram) keep = true;
            if (!keep) usbSelDisk = -1;
            RenderUsb();
        }

        // ------------------------------------------------------------ the choice screen

        void RenderUsb()
        {
            usbList.Children.Clear();
            if (usbLoading) { usbList.Children.Add(Tb(L.T("usb.ui.loading"), Res("Muted"), 13.5, false, false)); return; }
            if (usbError != null)
            {
                TextBlock e = Tb(usbError, Res("Danger"), 13, false, false); e.TextWrapping = TextWrapping.Wrap;
                usbList.Children.Add(e);
                return;
            }
            List<UsbCard> good = new List<UsbCard>(), other = new List<UsbCard>();
            foreach (UsbCard c in usbCards) (c.Suitable ? good : other).Add(c);
            if (good.Count == 0)
            {
                TextBlock n = Tb(L.T("usb.ui.nousb"), Res("Muted"), 13.5, false, false);
                n.TextWrapping = TextWrapping.Wrap; n.Margin = new Thickness(0, 0, 0, 12);
                usbList.Children.Add(n);
            }
            foreach (UsbCard c in good) usbList.Children.Add(UsbCardView(c));
            if (other.Count > 0)
            {
                TextBlock h = Tb(L.T("usb.ui.group.other"), Res("Muted"), 12, false, false);
                h.Margin = new Thickness(2, 10, 0, 6);
                usbList.Children.Add(h);
                foreach (UsbCard c in other) usbList.Children.Add(UsbCardView(c));
            }
        }

        Button UsbButton(string text, bool primary)
        {
            Button b = new Button();
            b.Style = (Style)Window.FindResource(primary ? "Primary" : "Ghost");
            b.Content = text; b.Padding = new Thickness(18, 8, 18, 8);
            return b;
        }

        TextBlock UsbLine(string text, string brush, double size, bool mono)
        {
            TextBlock t = Tb(text, Res(brush), size, false, mono);
            t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(0, 5, 0, 0);
            return t;
        }

        FrameworkElement UsbCardView(UsbCard c)
        {
            DiskInfo d = c.Disk;
            bool selected = c.Suitable && d.Number == usbSelDisk;
            Border b = new Border();
            b.Background = Res(selected ? "AccentSoft" : "Card"); b.BorderBrush = Res(selected ? "Accent" : "Line");
            b.BorderThickness = new Thickness(1); b.CornerRadius = new CornerRadius(10); b.Padding = new Thickness(14, 11, 14, 11); b.Margin = new Thickness(0, 0, 0, 6);
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel text = new StackPanel();
            TextBlock title = Tb(d.Title, Res("Text"), 13.5, true, false); title.TextTrimming = TextTrimming.CharacterEllipsis;
            TextBlock sub = Tb(d.Subtitle, Res("Muted"), 12, false, true); sub.Margin = new Thickness(0, 4, 0, 0); sub.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(title); text.Children.Add(sub);
            g.Children.Add(text);
            StackPanel outer = new StackPanel();
            outer.Children.Add(g);
            b.Child = outer;

            if (!c.Suitable)
            {
                // dimmed, with the first reason; the tooltip lists them all
                string first = c.El != null && c.El.Reasons.Count > 0 ? c.El.Reasons[0] : "";
                text.Children.Add(UsbLine(first, "Muted", 12, false));
                b.Opacity = 0.55;
                if (c.El != null && c.El.Reasons.Count > 0) b.ToolTip = string.Join("\n\n", c.El.Reasons.ToArray());
                return b;
            }

            UsbStickInfo info = c.Info ?? new UsbStickInfo();
            UsbStickState st = info.State;
            if (st == UsbStickState.Blank)
            {
                text.Children.Add(UsbLine(L.T("usb.ui.empty"), "Muted", 12.5, false));
                AddUsbAction(g, UsbButton(L.T("usb.ui.btn.create"), true), delegate { AskUsbCreate(c); });
            }
            else if (st == UsbStickState.Foreign || st == UsbStickState.OursNoData)
            {
                text.Children.Add(UsbLine(info.Text, st == UsbStickState.OursNoData ? "Warn" : "Muted", 12.5, false));
                AddUsbAction(g, UsbButton(L.T("usb.ui.btn.create"), true), delegate { AskUsbCreate(c); });
            }
            else if (st == UsbStickState.Ours || st == UsbStickState.OursProgramIncomplete)
            {
                text.Children.Add(UsbLine(info.Text, st == UsbStickState.Ours ? "Muted" : "Warn", 12.5, false));
                string line = UsbInfoLine(info);
                if (line.Length > 0) text.Children.Add(UsbLine(line, "Muted", 12, true));
                Button u = UsbButton(L.T("usb.ui.btn.update"), !selected);
                u.Content = L.T(selected ? "usb.ui.btn.close" : "usb.ui.btn.update");
                int number = d.Number;
                AddUsbAction(g, u, delegate { usbSelDisk = usbSelDisk == number ? -1 : number; RenderUsb(); });
                if (selected)
                {
                    outer.Children.Add(UsbOption(L.T("usb.ui.upd.program"), L.T("usb.ui.upd.program.hint"), true, delegate { StartUsbFromCard(c, UsbJobMode.UpdateProgram); }));
                    outer.Children.Add(UsbOption(L.T("usb.ui.upd.system"), L.T("usb.ui.upd.system.hint"), false, delegate { AskUsbSystem(c, false); }));
                }
            }
            else if (st == UsbStickState.OursIncomplete || st == UsbStickState.OursUpdateInterrupted || st == UsbStickState.OursUnchecked)
            {
                text.Children.Add(UsbLine(info.Text, "Warn", 12.5, false));
                string line = UsbInfoLine(info);
                if (line.Length > 0) text.Children.Add(UsbLine(line, "Muted", 12, true));
                AddUsbAction(g, UsbButton(L.T("usb.ui.btn.finish"), true), delegate { AskUsbSystem(c, true); });
            }
            else
            {
                // the first sector could not be read: nothing is offered
                text.Children.Add(UsbLine(info.Text, "Warn", 12.5, false));
            }
            return b;
        }

        static void AddUsbAction(Grid g, Button b, Action click)
        {
            b.VerticalAlignment = VerticalAlignment.Center; b.Margin = new Thickness(14, 0, 0, 0);
            b.Click += delegate { click(); };
            Grid.SetColumn(b, 1);
            g.Children.Add(b);
        }

        /// <summary>One of the two ways to update, under the text of our drive: what it does and its button.</summary>
        FrameworkElement UsbOption(string name, string hint, bool primary, Action click)
        {
            Border sep = new Border();
            sep.BorderBrush = Res("Line"); sep.BorderThickness = new Thickness(0, 1, 0, 0); sep.Margin = new Thickness(0, 9, 0, 0); sep.Padding = new Thickness(0, 9, 0, 0);
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel s = new StackPanel();
            s.Children.Add(Tb(name, Res("Text"), 13, true, false));
            TextBlock h = Tb(hint, Res("Muted"), 12, false, false);
            h.TextWrapping = TextWrapping.Wrap; h.Margin = new Thickness(0, 3, 0, 0);
            s.Children.Add(h);
            g.Children.Add(s);
            Button b = UsbButton(L.T("usb.ui.btn.update"), primary);
            b.MinWidth = 120;
            AddUsbAction(g, b, click);
            sep.Child = g;
            return sep;
        }

        static string UsbDate(string iso)
        {
            DateTime t;
            if (!string.IsNullOrEmpty(iso) && DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                return t.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return null;
        }

        /// <summary>"System base-3 · program 2.5.0 · created 2026-10-14", with what is known.</summary>
        static string UsbInfoLine(UsbStickInfo i)
        {
            List<string> p = new List<string>();
            if (!string.IsNullOrEmpty(i.Base)) p.Add(L.F("usb.ui.info.base", i.Base));
            if (!string.IsNullOrEmpty(i.App)) p.Add(L.F("usb.ui.info.app", i.App));
            string date = UsbDate(i.Created);
            if (date != null) p.Add(L.F("usb.ui.info.created", date));
            return string.Join("  ·  ", p.ToArray());
        }

        // ------------------------------------------------------------ the offline image and temp folder

        void PickUsbOffline()
        {
            string f = UsbFolderDialog.Pick(Window, L.T("usb.ui.offline.pick"));
            if (f == null) return;
            usbOfflinePath = f;
            ApplyUsbTexts();
            LoadUsb();          // the folder may be on one of the disks: the rules apply to it as well
        }

        // ------------------------------------------------------------ confirmations

        void ShowUsbDlg(string title, string body, IList<string> vols, string volHead, string extra, string check1, string check2, string okText, bool danger, bool stop, string cancelText, Action ok)
        {
            txtUsbDlgTitle.Text = title; txtUsbDlgBody.Text = body;
            usbDlgVols.Children.Clear();
            bool hasVols = vols != null && vols.Count > 0;
            if (hasVols)
            {
                TextBlock h = Tb(volHead, Res("Muted"), 12, false, false); h.Margin = new Thickness(0, 0, 0, 4);
                usbDlgVols.Children.Add(h);
                foreach (string v in vols)
                {
                    TextBlock t = Tb(v, Res("Text"), 12, false, false);
                    t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(0, 2, 0, 0);
                    usbDlgVols.Children.Add(t);
                }
            }
            usbDlgVolBox.Visibility = Vis(hasVols);
            txtUsbDlgExtra.Text = extra ?? ""; txtUsbDlgExtra.Visibility = Vis(!string.IsNullOrEmpty(extra));
            chkUsb1.Content = check1 ?? ""; chkUsb1.Visibility = Vis(check1 != null); chkUsb1.IsChecked = false;
            chkUsb2.Content = check2 ?? ""; chkUsb2.Visibility = Vis(check2 != null); chkUsb2.IsChecked = false;
            btnUsbDlgOk.Content = okText;
            btnUsbDlgOk.Background = Res(danger ? "Danger" : "Accent");
            btnUsbDlgCancel.Content = cancelText ?? L.T("btn.cancel");
            usbDlgAction = ok; usbDlgIsStop = stop;
            RefreshUsbDlgOk();
            usbOverlay.Visibility = Visibility.Visible;
        }

        void RefreshUsbDlgOk()
        {
            btnUsbDlgOk.IsEnabled = (chkUsb1.Visibility != Visibility.Visible || chkUsb1.IsChecked == true) &&
                                    (chkUsb2.Visibility != Visibility.Visible || chkUsb2.IsChecked == true);
        }

        void CloseUsbDlg()
        {
            usbOverlay.Visibility = Visibility.Collapsed;
            usbDlgAction = null; usbDlgIsStop = false;
        }

        /// <summary>Before a create: the disk, the volumes that will be erased, the large-disk warning with a second tick.</summary>
        void AskUsbCreate(UsbCard c)
        {
            DiskInfo d = c.Disk;
            UsbPlan.Eligibility e = c.El;
            ShowUsbDlg(L.F("usb.ui.dlg.create.title", d.Number), L.F("usb.ui.dlg.create.body", d.Title, d.Subtitle),
                       e.DataVolumes, L.T("usb.ui.dlg.create.vols"), e.NeedsExtraConfirmation ? e.ConfirmText : null,
                       L.T("usb.ui.dlg.create.check"), e.NeedsExtraConfirmation ? L.T("usb.ui.dlg.create.check2") : null,
                       L.T("usb.ui.dlg.create.ok"), true, false, null, delegate { StartUsbFromCard(c, UsbJobMode.Create); });
        }

        /// <summary>Before an update of the system (or the finishing of an unfinished drive): nothing is erased, the files on the data partition stay.</summary>
        void AskUsbSystem(UsbCard c, bool finish)
        {
            DiskInfo d = c.Disk;
            string body = L.F("usb.ui.dlg.system.body", d.Title, d.Subtitle);
            if (finish) body = L.F("usb.ui.dlg.finish.body", d.Title, d.Subtitle);
            ShowUsbDlg(L.F(finish ? "usb.ui.dlg.finish.title" : "usb.ui.dlg.system.title", d.Number), body, null, null, null, null, null,
                       L.T(finish ? "usb.ui.btn.finish" : "usb.ui.dlg.system.ok"), false, false, null, delegate { StartUsbFromCard(c, UsbJobMode.UpdateSystem); });
        }

        void AskUsbStop()
        {
            if (!usbRunning || usbStopping) return;
            bool late = usbCurrentStep >= (int)UsbJobStep.Prepare && usbCurrentStep < (int)UsbJobStep.Cleanup;
            ShowUsbDlg(L.T("usb.ui.dlg.stop.title"), L.T(late ? "usb.ui.dlg.stop.late" : "usb.ui.dlg.stop.early"), null, null, null, null, null,
                       L.T("usb.ui.dlg.stop.ok"), true, true, L.T("usb.ui.dlg.stop.keep"), delegate { StopUsb(); });
        }

        void StopUsb()
        {
            if (!usbRunning || usbCts == null || usbCts.IsCancellationRequested) return;
            usbStopping = true;
            usbCts.Cancel();
            usbBtnStop.IsEnabled = false;
            ApplyUsbRunTexts();
        }

        // ------------------------------------------------------------ starting a job

        void StartUsbFromCard(UsbCard c, UsbJobMode m)
        {
            UsbJobSpec s = new UsbJobSpec();
            s.Mode = m; s.Disk = c.Disk; s.Identity = DiskIdentity.Of(c.Disk);
            if (m != UsbJobMode.UpdateProgram && !string.IsNullOrEmpty(usbOfflinePath)) s.OfflinePaths = new string[] { usbOfflinePath };
            s.TempBase = usbTempBase;
            StartUsbJob(s);
        }

        void StartUsbJob(UsbJobSpec spec)
        {
            // F3, F10 (T-U19): never alongside another job, a backup waiting for its size estimate, an update, or in a screenshot.
            if (updating || running || startWait || usbRunning || shrinking || Program.Demo) return;
            // The Partitions page may still be reading the disks: not alongside a job (as for the other jobs).
            if (PartsReading) { ShowUsbNote(L.T("val.partsbusy")); return; }
            usbSpec = spec; usbResult = null; usbStopping = false; usbClosePending = false;
            usbRunning = true;
            ShowUsbRunScreen();
            SetNavEnabled(false);
            btnUpdate.IsEnabled = false;
            soundTimer.Stop();
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Normal, 0);

            UsbJob job = new UsbJob(spec);
            job.Log = delegate(string s) { DiagLog.Info("usb: " + s); };
            job.StepStarted = delegate(UsbJobStep s) { Window.Dispatcher.BeginInvoke(new Action(delegate { UsbStepStartedUi(s); })); };
            job.StepEnded = delegate(UsbJobStep s, UsbStepEnd how) { Window.Dispatcher.BeginInvoke(new Action(delegate { UsbStepEndedUi(s, how); })); };
            job.Progress = delegate(UsbJobProgress p)
            {
                // the job reports about ten times a second; only the newest report is drawn
                usbQueuedProgress = p;
                if (Interlocked.Exchange(ref usbProgressQueued, 1) == 0)
                    Window.Dispatcher.BeginInvoke(new Action(delegate { usbProgressQueued = 0; UsbProgressUi(usbQueuedProgress); }));
            };
            usbCts = new CancellationTokenSource();
            CancellationToken token = usbCts.Token;
            Task<UsbJobResult> t = Task.Factory.StartNew<UsbJobResult>(delegate { return job.Run(token); }, TaskCreationOptions.LongRunning);
            usbTask = t;
            t.ContinueWith(delegate(Task<UsbJobResult> done)
            {
                UsbJobResult r;
                if (done.Status == TaskStatus.RanToCompletion && done.Result != null) r = done.Result;
                else
                {
                    r = new UsbJobResult();
                    r.Outcome = UsbJobOutcome.Failed; r.Code = "error";
                    r.Error = done.Exception != null ? done.Exception.GetBaseException().Message : "";
                    r.Left = UsbStickState.Unknown; r.LeftText = UsbStick.StateText(UsbStickState.Unknown);
                }
                Window.Dispatcher.BeginInvoke(new Action(delegate { UsbFinishedUi(r); }));
            });
        }

        bool UsbClosing(CancelEventArgs e)
        {
            if (!usbRunning) return false;
            e.Cancel = true;
            if (usbCts != null && !usbCts.IsCancellationRequested)
            {
                usbClosePending = true;
                StopUsb();
            }
            return true;
        }

        void UsbSessionEnding()
        {
            if (!usbRunning || usbCts == null) return;
            usbCts.Cancel();
            try { if (usbTask != null) usbTask.Wait(4000); } catch (Exception) { }
        }

        // ------------------------------------------------------------ the run screen

        static Brush UsbBrush(byte r, byte g, byte b) { return FrozenBrush(r, g, b); }

        Border UsbCardBox(Thickness pad)
        {
            Border b = new Border();
            b.Background = Res("Card"); b.BorderBrush = Res("Line"); b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(12); b.Padding = pad;
            return b;
        }

        Shp.Path UsbPath(string data, Brush stroke, double thickness)
        {
            Shp.Path p = new Shp.Path();
            p.Data = Geometry.Parse(data); p.Stroke = stroke; p.StrokeThickness = thickness;
            p.StrokeStartLineCap = PenLineCap.Round; p.StrokeEndLineCap = PenLineCap.Round; p.StrokeLineJoin = PenLineJoin.Round;
            return p;
        }

        /// <summary>The run and result screen: built once; ShowUsbRunScreen resets it for a job.</summary>
        void BuildUsbRun()
        {
            usbRunBody.Children.Clear();
            usbRunTitle = Tb("", Res("Text"), 24, true, false); usbRunTitle.TextWrapping = TextWrapping.Wrap;
            usbRunStatus = Tb("", Res("Muted"), 13.5, false, false); usbRunStatus.TextWrapping = TextWrapping.Wrap; usbRunStatus.Margin = new Thickness(0, 6, 0, 16);
            usbRunBody.Children.Add(usbRunTitle);
            usbRunBody.Children.Add(usbRunStatus);

            // the scheme: source -> computer -> drive
            usbScheme = new Grid();
            usbScheme.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbScheme.ColumnDefinitions.Add(new ColumnDefinition());
            usbScheme.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbScheme.ColumnDefinitions.Add(new ColumnDefinition());
            usbScheme.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbScheme.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            usbScheme.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] icons = { UsbIcoCloud, UsbIcoPc, UsbIcoStick };
            for (int i = 0; i < 3; i++)
            {
                Grid n = new Grid(); n.Width = 76; n.Height = 76;
                Border halo = new Border();
                halo.BorderBrush = Res("Accent"); halo.BorderThickness = new Thickness(2); halo.CornerRadius = new CornerRadius(21); halo.Opacity = 0;
                Border box = new Border();
                box.Width = 64; box.Height = 64; box.CornerRadius = new CornerRadius(17); box.BorderThickness = new Thickness(1.5);
                box.Background = Res("Input"); box.BorderBrush = Res("Line");
                Shp.Path ico = UsbPath(icons[i], Res("Muted"), 1.7);
                ico.Stretch = Stretch.Uniform; ico.Width = 30; ico.Height = 30;
                box.Child = ico;
                n.Children.Add(halo); n.Children.Add(box);
                usbNodeBox[i] = box; usbNodeHalo[i] = halo; usbNodeIcon[i] = ico;
                Grid.SetColumn(n, i * 2);
                usbScheme.Children.Add(n);
                TextBlock cap = Tb("", Res("Muted"), 12, false, false);
                cap.HorizontalAlignment = HorizontalAlignment.Center; cap.TextAlignment = TextAlignment.Center; cap.TextWrapping = TextWrapping.Wrap;
                cap.MaxWidth = 130; cap.Margin = new Thickness(0, 6, 0, 0);
                usbNodeCaption[i] = cap;
                Grid.SetColumn(cap, i * 2); Grid.SetRow(cap, 1);
                usbScheme.Children.Add(cap);
            }
            for (int i = 0; i < 2; i++)
            {
                UsbLink l = new UsbLink(UsbBrush(0x5A, 0x58, 0x52), Res("Accent"), Res("Good"));
                l.Height = 76;
                usbLinks[i] = l;
                Grid.SetColumn(l, i * 2 + 1);
                usbScheme.Children.Add(l);
            }
            usbSchemeCard = UsbCardBox(new Thickness(22, 18, 22, 14));
            usbSchemeCard.Child = usbScheme;
            usbRunBody.Children.Add(usbSchemeCard);

            // the nine steps
            StackPanel steps = new StackPanel();
            for (int i = 1; i <= 9; i++)
            {
                UsbStepRow r = new UsbStepRow(this);
                usbRows[i] = r;
                steps.Children.Add(r.Root);
            }
            usbStepsCard = UsbCardBox(new Thickness(18, 12, 18, 12));
            usbStepsCard.Margin = new Thickness(0, 12, 0, 0);
            usbStepsCard.Child = steps;
            usbRunBody.Children.Add(usbStepsCard);

            // progress
            StackPanel pb = new StackPanel(); pb.Margin = new Thickness(0, 18, 0, 0);
            Grid bar = new Grid();
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbOverall = new ProgressBar(); usbOverall.Minimum = 0; usbOverall.Maximum = 1000; usbOverall.Foreground = Res("Accent"); usbOverall.VerticalAlignment = VerticalAlignment.Center;
            usbPct = Tb("0%", Res("Text"), 13, false, true); usbPct.Margin = new Thickness(14, 0, 0, 0); usbPct.MinWidth = 52; usbPct.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(usbPct, 1);
            bar.Children.Add(usbOverall); bar.Children.Add(usbPct);
            Grid line = new Grid(); line.Margin = new Thickness(0, 10, 0, 0);
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbStepLine = Tb("", Res("Muted"), 12.5, false, false); usbStepLine.TextTrimming = TextTrimming.CharacterEllipsis;
            usbSpeedLine = Tb("", Res("Muted"), 12.5, false, true); usbSpeedLine.Margin = new Thickness(14, 0, 0, 0);
            Grid.SetColumn(usbSpeedLine, 1);
            line.Children.Add(usbStepLine); line.Children.Add(usbSpeedLine);
            usbStepBar = new ProgressBar(); usbStepBar.Minimum = 0; usbStepBar.Maximum = 1000; usbStepBar.Foreground = Res("Muted"); usbStepBar.Height = 4; usbStepBar.Margin = new Thickness(0, 8, 0, 0);
            usbOverall.Height = 8;
            pb.Children.Add(bar); pb.Children.Add(line); pb.Children.Add(usbStepBar);
            usbProgressBox = pb;
            usbRunBody.Children.Add(pb);

            // the result
            usbResultCard = UsbCardBox(new Thickness(18, 14, 18, 16));
            usbResultCard.Margin = new Thickness(0, 18, 0, 0); usbResultCard.Visibility = Visibility.Collapsed;
            usbRunBody.Children.Add(usbResultCard);

            // buttons
            StackPanel btns = new StackPanel(); btns.Orientation = Orientation.Horizontal; btns.Margin = new Thickness(0, 20, 0, 0);
            usbBtnStop = UsbButton(L.T("btn.stop"), false);
            usbBtnBack = UsbButton("", true);
            usbBtnFolder = UsbButton("", true);
            usbBtnFolder.Margin = new Thickness(0, 0, 10, 0);
            usbBtnStop.Click += delegate { AskUsbStop(); };
            usbBtnBack.Click += delegate { UsbBack(); };
            usbBtnFolder.Click += delegate { UsbRetryOtherFolder(); };
            btns.Children.Add(usbBtnFolder); btns.Children.Add(usbBtnBack); btns.Children.Add(usbBtnStop);
            usbRunBody.Children.Add(btns);
        }

        bool UsbOffline { get { return usbSpec != null && usbSpec.OfflinePaths != null && usbSpec.OfflinePaths.Length > 0 && !string.IsNullOrEmpty(usbSpec.OfflinePaths[0]); } }
        bool UsbProgramOnly { get { return usbSpec != null && usbSpec.Mode == UsbJobMode.UpdateProgram; } }

        /// <summary>Switches the page from the choice to the run screen and puts every step back to "waiting".</summary>
        void ShowUsbRunScreen()
        {
            usbShowRun = true;
            usbChoose.Visibility = Visibility.Collapsed; usbRun.Visibility = Visibility.Visible;
            for (int i = 1; i <= 9; i++) { usbSteps[i] = UsbStepState.Waiting; usbRows[i].Set(UsbStepState.Waiting, ""); }
            usbCurrentStep = 0; usbLastProgress = null; usbResult = null;
            usbOverall.Value = 0; usbStepBar.Value = 0; usbPct.Text = "0%"; usbStepLine.Text = ""; usbSpeedLine.Text = "";
            usbProgressBox.Visibility = Visibility.Visible; usbResultCard.Visibility = Visibility.Collapsed;
            usbSchemeCard.Visibility = Visibility.Visible; usbStepsCard.Visibility = Visibility.Visible;
            usbBtnStop.Visibility = Visibility.Visible; usbBtnStop.IsEnabled = true; usbBtnBack.Visibility = Visibility.Collapsed; usbBtnFolder.Visibility = Visibility.Collapsed;
            usbOverall.Foreground = Res("Accent");
            // an update of the program alone has no source: only the computer and the drive
            bool noSource = UsbProgramOnly;
            usbScheme.ColumnDefinitions[0].Width = noSource ? new GridLength(0) : GridLength.Auto;
            usbScheme.ColumnDefinitions[1].Width = noSource ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            usbNodeBox[0].Visibility = noSource ? Visibility.Collapsed : Visibility.Visible;
            usbNodeHalo[0].Visibility = usbNodeBox[0].Visibility; usbNodeCaption[0].Visibility = usbNodeBox[0].Visibility; usbLinks[0].Visibility = usbNodeBox[0].Visibility;
            usbNodeIcon[0].Data = Geometry.Parse(UsbOffline ? UsbIcoFolder : UsbIcoCloud);
            ApplyUsbRunTexts();
            ApplyUsbScheme();
        }

        void UsbBack()
        {
            usbShowRun = false; usbResult = null;
            usbRun.Visibility = Visibility.Collapsed; usbChoose.Visibility = Visibility.Visible;
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.None, 0);
            ApplyUsbScheme();
            LoadUsb();
        }

        /// <summary>"The download needs more room": a folder on another disk, and the same job again with it.</summary>
        void UsbRetryOtherFolder()
        {
            if (usbSpec == null || usbRunning) return;
            string f = UsbFolderDialog.Pick(Window, L.T("usb.ui.folder.space"));
            if (f == null) return;
            usbTempBase = f;
            usbSpec.TempBase = f;
            UsbStartup.SaveTempBase(f);         // the next start removes what a crash may leave there
            StartUsbJob(usbSpec);
        }

        // ------------------------------------------------------------ events of the job, on the UI thread

        void UsbStepStartedUi(UsbJobStep step)
        {
            int n = (int)step;
            if (n < 1 || n > 9) return;
            usbCurrentStep = n;
            usbSteps[n] = UsbStepState.Active;
            usbRows[n].Set(UsbStepState.Active, "");
            usbStepBar.Value = 0;
            usbLastProgress = null;
            usbStepLine.Text = "";
            usbSpeedLine.Text = "";
            ApplyUsbRunTexts();
            ApplyUsbScheme();
        }

        void UsbStepEndedUi(UsbJobStep step, UsbStepEnd how)
        {
            int n = (int)step;
            if (n < 1 || n > 9) return;
            UsbStepState st = how == UsbStepEnd.Done ? UsbStepState.Done : how == UsbStepEnd.Skipped ? UsbStepState.Skipped : UsbStepState.Failed;
            usbSteps[n] = st;
            usbRows[n].Set(st, how == UsbStepEnd.Skipped ? L.T("usb.ui.skipped") : "");
            if (usbCurrentStep == n && st != UsbStepState.Done) usbCurrentStep = 0;
            ApplyUsbScheme();
        }

        void UsbProgressUi(UsbJobProgress p)
        {
            if (p == null) return;
            bool waitChanged = p.WaitingForNetwork != (usbLastProgress != null && usbLastProgress.WaitingForNetwork);
            usbLastProgress = p;
            if (waitChanged) ApplyUsbRunTexts();
            double overall = Math.Max(0, Math.Min(1, p.Overall));
            usbOverall.Value = overall * 1000;
            usbPct.Text = (overall * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
            double frac = p.Total > 0 ? Math.Max(0, Math.Min(1, (double)p.Done / p.Total)) : 0;
            usbStepBar.Value = frac * 1000;
            int n = (int)p.Step;
            if (n >= 1 && n <= 9 && usbSteps[n] == UsbStepState.Active) usbRows[n].Info.Text = p.Total > 0 ? (frac * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "";
            ApplyUsbProgressText();
            if (usbRunning) SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Normal, overall);
        }

        void ApplyUsbProgressText()
        {
            UsbJobProgress p = usbLastProgress;
            if (p == null) return;
            double frac = p.Total > 0 ? Math.Max(0, Math.Min(1, (double)p.Done / p.Total)) : 0;
            usbStepLine.Text = p.WaitingForNetwork ? L.T("usb.ui.netwait.short") : p.Total > 0 ? L.F("usb.ui.stepof", (frac * 100).ToString("0", CultureInfo.InvariantCulture)) : "";
            string s = "";
            if (p.BytesPerSecond > 0) s = L.F("usb.ui.speed", Fmt.Size((long)p.BytesPerSecond));
            if (p.BytesPerSecond > 0 && p.SecondsLeft >= 0 && p.Total > 0)
                s += "  ·  " + L.F("usb.ui.left", Fmt.Time(TimeSpan.FromSeconds(Math.Min(p.SecondsLeft, 99 * 3600))));
            usbSpeedLine.Text = s;
        }

        void UsbFinishedUi(UsbJobResult r)
        {
            usbRunning = false;
            usbResult = r;
            usbBtnStop.Visibility = Visibility.Collapsed;
            usbProgressBox.Visibility = Visibility.Collapsed;
            usbCurrentStep = 0;
            if (r.Outcome == UsbJobOutcome.Success) { usbOverall.Value = 1000; usbPct.Text = "100%"; }
            ApplyUsbRunTexts();
            ApplyUsbScheme();
            if (!Program.Demo)
            {
                SetNavEnabled(true);
                btnUpdate.IsEnabled = true;
                SetTaskbar(r.Outcome == UsbJobOutcome.Failed ? System.Windows.Shell.TaskbarItemProgressState.Error : System.Windows.Shell.TaskbarItemProgressState.None, 1);
                if (r.Outcome == UsbJobOutcome.Success && chkSound.IsChecked == true)
                {
                    Sounds.PlayDone();
                    if (!Window.IsActive) soundTimer.Start();
                }
                if (usbClosePending) { usbClosePending = false; Window.Close(); }
            }
        }

        // ------------------------------------------------------------ texts of the run screen

        string UsbRunName()
        {
            UsbJobMode m = usbSpec != null ? usbSpec.Mode : UsbJobMode.Create;
            return L.T(m == UsbJobMode.Create ? "usb.ui.run.create" : m == UsbJobMode.UpdateSystem ? "usb.ui.run.system" : "usb.ui.run.program");
        }

        void ApplyUsbRunTexts()
        {
            if (usbRunTitle == null) return;
            for (int i = 1; i <= 9; i++) usbRows[i].Name.Text = L.T("usb.job.step." + i);
            usbNodeCaption[0].Text = L.T(UsbOffline ? "usb.ui.node.folder" : "usb.ui.node.web");
            usbNodeCaption[1].Text = L.T("usb.ui.node.pc");
            usbNodeCaption[2].Text = L.F("usb.ui.node.stick", usbSpec != null ? usbSpec.Disk.Number : 0);
            for (int i = 1; i <= 9; i++) if (usbSteps[i] == UsbStepState.Skipped) usbRows[i].Info.Text = L.T("usb.ui.skipped");
            usbBtnStop.Content = L.T("btn.stop");
            usbBtnFolder.Content = L.T("usb.ui.btn.otherfolder");
            if (usbResult != null) { ApplyUsbResultTexts(); return; }
            usbRunTitle.Text = UsbRunName();
            usbRunTitle.Foreground = Res("Text");
            usbRunStatus.Foreground = Res("Muted");
            if (usbStopping) usbRunStatus.Text = L.T("usb.ui.stopping");
            else if (usbLastProgress != null && usbLastProgress.WaitingForNetwork) { usbRunStatus.Text = L.T("usb.ui.netwait"); usbRunStatus.Foreground = Res("Warn"); }
            else if (usbCurrentStep >= 1) usbRunStatus.Text = L.F("usb.ui.status", usbCurrentStep, L.T("usb.job.step." + usbCurrentStep));
            else usbRunStatus.Text = L.T("run.preparing");
            ApplyUsbProgressText();
        }

        TextBlock UsbPara(string text, string brush, double size, bool bold)
        {
            TextBlock t = Tb(text, Res(brush), size, bold, false);
            t.TextWrapping = TextWrapping.Wrap; t.LineHeight = size + 8; t.Margin = new Thickness(0, 0, 0, 8);
            return t;
        }

        void ApplyUsbResultTexts()
        {
            UsbJobResult r = usbResult;
            bool ok = r.Outcome == UsbJobOutcome.Success, cancelled = r.Outcome == UsbJobOutcome.Cancelled;
            UsbJobMode mode = usbSpec != null ? usbSpec.Mode : UsbJobMode.Create;
            string tone = ok ? "Good" : cancelled ? "Warn" : "Danger";
            usbRunTitle.Text = L.T(ok ? "usb.ui.done.title" : cancelled ? "usb.ui.cancelled.title" : "usb.ui.failed.title");
            usbRunTitle.Foreground = Res(ok ? "Text" : tone);
            usbRunStatus.Foreground = Res("Muted");
            int at = (int)r.FailedStep;
            if (ok) usbRunStatus.Text = L.F(mode == UsbJobMode.Create ? "usb.ui.done.create" : "usb.ui.done.update", Fmt.Time(r.Elapsed));
            else usbRunStatus.Text = UsbRunName() + (at >= 1 && at <= 9 ? "  ·  " + L.F("usb.ui.status", at, L.T("usb.job.step." + at)) : "");
            // a success shows the scheme (all green) and the hint; a failure shows which steps ran, not the scheme: both fit the window
            usbSchemeCard.Visibility = Vis(ok); usbStepsCard.Visibility = Vis(!ok);
            usbResultCard.BorderBrush = Res(tone);
            StackPanel s = new StackPanel();
            if (ok)
            {
                if (mode != UsbJobMode.UpdateProgram)
                {
                    s.Children.Add(UsbPara(L.T("usb.ui.done.boot.title"), "Text", 13.5, true));
                    s.Children.Add(UsbPara(L.T("usb.ui.done.boot"), "Muted", 12.5, false));
                    s.Children.Add(UsbPara(L.T("usb.ui.done.secure"), "Muted", 12.5, false));
                }
                TextBlock tmp = UsbPara(L.T(UsbOffline ? "usb.ui.done.offline" : "usb.ui.done.temp"), "Muted", 12, false);
                tmp.Margin = new Thickness(0);
                s.Children.Add(tmp);
            }
            else
            {
                if (!cancelled && !string.IsNullOrEmpty(r.Error)) s.Children.Add(UsbPara(r.Error, "Text", 13, false));
                s.Children.Add(UsbPara(L.T("usb.ui.left.title"), "Muted", 12, false));
                s.Children.Add(UsbPara(UsbStick.StateText(r.Left), "Text", 12.5, false));
                bool again = r.Left == UsbStickState.Unchanged || r.Left == UsbStickState.Ours || r.Left == UsbStickState.OursProgramIncomplete;
                string tail = r.Code == "space" ? L.T("usb.ui.space.hint") : again ? L.T("usb.ui.again") : null;
                if (tail != null) s.Children.Add(UsbPara(tail, "Muted", 12.5, false));
                TextBlock tmp = UsbPara(L.T(UsbOffline ? "usb.ui.done.offline" : r.KeptDownload ? "usb.ui.done.kept" : "usb.ui.done.temp"), "Muted", 12, false);
                tmp.Margin = new Thickness(0);
                s.Children.Add(tmp);
            }
            usbResultCard.Child = s;
            usbResultCard.Visibility = Visibility.Visible;
            usbBtnBack.Content = L.T(ok ? "usb.ui.btn.done" : "usb.ui.btn.list");
            usbBtnBack.Visibility = Visibility.Visible;
            usbBtnFolder.Visibility = Vis(!ok && r.Code == "space");
        }

        // ------------------------------------------------------------ the animated scheme

        /// <summary>The scheme is drawn alive only while a job runs (or in the demo run screenshot) and only while it can be seen.</summary>
        bool UsbAnimOn
        {
            get
            {
                bool live = usbRunning || Program.DemoUsb == "run";
                return live && usbRun != null && usbRun.IsVisible && Window.WindowState != WindowState.Minimized && SystemParameters.ClientAreaAnimation;
            }
        }

        /// <summary>Which nodes and links are lit for the running step, which are finished; then starts or stops the animations to match.</summary>
        void ApplyUsbScheme()
        {
            if (usbRows[1] == null) return;
            bool anim = UsbAnimOn;
            bool offline = UsbOffline, programOnly = UsbProgramOnly;
            int active = 0;
            for (int i = 1; i <= 9; i++) if (usbSteps[i] == UsbStepState.Active) active = i;
            int[] node = new int[3];
            int[] link = new int[2];
            bool reverse = false;
            bool success = usbResult != null && usbResult.Outcome == UsbJobOutcome.Success;
            switch (active)
            {
                case 1: node[2] = 1; break;
                case 2: node[0] = 1; node[1] = 1; link[0] = UsbLink.Flow; break;
                case 3:
                    if (offline) { node[0] = 1; node[1] = 1; link[0] = UsbLink.Flow; }
                    else node[1] = 1;
                    break;
                case 4: case 5: case 6: node[1] = 1; node[2] = 1; link[1] = UsbLink.Flow; break;
                case 7: node[1] = 1; node[2] = 1; link[1] = UsbLink.Flow; reverse = true; break;
                case 8: node[1] = 1; break;
            }
            // what is finished stays green
            bool in1 = usbSteps[offline ? 3 : 2] == UsbStepState.Done, out1 = usbSteps[programOnly ? 6 : 7] == UsbStepState.Done;
            if (success) { in1 = !programOnly; out1 = true; }
            if (link[0] == 0 && in1) link[0] = UsbLink.Done;
            if (link[1] == 0 && out1) link[1] = UsbLink.Done;
            if (node[0] == 0 && in1) node[0] = 2;
            if (node[1] == 0 && (in1 || out1)) node[1] = 2;
            if (node[2] == 0 && out1) node[2] = 2;
            for (int i = 0; i < 3; i++) SetUsbNode(i, node[i], anim && node[i] == 1);
            for (int i = 0; i < 2; i++) usbLinks[i].Set(link[i], reverse && i == 1, anim);
            for (int i = 1; i <= 9; i++) usbRows[i].Spin(anim && usbSteps[i] == UsbStepState.Active);
        }

        void SetUsbNode(int i, int state, bool pulse)
        {
            if (usbNodeState[i] == state && usbNodeAnim[i] == pulse) return;
            usbNodeState[i] = state; usbNodeAnim[i] = pulse;
            Border box = usbNodeBox[i], halo = usbNodeHalo[i];
            halo.BeginAnimation(UIElement.OpacityProperty, null);
            Brush tone = Res(state == 2 ? "Good" : state == 1 ? "Accent" : "Muted");
            box.BorderBrush = Res(state == 2 ? "Good" : state == 1 ? "Accent" : "Line");
            box.Background = Res(state == 1 ? "AccentSoft" : "Input");
            usbNodeIcon[i].Stroke = tone;
            if (state != 1) { halo.Opacity = 0; return; }
            if (!pulse) { halo.Opacity = 0.35; return; }
            DoubleAnimation a = new DoubleAnimation(0.08, 0.75, TimeSpan.FromSeconds(0.85));
            a.AutoReverse = true; a.RepeatBehavior = RepeatBehavior.Forever;
            SineEase ease = new SineEase(); ease.EasingMode = EasingMode.EaseInOut;
            a.EasingFunction = ease;
            Timeline.SetDesiredFrameRate(a, 30);
            halo.BeginAnimation(UIElement.OpacityProperty, a);
        }

        /// <summary>One line of the step list: the state icon (a ring, a spinner, a check, a dash or a cross), the name and a note on the right.</summary>
        sealed class UsbStepRow
        {
            public readonly Grid Root = new Grid();
            public readonly TextBlock Name, Info;
            readonly Shp.Ellipse ring;
            readonly Shp.Path spin, check, skip, fail;
            readonly RotateTransform rot = new RotateTransform();
            readonly MainUi ui;
            UsbStepState state;
            bool spinning;

            public UsbStepRow(MainUi ui)
            {
                this.ui = ui;
                Root.Height = 26;
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                Root.ColumnDefinitions.Add(new ColumnDefinition());
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid icon = new Grid(); icon.Width = 16; icon.Height = 16; icon.HorizontalAlignment = HorizontalAlignment.Left; icon.VerticalAlignment = VerticalAlignment.Center;
                ring = new Shp.Ellipse(); ring.Width = 11; ring.Height = 11; ring.Stroke = UsbBrush(0x5A, 0x58, 0x52); ring.StrokeThickness = 1.5;
                spin = ui.UsbPath("M8,1.5 A6.5,6.5 0 1 1 1.5,8", ui.Res("Accent"), 2);
                spin.Width = 16; spin.Height = 16; spin.RenderTransformOrigin = new Point(0.5, 0.5); spin.RenderTransform = rot;
                check = ui.UsbPath("M3.5,8.5 L6.8,11.8 L12.8,4.8", ui.Res("Good"), 2);
                skip = ui.UsbPath("M4.5,8 H11.5", ui.Res("Muted"), 1.8);
                fail = ui.UsbPath("M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5", ui.Res("Danger"), 2);
                icon.Children.Add(ring); icon.Children.Add(spin); icon.Children.Add(check); icon.Children.Add(skip); icon.Children.Add(fail);
                Name = ui.Tb("", ui.Res("Muted"), 13.5, false, false); Name.VerticalAlignment = VerticalAlignment.Center; Name.TextTrimming = TextTrimming.CharacterEllipsis;
                Info = ui.Tb("", ui.Res("Muted"), 12, false, true); Info.VerticalAlignment = VerticalAlignment.Center; Info.Margin = new Thickness(12, 0, 0, 0);
                Grid.SetColumn(Name, 1); Grid.SetColumn(Info, 2);
                Root.Children.Add(icon); Root.Children.Add(Name); Root.Children.Add(Info);
                Set(UsbStepState.Waiting, "");
            }

            public void Set(UsbStepState s, string info)
            {
                state = s;
                ring.Visibility = ui.VisIf(s == UsbStepState.Waiting);
                spin.Visibility = ui.VisIf(s == UsbStepState.Active);
                check.Visibility = ui.VisIf(s == UsbStepState.Done);
                skip.Visibility = ui.VisIf(s == UsbStepState.Skipped);
                fail.Visibility = ui.VisIf(s == UsbStepState.Failed);
                Name.Foreground = ui.Res(s == UsbStepState.Active || s == UsbStepState.Done ? "Text" : s == UsbStepState.Failed ? "Danger" : "Muted");
                Name.FontWeight = s == UsbStepState.Active ? FontWeights.SemiBold : FontWeights.Normal;
                Name.Opacity = s == UsbStepState.Waiting || s == UsbStepState.Skipped ? 0.65 : 1;
                Info.Text = info ?? "";
            }

            /// <summary>Turns the spinner (30 frames a second) or stops it; a stopped spinner has no animation at all.</summary>
            public void Spin(bool on)
            {
                if (on == spinning) return;
                spinning = on;
                if (!on) { rot.BeginAnimation(RotateTransform.AngleProperty, null); return; }
                DoubleAnimation a = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.95));
                a.RepeatBehavior = RepeatBehavior.Forever;
                Timeline.SetDesiredFrameRate(a, 30);
                rot.BeginAnimation(RotateTransform.AngleProperty, a);
            }
        }

        Visibility VisIf(bool on) { return on ? Visibility.Visible : Visibility.Hidden; }

        /// <summary>
        /// The line between two nodes of the scheme: dots while idle, a solid green line when its part is finished, and while data moves
        /// along it small squares travelling in the direction of the data (right to left when the drive is read back). The squares are
        /// ordinary elements with 30 frames a second animations; a link that is not flowing has none. Without animation (reduced motion, page
        /// hidden) a flowing link is drawn as a plain solid orange line.
        /// </summary>
        sealed class UsbLink : Canvas
        {
            public const int Idle = 0, Flow = 1, Done = 2;
            int state;
            bool reverse, animate;
            readonly Brush dim, accent, good;

            public UsbLink(Brush dim, Brush accent, Brush good)
            {
                this.dim = dim; this.accent = accent; this.good = good;
                Margin = new Thickness(6, 0, 6, 0);
                ClipToBounds = true;
                SizeChanged += delegate { Rebuild(); };
            }

            public void Set(int newState, bool rev, bool anim)
            {
                // an idle or finished link does not depend on the direction or on whether animation is on
                if (newState != Flow) { rev = false; anim = false; }
                if (newState == state && rev == reverse && anim == animate) return;
                state = newState; reverse = rev; animate = anim;
                Rebuild();
            }

            void Rebuild()
            {
                Children.Clear();
                double w = ActualWidth, cy = ActualHeight / 2;
                if (w < 40) return;
                Brush tone = state == Done ? good : state == Flow ? accent : dim;
                Shp.Line line = new Shp.Line();
                line.X1 = 4; line.X2 = w - 8; line.Y1 = cy; line.Y2 = cy;
                line.Stroke = tone; line.StrokeThickness = 2;
                if (state == Idle || (state == Flow && animate))
                {
                    line.StrokeDashArray = new DoubleCollection(new double[] { 0.1, 4 });
                    line.StrokeDashCap = PenLineCap.Round;
                    if (state == Flow) line.Opacity = 0.5;
                }
                Children.Add(line);
                Shp.Path head = new Shp.Path();
                head.Stroke = tone; head.StrokeThickness = 2; head.StrokeStartLineCap = PenLineCap.Round; head.StrokeEndLineCap = PenLineCap.Round; head.StrokeLineJoin = PenLineJoin.Round;
                head.Data = Geometry.Parse(reverse ? "M5,-5 L0,0 L5,5" : "M-5,-5 L0,0 L-5,5");
                Canvas.SetLeft(head, reverse ? 4 : w - 4); Canvas.SetTop(head, cy);
                Children.Add(head);
                if (state != Flow) return;

                double[] sizes = { 9, 6, 8, 6, 9, 7 };
                double[] lanes = { 0, -8, 7, -3, 9, -9 };
                if (!animate)
                {
                    for (int i = 0; i < 3; i++) Children.Add(Packet(sizes[i], w * (i + 1) / 4 - 4, cy + lanes[i], 0.95));
                    return;
                }
                double seconds = Math.Max(1.6, w / 110);
                for (int i = 0; i < sizes.Length; i++)
                {
                    Shp.Rectangle r = Packet(sizes[i], 0, cy + lanes[i], 0);
                    TimeSpan begin = TimeSpan.FromSeconds(seconds * i / sizes.Length);
                    double from = reverse ? w - 12 : 0, to = reverse ? 0 : w - 12;
                    DoubleAnimation move = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds));
                    move.RepeatBehavior = RepeatBehavior.Forever; move.BeginTime = begin;
                    Timeline.SetDesiredFrameRate(move, 30);
                    DoubleAnimationUsingKeyFrames fade = new DoubleAnimationUsingKeyFrames();
                    fade.Duration = TimeSpan.FromSeconds(seconds); fade.RepeatBehavior = RepeatBehavior.Forever; fade.BeginTime = begin;
                    fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
                    fade.KeyFrames.Add(new LinearDoubleKeyFrame(i % 2 == 0 ? 1 : 0.6, KeyTime.FromPercent(0.15)));
                    fade.KeyFrames.Add(new LinearDoubleKeyFrame(i % 2 == 0 ? 1 : 0.6, KeyTime.FromPercent(0.85)));
                    fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                    Timeline.SetDesiredFrameRate(fade, 30);
                    Children.Add(r);
                    r.BeginAnimation(Canvas.LeftProperty, move);
                    r.BeginAnimation(UIElement.OpacityProperty, fade);
                }
            }

            Shp.Rectangle Packet(double size, double left, double centerY, double opacity)
            {
                Shp.Rectangle r = new Shp.Rectangle();
                r.Width = size; r.Height = size; r.RadiusX = 2.5; r.RadiusY = 2.5; r.Fill = accent; r.Opacity = opacity;
                Canvas.SetLeft(r, left); Canvas.SetTop(r, centerY - size / 2);
                return r;
            }
        }

        // ------------------------------------------------------------ screenshots

        /// <summary>--screenshot ... usb [choose|confirm|run|done|failed|update|space|cancelled]: the page in one state, from the demo disks; no job runs.</summary>
        void PrepareUsbScreenshot()
        {
            string s = Program.DemoUsb;
            if (s == "update") { usbSelDisk = UsbDemo.OursNumber; RenderUsb(); return; }
            UsbCard blank = null;
            foreach (UsbCard c in usbCards) if (c.Disk.Number == UsbDemo.BlankNumber) blank = c;
            if (blank == null) return;
            if (s == "confirm") { AskUsbCreate(blank); return; }
            if (s != "run" && s != "done" && s != "failed" && s != "space" && s != "cancelled") return;

            UsbJobSpec spec = new UsbJobSpec();
            spec.Mode = UsbJobMode.Create; spec.Disk = blank.Disk;
            usbSpec = spec;
            ShowUsbRunScreen();
            UsbJobStep[] order = { UsbJobStep.Check, UsbJobStep.Download, UsbJobStep.CheckImage, UsbJobStep.Prepare, UsbJobStep.WriteSystem, UsbJobStep.VerifyWrite, UsbJobStep.AddProgram, UsbJobStep.Cleanup, UsbJobStep.Done };
            int stop = s == "run" ? 4 : s == "space" ? 1 : s == "failed" ? 5 : s == "cancelled" ? 4 : 9;      // how many steps are finished
            for (int i = 0; i < stop; i++) { UsbStepStartedUi(order[i]); UsbStepEndedUi(order[i], UsbStepEnd.Done); }
            UsbJobResult r = new UsbJobResult();
            r.Elapsed = new TimeSpan(0, 4, 12);
            if (s == "run")
            {
                UsbStepStartedUi(UsbJobStep.WriteSystem);
                UsbJobProgress p = new UsbJobProgress();
                p.Step = UsbJobStep.WriteSystem; p.Total = 2048L << 20; p.Done = (long)(p.Total * 0.4); p.BytesPerSecond = 38.4 * 1048576; p.SecondsLeft = 161; p.Overall = 0.54;
                UsbProgressUi(p);
                return;
            }
            if (s == "done") { r.Outcome = UsbJobOutcome.Success; r.Left = UsbStickState.Ours; }
            else if (s == "cancelled")
            {
                UsbStepStartedUi(UsbJobStep.WriteSystem); UsbStepEndedUi(UsbJobStep.WriteSystem, UsbStepEnd.Cancelled);
                r.FailedStep = UsbJobStep.WriteSystem; r.Outcome = UsbJobOutcome.Cancelled; r.Left = UsbStickState.Blank; r.KeptDownload = true;
            }
            else if (s == "failed")
            {
                UsbStepStartedUi(UsbJobStep.VerifyWrite); UsbStepEndedUi(UsbJobStep.VerifyWrite, UsbStepEnd.Failed);
                UsbStepStartedUi(UsbJobStep.Cleanup); UsbStepEndedUi(UsbJobStep.Cleanup, UsbStepEnd.Done);
                UsbStepEndedUi(UsbJobStep.Done, UsbStepEnd.Skipped);
                r.FailedStep = UsbJobStep.VerifyWrite; r.Outcome = UsbJobOutcome.Failed; r.Code = "verify"; r.Error = L.T("usb.write.err.verify"); r.Left = UsbStickState.Blank;
            }
            else
            {
                UsbStepStartedUi(UsbJobStep.Download); UsbStepEndedUi(UsbJobStep.Download, UsbStepEnd.Failed);
                UsbStepStartedUi(UsbJobStep.Cleanup); UsbStepEndedUi(UsbJobStep.Cleanup, UsbStepEnd.Done);
                UsbStepEndedUi(UsbJobStep.Done, UsbStepEnd.Skipped);
                r.FailedStep = UsbJobStep.Download; r.Outcome = UsbJobOutcome.Failed; r.Code = "space"; r.Error = UsbFetchException.Space(3400L << 20, 910L << 20).Message; r.Left = UsbStickState.Unchanged;
            }
            r.LeftText = UsbStick.StateText(r.Left);
            UsbFinishedUi(r);
        }

        // ------------------------------------------------------------ the folder dialog

        /// <summary>
        /// The Windows folder picker (IFileOpenDialog with FOS_PICKFOLDERS): the program does not use WinForms, and the old OpenFileDialog cannot
        /// choose a folder. Returns the folder, or null when the user cancelled or the dialog is unavailable.
        /// </summary>
        static class UsbFolderDialog
        {
            [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
            class FileOpenDialogCom { }

            [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            interface IFileDialog
            {
                [PreserveSig] int Show(IntPtr parent);
                void SetFileTypes(uint count, IntPtr types);
                void SetFileTypeIndex(uint index);
                void GetFileTypeIndex(out uint index);
                void Advise(IntPtr events, out uint cookie);
                void Unadvise(uint cookie);
                void SetOptions(uint options);
                void GetOptions(out uint options);
                void SetDefaultFolder(IShellItem item);
                void SetFolder(IShellItem item);
                void GetFolder(out IShellItem item);
                void GetCurrentSelection(out IShellItem item);
                void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
                void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
                void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
                void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
                void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
                void GetResult(out IShellItem item);
            }

            [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            interface IShellItem
            {
                void BindToHandler(IntPtr bc, ref Guid handler, ref Guid iid, out IntPtr result);
                void GetParent(out IShellItem item);
                void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
                void GetAttributes(uint mask, out uint attributes);
                void Compare(IShellItem other, uint hint, out int order);
            }

            public static string Pick(Window owner, string title)
            {
                IFileDialog dlg = null;
                IShellItem item = null;
                try
                {
                    dlg = (IFileDialog)new FileOpenDialogCom();
                    uint options;
                    dlg.GetOptions(out options);
                    dlg.SetOptions(options | 0x20 | 0x40);         // FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM
                    dlg.SetTitle(title);
                    IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                    if (dlg.Show(hwnd) != 0) return null;
                    dlg.GetResult(out item);
                    string path;
                    item.GetDisplayName(0x80058000, out path);     // SIGDN_FILESYSPATH
                    return string.IsNullOrEmpty(path) ? null : path;
                }
                catch (Exception) { return null; }
                finally
                {
                    if (item != null) Marshal.ReleaseComObject(item);
                    if (dlg != null) Marshal.ReleaseComObject(dlg);
                }
            }
        }
    }
}
