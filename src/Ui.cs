using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DiskDuplicator
{
    internal sealed partial class MainUi
    {
        public readonly Window Window;
        JobMode mode = JobMode.Backup;

        readonly FrameworkElement root;
        readonly RadioButton navBackup, navRestore, navClone, navVerify;
        readonly Button btnLang, btnRefresh, btnBrowseSrc, btnBrowseDst, btnStart, btnCancel, btnConfirmCancel, btnConfirmOk;
        readonly TextBlock lblNav, txtVersion, txtTitle, txtSubtitle, lblSrcDisk, lblSrcFile, lblDstFile, lblDstDisk, lblPassword, lblPassword2,
            lblOptions, txtPwdHint, txtError, txtImageInfo, txtNoSrc, txtNoDst, txtRunTitle, txtRunStatus, txtPercent, txtStats, txtConfirmTitle, txtConfirmBody, txtSpace, txtFit;
        readonly FrameworkElement donateBar, donateOverlay;
        readonly TextBlock txtDonateFree, txtDonateLink, txtDonateTitle, txtDonateBody, txtDonateHint;
        readonly Button btnDonateClose;
        // error report: the question under the status line, the "what will be sent" card
        readonly FrameworkElement reportRow, reportAskBox, reportOverlay, reportWhat, logRow;
        readonly Button btnOpenLog;
        readonly TextBlock txtReportAsk, txtReportWhat, txtReportTitle, txtReportBody;
        readonly Button btnReportSend, btnReportSkip, btnReportClose;
        readonly CheckBox chkReportAlways;
        readonly TextBox txtReportResult, txtReportJson;
        ErrorReport pendingReport;
        int reportToken;
        List<DiskInfo> lastDisks;
        List<HealthReport> lastHealth;
        readonly FrameworkElement secSrcDisk, secSrcFile, secDstFile, secDstDisk, secPassword, secOptions, panelPwd2, setupPanel, runPanel, overlay;
        readonly ListBox listSrc, listDst;
        readonly TextBox txtSrcFile, txtDstFile, txtLog;
        readonly PasswordBox pwd1, pwd2;
        readonly CheckBox chkCompress, chkVss, chkSmart, chkConfirm, chkGrow, chkVerifyWrite, chkCheckFirst;
        readonly FrameworkElement rowCompress, rowVss, rowSmart, rowGrow, rowVerifyWrite, rowCheckFirst, optionsBody;
        readonly System.Windows.Shapes.Path optArrow;
        readonly Button btnOptions, btnEye;
        readonly TextBox txtPwd1, txtPwd2;
        bool pwdShown;
        readonly CheckBox chkShutdown, chkSound, tglSound, tglShutdown;
        readonly FrameworkElement runToggles;
        readonly DispatcherTimer soundTimer = new DispatcherTimer();

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        readonly ProgressBar progress;
        readonly Canvas flow;
        readonly UniformGrid map;
        readonly Border tileSrcBox, tileDstBox, logBox;
        readonly System.Windows.Shapes.Path iconSrc, iconDst;
        readonly TextBlock txtSrcName, txtSrcSub, txtDstName, txtDstSub;
        readonly Button btnDetails;
        readonly Border runCard, verifyBox;
        readonly FrameworkElement progressRow;
        readonly System.Windows.Shapes.Path verifyIcon;
        readonly TextBlock txtVerifyHead, txtVerifyLine;
        readonly System.Windows.Shell.TaskbarItemInfo taskbar = new System.Windows.Shell.TaskbarItemInfo();
        KeepAwake awake;
        JobSpec runSpec;
        int badgeRequest;
        readonly RadioButton navHealth;
        readonly FrameworkElement healthPanel;
        readonly StackPanel healthList;
        readonly TextBlock txtHealthTitle, txtHealthSub;
        readonly Button btnHealthRefresh;
        readonly Border updateBox;
        readonly FrameworkElement updateHost;
        UpdateGlow updateGlow;
        readonly TextBlock txtUpdate;
        readonly Button btnUpdate;
        UpdateInfo update;
        bool updating;
        bool healthView;
        int healthRequest;
        const int MapCells = 192;
        bool flowActive;
        string growingFile;
        int lastStage;                  // restore stage seen by the last tick (0 none, 1 checking the image, 2 writing)
        int lastPhase;                  // job phase seen by the last tick: 0 copying, 1 reading the target back
        long phase0Done, phase0Total;   // last counters seen while copying
        int mapFilled = -1;
        // T25: rescue mode on the run screen, and the "continue the unfinished copy?" question
        readonly FrameworkElement rowRescue, resumeOverlay;
        readonly TextBox txtRescueBudget;
        readonly TextBlock lblRescueBudget, txtRescue, txtResumeTitle, txtResumeBody;
        readonly Button btnResumeCancel, btnResumeAlt, btnResumeMain;
        Action resumeAlt, resumeMain;
        int resumeRequest;
        bool lostView;                  // the result screen of a job with data loss: the details get the room of the disk picture
        double rescueFraction;          // the largest share of the disk shown while rescue mode runs: the bar never goes back

        // running job
        CancellationTokenSource cts;
        JobContext ctx;
        Task task;
        JobSpec pending;
        int spaceRequest;
        bool running;
        bool startWait;                 // a backup waits for the size estimate before it starts
        readonly ConcurrentQueue<string> logQueue = new ConcurrentQueue<string>();
        readonly DispatcherTimer timer = new DispatcherTimer();
        DateTime started;
        readonly Queue<KeyValuePair<DateTime, long>> samples = new Queue<KeyValuePair<DateTime, long>>();

        T Get<T>(string name) where T : class
        {
            T e = Window.FindName(name) as T;
            if (e == null) throw new InvalidOperationException("UI element missing: " + name);
            return e;
        }

        public MainUi()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                Window = (Window)XamlReader.Load(s);
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.png"))
                    if (s != null) Window.Icon = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            catch (Exception) { }

            donateBar = Get<FrameworkElement>("DonateBar"); donateOverlay = Get<FrameworkElement>("DonateOverlay");
            txtDonateFree = Get<TextBlock>("TxtDonateFree"); txtDonateLink = Get<TextBlock>("TxtDonateLink");
            txtDonateTitle = Get<TextBlock>("TxtDonateTitle"); txtDonateBody = Get<TextBlock>("TxtDonateBody");
            txtDonateHint = Get<TextBlock>("TxtDonateHint"); btnDonateClose = Get<Button>("BtnDonateClose");
            bool donateOk = false;
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("donate-qr.png"))
                    if (s != null)
                    {
                        BitmapImage qr = new BitmapImage();
                        qr.BeginInit();
                        qr.CacheOption = BitmapCacheOption.OnLoad;
                        qr.StreamSource = s;
                        qr.EndInit();
                        qr.Freeze();
                        Get<Image>("ImgDonate").Source = qr;
                        donateOk = true;
                    }
            }
            catch (Exception) { donateOk = false; }
            // No image: the link is hidden for good (a local value beats the run-screen trigger in the XAML).
            if (!donateOk) donateBar.Visibility = Visibility.Collapsed;
            Get<FrameworkElement>("DonateLink").MouseLeftButtonUp += delegate { donateOverlay.Visibility = Visibility.Visible; };
            btnDonateClose.Click += delegate { donateOverlay.Visibility = Visibility.Collapsed; };
            donateOverlay.MouseLeftButtonDown += delegate { donateOverlay.Visibility = Visibility.Collapsed; };
            Get<FrameworkElement>("DonateCard").MouseLeftButtonDown += delegate(object s, System.Windows.Input.MouseButtonEventArgs e) { e.Handled = true; };
            Window.PreviewKeyDown += delegate(object s, System.Windows.Input.KeyEventArgs e)
            {
                if (e.Key == System.Windows.Input.Key.Escape && donateOverlay.Visibility == Visibility.Visible) { donateOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
                if (e.Key == System.Windows.Input.Key.Escape && reportOverlay.Visibility == Visibility.Visible) { reportOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
                if (resumeOverlay.Visibility == Visibility.Visible)
                {
                    // Esc = Cancel; Enter = the default (right-hand) button, unless a button of the question has the focus and takes it itself.
                    if (e.Key == System.Windows.Input.Key.Escape) { CloseResume(); e.Handled = true; }
                    else if (e.Key == System.Windows.Input.Key.Enter && !(System.Windows.Input.Keyboard.FocusedElement is Button) && resumeMain != null) { Action a = resumeMain; a(); e.Handled = true; }
                }
            };
            if (Program.DemoDonate && donateOk) donateOverlay.Visibility = Visibility.Visible;

            rowRescue = Get<FrameworkElement>("RowRescue"); txtRescueBudget = Get<TextBox>("TxtRescueBudget"); lblRescueBudget = Get<TextBlock>("LblRescueBudget");
            txtRescue = Get<TextBlock>("TxtRescue");
            resumeOverlay = Get<FrameworkElement>("ResumeOverlay"); txtResumeTitle = Get<TextBlock>("TxtResumeTitle"); txtResumeBody = Get<TextBlock>("TxtResumeBody");
            btnResumeCancel = Get<Button>("BtnResumeCancel"); btnResumeAlt = Get<Button>("BtnResumeAlt"); btnResumeMain = Get<Button>("BtnResumeMain");
            btnResumeCancel.Click += delegate { CloseResume(); };
            btnResumeAlt.Click += delegate { Action a = resumeAlt; if (a != null) a(); };
            btnResumeMain.Click += delegate { Action a = resumeMain; if (a != null) a(); };
            logRow = Get<FrameworkElement>("LogRow");
            btnOpenLog = Get<Button>("BtnOpenLog");
            btnOpenLog.Click += delegate { if (!Program.Demo) OnOpenLogFolder(); };
            reportRow = Get<FrameworkElement>("ReportRow"); reportAskBox = Get<FrameworkElement>("ReportAskBox");
            reportOverlay = Get<FrameworkElement>("ReportOverlay"); reportWhat = Get<FrameworkElement>("ReportWhat");
            txtReportAsk = Get<TextBlock>("TxtReportAsk"); txtReportWhat = Get<TextBlock>("TxtReportWhat");
            txtReportTitle = Get<TextBlock>("TxtReportTitle"); txtReportBody = Get<TextBlock>("TxtReportBody");
            btnReportSend = Get<Button>("BtnReportSend"); btnReportSkip = Get<Button>("BtnReportSkip"); btnReportClose = Get<Button>("BtnReportClose");
            chkReportAlways = Get<CheckBox>("ChkReportAlways");
            txtReportResult = Get<TextBox>("TxtReportResult"); txtReportJson = Get<TextBox>("TxtReportJson");
            btnReportSend.Click += delegate { OnReportSend(); };
            btnReportSkip.Click += delegate { pendingReport = null; reportRow.Visibility = Visibility.Collapsed; };
            reportWhat.MouseLeftButtonUp += delegate { ShowReportCard(); };
            btnReportClose.Click += delegate { reportOverlay.Visibility = Visibility.Collapsed; };
            reportOverlay.MouseLeftButtonDown += delegate { reportOverlay.Visibility = Visibility.Collapsed; };
            Get<FrameworkElement>("ReportCard").MouseLeftButtonDown += delegate(object s, System.Windows.Input.MouseButtonEventArgs e) { e.Handled = true; };

            root = Get<FrameworkElement>("Root");
            navBackup = Get<RadioButton>("NavBackup"); navRestore = Get<RadioButton>("NavRestore");
            navClone = Get<RadioButton>("NavClone"); navVerify = Get<RadioButton>("NavVerify");
            btnLang = Get<Button>("BtnLang"); btnRefresh = Get<Button>("BtnRefresh");
            btnBrowseSrc = Get<Button>("BtnBrowseSrc"); btnBrowseDst = Get<Button>("BtnBrowseDst");
            btnStart = Get<Button>("BtnStart"); btnCancel = Get<Button>("BtnCancel");
            btnConfirmCancel = Get<Button>("BtnConfirmCancel"); btnConfirmOk = Get<Button>("BtnConfirmOk");
            lblNav = Get<TextBlock>("LblNav"); txtVersion = Get<TextBlock>("TxtVersion");
            txtTitle = Get<TextBlock>("TxtTitle"); txtSubtitle = Get<TextBlock>("TxtSubtitle");
            lblSrcDisk = Get<TextBlock>("LblSrcDisk"); lblSrcFile = Get<TextBlock>("LblSrcFile");
            lblDstFile = Get<TextBlock>("LblDstFile"); lblDstDisk = Get<TextBlock>("LblDstDisk");
            lblPassword = Get<TextBlock>("LblPassword"); lblPassword2 = Get<TextBlock>("LblPassword2");
            lblOptions = Get<TextBlock>("LblOptions"); txtPwdHint = Get<TextBlock>("TxtPwdHint");
            txtError = Get<TextBlock>("TxtError"); txtImageInfo = Get<TextBlock>("TxtImageInfo");
            txtNoSrc = Get<TextBlock>("TxtNoDisksSrc"); txtNoDst = Get<TextBlock>("TxtNoDisksDst");
            txtRunTitle = Get<TextBlock>("TxtRunTitle"); txtRunStatus = Get<TextBlock>("TxtRunStatus");
            txtPercent = Get<TextBlock>("TxtPercent"); txtStats = Get<TextBlock>("TxtStats");
            txtConfirmTitle = Get<TextBlock>("TxtConfirmTitle"); txtConfirmBody = Get<TextBlock>("TxtConfirmBody"); txtSpace = Get<TextBlock>("TxtSpace"); txtFit = Get<TextBlock>("TxtFit");
            InitShrink();
            secSrcDisk = Get<FrameworkElement>("SecSrcDisk"); secSrcFile = Get<FrameworkElement>("SecSrcFile");
            secDstFile = Get<FrameworkElement>("SecDstFile"); secDstDisk = Get<FrameworkElement>("SecDstDisk");
            secPassword = Get<FrameworkElement>("SecPassword"); secOptions = Get<FrameworkElement>("SecOptions");
            panelPwd2 = Get<FrameworkElement>("PanelPwd2"); setupPanel = Get<FrameworkElement>("SetupPanel");
            runPanel = Get<FrameworkElement>("RunPanel"); overlay = Get<FrameworkElement>("Overlay");
            listSrc = Get<ListBox>("ListSrc"); listDst = Get<ListBox>("ListDst");
            txtSrcFile = Get<TextBox>("TxtSrcFile"); txtDstFile = Get<TextBox>("TxtDstFile"); txtLog = Get<TextBox>("TxtLog");
            pwd1 = Get<PasswordBox>("Pwd1"); pwd2 = Get<PasswordBox>("Pwd2");
            chkCompress = Get<CheckBox>("ChkCompress"); chkVss = Get<CheckBox>("ChkVss");
            chkSmart = Get<CheckBox>("ChkSmart"); chkConfirm = Get<CheckBox>("ChkConfirm");
            chkGrow = Get<CheckBox>("ChkGrow"); chkVerifyWrite = Get<CheckBox>("ChkVerifyWrite"); rowVerifyWrite = Get<FrameworkElement>("RowVerifyWrite");
            chkCheckFirst = Get<CheckBox>("ChkCheckFirst"); rowCheckFirst = Get<FrameworkElement>("RowCheckFirst"); chkShutdown = Get<CheckBox>("ChkShutdown");
            rowCompress = Get<FrameworkElement>("RowCompress"); rowVss = Get<FrameworkElement>("RowVss");
            rowSmart = Get<FrameworkElement>("RowSmart"); rowGrow = Get<FrameworkElement>("RowGrow");
            optionsBody = Get<FrameworkElement>("OptionsBody"); optArrow = Get<System.Windows.Shapes.Path>("OptArrow");
            btnOptions = Get<Button>("BtnOptions"); btnEye = Get<Button>("BtnEye");
            txtPwd1 = Get<TextBox>("TxtPwd1"); txtPwd2 = Get<TextBox>("TxtPwd2");
            btnOptions.Click += delegate { ShowOptions(optionsBody.Visibility != Visibility.Visible); };
            btnEye.Click += delegate { ShowPassword(!pwdShown); };
            // While the password is visible the text boxes are edited; the password boxes stay the source of truth.
            txtPwd1.TextChanged += delegate { if (pwdShown) pwd1.Password = txtPwd1.Text; };
            txtPwd2.TextChanged += delegate { if (pwdShown) pwd2.Password = txtPwd2.Text; };
            if (Program.DemoOptions) ShowOptions(true);
            InitReportSetting();
            chkSound = Get<CheckBox>("ChkSound");
            tglSound = Get<CheckBox>("TglSound"); tglShutdown = Get<CheckBox>("TglShutdown"); runToggles = Get<FrameworkElement>("RunToggles");
            // The setup checkboxes stay the single source of truth: a switch only writes through to its checkbox.
            tglSound.Click += delegate { chkSound.IsChecked = tglSound.IsChecked; };
            tglShutdown.Click += delegate { chkShutdown.IsChecked = tglShutdown.IsChecked; };
            // The "done" signal repeats once a minute until the user comes back to the window.
            soundTimer.Interval = TimeSpan.FromMinutes(1);
            soundTimer.Tick += delegate { if (Window.IsActive) soundTimer.Stop(); else Sounds.PlayDone(); };
            Window.Activated += delegate { soundTimer.Stop(); };
            Window.SourceInitialized += delegate
            {
                // Rounded window corners (Windows 11; earlier versions ignore the request).
                try
                {
                    int round = 2;
                    DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(Window).Handle, 33, ref round, 4);
                }
                catch (Exception) { }
                // Files dropped on the window (see Native.AllowFileDrops for why this is not the usual WPF drag-and-drop).
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(Window).Handle;
                Native.AllowFileDrops(hwnd);
                System.Windows.Interop.HwndSource hs = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
                if (hs != null) hs.AddHook(WndProc);
            };
            Window.Loaded += delegate { Native.AllowFileDrops(new System.Windows.Interop.WindowInteropHelper(Window).Handle); };
            progress = Get<ProgressBar>("Progress");
            flow = Get<Canvas>("Flow"); map = Get<UniformGrid>("Map");
            tileSrcBox = Get<Border>("TileSrcBox"); tileDstBox = Get<Border>("TileDstBox"); logBox = Get<Border>("LogBox");
            iconSrc = Get<System.Windows.Shapes.Path>("IconSrc"); iconDst = Get<System.Windows.Shapes.Path>("IconDst");
            txtSrcName = Get<TextBlock>("TxtSrcName"); txtSrcSub = Get<TextBlock>("TxtSrcSub");
            txtDstName = Get<TextBlock>("TxtDstName"); txtDstSub = Get<TextBlock>("TxtDstSub");
            btnDetails = Get<Button>("BtnDetails");
            runCard = Get<Border>("RunCard"); verifyBox = Get<Border>("VerifyBox"); progressRow = Get<FrameworkElement>("ProgressRow");
            verifyIcon = Get<System.Windows.Shapes.Path>("VerifyIcon");
            txtVerifyHead = Get<TextBlock>("TxtVerifyHead"); txtVerifyLine = Get<TextBlock>("TxtVerifyLine");
            Window.TaskbarItemInfo = taskbar;
            navHealth = Get<RadioButton>("NavHealth"); healthPanel = Get<FrameworkElement>("HealthPanel");
            healthList = Get<StackPanel>("HealthList");
            txtHealthTitle = Get<TextBlock>("TxtHealthTitle"); txtHealthSub = Get<TextBlock>("TxtHealthSub");
            btnHealthRefresh = Get<Button>("BtnHealthRefresh");
            navHealth.Checked += delegate { healthView = true; partsView = false; usbView = false; usbPanel.Visibility = Visibility.Collapsed; partsPanel.Visibility = Visibility.Collapsed; setupPanel.Visibility = Visibility.Collapsed; healthPanel.Visibility = Visibility.Visible; LoadHealth(); };
            btnHealthRefresh.Click += delegate { LoadHealth(); };
            InitParts();
            InitUsb();
            listSrc.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnDiskListButton));
            listDst.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnDiskListButton));
            btnDetails.Click += delegate { ShowDetails(logBox.Visibility != Visibility.Visible); };
            flow.SizeChanged += delegate { BuildFlow(); };
            for (int i = 0; i < MapCells; i++)
            {
                Border cell = new Border();
                cell.Height = 9; cell.Margin = new Thickness(1.5); cell.CornerRadius = new CornerRadius(2.5);
                map.Children.Add(cell);
            }

            Get<Button>("BtnMin").Click += delegate { Window.WindowState = WindowState.Minimized; };
            Get<Button>("BtnMax").Click += delegate { Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; };
            Get<Button>("BtnClose").Click += delegate { Window.Close(); };
            Window.StateChanged += delegate { root.Margin = new Thickness(Window.WindowState == WindowState.Maximized ? 7 : 0); };
            Window.Closing += OnClosing;
            if (Application.Current != null) Application.Current.SessionEnding += OnSessionEnding;

            navBackup.Checked += delegate { SetMode(JobMode.Backup); };
            navRestore.Checked += delegate { SetMode(JobMode.Restore); };
            navClone.Checked += delegate { SetMode(JobMode.Clone); };
            navVerify.Checked += delegate { SetMode(JobMode.Verify); };
            btnLang.Click += delegate { L.Ru = !L.Ru; ApplyTexts(); RefreshDisks(); UpdateImageInfo(); if (healthView) LoadHealth(); ApplyPartTexts(); ApplyUsbTexts(); };
            btnRefresh.Click += delegate { RefreshDisks(); };
            btnBrowseSrc.Click += delegate { BrowseSource(); };
            btnBrowseDst.Click += delegate { BrowseTarget(); };
            btnStart.Click += delegate { OnStart(); };
            btnCancel.Click += delegate { OnCancelOrBack(); };
            btnConfirmCancel.Click += delegate { overlay.Visibility = Visibility.Collapsed; pending = null; confirmAction = null; };
            btnConfirmOk.Click += delegate { overlay.Visibility = Visibility.Collapsed; JobSpec s = pending; pending = null; Action a = confirmAction; confirmAction = null; if (a != null) a(); else if (s != null) StartJob(s); };
            chkConfirm.Checked += delegate { btnConfirmOk.IsEnabled = true; };
            chkConfirm.Unchecked += delegate { btnConfirmOk.IsEnabled = false; };
            chkVss.Checked += delegate { chkSmart.IsEnabled = true; };
            chkVss.Unchecked += delegate { chkSmart.IsEnabled = false; };
            txtSrcFile.LostFocus += delegate { UpdateImageInfo(); };
            listSrc.SelectionChanged += delegate { UpdateSpace(); UpdateFit(); };
            listDst.SelectionChanged += delegate { UpdateFit(); };
            pwd1.LostFocus += delegate { if (mode == JobMode.Restore) UpdateFit(); };
            txtDstFile.TextChanged += delegate { UpdateSpace(); };
            foreach (CheckBox c in new CheckBox[] { chkCompress, chkVss, chkSmart })
            {
                c.Checked += delegate { UpdateSpace(); };
                c.Unchecked += delegate { UpdateSpace(); };
            }

            timer.Interval = TimeSpan.FromMilliseconds(200);
            timer.Tick += delegate { OnTick(); };
            deviceTimer.Interval = TimeSpan.FromSeconds(1);
            deviceTimer.Tick += delegate { OnDevicesChanged(); };

            updateBox = Get<Border>("UpdateBox"); updateHost = Get<FrameworkElement>("UpdateHost"); updateGlow = new UpdateGlow(updateBox, Get<Canvas>("UpdateGlow")); txtUpdate = Get<TextBlock>("TxtUpdate"); btnUpdate = Get<Button>("BtnUpdate");
            btnUpdate.Click += delegate { InstallUpdate(); };
            txtVersion.Text = "v" + Program.Version;
            ApplyTexts();
            RefreshDisks();
            if (Program.DemoUpdating) { update = new UpdateInfo(); Version cur = new Version(Program.Version); update.Version = new Version(cur.Major, cur.Minor + 1, 0); ShowUpdate(); txtUpdate.Text = L.F("upd.downloading", 42); btnUpdate.Visibility = Visibility.Collapsed; updateGlow.Start(); }
            else if (Program.DemoUpdate) { update = new UpdateInfo(); Version cur = new Version(Program.Version); update.Version = new Version(cur.Major, cur.Minor + 1, 0); ShowUpdate(); }
            else if (!Program.Demo && Updater.Enabled) CheckForUpdate();
        }

        /// <summary>Asks GitHub for the latest release in the background; a newer one shows a notice in the sidebar.</summary>
        void CheckForUpdate()
        {
            Task<UpdateInfo> t = Task.Factory.StartNew<UpdateInfo>(delegate { return Updater.Check(); });
            t.ContinueWith(delegate(Task<UpdateInfo> done)
            {
                if (done.Exception != null || done.Result == null) return;     // offline or up to date: stay quiet
                Window.Dispatcher.BeginInvoke(new Action(delegate { update = done.Result; ShowUpdate(); }));
            });
        }

        void ShowUpdate()
        {
            if (update == null) return;
            if (!updating)
            {
                txtUpdate.Text = L.F("upd.available", update.Version);
                btnUpdate.Content = L.T("upd.button");
                btnUpdate.Visibility = Visibility.Visible;
            }
            updateBox.Visibility = Visibility.Visible;
            updateHost.Visibility = Visibility.Visible;
        }

        void InstallUpdate()
        {
            // Not while a job runs or is about to start (the estimate is awaited, or the confirmation is open): the restart would end it.
            if (update == null || updating || running || usbRunning || shrinking || startWait || pending != null || overlay.Visibility == Visibility.Visible || resumeOverlay.Visibility == Visibility.Visible) return;
            updating = true;
            SetNavEnabled(false);
            btnStart.IsEnabled = false;
            btnUpdate.Visibility = Visibility.Collapsed;
            txtUpdate.Text = L.F("upd.downloading", 0);
            updateGlow.Start();         // orange box and a gliding star, only while the download runs
            UpdateInfo u = update;
            int shown = -1;
            Task t = Task.Factory.StartNew(delegate
            {
                Updater.Apply(u, delegate(long got, long total)
                {
                    int pct = (int)(got * 100 / Math.Max(1, total));
                    if (pct == shown) return;
                    shown = pct;
                    Window.Dispatcher.BeginInvoke(new Action(delegate { if (updating) txtUpdate.Text = L.F("upd.downloading", pct); }));
                });
            });
            t.ContinueWith(delegate(Task done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (done.Exception != null)
                    {
                        updating = false;
                        updateGlow.Stop();
                        SetNavEnabled(true);
                        btnStart.IsEnabled = true;
                        txtUpdate.Text = L.F("upd.failed", done.Exception.GetBaseException().Message);
                        btnUpdate.Content = L.T("upd.retry");
                        btnUpdate.Visibility = Visibility.Visible;
                        return;
                    }
                    txtUpdate.Text = L.T("upd.restarting");
                    try { Updater.StartNew(); } catch (Exception) { }
                    Application.Current.Shutdown();
                }));
            });
        }

        public void SelectMode(JobMode m)
        {
            if (m == JobMode.Restore) navRestore.IsChecked = true;
            else if (m == JobMode.Clone) navClone.IsChecked = true;
            else if (m == JobMode.Verify) navVerify.IsChecked = true;
            else navBackup.IsChecked = true;
        }

        void SetMode(JobMode m)
        {
            mode = m;
            healthView = false; partsView = false; usbView = false;
            healthPanel.Visibility = Visibility.Collapsed; partsPanel.Visibility = Visibility.Collapsed; usbPanel.Visibility = Visibility.Collapsed;
            setupPanel.Visibility = Visibility.Visible;
            txtError.Visibility = Visibility.Collapsed;
            ApplyTexts();
            UpdateFit();
        }

        static Visibility Vis(bool on) { return on ? Visibility.Visible : Visibility.Collapsed; }

        void ApplyTexts()
        {
            lblNav.Text = L.T("nav.section").ToUpperInvariant();
            navBackup.Content = L.T("nav.backup"); navRestore.Content = L.T("nav.restore");
            navClone.Content = L.T("nav.clone"); navVerify.Content = L.T("nav.verify");
            btnLang.Content = L.Ru ? "English" : "Русский";
            txtDonateFree.Text = L.T("donate.free"); txtDonateLink.Text = L.T("donate.link");
            txtDonateTitle.Text = L.T("donate.title"); txtDonateBody.Text = L.T("donate.body");
            txtDonateHint.Text = L.T("donate.hint"); btnDonateClose.Content = L.T("donate.close");
            txtReportAsk.Text = L.T("rep.ask"); btnReportSend.Content = L.T("rep.send"); btnReportSkip.Content = L.T("rep.skip");
            txtReportWhat.Text = L.T("rep.what"); chkReportAlways.Content = L.T("rep.always");
            txtReportTitle.Text = L.T("rep.card.title"); txtReportBody.Text = L.T("rep.card.body"); btnReportClose.Content = L.T("rep.close");
            btnOpenLog.Content = L.T("diag.open"); btnOpenLog.ToolTip = L.T("diag.hint");
            navHealth.Content = L.T("nav.health");
            txtHealthTitle.Text = L.T("title.health"); txtHealthSub.Text = L.T("sub.health");
            btnHealthRefresh.Content = L.T("btn.refresh");
            ApplyPartTexts();
            ApplyUsbTexts();

            string m = mode.ToString().ToLowerInvariant();
            txtTitle.Text = L.T("title." + m);
            txtSubtitle.Text = L.T("sub." + m);
            btnStart.Content = L.T("btn.start." + m);

            secSrcDisk.Visibility = Vis(mode == JobMode.Backup || mode == JobMode.Clone);
            secSrcFile.Visibility = Vis(mode == JobMode.Restore || mode == JobMode.Verify);
            secDstFile.Visibility = Vis(mode == JobMode.Backup);
            secDstDisk.Visibility = Vis(mode == JobMode.Restore || mode == JobMode.Clone);
            secPassword.Visibility = Vis(mode != JobMode.Clone);
            panelPwd2.Visibility = Vis(mode == JobMode.Backup);
            secOptions.Visibility = Vis(mode != JobMode.Verify);
            rowCompress.Visibility = Vis(mode == JobMode.Backup);
            rowVss.Visibility = Vis(mode == JobMode.Backup || mode == JobMode.Clone);
            rowSmart.Visibility = rowVss.Visibility;
            rowGrow.Visibility = Vis(mode == JobMode.Restore || mode == JobMode.Clone);
            rowVerifyWrite.Visibility = rowGrow.Visibility;
            rowCheckFirst.Visibility = Vis(mode == JobMode.Restore);
            rowRescue.Visibility = Vis(mode == JobMode.Backup || mode == JobMode.Clone);

            lblSrcDisk.Text = L.T("lbl.srcdisk"); lblDstDisk.Text = L.T("lbl.dstdisk");
            lblSrcFile.Text = L.T("lbl.srcfile"); lblDstFile.Text = L.T("lbl.dstfile");
            lblPassword.Text = L.T("lbl.password"); lblPassword2.Text = L.T("lbl.password2");
            lblOptions.Text = L.T("lbl.options");
            txtPwdHint.Text = L.T(mode == JobMode.Backup ? "hint.password" : "hint.password.open");
            chkCompress.Content = L.T("opt.compress"); chkVss.Content = L.T("opt.vss"); chkSmart.Content = L.T("opt.smart");
            chkGrow.Content = L.T("opt.grow"); chkVerifyWrite.Content = L.T("opt.verifywrite");
            Get<FrameworkElement>("InfoVerifyWrite").ToolTip = L.T("hint.verifywrite");
            lblRescueBudget.Text = L.T("opt.rescuebudget"); Get<FrameworkElement>("InfoRescue").ToolTip = L.T("hint.rescuebudget");
            btnResumeCancel.Content = L.T("btn.cancel");
            chkCheckFirst.Content = L.T("opt.checkfirst"); Get<FrameworkElement>("InfoCheckFirst").ToolTip = L.T("hint.checkfirst");
            Get<FrameworkElement>("InfoCompress").ToolTip = L.T("hint.compress"); Get<FrameworkElement>("InfoVss").ToolTip = L.T("hint.vss");
            Get<FrameworkElement>("InfoSmart").ToolTip = L.T("hint.smart"); Get<FrameworkElement>("InfoGrow").ToolTip = L.T("hint.grow");
            btnEye.ToolTip = L.T(pwdShown ? "tip.hidepwd" : "tip.showpwd");
            chkShutdown.Content = L.T("opt.shutdown"); chkSound.Content = L.T("opt.sound");
            Get<TextBlock>("LblReports").Text = L.T("opt.reports");
            radReportsAsk.Content = L.T("opt.reports.ask"); radReportsAlways.Content = L.T("opt.reports.always"); radReportsNever.Content = L.T("opt.reports.never");
            Get<FrameworkElement>("InfoReports").ToolTip = L.T("hint.reports");
            Get<Button>("BtnResetId").Content = L.T("opt.resetid"); Get<FrameworkElement>("InfoResetId").ToolTip = L.T("hint.resetid") + " " + L.T("hint.resetid.stats");
            Get<CheckBox>("ChkStats").Content = L.T("opt.stats"); Get<FrameworkElement>("InfoStats").ToolTip = L.T("hint.stats");
            Get<TextBlock>("TxtResetDone").Text = "";
            tglSound.Content = L.T("run.tgl.sound"); tglShutdown.Content = L.T("run.tgl.shutdown");
            btnBrowseSrc.Content = L.T("btn.browse"); btnBrowseDst.Content = L.T("btn.browse");
            btnRefresh.Content = L.T("btn.refresh");
            txtNoSrc.Text = L.T("nodisks"); txtNoDst.Text = L.T("nodisks");
            btnConfirmCancel.Content = L.T("btn.cancel"); btnConfirmOk.Content = L.T("confirm.ok");
            chkConfirm.Content = L.T("confirm.check");
            UpdateSpace();
            ShowUpdate();
        }

        void RefreshDisks()
        {
            // The selection is kept only for the same physical disk (serial and size), not for whatever now has the same number.
            DiskInfo src = listSrc.SelectedItem as DiskInfo;
            DiskInfo dst = listDst.SelectedItem as DiskInfo;
            List<DiskInfo> disks;
            try { disks = Program.Demo ? DemoDisks() : DiskEnumerator.List(); }
            catch (Exception) { disks = new List<DiskInfo>(); }
            List<DiskInfo> targets = new List<DiskInfo>();
            foreach (DiskInfo d in disks) if (!d.Protected) targets.Add(d);      // T11: also boot, page file and program disks
            estimates.Clear();
            lastDisks = disks;
            listSrc.ItemsSource = disks;
            listDst.ItemsSource = targets;
            foreach (DiskInfo d in disks) if (DiskIdentity.SameDisk(src, d)) listSrc.SelectedItem = d;
            foreach (DiskInfo d in targets) if (DiskIdentity.SameDisk(dst, d)) listDst.SelectedItem = d;
            txtNoSrc.Visibility = Vis(disks.Count == 0);
            txtNoDst.Visibility = Vis(targets.Count == 0);
            LoadBadges(disks);
        }

        /// <summary>The health percentage on a disk card: opens the Disk health page (not while a job runs, when navigation is off).</summary>
        void OnDiskListButton(object sender, RoutedEventArgs e)
        {
            FrameworkElement b = e.OriginalSource as FrameworkElement;
            if (b == null || !"health".Equals(b.Tag)) return;
            e.Handled = true;
            if (navHealth.IsEnabled) navHealth.IsChecked = true;
        }

        /// <summary>Reads drive health in the background and shows the health percentage on the cards; the list is never held up.</summary>
        void LoadBadges(List<DiskInfo> disks)
        {
            int request = ++badgeRequest;
            if (disks.Count == 0) return;
            if (Program.Demo) { ApplyBadges(disks, DemoHealth()); return; }
            Task<List<HealthReport>> t = Task.Factory.StartNew<List<HealthReport>>(delegate { return Health.ReadAll(); });
            t.ContinueWith(delegate(Task<List<HealthReport>> done)
            {
                if (done.Exception != null) return;     // not readable (for example without administrator rights): no percentage
                Window.Dispatcher.BeginInvoke(new Action(delegate { if (request == badgeRequest) { lastHealth = done.Result; ApplyBadges(disks, done.Result); } }));
            });
        }

        static void ApplyBadges(List<DiskInfo> disks, List<HealthReport> reports)
        {
            foreach (HealthReport r in reports)
            {
                if (r.Disk == null) continue;
                foreach (DiskInfo d in disks)
                {
                    if (d.Number != r.Disk.Number) continue;
                    string why = r.Notes.Count > 0 ? r.Notes[0] : Health.StatusText(r.Status);
                    d.SetHealth(r.Score, why + "\n" + L.T("health.badge.hint"));
                    if (!Program.Demo) DiagLog.NoteHealth(r.Disk.Number, r.Status, r.Score);
                }
            }
        }

        /// <summary>Opens an image in the source field, as the Browse button would. Used for the command line and for drops.</summary>
        public void OpenImage(string path, bool stayInVerify)
        {
            SelectMode(stayInVerify && mode == JobMode.Verify ? JobMode.Verify : JobMode.Restore);
            txtSrcFile.Text = path;
            UpdateImageInfo();
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_DROPFILES)
            {
                string file = Native.FirstDroppedFile(wParam);
                handled = true;
                Window.Dispatcher.BeginInvoke(new Action(delegate { OnFileDropped(file); }));      // after Explorer has been released
            }
            else if (msg == Native.WM_DEVICECHANGE)
            {
                // DBT_DEVNODES_CHANGED (7), DBT_DEVICEARRIVAL (0x8000), DBT_DEVICEREMOVECOMPLETE (0x8004). A disk coming or going
                // sends several of these within a second, so the list is read once they stop.
                long e = wParam.ToInt64();
                if (e == 7 || e == 0x8000 || e == 0x8004)
                {
                    deviceTimer.Stop();
                    deviceTimer.Start();
                }
            }
            return IntPtr.Zero;
        }

        // Fires once a second after the last device change notification.
        readonly DispatcherTimer deviceTimer = new DispatcherTimer();

        /// <summary>
        /// A disk was connected or removed. Disk numbers may now belong to other disks, so an open erase confirmation is closed
        /// (the job it would start was chosen from the old list) and the list is read again. Nothing happens while a job runs.
        /// </summary>
        void OnDevicesChanged()
        {
            deviceTimer.Stop();
            if (running || usbRunning || shrinking || Program.Demo) return;      // after a shrink the disks are read again anyway
            if (confirmAction != null && overlay.Visibility == Visibility.Visible) { overlay.Visibility = Visibility.Collapsed; confirmAction = null; }
            if (resumeOverlay.Visibility == Visibility.Visible)
            {
                // the question was asked about the disks of the old list
                CloseResume();
                RefreshDisks();
                ShowError(L.T("note.diskschanged"));
                return;
            }
            bool erasePending = overlay.Visibility == Visibility.Visible && pending != null &&
                                (pending.Mode == JobMode.Restore || pending.Mode == JobMode.Clone) && Jobs.IsDisk(pending.Target);
            if (erasePending)
            {
                overlay.Visibility = Visibility.Collapsed;
                pending = null;
            }
            RefreshDisks();
            if (usbView) UsbDevicesChanged();
            if (erasePending) ShowError(L.T("note.diskschanged"));
        }

        void OnFileDropped(string path)
        {
            // Not while a job runs, a result is on screen, or the erase confirmation is open.
            if (running || updating || shrinking || usbRunning || overlay.Visibility == Visibility.Visible || runPanel.Visibility == Visibility.Visible) return;
            try { if (path == null || !path.EndsWith(".ddup", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return; }
            catch (Exception) { return; }
            OpenImage(path, true);
            if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
            Window.Activate();
        }

        void SetTaskbar(System.Windows.Shell.TaskbarItemProgressState state, double value)
        {
            taskbar.ProgressState = state;
            taskbar.ProgressValue = value;
        }

        /// <summary>Sample disks for documentation screenshots, so they show nothing about the real machine.</summary>
        static List<DiskInfo> DemoDisks()
        {
            List<DiskInfo> list = new List<DiskInfo>();
            string[] models = { "Samsung SSD 990 PRO 1TB", "WDC WD20EZBX-00AYRA0", "SanDisk Extreme 55AE" };
            long[] sizes = { 1000204886016, 2000398934016, 500107862016 };
            string[] bus = { "NVMe", "SATA", "USB" };
            string[] letters = { "C:", "D:", "E:" };
            for (int i = 0; i < models.Length; i++)
            {
                DiskInfo d = new DiskInfo();
                d.Number = i; d.Model = models[i]; d.Size = sizes[i]; d.Bus = bus[i]; d.IsSystem = i == 0; d.ProtectionKnown = true;
                VolumeInfo v = new VolumeInfo(); v.Letters = letters[i]; v.DiskNumber = i;
                d.Volumes.Add(v);
                list.Add(d);
            }
            return list;
        }

        public void SelectHealth() { navHealth.IsChecked = true; }

        Brush Res(string key) { return (Brush)Window.FindResource(key); }

        TextBlock Tb(string text, Brush color, double size, bool bold, bool mono)
        {
            TextBlock t = new TextBlock();
            t.Text = text; t.Foreground = color; t.FontSize = size;
            if (bold) t.FontWeight = FontWeights.SemiBold;
            if (mono) t.FontFamily = (FontFamily)Window.FindResource("Mono");
            return t;
        }

        void LoadHealth()
        {
            int request = ++healthRequest;
            healthList.Children.Clear();
            healthList.Children.Add(Tb(L.T("health.loading"), Res("Muted"), 13.5, false, false));
            Task<List<HealthReport>> t = Task.Factory.StartNew<List<HealthReport>>(delegate { return Program.Demo ? DemoHealth() : Health.ReadAll(); });
            t.ContinueWith(delegate(Task<List<HealthReport>> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (request != healthRequest) return;
                    RenderHealth(done.Exception == null ? done.Result : new List<HealthReport>());
                }));
            });
        }

        void RenderHealth(List<HealthReport> reports)
        {
            healthList.Children.Clear();
            if (reports.Count == 0) { healthList.Children.Add(Tb(L.T("nodisks"), Res("Muted"), 13.5, false, false)); return; }
            if (reports.Count > 0) lastHealth = reports;
            foreach (HealthReport r in reports) healthList.Children.Add(HealthCard(r));
        }

        UIElement HealthCard(HealthReport r)
        {
            Brush text = Res("Text"), muted = Res("Muted");
            Brush status = Res(r.Status == 0 ? "Good" : r.Status == 1 ? "Warn" : r.Status == 2 ? "Danger" : "Muted");
            Border card = new Border();
            card.Background = Res("Card"); card.BorderBrush = Res("Line"); card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(12); card.Padding = new Thickness(18, 16, 18, 16); card.Margin = new Thickness(0, 0, 0, 12);
            StackPanel sp = new StackPanel();
            card.Child = sp;

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinition auto = new ColumnDefinition(); auto.Width = GridLength.Auto; head.ColumnDefinitions.Add(auto);
            StackPanel left = new StackPanel();
            TextBlock title = Tb(r.Disk.Title, text, 14.5, true, false);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(title);
            string sub = Fmt.Size(r.Disk.Size);
            if (r.Disk.Bus.Length > 0) sub += "  ·  " + r.Disk.Bus;
            if (r.Kind.Length > 0) sub += "  ·  " + r.Kind;
            if (r.Firmware.Length > 0) sub += "  ·  " + L.T("m.fw") + " " + r.Firmware;
            string letters = r.Disk.LettersText;
            if (letters.Length > 0) sub += "  ·  " + letters;
            TextBlock subText = Tb(sub, muted, 12, false, true);
            subText.Margin = new Thickness(0, 4, 0, 0);
            left.Children.Add(subText);
            head.Children.Add(left);
            Border badge = new Border();
            int band = Health.Band(r.Score);
            Brush badgeBrush = band < 0 ? status : Res(band == 0 ? "Good" : band == 1 ? "Warn" : "Danger");     // same colour as the percentage on the disk cards
            badge.BorderBrush = badgeBrush; badge.BorderThickness = new Thickness(1); badge.CornerRadius = new CornerRadius(6);
            badge.Padding = new Thickness(10, 4, 10, 4); badge.VerticalAlignment = VerticalAlignment.Top; badge.Margin = new Thickness(12, 0, 0, 0);
            badge.Child = Tb(r.Score >= 0 ? r.Score + "%  ·  " + Health.StatusText(r.Status) : Health.StatusText(r.Status), badgeBrush, 11.5, true, false);
            Grid.SetColumn(badge, 1);
            head.Children.Add(badge);
            sp.Children.Add(head);

            foreach (string note in r.Notes)
            {
                TextBlock n = Tb("•  " + note, status, 12.5, false, false);
                n.TextWrapping = TextWrapping.Wrap; n.Margin = new Thickness(0, 10, 0, 0);
                sp.Children.Add(n);
            }

            bool any = r.Temp >= 0 || r.Hours >= 0 || r.Cycles >= 0 || r.Life >= 0 || r.Written >= 0;
            if (!any && r.Attrs.Count == 0)
            {
                TextBlock none = Tb(L.T("health.nodata"), muted, 12.5, false, false);
                none.TextWrapping = TextWrapping.Wrap; none.Margin = new Thickness(0, 14, 0, 0);
                sp.Children.Add(none);
                return card;
            }

            UniformGrid metrics = new UniformGrid();
            metrics.Rows = 1; metrics.Margin = new Thickness(0, 16, 0, 0);
            bool hot = r.Temp >= (r.Kind == "HDD" ? 50 : 70);
            AddMetric(metrics, "m.temp", r.Temp >= 0 ? r.Temp + " °C" : "—", hot ? Res("Warn") : text);
            AddMetric(metrics, "m.hours", Health.HoursText(r.Hours), text);
            AddMetric(metrics, "m.cycles", r.Cycles >= 0 ? r.Cycles.ToString("N0") : "—", text);
            if (r.Life >= 0) AddMetric(metrics, "m.life", r.Life + " %", r.Life <= 10 ? Res("Warn") : text);
            if (r.Written >= 0) AddMetric(metrics, "m.written", Fmt.Size(r.Written), text);
            sp.Children.Add(metrics);

            if (r.Attrs.Count > 0)
            {
                Grid table = AttrTable(r);
                table.Visibility = Visibility.Collapsed;
                Button toggle = new Button();
                toggle.Style = (Style)Window.FindResource("Ghost");
                toggle.Padding = new Thickness(10, 4, 10, 4); toggle.FontSize = 11.5;
                toggle.HorizontalAlignment = HorizontalAlignment.Left; toggle.Margin = new Thickness(0, 16, 0, 0);
                toggle.Content = L.T("health.attrs");
                toggle.Click += delegate
                {
                    bool show = table.Visibility != Visibility.Visible;
                    table.Visibility = Vis(show);
                    toggle.Content = L.T(show ? "health.attrs.hide" : "health.attrs");
                };
                sp.Children.Add(toggle);
                sp.Children.Add(table);
                if (Program.Demo && r.Ata) { table.Visibility = Visibility.Visible; toggle.Content = L.T("health.attrs.hide"); }
            }
            return card;
        }

        void AddMetric(UniformGrid grid, string labelKey, string value, Brush color)
        {
            StackPanel m = new StackPanel();
            m.Children.Add(Tb(L.T(labelKey), Res("Muted"), 11.5, false, false));
            TextBlock v = Tb(value, color, 18, true, false);
            v.Margin = new Thickness(0, 4, 0, 0);
            m.Children.Add(v);
            grid.Children.Add(m);
        }

        Grid AttrTable(HealthReport r)
        {
            Grid g = new Grid();
            g.Margin = new Thickness(0, 12, 0, 0);
            string[] heads = r.Ata
                ? new string[] { L.T("col.id"), L.T("col.name"), L.T("col.cur"), L.T("col.worst"), L.T("col.thr"), L.T("col.raw") }
                : new string[] { L.T("col.name"), L.T("col.value") };
            double[] widths = r.Ata ? new double[] { 34, 0, 62, 62, 62, 116 } : new double[] { 0, 190 };
            int nameCol = r.Ata ? 1 : 0;
            for (int c = 0; c < heads.Length; c++)
            {
                ColumnDefinition cd = new ColumnDefinition();
                if (widths[c] > 0) cd.Width = new GridLength(widths[c]);
                g.ColumnDefinitions.Add(cd);
            }
            Brush normal = new SolidColorBrush(Color.FromRgb(0xBE, 0xBB, 0xB2));
            for (int row = 0; row <= r.Attrs.Count; row++)
            {
                RowDefinition rd = new RowDefinition(); rd.Height = GridLength.Auto; g.RowDefinitions.Add(rd);
                HealthAttr a = row == 0 ? null : r.Attrs[row - 1];
                Brush color = a == null ? Res("Muted") : a.State == 2 ? Res("Danger") : a.State == 1 ? Res("Warn") : normal;
                for (int c = 0; c < heads.Length; c++)
                {
                    TextBlock cell = Tb(a == null ? heads[c] : a.Cells[c], color, a == null ? 11.5 : 12, false, a != null && c != nameCol);
                    cell.Margin = new Thickness(0, 3, 0, 3);
                    cell.TextTrimming = TextTrimming.CharacterEllipsis;
                    if (c > nameCol) cell.TextAlignment = TextAlignment.Right;
                    Grid.SetRow(cell, row); Grid.SetColumn(cell, c);
                    g.Children.Add(cell);
                }
            }
            return g;
        }

        /// <summary>Sample reports for documentation screenshots.</summary>
        static List<HealthReport> DemoHealth()
        {
            List<DiskInfo> disks = DemoDisks();
            List<HealthReport> list = new List<HealthReport>();

            HealthReport a = new HealthReport();
            a.Disk = disks[0]; a.Status = 0; a.Kind = "SSD"; a.Firmware = "4B2QJXD7";
            a.Temp = 41; a.Hours = 6210; a.Cycles = 1284; a.Life = 96; a.Written = 18400L << 30;
            a.Attrs.Add(Demo(0, L.T("nvme.spare"), "100 %"));
            a.Attrs.Add(Demo(0, L.T("nvme.used"), "4 %"));
            list.Add(a);

            HealthReport b = new HealthReport();
            b.Disk = disks[1]; b.Status = 1; b.Kind = "HDD"; b.Firmware = "01.01A01"; b.Ata = true;
            b.Temp = 36; b.Hours = 31544; b.Cycles = 2210;
            b.Notes.Add(L.F("health.note.realloc", 8)); b.Realloc = 8;
            string[][] rows =
            {
                new string[] { "01", "1", "200", "200", "51", "0" }, new string[] { "03", "3", "173", "170", "21", "4316" },
                new string[] { "05", "5", "199", "199", "140", "8" }, new string[] { "09", "9", "57", "57", "0", "31544" },
                new string[] { "0C", "12", "98", "98", "0", "2210" }, new string[] { "C2", "194", "114", "103", "0", "36 °C" },
                new string[] { "C5", "197", "200", "200", "0", "0" }, new string[] { "C6", "198", "200", "200", "0", "0" },
                new string[] { "C7", "199", "200", "200", "0", "0" },
            };
            foreach (string[] row in rows)
            {
                HealthAttr x = new HealthAttr();
                int id = int.Parse(row[1]);
                x.Cells = new string[] { row[0], DemoName(id), row[2], row[3], row[4], row[5] };
                x.State = id == 5 ? 1 : 0;
                b.Attrs.Add(x);
            }
            list.Add(b);

            HealthReport c = new HealthReport();
            c.Disk = disks[2]; c.Status = 0; c.Kind = "SSD"; c.Firmware = "2.01";
            c.Temp = 33; c.Hours = 1204; c.Cycles = 310;
            list.Add(c);

            foreach (HealthReport r in list) Health.ComputeScore(r);
            return list;
        }

        static string DemoName(int id)
        {
            string[][] names =
            {
                new string[] { "1", "Read Error Rate", "Частота ошибок чтения" }, new string[] { "3", "Spin-Up Time", "Время раскрутки" },
                new string[] { "5", "Reallocated Sectors Count", "Переназначенные секторы" }, new string[] { "9", "Power-On Hours", "Часы работы" },
                new string[] { "12", "Power Cycle Count", "Включения" }, new string[] { "194", "Temperature", "Температура" },
                new string[] { "197", "Current Pending Sector Count", "Нестабильные секторы" }, new string[] { "198", "Uncorrectable Sector Count", "Неисправимые секторы" },
                new string[] { "199", "UltraDMA CRC Error Count", "Ошибки CRC интерфейса" },
            };
            foreach (string[] n in names) if (n[0] == id.ToString()) return n[L.Ru ? 2 : 1];
            return "";
        }

        static HealthAttr Demo(int state, string name, string value)
        {
            HealthAttr a = new HealthAttr();
            a.Cells = new string[] { name, value }; a.State = state;
            return a;
        }

        void BrowseSource()
        {
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.Filter = L.T("filter.image");
            if (dlg.ShowDialog(Window) == true) { txtSrcFile.Text = dlg.FileName; UpdateImageInfo(); }
        }

        void BrowseTarget()
        {
            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
            dlg.Filter = L.T("filter.image");
            dlg.DefaultExt = ".ddup";
            DiskInfo d = listSrc.SelectedItem as DiskInfo;
            dlg.FileName = (d != null ? "disk" + d.Number + "-" : "disk-") + DateTime.Now.ToString("yyyy-MM-dd") + ".ddup";
            if (dlg.ShowDialog(Window) == true) txtDstFile.Text = dlg.FileName;
        }

        void UpdateImageInfo()
        {
            UpdateFit();
            string p = txtSrcFile.Text.Trim();
            txtImageInfo.Text = "";
            if (p.Length == 0 || !File.Exists(p)) return;
            try { txtImageInfo.Text = ImageInfo.Summary(p); }
            catch (Exception ex) { txtImageInfo.Text = ex.Message; }
        }

        void ShowError(string text)
        {
            txtError.Text = text;
            txtError.Visibility = Visibility.Visible;
        }

        void OnStart()
        {
            if (shrinking) return;
            txtError.Visibility = Visibility.Collapsed;
            // The Partitions page may still be reading the disks in the background: not alongside a job (extra reads of a failing source,
            // a short volume open colliding with the volume lock). The button simply tries again once the reads have ended.
            if (PartsReading) { ShowError(L.T("val.partsbusy")); return; }
            JobSpec s = new JobSpec();
            s.Mode = mode;
            s.Password = pwd1.Password;
            s.Compress = chkCompress.IsChecked == true;
            s.Vss = chkVss.IsChecked == true;
            s.Smart = chkSmart.IsChecked == true;
            s.Grow = chkGrow.IsChecked == true;
            s.VerifyWrite = chkVerifyWrite.IsChecked == true && (mode == JobMode.Restore || mode == JobMode.Clone);
            s.CheckFirst = chkCheckFirst.IsChecked == true && mode == JobMode.Restore;
            if (mode == JobMode.Backup || mode == JobMode.Clone)
            {
                int budget;
                if (!int.TryParse(txtRescueBudget.Text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out budget) || budget > 100000)
                {
                    ShowOptions(true);
                    ShowError(L.T("val.rescuebudget"));
                    return;
                }
                s.RescueBudget = budget;
            }
            DiskInfo src = listSrc.SelectedItem as DiskInfo;
            DiskInfo dst = listDst.SelectedItem as DiskInfo;
            string srcFile = txtSrcFile.Text.Trim(), dstFile = txtDstFile.Text.Trim();

            if (mode == JobMode.Backup || mode == JobMode.Clone)
            {
                if (src == null) { ShowError(L.T("val.srcdisk")); return; }
                s.Source = "disk:" + src.Number;
                s.SourceId = DiskIdentity.Of(src);      // the job refuses to start if the number now belongs to another disk
            }
            else
            {
                if (srcFile.Length == 0) { ShowError(L.T("val.srcfile")); return; }
                if (!File.Exists(srcFile)) { ShowError(L.T("val.nofile")); return; }
                s.Source = srcFile;
            }
            if (mode == JobMode.Backup)
            {
                if (dstFile.Length == 0) { ShowError(L.T("val.dstfile")); return; }
                if (pwd1.Password != pwd2.Password) { ShowError(L.T("val.pwdmatch")); return; }
                if (!dstFile.EndsWith(".ddup", StringComparison.OrdinalIgnoreCase)) dstFile += ".ddup";
                s.Target = dstFile;
            }
            if (mode == JobMode.Restore || mode == JobMode.Clone)
            {
                if (dst == null) { ShowError(L.T("val.dstdisk")); return; }
                if (src != null && mode == JobMode.Clone && src.Number == dst.Number) { ShowError(L.T("err.same")); return; }
                s.Target = "disk:" + dst.Number;
                s.TargetId = DiskIdentity.Of(dst);      // the disk shown in the confirmation; checked again on the opened disk
                // T-S01: a target that is too small is refused here already, with the reason the size line shows
                if (lastFit != null && lastFit.Outcome == ShrinkOutcome.Refused && lastFitKey == FitKey(src, srcFile, dst)) { ShowError(lastFit.Message); return; }
                if (mode == JobMode.Clone && !Program.Demo) { BeginClone(s, dst); return; }
                AskErase(s, dst);
                return;
            }
            if (mode == JobMode.Backup) { BeginBackup(s, src); return; }
            StartJob(s);
        }

        /// <summary>The usual question before a disk is overwritten.</summary>
        void AskErase(JobSpec s, DiskInfo dst)
        {
            pending = s;
            txtConfirmTitle.Text = L.F("confirm.title", dst.Number);
            txtConfirmBody.Text = L.F("confirm.body", dst.Title, dst.Subtitle);
            // T-S01: the target is smaller than the source: say which volumes become smaller
            if (lastFit != null && lastFit.Outcome == ShrinkOutcome.Shrink && lastFitKey == FitKey(listSrc.SelectedItem as DiskInfo, txtSrcFile.Text.Trim(), dst))
                foreach (PlacedPart x in lastFit.ShrunkParts)
                    txtConfirmBody.Text += "\r\n\r\n" + L.F("confirm.shrink", x.P.Short, Fmt.Size(x.P.Length), Fmt.Size(x.NewLength));
            chkConfirm.Visibility = Visibility.Visible;
            chkConfirm.Content = L.T("confirm.check");
            btnConfirmOk.Content = L.T("confirm.ok");
            btnConfirmOk.Background = (Brush)Window.FindResource("Danger");
            chkConfirm.IsChecked = false;
            btnConfirmOk.IsEnabled = false;
            overlay.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// T25, clone: before anything is written, asks (off the UI thread, read-only) whether an unfinished rescue copy of this source to this
        /// target exists. Yes and it can be continued: the question "continue?"; otherwise the usual erase confirmation, unchanged.
        /// </summary>
        void BeginClone(JobSpec s, DiskInfo dst)
        {
            int request = ++resumeRequest;
            btnStart.IsEnabled = false;
            btnStart.Content = L.T("resume.checking");
            startWait = true;
            btnUpdate.IsEnabled = false;
            SetNavEnabled(false);
            Task<ResumeCheck> t = Task.Factory.StartNew<ResumeCheck>(delegate { return RescueSession.ProbeClone(s); });
            t.ContinueWith(delegate(Task<ResumeCheck> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    startWait = false;
                    btnUpdate.IsEnabled = !running;
                    btnStart.IsEnabled = !updating;
                    btnStart.Content = L.T("btn.start." + mode.ToString().ToLowerInvariant());
                    SetNavEnabled(!running && !updating);
                    if (request != resumeRequest || running) return;
                    ResumeCheck rc = done.Status == TaskStatus.RanToCompletion ? done.Result : null;
                    if (rc != null && rc.Ok) AskResume(s, dst, rc);
                    else AskErase(s, dst);
                }));
            });
        }

        /// <summary>The question about an unfinished copy. Unchanged source: Continue (default) / Start over / Cancel. Changed source: Start over (default) / Continue anyway / Cancel.</summary>
        void AskResume(JobSpec s, DiskInfo dst, ResumeCheck rc)
        {
            string done = Fmt.Size(rc.Done), left = Fmt.Size(rc.Left);
            if (!rc.SourceChanged)
                ShowResume(L.T("resume.title"), L.F("resume.body", done, left),
                           L.T("resume.restart"), delegate { CloseResume(); AskErase(s, dst); },
                           L.T("resume.continue"), delegate { CloseResume(); s.Resume = true; s.ResumeChanged = false; StartJob(s); });
            else
            {
                string body = L.F("resume.changed.body", done, left);
                if (rc.Session != null && rc.Session.Snapshots) body += " " + L.T("resume.changed.snap");
                body += "\n\n" + L.T("resume.changed.safe");
                ShowResume(L.T("resume.changed.title"), body,
                           L.T("resume.anyway"), delegate { CloseResume(); s.Resume = true; s.ResumeChanged = true; StartJob(s); },
                           L.T("resume.restart"), delegate { CloseResume(); AskErase(s, dst); });
            }
        }

        void ShowResume(string title, string body, string altText, Action alt, string mainText, Action main)
        {
            txtResumeTitle.Text = title;
            txtResumeBody.Text = body;
            btnResumeCancel.Content = L.T("btn.cancel");
            btnResumeAlt.Content = altText; btnResumeMain.Content = mainText;
            resumeAlt = alt; resumeMain = main;
            resumeOverlay.Visibility = Visibility.Visible;
            btnResumeMain.Focus();
        }

        void CloseResume()
        {
            resumeOverlay.Visibility = Visibility.Collapsed;
            resumeAlt = null; resumeMain = null;
        }

        // Size estimates by source disk and options, until the disk list is refreshed. The sampling reads the disk, so it runs once.
        readonly Dictionary<string, Task<Space.SizeEstimate>> estimates = new Dictionary<string, Task<Space.SizeEstimate>>();

        Task<Space.SizeEstimate> GetEstimate(DiskInfo src, bool vss, bool smart)
        {
            string key = src.Number + "|" + vss + "|" + (vss && smart);
            Task<Space.SizeEstimate> t;
            if (estimates.TryGetValue(key, out t)) return t;
            if (Program.Demo)
            {
                Space.SizeEstimate demo = new Space.SizeEstimate();
                demo.Used = 368L << 30; demo.Compressed = 210L << 30; demo.Samples = 96;
                t = Task.Factory.StartNew<Space.SizeEstimate>(delegate { return demo; });
            }
            else t = Task.Factory.StartNew<Space.SizeEstimate>(delegate { return Space.Estimate(src, vss, vss && smart, 4000); });
            estimates[key] = t;
            return t;
        }

        /// <summary>Backup: waits for the size estimate (without freezing the window), checks the space, then starts or asks.</summary>
        void BeginBackup(JobSpec s, DiskInfo src)
        {
            Task<Space.SizeEstimate> t = GetEstimate(src, s.Vss, s.Smart);
            if (t.IsCompleted) { if (CheckSpace(s, src, t.Status == TaskStatus.RanToCompletion ? t.Result : null)) StartJob(s); return; }
            btnStart.IsEnabled = false;
            startWait = true;
            btnUpdate.IsEnabled = false;
            t.ContinueWith(delegate(Task<Space.SizeEstimate> done)
            {
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    startWait = false;
                    btnUpdate.IsEnabled = !running;
                    btnStart.IsEnabled = !updating;
                    if (CheckSpace(s, src, done.Status == TaskStatus.RanToCompletion ? done.Result : null)) StartJob(s);
                }));
            });
        }

        /// <summary>
        /// Compares the expected image size with the free space of the target. Returns true when the job may start now; false when the
        /// start is refused (an error is shown) or waits for the user's answer in the overlay (the job starts from there).
        /// </summary>
        bool CheckSpace(JobSpec s, DiskInfo src, Space.SizeEstimate e)
        {
            long need = e != null ? e.Expected(s.Compress) : -1, free = 0;
            string drive = "";
            bool known = need >= 0 && Space.FreeFor(s.Target, out free, out drive);
            bool low = known && free < need;
            // T24: a source with bad health may need the temporary file of rescue mode too; the job can go without it, so this only asks.
            long side = src != null ? Space.RescueSide(e, src.Number, null) : 0;
            bool lowSide = known && !low && side > 0 && free < need + side;
            bool onSource = src != null && Space.IsOnDisk(src, s.Target);
            if (low && !s.Compress)
            {
                ShowError(L.F("val.nospace", Fmt.Size(need), drive, Fmt.Size(free)));
                return false;
            }
            if (!low && !lowSide && !onSource) return true;
            if (!known) drive = Path.GetPathRoot(Path.GetFullPath(s.Target)).TrimEnd('\\');
            string body = "";
            if (low) body = L.F("space.body", Fmt.Size(need), drive, Fmt.Size(free));
            if (lowSide) { body = L.F("space.rescue", Fmt.Size(side), drive, Fmt.Size(free)); low = true; }
            if (onSource) body += (body.Length > 0 ? "\n\n" : "") + L.F("space.onsource", drive);
            pending = s;
            txtConfirmTitle.Text = L.T(low ? "space.title" : "space.title.src");
            txtConfirmBody.Text = body;
            chkConfirm.Visibility = Visibility.Collapsed;
            btnConfirmOk.Content = L.T("space.ok");
            btnConfirmOk.Background = (Brush)Window.FindResource("Accent");
            btnConfirmOk.IsEnabled = true;
            overlay.Visibility = Visibility.Visible;
            return false;
        }

        // T-S01: the line under the target disk (clone, restore) when it is smaller than the source: the data, the smallest target that
        // holds it without moving data, and the volumes that become smaller; or why it does not fit. An estimate from the live disk (or
        // the image's layout record); the job checks again on its snapshot.
        int fitRequest;
        ShrinkPlan lastFit;
        string lastFitKey = "";

        string FitKey(DiskInfo src, string image, DiskInfo dst)
        {
            if (dst == null) return "";
            return mode + "|" + (mode == JobMode.Clone ? (src != null ? src.Number.ToString() : "") : image) + "|" + dst.Number + "|" + dst.Size;
        }

        void UpdateFit()
        {
            if (txtFit == null) return;
            int request = ++fitRequest;
            lastFit = null; lastFitKey = "";
            HideShrink();
            DiskInfo src = listSrc.SelectedItem as DiskInfo, dst = listDst.SelectedItem as DiskInfo;
            string image = txtSrcFile.Text.Trim(), password = pwd1.Password;
            bool clone = mode == JobMode.Clone, demo = Program.Demo;
            if ((mode != JobMode.Clone && mode != JobMode.Restore) || dst == null || (clone && (src == null || src.Number == dst.Number)) || (!clone && image.Length == 0))
            {
                txtFit.Visibility = Visibility.Collapsed;
                return;
            }
            string key = FitKey(src, image, dst);
            long size = dst.Size;
            if (clone && size >= src.Size) { txtFit.Visibility = Visibility.Collapsed; return; }
            txtFit.Text = L.T("fit.estimating");
            txtFit.Foreground = (Brush)Window.FindResource("Muted");
            txtFit.Visibility = Visibility.Visible;
            Task.Factory.StartNew<ShrinkPlan>(delegate
            {
                if (demo) return clone ? DemoFit(size) : null;
                if (clone) return FitCheck.ForDisk(src, size);
                if (!File.Exists(image)) return null;
                long full = FitCheck.ImageSize(image);
                if (full <= 0 || size >= full) return null;
                long imageSize;
                string meta;
                try { meta = FitCheck.ImageMeta(image, password, System.Threading.CancellationToken.None, out imageSize); }
                catch (Exception) { return null; }      // wrong or missing password: the job tells
                return ShrinkPlanner.ForImage(meta ?? "", imageSize, size);
            }).ContinueWith(delegate(Task<ShrinkPlan> t)
            {
                ShrinkPlan p = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                Window.Dispatcher.BeginInvoke(new Action(delegate { if (request == fitRequest) ShowFit(p, key); }));
            });
        }

        void ShowFit(ShrinkPlan p, string key)
        {
            if (p == null || p.Outcome == ShrinkOutcome.Full) { txtFit.Visibility = Visibility.Collapsed; ShrinkText(key, ""); return; }
            lastFit = p; lastFitKey = key;
            string text = p.Case == "noinfo" ? p.Message : p.SizeLine();
            if (p.Outcome == ShrinkOutcome.Refused)
            {
                if (p.Case != "noinfo") text += "\r\n" + p.Message;
                txtFit.Foreground = (Brush)Window.FindResource("Danger");
            }
            else
            {
                foreach (PlacedPart x in p.ShrunkParts) text += L.F("fit.shrink", x.P.Short, Fmt.Size(x.NewLength));
                txtFit.Foreground = (Brush)Window.FindResource("Muted");
            }
            txtFit.Text = text;
            txtFit.Visibility = Visibility.Visible;
            OfferShrink(p, key);
        }

        /// <summary>Screenshots: demo disk 0 (1 TB, C: with 368 GB of data) to the 466 GB demo stick. "shrinkmove": its data reaches 700 GB.</summary>
        static ShrinkPlan DemoFit(long targetSize)
        {
            long size = 1000204886016L, MiB = 1L << 20, GiB = 1L << 30;
            ShrinkSource s = new ShrinkSource();
            s.DiskSize = size; s.Style = TableStyle.Gpt; s.GptEntryBytes = 128 * 128;
            long recStart = ((size / 512 - 34) * 512) / MiB * MiB - 750 * MiB;
            string[] kinds = { "FAT32", "MSR", "NTFS", "NTFS" };
            long[] starts = { MiB, 101 * MiB, 117 * MiB, recStart };
            long[] lens = { 100 * MiB, 16 * MiB, recStart - 117 * MiB, 750 * MiB };
            long[] used = { 0, 0, 368 * GiB, 600 * MiB };
            long[] last = { 0, 0, (Program.DemoFit == "shrink" ? 380 : 700) * GiB, 700 * MiB };
            for (int i = 0; i < 4; i++)
            {
                SrcPart p = new SrcPart();
                p.Index = i + 1; p.Slot = i; p.Start = starts[i]; p.Length = lens[i]; p.Kind = kinds[i];
                if (kinds[i] == "NTFS")
                {
                    p.Ntfs = true; p.Bps = 512; p.Cs = 4096; p.Clusters = (lens[i] / 512 - 1) * 512 / 4096;
                    p.Used = used[i] / 4096; p.LastUsed = last[i] / 4096 - 1;
                }
                else p.Refusal = "notntfs";
                if (i == 2) p.Name = "C:";
                s.Parts.Add(p);
            }
            return ShrinkPlanner.Plan(s, targetSize);
        }

        /// <summary>The line under the image file: the data, the expected image size and the free space of the drive it goes to.</summary>
        void UpdateSpace()
        {
            DiskInfo src = listSrc.SelectedItem as DiskInfo;
            if (mode != JobMode.Backup || src == null) { txtSpace.Visibility = Visibility.Collapsed; return; }
            int request = ++spaceRequest;
            bool vss = chkVss.IsChecked == true, smart = chkSmart.IsChecked == true, compress = chkCompress.IsChecked == true, demo = Program.Demo;
            string target = txtDstFile.Text.Trim();
            Task<Space.SizeEstimate> t = GetEstimate(src, vss, smart);
            if (!t.IsCompleted)
            {
                txtSpace.Text = L.T("space.estimating");
                txtSpace.Foreground = (Brush)Window.FindResource("Muted");
                txtSpace.Visibility = Visibility.Visible;
            }
            t.ContinueWith(delegate(Task<Space.SizeEstimate> done)
            {
                if (done.Status != TaskStatus.RanToCompletion || done.Result == null) return;
                long free = -1;      // off the UI thread: a sleeping disk or a network share can take seconds to answer
                string drive;
                if (target.Length > 0 && !Space.FreeFor(target, out free, out drive)) free = -1;
                if (demo && target.Length > 0) free = 83600000000L;      // sample value for documentation screenshots
                Space.SizeEstimate e = done.Result;
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (request == spaceRequest && mode == JobMode.Backup) ShowSpace(e, compress, free, target, demo ? 0 : Space.RescueSide(e, src.Number, null));
                }));
            });
        }

        /// <summary>side (T24): what rescue mode may need besides the image (bad health only, else 0).</summary>
        void ShowSpace(Space.SizeEstimate e, bool compress, long free, string target, long side)
        {
            string drive = "";
            try { if (target.Length > 0) drive = Path.GetPathRoot(Path.GetFullPath(target)).TrimEnd('\\'); } catch (Exception) { }
            bool withFree = free >= 0 && drive.Length > 0;
            long expected = e.Expected(compress);
            string text;
            if (compress && e.Compressed >= 0)
                text = withFree ? L.F("space.line.comp.free", Fmt.Size(e.Used), Fmt.Size(expected), drive, Fmt.Size(free)) : L.F("space.line.comp", Fmt.Size(e.Used), Fmt.Size(expected));
            else
                text = withFree ? L.F("space.line.free", Fmt.Size(e.Used), drive, Fmt.Size(free)) : L.F("space.line", Fmt.Size(e.Used));
            bool bad = withFree && free < expected, mild = withFree && (free < e.Used || free < expected + side);
            if (side > 0) text += L.F("space.line.rescue", Fmt.Size(side));
            if (bad) text += L.T("space.warn");
            txtSpace.Text = text;
            txtSpace.Foreground = (Brush)Window.FindResource(bad ? "Danger" : mild ? "Warn" : "Muted");
            txtSpace.Visibility = Visibility.Visible;
        }

        void SetNavEnabled(bool on)
        {
            navBackup.IsEnabled = on; navRestore.IsEnabled = on; navClone.IsEnabled = on; navVerify.IsEnabled = on; navHealth.IsEnabled = on; navParts.IsEnabled = on; navUsb.IsEnabled = on;
            btnLang.IsEnabled = on;
        }

        void StartJob(JobSpec spec)
        {
            if (updating || running || usbRunning || shrinking) return;        // an update is being installed (or a job or a boot stick job is already running): never start in between
            shrinkNote = ""; shrinkNoteKey = "";
            setupPanel.Visibility = Visibility.Collapsed;
            runPanel.Visibility = Visibility.Visible;
            SetNavEnabled(false);
            txtRunTitle.Text = L.T("run." + spec.Mode.ToString().ToLowerInvariant());
            btnUpdate.IsEnabled = false;
            soundTimer.Stop();
            if (chkSound.IsChecked == true && !Program.Demo) Sounds.PlayStart();
            ShowToggles(spec.Mode);
            txtRunStatus.Text = L.T("run.preparing");
            txtRunStatus.Foreground = (Brush)Window.FindResource("Muted");
            progress.Foreground = (Brush)Window.FindResource("Accent");
            progress.Value = 0;
            txtPercent.Text = "0%";
            txtStats.Text = "";
            txtLog.Clear();
            ShowDetails(false);
            runSpec = spec;
            verifyBox.Visibility = Visibility.Collapsed;
            HideReport();
            runCard.Visibility = txtRunStatus.Visibility = progressRow.Visibility = txtStats.Visibility = Visibility.Visible;
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Indeterminate, 0);
            if (awake != null) awake.Dispose();
            awake = new KeepAwake();
            PrepareVisual(spec);
            btnCancel.Content = L.T("btn.stop");
            btnCancel.IsEnabled = true;
            samples.Clear();
            lastPhase = 0; lastStage = 0; phase0Done = 0; phase0Total = 0; rescueFraction = 0; lostView = false;
            txtRescue.Visibility = Visibility.Collapsed;

            cts = new CancellationTokenSource();
            ctx = new JobContext();
            ctx.Cancel = cts.Token;
            ctx.Log = DiagLog.Tee(delegate(string line) { logQueue.Enqueue(line); });      // lines of the window log also go to the diagnostic log, marked [shown]
            if (!Program.Demo) DiagLog.BeginJob(spec, ctx, chkShutdown.IsChecked == true, "window");
            started = DateTime.UtcNow;
            running = true;
            JobContext c = ctx;
            task = Task.Factory.StartNew(delegate { Jobs.Run(spec, c); }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            timer.Start();
        }

        const string IconDisk = "M4,5 h16 a2,2 0 0 1 2,2 v10 a2,2 0 0 1 -2,2 h-16 a2,2 0 0 1 -2,-2 v-10 a2,2 0 0 1 2,-2 z M2,13 h20 M17.5,16 h0.5 M6,16 h5";
        const string IconFile = "M6,2 h8 l5,5 v13 a2,2 0 0 1 -2,2 h-11 a2,2 0 0 1 -2,-2 v-16 a2,2 0 0 1 2,-2 z M14,2 v5 h5 M8,13 h8 M8,17 h5";
        const string IconCheck = "M12,2 a10,10 0 1 0 0.01,0 z M7.5,12.5 l3,3 l6,-6.5";

        /// <summary>Shows the end-of-job switches mirroring the setup options; shutdown does not apply to an image check.</summary>
        void ShowToggles(JobMode mode)
        {
            tglSound.IsChecked = chkSound.IsChecked;
            tglShutdown.IsChecked = chkShutdown.IsChecked;
            tglShutdown.Visibility = mode == JobMode.Verify ? Visibility.Collapsed : Visibility.Visible;
            runToggles.Visibility = Visibility.Visible;
        }

        void ShowDetails(bool on)
        {
            logBox.Visibility = Vis(on);
            if (lostView) runCard.Visibility = Vis(!on);
            btnDetails.Content = L.T(on ? "btn.details.hide" : "btn.details");
            if (on) txtLog.ScrollToEnd();
        }

        void SetTile(string endpoint, System.Windows.Shapes.Path icon, TextBlock name, TextBlock sub)
        {
            if (endpoint == null)
            {
                icon.Data = Geometry.Parse(IconCheck);
                name.Text = L.T("tile.verify"); sub.Text = "";
            }
            else if (Jobs.IsDisk(endpoint))
            {
                icon.Data = Geometry.Parse(IconDisk);
                name.Text = L.T("disk") + " " + endpoint.Substring(5);
                sub.Text = "";
                System.Collections.IEnumerable disks = listSrc.ItemsSource;
                if (disks != null)
                    foreach (DiskInfo d in disks)
                        if ("disk:" + d.Number == endpoint) sub.Text = Fmt.Size(d.Size);
            }
            else
            {
                icon.Data = Geometry.Parse(IconFile);
                name.Text = Path.GetFileName(endpoint);
                name.ToolTip = endpoint;
                sub.Text = "";
                try { if (File.Exists(endpoint)) sub.Text = Fmt.Size(new FileInfo(endpoint).Length); } catch (Exception) { }
            }
        }

        /// <summary>Sets up the source and target tiles, the flow between them and the empty disk map.</summary>
        void PrepareVisual(JobSpec spec)
        {
            Brush text = (Brush)Window.FindResource("Text"), line = (Brush)Window.FindResource("Line");
            SetTile(spec.Source, iconSrc, txtSrcName, txtSrcSub);
            SetTile(spec.Mode == JobMode.Verify ? null : spec.Target, iconDst, txtDstName, txtDstSub);
            iconSrc.Stroke = text; iconDst.Stroke = text;
            tileSrcBox.BorderBrush = line; tileDstBox.BorderBrush = line;
            Brush empty = new SolidColorBrush(Color.FromRgb(0x2C, 0x2B, 0x29));
            foreach (Border cell in map.Children)
            {
                cell.BeginAnimation(UIElement.OpacityProperty, null);
                cell.Opacity = 1;
                cell.Background = empty;
            }
            // The backup writes <image>.partial and renames it at the end; the tile shows how far that file has grown.
            growingFile = spec.Mode == JobMode.Backup ? Engine.PartialPath(spec.Target) : null;
            if (growingFile != null) txtDstSub.Text = "";       // not the size of an older image of the same name
            mapFilled = -1;
            flowActive = false;
            BuildFlow();
        }

        /// <summary>Blocks travelling from the source to the target while data is being copied.</summary>
        void BuildFlow()
        {
            flow.Children.Clear();
            double w = flow.ActualWidth;
            if (w < 20) return;
            for (double x = 6; x < w - 6; x += 12)
            {
                System.Windows.Shapes.Ellipse dot = new System.Windows.Shapes.Ellipse();
                dot.Width = 2; dot.Height = 2; dot.Fill = (Brush)Window.FindResource("Line");
                Canvas.SetLeft(dot, x); Canvas.SetTop(dot, 37);
                flow.Children.Add(dot);
            }
            if (!flowActive) return;
            Brush accent = (Brush)Window.FindResource("Accent");
            double[] sizes = { 12, 8, 10, 7, 12, 9, 8, 11 };
            double[] lanes = { 0, -11, 9, -4, 0, 12, -9, 5 };
            double seconds = Math.Max(1.6, w / 150.0);
            for (int i = 0; i < sizes.Length; i++)
            {
                System.Windows.Shapes.Rectangle r = new System.Windows.Shapes.Rectangle();
                r.Width = sizes[i]; r.Height = sizes[i]; r.RadiusX = 3; r.RadiusY = 3;
                r.Fill = accent; r.Opacity = 0;
                Canvas.SetTop(r, 38 - sizes[i] / 2 + lanes[i]);
                TimeSpan begin = TimeSpan.FromSeconds(seconds * i / sizes.Length);
                DoubleAnimation move = new DoubleAnimation(-14, w + 2, TimeSpan.FromSeconds(seconds));
                move.RepeatBehavior = RepeatBehavior.Forever; move.BeginTime = begin;
                CubicEase ease = new CubicEase(); ease.EasingMode = EasingMode.EaseInOut;
                move.EasingFunction = ease;
                DoubleAnimationUsingKeyFrames fade = new DoubleAnimationUsingKeyFrames();
                fade.Duration = TimeSpan.FromSeconds(seconds); fade.RepeatBehavior = RepeatBehavior.Forever; fade.BeginTime = begin;
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(i % 2 == 0 ? 1 : 0.55, KeyTime.FromPercent(0.2)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(i % 2 == 0 ? 1 : 0.55, KeyTime.FromPercent(0.8)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                flow.Children.Add(r);
                r.BeginAnimation(Canvas.LeftProperty, move);
                r.BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        /// <summary>Fills the disk map up to the given fraction; the cell being copied pulses.</summary>
        void UpdateMap(double fraction, bool pulse)
        {
            int filled = Math.Min(MapCells, (int)(fraction * MapCells));
            if (filled == mapFilled) return;
            Brush accent = (Brush)Window.FindResource("Accent");
            for (int i = Math.Max(0, mapFilled); i <= filled && i < MapCells; i++)
            {
                Border cell = (Border)map.Children[i];
                cell.BeginAnimation(UIElement.OpacityProperty, null);
                cell.Opacity = 1;
                cell.Background = accent;
                if (i == filled && pulse)
                {
                    DoubleAnimation blink = new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.7));
                    blink.AutoReverse = true; blink.RepeatBehavior = RepeatBehavior.Forever;
                    cell.BeginAnimation(UIElement.OpacityProperty, blink);
                }
            }
            mapFilled = filled;
        }

        void DrainLog()
        {
            string line;
            StringBuilder sb = null;
            while (logQueue.TryDequeue(out line))
            {
                if (sb == null) sb = new StringBuilder();
                sb.Append(line).Append("\r\n");
            }
            if (sb != null) { txtLog.AppendText(sb.ToString()); txtLog.ScrollToEnd(); }
        }

        void OnTick()
        {
            DrainLog();
            int phase = ctx.Phase;
            long done = ctx.Done, total = ctx.Total;
            DateTime now = DateTime.UtcNow;
            int stage = ctx.Stage;
            if (stage != lastStage)
            {
                // Restore with a check first: the bar runs twice. Say which pass it is, and drop the first pass's speed samples.
                lastStage = stage;
                samples.Clear();
                if (stage > 0 && !task.IsCompleted) txtRunStatus.Text = L.T(stage == 1 ? "run.stage1" : "run.stage2");
            }
            if (phase == 1 && lastPhase == 0)
            {
                // Reading the target back: the counters restart from zero. Forget the copy's speed samples, keep the map full and the flow running.
                lastPhase = 1;
                samples.Clear();
                UpdateMap(1, false);
                if (!flowActive && !task.IsCompleted) { flowActive = true; BuildFlow(); }
                if (!task.IsCompleted) txtRunStatus.Text = L.T("run.verifying");
                // Phase is set a moment before the counters restart; do not show the last copy values as read-back progress.
                if (done == phase0Done && total == phase0Total) done = 0;
            }
            else if (phase == 0) { phase0Done = done; phase0Total = total; }
            // T25: rescue mode. Done/Total of the engine is the share of the disk that is settled (copied, free or given up), which only grows;
            // the bar keeps the largest share it showed anyway. Speed and time left mean nothing while damaged areas are being read again.
            int rescueStep = ctx.RescueStep;
            bool inRescue = rescueStep > 0 && phase == 0;
            if (rescueStep > 0 && !task.IsCompleted)
            {
                if (phase == 0)
                {
                    string label = L.T("run.rescue." + rescueStep);
                    if (txtRunStatus.Text != label) txtRunStatus.Text = label;
                }
                txtRescue.Foreground = Res("Warn");
                txtRescue.Text = L.F("run.rescue.damage", Fmt.Size(ctx.RescueUnreadBytes), ctx.RescueUnreadAreas);
                txtRescue.Visibility = Visibility.Visible;
            }
            if (total > 0)
            {
                double f = Math.Min(1.0, (double)done / total);
                if (inRescue) { f = Math.Max(f, rescueFraction); rescueFraction = f; done = (long)(f * total); }
                progress.Value = f * 1000;
                txtPercent.Text = (f * 100).ToString("0.0") + "%";
                if (done > 0 && !task.IsCompleted) SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Normal, f);
                if (!flowActive && done > 0 && !task.IsCompleted) { flowActive = true; BuildFlow(); }
                if (phase == 0) UpdateMap(f, true);
                if (growingFile != null)
                {
                    try { FileInfo fi = new FileInfo(growingFile); if (fi.Exists) txtDstSub.Text = Fmt.Size(fi.Length); } catch (Exception) { }
                }
                if (phase == 0 && !task.IsCompleted && done > 0 && txtRunStatus.Text == L.T("run.preparing")) txtRunStatus.Text = L.T("run.working");

                samples.Enqueue(new KeyValuePair<DateTime, long>(now, done));
                while (samples.Count > 2 && (now - samples.Peek().Key).TotalSeconds > 8) samples.Dequeue();
                KeyValuePair<DateTime, long> first = samples.Peek();
                double secs = (now - first.Key).TotalSeconds;
                double speed = secs > 0.5 ? (done - first.Value) / secs : 0;
                if (speed > 0 && done < total && !inRescue)
                    txtStats.Text = L.F("run.stats", Fmt.Size(done), Fmt.Size(total), Fmt.Size((long)speed), Fmt.Time(TimeSpan.FromSeconds((total - done) / speed)));
                else
                    txtStats.Text = L.F("run.elapsed", Fmt.Size(done), Fmt.Size(total), Fmt.Time(now - started));
            }
            if (task.IsCompleted) Finish();
        }

        void Finish()
        {
            timer.Stop();
            running = false;
            RawDevice.CancelToken = CancellationToken.None;
            if (awake != null) { awake.Dispose(); awake = null; }
            Exception err = task.Exception != null ? task.Exception.GetBaseException() : null;
            bool cancelled = task.IsCanceled || err is OperationCanceledException;
            bool warned = !cancelled && err == null && ctx != null && (ctx.Warnings.Count > 0 || ctx.DataLost);
            bool lost = !cancelled && err == null && ctx != null && ctx.DataLost;       // T25: data lost, or the copy may be inconsistent
            string endName = lost ? "Danger" : warned ? "Warn" : "Good";
            DiagLog.EndJob(cancelled ? null : err, cancelled, ctx);
            Stats.JobEnded(runSpec, ctx, err, cancelled);       // T27: one anonymous event per job (nothing unless statistics are on)
            if (cancelled)
            {
                SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.None, 0);
                bool inReadBack = ctx != null && ctx.Phase == 1;
                txtRunStatus.Text = L.T("run.cancelled") + (inReadBack ? ". " + L.T("run.cancelled.verify") : "");
                logQueue.Enqueue(L.T("log.cancelled"));
                if (inReadBack) logQueue.Enqueue(L.T("run.cancelled.verify"));
            }
            else if (err != null)
            {
                // A red bar needs some length to be seen at all.
                SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Error, Math.Max(0.1, taskbar.ProgressValue));
                txtRunStatus.Text = L.T("run.failed") + ": " + err.Message;
                txtRunStatus.Foreground = (Brush)Window.FindResource("Danger");
                progress.Foreground = (Brush)Window.FindResource("Danger");
                logQueue.Enqueue(L.F("log.error", err.Message));
            }
            else
            {
                // Finished, but something was not copied as it should have been (zeros for unreadable sectors, a volume read live...):
                // not the plain green "done"; the details open with the warnings listed at the end.
                string ending = endName;
                SetTaskbar(lost ? System.Windows.Shell.TaskbarItemProgressState.Error : warned ? System.Windows.Shell.TaskbarItemProgressState.Paused : System.Windows.Shell.TaskbarItemProgressState.Normal, 1);   // stays full until the user presses Back
                string title = lost ? (ctx.Rescue.HasLoss ? "run.dataloss" : "run.inconsistent") : warned ? "run.donewarn" : "run.done";
                txtRunStatus.Text = L.T(title) + "  ·  " + Fmt.Time(DateTime.UtcNow - started);
                txtRunStatus.Foreground = (Brush)Window.FindResource(ending);
                progress.Foreground = (Brush)Window.FindResource(ending);
                if (lost && ctx.Rescue.HasLoss)
                {
                    txtRescue.Text = L.F(runSpec != null && runSpec.Mode == JobMode.Backup ? "run.rescue.lost.image" : "run.rescue.lost", Fmt.Size(ctx.Rescue.Lost), ctx.Rescue.Areas);
                    txtRescue.Foreground = Res("Danger");
                    txtRescue.Visibility = Visibility.Visible;
                }
                else txtRescue.Visibility = Visibility.Collapsed;
                progress.Value = 1000;
                txtPercent.Text = "100%";
                if (warned) foreach (string line in ctx.WarningSummary()) logQueue.Enqueue(line);
            }
            if (growingFile != null && err == null && !cancelled)
            {
                try { FileInfo fi = new FileInfo(runSpec.Target); if (fi.Exists) txtDstSub.Text = Fmt.Size(fi.Length); } catch (Exception) { }
            }
            growingFile = null;
            runToggles.Visibility = Visibility.Collapsed;       // the choice is final once the job has ended
            flowActive = false;
            BuildFlow();
            bool good = !cancelled && err == null;
            Brush end = (Brush)Window.FindResource(good ? endName : err != null ? "Danger" : "Muted");
            if (good) UpdateMap(1, false);
            else if (mapFilled >= 0 && mapFilled < MapCells) { Border cur = (Border)map.Children[mapFilled]; cur.BeginAnimation(UIElement.OpacityProperty, null); cur.Background = end; }
            if (good) foreach (Border cell in map.Children) cell.Background = end;
            tileDstBox.BorderBrush = end;
            iconDst.Stroke = end;
            DrainLog();
            if (lost) lostView = true;
            if (warned) ShowDetails(true);
            if (lost) ShowLogButton();
            if (err != null && !cancelled) { ShowLogButton(); OfferReport(err); }
            if (runSpec != null && runSpec.Mode == JobMode.Verify && !cancelled)
            {
                if (err == null)
                {
                    long fileLen = 0;
                    try { fileLen = new FileInfo(runSpec.Source).Length; } catch (Exception) { }
                    ShowVerifyResult(true, L.T("verify.ok"), L.F("verify.ok.line", Fmt.Size(ctx.Total), Fmt.Size(fileLen), Fmt.Time(DateTime.UtcNow - started)));
                }
                else
                {
                    // Damage is told apart from "could not even open it": wrong password, not an image, a newer format, a locked file.
                    string m = err.Message;
                    bool cantOpen = !(err is ImageException) || m == L.T("err.password") || m == L.T("err.needpassword") || m == L.T("err.notimage") || m == L.T("err.version");
                    ShowVerifyResult(false, L.T(cantOpen ? "verify.cantopen" : "verify.bad"), m);
                }
            }
            btnCancel.Content = L.T("btn.back");
            btnCancel.IsEnabled = true;
            cts.Dispose();
            cts = null;
            bool shutNow = good && !warned && chkShutdown.IsChecked == true && !Program.Demo && runSpec.Mode != JobMode.Verify;     // the option is hidden for verification
            if (good && chkSound.IsChecked == true && !Program.Demo && !shutNow)
            {
                Sounds.PlayDone();
                if (!Window.IsActive) soundTimer.Start();
            }
            if (good && warned && chkShutdown.IsChecked == true && !Program.Demo && runSpec.Mode != JobMode.Verify)
            {
                // The result has to be read before the computer goes away: the warnings stay on screen.
                logQueue.Enqueue(L.T("log.noshutdown.warn"));
                DrainLog();
            }
            else if (shutNow)
            {
                // Only after a successful run, so an error stays on screen. No countdown and nothing tied to the window: the first signal
                // (if the sound is on) plays to its end on its own thread, then the shutdown starts, whether the window is in front or not.
                // The diagnostic log was closed (flushed) by EndJob above.
                txtRunStatus.Text = txtRunStatus.Text + "  ·  " + L.T("run.shutdownnow");
                ShutDownAfterSignal(chkSound.IsChecked == true);
            }
        }

        /// <summary>Plays the finish signal to its end (at most a few seconds) and starts the Windows shutdown; on a thread of its own, not the window's.</summary>
        static void ShutDownAfterSignal(bool sound)
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate()
            {
                try
                {
                    if (sound)
                    {
                        System.Threading.Thread snd = new System.Threading.Thread(delegate() { Sounds.PlayDoneAndWait(); });
                        snd.IsBackground = true;
                        snd.Start();
                        snd.Join(6000);
                    }
                    System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("shutdown.exe", "/s /t 0");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception) { }
            });
            th.IsBackground = false;
            th.Start();
        }

        const string IconCross = "M12,2 a10,10 0 1 0 0.01,0 z M8.5,8.5 l7,7 M15.5,8.5 l-7,7";

        /// <summary>The outcome of an image check, shown in place of the copy animation. Damage opens the details at once.</summary>
        void ShowVerifyResult(bool ok, string head, string line)
        {
            Brush c = Res(ok ? "Good" : "Danger");
            verifyIcon.Data = Geometry.Parse(ok ? IconCheck : IconCross);
            verifyIcon.Stroke = c;
            txtVerifyHead.Text = head;
            txtVerifyHead.Foreground = ok ? Res("Text") : c;
            txtVerifyLine.Text = line;
            runCard.Visibility = txtRunStatus.Visibility = progressRow.Visibility = txtStats.Visibility = Visibility.Collapsed;
            verifyBox.Visibility = Visibility.Visible;
            verifyBox.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.45)));
            ShowDetails(!ok);
        }

        RadioButton radReportsAsk, radReportsAlways, radReportsNever;
        bool reportSettingReady;

        /// <summary>The error report setting in Options: the three choices write SendReports at once; "never" also deletes the waiting reports.
        /// Screenshots (demo) show "ask" and change nothing.</summary>
        void InitReportSetting()
        {
            radReportsAsk = Get<RadioButton>("RadReportsAsk");
            radReportsAlways = Get<RadioButton>("RadReportsAlways");
            radReportsNever = Get<RadioButton>("RadReportsNever");
            string how = "ask";
            if (!Program.Demo) { try { how = ErrorReport.SendReports; } catch (Exception) { } }
            (how == "always" ? radReportsAlways : how == "never" ? radReportsNever : radReportsAsk).IsChecked = true;
            radReportsAsk.Checked += delegate { SetReportSetting("ask"); };
            radReportsAlways.Checked += delegate { SetReportSetting("always"); };
            radReportsNever.Checked += delegate { SetReportSetting("never"); };
            Get<Button>("BtnResetId").Click += delegate
            {
                if (!Program.Demo) { try { ErrorReport.ResetInstallId(); } catch (Exception) { } try { Stats.ResetId(); } catch (Exception) { } }
                Get<TextBlock>("TxtResetDone").Text = L.T("opt.resetid.done");
            };
            reportSettingReady = true;
            // T27: the statistics switch writes StatsOn at once; screenshots show it on and change nothing
            CheckBox chkStats = Get<CheckBox>("ChkStats");
            chkStats.IsChecked = Program.Demo || Stats.Enabled;
            chkStats.Click += delegate { if (!Program.Demo) Stats.Enabled = chkStats.IsChecked == true; };
        }

        /// <summary>T27: at the start of the window: the start ping (nothing is sent if statistics are off). There is no first-run notice.</summary>
        public void StartStats()
        {
            try
            {
                if (Program.Demo) return;
                Stats.Ping();
            }
            catch (Exception) { }
        }

        void SetReportSetting(string how)
        {
            if (!reportSettingReady || Program.Demo) return;
            try
            {
                ErrorReport.SendReports = how;
                if (how == "never") ErrorReport.ClearOutbox();
            }
            catch (Exception) { }
        }

        void ShowOptions(bool open)
        {
            optionsBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            optArrow.RenderTransform = new RotateTransform(open ? 90 : 0);
        }

        void ShowPassword(bool show)
        {
            pwdShown = false;       // no echo into the password boxes while the text is being moved
            if (show) { txtPwd1.Text = pwd1.Password; txtPwd2.Text = pwd2.Password; }
            else { txtPwd1.Clear(); txtPwd2.Clear(); }
            pwdShown = show;
            txtPwd1.Visibility = txtPwd2.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            pwd1.Visibility = pwd2.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            btnEye.Foreground = (Brush)Window.FindResource(show ? "Accent" : "Muted");
            btnEye.ToolTip = L.T(show ? "tip.hidepwd" : "tip.showpwd");
        }

        // ---------------------------------------------------------------- error report

        /// <summary>For crash reports, callable from any thread: the disks last listed and the paths of the running job (only used for scrubbing).</summary>
        public IList<DiskInfo> KnownDisks { get { List<DiskInfo> d = lastDisks; return d == null ? null : new List<DiskInfo>(d); } }

        /// <summary>What the last job met (an image's volume labels and host name, the disks it opened); only used for scrubbing.</summary>
        public ReportSecrets KnownSecrets { get { JobContext c = ctx; return c != null ? c.Secrets : null; } }

        public IList<string> KnownPaths
        {
            get
            {
                List<string> p = new List<string>();
                JobSpec s = runSpec;
                if (s != null) { p.Add(s.Source); p.Add(s.Target); }
                return p;
            }
        }

        DiskInfo FindDisk(string endpoint)
        {
            if (endpoint == null || !Jobs.IsDisk(endpoint) || lastDisks == null) return null;
            foreach (DiskInfo d in lastDisks) if ("disk:" + d.Number == endpoint) return d;
            return null;
        }

        HealthReport FindHealth(DiskInfo d)
        {
            if (d == null || lastHealth == null) return null;
            foreach (HealthReport r in lastHealth) if (r.Disk != null && r.Disk.Number == d.Number) return r;
            return null;
        }

        void HideReport()
        {
            reportToken++;      // a send still running no longer touches the screen
            pendingReport = null;
            reportRow.Visibility = Visibility.Collapsed;
            reportOverlay.Visibility = Visibility.Collapsed;
            logRow.Visibility = Visibility.Collapsed;
        }

        /// <summary>The button that opens the folder of the diagnostic log; shown on the screen of a failed job.</summary>
        void ShowLogButton()
        {
            if (!Program.Demo && DiagLog.LastPath == null) return;
            logRow.Visibility = Visibility.Visible;
        }

        void OnOpenLogFolder()
        {
            try
            {
                string path = DiagLog.LastPath;
                if (path != null && File.Exists(path))
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else if (DiagLog.LastFolder != null && Directory.Exists(DiagLog.LastFolder))
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + DiagLog.LastFolder + "\"");
            }
            catch (Exception) { }
        }

        /// <summary>A job failed (not cancelled): builds the report, keeps a local copy and, depending on SendReports, asks, sends or does nothing.</summary>
        void OfferReport(Exception err)
        {
            try
            {
                JobSpec spec = runSpec;
                if (spec == null) return;
                DiskInfo s = FindDisk(spec.Source), d = spec.Mode == JobMode.Verify ? null : FindDisk(spec.Target);
                List<string> log = new List<string>(txtLog.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries));
                ErrorReport r = ErrorReport.FromJob(err, spec, s, d, FindHealth(s), FindHealth(d), log, ctx != null ? ctx.Phase : -1, progress.Value / 1000.0,
                                                    KnownDisks, KnownSecrets);
                ShowReport(r, Program.Demo ? "ask" : ErrorReport.SendReports);
            }
            catch (Exception) { }
        }

        void ShowReport(ErrorReport r, string how)
        {
            reportToken++;
            if (!Program.Demo) r.SaveLocal();
            if (how == "never") { pendingReport = null; reportRow.Visibility = Visibility.Collapsed; return; }
            pendingReport = r;
            reportRow.Visibility = Visibility.Visible;
            if (how == "always") { StartSend(r); return; }
            txtReportAsk.Visibility = Visibility.Visible;
            reportAskBox.Visibility = Visibility.Visible;
            txtReportResult.Visibility = Visibility.Collapsed;
            chkReportAlways.IsChecked = false;
        }

        void OnReportSend()
        {
            ErrorReport r = pendingReport;
            if (r == null) return;
            if (chkReportAlways.IsChecked == true && !Program.Demo) { try { ErrorReport.SendReports = "always"; radReportsAlways.IsChecked = true; } catch (Exception) { } }
            StartSend(r);
        }

        void ShowReportResult(string text)
        {
            txtReportAsk.Visibility = Visibility.Collapsed;
            reportAskBox.Visibility = Visibility.Collapsed;
            txtReportResult.Text = text;
            txtReportResult.Visibility = Visibility.Visible;
        }

        /// <summary>Sends in the background: the report waits in the outbox until the answer comes, so closing the window loses nothing.</summary>
        void StartSend(ErrorReport r)
        {
            pendingReport = null;
            if (Program.Demo) { ShowReportResult(L.F("rep.sent", "R-7F3K2")); return; }
            int token = ++reportToken;
            ShowReportResult(L.T("rep.sending"));
            ThreadPool.QueueUserWorkItem(delegate
            {
                string id = r.SendOrQueue(10000);
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (token != reportToken) return;       // the user went back
                    if (r.Outcome == "refused") { reportRow.Visibility = Visibility.Collapsed; return; }
                    ShowReportResult(id != null ? L.F("rep.sent", id) : L.T(r.Outcome == "duplicate" ? "rep.dup" : "rep.queued"));
                }));
            });
        }

        void ShowReportCard()
        {
            ErrorReport r = pendingReport;
            if (r == null) return;
            txtReportJson.Text = ErrorReport.Pretty(r.PreviewJson());
            txtReportJson.ScrollToHome();
            reportOverlay.Visibility = Visibility.Visible;
        }

        void OnCancelOrBack()
        {
            if (running)
            {
                cts.Cancel();
                btnCancel.IsEnabled = false;
                txtRunStatus.Text = L.T("run.stopping");
                return;
            }
            soundTimer.Stop();
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.None, 0);
            HideReport();       // a send that is already under way goes on in the background
            runPanel.Visibility = Visibility.Collapsed;
            setupPanel.Visibility = Visibility.Visible;
            SetNavEnabled(true);
            btnUpdate.IsEnabled = true;
            ShowPassword(false); pwd1.Clear(); pwd2.Clear();
            RefreshDisks();
        }

        /// <summary>Logoff or shutdown of Windows: stop the job and delete the snapshots, quickly (Windows waits only a few seconds).</summary>
        void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            try
            {
                UsbSessionEnding();
                if (shrinking) e.Cancel = true;        // a volume is being resized: ask Windows to wait
                if (running && cts != null)
                {
                    cts.Cancel();
                    try { if (task != null) task.Wait(4000); } catch (Exception) { }
                }
                ShadowCopy.DisposeAll();
            }
            catch (Exception) { }
        }

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (UsbClosing(e)) return;
            if (shrinking) { e.Cancel = true; return; }     // the resize cannot be stopped: the window stays until it ends
            if (!running) return;
            // Let the job stop cleanly (snapshots are removed, partial image deleted), then close.
            e.Cancel = true;
            if (cts != null && !cts.IsCancellationRequested)
            {
                cts.Cancel();
                btnCancel.IsEnabled = false;
                txtRunStatus.Text = L.T("run.stopping");
                task.ContinueWith(delegate { Window.Dispatcher.BeginInvoke(new Action(delegate { running = false; Window.Close(); })); });
            }
        }

        static void DemoFail() { throw new IOException(L.F("err.verifywrite", 5242880)); }

        /// <summary>Screenshots of the error report: "report" (the question), "reportwhat" (the card), "reportsent" (the result line). Only fixed demo data.</summary>
        void DemoReportScreen(string kind)
        {
            ErrorReport.Demo = true;
            if (kind == "reportwhatnoid") { ErrorReport.DemoNoInstall = true; kind = "reportwhat"; }
            setupPanel.Visibility = Visibility.Collapsed;
            runPanel.Visibility = Visibility.Visible;
            txtRunTitle.Text = L.T("run.clone");
            JobSpec demo = new JobSpec(); demo.Mode = JobMode.Clone; demo.Source = "disk:2"; demo.Target = "disk:1"; demo.VerifyWrite = true;       // the 466 GB demo USB stick to the 2 TB demo disk
            runSpec = demo;
            lastDisks = DemoDisks();
            lastHealth = DemoHealth();
            Exception err = null;
            try { DemoFail(); } catch (Exception e) { err = e; }
            navClone.IsChecked = true;          // the sidebar shows the mode of the demo job
            setupPanel.Visibility = Visibility.Collapsed;
            runPanel.Visibility = Visibility.Visible;
            PrepareVisual(demo);
            ShowDetails(false);
            txtRunStatus.Text = L.T("run.failed") + ": " + err.Message;
            txtRunStatus.Foreground = Res("Danger");
            progress.Foreground = Res("Danger");
            progress.Value = 430; txtPercent.Text = "43.0%";
            txtStats.Text = L.F("run.elapsed", Fmt.Size((long)(lastDisks[2].Size * 0.43)), Fmt.Size(lastDisks[2].Size), "08:12");
            runToggles.Visibility = Visibility.Collapsed;
            btnCancel.Content = L.T("btn.back");
            tileDstBox.BorderBrush = Res("Danger"); iconDst.Stroke = Res("Danger");
            txtLog.Text = L.F("log.source", L.T("disk") + " 2", Fmt.Size(lastDisks[2].Size)) + "\r\n" + L.F("log.target", L.T("disk") + " 1", Fmt.Size(lastDisks[1].Size)) + "\r\n" +
                          L.F("log.error", err.Message) + "\r\n";
            ErrorReport r = ErrorReport.FromJob(err, demo, lastDisks[2], lastDisks[1], FindHealth(lastDisks[2]), null,
                                                new List<string>(txtLog.Text.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries)), 1, 0.43);
            ShowLogButton();
            ShowReport(r, "ask");
            if (kind == "reportsent") StartSend(r);
            else if (kind == "reportwhat") ShowReportCard();
        }

        /// <summary>
        /// Screenshots of rescue mode and resume (demo data only): "rescue" (a clone in pass 2), "rescuedone" (finished with data loss),
        /// "resume" (the question, source unchanged), "resumechanged" (the source changed), "resumesnap" (changed, the first run used snapshots).
        /// </summary>
        void DemoRescueScreen(string kind)
        {
            lastDisks = DemoDisks();
            lastHealth = DemoHealth();
            navClone.IsChecked = true;          // the sidebar shows the mode of the demo job
            // The failing disk is the demo USB stick (disk 2, 466 GB); it is copied to the demo 2 TB disk (disk 1): the target is larger.
            JobSpec demo = new JobSpec(); demo.Mode = JobMode.Clone; demo.Source = "disk:2"; demo.Target = "disk:1";
            long size = lastDisks[2].Size;
            if (listSrc.Items.Count > 2) listSrc.SelectedIndex = 2;
            if (listDst.Items.Count > 1) listDst.SelectedIndex = 1;
            if (kind.StartsWith("resume"))
            {
                ResumeCheck rc = new ResumeCheck();
                rc.Ok = true; rc.Done = (long)(size * 0.44); rc.Left = size - rc.Done; rc.SourceChanged = kind != "resume";
                if (kind == "resumesnap") { rc.Session = new RescueSession(); rc.Session.Snapshots = true; }
                AskResume(demo, null, rc);
                return;
            }
            runSpec = demo;
            setupPanel.Visibility = Visibility.Collapsed;
            runPanel.Visibility = Visibility.Visible;
            txtRunTitle.Text = L.T("run.clone");
            PrepareVisual(demo);
            ShowDetails(false);
            ShowToggles(JobMode.Clone);
            string log = L.F("log.source", L.T("disk") + " 2", Fmt.Size(size)) + "\r\n" + L.F("log.target", L.T("disk") + " 1", Fmt.Size(lastDisks[1].Size)) + "\r\n" +
                         L.F("log.rescue.start", Fmt.Size(200L << 30)) + "\r\n" + L.F("log.rescue.pass2", Fmt.Size(96L << 20), 5) + "\r\n";
            if (kind == "rescue")
            {
                txtRunStatus.Text = L.T("run.rescue.2");
                txtRescue.Foreground = Res("Warn");
                txtRescue.Text = L.F("run.rescue.damage", Fmt.Size(96L << 20), 5);
                txtRescue.Visibility = Visibility.Visible;
                progress.Value = 624; txtPercent.Text = "62.4%";
                txtStats.Text = L.F("run.elapsed", Fmt.Size((long)(size * 0.624)), Fmt.Size(size), "03:12:40");
                btnCancel.Content = L.T("btn.stop");
                txtLog.Text = log;
                Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { flowActive = true; BuildFlow(); UpdateMap(0.624, true); }));
                return;
            }
            // rescuedone: finished with data loss, the details open
            long lost = 1572864;
            Brush end = Res("Danger");
            txtRunStatus.Text = L.T("run.dataloss") + "  ·  03:41:07";
            txtRunStatus.Foreground = end;
            progress.Foreground = end;
            progress.Value = 1000; txtPercent.Text = "100%";
            txtStats.Text = L.F("run.elapsed", Fmt.Size(size), Fmt.Size(size), "03:41:07");
            txtRescue.Text = L.F("run.rescue.lost", Fmt.Size(lost), 3);
            txtRescue.Foreground = end;
            txtRescue.Visibility = Visibility.Visible;
            runToggles.Visibility = Visibility.Collapsed;
            btnCancel.Content = L.T("btn.back");
            foreach (Border cell in map.Children) cell.Background = end;
            tileDstBox.BorderBrush = end; iconDst.Stroke = end;
            string warn = L.F("warn.rescue.lost", Fmt.Size(lost), lost, 3, Fmt.Size(786432));
            txtLog.Text = log + L.F("log.rescue.pass3", Fmt.Size(41L << 20)) + "\r\n" + L.T("log.rescue.list") + "\r\n" +
                          L.F("log.rescue.item", 214748364800L, Fmt.Size(786432), 786432) + "\r\n" + L.F("log.rescue.item", 351843721216L, Fmt.Size(524288), 524288) + "\r\n" +
                          L.F("log.rescue.item", 351844245504L, Fmt.Size(262144), 262144) + "\r\n" + warn + "\r\n" +
                          L.F("log.warnings", 1) + "\r\n  - " + warn + "\r\n";
            ShowLogButton();
            lostView = true;
            ShowDetails(true);
            Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { txtLog.ScrollToEnd(); }));
        }

        /// <summary>A brush that draws the element at its layout size, from its own top-left corner (a plain VisualBrush starts at the drawn bounds).</summary>
        static Brush ExactBrush(FrameworkElement e)
        {
            VisualBrush b = new VisualBrush(e);
            b.ViewboxUnits = BrushMappingMode.Absolute;
            Vector off = VisualTreeHelper.GetOffset(e);
            b.Viewbox = new Rect(off.X, off.Y, e.ActualWidth + 4, e.ActualHeight + 4);
            b.Stretch = Stretch.Fill;
            return b;
        }

        /// <summary>Renders the window to a PNG and exits. Used by the build's self-test.</summary>
        public void ScreenshotAndExit(string path, bool demoRun)
        {
            Window.Loaded += delegate
            {
                if (Program.DemoParts) PreparePartsScreenshot();
                if (Program.DemoUsb != null) PrepareUsbScreenshot();
                if (listSrc.Items.Count > 0) listSrc.SelectedIndex = 0;
                if (listDst.Items.Count > 1) listDst.SelectedIndex = 1;
                if (Program.DemoSpace) txtDstFile.Text = @"D:\Backups\disk0.ddup";
                if (Program.DemoFit.Length > 0 && listDst.Items.Count > 2) { navClone.IsChecked = true; listSrc.SelectedIndex = 0; listDst.SelectedIndex = 2; }
                if (demoRun && Program.DemoRun.StartsWith("report"))
                {
                    DemoReportScreen(Program.DemoRun);
                }
                else if (demoRun && (Program.DemoRun.StartsWith("rescue") || Program.DemoRun.StartsWith("resume")))
                {
                    DemoRescueScreen(Program.DemoRun);
                }
                else if (demoRun && Program.DemoRun.Length > 0)
                {
                    // Result of an image check: "verifyok" or "verifyfail".
                    setupPanel.Visibility = Visibility.Collapsed;
                    runPanel.Visibility = Visibility.Visible;
                    txtRunTitle.Text = L.T("run.verify");
                    runToggles.Visibility = Visibility.Collapsed;
                    btnCancel.Content = L.T("btn.back");
                    string img = @"D:\Backups\system.ddup";
                    txtLog.Text = L.F("log.reading", img) + "\r\n" + L.F("info.disk", "Samsung SSD 990 PRO 1TB", Fmt.Size(931L << 30), "GPT") + "\r\n";
                    if (Program.DemoRun == "verifyok")
                    {
                        txtLog.AppendText(L.T("log.verified"));
                        ShowVerifyResult(true, L.T("verify.ok"), L.F("verify.ok.line", Fmt.Size(931L << 30), Fmt.Size(118L << 30), "09:41"));
                    }
                    else
                    {
                        txtLog.AppendText(L.F("log.error", L.F("err.chunk", 48213)));
                        ShowVerifyResult(false, L.T("verify.bad"), L.F("err.chunk", 48213));
                    }
                }
                else if (demoRun)
                {
                    setupPanel.Visibility = Visibility.Collapsed;
                    runPanel.Visibility = Visibility.Visible;
                    txtRunTitle.Text = L.T("run.backup");
                    txtRunStatus.Text = L.T(Program.DemoStage ? "run.stage1" : "run.working");
                    progress.Value = 427; txtPercent.Text = "42.7%";
                    txtStats.Text = L.F("run.stats", Fmt.Size(398L << 30), Fmt.Size(931L << 30), Fmt.Size(412L << 20), "11:02");
                    JobSpec demo = new JobSpec(); demo.Mode = JobMode.Backup; demo.Source = "disk:0"; demo.Target = @"D:\Backups\system.ddup";
                    ShowDetails(false);
                    ShowToggles(JobMode.Backup);
                    PrepareVisual(demo);
                    txtDstSub.Text = Fmt.Size(118L << 30);
                    btnCancel.Content = L.T("btn.stop");
                    Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { flowActive = true; BuildFlow(); UpdateMap(0.427, true); }));
                }
                // the options screenshot shows the whole open Options section, the error report setting at its end included
                if (Program.DemoOptions && !demoRun)
                    Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { ((ScrollViewer)setupPanel).ScrollToEnd(); }));
                DispatcherTimer shot = new DispatcherTimer();
                shot.Interval = TimeSpan.FromSeconds(2.3);
                shot.Tick += delegate
                {
                    shot.Stop();
                    double shotW = root.ActualWidth, rootH = root.ActualHeight, shotH = rootH;
                    // The Partitions page is longer than the window: its whole content is drawn below the window's own picture.
                    ScrollViewer tall = Program.DemoParts ? partsPanel as ScrollViewer : null;
                    FrameworkElement content = tall != null ? tall.Content as FrameworkElement : null;
                    if (content == null) tall = null;
                    Point contentAt = new Point(), mainAt = new Point();
                    if (tall != null)
                    {
                        contentAt = content.TransformToAncestor(root).Transform(new Point(0, 0));
                        mainAt = tall.TransformToAncestor(root).Transform(new Point(0, 0));
                        shotH = Math.Max(rootH, contentAt.Y + content.ActualHeight + 16);
                    }
                    RenderTargetBitmap bmp = new RenderTargetBitmap((int)shotW, (int)Math.Ceiling(shotH), 96, 96, PixelFormats.Pbgra32);
                    DrawingVisual dv = new DrawingVisual();
                    using (DrawingContext dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(Window.Background, null, new Rect(0, 0, shotW, shotH));
                        VisualBrush rootBrush = new VisualBrush(root);
                        rootBrush.Stretch = Stretch.None; rootBrush.AlignmentX = AlignmentX.Left; rootBrush.AlignmentY = AlignmentY.Top;
                        dc.DrawRectangle(rootBrush, null, new Rect(0, 0, shotW, rootH));
                        if (tall != null)
                        {
                            FrameworkElement foot = btnLang.Parent as FrameworkElement;
                            Point footAt = foot != null ? foot.TransformToAncestor(root).Transform(new Point(0, 0)) : new Point();
                            FrameworkElement side = foot;
                            while (side != null && !(side is Border)) side = (side.Parent as FrameworkElement);
                            dc.DrawRectangle((Brush)Window.FindResource("Side"), null, new Rect(0, rootH - 110, mainAt.X, shotH - rootH + 110));
                            Border sideBorder = side as Border;
                            if (sideBorder != null && sideBorder.BorderBrush != null)
                                dc.DrawRectangle(sideBorder.BorderBrush, null, new Rect(mainAt.X - 1, rootH - 110, 1, shotH - rootH + 110));
                            if (foot != null)
                                dc.DrawRectangle(ExactBrush(foot), null, new Rect(footAt.X, footAt.Y + shotH - rootH, foot.ActualWidth + 4, foot.ActualHeight + 4));
                            dc.DrawRectangle(Window.Background, null, new Rect(mainAt.X, mainAt.Y, shotW - mainAt.X, shotH - mainAt.Y));
                            dc.DrawRectangle(ExactBrush(content), null, new Rect(contentAt.X, contentAt.Y, content.ActualWidth + 4, content.ActualHeight + 4));
                        }
                    }
                    bmp.Render(dv);
                    PngBitmapEncoder enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using (FileStream fs = File.Create(path)) enc.Save(fs);
                    Application.Current.Shutdown();
                };
                shot.Start();
            };
        }
    }
}
