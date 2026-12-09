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
            lblOptions, txtPwdHint, txtError, txtImageInfo, txtNoSrc, txtNoDst, txtRunTitle, txtRunStatus, txtPercent, txtStats, txtConfirmTitle, txtConfirmBody;
        readonly FrameworkElement secSrcDisk, secSrcFile, secDstFile, secDstDisk, secPassword, secOptions, panelPwd2, setupPanel, runPanel, overlay;
        readonly ListBox listSrc, listDst;
        readonly TextBox txtSrcFile, txtDstFile, txtLog;
        readonly PasswordBox pwd1, pwd2;
        readonly CheckBox chkCompress, chkVss, chkSmart, chkConfirm;
        readonly ProgressBar progress;
        readonly Canvas flow;
        readonly UniformGrid map;
        readonly Border tileSrcBox, tileDstBox, logBox;
        readonly System.Windows.Shapes.Path iconSrc, iconDst;
        readonly TextBlock txtSrcName, txtSrcSub, txtDstName, txtDstSub;
        readonly Button btnDetails;
        const int MapCells = 192;
        bool flowActive;
        string growingFile;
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
            progress = Get<ProgressBar>("Progress");
            flow = Get<Canvas>("Flow"); map = Get<UniformGrid>("Map");
            tileSrcBox = Get<Border>("TileSrcBox"); tileDstBox = Get<Border>("TileDstBox"); logBox = Get<Border>("LogBox");
            iconSrc = Get<System.Windows.Shapes.Path>("IconSrc"); iconDst = Get<System.Windows.Shapes.Path>("IconDst");
            txtSrcName = Get<TextBlock>("TxtSrcName"); txtSrcSub = Get<TextBlock>("TxtSrcSub");
            txtDstName = Get<TextBlock>("TxtDstName"); txtDstSub = Get<TextBlock>("TxtDstSub");
            btnDetails = Get<Button>("BtnDetails");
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

            navBackup.Checked += delegate { SetMode(JobMode.Backup); };
            navRestore.Checked += delegate { SetMode(JobMode.Restore); };
            navClone.Checked += delegate { SetMode(JobMode.Clone); };
            navVerify.Checked += delegate { SetMode(JobMode.Verify); };
            btnLang.Click += delegate { L.Ru = !L.Ru; ApplyTexts(); RefreshDisks(); UpdateImageInfo(); };
            btnRefresh.Click += delegate { RefreshDisks(); };
            btnBrowseSrc.Click += delegate { BrowseSource(); };
            btnBrowseDst.Click += delegate { BrowseTarget(); };
            btnStart.Click += delegate { OnStart(); };
            btnCancel.Click += delegate { OnCancelOrBack(); };
            btnConfirmCancel.Click += delegate { overlay.Visibility = Visibility.Collapsed; pending = null; };
            btnConfirmOk.Click += delegate { overlay.Visibility = Visibility.Collapsed; JobSpec s = pending; pending = null; if (s != null) StartJob(s); };
            chkConfirm.Checked += delegate { btnConfirmOk.IsEnabled = true; };
            chkConfirm.Unchecked += delegate { btnConfirmOk.IsEnabled = false; };
            chkVss.Checked += delegate { chkSmart.IsEnabled = true; };
            chkVss.Unchecked += delegate { chkSmart.IsEnabled = false; };
            txtSrcFile.LostFocus += delegate { UpdateImageInfo(); };

            timer.Interval = TimeSpan.FromMilliseconds(200);
            timer.Tick += delegate { OnTick(); };

            txtVersion.Text = "v" + Program.Version;
            ApplyTexts();
            RefreshDisks();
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
            secOptions.Visibility = Vis(mode == JobMode.Backup || mode == JobMode.Clone);
            chkCompress.Visibility = Vis(mode == JobMode.Backup);

            lblSrcDisk.Text = L.T("lbl.srcdisk"); lblDstDisk.Text = L.T("lbl.dstdisk");
            lblSrcFile.Text = L.T("lbl.srcfile"); lblDstFile.Text = L.T("lbl.dstfile");
            lblPassword.Text = L.T("lbl.password"); lblPassword2.Text = L.T("lbl.password2");
            lblOptions.Text = L.T("lbl.options");
            txtPwdHint.Text = L.T(mode == JobMode.Backup ? "hint.password" : "hint.password.open");
            chkCompress.Content = L.T("opt.compress"); chkVss.Content = L.T("opt.vss"); chkSmart.Content = L.T("opt.smart");
            btnBrowseSrc.Content = L.T("btn.browse"); btnBrowseDst.Content = L.T("btn.browse");
            btnRefresh.Content = L.T("btn.refresh");
            txtNoSrc.Text = L.T("nodisks"); txtNoDst.Text = L.T("nodisks");
            btnConfirmCancel.Content = L.T("btn.cancel"); btnConfirmOk.Content = L.T("confirm.ok");
            chkConfirm.Content = L.T("confirm.check");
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

        void SetNavEnabled(bool on)
        {
            navBackup.IsEnabled = on; navRestore.IsEnabled = on; navClone.IsEnabled = on; navVerify.IsEnabled = on;
            btnLang.IsEnabled = on;
        }

        void StartJob(JobSpec spec)
        {
            setupPanel.Visibility = Visibility.Collapsed;
            runPanel.Visibility = Visibility.Visible;
            SetNavEnabled(false);
            txtRunTitle.Text = L.T("run." + spec.Mode.ToString().ToLowerInvariant());
            txtRunStatus.Text = L.T("run.preparing");
            txtRunStatus.Foreground = (Brush)Window.FindResource("Muted");
            progress.Foreground = (Brush)Window.FindResource("Accent");
            progress.Value = 0;
            txtPercent.Text = "0%";
            txtStats.Text = "";
            txtLog.Clear();
            ShowDetails(false);
            PrepareVisual(spec);
            btnCancel.Content = L.T("btn.stop");
            btnCancel.IsEnabled = true;
            samples.Clear();

            cts = new CancellationTokenSource();
            ctx = new JobContext();
            ctx.Cancel = cts.Token;
            ctx.Log = delegate(string line) { logQueue.Enqueue(line); };
            started = DateTime.UtcNow;
            running = true;
            JobContext c = ctx;
            task = Task.Factory.StartNew(delegate { Jobs.Run(spec, c); }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            timer.Start();
        }

        const string IconDisk = "M4,5 h16 a2,2 0 0 1 2,2 v10 a2,2 0 0 1 -2,2 h-16 a2,2 0 0 1 -2,-2 v-10 a2,2 0 0 1 2,-2 z M2,13 h20 M17.5,16 h0.5 M6,16 h5";
        const string IconFile = "M6,2 h8 l5,5 v13 a2,2 0 0 1 -2,2 h-11 a2,2 0 0 1 -2,-2 v-16 a2,2 0 0 1 2,-2 z M14,2 v5 h5 M8,13 h8 M8,17 h5";
        const string IconCheck = "M12,2 a10,10 0 1 0 0.01,0 z M7.5,12.5 l3,3 l6,-6.5";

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
            long done = ctx.Done, total = ctx.Total;
            DateTime now = DateTime.UtcNow;
            if (total > 0)
            {
                double f = Math.Min(1.0, (double)done / total);
                progress.Value = f * 1000;
                txtPercent.Text = (f * 100).ToString("0.0") + "%";
                if (!flowActive && done > 0 && !task.IsCompleted) { flowActive = true; BuildFlow(); }
                UpdateMap(f, true);
                if (growingFile != null)
                {
                    try { FileInfo fi = new FileInfo(growingFile); if (fi.Exists) txtDstSub.Text = Fmt.Size(fi.Length); } catch (Exception) { }
                }
                if (!task.IsCompleted && done > 0 && txtRunStatus.Text == L.T("run.preparing")) txtRunStatus.Text = L.T("run.working");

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

        void Finish()
        {
            timer.Stop();
            running = false;
            Exception err = task.Exception != null ? task.Exception.GetBaseException() : null;
            bool cancelled = task.IsCanceled || err is OperationCanceledException;
            if (cancelled)
            {
                txtRunStatus.Text = L.T("run.cancelled");
                logQueue.Enqueue(L.T("log.cancelled"));
            }
            else if (err != null)
            {
                txtRunStatus.Text = L.T("run.failed") + ": " + err.Message;
                txtRunStatus.Foreground = (Brush)Window.FindResource("Danger");
                progress.Foreground = (Brush)Window.FindResource("Danger");
                logQueue.Enqueue(L.F("log.error", err.Message));
            }
            else
            {
                txtRunStatus.Text = L.T("run.done") + "  ·  " + Fmt.Time(DateTime.UtcNow - started);
                txtRunStatus.Foreground = (Brush)Window.FindResource("Good");
                progress.Foreground = (Brush)Window.FindResource("Good");
                progress.Value = 1000;
                txtPercent.Text = "100%";
            }
            flowActive = false;
            BuildFlow();
            bool good = !cancelled && err == null;
            Brush end = (Brush)Window.FindResource(good ? "Good" : err != null ? "Danger" : "Muted");
            if (good) UpdateMap(1, false);
            else if (mapFilled >= 0 && mapFilled < MapCells) { Border cur = (Border)map.Children[mapFilled]; cur.BeginAnimation(UIElement.OpacityProperty, null); cur.Background = end; }
            if (good) foreach (Border cell in map.Children) cell.Background = end;
            tileDstBox.BorderBrush = end;
            iconDst.Stroke = end;
            DrainLog();
            btnCancel.Content = L.T("btn.back");
            btnCancel.IsEnabled = true;
            cts.Dispose();
            cts = null;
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
            runPanel.Visibility = Visibility.Collapsed;
            setupPanel.Visibility = Visibility.Visible;
            SetNavEnabled(true);
            pwd1.Clear(); pwd2.Clear();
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
                if (demoRun)
                {
                    setupPanel.Visibility = Visibility.Collapsed;
                    runPanel.Visibility = Visibility.Visible;
                    txtRunTitle.Text = L.T("run.backup");
                    txtRunStatus.Text = L.T("run.working");
                    progress.Value = 427; txtPercent.Text = "42.7%";
                    txtStats.Text = L.F("run.stats", Fmt.Size(398L << 30), Fmt.Size(931L << 30), Fmt.Size(412L << 20), "11:02");
                    JobSpec demo = new JobSpec(); demo.Mode = JobMode.Backup; demo.Source = "disk:0"; demo.Target = @"D:\Backups\system.ddup";
                    ShowDetails(false);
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
