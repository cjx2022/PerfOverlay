using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    public partial class SettingsWindow : Window
    {
        private AppSettings _s = new AppSettings();
        // 必须是 true：XAML 解析期 SldOpacity 设 Maximum 就会触发 ValueChanged，
        // 那一刻其它控件还没构造出来，Collect() 必然 NRE。
        private bool _loading = true;
        private bool _allowClose;
        /// <summary>浮窗此刻是否可见。托盘开关的可用性由它决定（互斥约束）。
        /// 默认 true：面板被单独构造（探针、配图）时不能一上来就是灰的。</summary>
        private bool _overlayVisible = true;
        /// <summary>采集端引用，只用来查 CT 状态和装完驱动后重新探测。</summary>
        private MonitorHost _host;
        /// <summary>配图模式：状态行与按钮改成固定值，避免截图带上本机真实状态。</summary>
        private bool _shotMode;
        /// <summary>面板开着时每秒刷新一次采集状态：恢复过程是动态的，静态文字等于没提示。</summary>
        private DispatcherTimer _statusTimer;

        /// <summary>
        /// 横/竖排按钮的当前形态。按钮的两段文字是靠颜色表达的（当前 = 强调色），
        /// 控件本身没有「选中」这个概念，所以状态存在这里，Bind / Collect 都读它。
        /// </summary>
        private bool _layoutColumn;

        // 状态点三色。缓存成静态画刷：每秒 new 一个 SolidColorBrush 是白扔 GC。
        private static readonly Brush StatusOk = Frozen(Color.FromRgb(0x2C, 0xBF, 0x6E));
        private static readonly Brush StatusWarn = Frozen(Color.FromRgb(0xF5, 0xA6, 0x23));
        private static readonly Brush StatusBad = Frozen(Color.FromRgb(0xE5, 0x48, 0x4D));

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public event EventHandler<AppSettings> SettingsChanged;
        /// <summary>0=左上 1=中上 2=右上。参数是选中的档位。</summary>
        public event EventHandler<int> PositionPicked;
        /// <summary>参数是目标屏幕序号（0 基）。</summary>
        public event EventHandler<int> ScreenPicked;
        public event EventHandler ExitRequested;

        public SettingsWindow()
        {
            InitializeComponent();

            // 标题栏上的产品名后面挂版本号：出问题时一眼知道在跑哪一版
            RefreshProductTag();

            // logo 要按当前有效主题取深浅两套；构造期 DPI 还不可靠，Loaded 时再校准一次
            ApplyLogo();
            Loaded += (s, a) => ApplyLogo();

            RefreshLangUi();

            // 定宽必须紧跟在 RefreshLangUi 之后、第一次布局之前：
            // 切换语言时按钮宽度不变，用户点「中/Eng」才不会有整排按钮平移的跳动。
            LockFooterWidths();
            LockLabelColumn();

            // 采集状态是活的：自动恢复会在后台把「恢复中 → 采集中」走一遍，
            // 面板必须自己跟着变，否则用户盯着一个「采集中」看不出程序到底有没有在救。
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _statusTimer.Tick += (s, a) =>
            {
                if (!IsVisible) { _statusTimer.Stop(); return; }
                UpdateFrameStatus(_host);
            };
            IsVisibleChanged += (s, a) =>
            {
                if (IsVisible) _statusTimer.Start();
                else _statusTimer.Stop();
            };
        }

        /// <summary>诊断用：三个位置按钮，供「等宽、不越界」的断言。</summary>
        public System.Windows.FrameworkElement[] PositionButtons()
        {
            return new System.Windows.FrameworkElement[] { PosLeft, PosCenter, PosRight };
        }

        /// <summary>诊断用：取三档按钮模板里那圈 Border 的实际参数与位置。</summary>
        public string PosBorderDebug()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var b in PositionButtons())
            {
                var ctrl = b as System.Windows.Controls.Control;
                var bd = ctrl == null ? null : ctrl.Template.FindName("Bd", ctrl) as System.Windows.Controls.Border;
                var p = b.TransformToAncestor(this).Transform(new System.Windows.Point(0, 0));
                sb.Append(b.Name).Append(":x=").Append(p.X.ToString("0.0"))
                  .Append(",w=").Append(b.ActualWidth.ToString("0.0"))
                  .Append(",r=").Append(bd == null ? "?" : bd.CornerRadius.ToString())
                  .Append(",t=").Append(bd == null ? "?" : bd.BorderThickness.ToString())
                  .Append("  ");
            }
            double kids = 0;
            foreach (var c in PosRow.Children)
            {
                var fe = c as System.Windows.FrameworkElement;
                if (fe == null) continue;
                kids += fe.ActualWidth + fe.Margin.Left + fe.Margin.Right;
            }
            sb.Append(" | PosRow:x=").Append(PosRow.TransformToAncestor(this).Transform(new System.Windows.Point(0, 0)).X.ToString("0.0"))
              .Append(",w=").Append(PosRow.ActualWidth.ToString("0.0"))
              .Append(",kids=").Append(kids.ToString("0.0"))
              .Append(",align=").Append(PosRow.HorizontalAlignment);
            return sb.ToString();
        }

        /// <summary>
        /// 诊断用：按钮组的「富余宽度」= PosRow 实际宽 - 三枚按钮含外边距的总宽。
        ///
        /// 判断首枚按钮的左边框会不会被裁，靠的不是 HorizontalAlignment 枚举值，
        /// 而是**列到底够不够宽**：富余为负就说明按钮组溢出容器，
        /// WPF 会把贴着边界那一侧（首枚）的 1px 边框和圆角裁掉。
        /// 这条比「对齐方式是不是 Left」更能反映真实原因 —— 换成 Stretch 也能过。
        /// </summary>
        public double PosRowSlack
        {
            get
            {
                double kids = 0;
                foreach (var c in PosRow.Children)
                {
                    var fe = c as System.Windows.FrameworkElement;
                    if (fe == null) continue;
                    kids += fe.ActualWidth + fe.Margin.Left + fe.Margin.Right;
                }
                return PosRow.ActualWidth - kids;
            }
        }

        /// <summary>诊断用：位置按钮组必须左对齐，右对齐会裁掉首枚按钮的左边框。</summary>
        public System.Windows.HorizontalAlignment PosRowAlignment { get { return PosRow.HorizontalAlignment; } }

        /// <summary>诊断用：整排「位置」行（含最左边的屏幕切换段）。</summary>
        public System.Windows.FrameworkElement PosRowElement { get { return PosRow; } }

        /// <summary>诊断用：「文字颜色 / Text color」文字末尾到第一个色块左边缘的间距。</summary>
        public double ColorLabelGap()
        {
            var r = TxtTextColor.TransformToAncestor(this).Transform(new System.Windows.Point(TxtTextColor.ActualWidth, 0));
            var s = Sw0.TransformToAncestor(this).Transform(new System.Windows.Point(0, 0));
            return s.X - r.X;
        }

        /// <summary>诊断用：四张卡片的实际布局矩形，供「是否对齐」的数值断言。</summary>
        public System.Windows.FrameworkElement[] Cards()
        {
            return new System.Windows.FrameworkElement[] { CardDisplay, CardAppearance, CardBehavior, CardFrame };
        }

        /// <summary>
        /// 诊断用：四张卡的标题，顺序与 <see cref="Cards"/> 一一对应。
        /// 标题「在不在卡内左上」不能靠看截图 —— 四张卡等高而内容高矮不同，
        /// 只要外面套了 VerticalAlignment=Center，标题就会被推到中间，
        /// 肉眼看像是"稍微靠下"，量出来能差三十多个 DIP。
        /// </summary>
        public System.Windows.FrameworkElement[] Titles()
        {
            return new System.Windows.FrameworkElement[] { TxtTitleDisplay, TxtTitleAppearance, TxtTitleBehavior, TxtTitleFrame };
        }

        /// <summary>诊断用：CT 行（开关 + 感叹号）。感叹号平时是 Collapsed，断言要临时点亮它。</summary>
        public System.Windows.FrameworkElement[] TempRow()
        {
            return new System.Windows.FrameworkElement[] { ChkCpuTemp, BtnTempWarn };
        }

        /// <summary>
        /// 诊断用：显示项目卡里的十个开关，顺序是「左列 5 个 + 右列 5 个」。
        /// 两列布局光看截图会漏掉文字被压窄、列间重叠这类问题，必须有 rect 可量。
        /// </summary>
        public System.Windows.FrameworkElement[] MetricSwitches()
        {
            return new System.Windows.FrameworkElement[]
            { ChkCpu, ChkMem, ChkFps, ChkLow, ChkFrameTime, ChkVram, ChkClock, ChkGpu, ChkCpuTemp, ChkGpuTemp };
        }

        /// <summary>
        /// 诊断用：「行为」卡里的四个开关，顺序是「左列 2 个 + 右列 2 个」。
        /// 它们从竖排四行改成两列两行，两列是否对齐、文字是否被压窄都必须能量。
        /// </summary>
        public System.Windows.FrameworkElement[] BehaviorSwitches()
        {
            return new System.Windows.FrameworkElement[] { ChkLock, ChkThrough, ChkStartup, ChkTray };
        }

        /// <summary>诊断用：底栏（语言 / 版本与更新 / 恢复默认 / 完成）。</summary>
        public System.Windows.FrameworkElement FooterRowElement { get { return FooterRow; } }

        /// <summary>
        /// 诊断用：底栏四个按钮，顺序 = 语言 / 版本与更新 / 恢复默认 / 完成。
        /// 切换语言时它们的文案宽度全都会变，「右对齐 StackPanel」下就会整排左右平移。
        /// </summary>
        public System.Windows.FrameworkElement[] FooterButtons()
        {
            return new System.Windows.FrameworkElement[] { BtnLang, BtnAbout, BtnDefaults, BtnDone };
        }

        /// <summary>
        /// 诊断用：全窗「会随语言重排」的控件几何快照。
        /// 格式 name:x,y,w,h;，切换语言前后各取一次、逐项比对，
        /// 就能把「按钮漂移」这种肉眼只能说"感觉动了"的问题变成毫米级差值。
        /// 只取有名字的固定控件，不遍历整棵树 —— 依赖采样的东西（状态行文字）本来就会变。
        /// </summary>
        public string GeometrySnapshot()
        {
            var sb = new System.Text.StringBuilder();
            Action<string, System.Windows.FrameworkElement> add = (name, fe) =>
            {
                if (fe == null) return;
                System.Windows.Point p;
                try { p = fe.TransformToAncestor(this).Transform(new System.Windows.Point(0, 0)); }
                catch (Exception) { return; }
                sb.Append(name).Append(':')
                  .Append(p.X.ToString("0.0")).Append(',')
                  .Append(p.Y.ToString("0.0")).Append(',')
                  .Append(fe.ActualWidth.ToString("0.0")).Append(',')
                  .Append(fe.ActualHeight.ToString("0.0")).Append(';');
            };

            string[] footerNames = { "BtnLang", "BtnAbout", "BtnDefaults", "BtnDone" };
            var fb = FooterButtons();
            for (int i = 0; i < fb.Length; i++) add(footerNames[i], fb[i]);

            string[] posNames = { "PosLeft", "PosCenter", "PosRight" };
            var pb = PositionButtons();
            for (int i = 0; i < pb.Length; i++) add(posNames[i], pb[i]);

            string[] behNames = { "ChkLock", "ChkThrough", "ChkStartup", "ChkTray" };
            var bs = BehaviorSwitches();
            for (int i = 0; i < bs.Length; i++) add(behNames[i], bs[i]);

            string[] metNames = { "ChkCpu", "ChkMem", "ChkFps", "ChkLow", "ChkFrameTime",
                                  "ChkVram", "ChkClock", "ChkGpu", "ChkCpuTemp", "ChkGpuTemp" };
            var ms = MetricSwitches();
            for (int i = 0; i < ms.Length; i++) add(metNames[i], ms[i]);

            string[] cardNames = { "CardDisplay", "CardAppearance", "CardBehavior", "CardFrame" };
            var cs = Cards();
            for (int i = 0; i < cs.Length; i++) add(cardNames[i], cs[i]);

            add("TxtTextColor", TxtTextColor);
            add("HotkeyBox", HotkeyBox);
            return sb.ToString();
        }

        /// <summary>
        /// 诊断用：开关的「轨道」矩形 —— 光比 CheckBox 的 Top 是不够的。
        /// CheckBox 高度由内容撑开，同一行左右两个高度不等时（文字换行）Top 相同
        /// 而轨道中心差一截，肉眼就是「左右两列开关没对齐」。
        /// </summary>
        public System.Windows.FrameworkElement[] SwitchTracks()
        {
            var list = new System.Collections.Generic.List<System.Windows.FrameworkElement>();
            var all = new System.Collections.Generic.List<System.Windows.FrameworkElement>();
            all.AddRange(MetricSwitches());
            all.AddRange(BehaviorSwitches());
            foreach (var fe in all)
            {
                var cb = fe as System.Windows.Controls.Control;
                if (cb == null) continue;
                var track = cb.Template == null ? null : cb.Template.FindName("Track", cb) as System.Windows.FrameworkElement;
                list.Add(track);
            }
            return list.ToArray();
        }

        /// <summary>诊断用：语言按钮，以及它里面「中」「Eng」两个词（验字色按当前语言区分）。</summary>
        public System.Windows.FrameworkElement LangButtonElement { get { return BtnLang; } }
        public System.Windows.Controls.TextBlock[] LangSegments()
        {
            return new System.Windows.Controls.TextBlock[] { TxtLangZh, TxtLangEn };
        }

        /// <summary>
        /// 诊断用：走一遍和用户点按钮完全相同的路径（不是另写一份「切语言」），
        /// 返回切换后的语言。自检靠它证明按钮真的接上了，而不只是长得对。
        /// </summary>
        public string ToggleLanguageForAudit()
        {
            OnLangClick(BtnLang, new RoutedEventArgs());
            UpdateLayout();
            return L10n.Current;
        }

        /// <summary>诊断用：横/竖排按钮的两段文字（字色互换 = 当前形态的表达方式）。</summary>
        public System.Windows.Controls.TextBlock[] LayoutSegments()
        {
            return new System.Windows.Controls.TextBlock[] { TxtLayoutRow, TxtLayoutCol };
        }

        /// <summary>
        /// 诊断用：走真实点击链路切一次横/竖排，返回切换后的形态。
        /// 必须点真控件 —— 直接改字段测不出「按钮有没有接线」。
        /// </summary>
        /// <summary>诊断用：当前形态（true = 竖排）。探针要先读它，不能假设一定是横排 ——
        /// 用户点过竖排之后 settings.json 里就是 true，硬假设横排会把正常的切换判成 FAIL。</summary>
        public bool ColumnLayoutForAudit { get { return _layoutColumn; } }

        public bool ToggleLayoutForAudit()
        {
            OnLayoutClick(BtnLayout, new RoutedEventArgs());
            UpdateLayout();
            return _layoutColumn;
        }

        /// <summary>诊断用：标题栏左侧 logo 与它右边的标题文字，用来验「画出来了且没压字」。</summary>
        public System.Windows.FrameworkElement[] HeaderLogoRow()
        {
            return new System.Windows.FrameworkElement[] { ImgLogo, TxtTitle };
        }

        /// <summary>诊断用：标题文字的原文与右侧版本标签的原文，用来验「产品名不重复」。</summary>
        public string[] HeaderTexts()
        {
            return new[] { TxtTitle.Text, TxtProduct.Text };
        }

        /// <summary>诊断用：「以管理员身份启动」（未授权时才显示，测量时要临时点亮它）。</summary>
        public System.Windows.FrameworkElement ElevateButtonElement { get { return BtnElevate; } }

        /// <summary>诊断用：帧数采集卡里那条实时状态文字与它的圆点。</summary>
        public System.Windows.FrameworkElement[] FrameStatusRow()
        {
            return new System.Windows.FrameworkElement[] { DotStatus, TxtFrameStatus };
        }

        /// <summary>诊断用：内容区根（不含标题栏），按钮越界检查以它为右边界。</summary>
        public System.Windows.FrameworkElement ContentArea { get { return ContentRoot; } }

        /// <summary>
        /// 诊断用：主题三档（浅色 / 深色 / 跟随系统）。带上缩略图后这一排变宽不少，
        /// 是最容易被挤窄或顶出卡片右界的一行，必须有 rect 可量。
        /// </summary>
        public System.Windows.FrameworkElement[] ThemeSegments()
        {
            return new System.Windows.FrameworkElement[] { SegThemeLight, SegThemeDark, SegThemeAuto };
        }

        /// <summary>
        /// 诊断用：外观卡片最后一行 —— 描边开关 + 横/竖排按钮。
        /// 按钮是贴右的新控件，最容易在英文下顶出卡片内右界，或与开关文字压在一起。
        /// </summary>
        public System.Windows.FrameworkElement[] OutlineRow()
        {
            return new System.Windows.FrameworkElement[] { ChkOutline, BtnLayout };
        }

        /// <summary>
        /// 诊断用：内容在给定宽度下需要多高。窗口是 SizeToContent=Height，
        /// 所以这个值应当等于 ActualHeight；两者一致就说明没有被裁掉、
        /// 也不需要滚动条。
        /// </summary>
        public Size MeasureContentHeight()
        {
            var root = Content as FrameworkElement;
            if (root == null) return new Size(0, 0);
            root.Measure(new Size(Width, double.PositiveInfinity));
            return root.DesiredSize;
        }

        /// <summary>
        /// 诊断用：把窗口挪到屏幕外。配合 PrintWindow 抓图，
        /// 测试期间不在用户眼前闪一下、也不抢焦点。
        /// </summary>
        public void MoveOffscreen()
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -4200;
            Top = 0;
        }

        /// <summary>把配置灌进控件（不触发保存）。</summary>
        public void Bind(AppSettings settings)
        {
            _s = settings.Clone();
            _loading = true;

            // logo 固定蓝底（不随主题换），这里重取一次只为跟着 DPI 走
            ApplyLogo();

            ChkCpu.IsChecked = _s.ShowCpu;
            ChkMem.IsChecked = _s.ShowMemory;
            ChkFps.IsChecked = _s.ShowFps;
            ChkLow.IsChecked = _s.ShowLowFps;
            ChkFrameTime.IsChecked = _s.ShowFrameTime;
            ChkVram.IsChecked = _s.ShowVram;
            ChkClock.IsChecked = _s.ShowClock;
            ChkGpu.IsChecked = _s.ShowGpu;
            ChkCpuTemp.IsChecked = _s.ShowCpuTemp;
            ChkGpuTemp.IsChecked = _s.ShowGpuTemp;

            if (_s.SizeMode == "S") SegS.IsChecked = true;
            else if (_s.SizeMode == "L") SegL.IsChecked = true;
            else SegM.IsChecked = true;

            if (_s.RefreshMs <= 250) SegR250.IsChecked = true;
            else if (_s.RefreshMs <= 500) SegR500.IsChecked = true;
            else if (_s.RefreshMs <= 1000) SegR1000.IsChecked = true;
            else SegR2000.IsChecked = true;

            string theme = ThemeManager.Resolve(_s.Theme);
            bool isAuto = string.Equals((_s.Theme ?? "").Trim(), ThemeManager.Auto, StringComparison.OrdinalIgnoreCase);
            if (isAuto) SegThemeAuto.IsChecked = true;
            else if (theme == ThemeManager.Dark) SegThemeDark.IsChecked = true;
            else SegThemeLight.IsChecked = true;

            SldOpacity.Value = _s.Opacity;
            TxtOpacity.Text = ((int)Math.Round(_s.Opacity * 100)).ToString() + "%";

            SelectColor(_s.TextColor);
            ChkOutline.IsChecked = _s.ShowOutline;

            _layoutColumn = _s.ColumnLayout;


            ChkLock.IsChecked = _s.LockPosition;
            ChkThrough.IsChecked = _s.ClickThrough;
            ChkTray.IsChecked = _s.ShowTrayIcon;
            ShowHotkey(_s.Hotkey, false, null);
            SetPositionMode(-1);

            // 以注册表实际状态为准：用户可能在别处删过启动项
            ChkStartup.IsChecked = StartupHelper.IsEnabled;

            _overlayVisible = _s.OverlayVisible;
            _loading = false;
            RefreshPrivilegeUi();
            RefreshLangUi();
            RefreshLayoutUi();
            ApplyTrayLock();
        }

        /// <summary>
        /// 互斥约束：浮窗隐藏时，托盘图标是唯一入口，开关不允许关。
        ///
        /// 以前只在 App 层做「两个都关了就把托盘再打开」的兜底 ——
        /// 面板上勾选会被 Bind 重刷弹回去，用户看到的是「点了没反应」，
        /// 而不是「这里不允许」。现在把约束放到界面本身：开关灰掉 + tooltip 说明原因。
        /// 兜底仍然保留，覆盖「配置被手改」和「先关托盘再按热键」这两条界面拦不住的路径。
        /// </summary>
        private void ApplyTrayLock()
        {
            // RefreshLangUi 在 XAML 解析期也可能被调到（语言事件先于控件构造完成），
            // 那时 ChkTray 还是 null —— 判空放这里，比在每个调用点加条件可靠。
            if (ChkTray == null) return;
            bool overlayVisible = _overlayVisible;
            ChkTray.IsEnabled = overlayVisible;
            ChkTray.ToolTip = L10n.T(overlayVisible ? "L.TrayIconTip" : "L.TrayIconLocked");
        }

        /// <summary>
        /// 浮窗可见性变了（面板开着时按热键、点托盘菜单都会走到这里）。
        /// 不刷新的话，面板上的托盘开关还停在打开前的状态，用户会在一个已经失效的开关上点来点去。
        /// </summary>
        public void SetOverlayVisible(bool visible)
        {
            _overlayVisible = visible;
            if (!IsLoaded) return;
            ApplyTrayLock();
        }

        /// <summary>诊断用：托盘开关此刻是否可操作。</summary>
        public bool TraySwitchEnabledForAudit { get { return ChkTray.IsEnabled; } }

        /// <summary>诊断用：托盘开关当前的 tooltip 文案（随可见性在两句之间切换）。</summary>
        public string TrayTipForAudit { get { return ChkTray.ToolTip == null ? "" : ChkTray.ToolTip.ToString(); } }

        /// <summary>诊断用：把浮窗可见性状态灌进面板（等价于浮窗被隐藏/显示）。</summary>
        public void ApplyOverlayVisibilityForAudit(bool visible)
        {
            SetOverlayVisible(visible);
            ApplyTrayLock();
        }

        /// <summary>
        /// 配图专用：把面板里两处「读系统真实状态」的地方改成固定值 ——
        /// 开机自启（注册表）与帧数采集（实时探测结果）。否则 README 截图里会带上
        /// 本机是否已授权、是否已设自启的痕迹，而且每次生成还不一样。
        /// 只在 ReadmeShot 里调用，正常运行路径不受影响。
        /// </summary>
        internal void ApplyShotState(bool startupEnabled)
        {
            _shotMode = true;
            ChkStartup.IsChecked = startupEnabled;

            DotStatus.Fill = StatusOk;
            TxtFrameStatus.Text = L10n.T("L.StCapturing");
            TxtTarget.Text = "msedge.exe  (12044)";
            BtnElevate.Visibility = Visibility.Collapsed;
            BtnRecover.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 刷新「帧数采集」卡的状态。
        ///
        /// 这里读的是**采集管道**的健康度（host.FramesHealth），不是「当前画面有没有帧」：
        /// 后者在桌面上静止时本来就是 0，用它做状态会让人以为程序坏了。
        /// 文案按状态给下一步：能自己好的说「正在恢复」，救不回来的才让用户点「恢复」。
        /// </summary>
        public void UpdateFrameStatus(MonitorHost host)
        {
            if (host == null) return;

            _host = host;

            bool can = PrivilegeHelper.CanCaptureFrames;
            string health = host.FramesHealth ?? "";
            string note = host.FramesHealthNote ?? "";

            // 采集目标：实时显示采集器锁定的进程（名字 + PID），没有目标时直说原因。
            // 每秒刷新，所以前台一换窗口这里就跟着变；PID 露出来是为了和任务管理器对得上。
            string tgt = host.FramesTarget ?? "";
            int tgtPid = host.FramesTargetPid;
            if (tgt.Length == 0)
                TxtTarget.Text = L10n.T("L.TargetNone");
            else
                TxtTarget.Text = tgtPid > 0 ? (tgt + "  (" + tgtPid + ")") : tgt;

            if (!host.Frames.PresentMonFound)
            {
                SetStatus(StatusBad, L10n.T("L.StNoPresentMon"));
            }
            else if (!can)
            {
                SetStatus(StatusWarn, L10n.T("L.StNoAuth"));
            }
            else if (health == "ok")
            {
                SetStatus(StatusOk, L10n.T("L.StCapturing"));
            }
            else if (health == "starting")
            {
                SetStatus(StatusWarn, L10n.T("L.StStarting"));
            }
            else if (health == "recovering")
            {
                SetStatus(StatusWarn, L10n.T("L.StRecovering"));
            }
            else if (health == "starved" || health == "stalled")
            {
                SetStatus(StatusWarn, L10n.F("L.StAutoRecover", note.Length > 0 ? note : L10n.T("L.StNoOutput")));
            }
            else if (health == "exhausted")
            {
                // 自动恢复已经连着失败多次：退避到 60 秒一轮，别让用户干等，直接给按钮
                SetStatus(StatusBad, L10n.F("L.StRetry", note.Length > 0 ? note : L10n.T("L.StExhausted")));
            }
            else
            {
                // 兜底：健康度还没算出来（启动最初的一瞬）
                SetStatus(host.FramesRunning ? StatusOk : StatusBad,
                          host.FramesRunning ? L10n.T("L.StCapturing") : L10n.F("L.StStartFailed", host.FramesDiagnostic));
            }

            RefreshPrivilegeUi();
            RefreshTempUi();
        }

        private void SetStatus(Brush dot, string text)
        {
            DotStatus.Fill = dot;
            TxtFrameStatus.Text = text;
        }

        private void RefreshPrivilegeUi()
        {
            if (_shotMode) return;

            bool can = PrivilegeHelper.CanCaptureFrames;

            // 有采集权限时「以管理员身份启动」就没有意义了，那个位置让给「恢复」；
            // 没权限时反过来——恢复按钮点了也建不起会话，只会让人白点一次。
            BtnElevate.IsEnabled = !PrivilegeHelper.IsElevated;
            BtnElevate.Visibility = can ? Visibility.Collapsed : Visibility.Visible;
            BtnRecover.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 手动恢复采集。只置一个请求标志：真正拆会话/重建采集的动作在采样线程上做，
        /// 采集对象的生命周期归那条线程管，UI 线程直接动手会和它抢。
        /// </summary>
        private void OnRecoverClick(object sender, RoutedEventArgs e)
        {
            if (_host == null) return;

            _host.RequestRecovery();
            SetStatus(StatusWarn, L10n.T("L.StRecovering"));

            // 恢复本身很快，但按钮要按住两秒：否则连点会把刚建起来的会话又拆掉
            BtnRecover.IsEnabled = false;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (s, a) =>
            {
                t.Stop();
                BtnRecover.IsEnabled = true;
            };
            t.Start();
        }

        /// <summary>
        /// 温度项的感叹号只在「确实卡住了、而且用户能动手解决」时出现：
        ///   not_installed → 该装组件
        ///   no_access     → 装好了但缺管理员
        /// 其它状态（读得到、架构不支持、装了也读不到）都不打扰 —— 原因写在浮窗 tooltip 里。
        /// </summary>
        private void RefreshTempUi()
        {
            if (BtnTempWarn == null) return;

            if (_host == null || ChkCpuTemp.IsChecked != true)
            {
                BtnTempWarn.Visibility = Visibility.Collapsed;
                return;
            }

            string state = _host.CpuTempState;
            if (state == "not_installed")
            {
                BtnTempWarn.Visibility = Visibility.Visible;
                BtnTempWarn.ToolTip = L10n.T("L.TempNeedDriver");
            }
            else if (state == "no_access")
            {
                BtnTempWarn.Visibility = Visibility.Visible;
                BtnTempWarn.ToolTip = L10n.T("L.TempNeedAdmin");
            }
            else
            {
                BtnTempWarn.Visibility = Visibility.Collapsed;
            }
        }

        private void OnTempWarnClick(object sender, RoutedEventArgs e)
        {
            if (_host == null) return;

            var mode = _host.CpuTempState == "no_access"
                ? DriverPromptWindow.Mode.Elevate
                : DriverPromptWindow.Mode.Install;

            DriverPromptWindow.ShowPrompt(this, mode, delegate
            {
                _host.ResetCpuTempProbe();
                RefreshTempUi();
            });

            RefreshTempUi();
        }

        // ==================================================================

        private void Collect()
        {
            _s.ShowCpu = ChkCpu.IsChecked == true;
            _s.ShowMemory = ChkMem.IsChecked == true;
            _s.ShowFps = ChkFps.IsChecked == true;
            _s.ShowLowFps = ChkLow.IsChecked == true;
            _s.ShowFrameTime = ChkFrameTime.IsChecked == true;
            _s.ShowVram = ChkVram.IsChecked == true;
            _s.ShowClock = ChkClock.IsChecked == true;
            _s.ShowGpu = ChkGpu.IsChecked == true;
            _s.ShowCpuTemp = ChkCpuTemp.IsChecked == true;
            _s.ShowGpuTemp = ChkGpuTemp.IsChecked == true;

            if (SegS.IsChecked == true) _s.SizeMode = "S";
            else if (SegL.IsChecked == true) _s.SizeMode = "L";
            else _s.SizeMode = "M";

            if (SegR250.IsChecked == true) _s.RefreshMs = 250;
            else if (SegR500.IsChecked == true) _s.RefreshMs = 500;
            else if (SegR1000.IsChecked == true) _s.RefreshMs = 1000;
            else _s.RefreshMs = 2000;

            if (SegThemeDark.IsChecked == true) _s.Theme = ThemeManager.Dark;
            else if (SegThemeAuto.IsChecked == true) _s.Theme = ThemeManager.Auto;
            else _s.Theme = ThemeManager.Light;

            _s.Opacity = SldOpacity.Value;
            _s.ShowOutline = ChkOutline.IsChecked == true;
            _s.ColumnLayout = _layoutColumn;

            var picked = CheckedColor();
            if (picked != null) _s.TextColor = picked;
            _s.LockPosition = ChkLock.IsChecked == true;
            _s.ClickThrough = ChkThrough.IsChecked == true;
            _s.ShowTrayIcon = ChkTray.IsChecked == true;
            _s.StartWithWindows = ChkStartup.IsChecked == true;
        }

        private void Emit()
        {
            // 解析期与绑定期一律不回调，避免半构造状态下取值
            if (_loading || !IsLoaded) return;
            Collect();
            var h = SettingsChanged;
            if (h != null) h(this, _s.Clone());
        }

        private void OnAnyOptionChanged(object sender, RoutedEventArgs e) { Emit(); RefreshTempUi(); }

        private void OnColorChanged(object sender, RoutedEventArgs e) { Emit(); }

        /// <summary>把配置里的颜色映射到对应色块；不在预设里就回落到白色。</summary>
        private void SelectColor(string hex)
        {
            string want = (hex ?? "").Trim().ToUpperInvariant();
            bool hit = false;
            foreach (var rb in AllSwatches())
            {
                string tag = ((string)rb.Tag ?? "").ToUpperInvariant();
                if (!hit && tag == want) { rb.IsChecked = true; hit = true; }
            }
            if (!hit) Sw0.IsChecked = true;
        }

        private string CheckedColor()
        {
            foreach (var rb in AllSwatches())
            {
                if (rb.IsChecked == true) return (string)rb.Tag;
            }
            return null;
        }

        private System.Windows.Controls.RadioButton[] AllSwatches()
        {
            return new[] { Sw0, Sw1, Sw2, Sw3, Sw4, Sw5 };
        }

        private void OnSizeChanged(object sender, RoutedEventArgs e) { Emit(); }

        private void OnRateChanged(object sender, RoutedEventArgs e) { Emit(); }

        /// <summary>
        /// 主题切换。这里立刻换，不等 SettingsChanged 绕回 App —— 否则「点了没反应」
        /// 的感觉非常明显（尤其是面板自己是浅色、用户正要点深色）。
        /// 托盘菜单是 WinForms，WPF 资源管不到，由 App.ApplySettings 里的同名判断补一次。
        /// </summary>
        private void OnThemeChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            ThemeManager.Apply(CollectTheme());
            // logo 固定用蓝底那版，不随主题换；这里重取只是为了 DPI 可能变了（换显示器后）
            ApplyLogo();
            // 语言按钮的字色取的是主题里的强调色/次要色，换主题后必须重取一次，
            // 否则深色下会留着浅色那套（一个偏暗、几乎看不清）
            RefreshLangUi();
            Emit();
        }

        // ==================================================================
        // 界面语言
        // ==================================================================

        /// <summary>
        /// 语言按钮的两个词用同一套主题色：当前语言用强调色、另一个用次要色。
        /// 只在两处调 —— 初始绑定与主题切换（强调色本身是随主题变的）。
        /// </summary>
        private void RefreshLangUi()
        {
            if (TxtLangZh == null || TxtLangEn == null) return;
            bool en = L10n.IsEnglish;
            TxtLangZh.Foreground = Res(en ? "TextHint" : "AccentText");
            TxtLangEn.Foreground = Res(en ? "AccentText" : "TextHint");
            if (BtnLang != null) BtnLang.ToolTip = L10n.T("L.LangSwitchTip");
            // 托盘开关的 tooltip 由代码赋值（要按可见性在两句话之间换），
            // 不吃 DynamicResource —— 语言切了必须在这里重赋一次，否则一直挂着旧语言那句。
            ApplyTrayLock();
            RefreshProductTag();
        }

        /// <summary>
        /// 横排 / 竖排一键切换。当前形态用强调色标出来，另一半用 hint 色 ——
        /// 与底栏「中 / Eng」同一套表达，不用读文字也知道自己现在在哪一档。
        /// </summary>
        private void OnLayoutClick(object sender, RoutedEventArgs e)
        {
            _layoutColumn = !_layoutColumn;
            RefreshLayoutUi();
            Emit();
        }

        /// <summary>
        /// 刷新按钮两段文字的字色与提示语。
        ///
        /// 语言切换后也要重跑：Button 的 ToolTip 走的是 L10n.T 而不是 DynamicResource，
        /// 不刷新就会一直挂着切换前那句。字色同理 —— 它表达的是「当前形态」，
        /// 与语言无关，所以两个入口都必须调这一处。
        /// 按钮宽度由 XAML 的 MinWidth 定死（中英两版内容都塞得下），切换语言时不动。
        /// </summary>
        private void RefreshLayoutUi()
        {
            if (TxtLayoutRow == null || TxtLayoutCol == null) return;
            TxtLayoutRow.Foreground = Res(_layoutColumn ? "TextHint" : "AccentText");
            TxtLayoutCol.Foreground = Res(_layoutColumn ? "AccentText" : "TextHint");
            if (BtnLayout != null) BtnLayout.ToolTip = L10n.T("L.LayoutTip");
        }

        /// <summary>
        /// 标题右侧的版本标签。
        /// 中文标题是「性能浮窗」，和产品名 PerfOverlay 不是一回事，所以带上产品名才说得清是什么软件；
        /// 英文标题本身就是 "PerfOverlay"，再写一遍产品名就成了 "PerfOverlay  PerfOverlay v1.0.2"，
        /// 视觉上像重复渲染。英文下只留版本号，靠标题已经能认出软件。
        /// </summary>
        private void RefreshProductTag()
        {
            if (TxtProduct == null) return;
            string v = "v" + UpdateChecker.CurrentVersion;
            TxtProduct.Text = L10n.IsEnglish ? v : "PerfOverlay " + v;
        }

        // ==================================================================
        // 双语定宽：让「切换语言」不产生任何可见位移
        //
        // 底栏是一排右对齐的 Auto 宽度按钮。中文「版本与更新」比英文 "About" 宽 30 多 DIP，
        // 反过来「恢复默认」又比 "Reset defaults" 窄 —— 换语言时整排总宽变化，
        // 右对齐就把每个按钮都推得挪位置（实测「中/Eng」左移 36 DIP）。
        // 用户点的是语言按钮，结果是整排按钮跑位，像点错了一样。
        //
        // 解法：按两种语言里**更宽**的那份给按钮定宽。宽度只跟文案与字体有关，
        // 与当前语言无关，所以切换时不动分毫。多出来的空白由按钮内的居中文字吸收。
        // ==================================================================

        private void LockFooterWidths()
        {
            LockButtonWidth(BtnAbout, new[] { "L.AboutBtn" });
            LockButtonWidth(BtnDefaults, new[] { "L.ResetDefaults" });
            LockButtonWidth(BtnDone, new[] { "L.Done" });
            // BtnLang 的「中 / Eng」是两个字面量，两种语言下内容一样，宽度天然稳定
        }

        private void LockButtonWidth(System.Windows.Controls.Button btn, string[] keys)
        {
            if (btn == null) return;
            double widest = 0;
            foreach (var k in keys)
            {
                widest = Math.Max(widest, TextWidest(L10n.TIn(L10n.Zh, k), btn));
                widest = Math.Max(widest, TextWidest(L10n.TIn(L10n.En, k), btn));
            }
            var pad = btn.Padding;
            if (double.IsNaN(pad.Right)) pad.Right = 0;
            if (double.IsNaN(pad.Left)) pad.Left = 0;
            // +2 = 左右各 1px 边框；+1 是排版取整的余量，少了会在某些 DPI 下省略号
            double need = Math.Ceiling(widest) + pad.Left + pad.Right + 3;
            if (need > btn.MinWidth) btn.MinWidth = need;
        }

        /// <summary>
        /// 「浮窗位置 / Position」和「浮窗快捷键 / Toggle hotkey」同处一列（Auto），
        /// 标签一变宽，右边整组的按钮与热键框就一起右移。给两个标签下同一个下限值，
        /// 列宽就只由最大的那个决定，与当前语言无关。
        /// </summary>
        private void LockLabelColumn()
        {
            if (TxtPosLabel == null || TxtHotkeyLabel == null) return;
            double widest = 0;
            foreach (var k in new[] { "L.PosLabel", "L.HotkeyLabel" })
            {
                widest = Math.Max(widest, TextWidest(L10n.TIn(L10n.Zh, k), TxtPosLabel));
                widest = Math.Max(widest, TextWidest(L10n.TIn(L10n.En, k), TxtPosLabel));
            }
            double need = Math.Ceiling(widest) + 2;
            TxtPosLabel.MinWidth = need;
            TxtHotkeyLabel.MinWidth = need;
        }

        /// <summary>
        /// 用与控件相同的字体/字号量一段文字的渲染宽度。
        /// pixelsPerDip 传 1.0：这里只用来**取两语言的最大值**，
        /// 两种语言在同一 DPI 下的相对关系不变，不影响「谁更宽」的判断。
        /// </summary>
        private static double TextWidest(string text, System.Windows.FrameworkElement fe)
        {
            if (string.IsNullOrEmpty(text) || fe == null) return 0;

            FontFamily fam;
            double size;
            FontWeight weight;
            FontStyle style;
            var tb = fe as System.Windows.Controls.TextBlock;
            var ctl = fe as System.Windows.Controls.Control;
            if (tb != null)
            {
                fam = tb.FontFamily; size = tb.FontSize; weight = tb.FontWeight; style = tb.FontStyle;
            }
            else if (ctl != null)
            {
                fam = ctl.FontFamily; size = ctl.FontSize; weight = ctl.FontWeight; style = ctl.FontStyle;
            }
            else
            {
                fam = new FontFamily("Microsoft YaHei"); size = 12;
                weight = FontWeights.Normal; style = FontStyles.Normal;
            }
            if (fam == null) fam = new FontFamily("Microsoft YaHei");
            if (double.IsNaN(size) || size <= 0) size = 12;

            var tf = new Typeface(fam, style, weight, FontStretches.Normal);
            var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, tf, size, Brushes.Black, 1.0);
            return ft.WidthIncludingTrailingWhitespace;
        }

        /// <summary>
        /// 切换界面语言。XAML 里是 {DynamicResource}，换完字典自己就变；
        /// 这里要补的是**代码赋过值**的那几处 —— 它们是普通字符串，不会自动跟。
        /// </summary>
        private void OnLangClick(object sender, RoutedEventArgs e)
        {
            string next = L10n.IsEnglish ? L10n.Zh : L10n.En;
            L10n.Apply(next);

            // 记进当前这份配置，再走同一条 SettingsChanged 链路交给 App 落盘 +
            // 重建托盘菜单。不在这里自己 Save：那样 App 手里的 _settings 还是旧语言，
            // 下次随便改个开关保存时会把语言写回去。
            _s.Language = next;

            RefreshLangUi();
            RefreshDynamicTexts();

            var h = SettingsChanged;
            if (h != null) h(this, _s.Clone());
        }

        /// <summary>
        /// 重设由代码写入的文案。覆盖三处：热键框（"未设置"/"按下组合键…"）、
        /// 采集状态行与采集目标、温度感叹号的 tooltip。
        /// 状态行交给 UpdateFrameStatus 走一遍，是为了让状态原因也一起换语言 ——
        /// 只换标签不换原因是半吊子翻译，用户还是看不懂哪句是哪句。
        /// </summary>
        private void RefreshDynamicTexts()
        {
            ShowHotkey(_s.Hotkey, false, null);

            if (_shotMode)
            {
                TxtFrameStatus.Text = L10n.T("L.StCapturing");
                TxtTarget.Text = "msedge.exe  (12044)";
                return;
            }

            if (_host != null)
            {
                // 状态行的「原因」是采集端算好存着的，不会因为换字典自己变，
                // 所以要让采集端按新语言重算一次，再整行重读。
                _host.RefreshHealthText();
                UpdateFrameStatus(_host);
            }
            RefreshTempUi();
        }

        /// <summary>
        /// 标题栏 logo。资源是内嵌的 ico —— 和托盘、exe 文件图标同一份，不另画 PNG，
        /// 避免哪天又和文件图标长得不一样。
        ///
        /// **固定用蓝底那套，不跟主题换**：近黑底版压在深色标题栏上会整块融进背景，
        /// 只剩一根白线，看着像图标没加载；蓝底在浅色和深色标题栏上都立得住。
        /// 取帧按**物理像素**挑（150% 缩放下用 24px 帧而非 16px 拉伸），
        /// 否则白折线的边会糊成一条灰带。
        /// </summary>
        private void ApplyLogo()
        {
            const double side = 16;

            double dpi = 1.0;
            try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch (Exception) { }
            if (dpi <= 0) dpi = 1.0;

            ImgLogo.Source = IconAssets.Logo(false, (int)Math.Ceiling(side * dpi));
        }

        /// <summary>诊断用：当前标题栏 logo 的位图（验「深色主题下仍是蓝底」用）。</summary>
        public ImageSource LogoSource { get { return ImgLogo.Source; } }

        private string CollectTheme()
        {
            if (SegThemeDark.IsChecked == true) return ThemeManager.Dark;
            if (SegThemeAuto.IsChecked == true) return ThemeManager.Auto;
            return ThemeManager.Light;
        }


        private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtOpacity != null)
                TxtOpacity.Text = ((int)Math.Round(e.NewValue * 100)).ToString() + "%";
            Emit();
        }

        private void OnStartupChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool want = ChkStartup.IsChecked == true;
            bool ok = StartupHelper.Apply(want);

            if (!ok)
            {
                // 写注册表失败就把界面拨回真实状态，不留下"看起来开了其实没开"的假象
                _loading = true;
                ChkStartup.IsChecked = StartupHelper.IsEnabled;
                _loading = false;
                MessageBox.Show(this, L10n.T("L.ErrStartupWrite"),
                    L10n.T("L.AppTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Emit();
        }

        /// <summary>把位置档位点亮，-1 = 当前位置不在三档上（用户拖过）。</summary>
        public void SetPositionMode(int mode)
        {
            PosLeft.IsChecked = mode == 0;
            PosCenter.IsChecked = mode == 1;
            PosRight.IsChecked = mode == 2;
        }

        private void OnPositionPicked(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            int mode = sender == PosLeft ? 0 : sender == PosCenter ? 1 : 2;
            SetPositionMode(mode);
            var h = PositionPicked;
            if (h != null) h(this, mode);
        }

        // ==================================================================
        // 屏幕切换（「左上」左边那枚小显示器）
        //
        // 为什么要有它：靠拖把浮窗挪到副屏，在混合 DPI 下最难做对，也最难用 ——
        // 用户想要的是「去 2 号屏」这个动作，不是一次精确拖拽。
        // 段数按实际屏数生成，单屏时整块隐藏（一枚按钮点了没反应比没有更糟）。
        // ==================================================================

        private string[] _screens = new string[0];

        /// <summary>诊断用：切换器本体与它的各段按钮。</summary>
        public FrameworkElement ScreenSegElement { get { return ScreenSeg; } }

        public FrameworkElement[] ScreenSegments()
        {
            var list = new System.Collections.Generic.List<FrameworkElement>();
            foreach (object c in ScreenHost.Children)
            {
                var fe = c as FrameworkElement;
                if (fe != null) list.Add(fe);
            }
            return list.ToArray();
        }

        /// <summary>按实际屏数重建切换器；current 是浮窗现在停在第几块（0 基）。</summary>
        public void SetScreens(string[] names, int current)
        {
            // 面板要能自己撑住：探针、单测都会直接建面板，不会先问浮窗要屏幕清单。
            if (names == null || names.Length == 0) names = QueryScreens();
            _screens = names ?? new string[0];

            // 超过 4 块屏就不再堆按钮了：4 段已经是这排能放下的上限，
            // 再多就溢出卡片。第 5 块屏及以后仍可以拖过去，只是这里不列。
            int count = Math.Min(_screens.Length, 4);

            ScreenHost.Children.Clear();
            ScreenSeg.Visibility = count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            if (count < 2) return;

            for (int i = 0; i < count; i++) ScreenHost.Children.Add(BuildScreenSegment(i, i == current));
        }

        private static string[] QueryScreens()
        {
            try
            {
                var list = new System.Collections.Generic.List<string>();
                foreach (var sc in System.Windows.Forms.Screen.AllScreens) list.Add(sc.DeviceName);
                return list.ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        private System.Windows.Controls.Button BuildScreenSegment(int index, bool current)
        {
            Brush fg = Res(current ? "AccentText" : "TextHint");

            var btn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("ScreenSegButton"),
                Tag = index,
                Content = MonitorGlyph(index + 1, fg, current),
                ToolTip = L10n.F("L.ScreenSwitchTip", index + 1),
            };
            if (current) btn.Background = Res("AccentSoft");
            btn.Click += OnScreenPicked;
            return btn;
        }

        /// <summary>
        /// 小显示器图标：屏幕框里写着屏号，底下两根线当支架。
        /// 不用字体里的符号（🖥 / ▣）：那些字符在精简系统上会缺字形，
        /// 缺字形时 WPF 会回落到别的字体，尺寸和基线全变。
        /// </summary>
        private static FrameworkElement MonitorGlyph(int number, Brush fg, bool current)
        {
            var g = new System.Windows.Controls.Grid { Width = 16, Height = 14 };
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(10.5) });
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1.8) });
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1.2) });

            var screen = new System.Windows.Controls.Border
            {
                BorderBrush = fg,
                BorderThickness = new Thickness(current ? 1.4 : 1.0),
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Top,
            };
            var num = new System.Windows.Controls.TextBlock
            {
                Text = number.ToString(),
                FontSize = 7.5,
                Foreground = fg,
                FontWeight = current ? FontWeights.Bold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            screen.Child = num;
            System.Windows.Controls.Grid.SetRow(screen, 0);

            var stand = new System.Windows.Controls.Border
            {
                Width = 1.4,
                Background = fg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            System.Windows.Controls.Grid.SetRow(stand, 1);

            var foot = new System.Windows.Controls.Border
            {
                Width = 7,
                Height = 1.2,
                Background = fg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            System.Windows.Controls.Grid.SetRow(foot, 2);

            g.Children.Add(screen);
            g.Children.Add(stand);
            g.Children.Add(foot);
            return g;
        }

        private void OnScreenPicked(object sender, RoutedEventArgs e)
        {
            var btn = sender as System.Windows.Controls.Button;
            if (btn == null || _loading) return;
            int index = btn.Tag is int ? (int)btn.Tag : 0;

            var h = ScreenPicked;
            if (h != null) h(this, index);
        }

        // ==================================================================
        // 显示 / 隐藏浮窗的全局热键
        //
        // 冲突检测靠系统：RegisterHotKey 失败就是 1409（已被占用），
        // 不需要自己维护一张「哪些软件用了哪些键」的表 —— 那种表永远不全。
        // ==================================================================

        private bool _capturingHotkey;

        /// <summary>诊断用：热键框与它当前显示的文字，供布局断言。</summary>
        public System.Windows.FrameworkElement HotkeyBoxElement { get { return HotkeyBox; } }
        public string HotkeyText { get { return TxtHotkey.Text; } }

        /// <summary>按主题取色：错误红与聚焦蓝都由主题决定，深色下用更亮的红才看得清。</summary>
        private Brush Res(string key)
        {
            try { return (Brush)FindResource(key); } catch (Exception) { return Brushes.Gray; }
        }

        private void ShowHotkey(string spec, bool error, string errorText)
        {
            if (error)
            {
                TxtHotkey.Text = errorText;
                TxtHotkey.Foreground = Res("Danger");
                HotkeyBox.BorderBrush = Res("Danger");
                return;
            }

            // 空闲态与文字色都走资源引用，而不是 new 一个固定画刷：
            // 换主题时这两处会自己跟着变，不用再手动回填（固定画刷是「切了主题还留一条浅蓝边」的元凶）。
            HotkeyBox.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "WindowBorder");
            if (string.IsNullOrEmpty(spec))
            {
                TxtHotkey.Text = L10n.T("L.HotkeyNone");
                TxtHotkey.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");
            }
            else
            {
                TxtHotkey.Text = HotkeyService.Pretty(spec);
                TxtHotkey.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimary");
            }
        }

        private void OnHotkeyBoxClick(object sender, MouseButtonEventArgs e)
        {
            if (_loading) return;
            _capturingHotkey = true;
            TxtHotkey.Text = L10n.T("L.HotkeyPressing");
            TxtHotkey.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");
            HotkeyBox.BorderBrush = Res("Accent");
            Keyboard.Focus(HotkeyBox);
            e.Handled = true;
        }

        private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
        {
            if (!_capturingHotkey) return;
            e.Handled = true;

            // 按住 Alt 时 WPF 给的是 Key.System，真正的主键在 SystemKey 里
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key == Key.Escape) { EndHotkeyCapture(); return; }
            if (key == Key.Back || key == Key.Delete) { SetHotkey(""); return; }

            // 只按了修饰键，继续等主键
            if (!HotkeyService.IsRealKey(key)) return;

            ModifierKeys mods = Keyboard.Modifiers;
            if (!HotkeyService.IsAcceptable(mods, key))
            {
                // 纯字母/数字会抢走全局输入，必须带修饰键
                EndHotkeyCapture();
                MessageBox.Show(this, L10n.T("L.ErrNeedModifier"),
                                L10n.T("L.HotkeyLabel"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetHotkey(HotkeyService.Format(mods, key));
        }

        private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // 点到别处就等于放弃这次修改，不要把半截状态留在界面上
            if (_capturingHotkey) EndHotkeyCapture();
        }

        private void EndHotkeyCapture()
        {
            _capturingHotkey = false;
            Keyboard.ClearFocus();
            ShowHotkey(_s.Hotkey, false, null);
        }

        private void SetHotkey(string spec)
        {
            string old = HotkeyService.Current;
            string err;
            if (HotkeyService.Apply(spec, out err))
            {
                _s.Hotkey = spec;
                _capturingHotkey = false;
                Keyboard.ClearFocus();
                ShowHotkey(spec, false, null);
                Emit();
                MessageBox.Show(this,
                    string.IsNullOrEmpty(spec) ? L10n.T("L.HotkeyClear")
                                               : L10n.F("L.HotkeySet", HotkeyService.Pretty(spec)),
                    L10n.T("L.HotkeyLabel"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 注册失败时旧键已经被解掉了，必须抢回来：
            // 否则用户只是「试一下别的键」，原来能用的热键就没了。
            if (!string.IsNullOrEmpty(old))
            {
                string ignored;
                HotkeyService.Apply(old, out ignored);
            }
            _capturingHotkey = false;
            Keyboard.ClearFocus();
            ShowHotkey(_s.Hotkey, false, null);
            MessageBox.Show(this, err, L10n.T("L.HotkeyLabel"),
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void OnElevateClick(object sender, RoutedEventArgs e)
        {
            // --takeover：提权后的新进程要等旧实例释放单实例互斥体再继续，
            // 否则它会误判「已有实例」并立刻退出（表现为点了 UAC 之后什么都没发生）。
            string err = PrivilegeHelper.RestartElevated("--startup --takeover");
            if (err == null)
            {
                TxtFrameStatus.Text = L10n.T("L.ElevateRestart");
                var h = ExitRequested;
                if (h != null) h(this, EventArgs.Empty);
            }
            else
            {
                TxtFrameStatus.Text = err;
                MessageBox.Show(this, L10n.F("L.ElevateManual", err),
                    L10n.T("L.AppTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OnResetDefaults(object sender, RoutedEventArgs e)
        {
            var d = new AppSettings { FirstRunDone = true };
            Bind(d);
            var h = SettingsChanged;
            if (h != null) h(this, d.Clone());
        }

        private void OnAboutClick(object sender, RoutedEventArgs e)
        {
            // 模态子窗：版本信息是个「看一眼就走」的小面板，没必要管理多实例。
            // Owner 指到本窗口，跟随居中；主面板此时不可点，避免把子窗盖到后面找不着。
            var w = new AboutWindow { Owner = this };
            w.ShowDialog();
        }

        private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        public void CloseForShutdown()
        {
            _allowClose = true;
            Close();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                // 点右上角 × 只是收起面板，程序继续在后台跑
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnClosing(e);
        }
    }
}
