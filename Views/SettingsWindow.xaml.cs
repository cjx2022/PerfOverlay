using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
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

        // ---- v1.2.0：显示项模块（整块拖动 + 名称气泡）----
        // 模块只建一次，之后靠调整 MetricHost.Children 的顺序来重排。
        // UniformGrid 是行优先排布，但用户要的列优先顺序（左列 0..4，右列 5..9），
        // 所以 Children 里按「左0 右5 左1 右6 …」交错添加，视觉列才是正确顺序。
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Grid> _modules =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Grid>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border> _bubbles =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBlock> _bubbleLabels =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBlock>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBox> _nameEdits =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBox>();
        // 每个 key 的改名窗边框。不再用独立 Popup 窗口 —— 那个是独立 Win32 窗口，
        // 圆角外会露黑底（四角黑块）。改为打开时把边框挂进窗口内嵌浮层 NamePopupShell。
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border> _namePopups =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.FrameworkElement> _nameAnchors =
            new System.Collections.Generic.Dictionary<string, System.Windows.FrameworkElement>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button> _nameSaveButtons =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button> _nameResetButtons =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button> _nameCancelButtons =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button>();
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBlock> _nameTitles =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.TextBlock>();
        // 模块里的「监控项本体」。FT / CT 那两格外面套着 StackPanel（ⓘ / 感叹号），
        // 断言要找的是里面那枚 CheckBox，所以按 key 存一份原始单元。
        private readonly System.Collections.Generic.Dictionary<string, System.Windows.FrameworkElement> _units =
            new System.Collections.Generic.Dictionary<string, System.Windows.FrameworkElement>();
        private bool _modulesReady;
        // ---- v1.3.0.1：FPS 行里那枚小波动线按钮（开关浮窗下方那条 FPS 波动线）----
        private System.Windows.Controls.Button _btnSpark;
        private System.Windows.Shapes.Path _sparkGlyph;
        private System.Windows.Point _dragOrigin;      // 按下时的鼠标位置（MetricHost 坐标）
        private string _dragKey;
        private bool _dragArmed;
        private string _clickKey;                     // 按住气泡但没拖动 → 抬手时弹改名小窗
        private System.Windows.DependencyObject _dragSource;
        private System.Windows.Controls.CheckBox _dragCheckbox;
        private bool _dragging;
        private System.Windows.Point _grabOffset;     // 鼠标在模块内的相对位置
        private System.Windows.Point _dragGhost;      // 被拖模块当前想要落到的左上点
        private System.Windows.Point _dragLayoutTopLeft;
        private System.Windows.Media.TranslateTransform _dragTransform;
        private System.Collections.Generic.List<string> _previewOrder;
        private int _dragTarget = -1;
        private bool _committing;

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

            // 面板主题（v1.2.5）：把主题字典里的 PanelTheme<X>Bg/Border + PanelGloss 挂到整窗两层上。
            ApplyPanelTheme();

            RefreshLangUi();

            // 定宽必须紧跟在 RefreshLangUi 之后、第一次布局之前：
            // 切换语言时按钮宽度不变，用户点「中/Eng」才不会有整排按钮平移的跳动。
            LockFooterWidths();
            LockLabelColumn();
            LockPosWidths();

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

            // 改名窗是内嵌浮层，点气泡外/浮层外都要关。浮层自身的空白由 OnNamePopupLayerDown 处理；
            // 这里管窗口其余区域。点气泡本身不关（要走 MouseUp 的打开逻辑），点窗内不关。
            PreviewMouseDown += (s, e) =>
            {
                if (NamePopupLayer.Visibility != Visibility.Visible) return;
                var src = e.OriginalSource as System.Windows.DependencyObject;
                if (src != null)
                {
                    foreach (var kv in _bubbles) if (IsInside(src, kv.Value)) return;
                    if (IsInside(src, NamePopupShell)) return;
                }
                CloseNamePopup(_activeNameKey);
            };

            // 主题小窗按 Esc 关闭（点空白处由 OnThemePopupLayerDown 处理）
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape && ThemePopupLayer.Visibility == Visibility.Visible)
                {
                    CloseThemePopup();
                    e.Handled = true;
                }
            };

            // 拖动用窗口级鼠标事件统一收口：抓到模块后鼠标可能移出模块甚至移出面板，
            // 挂在单个 Grid 上会丢 MouseMove，表现为「拖到一半卡住」。
            PreviewMouseMove += OnMetricDragMove;
            PreviewMouseLeftButtonUp += OnMetricDragUp;

            // 显示项模块只搭一次骨架；顺序与名称每次 Bind 时再刷。
            InitMetricModules();
            RefreshMetricLang();
            RebuildMetricOrder();

            // 玻璃试验版：只换「有实体底」的面板外观，不碰任何设置逻辑。
            // 原版 / 自检探针里 GlassUi.Enabled=false，这段完全空转，几何与对比度零回归。
            if (GlassUi.Enabled)
            {
                // 程序化高斯模糊光晕背景：一次生成、尺寸变化时重画。
                // 它是窗口自己的内容（离屏 render 的位图），因此随窗口移动天然跟随，
                // 不再抓屏、不再有「背景定格成截图」的问题，也没有高频抓屏的闪烁。
                Loaded += (s, a) =>
                {
                    GlassUi.SettleVisible(ContentRoot);
                    ApplyGlassChrome();
                    RefreshFrost();
                };
                SizeChanged += (s, a) => { ApplyGlassRoundOnly(); RefreshFrost(); };
            }
        }

        // ---------------- 玻璃试验版：面板 ----------------

        /// <summary>
        /// 按当前窗口尺寸生成高斯模糊光晕底图。只在尺寸变化时重画，
        /// 不抓屏、不透视桌面 —— 背景是抽象柔光，属于窗口内容，移动时自然跟随。
        /// </summary>
        private void RefreshFrost()
        {
            if (!GlassUi.Enabled) return;
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) { w = Width; h = 620; }
            var brush = GlassUi.CreateAuroraBrush(w, h);
            if (brush != null)
                Background = brush;
            else if (!(Background is ImageBrush))
                Background = new SolidColorBrush(GlassUi.GlassFill());
        }

        private bool _glassChromeApplied;

        /// <summary>
        /// 把面板内的实体块换成玻璃质感：四张卡片套 GlassCard，
        /// 标题栏底色改半透明 —— 让窗口背景那层高斯模糊光晕透上来。
        /// 只做一次（样式是 DynamicResource，切主题会自己跟随，不必重设）。
        /// </summary>
        private void ApplyGlassChrome()
        {
            if (_glassChromeApplied) return;
            _glassChromeApplied = true;
            try
            {
                var cardStyle = TryFindResource("GlassCard") as Style;
                if (cardStyle != null)
                {
                    CardDisplay.Style = cardStyle;
                    CardAppearance.Style = cardStyle;
                    CardBehavior.Style = cardStyle;
                    CardFrame.Style = cardStyle;
                }
                // 标题栏换半透明玻璃色，光晕从底下透上来
                var glassFill = TryFindResource("GlassCardFill") as Brush;
                if (glassFill != null) TitleBarRoot.Background = glassFill;

                // 主按钮换玻璃按钮：遍历可视树，把用 PrimaryButton 的 Button 换掉。
                // 用 Style key 比对（TryFindResource 取原样式），覆盖 XAML 里的两个主按钮
                // 以及代码动态创建的改名窗按钮。
                var oldStyle = TryFindResource("PrimaryButton") as Style;
                var glassStyle = TryFindResource("GlassPrimaryButton") as Style;
                if (oldStyle != null && glassStyle != null)
                    SwapButtonStyle(this, oldStyle, glassStyle);
            }
            catch (Exception) { }
        }

        private static void SwapButtonStyle(DependencyObject root, Style from, Style to)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var btn = child as System.Windows.Controls.Button;
                if (btn != null && ReferenceEquals(btn.Style, from)) btn.Style = to;
                SwapButtonStyle(child, from, to);
            }
        }

        private void ApplyGlassToPanel()
        {
            RefreshFrost();
            ApplyGlassRoundOnly();
        }

        private void ApplyGlassRoundOnly()
        {
            if (!GlassUi.Enabled) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) GlassUi.ApplyRoundRegion(hwnd, 14);
        }

        /// <summary>主题切换后由 App 调用：换主题要重画光晕底图的配色（ImageBrush 不吃 DynamicResource）。</summary>
        public void RefreshGlassTheme()
        {
            if (!GlassUi.Enabled) return;
            ApplyGlassToPanel();
        }

        // ==================================================================
        // 面板主题（v1.2.5）：纯色主题 + 渐变主题，小窗里一排小圆点
        //
        // 只换整窗两层（PanelSurface / PanelGloss）的资源键引用，画刷全在
        // 主题字典里，切换时零分配；圆点是懒建的：点了「主题」才建那一排圆点，
        // 关窗即把内容摘掉（Child = null）交给 GC，不在常驻路径上留任何控件。
        // 圆点底色引用 PanelTheme<X>Dot，浅/深色字典各一套，明暗切换自动跟随。
        // ==================================================================

        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border> _themeDots =
            new System.Collections.Generic.Dictionary<string, System.Windows.Controls.Border>();
        private System.Windows.Controls.TextBlock _themeCurrentLabel;

        private void ApplyPanelTheme()
        {
            string mode = _s == null ? PanelTheme.Sky : _s.PanelTheme;
            PanelTheme.Apply(PanelSurface, PanelGloss, mode);
            RefreshPresetSwatches();
            RefreshFollowChip();
            RefreshThemeSelection();
        }

        /// <summary>
        /// 七档显式预设色块（Sw1..Sw7）的预览色 = 对应面板主题的文字色
        /// （晴空 / 薄荷 / 樱粉 / 海盐 / 暮紫 / 奶杏 / 极光），与浮窗实际文字色同源。
        /// 纯色主题直接挂主题字典的 Text 资源引用（切明暗自动跟随）；极光是逐字渐变，
        /// 色块画成渐变色点。白色 Sw0 恒为 #FFFFFF。
        /// </summary>
        private void RefreshPresetSwatches()
        {
            var sw = new[] { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6, Sw7 };
            foreach (var rb in sw)
            {
                if (rb == null) continue;
                string mode = PanelTheme.PresetMode(rb.Tag as string);
                if (mode == null) continue;
                if (PanelTheme.IsAurora(mode))
                {
                    rb.Background = BuildAuroraDotBrush();
                }
                else
                {
                    rb.SetResourceReference(System.Windows.Controls.RadioButton.BackgroundProperty,
                                            PanelTheme.Prefix(mode) + "Text");
                }
            }
        }

        /// <summary>极光预设色块的预览：按极光文字渐变色标铺一条左→右的渐变（与逐字取色顺序一致）。</summary>
        private static Brush BuildAuroraDotBrush()
        {
            GradientStopCollection stops = PanelTheme.AuroraTextStops();
            if (stops == null || stops.Count == 0) return Brushes.Transparent;
            var b = new LinearGradientBrush(stops, new Point(0, 0.5), new Point(1, 0.5));
            b.Freeze();
            return b;
        }

        /// <summary>
        /// 「随主题」小按钮：Tag = on/off 表示是否选中。
        /// 预览放在文字左侧的一枚 9px 小色点里（纯色主题 = 主题文字色，极光 = 渐变色点）——
        /// 按钮文字本身仍用常规可读字色：主题文字色是给桌面壁纸上的描边字设计的，
        /// 直接当面板上的小字会对比度不足（实测浅色晴空在白色卡片上只有 1.83）。
        /// </summary>
        private void RefreshFollowChip()
        {
            if (BtnColorFollow == null) return;
            string mode = PanelTheme.Normalize(_s == null ? null : _s.PanelTheme);
            bool active = _s != null && PanelTheme.IsTextFollow(_s.TextColor);
            BtnColorFollow.Tag = active ? "on" : "off";
            BtnColorFollow.ToolTip = L10n.T("L.ColorThemeTip");
            BtnColorFollow.Content = BuildFollowChipContent(mode, L10n.T("L.ColorTheme"));
        }

        private static FrameworkElement BuildFollowChipContent(string mode, string text)
        {
            var row = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 9,
                Height = 9,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                StrokeThickness = 1
            };
            dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "SwatchRing");
            GradientStopCollection stops = PanelTheme.IsAurora(mode) ? PanelTheme.AuroraTextStops() : null;
            if (stops != null && stops.Count > 0)
            {
                var gb = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                foreach (var st in stops) gb.GradientStops.Add(new GradientStop(st.Color, st.Offset));
                gb.Freeze();
                dot.Fill = gb;
            }
            else
            {
                var sb = new SolidColorBrush(PanelTheme.TextColor(mode));
                sb.Freeze();
                dot.Fill = sb;
            }
            row.Children.Add(dot);

            var label = new System.Windows.Controls.TextBlock
            {
                Text = text,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimary");
            row.Children.Add(label);
            return row;
        }

        private bool ThemePopupOpen
        {
            get { return ThemePopupLayer != null && ThemePopupLayer.Visibility == Visibility.Visible; }
        }

        private void OnThemeClick(object sender, RoutedEventArgs e)
        {
            if (ThemePopupOpen) { CloseThemePopup(); return; }
            OpenThemePopup();
        }

        private void OpenThemePopup()
        {
            if (NamePopupLayer.Visibility == Visibility.Visible) CloseNamePopup(_activeNameKey);
            ThemePopupShell.Child = BuildThemePopup();
            ThemePopupLayer.Visibility = Visibility.Visible;
            UpdateLayout();
            PositionThemePopup();
        }

        private void CloseThemePopup()
        {
            if (ThemePopupLayer == null) return;
            ThemePopupLayer.Visibility = Visibility.Collapsed;
            ThemePopupShell.Child = null;
            ThemePopupShell.Margin = new Thickness(0);
            _themeDots.Clear();
            _themeCurrentLabel = null;
        }

        private void RefreshThemePopupIfOpen()
        {
            if (!ThemePopupOpen) return;
            ThemePopupShell.Child = BuildThemePopup();
            UpdateLayout();
            PositionThemePopup();
        }

        private FrameworkElement BuildThemePopup()
        {
            string cur = PanelTheme.Normalize(_s == null ? null : _s.PanelTheme);

            var root = new System.Windows.Controls.StackPanel { Margin = new Thickness(14, 12, 14, 11) };

            var head = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal
            };
            var title = new System.Windows.Controls.TextBlock
            {
                Text = L10n.T("L.ThemeTitle"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimary");
            head.Children.Add(title);

            _themeCurrentLabel = new System.Windows.Controls.TextBlock
            {
                Text = PanelTheme.Label(cur),
                FontSize = 11.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _themeCurrentLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentText");
            head.Children.Add(_themeCurrentLabel);
            root.Children.Add(head);

            var row = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = new Thickness(0, 9, 0, 0)
            };
            _themeDots.Clear();
            foreach (string mode in PanelTheme.Modes)
            {
                string m = mode;
                // 小圆点：外圈是选中环（28），内里 20 的圆直接取主题的底 + 包边键，
                // 看到的颜色 = 切过去后的整窗颜色（纯色是实色，极光是原炫彩毛玻璃渐变）。
                // ring 必须自带 Transparent 底：Border 的 Background 为 null 时透明处不参与
                // 命中测试，热区就只剩中间那一小点；给透明底后整个 28×28 图标都能点。
                var ring = new System.Windows.Controls.Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(2),
                    Padding = new Thickness(2),
                    Background = System.Windows.Media.Brushes.Transparent,
                    Margin = new Thickness(0, 0, 10, 0),
                    Cursor = Cursors.Hand,
                    Tag = m,
                    ToolTip = PanelTheme.Label(m),
                    Child = PanelTheme.BuildDot(m, 20)
                };
                ring.MouseLeftButtonUp += (s, ev) => { SelectThemeFromPopup(m); ev.Handled = true; };
                ring.MouseEnter += (s, ev) =>
                {
                    if (!string.Equals(PanelTheme.Normalize(_s.PanelTheme), m, StringComparison.OrdinalIgnoreCase))
                        ring.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "SwatchRingHover");
                };
                ring.MouseLeave += (s, ev) => RefreshThemeSelection();
                _themeDots[m] = ring;
                row.Children.Add(ring);
            }
            root.Children.Add(row);

            var hint = new System.Windows.Controls.TextBlock
            {
                Text = L10n.T("L.ThemeHint"),
                FontSize = 11,
                Margin = new Thickness(0, 10, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 330
            };
            hint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");
            root.Children.Add(hint);

            var shell = new System.Windows.Controls.Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = root
            };
            shell.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "InputBg");
            shell.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "WindowBorder");

            // 首次布局前先用当前主题点亮选中项
            ApplyDotSelection(cur);
            return shell;
        }

        private void ApplyDotSelection(string cur)
        {
            foreach (var kv in _themeDots)
            {
                bool sel = string.Equals(kv.Key, cur, StringComparison.OrdinalIgnoreCase);
                kv.Value.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, sel ? "Accent" : "SwatchRing");
            }
            if (_themeCurrentLabel != null) _themeCurrentLabel.Text = PanelTheme.Label(cur);
        }

        private void RefreshThemeSelection()
        {
            ApplyDotSelection(PanelTheme.Normalize(_s == null ? null : _s.PanelTheme));
        }

        /// <summary>点圆点：换主题并立即生效（面板自己先换，不等 SettingsChanged 绕回 App）。</summary>
        private void SelectThemeFromPopup(string mode)
        {
            string m = PanelTheme.Normalize(mode);
            if (!string.Equals(_s.PanelTheme, m, StringComparison.OrdinalIgnoreCase))
            {
                _s.PanelTheme = m;
                // 整窗主题 / 圆点选中态 / 「随主题」色块一起刷新（都是资源键引用，零分配）
                ApplyPanelTheme();
                Emit();
                return;
            }
            ApplyDotSelection(m);
        }

        private void PositionThemePopup()
        {
            if (ThemePopupShell.Child == null) return;
            double w = ThemePopupShell.ActualWidth, h = ThemePopupShell.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                ThemePopupShell.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                w = ThemePopupShell.DesiredSize.Width;
                h = ThemePopupShell.DesiredSize.Height;
            }
            double ax, ay, aw;
            try
            {
                var p = BtnTheme.TransformToAncestor(this).Transform(new Point(0, 0));
                ax = p.X; ay = p.Y; aw = BtnTheme.ActualWidth;
            }
            catch (Exception) { return; }

            double left = ax + aw / 2.0 - w / 2.0;
            if (left < 8) left = 8;
            if (left + w > ActualWidth - 8) left = Math.Max(8, ActualWidth - 8 - w);
            // 底栏贴底：优先摆在按钮上方，上面放不下再落到下方
            double top = ay - 8 - h;
            if (top < 8) top = Math.Min(ay + BtnTheme.ActualHeight + 8, Math.Max(8, ActualHeight - 8 - h));
            ThemePopupShell.Margin = new Thickness(left, top, 0, 0);
        }

        private void OnThemePopupLayerDown(object sender, MouseButtonEventArgs e)
        {
            if (!ThemePopupOpen) return;
            var src = e.OriginalSource as System.Windows.DependencyObject;
            if (src != null && IsInside(src, ThemePopupShell)) return;
            e.Handled = true;
            CloseThemePopup();
        }

        // ---- 主题诊断/自检入口 ----
        public FrameworkElement ThemeButtonElement { get { return BtnTheme; } }
        public FrameworkElement PanelSurfaceElement { get { return PanelSurface; } }
        public FrameworkElement PanelGlossElement { get { return PanelGloss; } }
        public bool ThemePopupOpenForAudit { get { return ThemePopupOpen; } }
        public int ThemeDotCountForAudit { get { return _themeDots.Count; } }
        public bool OpenThemePopupForAudit() { OpenThemePopup(); return ThemePopupOpen; }
        public void CloseThemePopupForAudit() { CloseThemePopup(); }
        public string ThemeForAudit { get { return PanelTheme.Normalize(_s.PanelTheme); } }
        public string ThemeDotModesForAudit()
        {
            var keys = new System.Collections.Generic.List<string>(_themeDots.Keys);
            keys.Sort(StringComparer.Ordinal);
            return string.Join(",", keys.ToArray());
        }
        /// <summary>标题栏是否已无独立色块（整窗主题化的判据）。</summary>
        public bool TitleBarTransparentForAudit
        {
            get
            {
                if (TitleBarRoot.Background == null) return true;
                var sb = TitleBarRoot.Background as SolidColorBrush;
                return sb != null && sb.Color.A == 0;
            }
        }
        /// <summary>整窗包边：四边都要有可见的描边（>0），主题填色是否都解析到画刷。</summary>
        public double PanelBorderThicknessForAudit
        {
            get
            {
                var t = PanelSurface.BorderThickness;
                double min = Math.Min(Math.Min(t.Left, t.Top), Math.Min(t.Right, t.Bottom));
                return PanelSurface.BorderBrush == null ? 0 : min;
            }
        }
        /// <summary>整窗三层当前解析到的画刷类型（表面底 / 表面描边 / 高光）。</summary>
        public string PanelBrushKindsForAudit
        {
            get
            {
                return (PanelSurface.Background == null ? "null" : PanelSurface.Background.GetType().Name)
                       + "|" + (PanelSurface.BorderBrush == null ? "null" : PanelSurface.BorderBrush.GetType().Name)
                       + "|" + (PanelGloss.Background == null ? "null" : PanelGloss.Background.GetType().Name);
            }
        }
        /// <summary>
        /// 圆点整个图标都是热区：在选区环内侧、圆点外侧的 padding 带上做一次真实命中测试，
        /// 命中必须落在 ring 上（Background=Transparent 生效）；null 底时这里会落空。
        /// </summary>
        public bool ThemeDotHitAreaForAudit()
        {
            if (!ThemePopupOpen || _themeDots.Count == 0) return false;
            foreach (var kv in _themeDots)
            {
                var ring = kv.Value;
                if (ring.Background == null) return false;
                Point p;
                try { p = ring.TranslatePoint(new Point(4, 14), this); }
                catch (Exception) { return false; }
                var hit = InputHitTest(p) as System.Windows.DependencyObject;
                if (hit == null || !IsInside(hit, ring)) return false;
            }
            return true;
        }
        public string SelectThemeForAudit(string mode)
        {
            SelectThemeFromPopup(mode);
            UpdateLayout();
            return PanelTheme.Normalize(_s.PanelTheme);
        }

        // ==================================================================
        // 显示项模块：整块可拖 / 名称气泡点开小窗改
        //
        // 为什么不重建 CheckBox：它们带着 OnAnyOptionChanged、ToolTip、语言资源，
        // 在 XAML 里写一份就够了。这里只做「搬运 + 包装」。
        // 上一版的三横线手柄又丑又拖不动，这次直接去掉 —— 按住名称气泡就能拖，
        // 同一位置轻点（位移 < 5 DIP）则弹改名小窗，靠位移阈值区分点击与拖动。
        // ==================================================================

        private static bool IsInside(System.Windows.DependencyObject node, System.Windows.DependencyObject ancestor)
        {
            while (node != null)
            {
                if (ReferenceEquals(node, ancestor)) return true;
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private static bool IsCheckBox(System.Windows.DependencyObject node)
        {
            while (node != null)
            {
                if (node is System.Windows.Controls.CheckBox) return true;
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private void InitMetricModules()
        {
            if (_modulesReady) return;
            _modulesReady = true;

            // key → 单元。带 ⓘ 的 FT 仍是 StackPanel，整块搬走。
            // CT 不再整块搬：它原来是「开关 + 感叹号」的横向 StackPanel，感叹号被挤在
            // 名称右边，正好落在气泡底下（改成固定宽靠左之后就被压住了）。现在只搬开关，
            // 感叹号单独挂到气泡右侧，见下面的 isCt 分支。
            var units = new System.Collections.Generic.Dictionary<string, System.Windows.FrameworkElement>();
            units["fps"] = ChkFps;
            units["low"] = ChkLow;
            units["ft"] = ChkFrameTime.Parent as System.Windows.FrameworkElement;
            units["cpu"] = ChkCpu;
            units["mem"] = ChkMem;
            units["vram"] = ChkVram;
            units["gpu"] = ChkGpu;
            units["ct"] = ChkCpuTemp;
            units["gt"] = ChkGpuTemp;
            units["clock"] = ChkClock;
            units["cf"] = ChkCpuFreq;
            units["top"] = ChkCorePeak;

            // 感叹号要被单独安置，先把它从池子里那个 StackPanel 上摘下来 ——
            // 一个元素只能有一个父级，留在原处就没法加进模块的 Grid。
            var warnHost = BtnTempWarn.Parent as System.Windows.Controls.Panel;
            if (warnHost != null) warnHost.Children.Remove(BtnTempWarn);

            // 一个元素只能有一个父级：先从池子里摘下来。
            foreach (var kv in units)
            {
                var p = kv.Value == null ? null : kv.Value.Parent as System.Windows.Controls.Panel;
                if (p != null) p.Children.Remove(kv.Value);
            }
            MetricPool.Children.Clear();

            foreach (var kv in units)
            {
                string key = kv.Key;
                var unit = kv.Value;
                if (unit == null) continue;

                unit.Margin = new Thickness(0);
                unit.VerticalAlignment = VerticalAlignment.Center;

                // 两列：开关 + 气泡。手柄那一列已经删掉，省出来的宽度给开关。
                //
                // CT 行要多装一枚感叹号（气泡右侧、它的 ToolTip 能点开修复引导），
                // 所以这一行把 grid 的右外边距从 7 收到 0、气泡列从 60 加到 67。
                // 一加一减，气泡左沿的坐标与其他九行完全相同 —— 气泡列仍然是一条竖线。
                bool isCt = key == "ct";
                var grid = new System.Windows.Controls.Grid
                {
                    Margin = isCt ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 7, 10),
                    Tag = key
                };
                grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                // 气泡列宽 60：气泡不再"贴右拉伸"，而是固定宽度 + 左对齐。
                //
                // 早先是「列宽 54 + 气泡 Stretch」，气泡右沿死死贴着模块右沿，离右边那一列的
                // 开关只有 7 DIP —— 看着像气泡是右边那项的标签，容易读错归属。单纯把列加宽
                // （上一版试过 64）只让左沿内缩、右沿不动，反而更贴右边。
                //
                // 现在：气泡宽 48 固定、靠左，左沿跟着 star 列一起左移 6 DIP（更靠近名称），
                // 右沿同时左移 12 DIP（离右侧选项更远）。列宽 60 是量化边界内能取的最大值：
                // 再宽，英文的 "GPU temp" 就会被气泡压住（实测该行余量只有 10 DIP，双语都要留够）。
                grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(isCt ? 67 : 60) });

                System.Windows.Controls.Grid.SetColumn(unit, 0);
                grid.Children.Add(unit);

                // 名称气泡：圆角 + 淡底 + 居中文字，不再是那条下划线。
                // 文字超长在气泡内省略，绝不撑宽模块 —— 组内/组外间距都是定值。
                //
                // 颜色必须用 SetResourceReference，不能 Res() 取一把刷子再赋上去：
                // FindResource 返回的是「此刻」那个 SolidColorBrush 实例，赋给属性等于把
                // 当时的颜色冻在元素上。换主题只换 Application.Resources 里的字典，这个
                // 属性还指着旧刷子 —— 表现就是「启动时深色，切浅色气泡还是深色；启动时
                // 浅色，切深色也一样」（v1.2.3 修的就是这条）。
                var label = new System.Windows.Controls.TextBlock
                {
                    FontSize = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Text = key == "clock" ? L10n.T("L.Clock") : _s.DisplayName(key)
                };
                label.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");

                var bubble = new System.Windows.Controls.Border
                {
                    Height = 20,
                    Width = 48,
                    Margin = new Thickness(0),
                    Padding = new Thickness(2, 0, 2, 0),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Cursor = Cursors.Hand,
                    // 左对齐而不是 Stretch：右沿要离右边那一列远一点，
                    // 左沿要贴着自己这行的名称，两个方向都要，只有固定宽度 + 靠左能做到。
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = L10n.T(key == "clock" ? "L.MetricDragTip" : "L.MetricNameTip"),
                    Child = label
                };
                bubble.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SegBg");
                bubble.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "SegBorder");
                System.Windows.Controls.Grid.SetColumn(bubble, 1);
                grid.Children.Add(bubble);

                // FPS 行：名称和数值气泡之间那枚小波动线按钮 —— 跟屏幕切换段的显示器
                // 图标同一套（22×22 图标按钮 + 主题前景色），点一下开关浮窗下方那条 FPS 线。
                if (key == "fps")
                {
                    _sparkGlyph = SparkGlyph("TextSecondary", false);
                    _btnSpark = new System.Windows.Controls.Button
                    {
                        Style = (Style)FindResource("SparkToggleButton"),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 2, 0),
                        ToolTip = L10n.T("L.SparkButtonTip"),
                        Content = _sparkGlyph
                    };
                    _btnSpark.Click += OnSparkToggleClick;
                    System.Windows.Controls.Grid.SetColumn(_btnSpark, 0);
                    grid.Children.Add(_btnSpark);
                }

                // 感叹号：气泡右侧、贴模块右端，与气泡之间留约 11 DIP。
                // 它原来挤在「CPU 温度」文字右边，气泡一靠左就被压住了；
                // 放到这里既不挡字，也不会被误读成属于右边那一列。
                //
                // 右侧那 -6 的负外边距是有意的：CT 在右列最右，模块右沿外面就是卡片
                // 14 DIP 的内边距，借用其中 6 DIP 把感叹号推得离气泡远一点，间隙才不像
                // 贴在胶囊上。左列那五行不受影响（它们没有感叹号）。
                if (isCt)
                {
                    BtnTempWarn.HorizontalAlignment = HorizontalAlignment.Right;
                    BtnTempWarn.VerticalAlignment = VerticalAlignment.Center;
                    BtnTempWarn.Margin = new Thickness(0, 0, -6, 0);
                    System.Windows.Controls.Grid.SetColumn(BtnTempWarn, 1);
                    grid.Children.Add(BtnTempWarn);
                }

                _modules[key] = grid;
                _bubbles[key] = bubble;
                _bubbleLabels[key] = label;
                _units[key] = unit;

                if (key != "clock") BuildNamePopup(key, bubble);

                // 整块都能拖：左侧 CheckBox 的文字区、中间的空隙、右侧气泡都算把手。
                // 只有那枚 40×22 的开关轨道不能拖 —— 它是用来点开关的，按下去要照常切换。
                grid.PreviewMouseLeftButtonDown += (s, e) =>
                {
                    if (_dragging) return;
                    var src = e.OriginalSource as System.Windows.DependencyObject;
                    if (IsOnSwitchTrack(src)) return;
                    // 感叹号 / 小波动线按钮是按钮：点它是「看原因 / 去修复」「开/关波动线」，
                    // 不该顺手把这行拖起来。
                    if (IsInside(src, BtnTempWarn)) return;
                    if (_btnSpark != null && IsInside(src, _btnSpark)) return;
                    _dragKey = key;
                    _dragSource = src;
                    _dragCheckbox = FindAncestor<System.Windows.Controls.CheckBox>(src);
                    _dragOrigin = e.GetPosition(MetricHost);
                    _clickKey = IsInside(src, bubble) ? key : null;
                    _dragArmed = true;
                };
            }

            // 不再用 DoDragDrop：那套是「拖影 + 松手才重排」，中间没有挤压反馈，
            // 而且必须等系统拖拽手势启动，手感很僵。现在走实时重排，见 OnMetricDragMove。

            RefreshSparkButton();
        }

        /// <summary>诊断用：FPS 行那枚小波动线按钮（位置 / 亮灭 / 点击）。</summary>
        public System.Windows.FrameworkElement SparkToggleButtonElement { get { return _btnSpark; } }
        public bool SparkToggleOn { get { return _btnSpark != null && object.Equals(_btnSpark.Tag, "on"); } }
        /// <summary>诊断用：外观卡片里那枚「波动线」开关此刻的状态。</summary>
        public bool SparklineSwitchState { get { return ChkSparkline.IsChecked == true; } }
        public string SparkToggleGlyphColor
        {
            get
            {
                var sb = _sparkGlyph == null ? null : _sparkGlyph.Stroke as SolidColorBrush;
                return sb == null ? "" : sb.Color.ToString();
            }
        }
        /// <summary>诊断用：小波动线按钮此刻的底色（ARGB）。</summary>
        public string SparkToggleBgColor
        {
            get
            {
                var sb = _btnSpark == null ? null : _btnSpark.Background as SolidColorBrush;
                return sb == null ? "" : sb.Color.ToString();
            }
        }

        // ------------------------------------------------------------------
        // 实时挤压式拖动
        //
        // 旧做法：5 DIP 阈值 → DoDragDrop → 松手才重排。既只有气泡能起手，
        // 中间又没有任何反馈，手感很僵。现在：按下即记起点，超过 3 DIP 进入拖动，
        // 被拖模块跟着鼠标走，其余模块被「挤开」并滑到新位置，松手落位。
        // ------------------------------------------------------------------

        private static T FindAncestor<T>(System.Windows.DependencyObject node) where T : System.Windows.DependencyObject
        {
            while (node != null)
            {
                var t = node as T;
                if (t != null) return t;
                node = VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        /// <summary>开关轨道（40×22 那块）与滑块要能正常点击，不能当把手。</summary>
        private static bool IsOnSwitchTrack(System.Windows.DependencyObject node)
        {
            var cb = FindAncestor<System.Windows.Controls.CheckBox>(node);
            if (cb == null || cb.Template == null) return false;
            var track = cb.Template.FindName("Track", cb) as System.Windows.FrameworkElement;
            var knob = cb.Template.FindName("Knob", cb) as System.Windows.FrameworkElement;
            return (track != null && IsInside(node, track)) || (knob != null && IsInside(node, knob));
        }

        // ------------------------------------------------------------------
        // 真实拖动留痕（--drag-live 专用；正常运行 DragTracePath 为 null，零开销）
        //
        // 前三轮都是在离屏探针里「喂坐标」，探针里一切自洽，真实窗口里却错位 ——
        // 说明分歧发生在探针与真实输入之间（GetPosition 的坐标空间、DPI、格子尺寸、
        // 动画中途的实际布局）。所以这里只记录、不判定，让真实鼠标跑一遍再定案。
        // ------------------------------------------------------------------
        public static string DragTracePath;

        private static void DragLog(string line)
        {
            if (DragTracePath == null) return;
            try { System.IO.File.AppendAllText(DragTracePath, line + Environment.NewLine); }
            catch (Exception) { }
        }

        public static void DragTraceStatic(string line) { DragLog(line); }

        /// <summary>把 MetricHost / 每个模块的 DIP 矩形与屏幕坐标写进日志，供外部真鼠标定位。</summary>
        public void DragLogGeometry(string stage)
        {
            if (DragTracePath == null) return;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var hs = MetricHost.PointToScreen(new System.Windows.Point(0, 0));
            int rows = MetricRows();
            DragLog(string.Format(
                "[{0}] host dip={1:0.0}x{2:0.0} screenTL=({3:0},{4:0}) dpi={5:0.00}x{6:0.00} n={7} cell={8:0.0}x{9:0.0}",
                stage, MetricHost.ActualWidth, MetricHost.ActualHeight, hs.X, hs.Y,
                dpi.DpiScaleX, dpi.DpiScaleY, MetricHost.Children.Count,
                MetricHost.ActualWidth / 2.0, MetricHost.ActualHeight / rows));
            foreach (var kv in _modules)
            {
                var fe = kv.Value;
                var tl = fe.TranslatePoint(new System.Windows.Point(0, 0), MetricHost);
                var sc = fe.PointToScreen(new System.Windows.Point(0, 0));
                DragLog(string.Format("  mod {0,-5} dip=({1:0.0},{2:0.0}) {3:0.0}x{4:0.0} screen=({5:0},{6:0})",
                    kv.Key, tl.X, tl.Y, fe.ActualWidth, fe.ActualHeight, sc.X, sc.Y));
            }
        }

        private void OnMetricDragMove(object sender, MouseEventArgs e)
        {
            if (!_dragArmed || _dragKey == null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                // 抬起事件可能被更里层的控件吃掉（开关、气泡、改名浮层都会各管一段），
                // 一旦漏收，拖动就会停在「已排好序但没落地」的半截状态。这里兜底：
                // 还在拖就按预览顺序落地，别让整段拖动白做。
                if (_dragging) CommitDrag("move");
                else CancelDrag();
                return;
            }

            var p = e.GetPosition(MetricHost);
            if (DragTracePath != null)
            {
                var inWin = e.GetPosition(this);
                DragLog(string.Format("[move] key={0} ptr=({1:0.0},{2:0.0}) win=({3:0.0},{4:0.0}) dragging={5} target={6}",
                    _dragKey, p.X, p.Y, inWin.X, inWin.Y, _dragging, _dragTarget));
            }
            if (!_dragging)
            {
                // 3 DIP 就够：鼠标按下时的轻微抖动不该触发拖动，但也不该让用户觉得「拽不动」。
                if (Math.Abs(p.X - _dragOrigin.X) < 3 && Math.Abs(p.Y - _dragOrigin.Y) < 3) return;
                BeginDrag(p);
            }

            _dragGhost = new System.Windows.Point(p.X - _grabOffset.X, p.Y - _grabOffset.Y);
            MoveGhost();

            // 落点按**指针所在的格子**算，与用户看到的画面同一锚点。
            // 前两版分别用指针+错误修正、格心推导，都会出现「没碰到就动 / 错位」。
            int target = MetricDropIndexByPointer(p);
            if (target == _dragTarget) return;
            _dragTarget = target;
            _previewOrder = Reordered(_previewOrder, _dragKey, target);
            SetPreviewOrder(_previewOrder);
            if (DragTracePath != null)
            {
                DragLog(string.Format("[swap] ptr=({0:0.0},{1:0.0}) -> target={2} order=[{3}]",
                    p.X, p.Y, target, string.Join(",", _previewOrder)));
            }
        }

        private void BeginDrag(System.Windows.Point p, bool capture = true)
        {
            var src = _modules[_dragKey];
            _dragging = true;
            _clickKey = null;
            // 起手顺序取**面板当前显示的顺序**，不取配置里的 ItemOrder。
            // 两者一旦不同步（任何一次没落地成功的拖动都会造成这种局面），
            // 用配置重建就会在第一次换位时把整块面板弹回配置的顺序 —— 用户看到的是
            // 「我一拖，别的项全跳回原位」。面板是用户眼前的真相，以它为准。
            _previewOrder = new System.Collections.Generic.List<string>(MetricOrderForAudit);
            if (_previewOrder.Count == 0) _previewOrder = _s.OrderedKeys();
            _dragTarget = _previewOrder.IndexOf(_dragKey);

            _dragLayoutTopLeft = src.TranslatePoint(new System.Windows.Point(0, 0), MetricHost);
            _grabOffset = new System.Windows.Point(_dragOrigin.X - _dragLayoutTopLeft.X,
                                                   _dragOrigin.Y - _dragLayoutTopLeft.Y);
            _dragGhost = new System.Windows.Point(p.X - _grabOffset.X, p.Y - _grabOffset.Y);

            if (DragTracePath != null)
            {
                DragLog(string.Format(
                    "[begin] key={0} origin=({1:0.0},{2:0.0}) layoutTL=({3:0.0},{4:0.0}) grab=({5:0.0},{6:0.0}) idx={7} order=[{8}]",
                    _dragKey, _dragOrigin.X, _dragOrigin.Y, _dragLayoutTopLeft.X, _dragLayoutTopLeft.Y,
                    _grabOffset.X, _grabOffset.Y, _dragTarget, string.Join(",", _previewOrder)));
                DragLogGeometry("begin");
            }

            _dragTransform = new System.Windows.Media.TranslateTransform();
            src.RenderTransform = _dragTransform;
            System.Windows.Controls.Panel.SetZIndex(src, 50);
            src.Opacity = 0.92;
            // 捕获在宿主上而不是被拖模块上：重排会 Clear/Add 子元素，
            // 捕获落在子项上会随移除一起丢掉，拖到一半就收不到 MouseMove。
            if (capture) Mouse.Capture(MetricHost, CaptureMode.Element);
        }

        private void MoveGhost()
        {
            if (_dragTransform == null || _dragKey == null) return;
            System.Windows.Controls.Grid src;
            if (!_modules.TryGetValue(_dragKey, out src)) return;
            _dragTransform.X = _dragGhost.X - _dragLayoutTopLeft.X;
            _dragTransform.Y = _dragGhost.Y - _dragLayoutTopLeft.Y;
        }

        /// <summary>
        /// 把预览顺序落地并清干净拖动状态。
        ///
        /// 顺序：**先落地，再复位视觉**。落地是这次拖动的全部意义，后面几步纯属收尾，
        /// 任何一步抛异常都不该把顺序吞掉 —— v1.2.0 就是死在收尾那句
        /// <c>IsPressedProperty</c> 上（只读 DP，外部 SetValue 必抛），结果异常发生在
        /// <c>SetOrder</c> 之前：不落盘、不重建、拖动状态不清，用户看到的就是
        /// 「抓一下松开，别的项乱动，顺序还不生效」，而面板里那句判定怎么改都没用。
        /// </summary>
        private void CommitDrag(string why)
        {
            // 重入保护：下面释放捕获会重入输入处理，排队的 MouseMove 会立刻回进
            // OnMetricDragMove，看到按键已松又调一次 CommitDrag —— 同一次拖动会落地两遍、
            // 重建两遍面板（视觉上闪一下）。
            if (_committing || !_dragging || _dragKey == null) return;
            _committing = true;
            try
            {
                var order = _previewOrder;
                string key = _dragKey;
                var box = _dragCheckbox;

                // 先落地：这是这次拖动的全部意义。
                _s.SetOrder(order);
                DragLog(string.Format("[commit:{0}] order=[{1}]", why, string.Join(",", _s.OrderedKeys())));

                // IsPressed 是注册时带 DependencyPropertyKey 的只读属性，外部 SetValue 必抛
                // InvalidOperationException（v1.2.0 就是死在这行，而且异常发生在 SetOrder 之前）。
                // 合法复位：让它自己走一遍「捕获丢失」—— ButtonBase.OnLostMouseCapture 会把它置回 false。
                try
                {
                    if (box != null && box.IsPressed)
                    {
                        box.CaptureMouse();
                        box.ReleaseMouseCapture();
                    }
                }
                catch (Exception) { }

                try
                {
                    System.Windows.Controls.Grid src;
                    if (_modules.TryGetValue(key, out src))
                    {
                        src.RenderTransform = null;
                        src.Opacity = 1.0;
                        System.Windows.Controls.Panel.SetZIndex(src, 0);
                    }
                }
                catch (Exception) { }

                // 捕获的释放交给 CancelDrag：这里再放一次会让输入处理重入。
                CancelDrag();
                RebuildMetricOrder();
                Emit();
            }
            finally { _committing = false; }
        }

        private void OnMetricDragUp(object sender, MouseButtonEventArgs e)
        {
            if (DragTracePath != null)
                DragLog(string.Format("[up] dragging={0} armed={1} key={2} box={3} pressed={4}",
                    _dragging, _dragArmed, _dragKey, _dragCheckbox == null ? "-" : "y",
                    _dragCheckbox == null ? "-" : _dragCheckbox.IsPressed.ToString()));
            if (!_dragging)
            {
                if (_dragArmed)
                {
                    string click = _clickKey;
                    CancelDrag();
                    if (click != null) OpenNamePopup(click);
                }
                return;
            }

            // 从 CheckBox 文字区起手拖完，必须吃掉这次 MouseUp，否则开关被顺手切换。
            e.Handled = true;
            CommitDrag("up");
        }

        private void CancelDrag()
        {
            if (_dragging && _dragKey != null)
            {
                System.Windows.Controls.Grid src;
                if (_modules.TryGetValue(_dragKey, out src))
                {
                    src.RenderTransform = null;
                    src.Opacity = 1.0;
                    System.Windows.Controls.Panel.SetZIndex(src, 0);
                }
                if (Mouse.Captured == MetricHost) Mouse.Capture(null);
            }
            _dragging = false;
            _dragArmed = false;
            _dragKey = null;
            _dragSource = null;
            _dragCheckbox = null;
            _clickKey = null;
            _previewOrder = null;
            _dragTarget = -1;
            _dragTransform = null;
        }

        /// <summary>拖放与自检共用同一份重排规则，避免「验的是另一份代码」。</summary>
        private static System.Collections.Generic.List<string> Reordered(
            System.Collections.Generic.IList<string> source, string key, int target)
        {
            var order = new System.Collections.Generic.List<string>(source);
            int from = order.IndexOf(key);
            if (from < 0) return order;
            // target 是「被拖项要占据的格子下标」，不是「在原数组里的插入点」。
            // RemoveAt 已经把 from 之后的元素整体前移一位，Insert(target) 正好让它落到目标格。
            // 以前这里多减一次 target：往上拖没问题（target < from），但鼠标扫过更上方再回到
            // 目标格时（target > from），减完会插到前一格，导致「上面的上面」跟着错位、回不去。
            order.RemoveAt(from);
            if (target < 0) target = 0;
            if (target > order.Count) target = order.Count;
            order.Insert(target, key);
            return order;
        }

        /// <summary>按预览顺序重挂模块；被挤开的模块从当前视觉位置平滑滑到新格。</summary>
        private void SetPreviewOrder(System.Collections.Generic.List<string> order)
        {
            var visual = new System.Collections.Generic.Dictionary<string, System.Windows.Point>();
            foreach (var kv in _modules)
                visual[kv.Key] = kv.Value.TranslatePoint(new System.Windows.Point(0, 0), MetricHost);

            foreach (var kv in _modules)
                kv.Value.RenderTransform = null;

            MetricHost.Children.Clear();
            int half = (order.Count + 1) / 2;
            for (int r = 0; r < half; r++)
            {
                AddMetricChild(order[r]);
                int right = r + half;
                if (right < order.Count) AddMetricChild(order[right]);
            }
            MetricHost.UpdateLayout();

            foreach (var kv in _modules)
            {
                var now = kv.Value.TranslatePoint(new System.Windows.Point(0, 0), MetricHost);
                double dx = visual[kv.Key].X - now.X;
                double dy = visual[kv.Key].Y - now.Y;
                if (kv.Key == _dragKey)
                {
                    // 被拖项换了格子，补掉「格子跳变」，让它继续跟在鼠标下。
                    _dragLayoutTopLeft = now;
                    kv.Value.RenderTransform = _dragTransform;
                    MoveGhost();
                    continue;
                }
                if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) continue;
                var t = new System.Windows.Media.TranslateTransform(dx, dy);
                kv.Value.RenderTransform = t;
                Slide(t, System.Windows.Media.TranslateTransform.XProperty, 0);
                Slide(t, System.Windows.Media.TranslateTransform.YProperty, 0);
            }

            if (DragTracePath != null)
            {
                var sb = new System.Text.StringBuilder("[layout]");
                for (int i = 0; i < MetricHost.Children.Count; i++)
                {
                    var fe = MetricHost.Children[i] as System.Windows.FrameworkElement;
                    if (fe == null) continue;
                    var tt = fe.RenderTransform as System.Windows.Media.TranslateTransform;
                    double ox = tt == null ? 0 : tt.Value.OffsetX;
                    double oy = tt == null ? 0 : tt.Value.OffsetY;
                    sb.AppendFormat(" {0}@p{1}({2:0.0},{3:0.0})", fe.Tag, i, ox, oy);
                }
                DragLog(sb.ToString());
            }
        }

        private static void Slide(System.Windows.Media.TranslateTransform t,
                                  System.Windows.DependencyProperty prop, double to)
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(150));
            a.EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            };
            t.BeginAnimation(prop, a);
        }

        /// <summary>气泡点击后弹出的小窗：改名字 / 恢复默认 / 取消。Esc 也能关。</summary>
        private void BuildNamePopup(string key, System.Windows.Controls.Border anchor)
        {
            var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(11, 9, 11, 9) };
            var title = new System.Windows.Controls.TextBlock
            {
                Text = L10n.T("L.MetricNameEditTitle"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimary");
            stack.Children.Add(title);

            var edit = new System.Windows.Controls.TextBox
            {
                Text = _s.DisplayName(key),
                FontSize = 12,
                MaxLength = 12,
                Height = 26,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(5, 0, 5, 0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            edit.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { ApplyNameEdit(key, edit.Text, false); e.Handled = true; }
                else if (e.Key == Key.Escape) { CloseNamePopup(key); e.Handled = true; }
            };
            stack.Children.Add(edit);

            // 三枚按钮沿用面板自己的 PrimaryButton / GhostButton 模板，
            // 不写裸 Button：裸按钮是系统灰方块，跟这张卡的圆角语言完全对不上。
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            var save = PopupButton("PrimaryButton", "L.MetricNameSave", 58, new Thickness(0, 0, 6, 0));
            save.Click += (s, e) => ApplyNameEdit(key, edit.Text, false);
            var reset = PopupButton("GhostButton", "L.MetricNameResetDefault", 80, new Thickness(0, 0, 6, 0));
            reset.Click += (s, e) => ApplyNameEdit(key, "", true);
            var cancel = PopupButton("GhostButton", "L.MetricNameCancel", 58, new Thickness(0));
            cancel.Click += (s, e) => CloseNamePopup(key);
            row.Children.Add(save);
            row.Children.Add(reset);
            row.Children.Add(cancel);
            stack.Children.Add(row);

            // 改名窗是窗口内嵌浮层（NamePopupLayer/NamePopupShell），不是独立 Popup 窗口。
            // 独立 Popup 四角会露 Win32 黑底；内嵌则圆角外自然透明。
            // 框只有一层，就画在这里；宿主 NamePopupShell 是透明的定位容器，不再画框。
            // （以前宿主和内容各画一套 Border+圆角，两道 1px 边贴在一起就是「双框」。）
            var shell = new System.Windows.Controls.Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Child = stack
            };
            // 用动态资源而不是 Res()：切主题时底色/边线要跟着变，一次性刷子做不到。
            shell.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "InputBg");
            shell.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "WindowBorder");
            _nameEdits[key] = edit;
            _nameAnchors[key] = anchor;
            _namePopups[key] = shell;
            _nameSaveButtons[key] = save;
            _nameResetButtons[key] = reset;
            _nameCancelButtons[key] = cancel;
            _nameTitles[key] = title;
        }

        /// <summary>小窗按钮：复用面板的按钮模板，只按内容把内边距收紧到 28 DIP 高。</summary>
        private System.Windows.Controls.Button PopupButton(string styleKey, string langKey,
                                                           double width, Thickness margin)
        {
            var b = new System.Windows.Controls.Button
            {
                Content = L10n.T(langKey),
                Width = width,
                Height = 28,
                Margin = margin,
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 12
            };
            var style = TryFindResource(styleKey) as Style;
            if (style != null) b.Style = style;
            return b;
        }

        /// <summary>气泡与小窗的文字是代码写的，不吃 DynamicResource，切语言时要重赋。</summary>
        private void RefreshMetricLang()
        {
            foreach (var kv in _bubbles)
                kv.Value.ToolTip = L10n.T(kv.Key == "clock" ? "L.MetricDragTip" : "L.MetricNameTip");
            System.Windows.Controls.TextBlock clockLabel;
            if (_bubbleLabels.TryGetValue("clock", out clockLabel)) clockLabel.Text = L10n.T("L.Clock");
            foreach (var kv in _nameTitles) kv.Value.Text = L10n.T("L.MetricNameEditTitle");
            foreach (var kv in _nameSaveButtons) kv.Value.Content = L10n.T("L.MetricNameSave");
            foreach (var kv in _nameResetButtons) kv.Value.Content = L10n.T("L.MetricNameResetDefault");
            foreach (var kv in _nameCancelButtons) kv.Value.Content = L10n.T("L.MetricNameCancel");
        }

        private void OpenNamePopup(string key)
        {
            System.Windows.Controls.Border shell;
            System.Windows.Controls.TextBox edit;
            System.Windows.FrameworkElement anchor;
            if (!_namePopups.TryGetValue(key, out shell) || !_nameEdits.TryGetValue(key, out edit)
                || !_nameAnchors.TryGetValue(key, out anchor)) return;
            edit.Text = _s.DisplayName(key);
            // 同一时刻只挂一个内容；NamePopupLayer 显隐即开窗/关窗。
            _activeNameKey = key;
            NamePopupShell.Child = shell;
            NamePopupLayer.Visibility = Visibility.Visible;
            PositionNamePopup(anchor);
            UpdateLayout();
            edit.Focus();
            edit.SelectAll();
        }

        /// <summary>把浮层宿主摆到气泡正下方；贴近右/下边界时往内收，别超出窗口。</summary>
        private void PositionNamePopup(System.Windows.FrameworkElement anchor)
        {
            var p = anchor.TransformToAncestor(this).Transform(new System.Windows.Point(0, anchor.ActualHeight));
            double left = p.X;
            double top = p.Y + 4;
            NamePopupShell.Margin = new Thickness(0);
            NamePopupLayer.UpdateLayout();
            double w = NamePopupShell.ActualWidth, h = NamePopupShell.ActualHeight;
            if (w <= 0 || h <= 0) { NamePopupShell.Margin = new Thickness(left, top, 0, 0); return; }
            if (left + w > ActualWidth - 6) left = System.Math.Max(6, ActualWidth - 6 - w);
            if (top + h > ActualHeight - 6) top = System.Math.Max(6, p.Y - h - 4);
            NamePopupShell.Margin = new Thickness(left, top, 0, 0);
        }

        private void CloseNamePopup(string key)
        {
            NamePopupLayer.Visibility = Visibility.Collapsed;
            NamePopupShell.Child = null;
        }

        /// <summary>点浮层空白（圆角外的 Transparent 区域）关掉小窗。</summary>
        private void OnNamePopupLayerDown(object sender, MouseButtonEventArgs e)
        {
            if (NamePopupLayer.Visibility != Visibility.Visible) return;
            var src = e.OriginalSource as System.Windows.DependencyObject;
            if (src != null && IsInside(src, NamePopupShell)) return;
            e.Handled = true;
            CloseNamePopup(_activeNameKey);
        }

        private string _activeNameKey;

        /// <summary>保存 / 恢复默认共用一个入口，自检也走这里，不另写一份。</summary>
        private void ApplyNameEdit(string key, string text, bool resetToDefault)
        {
            CloseNamePopup(key);
            if (_loading) return;
            if (!resetToDefault)
            {
                string v = (text ?? "").Trim();
                if (v.Length > 12) v = v.Substring(0, 12);
                if (v == _s.DisplayName(key)) return;
                _s.SetDisplayName(key, v);
            }
            else
            {
                if (_s.RawName(key).Length == 0) return;
                _s.SetDisplayName(key, "");
            }
            System.Windows.Controls.TextBlock label;
            if (_bubbleLabels.TryGetValue(key, out label)) label.Text = _s.DisplayName(key);
            Emit();
        }

        private void CommitMetricName(string key, System.Windows.Controls.TextBox box)
        {
            ApplyNameEdit(key, box == null ? "" : box.Text, false);
        }

        private void RefreshMetricNames()
        {
            foreach (var kv in _bubbleLabels)
            {
                if (kv.Key == "clock") continue;
                kv.Value.Text = _s.DisplayName(kv.Key);
            }
        }

        /// <summary>
        /// 逻辑顺序 0..9 = 左列自上而下 0..4，右列自上而下 5..9。
        /// UniformGrid 按行优先摆放 Children，所以这里必须交错添加：
        /// 物理 #0=逻辑0(左行0) / #1=逻辑5(右行0) / #2=逻辑1(左行1) / #3=逻辑6(右行1) …
        /// </summary>
        private void RebuildMetricOrder()
        {
            InitMetricModules();
            MetricHost.Children.Clear();
            var keys = _s.OrderedKeys();
            int half = (keys.Count + 1) / 2;
            for (int r = 0; r < half; r++)
            {
                AddMetricChild(keys[r]);
                int right = r + half;
                if (right < keys.Count) AddMetricChild(keys[right]);
            }
        }

        private void AddMetricChild(string key)
        {
            System.Windows.Controls.Grid g;
            if (_modules.TryGetValue(key, out g)) MetricHost.Children.Add(g);
        }

        /// <summary>UniformGrid 物理下标 → 用户可理解的逻辑顺序下标（列优先）。</summary>
        private int PhysicalToLogical(int physical)
        {
            int half = (MetricHost.Children.Count + 1) / 2;
            return physical % 2 == 0 ? physical / 2 : half + physical / 2;
        }

        /// <summary>
        /// 显示项网格的行数（UniformGrid Columns=2 时的实际行数）。
        /// v1.2.5 从 10 项变 12 项后行数不再是常数 5，拖拽落点/格子尺寸全部改读它。
        /// </summary>
        private int MetricRows()
        {
            int n = MetricHost.Children.Count;
            return n <= 0 ? 1 : (n + 1) / 2;
        }

        /// <summary>
        /// 落点 → 逻辑插入下标（列优先）。按 UniformGrid 的**格子**算，而不是按模块的
        /// 当前位置算 —— 拖动时被拖项跟着鼠标跑、其他项正在滑动，量它们的 rect 会自己追自己。
        /// </summary>
        private int MetricDropIndex(System.Windows.Point p)
        {
            int n = MetricHost.Children.Count;
            if (n == 0) return 0;
            double cellW = MetricHost.ActualWidth / 2.0;
            int rows = MetricRows();
            double cellH = MetricHost.ActualHeight / rows;
            if (cellW <= 0 || cellH <= 0) return n;
            int col = p.X < cellW ? 0 : 1;
            int row = (int)System.Math.Floor(p.Y / cellH);
            if (row < 0) row = 0;
            if (row > rows - 1) row = rows - 1;
            int physical = row * 2 + col;
            if (physical >= n) physical = n - 1;
            return PhysicalToLogical(physical);
        }

        /// <summary>
        /// 实时拖动的落点：**指针所在的格子**（不是模块中心、也不是内容边距推算）。
        ///
        /// 为什么最终选这个锚点 —— 前两版都失败，失败原因不同但同源：都想用「模块几何」
        /// 去猜用户的意图，而用户的判断依据其实是光标压到了哪。
        ///   · 版本 A 用指针 → 但 Reordered 多减了一次 target，往返会钉在上一格（已修）。
        ///   · 版本 B 用格心 → 模块在格内贴顶、又带 10 DIP 底距（cellH=32、内容 22），
        ///     上移半格就换格，可见内容离目标还差 58 DIP，表现为「没碰到就动」。
        /// 指针锚点没有中间变量，用户看到光标进入哪一格就换到哪一格，与画面一致。
        ///
        /// 5 DIP 死区按行、列分别算：贴着格线抖动时不来回换序。
        /// </summary>
        private int MetricDropIndexByPointer(System.Windows.Point p)
        {
            int n = MetricHost.Children.Count;
            if (n == 0) return 0;
            double cellW = MetricHost.ActualWidth / 2.0;
            int rows = MetricRows();
            double cellH = MetricHost.ActualHeight / rows;
            if (cellW <= 0 || cellH <= 0) return _dragTarget < 0 ? 0 : _dragTarget;

            int row = (int)System.Math.Floor(p.Y / cellH);
            if (row < 0) row = 0;
            if (row > rows - 1) row = rows - 1;
            int col = p.X < cellW ? 0 : 1;

            if (_dragTarget < 0) return PhysicalToLogical(Math_Clamp(row * 2 + col, n));

            int half = (n + 1) / 2;
            int curPhys = _dragTarget < half ? _dragTarget * 2 : (_dragTarget - half) * 2 + 1;
            int curRow = curPhys / 2, curCol = curPhys % 2;

            const double deadband = 5.0;
            if (row != curRow)
            {
                double edge = row > curRow ? row * cellH : (row + 1) * cellH;
                if (System.Math.Abs(p.Y - edge) < deadband) row = curRow;
            }
            if (col != curCol)
            {
                double edge = col > curCol ? col * cellW : (col + 1) * cellW;
                if (System.Math.Abs(p.X - edge) < deadband) col = curCol;
            }
            int res = PhysicalToLogical(Math_Clamp(row * 2 + col, n));
            if (DragTracePath != null)
                DragLog(string.Format("[cell] ptr=({0:0.0},{1:0.0}) cell={2:0.0}x{3:0.0} r={4} c={5} cur(r={6},c={7}) tgt={8} prev={9}",
                    p.X, p.Y, cellW, cellH, row, col, curRow, curCol, res, _dragTarget));
            return res;
        }

        private static int Math_Clamp(int physical, int n)
        {
            if (physical < 0) return 0;
            if (physical >= n) return n - 1;
            return physical;
        }

        /// <summary>自检也走这个入口；与实时拖动共用 Reordered。</summary>
        private void ApplyMetricDrop(string key, int target)
        {
            _s.SetOrder(Reordered(_s.OrderedKeys(), key, target));
            RebuildMetricOrder();
            Emit();
        }

        // ---- 诊断用：模块数量 / 当前顺序 / 模式 ----
        public int MetricModuleCount { get { return MetricHost.Children.Count; } }

        public System.Windows.FrameworkElement MetricHostElement { get { return MetricHost; } }

        /// <summary>逻辑顺序：左列自上而下，然后右列自上而下 —— 与浮窗顺序一致。</summary>
        public string[] MetricOrderForAudit
        {
            get
            {
                var list = new System.Collections.Generic.List<string>();
                var kids = MetricHost.Children;
                for (int i = 0; i < kids.Count; i += 2) AddTag(list, kids[i]);   // 左列
                for (int i = 1; i < kids.Count; i += 2) AddTag(list, kids[i]);   // 右列
                return list.ToArray();
            }
        }

        private static void AddTag(System.Collections.Generic.List<string> list, object child)
        {
            var fe = child as System.Windows.FrameworkElement;
            if (fe != null && fe.Tag != null) list.Add(fe.Tag.ToString());
        }

        /// <summary>自检用：某 key 当前落在 UniformGrid 的第几个物理格里。</summary>
        public int MetricPhysicalIndexForAudit(string key)
        {
            for (int i = 0; i < MetricHost.Children.Count; i++)
            {
                var fe = MetricHost.Children[i] as System.Windows.FrameworkElement;
                if (fe != null && fe.Tag != null && fe.Tag.ToString() == key) return i;
            }
            return -1;
        }

        /// <summary>自检用：界面上还有没有上一版那种三横线手柄（应为 0）。</summary>
        public int MetricGripCount
        {
            get
            {
                int n = 0;
                CountCursor(MetricHost, ref n);
                return n;
            }
        }

        private static void CountCursor(System.Windows.DependencyObject root, ref int n)
        {
            var fe = root as System.Windows.FrameworkElement;
            if (fe != null && fe.Cursor == Cursors.SizeAll) n++;
            int c = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++) CountCursor(VisualTreeHelper.GetChild(root, i), ref n);
        }

        /// <summary>
        /// 自检专用：走真实拖拽重排链路（同一个 BeginDrag / SetPreviewOrder / Reordered）。
        /// 鼠标事件本身没法在离屏探针里合成到指定坐标，所以这里喂坐标，
        /// 覆盖的是「拖动到底有没有按列优先落位」这一条。
        /// </summary>
        public string[] LiveDragForAudit(string key, System.Windows.Point from, System.Windows.Point to)
        {
            _dragKey = key;
            _dragArmed = true;
            _dragOrigin = from;
            BeginDrag(to, false);
            _dragArmed = false;      // 离屏探针没有真实按键，别让窗口级 MouseMove 走 CancelDrag
            _dragGhost = new System.Windows.Point(to.X - _grabOffset.X, to.Y - _grabOffset.Y);
            MoveGhost();
            _dragTarget = MetricDropIndexByPointer(to);
            _previewOrder = Reordered(_previewOrder, key, _dragTarget);
            SetPreviewOrder(_previewOrder);
            _s.SetOrder(_previewOrder);
            CancelDrag();
            RebuildMetricOrder();
            UpdateLayout();
            return MetricOrderForAudit;
        }

        /// <summary>
        /// 自检专用：一次拖动里的多次 Move —— 鼠标先扫过更上方的格子，再回到目标格。
        /// 回归用：旧版 Reordered 在 target>from 时多减一次，扫过去再回来会被钉在上一格，
        /// 表现为「我想拖到 X 上面，X 上面的 Y 却动了」。points 全是 MetricHost 坐标。
        /// </summary>
        public string[] LiveDragSequenceForAudit(string key, System.Windows.Point[] points,
                                                  System.Windows.Point grabOffset)
        {
            if (points == null || points.Length == 0) return MetricOrderForAudit;
            _dragKey = key;
            _dragArmed = true;
            _dragOrigin = new System.Windows.Point(points[0].X + grabOffset.X,
                                                   points[0].Y + grabOffset.Y);
            BeginDrag(_dragOrigin, false);
            _dragArmed = false;
            // 探针里 points 是**指针位置**（与真实拖动同一锚点）：ghost 用来摆视觉，
            // 落点只看指针在哪一格 —— 两者都用调用方给的坐标，不依赖离屏后可能过期的布局。
            _grabOffset = grabOffset;
            for (int i = 0; i < points.Length; i++)
            {
                _dragGhost = new System.Windows.Point(points[i].X - grabOffset.X,
                                                      points[i].Y - grabOffset.Y);
                MoveGhost();
                _dragTarget = MetricDropIndexByPointer(points[i]);
                _previewOrder = Reordered(_previewOrder, key, _dragTarget);
                SetPreviewOrder(_previewOrder);
            }
            _s.SetOrder(_previewOrder);
            CancelDrag();
            RebuildMetricOrder();
            UpdateLayout();
            return MetricOrderForAudit;
        }

        /// <summary>
        /// 自检专用：走**真实的收尾链路**（CommitDrag），并且故意让起手落在 CheckBox 上。
        ///
        /// 回归用：v1.2.0 在抬起里写 <c>ButtonBase.IsPressedProperty</c>（只读 DP，
        /// 外部 SetValue 必抛 InvalidOperationException），而异常发生在 <c>SetOrder</c> 之前，
        /// 于是每次拖动都「排好了序却不落地」，面板还被留在半截状态。
        /// 这个异常会被 AppDomain 处理器吞掉 —— 光看「程序没崩」永远发现不了，
        /// 必须在这里主动调一遍并把结果回给断言。
        ///
        /// 返回值：<c>ok|顺序|状态|粘滞</c>，全部命中才算过。
        /// </summary>
        public string CommitDragForAudit(string key, System.Windows.Point from, System.Windows.Point to)
        {
            string before = string.Join(",", _s.OrderedKeys());

            _dragKey = key;
            _dragArmed = true;
            _dragOrigin = from;
            BeginDrag(from, false);
            _dragArmed = false;
            _dragCheckbox = MetricSwitchFor(key) as System.Windows.Controls.CheckBox;

            _dragGhost = new System.Windows.Point(to.X - _grabOffset.X, to.Y - _grabOffset.Y);
            MoveGhost();
            int t = MetricDropIndexByPointer(to);
            if (t != _dragTarget)
            {
                _dragTarget = t;
                _previewOrder = Reordered(_previewOrder, key, t);
                SetPreviewOrder(_previewOrder);
            }

            string err = null;
            try { CommitDrag("probe"); }
            catch (Exception ex) { err = ex.GetType().Name; }

            string after = string.Join(",", _s.OrderedKeys());
            return string.Format("{0}|{1}|{2}|{3}|changed={4}",
                err == null ? "ok" : "throw:" + err,
                after,
                _dragging ? "dragging" : "idle",
                _dragKey == null ? "clean" : "sticky",
                before != after);
        }

        /// <summary>
        /// 诊断专用：把一次拖动按密集步长走一遍，只在 target 变化时记录
        /// 「模块左上 y / target / 当时的完整顺序」。用来定案「没碰到 X 却动了 Y」
        /// 到底发生在哪一格边界，避免靠截图或手感猜。
        /// </summary>
        public string DragTraceForAudit(string key, double x, double fromY, double toY,
                                        double stepY, System.Windows.Point grabOffset)
        {
            _dragKey = key;
            _dragArmed = true;
            _dragOrigin = new System.Windows.Point(x + grabOffset.X, fromY + grabOffset.Y);
            BeginDrag(_dragOrigin, false);
            _dragArmed = false;
            _grabOffset = grabOffset;

            double cellW = MetricHost.ActualWidth / 2.0, cellH = MetricHost.ActualHeight / MetricRows();
            var sb = new System.Text.StringBuilder();
            sb.AppendFormat("cell={0:0.0}x{1:0.0} host={2:0.0}x{3:0.0} ",
                cellW, cellH, MetricHost.ActualWidth, MetricHost.ActualHeight);
            for (double y = fromY; y >= toY - 0.01; y -= stepY)
            {
                var ptr = new System.Windows.Point(x, y);
                _dragGhost = new System.Windows.Point(ptr.X - grabOffset.X, ptr.Y - grabOffset.Y);
                MoveGhost();
                int t = MetricDropIndexByPointer(ptr);
                if (t != _dragTarget)
                {
                    _dragTarget = t;
                    _previewOrder = Reordered(_previewOrder, key, t);
                    SetPreviewOrder(_previewOrder);
                    sb.AppendFormat("| y={0:0.0} t={1} [{2}] ", y, t,
                        string.Join(",", _previewOrder));
                }
            }
            CancelDrag();
            RebuildMetricOrder();
            UpdateLayout();
            return sb.ToString();
        }

        /// <summary>
        /// 自检专用：改名窗走窗口内嵌浮层（圆角外透明，杜绝四角黑块），不再是独立 Popup。
        /// 验证：浮层背景 Transparent、内容边框是圆角、且内容挂得到宿主上。
        /// </summary>
        public bool NamePopupLayeredForAudit(string key)
        {
            System.Windows.Controls.Border shell;
            if (!_namePopups.TryGetValue(key, out shell)) return false;
            var layerBg = NamePopupLayer.Background as System.Windows.Media.SolidColorBrush;
            if (layerBg == null || layerBg.Color.A != 0) return false;
            // 框只能有一层：内容容器带 1px 边框 + 7 圆角，宿主只做透明定位。
            // 两道 1px 线贴在一起就是用户看到的「双框」。
            if (shell.BorderThickness.Left <= 0) return false;
            if (shell.CornerRadius.TopLeft <= 0) return false;
            if (NamePopupShell.BorderThickness.Left != 0) return false;
            if (NamePopupShell.CornerRadius.TopLeft != 0) return false;
            // 真开一次：内容必须挂到宿主 Border 上，且浮层可见。
            OpenNamePopup(key);
            bool ok = ReferenceEquals(NamePopupShell.Child, shell)
                      && NamePopupLayer.Visibility == Visibility.Visible;
            CloseNamePopup(key);
            return ok;
        }

        /// <summary>自检专用：左侧名称能起拖、开关轨道不能起拖。</summary>
        public string DragHandleProbeForAudit(string key)
        {
            var cb = MetricSwitchFor(key) as System.Windows.Controls.CheckBox;
            if (cb == null || cb.Template == null) return "no-checkbox";
            var track = cb.Template.FindName("Track", cb) as System.Windows.DependencyObject;
            var label = FindChild<System.Windows.Controls.TextBlock>(cb);
            bool trackBlocked = track != null && IsOnSwitchTrack(track);
            bool labelAllowed = label != null && !IsOnSwitchTrack(label);
            return (trackBlocked && labelAllowed) ? "ok" : "track=" + trackBlocked + ",label=" + labelAllowed;
        }

        /// <summary>自检专用：面板正在编辑的那份设置（浮窗断言要用同一份实例）。</summary>
        public AppSettings SettingsForAudit { get { return _s; } }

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
        /// 诊断用：把温度感叹号强制点亮。真实状态是 Collapsed（本机装过驱动）时，
        /// 想看它和气泡的间距只能这么做 —— 出图与几何断言都靠它。
        /// </summary>
        public void ForceTempWarn()
        {
            if (BtnTempWarn == null) return;
            BtnTempWarn.ToolTip = L10n.T("L.TempNeedDriver");
            BtnTempWarn.Visibility = Visibility.Visible;
            UpdateLayout();
        }

        /// <summary>
        /// 诊断用：显示项目卡里的十个开关，顺序 = 面板上实际从左上到右下的顺序
        /// （v1.2.0 起可以拖动排序，写死下标等于把断言焊在默认布局上）。
        /// </summary>
        public System.Windows.FrameworkElement[] MetricSwitches()
        {
            var list = new System.Collections.Generic.List<System.Windows.FrameworkElement>();
            foreach (object c in MetricHost.Children)
            {
                var fe = c as System.Windows.FrameworkElement;
                if (fe == null || fe.Tag == null) continue;
                var cb = MetricSwitchFor(fe.Tag.ToString());
                if (cb != null) list.Add(cb);
            }
            return list.ToArray();
        }

        // ---- 诊断用：模块化之后按 key 取件，不必再猜下标 ----

        /// <summary>显示项模块，顺序 = 面板上实际顺序。Tag 就是指标 key。</summary>
        public System.Windows.FrameworkElement[] MetricModules()
        {
            var list = new System.Collections.Generic.List<System.Windows.FrameworkElement>();
            foreach (object c in MetricHost.Children)
            {
                var fe = c as System.Windows.FrameworkElement;
                if (fe != null) list.Add(fe);
            }
            return list.ToArray();
        }

        public string MetricKeyOf(System.Windows.FrameworkElement module)
        {
            return module == null || module.Tag == null ? "" : module.Tag.ToString();
        }

        /// <summary>反过来：这枚开关属于哪个指标。</summary>
        public string MetricKeyFor(System.Windows.FrameworkElement switchFe)
        {
            if (switchFe == null) return "";
            foreach (var kv in _units)
            {
                if (ReferenceEquals(kv.Value, switchFe)) return kv.Key;
                if (ReferenceEquals(MetricSwitchFor(kv.Key), switchFe)) return kv.Key;
            }
            return "";
        }

        /// <summary>模块里的监控项本体（FT / CT 是 StackPanel，取里面的 CheckBox）。</summary>
        public System.Windows.FrameworkElement MetricSwitchFor(string key)
        {
            System.Windows.FrameworkElement unit;
            if (!_units.TryGetValue(key, out unit) || unit == null) return null;
            var cb = unit as System.Windows.Controls.CheckBox;
            if (cb != null) return cb;
            return FindChild<System.Windows.Controls.CheckBox>(unit);
        }

        /// <summary>
        /// 模块里那条「监控项名称」的文字块（开关右侧的 ContentPresenter 内）。
        /// 量名称与气泡之间到底隔了多少 DIP 只能拿它 —— 量 CheckBox 的外框没用，
        /// 它是 Stretch 撑满整列的，右沿永远贴着气泡。
        /// </summary>
        public System.Windows.Controls.TextBlock MetricNameLabelFor(string key)
        {
            var cb = MetricSwitchFor(key);
            if (cb == null) return null;
            return FindChild<System.Windows.Controls.TextBlock>(cb);
        }

        /// <summary>这一项的模块容器（每行 = 开关 + 气泡那一格），量「气泡离模块右沿多远」要用。</summary>
        public System.Windows.FrameworkElement MetricModuleFor(string key)
        {
            System.Windows.Controls.Grid g;
            return _modules.TryGetValue(key, out g) ? g : null;
        }

        /// <summary>模块右侧的名称气泡（时间块也有一枚，只是不弹改名小窗）。</summary>
        public System.Windows.FrameworkElement MetricNameBoxFor(string key)
        {
            System.Windows.Controls.Border bubble;
            return _bubbles.TryGetValue(key, out bubble) ? bubble : null;
        }

        /// <summary>气泡里的文字，改名后必须跟着变。</summary>
        public string MetricBubbleTextFor(string key)
        {
            System.Windows.Controls.TextBlock label;
            return _bubbleLabels.TryGetValue(key, out label) ? label.Text ?? "" : "";
        }

        /// <summary>自检用：点气泡是否弹出了改名小窗（内嵌浮层可见且挂的是该 key 的内容）。</summary>
        public bool NamePopupOpenForAudit(string key)
        {
            System.Windows.Controls.Border shell;
            return _namePopups.TryGetValue(key, out shell)
                   && NamePopupLayer.Visibility == Visibility.Visible
                   && ReferenceEquals(NamePopupShell.Child, shell);
        }

        /// <summary>自检用：模拟用户点气泡，返回小窗是否真的弹出来。</summary>
        public bool OpenNamePopupForAudit(string key)
        {
            OpenNamePopup(key);
            return NamePopupOpenForAudit(key);
        }

        public void CloseNamePopupForAudit(string key) { CloseNamePopup(key); }

        /// <summary>开关模板里那条轨道（判「左右两列开关是否真的齐」只能量它）。</summary>
        public System.Windows.FrameworkElement MetricTrackFor(string key)
        {
            var cb = MetricSwitchFor(key) as System.Windows.Controls.Control;
            if (cb == null || cb.Template == null) return null;
            return cb.Template.FindName("Track", cb) as System.Windows.FrameworkElement;
        }

        /// <summary>自检专用：把某个指标拖到第 target 位（走与拖放完全相同的一条路）。</summary>
        public string[] MoveMetricForAudit(string key, int target)
        {
            ApplyMetricDrop(key, target);
            UpdateLayout();
            return MetricOrderForAudit;
        }

        /// <summary>配图用：取名窗的可视树，单独出图核对按钮样式。</summary>
        public System.Windows.FrameworkElement NamePopupVisualForAudit(string key)
        {
            System.Windows.Controls.Border shell;
            if (!_namePopups.TryGetValue(key, out shell)) return null;
            // 出图截的是内容容器 —— 框画在它身上，宿主只是透明定位壳。
            if (NamePopupShell.Child == null) OpenNamePopup(key);
            return shell;
        }

        /// <summary>自检专用：点气泡 → 在小窗里敲名字 → 点保存，走真实链路。</summary>
        public string CommitMetricNameForAudit(string key, string text)
        {
            System.Windows.Controls.Button save;
            System.Windows.Controls.TextBox edit;
            if (!_nameSaveButtons.TryGetValue(key, out save) || !_nameEdits.TryGetValue(key, out edit)) return "";
            OpenNamePopup(key);
            edit.Text = text;
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            UpdateLayout();
            return MetricBubbleTextFor(key);
        }

        /// <summary>自检专用：点气泡 → 点「恢复默认」。</summary>
        public string ResetMetricNameForAudit(string key)
        {
            System.Windows.Controls.Button reset;
            if (!_nameResetButtons.TryGetValue(key, out reset)) return "";
            OpenNamePopup(key);
            reset.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            UpdateLayout();
            return MetricBubbleTextFor(key);
        }

        /// <summary>自检专用：改完设置后把面板重排回去（探针还原时要让界面跟着回到原样）。</summary>
        public void RebuildMetricOrderForAudit()
        {
            RebuildMetricOrder();
            UpdateLayout();
        }

        public void RefreshMetricNamesForAudit()
        {
            RefreshMetricNames();
            UpdateLayout();
        }

        private static T FindChild<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                var hit = c as T;
                if (hit != null) return hit;
                var deep = FindChild<T>(c);
                if (deep != null) return deep;
            }
            return null;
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

            // 显示项可以拖动排序：名字必须从 key 取，不能按下标配对 ——
            // 用户拖过一次之后下标就全变了，配错的名字会让「切换语言零位移」误报成漂移。
            var ms = MetricSwitches();
            foreach (var fe in ms)
            {
                string k = MetricKeyFor(fe);
                add("Chk" + (k.Length == 0 ? "?" : k), fe);
            }

            string[] cardNames = { "CardDisplay", "CardAppearance", "CardBehavior", "CardFrame" };
            var cs = Cards();
            for (int i = 0; i < cs.Length; i++) add(cardNames[i], cs[i]);

            add("TxtTextColor", TxtTextColor);
            add("HotkeyBox", HotkeyBox);
            add("BtnTheme", BtnTheme);
            return sb.ToString();
        }

        /// <summary>
        /// 诊断用：开关的「轨道」矩形 —— 光比 CheckBox 的 Top 是不够的。
        /// CheckBox 高度由内容撑开，同一行左右两个高度不等时（文字换行）Top 相同
        /// 而轨道中心差一截，肉眼就是「左右两列开关没对齐」。
        /// v1.2.0 起显示项目改成可拖动模块，轨道按 key 单独取（见 MetricTrackFor），
        /// 这里只留「行为」四枚，顺序仍是左列 2 个 + 右列 2 个。
        /// </summary>
        public System.Windows.FrameworkElement[] SwitchTracks()
        {
            var list = new System.Collections.Generic.List<System.Windows.FrameworkElement>();
            foreach (var fe in BehaviorSwitches())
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
            ChkCpuFreq.IsChecked = _s.ShowCpuFreq;
            ChkCorePeak.IsChecked = _s.ShowCorePeak;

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
            ChkSparkline.IsChecked = _s.ShowSparkline;
            RefreshSparkButton();

            _layoutColumn = _s.ColumnLayout;
            ApplyPanelTheme();
            CloseThemePopup();

            ChkLock.IsChecked = _s.LockPosition;
            ChkThrough.IsChecked = _s.ClickThrough;
            ChkTray.IsChecked = _s.ShowTrayIcon;
            ShowHotkey(_s.Hotkey, false, null);
            SetPositionMode(-1);

            // 显示项：先按配置重排模块，再把自定义名称灌回输入框。
            // 顺序与名称都存在 _s 里，Bind 是唯一能把它们同步到界面的入口。
            RebuildMetricOrder();
            RefreshMetricNames();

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
        /// 温度项的感叹号只在「组件确实没装」时出现 —— 那才是用户需要动手装东西的状态。
        ///
        /// no_access（装好了、但当前进程不是管理员）不再挂感叹号：组件已经在了，
        /// 用户装过一次就不该继续被提醒，而且面板底部「帧数、1% Low 与 CPU 温度需要
        /// 管理员权限」那句已经说清楚了，再挂一枚等于重复报警。
        /// 其它状态（读得到、架构不支持、装了也读不到）一律不打扰 —— 原因写在浮窗 tooltip 里。
        /// </summary>
        private void RefreshTempUi()
        {
            if (BtnTempWarn == null) return;

            if (_host == null || ChkCpuTemp.IsChecked != true)
            {
                BtnTempWarn.Visibility = Visibility.Collapsed;
                return;
            }

            if (_host.CpuTempState == "not_installed")
            {
                BtnTempWarn.Visibility = Visibility.Visible;
                BtnTempWarn.ToolTip = L10n.T("L.TempNeedDriver");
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
            _s.ShowCpuFreq = ChkCpuFreq.IsChecked == true;
            _s.ShowCorePeak = ChkCorePeak.IsChecked == true;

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
            _s.ShowSparkline = ChkSparkline.IsChecked == true;
            _s.ColumnLayout = _layoutColumn;

            var picked = CheckedColor();
            if (picked != null) _s.TextColor = picked;
            _s.LockPosition = ChkLock.IsChecked == true;
            _s.ClickThrough = ChkThrough.IsChecked == true;
            _s.ShowTrayIcon = ChkTray.IsChecked == true;
            _s.StartWithWindows = ChkStartup.IsChecked == true;
            // ItemOrder / NameXxx 不在这里读：它们由拖动与改名事件直接写进 _s，
            // 这里再读一遍反而会拿到界面初始化时的旧值。
        }

        private void Emit()
        {
            // 解析期与绑定期一律不回调，避免半构造状态下取值
            if (_loading || !IsLoaded) return;
            Collect();
            var h = SettingsChanged;
            if (h != null) h(this, _s.Clone());
        }

        private void OnAnyOptionChanged(object sender, RoutedEventArgs e) { Emit(); RefreshTempUi(); RefreshSparkButton(); }

        private void OnColorChanged(object sender, RoutedEventArgs e) { Emit(); RefreshFollowChip(); }

        /// <summary>点「随主题」小按钮：文字色记为 "theme"，八枚色块全部取消选中。</summary>
        private void OnColorFollowClick(object sender, RoutedEventArgs e)
        {
            if (_s == null) return;
            foreach (var rb in AllSwatches())
                if (rb != null) rb.IsChecked = false;
            _s.TextColor = PanelTheme.TextFollow;
            RefreshFollowChip();
            Emit();
        }

        /// <summary>
        /// 把配置里的文字色映射到对应色块；「随主题」时色块全不选、按钮点亮；
        /// 不在预设里就回落到白色。
        /// </summary>
        private void SelectColor(string hex)
        {
            if (PanelTheme.IsTextFollow(hex))
            {
                foreach (var rb in AllSwatches())
                    if (rb != null) rb.IsChecked = false;
                RefreshFollowChip();
                return;
            }
            string want = (hex ?? "").Trim().ToUpperInvariant();
            bool hit = false;
            foreach (var rb in AllSwatches())
            {
                string tag = ((string)rb.Tag ?? "").ToUpperInvariant();
                if (!hit && tag == want) { rb.IsChecked = true; hit = true; }
            }
            if (!hit) Sw0.IsChecked = true;
            RefreshFollowChip();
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
            return new[] { Sw0, Sw1, Sw2, Sw3, Sw4, Sw5, Sw6, Sw7 };
        }

        // ---- 文字色 / 色板诊断入口 ----
        /// <summary>选一档文字色（十六进制或 "theme"），触发 Collect/Emit 后读回存储值。</summary>
        public string SelectTextColorForAudit(string value)
        {
            // 「随主题」现在是按钮不是色块：Collect 只从选中的色块取值，
            // 这里要按点按钮的语义先把值写进去（真实点击走 OnColorFollowClick 同一句）。
            if (_s != null && PanelTheme.IsTextFollow(value)) _s.TextColor = PanelTheme.TextFollow;
            SelectColor(value);
            Emit();
            return _s == null ? "" : (_s.TextColor ?? "");
        }
        /// <summary>当前文字色：是 "theme" 还是十六进制。</summary>
        public string TextColorForAudit { get { return _s == null ? "" : (_s.TextColor ?? ""); } }

        private static string HexOf(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        /// <summary>
        /// 七档显式预设色块此刻的预览色（按 Sw1..Sw7 顺序，逗号分隔）：
        /// 纯色主题为 #RRGGBB；极光是渐变色点，记作 "gradient"。
        /// </summary>
        public string PresetSwatchesForAudit
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                var sw = new[] { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6, Sw7 };
                foreach (var rb in sw)
                {
                    if (sb.Length > 0) sb.Append(",");
                    if (rb == null) { sb.Append("none"); continue; }
                    var s = rb.Background as SolidColorBrush;
                    if (s != null) { sb.Append(HexOf(s.Color)); continue; }
                    var g = rb.Background as GradientBrush;
                    sb.Append(g != null && g.GradientStops.Count >= 2 ? "gradient" : "none");
                }
                return sb.ToString();
            }
        }

        /// <summary>白色色块（Sw0）此刻的预览色 —— 恒为 #FFFFFF，不随主题。</summary>
        public string WhiteSwatchForAudit
        {
            get
            {
                var b = Sw0 == null ? null : Sw0.Background as SolidColorBrush;
                return b == null ? "none" : HexOf(b.Color);
            }
        }

        /// <summary>「随主题」小按钮是不是 Button（不再是色块 RadioButton）。</summary>
        public bool FollowChipIsButtonForAudit
        {
            get { return BtnColorFollow != null && BtnColorFollow is System.Windows.Controls.Button; }
        }

        /// <summary>「随主题」小按钮是否处于选中态（Tag="on"）。</summary>
        public bool FollowChipActiveForAudit
        {
            get { return BtnColorFollow != null && string.Equals(BtnColorFollow.Tag as string, "on", StringComparison.Ordinal); }
        }

        /// <summary>
        /// 「随主题」按钮里那枚预览色点的颜色：纯色主题 = 主题文字色的 #RRGGBB；
        /// 极光 = 渐变色标各停靠点的 #RRGGBB（逗号分隔）。读不到返回空串。
        /// </summary>
        public string FollowChipColorsForAudit
        {
            get
            {
                if (BtnColorFollow == null) return "";
                var row = BtnColorFollow.Content as System.Windows.Controls.StackPanel;
                if (row == null || row.Children.Count == 0) return "";
                var dot = row.Children[0] as System.Windows.Shapes.Ellipse;
                if (dot == null) return "";
                var s = dot.Fill as SolidColorBrush;
                if (s != null) return HexOf(s.Color);
                var g = dot.Fill as GradientBrush;
                if (g == null) return "";
                var b = new System.Text.StringBuilder();
                foreach (var st in g.GradientStops)
                {
                    if (b.Length > 0) b.Append(",");
                    b.Append(HexOf(st.Color));
                }
                return b.ToString();
            }
        }

        /// <summary>兼容旧探针：按钮预览的第一个字符色（单色时即整词颜色）。</summary>
        public string ThemeSwatchHexForAudit
        {
            get
            {
                string all = FollowChipColorsForAudit;
                int comma = all.IndexOf(',');
                return comma < 0 ? all : all.Substring(0, comma);
            }
        }

        public int SwatchCountForAudit { get { return AllSwatches().Length; } }

        /// <summary>整排色块 + 按钮在窗口坐标下的右端，是否不越过列右界（放不下时 Viewbox 已等比缩小）。</summary>
        public bool ColorRowFitsForAudit
        {
            get
            {
                if (BtnColorFollow == null || ColorRowGrid == null) return true;
                try
                {
                    Point end = BtnColorFollow.TransformToAncestor(this)
                        .Transform(new Point(BtnColorFollow.ActualWidth, 0));
                    Point colRight = ColorRowGrid.TransformToAncestor(this)
                        .Transform(new Point(ColorRowGrid.ActualWidth, 0));
                    return end.X <= colRight.X + 0.5;
                }
                catch (Exception) { return false; }
            }
        }

        /// <summary>整排实际渲染宽度 / 自然宽度（≤1；小于 1 表示 Viewbox 已等比缩小）。</summary>
        public double ColorRowScaleForAudit
        {
            get
            {
                if (ColorRow == null) return 0;
                double natural = ColorRow.DesiredSize.Width;
                if (natural <= 0.01) return 1;
                var vb = ColorRow.Parent as System.Windows.Controls.Viewbox;
                if (vb == null) return 1;
                return vb.ActualWidth / natural;
            }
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
            // 极光预设的渐变色点取自当前明暗字典（浅 / 深两套色标），换明暗要重画一次色块。
            RefreshPresetSwatches();
            RefreshFollowChip();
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
            // 挂资源引用而不是赋一把取出来的刷子：这两个词表达「当前语言」，
            // 换语言要换 key，换主题要换颜色 —— 只有资源引用能同时满足。
            TxtLangZh.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, en ? "TextHint" : "AccentText");
            TxtLangEn.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, en ? "AccentText" : "TextHint");
            if (BtnLang != null) BtnLang.ToolTip = L10n.T("L.LangSwitchTip");
            // 托盘开关的 tooltip 由代码赋值（要按可见性在两句话之间换），
            // 不吃 DynamicResource —— 语言切了必须在这里重赋一次，否则一直挂着旧语言那句。
            ApplyTrayLock();
            RefreshProductTag();
            RefreshMetricLang();
            // 语言切了，主题小窗里的标题/名称/提示是代码写入的，得跟着重建（开着才做）
            RefreshThemePopupIfOpen();
            // 「随主题」小按钮的文字也是代码写入的（逐字上色），跟着换语言重建
            RefreshFollowChip();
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
            TxtLayoutRow.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, _layoutColumn ? "TextHint" : "AccentText");
            TxtLayoutCol.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, _layoutColumn ? "AccentText" : "TextHint");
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
            LockButtonWidth(BtnTheme, new[] { "L.ThemeBtn" });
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
        /// 位置三档（左/中/右）定宽：取中英文两份文案里最宽的，再把 Normal 与 SemiBold
        /// （选中态模板会切到 SemiBold）都量一遍，三枚统一设成同一个 Width。
        /// 以前写死 66 是按中文两字算的，英文 "Center" 加内边距要 70 多 DIP，
        /// 被按钮宽度直接裁掉；现在宽度跟着字体度量走，任何语言都不会缺字母，
        /// 同时三枚等宽、切语言不变宽，不会让整排控件跳动。
        /// </summary>
        private void LockPosWidths()
        {
            var btns = new[] { PosLeft, PosCenter, PosRight };
            var keys = new[] { "L.PosLeft", "L.PosCenter", "L.PosRight" };
            double widest = 0;
            foreach (var b in btns)
            {
                if (b == null) continue;
                double maxText = 0;
                foreach (var k in keys)
                {
                    maxText = Math.Max(maxText, TextWidestWeight(L10n.TIn(L10n.Zh, k), b, FontWeights.Normal));
                    maxText = Math.Max(maxText, TextWidestWeight(L10n.TIn(L10n.En, k), b, FontWeights.Normal));
                    maxText = Math.Max(maxText, TextWidestWeight(L10n.TIn(L10n.Zh, k), b, FontWeights.SemiBold));
                    maxText = Math.Max(maxText, TextWidestWeight(L10n.TIn(L10n.En, k), b, FontWeights.SemiBold));
                }
                var pad = b.Padding;
                double pl = double.IsNaN(pad.Left) ? 0 : pad.Left;
                double pr = double.IsNaN(pad.Right) ? 0 : pad.Right;
                // 左右各 1px 边框 + 3 DIP 排版余量（与 LockButtonWidth 同一口径）
                double need = Math.Ceiling(maxText) + pl + pr + 2 + 3;
                if (need > widest) widest = need;
            }
            if (widest <= 0) return;
            foreach (var b in btns) if (b != null) b.Width = widest;
        }

        /// <summary>
        /// 用与控件相同的字体/字号量一段文字的渲染宽度。
        /// pixelsPerDip 传 1.0：这里只用来**取两语言的最大值**，
        /// 两种语言在同一 DPI 下的相对关系不变，不影响「谁更宽」的判断。
        /// </summary>
        private static double TextWidest(string text, System.Windows.FrameworkElement fe)
        {
            return TextWidestWeight(text, fe, null);
        }

        private static double TextWidestWeight(string text, System.Windows.FrameworkElement fe, FontWeight? weightOverride)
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
            if (weightOverride.HasValue) weight = weightOverride.Value;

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
            // 传 key 而不是刷子：小显示器是逐层拼出来的（框、数字、支架、底座），
            // 每一层都要自己挂资源引用才能在换主题时一起变色。取一把刷子再分发下去，
            // 四层会同时冻在旧主题色上（v1.2.3 修）。
            string fgKey = current ? "AccentText" : "TextHint";

            var btn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("ScreenSegButton"),
                Tag = index,
                Content = MonitorGlyph(index + 1, fgKey, current),
                ToolTip = L10n.F("L.ScreenSwitchTip", index + 1),
            };
            if (current) btn.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentSoft");
            btn.Click += OnScreenPicked;
            return btn;
        }

        /// <summary>
        /// 小显示器图标：屏幕框里写着屏号，底下两根线当支架。
        /// 不用字体里的符号（🖥 / ▣）：那些字符在精简系统上会缺字形，
        /// 缺字形时 WPF 会回落到别的字体，尺寸和基线全变。
        /// </summary>
        private static FrameworkElement MonitorGlyph(int number, string fgKey, bool current)
        {
            var g = new System.Windows.Controls.Grid { Width = 16, Height = 14 };
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(10.5) });
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1.8) });
            g.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1.2) });

            var screen = new System.Windows.Controls.Border
            {
                BorderThickness = new Thickness(current ? 1.4 : 1.0),
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Top,
            };
            screen.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, fgKey);

            var num = new System.Windows.Controls.TextBlock
            {
                Text = number.ToString(),
                FontSize = 7.5,
                FontWeight = current ? FontWeights.Bold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            num.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
            screen.Child = num;
            System.Windows.Controls.Grid.SetRow(screen, 0);

            var stand = new System.Windows.Controls.Border
            {
                Width = 1.4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            stand.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, fgKey);
            System.Windows.Controls.Grid.SetRow(stand, 1);

            var foot = new System.Windows.Controls.Border
            {
                Width = 7,
                Height = 1.2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            foot.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, fgKey);
            System.Windows.Controls.Grid.SetRow(foot, 2);

            g.Children.Add(screen);
            g.Children.Add(stand);
            g.Children.Add(foot);
            return g;
        }

        /// <summary>
        /// 小波动线图标（16×12）：和浮窗文字下面那条线同一套语言 —— 折线 + 圆头接头。
        /// 用 Path 而不是字符（📈 之类）画：精简系统会缺字形，WPF 回落字体后尺寸全变。
        /// 描边颜色走资源引用，深浅主题切换时自动跟着变色。
        /// </summary>
        private static System.Windows.Shapes.Path SparkGlyph(string fgKey, bool on)
        {
            var pts = new[]
            {
                new System.Windows.Point(1.0, 8.5),
                new System.Windows.Point(3.6, 8.5),
                new System.Windows.Point(5.4, 3.6),
                new System.Windows.Point(7.4, 10.2),
                new System.Windows.Point(9.4, 5.2),
                new System.Windows.Point(11.4, 7.4),
                new System.Windows.Point(13.2, 2.6),
                new System.Windows.Point(15.0, 5.6)
            };
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                for (int i = 1; i < pts.Length; i++) ctx.LineTo(pts[i], true, true);
            }
            geo.Freeze();

            var p = new System.Windows.Shapes.Path
            {
                Data = geo,
                StrokeThickness = on ? 1.7 : 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 16,
                Height = 13,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            p.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, fgKey);
            return p;
        }

        /// <summary>
        /// 把小波动线按钮的亮/灭跟当前「波动线」开关对齐（开关在「外观」里，也可点它）。
        /// 两种状态一眼分得开：未打开 = 灰底灰线（SegBg + TextSecondary），
        /// 打开 = 蓝底蓝线（AccentSoft + AccentText）；两者都是主题资源引用，深浅主题自动跟随。
        /// </summary>
        private void RefreshSparkButton()
        {
            if (_btnSpark == null || _sparkGlyph == null) return;

            bool on = ChkSparkline.IsChecked == true;
            _sparkGlyph.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, on ? "AccentText" : "TextSecondary");
            _sparkGlyph.StrokeThickness = on ? 1.8 : 1.5;
            _btnSpark.Tag = on ? "on" : "off";
            _btnSpark.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, on ? "AccentSoft" : "SegBg");
        }

        /// <summary>点 FPS 行的小波动线按钮：翻转「波动线」开关（走同一套保存/应用链路）。</summary>
        private void OnSparkToggleClick(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            ChkSparkline.IsChecked = ChkSparkline.IsChecked != true;
            RefreshSparkButton();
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

        /// <summary>
        /// 诊断用：热键这一整行（输入框 + 右侧「常显 / 自动」）。
        /// v1.2.0 加了模式段之后，输入框不再与上面那排按钮右端重合 ——
        /// 对齐的判据要落到这一行整体上，不然改对了布局反而报错。
        /// </summary>
        public System.Windows.FrameworkElement HotkeyRowElement { get { return HotkeyRow; } }

        /// <summary>按主题取色：错误红与聚焦蓝都由主题决定，深色下用更亮的红才看得清。</summary>
        private void ShowHotkey(string spec, bool error, string errorText)
        {
            if (error)
            {
                TxtHotkey.Text = errorText;
                TxtHotkey.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Danger");
                HotkeyBox.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Danger");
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
            HotkeyBox.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Accent");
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

        /// <summary>诊断注入点：默认弹确认框，探针可改成固定回答，避免模态框卡住自检。</summary>
        internal Func<MessageBoxResult> ResetConfirmPrompt;

        private void OnResetDefaults(object sender, RoutedEventArgs e)
        {
            // 恢复默认会清掉所有自定义设置，加一次二次确认；默认按钮是「取消」，
            // 误按回车不会直接把配置抹掉。弹窗用应用自己的主题化确认窗，不用系统 MessageBox。
            bool answer = ResetConfirmPrompt != null
                ? ResetConfirmPrompt() == MessageBoxResult.Yes
                : ConfirmWindow.AskReset(this, _s == null ? PanelTheme.Sky : _s.PanelTheme);
            if (!answer) return;

            var d = new AppSettings { FirstRunDone = true };
            Bind(d);
            var h = SettingsChanged;
            if (h != null) h(this, d.Clone());
        }

        /// <summary>诊断用：二次确认的「否 / 是」两条路径，不弹真窗口。</summary>
        public bool ResetConfirmProbe()
        {
            var old = ResetConfirmPrompt;
            var before = _s.Clone();
            try
            {
                var custom = new AppSettings { FirstRunDone = true, PanelTheme = "Dusk" };
                Bind(custom);
                ResetConfirmPrompt = () => MessageBoxResult.No;
                OnResetDefaults(null, null);
                bool cancelKept = _s.PanelTheme == "Dusk";
                ResetConfirmPrompt = () => MessageBoxResult.Yes;
                OnResetDefaults(null, null);
                bool confirmReset = _s.PanelTheme == "Sky";
                string tip = L10n.T("L.ResetDefaultsConfirm");
                bool tipOk = !string.IsNullOrEmpty(tip) && tip.IndexOf("L.ResetDefaultsConfirm", StringComparison.Ordinal) < 0;
                return cancelKept && confirmReset && tipOk;
            }
            finally
            {
                ResetConfirmPrompt = old;
                Bind(before);
            }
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
            // 收起面板 = 真正关闭窗口，让它占的整棵可视化树与 WPF 渲染资源进入可回收状态；
            // App 在 Closed 里丢掉引用并做 GC + 工作集修剪。以前只 Hide，对象永远不会被回收。
            Close();
        }

        public void CloseForShutdown()
        {
            Close();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // 先停掉 1 秒状态刷新定时器：它的 Tick 闭包拽着整张面板，留着会让关闭后的对象
            // 多活一轮甚至一直活着。
            if (_statusTimer != null) _statusTimer.Stop();
            base.OnClosing(e);
        }
    }
}
