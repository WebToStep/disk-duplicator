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
    internal sealed class MainUi
    {
        public readonly Window Window;
        JobMode mode = JobMode.Backup;

        readonly FrameworkElement root;
        readonly RadioButton navBackup, navRestore, navClone, navVerify;
        readonly Button btnLang, btnRefresh, btnBrowseSrc, btnBrowseDst, btnStart, btnCancel, btnConfirmCancel, btnConfirmOk;
        readonly TextBlock lblNav, txtVersion, txtTitle, txtSubtitle, lblSrcDisk, lblSrcFile, lblDstFile, lblDstDisk, lblPassword, lblPassword2,
            lblOptions, txtPwdHint, txtError, txtImageInfo, txtNoSrc, txtNoDst, txtRunTitle, txtRunStatus, txtPercent, txtStats, txtConfirmTitle, txtConfirmBody,
            txtDamage, txtResumeTitle, txtResumeBody;
        readonly FrameworkElement resumeOverlay;
        readonly Button btnResumeRestart, btnResumeContinue;
        JobSpec resumeSpec;
        bool resumeChanged;     // the resume question is the 'source was changed' variant
        readonly FrameworkElement donateBar, donateOverlay;
        readonly TextBlock txtDonateFree, txtDonateLink, txtDonateTitle, txtDonateBody, txtDonateHint;
        readonly Button btnDonateClose;
        readonly FrameworkElement secSrcDisk, secSrcFile, secDstFile, secDstDisk, secPassword, secOptions, panelPwd2, setupPanel, runPanel, overlay;
        readonly ListBox listSrc, listDst;
        readonly TextBox txtSrcFile, txtDstFile, txtLog;
        readonly PasswordBox pwd1, pwd2;
        readonly CheckBox chkCompress, chkVss, chkSmart, chkConfirm, chkGrow, chkVerifyWrite;
        readonly FrameworkElement rowCompress, rowVss, rowSmart, rowGrow, rowVerifyWrite, optionsBody;
        readonly System.Windows.Shapes.Path optArrow;
        readonly Button btnOptions, btnEye;
        readonly TextBox txtPwd1, txtPwd2;
        bool pwdShown;
        readonly CheckBox chkShutdown, chkSound, tglSound, tglShutdown;
        readonly FrameworkElement runToggles;
        readonly DispatcherTimer soundTimer = new DispatcherTimer();
        readonly DispatcherTimer shutdownTimer = new DispatcherTimer();
        int shutdownLeft;
        string doneText;

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        readonly ProgressBar progress;
        readonly Canvas flow;
        readonly UniformGrid map;
        readonly Border tileSrcBox, tileDstBox, logBox;
        readonly System.Windows.Shapes.Path iconSrc, iconDst;
        readonly TextBlock txtSrcName, txtSrcSub, txtDstName, txtDstSub;
        readonly Button btnDetails, btnLogFolder;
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
        readonly TextBlock txtUpdate;
        readonly Button btnUpdate;
        UpdateInfo update;
        bool updating;
        bool healthView;
        int healthRequest;
        const int MapCells = 192;
        bool flowActive;
        string growingFile;
        int lastPhase;                  // job phase seen by the last tick: 0 copying, 1 reading the target back
        long phase0Done, phase0Total;   // last counters seen while copying
        int mapFilled = -1;

        // running job
        CancellationTokenSource cts;
        JobContext ctx;
        Task task;
        JobSpec pending;
        bool running;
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
            };
            if (Program.DemoDonate && donateOk) donateOverlay.Visibility = Visibility.Visible;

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
            txtConfirmTitle = Get<TextBlock>("TxtConfirmTitle"); txtConfirmBody = Get<TextBlock>("TxtConfirmBody");
            txtDamage = Get<TextBlock>("TxtDamage"); resumeOverlay = Get<FrameworkElement>("ResumeOverlay");
            txtResumeTitle = Get<TextBlock>("TxtResumeTitle"); txtResumeBody = Get<TextBlock>("TxtResumeBody");
            btnResumeRestart = Get<Button>("BtnResumeRestart"); btnResumeContinue = Get<Button>("BtnResumeContinue");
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
            chkGrow = Get<CheckBox>("ChkGrow"); chkVerifyWrite = Get<CheckBox>("ChkVerifyWrite"); rowVerifyWrite = Get<FrameworkElement>("RowVerifyWrite"); chkShutdown = Get<CheckBox>("ChkShutdown");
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
            chkSound = Get<CheckBox>("ChkSound");
            tglSound = Get<CheckBox>("TglSound"); tglShutdown = Get<CheckBox>("TglShutdown"); runToggles = Get<FrameworkElement>("RunToggles");
            // The setup checkboxes stay the single source of truth: a switch only writes through to its checkbox.
            tglSound.Click += delegate { chkSound.IsChecked = tglSound.IsChecked; };
            tglShutdown.Click += delegate { chkShutdown.IsChecked = tglShutdown.IsChecked; };
            // The "done" signal repeats once a minute until the user comes back to the window.
            soundTimer.Interval = TimeSpan.FromMinutes(1);
            soundTimer.Tick += delegate { if (Window.IsActive) soundTimer.Stop(); else Sounds.PlayDone(); };
            Window.Activated += delegate { soundTimer.Stop(); };
            shutdownTimer.Interval = TimeSpan.FromSeconds(1);
            shutdownTimer.Tick += delegate { OnShutdownTick(); };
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
            navHealth.Checked += delegate { healthView = true; setupPanel.Visibility = Visibility.Collapsed; healthPanel.Visibility = Visibility.Visible; LoadHealth(); };
            btnHealthRefresh.Click += delegate { LoadHealth(); };
            listSrc.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnDiskListButton));
            listDst.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnDiskListButton));
            btnDetails.Click += delegate { ShowDetails(logBox.Visibility != Visibility.Visible); };
            btnLogFolder = Get<Button>("BtnLogFolder");
            btnLogFolder.Click += delegate { OpenLogFolder(); };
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

            navBackup.Checked += delegate { SetMode(JobMode.Backup); };
            navRestore.Checked += delegate { SetMode(JobMode.Restore); };
            navClone.Checked += delegate { SetMode(JobMode.Clone); };
            navVerify.Checked += delegate { SetMode(JobMode.Verify); };
            btnLang.Click += delegate { L.Ru = !L.Ru; ApplyTexts(); RefreshDisks(); UpdateImageInfo(); if (healthView) LoadHealth(); };
            btnRefresh.Click += delegate { RefreshDisks(); };
            btnBrowseSrc.Click += delegate { BrowseSource(); };
            btnBrowseDst.Click += delegate { BrowseTarget(); };
            btnStart.Click += delegate { OnStart(); };
            btnCancel.Click += delegate { OnCancelOrBack(); };
            btnConfirmCancel.Click += delegate { overlay.Visibility = Visibility.Collapsed; pending = null; };
            btnConfirmOk.Click += delegate { overlay.Visibility = Visibility.Collapsed; JobSpec s = pending; pending = null; if (s != null) AskResume(s); };
            btnResumeContinue.Click += delegate { resumeOverlay.Visibility = Visibility.Collapsed; JobSpec s = resumeSpec; resumeSpec = null; if (s != null) { s.Resume = true; s.ResumeChanged = resumeChanged; StartJob(s); } };
            btnResumeRestart.Click += delegate { resumeOverlay.Visibility = Visibility.Collapsed; JobSpec s = resumeSpec; resumeSpec = null; if (s != null) { s.Resume = false; StartJob(s); } };
            chkConfirm.Checked += delegate { btnConfirmOk.IsEnabled = true; };
            chkConfirm.Unchecked += delegate { btnConfirmOk.IsEnabled = false; };
            chkVss.Checked += delegate { chkSmart.IsEnabled = true; };
            chkVss.Unchecked += delegate { chkSmart.IsEnabled = false; };
            txtSrcFile.LostFocus += delegate { UpdateImageInfo(); };

            timer.Interval = TimeSpan.FromMilliseconds(200);
            timer.Tick += delegate { OnTick(); };

            updateBox = Get<Border>("UpdateBox"); txtUpdate = Get<TextBlock>("TxtUpdate"); btnUpdate = Get<Button>("BtnUpdate");
            btnUpdate.Click += delegate { InstallUpdate(); };
            txtVersion.Text = "v" + Program.Version;
            ApplyTexts();
            RefreshDisks();
            if (Program.DemoUpdate) { update = new UpdateInfo(); Version cur = new Version(Program.Version); update.Version = new Version(cur.Major, cur.Minor + 1, 0); ShowUpdate(); }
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
        }

        void InstallUpdate()
        {
            if (update == null || updating || running) return;
            updating = true;
            SetNavEnabled(false);
            btnStart.IsEnabled = false;
            btnUpdate.Visibility = Visibility.Collapsed;
            txtUpdate.Text = L.F("upd.downloading", 0);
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
            healthView = false;
            healthPanel.Visibility = Visibility.Collapsed;
            setupPanel.Visibility = Visibility.Visible;
            txtError.Visibility = Visibility.Collapsed;
            ApplyTexts();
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
            navHealth.Content = L.T("nav.health");
            txtHealthTitle.Text = L.T("title.health"); txtHealthSub.Text = L.T("sub.health");
            btnHealthRefresh.Content = L.T("btn.refresh");
            btnLogFolder.Content = L.T("btn.logfolder");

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

            lblSrcDisk.Text = L.T("lbl.srcdisk"); lblDstDisk.Text = L.T("lbl.dstdisk");
            lblSrcFile.Text = L.T("lbl.srcfile"); lblDstFile.Text = L.T("lbl.dstfile");
            lblPassword.Text = L.T("lbl.password"); lblPassword2.Text = L.T("lbl.password2");
            lblOptions.Text = L.T("lbl.options");
            txtPwdHint.Text = L.T(mode == JobMode.Backup ? "hint.password" : "hint.password.open");
            chkCompress.Content = L.T("opt.compress"); chkVss.Content = L.T("opt.vss"); chkSmart.Content = L.T("opt.smart");
            chkGrow.Content = L.T("opt.grow"); chkVerifyWrite.Content = L.T("opt.verifywrite");
            Get<FrameworkElement>("InfoVerifyWrite").ToolTip = L.T("hint.verifywrite");
            Get<FrameworkElement>("InfoCompress").ToolTip = L.T("hint.compress"); Get<FrameworkElement>("InfoVss").ToolTip = L.T("hint.vss");
            Get<FrameworkElement>("InfoSmart").ToolTip = L.T("hint.smart"); Get<FrameworkElement>("InfoGrow").ToolTip = L.T("hint.grow");
            btnEye.ToolTip = L.T(pwdShown ? "tip.hidepwd" : "tip.showpwd");
            chkShutdown.Content = L.T("opt.shutdown"); chkSound.Content = L.T("opt.sound");
            tglSound.Content = L.T("run.tgl.sound"); tglShutdown.Content = L.T("run.tgl.shutdown");
            btnBrowseSrc.Content = L.T("btn.browse"); btnBrowseDst.Content = L.T("btn.browse");
            btnRefresh.Content = L.T("btn.refresh");
            txtNoSrc.Text = L.T("nodisks"); txtNoDst.Text = L.T("nodisks");
            btnConfirmCancel.Content = L.T("btn.cancel"); btnConfirmOk.Content = L.T("confirm.ok");
            btnResumeRestart.Content = L.T("resume.restart"); btnResumeContinue.Content = L.T(resumeChanged ? "resume.anyway" : "resume.continue");
            chkConfirm.Content = L.T("confirm.check");
            ShowUpdate();
        }

        void RefreshDisks()
        {
            int src = listSrc.SelectedItem is DiskInfo ? ((DiskInfo)listSrc.SelectedItem).Number : -1;
            int dst = listDst.SelectedItem is DiskInfo ? ((DiskInfo)listDst.SelectedItem).Number : -1;
            List<DiskInfo> disks;
            try { disks = Program.Demo ? DemoDisks() : DiskEnumerator.List(); }
            catch (Exception) { disks = new List<DiskInfo>(); }
            List<DiskInfo> targets = new List<DiskInfo>();
            foreach (DiskInfo d in disks) if (!d.IsSystem) targets.Add(d);
            listSrc.ItemsSource = disks;
            listDst.ItemsSource = targets;
            foreach (DiskInfo d in disks) if (d.Number == src) listSrc.SelectedItem = d;
            foreach (DiskInfo d in targets) if (d.Number == dst) listDst.SelectedItem = d;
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
                Window.Dispatcher.BeginInvoke(new Action(delegate { if (request == badgeRequest) ApplyBadges(disks, done.Result); }));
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
                    if (!Program.Demo) DiagLog.NoteHealth(r.Disk.Number, r.Status, r.Score);
                    string why = r.Notes.Count > 0 ? r.Notes[0] : Health.StatusText(r.Status);
                    d.SetHealth(r.Score, why + "\n" + L.T("health.badge.hint"));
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
            return IntPtr.Zero;
        }

        void OnFileDropped(string path)
        {
            // Not while a job runs, a result is on screen, or the erase confirmation is open.
            if (running || updating || overlay.Visibility == Visibility.Visible || resumeOverlay.Visibility == Visibility.Visible || runPanel.Visibility == Visibility.Visible) return;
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
                d.Number = i; d.Model = models[i]; d.Size = sizes[i]; d.Bus = bus[i]; d.IsSystem = i == 0;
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
            foreach (HealthReport r in reports)
            {
                if (r.Disk != null && !Program.Demo) DiagLog.NoteHealth(r.Disk.Number, r.Status, r.Score);
                healthList.Children.Add(HealthCard(r));
            }
        }

        /// <summary>Shows the diagnostic log of the last job in Explorer, with the file selected.</summary>
        void OpenLogFolder()
        {
            string path = DiagLog.LastPath;
            if (path == null || !File.Exists(path)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\""); }
            catch (Exception) { }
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
            txtError.Visibility = Visibility.Collapsed;
            JobSpec s = new JobSpec();
            s.Mode = mode;
            s.Password = pwd1.Password;
            s.Compress = chkCompress.IsChecked == true;
            s.Vss = chkVss.IsChecked == true;
            s.Smart = chkSmart.IsChecked == true;
            s.Grow = chkGrow.IsChecked == true;
            s.VerifyWrite = chkVerifyWrite.IsChecked == true && (mode == JobMode.Restore || mode == JobMode.Clone);
            DiskInfo src = listSrc.SelectedItem as DiskInfo;
            DiskInfo dst = listDst.SelectedItem as DiskInfo;
            string srcFile = txtSrcFile.Text.Trim(), dstFile = txtDstFile.Text.Trim();

            if (mode == JobMode.Backup || mode == JobMode.Clone)
            {
                if (src == null) { ShowError(L.T("val.srcdisk")); return; }
                s.Source = "disk:" + src.Number;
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
                pending = s;
                txtConfirmTitle.Text = L.F("confirm.title", dst.Number);
                txtConfirmBody.Text = L.F("confirm.body", dst.Title, dst.Subtitle);
                chkConfirm.IsChecked = false;
                btnConfirmOk.IsEnabled = false;
                overlay.Visibility = Visibility.Visible;
                return;
            }
            StartJob(s);
        }

        /// <summary>Clone: an unfinished copy of the same disks is offered for continuing (once, here); otherwise the job starts.</summary>
        void AskResume(JobSpec s)
        {
            // The check lists the disks and reads the target: off the UI thread, with the setup page held meanwhile.
            setupPanel.IsEnabled = false;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                ResumeCheck found = null;
                try { found = RescueSession.ProbeClone(s); }
                catch (Exception) { found = null; }
                Window.Dispatcher.BeginInvoke(new Action(delegate { setupPanel.IsEnabled = true; OfferResume(s, found); }));
            });
        }

        void OfferResume(JobSpec s, ResumeCheck rc)
        {
            if (rc == null || !rc.Ok) { StartJob(s); return; }        // the job itself logs why an unfinished copy cannot be continued
            resumeSpec = s;
            ShowResume(rc.SourceChanged, rc.Done, rc.Left);
        }

        /// <summary>The resume question; changed: the source was written to since, so Start over comes first and Continue is 'anyway'.</summary>
        void ShowResume(bool changed, long done, long left)
        {
            resumeChanged = changed;
            txtResumeTitle.Text = L.T(changed ? "resume.changed.title" : "resume.title");
            txtResumeBody.Text = L.F(changed ? "resume.changed.body" : "resume.body", Fmt.Size(done), Fmt.Size(left));
            btnResumeContinue.Content = L.T(changed ? "resume.anyway" : "resume.continue");
            btnResumeContinue.IsDefault = !changed; btnResumeRestart.IsDefault = changed;
            btnResumeContinue.Style = (Style)Window.FindResource(changed ? "Ghost" : "Primary");
            btnResumeRestart.Style = (Style)Window.FindResource(changed ? "Primary" : "Ghost");
            resumeOverlay.Visibility = Visibility.Visible;
            (changed ? btnResumeRestart : btnResumeContinue).Focus();
        }

        void SetNavEnabled(bool on)
        {
            navBackup.IsEnabled = on; navRestore.IsEnabled = on; navClone.IsEnabled = on; navVerify.IsEnabled = on; navHealth.IsEnabled = on;
            btnLang.IsEnabled = on;
        }

        void StartJob(JobSpec spec)
        {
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
            txtDamage.Text = ""; txtDamage.Visibility = Visibility.Collapsed;
            txtLog.Clear();
            ShowDetails(false);
            btnLogFolder.Visibility = Visibility.Collapsed;
            runSpec = spec;
            verifyBox.Visibility = Visibility.Collapsed;
            runCard.Visibility = txtRunStatus.Visibility = progressRow.Visibility = txtStats.Visibility = Visibility.Visible;
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Indeterminate, 0);
            if (awake != null) awake.Dispose();
            awake = new KeepAwake();
            PrepareVisual(spec);
            btnCancel.Content = L.T("btn.stop");
            btnCancel.IsEnabled = true;
            samples.Clear();
            lastPhase = 0; phase0Done = 0; phase0Total = 0;

            cts = new CancellationTokenSource();
            ctx = new JobContext();
            ctx.Cancel = cts.Token;
            ctx.Log = DiagLog.Tee(delegate(string line) { logQueue.Enqueue(line); });
            DiagLog.BeginJob(spec, ctx, chkShutdown.IsChecked == true);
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
            growingFile = spec.Mode == JobMode.Backup ? spec.Target : null;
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
            if (total > 0)
            {
                double f = Math.Min(1.0, (double)done / total);
                progress.Value = f * 1000;
                txtPercent.Text = (f * 100).ToString("0.0") + "%";
                if (done > 0 && !task.IsCompleted) SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.Normal, f);
                if (!flowActive && done > 0 && !task.IsCompleted) { flowActive = true; BuildFlow(); }
                if (phase == 0) UpdateMap(f, true);
                if (growingFile != null)
                {
                    try { FileInfo fi = new FileInfo(growingFile); if (fi.Exists) txtDstSub.Text = Fmt.Size(fi.Length); } catch (Exception) { }
                }
                if (phase == 0 && !task.IsCompleted && done > 0 && cts != null && !cts.IsCancellationRequested) txtRunStatus.Text = StepText();
                long dmg = ctx.DamageBytes, later = ctx.LaterBytes;
                if ((dmg > 0 || later > 0) && !task.IsCompleted)
                {
                    txtDamage.Text = L.F("run.damage", Fmt.Size(dmg), ctx.DamageAreas, Fmt.Size(later));
                    txtDamage.Visibility = Visibility.Visible;
                }

                samples.Enqueue(new KeyValuePair<DateTime, long>(now, done));
                while (samples.Count > 2 && (now - samples.Peek().Key).TotalSeconds > 8) samples.Dequeue();
                KeyValuePair<DateTime, long> first = samples.Peek();
                double secs = (now - first.Key).TotalSeconds;
                double speed = secs > 0.5 ? (done - first.Value) / secs : 0;
                if (speed > 0 && done < total)
                    txtStats.Text = L.F("run.stats", Fmt.Size(done), Fmt.Size(total), Fmt.Size((long)speed), Fmt.Time(TimeSpan.FromSeconds((total - done) / speed)));
                else
                    txtStats.Text = L.F("run.elapsed", Fmt.Size(done), Fmt.Size(total), Fmt.Time(now - started));
            }
            if (task.IsCompleted) Finish();
        }

        /// <summary>Status line while copying: the step of the rescue strategy (plain "In progress" when nothing is damaged).</summary>
        string StepText()
        {
            switch (ctx.Step)
            {
                case 1: return L.T("run.step.trim");
                case 2: return L.T("run.step.scrape");
                case 3:
                    long t = ctx.StepTotal;
                    return L.F("run.step.image", t > 0 ? (100.0 * ctx.StepDone / t).ToString("0") : "0");
                default: return L.T("run.working");
            }
        }

        void Finish()
        {
            timer.Stop();
            running = false;
            if (awake != null) { awake.Dispose(); awake = null; }
            Exception err = task.Exception != null ? task.Exception.GetBaseException() : null;
            bool cancelled = task.IsCanceled || err is OperationCanceledException;
            RescueResult rescue = !cancelled && err == null ? ctx.Rescue : null;
            bool damaged = rescue != null && rescue.Warn;
            DiagLog.EndJob(cancelled ? null : err, cancelled, rescue);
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
                string diag = DiagLog.LastPath;
                if (diag != null && File.Exists(diag))
                {
                    logQueue.Enqueue(L.F("log.diagfile", diag));
                    btnLogFolder.Visibility = Visibility.Visible;
                }
            }
            else
            {
                // stays full until the user presses Back; yellow when unreadable areas are zeros in the copy
                SetTaskbar(damaged ? System.Windows.Shell.TaskbarItemProgressState.Paused : System.Windows.Shell.TaskbarItemProgressState.Normal, 1);
                txtRunStatus.Text = L.T(!damaged ? "run.done" : rescue.HasLoss ? "run.donedamaged" : "run.donewarn") + "  ·  " + Fmt.Time(DateTime.UtcNow - started);
                txtRunStatus.Foreground = (Brush)Window.FindResource(damaged ? "Warn" : "Good");
                progress.Foreground = (Brush)Window.FindResource(damaged ? "Warn" : "Good");
                progress.Value = 1000;
                txtPercent.Text = "100%";
                if (damaged)
                {
                    txtDamage.Text = RescueRun.DamageText(rescue);
                    txtDamage.Visibility = Visibility.Visible;
                    ShowDetails(true);
                }
            }
            runToggles.Visibility = Visibility.Collapsed;       // the choice is final once the job has ended
            flowActive = false;
            BuildFlow();
            bool good = !cancelled && err == null;
            Brush end = (Brush)Window.FindResource(damaged ? "Warn" : good ? "Good" : err != null ? "Danger" : "Muted");
            if (good) UpdateMap(1, false);
            else if (mapFilled >= 0 && mapFilled < MapCells) { Border cur = (Border)map.Children[mapFilled]; cur.BeginAnimation(UIElement.OpacityProperty, null); cur.Background = end; }
            if (good) foreach (Border cell in map.Children) cell.Background = end;
            tileDstBox.BorderBrush = end;
            iconDst.Stroke = end;
            DrainLog();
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
            if (good && chkSound.IsChecked == true && !Program.Demo)
            {
                Sounds.PlayDone();
                if (!Window.IsActive) soundTimer.Start();
            }
            if (good && chkShutdown.IsChecked == true && !Program.Demo && runSpec.Mode != JobMode.Verify)     // the option is hidden for verification
            {
                // A minute to change one's mind; only after a successful run, so an error stays on screen.
                doneText = txtRunStatus.Text;
                shutdownLeft = 60;
                txtRunStatus.Text = doneText + "  ·  " + L.F("run.shutdown", shutdownLeft);
                btnCancel.Content = L.T("btn.noshutdown");
                shutdownTimer.Start();
            }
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

        void OnShutdownTick()
        {
            if (--shutdownLeft > 0) { txtRunStatus.Text = doneText + "  ·  " + L.F("run.shutdown", shutdownLeft); return; }
            shutdownTimer.Stop();
            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("shutdown.exe", "/s /t 0");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception) { }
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
            if (shutdownTimer.IsEnabled)
            {
                shutdownTimer.Stop();
                txtRunStatus.Text = doneText;
                btnCancel.Content = L.T("btn.back");
                return;
            }
            SetTaskbar(System.Windows.Shell.TaskbarItemProgressState.None, 0);
            runPanel.Visibility = Visibility.Collapsed;
            setupPanel.Visibility = Visibility.Visible;
            SetNavEnabled(true);
            btnUpdate.IsEnabled = true;
            ShowPassword(false); pwd1.Clear(); pwd2.Clear();
            RefreshDisks();
        }

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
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

        /// <summary>Renders the window to a PNG and exits. Used by the build's self-test.</summary>
        public void ScreenshotAndExit(string path, bool demoRun)
        {
            Window.Loaded += delegate
            {
                if (listSrc.Items.Count > 0) listSrc.SelectedIndex = 0;
                if (listDst.Items.Count > 1) listDst.SelectedIndex = 1;
                if (Program.DemoRun.StartsWith("resume"))
                {
                    resumeSpec = null;
                    ShowResume(Program.DemoRun == "resumechanged", 372L << 30, 559L << 30);
                }
                else if (demoRun && Program.DemoRun.StartsWith("rescue"))
                {
                    // A clone of a damaged disk: still revisiting skipped areas, or completed with unreadable areas.
                    bool doneDemo = Program.DemoRun == "rescuedone";
                    SelectMode(JobMode.Clone);
                    setupPanel.Visibility = Visibility.Collapsed;
                    runPanel.Visibility = Visibility.Visible;
                    txtRunTitle.Text = L.T("run.clone");
                    JobSpec demo = new JobSpec(); demo.Mode = JobMode.Clone; demo.Source = "disk:1"; demo.Target = "disk:2";
                    PrepareVisual(demo);
                    RescueResult rr = new RescueResult();
                    rr.BadBytes = 1284096; rr.BudgetBytes = 0;
                    rr.Losses.Add(new long[] { 48318382080L, 4096 });
                    rr.Losses.Add(new long[] { 48318517248L, 1212416 });
                    rr.Losses.Add(new long[] { 211527876608L, 67584 });
                    rr.Areas = 3; rr.Largest = 1212416;
                    if (!doneDemo)
                    {
                        txtRunStatus.Text = L.T("run.step.trim");
                        progress.Value = 994; txtPercent.Text = "99.4%";
                        txtStats.Text = L.F("run.elapsed", Fmt.Size(926L << 30), Fmt.Size(931L << 30), "2:41:07");
                        txtDamage.Text = L.F("run.damage", Fmt.Size(rr.BadBytes), rr.Areas, Fmt.Size(64L << 20));
                        txtDamage.Visibility = Visibility.Visible;
                        ShowDetails(false);
                        ShowToggles(JobMode.Clone);
                        btnCancel.Content = L.T("btn.stop");
                        txtLog.Text = L.F("log.rescue.first", Fmt.Size(48318382080L)) + "\r\n";
                        Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { flowActive = true; BuildFlow(); UpdateMap(0.994, true); }));
                    }
                    else
                    {
                        Brush warn = Res("Warn");
                        txtRunStatus.Text = L.T("run.donedamaged") + "  ·  2:58:44";
                        txtRunStatus.Foreground = warn;
                        progress.Foreground = warn; progress.Value = 1000; txtPercent.Text = "100%";
                        txtStats.Text = L.F("run.elapsed", Fmt.Size(931L << 30), Fmt.Size(931L << 30), "2:58:44");
                        txtDamage.Text = RescueRun.SummaryLine(rr);
                        txtDamage.Visibility = Visibility.Visible;
                        runToggles.Visibility = Visibility.Collapsed;
                        btnCancel.Content = L.T("btn.back");
                        StringBuilder sb = new StringBuilder();
                        sb.Append(L.F("log.clonesummary", Fmt.Size(402L << 30), Fmt.Size(529L << 30))).Append("\r\n");
                        rr.MapPath = @"D:\Tools\DiskDuplicator-logs\rescue-3f9a1c07d2e4b856.map";
                        foreach (string line in RescueRun.ReportLines(rr, delegate(long off) { return off < 200L << 30 ? "D: NTFS" : "E: NTFS"; })) sb.Append(line).Append("\r\n");
                        txtLog.Text = sb.ToString();
                        ShowDetails(true);
                        tileDstBox.BorderBrush = warn; iconDst.Stroke = warn;
                        Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { UpdateMap(1, false); foreach (Border cell in map.Children) cell.Background = warn; }));
                    }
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
                        btnLogFolder.Visibility = Visibility.Visible;      // a failed job offers its diagnostic log
                    }
                }
                else if (demoRun)
                {
                    setupPanel.Visibility = Visibility.Collapsed;
                    runPanel.Visibility = Visibility.Visible;
                    txtRunTitle.Text = L.T("run.backup");
                    txtRunStatus.Text = L.T("run.working");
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
                DispatcherTimer shot = new DispatcherTimer();
                shot.Interval = TimeSpan.FromSeconds(2.3);
                shot.Tick += delegate
                {
                    shot.Stop();
                    RenderTargetBitmap bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    DrawingVisual dv = new DrawingVisual();
                    using (DrawingContext dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(Window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                        dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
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
