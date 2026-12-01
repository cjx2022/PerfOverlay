using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PerfOverlay.Controls;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 裸文字叠加层：一行白字直接压在画面上（FPS 60  LOW 48  CPU 23% …），
    /// 白字带黑色描边，保证在亮背景上也能看清。可在设置里切成淡卡片底。
    /// </summary>
    public partial class OverlayWindow : Window
    {
        private AppSettings _settings = new AppSettings();
        private readonly Dictionary<string, GroupUi> _groups = new Dictionary<string, GroupUi>();

        private bool _dragging;
        private Point _lastScreenPoint;

        /// <summary>
        /// 竖排模式由 <c>_settings.ColumnLayout</c> 决定，是**用户在面板上点的**，
        /// 不再按可用宽度自动折列 —— 自动折列会在窗口一窄时自己变形态，
        /// 用户既不知道为什么变，也钉不住自己喜欢的样式。
        /// </summary>
        private bool ColumnMode { get { return _settings.ColumnLayout; } }

        // ---- 阈值（内置，不做配置 UI）----
        // 温度 80°C 是常见降频起点；占用 90% 是接近爆显存/换页的位置。
        // FPS 故意不设：锁 30/40 帧的游戏会让红字常亮，反而失去警示意义。
        private const double ThresholdTempC = 80.0;
        private const double ThresholdPercent = 90.0;

        /// <summary>超阈值时的字色。选偏亮的红，在深色桌面与浅色桌面上都能读。</summary>
        private static readonly Color HotColor = Color.FromRgb(0xFF, 0x6B, 0x6B);

        /// <summary>冻结的共享笔刷：每项每秒都要比对一次，没必要每次 new 一支。</summary>
        private static readonly Brush HotBrush = MakeFrozen(HotColor);

        /// <summary>诊断用：超阈值字色的 ARGB 字符串。断言与界面同源，免得两边各写一个值。</summary>
        public static string HotColorArgb { get { return HotColor.ToString(); } }

        private static Brush MakeFrozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        // 贴角边距：复位后要紧贴右上角。这里基于「工作区」计算，所以顶部停靠的
        // 任务栏/Dock 已经被工作区让开，不需要再额外加几十像素的固定偏移
        // （以前 EdgeTop=52 是给顶部任务栏留的，在这台机器上等于白留一条 52 DIP 的缝）。
        // EdgeTop 再收到 2：8 的时候肉眼还看得出"没贴上去"（1.25 DPI 下 8 DIP = 10 像素），
        // 2 DIP 在物理屏上只有 2~3 像素，等于贴边但仍留出描边不被屏幕边缘压住的余地。
        public const double EdgeRight = 8;
        public const double EdgeTop = 2;

        /// <summary>
        /// 诊断用：把右键菜单在指定屏幕坐标展开，用于核对菜单皮肤的真实渲染。
        /// 正常运行时不会调用。
        /// </summary>
        public void OpenMenuAt(double x, double y)
        {
            CtxMenu.PlacementTarget = this;
            CtxMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Absolute;
            CtxMenu.HorizontalOffset = x;
            CtxMenu.VerticalOffset = y;
            CtxMenu.IsOpen = true;
        }

        /// <summary>
        /// 诊断用：竖排形态下「标签左缘」与「数值左缘」各自的极值。
        /// 返回 [标签min, 标签max, 数值min, 数值max]（DIP）。
        ///
        /// 竖排唯一的排版诉求就是这两列各自成一条直线。差 0.4 DIP 在截图里根本看不出来，
        /// 但肉眼能看到的「锯齿」正是这些小差累积出来的，所以必须量、不能看。
        /// </summary>
        public double[] ColumnLineSpread()
        {
            double lmin = double.MaxValue, lmax = double.MinValue;
            double vmin = double.MaxValue, vmax = double.MinValue;

            foreach (var kv in _groups)
            {
                var g = kv.Value;
                if (g.Value == null) continue;

                double vx = g.Value.TranslatePoint(new Point(0, 0), this).X;
                if (vx < vmin) vmin = vx;
                if (vx > vmax) vmax = vx;

                if (g.Label == null) continue;   // 时间块没有标签，只参与数值列
                double lx = g.Label.TranslatePoint(new Point(0, 0), this).X;
                if (lx < lmin) lmin = lx;
                if (lx > lmax) lmax = lx;
            }

            if (lmin == double.MaxValue) { lmin = 0; lmax = 0; }
            if (vmin == double.MaxValue) { vmin = 0; vmax = 0; }
            return new[] { lmin, lmax, vmin, vmax };
        }

        /// <summary>诊断用：当前是不是竖排。</summary>
        public bool IsColumnLayout { get { return ColumnMode; } }

        /// <summary>
        /// 诊断用：某项数值的字色（ARGB）。阈值变色只能靠取色定案 ——
        /// #FF6B6B 与纯白在深色壁纸的截图里都可能被看成「偏亮」，肉眼分辨不了。
        /// </summary>
        public string ValueFillOf(string key)
        {
            GroupUi g;
            if (!_groups.TryGetValue(key, out g) || g.Value == null) return "";
            var b = g.Value.Fill as SolidColorBrush;
            return b == null ? "" : b.Color.ToString();
        }

        /// <summary>
        /// 诊断用：右键菜单三项的文案。
        /// ContextMenu 是**独立弹出层**，资源查找链和主窗口不一样 ——
        /// 主面板的文案全对，不代表它也能解析到语言字典，必须单独量。
        /// </summary>
        public string[] MenuTexts()
        {
            var list = new System.Collections.Generic.List<string>();
            foreach (object it in CtxMenu.Items)
            {
                var mi = it as System.Windows.Controls.MenuItem;
                if (mi != null) list.Add(mi.Header as string ?? "(非字符串)");
            }
            return list.ToArray();
        }

        /// <summary>
        /// 诊断用：右键菜单本体（主题体检要遍历它的文字颜色与底色）。
        /// 正常运行时不会碰。
        /// </summary>
        internal System.Windows.Controls.ContextMenu CtxMenuForProbe { get { return CtxMenu; } }

        public event EventHandler SettingsRequested;
        public event EventHandler HideRequested;
        public event EventHandler ExitRequested;
        public event EventHandler<AppSettings> PositionChanged;

        public OverlayWindow()
        {
            InitializeComponent();

            MouseLeftButtonDown += OnCardMouseDown;
            MouseMove += OnCardMouseMove;
            MouseLeftButtonUp += OnCardMouseUp;
            MouseRightButtonUp += OnCardRightClick;

            // 宽度在 BuildGroups 里按实测文字算定，这里只需定位
            Loaded += (s, e) => { UpdateLayout(); Reposition(); };
            SizeChanged += (s, e) => Reposition();

            // 跨到 DPI 不同的屏时 WPF 会换缩放，而工作区/屏幕矩形的换算依赖当前 DPI。
            // 不重算就会按旧 DPI 的比例落位，在 144 DPI 那块屏上会偏出十几像素。
            DpiChanged += (s, e) => { UpdateLayout(); Reposition(); };

            // 窗口关掉就停掉层级守护：定时器跨窗口存活，句柄失效后再 SetWindowPos
            // 只是白费调用，还会让探针的 ReassertCount 继续涨、误导断言。
            Closed += (s, e) => TopmostGuard.Detach();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWindowStyle();
        }

        /// <summary>
        /// 浮窗是**工具窗口**（WS_EX_TOOLWINDOW）：不进任务栏、不进 Alt+Tab。
        ///
        /// 1.0.1 我误以为「无法显示在任务栏」是指任务栏里缺按钮，于是把这个样式去掉了 ——
        /// 结果任务栏凭空多出一个 PerfOverlay 图标，点它还会把浮窗拉出来，纯属噪音。
        /// 用户要的是「浮窗能拖到任务栏那块区域上面」，不是「浮窗变成任务栏里的一个程序」。
        /// 这里改回工具窗口，位置问题由 ClampToScreen 单独负责，两者互不相干。
        /// </summary>
        private void ApplyWindowStyle()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int ex = NativeMethods.GetWindowLong(hwnd, GWL_EXSTYLE);
            ex |= WS_EX_TOOLWINDOW;
            ex &= ~WS_EX_NOACTIVATE;

            // 点击穿透只加 WS_EX_TRANSPARENT：TRANSPARENT 本身已经保证鼠标点不到浮窗，
            // NOACTIVATE 是多余的，而它会让窗口彻底不可激活（连带工具窗口语义更死）。
            if (_settings.ClickThrough) ex |= WS_EX_TRANSPARENT;
            else ex &= ~WS_EX_TRANSPARENT;
            NativeMethods.SetWindowLong(hwnd, GWL_EXSTYLE, ex);

            // 改扩展样式后要让 shell 重新读一遍窗口属性，否则任务栏按钮可能残留不消失
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                | NativeMethods.SWP_FRAMECHANGED);

            // 全屏应用会把全屏窗口顶到最上层，WPF 的 Topmost 只在下一次 SetWindowPos
            // 之前有效。挂上守护定时器，检测到前台是全屏窗口就把自己重新钉回去。
            TopmostGuard.Attach(hwnd);
        }

        // ==================================================================
        // 配置
        // ==================================================================

        public void ApplySettings(AppSettings s, bool rebuildRows)
        {
            // 档位必须在换配置之前读：OffsetX 按「当前宽度 + 当前偏移」编码，
            // 读的是浮窗此刻的真实位置。放在 _settings = s 之后读，
            // 一旦 s 里的偏移是旧值（面板克隆滞后），档位就会判错。
            // -2 = 启动首次应用（窗口还没加载），不做复位，照常还原保存的位置。
            int mode = -2;
            if (rebuildRows && IsLoaded) mode = CurrentAlignMode();

            _settings = s;
            Opacity = Math.Max(0.3, Math.Min(1.0, s.Opacity));

            if (rebuildRows)
            {
                // 重建会换宽度。SizeToContent 让窗口以左上角为锚往右长，
                // 所以贴右边的浮窗会被顶出屏幕 —— 必须重算 Left。
                double oldW = ActualWidth > 0 ? ActualWidth : Width;
                double oldLeft = double.IsNaN(Left) ? 0 : Left;

                BuildGroups();
                UpdateLayout();

                if (mode > -2)
                {
                    if (mode >= 0)
                    {
                        // 落在左上/中上/右上三档之一：重新贴一次该档，宽度变了也还是贴在那
                        AlignHorizontal(mode);
                    }
                    else
                    {
                        // 自定义位置（拖过的）：**保留**它，只把右边缘钉住。
                        // 1.0.x 的做法是一律回右上档，等于「点一下显示项开关就把你拖的位置弄丢」；
                        // 横/竖排切换更明显 —— 用户按的是形态，位置不该跟着变。
                        double newW = ActualWidth > 0 ? ActualWidth : oldW;
                        Left = oldLeft + (oldW - newW);
                        SyncOffsetFromPosition();
                    }
                }
            }

            ApplyWindowStyle();
            Reposition();

            // 夹紧后的真实位置要写回偏移，否则旧的越界坐标会一直留在 settings.json 里，
            // 每次启动都得再夹一次。只在窗口已加载时同步：构造期 Left/Top 还是 NaN。
            if (IsLoaded) SyncOffsetFromPosition();
        }

        /// <summary>把当前 Left/Top 反算成 OffsetX/OffsetY，与拖动结束时的算法保持同一口径。</summary>
        private void SyncOffsetFromPosition()
        {
            if (double.IsNaN(Left) || double.IsNaN(Top)) return;

            double w = ActualWidth > 0 ? ActualWidth : Width;
            if (double.IsNaN(w) || w <= 0) w = 200;

            double wl, wt, wr, wb;
            GetWorkAreaDip(out wl, out wt, out wr, out wb);

            _settings.OffsetX = Left - (wr - w - EdgeRight);
            _settings.OffsetY = Top - (wt + EdgeTop);
        }

        private void BuildGroups()
        {
            RowsHost.Children.Clear();
            _groups.Clear();

            bool column = ColumnMode;
            // 形态跟着设置走：横排 = 一整行，竖排 = 每项占一行。
            RowsHost.Orientation = column ? Orientation.Vertical : Orientation.Horizontal;

            double fs = _settings.FontSizeMain;
            // 标签与数值的间隙：0.34 偏松（"FPS   60" 中间能塞进两个字），先收到 0.22；
            // 换字体后字宽整体变大，0.22 仍显松，v1.1.0 再减半到 0.11。
            double labelGap = Math.Round(fs * 0.11);
            // 组间距：早先设 0，靠数值控件的定宽余量当间隙，5 项时看着够用；
            // 加到 8 项后时间（"21:45" 几乎填满自己的格子）与 FPS 会贴在一起读成一串。
            // 改成显式 0.28 字高（M 号 = 5 DIP）：给出稳定的呼吸感，又不至于把整行拉长。
            // 换字体后同样偏松，v1.1.0 减半到 0.14（M 号 = 3 DIP）。
            double groupGap = Math.Round(fs * 0.14);
            // 竖排的行距：groupGap 是横向呼吸，3 DIP 在纵向只够贴边。
            // 行高约 1.2 字高，行间给到 0.42 字高才分得开，又不至于散成一堆孤立数字。
            double rowGap = Math.Round(fs * 0.42);

            // 颜色与描边：描边关掉时 strokeW=0，宽度和绘制都不再预留外扩空间
            Color textColor = ParseColor(_settings.TextColor);
            Brush valueBrush = new SolidColorBrush(textColor);
            Brush labelBrush = new SolidColorBrush(Color.FromArgb(0xE6, textColor.R, textColor.G, textColor.B));
            Brush outlineBrush = _settings.ShowOutline ? ContrastOutline(textColor) : null;
            double strokeW = _settings.ShowOutline ? StrokeWidth(fs) : 0;

            // 值宽取「最宽可能值」的实测宽度：100% / 240 之类都不会顶破
            double valueW = Math.Ceiling(Math.Max(
                Math.Max(TextWidth("100%", fs, FontWeights.SemiBold), TextWidth("240", fs, FontWeights.SemiBold)),
                fs * 2.4)) + strokeW;

            // 每一项自带「数值宽度模板」：按该项上限定宽，既防抖动，又不会让
            // "144" 在按 100% 定的格子里右端空出一大截、把组间空隙撑得忽大忽小。
            // 时间不在这张表里：它固定排在最右、不带标签，见下面的 AddClockGroup。

            var items = new List<string[]>();
            if (_settings.ShowFps) items.Add(new[] { "fps", "FPS", "888" });
            // 标签文案：low(1%) 比裸 LOW 更说清口径
            if (_settings.ShowLowFps) items.Add(new[] { "low", "low(1%)", "888" });
            // FT = 帧时（毫秒）。0.9.8 起取代 LAT（出屏延迟）：帧时与 FPS 同源，
            // 全屏独占下也有值。格子按 "88.8" 定宽，避免 6.9 → 16.7 时左右跳。
            if (_settings.ShowFrameTime) items.Add(new[] { "ft", "FT", "88.8" });
            if (_settings.ShowCpu) items.Add(new[] { "cpu", "CPU", "100%" });
            if (_settings.ShowMemory) items.Add(new[] { "mem", "MEM", "100%" });
            if (_settings.ShowVram) items.Add(new[] { "vram", "VRAM", "100%" });
            if (_settings.ShowGpu) items.Add(new[] { "gpu", "GPU", "100%" });
            // CT = CPU 温度，GT = GPU 温度：两个字足够表意，又不占宽度
            if (_settings.ShowCpuTemp) items.Add(new[] { "ct", "CT", "100°" });
            if (_settings.ShowGpuTemp) items.Add(new[] { "gt", "GT", "100°" });

            bool clockShown = _settings.ShowClock;

            // 先算出每项自己的标签宽 / 数值宽
            double[] labelWs = new double[items.Count];
            double[] cellWs = new double[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                labelWs[i] = Math.Ceiling(TextWidth(items[i][1], fs, FontWeights.Normal)) + strokeW;
                cellWs[i] = Math.Ceiling(TextWidth(items[i][2], fs, FontWeights.SemiBold)) + strokeW;
                if (cellWs[i] < valueW * 0.7) cellWs[i] = valueW * 0.7;   // 太窄的格子读起来像漏字
            }

            // 竖排时把格子统一到最宽的那一档：各用各的宽度竖着堆，标签（"FPS" 与 "low(1%)"
            // 差一大截）左边缘不齐，数值的右边缘也跟着歪，整块看着像锯齿。
            // 横排看不出来，竖排一眼就乱。统一后数值列能连成一条直线。
            if (column && items.Count > 0)
            {
                double lw = 0, cw = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    if (labelWs[i] > lw) lw = labelWs[i];
                    if (cellWs[i] > cw) cw = cellWs[i];
                }
                for (int i = 0; i < items.Count; i++) { labelWs[i] = lw; cellWs[i] = cw; }
            }

            for (int i = 0; i < items.Count; i++)
            {
                // 后面还跟着时间块时，最后一项也要留间距，否则时间块会贴到数值上
                bool isLast = i == items.Count - 1 && !clockShown;
                AddGroup(items[i][0], items[i][1], fs, labelWs[i], cellWs[i],
                         labelGap, isLast ? 0 : (column ? rowGap : groupGap), strokeW,
                         labelBrush, valueBrush, outlineBrush, column);
            }

            if (clockShown)
            {
                double clockW = Math.Ceiling(TextWidth("88:88", fs, FontWeights.SemiBold)) + strokeW;
                if (column && cellWs.Length > 0 && cellWs[0] > clockW) clockW = cellWs[0];

                // 时间没有标签，但竖排下要让数值列对齐，前面得垫出标签列那份宽度
                double labelCol = column && items.Count > 0 ? labelWs[0] + labelGap : 0;

                AddClockGroup(fs, clockW, groupGap, strokeW, valueBrush, outlineBrush, labelBrush,
                              column, rowGap, labelCol);
            }
        }

        /// <summary>
        /// 时间块：固定最右、不带标签，靠前面一条小竖条和性能指标隔开。
        /// 竖条用直角 Border 而不是画一个 "|" 字符 —— 字符会被描边一起加粗，
        /// 宽窄还受字体影响；1.5 DIP 的矩形在三档字号下都是同一根细线。
        /// </summary>
        private void AddClockGroup(double fs, double cellW, double gapBefore, double strokeW,
                                   Brush valueBrush, Brush outlineBrush, Brush barBrush,
                                   bool column, double rowGap, double labelCol)
        {
            // 竖排：竖条在纵向堆叠里没有分隔意义，换成一条横线；
            // 时间值前面垫一段「标签列等宽」的空位，让它跟上面的数值列对齐成一条线。
            if (column)
            {
                var stack = new StackPanel { Orientation = Orientation.Vertical };

                stack.Children.Add(new Border
                {
                    Height = 1,
                    Background = barBrush,
                    Opacity = 0.5,
                    Margin = new Thickness(0, Math.Round(rowGap * 0.7), 0, Math.Round(rowGap * 0.8))
                });

                var line = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                line.Children.Add(new Border { Width = Math.Round(labelCol) });

                var tv = new OutlineText
                {
                    Text = "N/A",
                    FontSize = fs,
                    FontWeight = FontWeights.SemiBold,
                    Fill = valueBrush,
                    Outline = outlineBrush,
                    OutlineWidth = strokeW,
                    TextAlignment = TextAlignment.Left,
                    Width = cellW,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 2),
                    IsHitTestVisible = false
                };
                line.Children.Add(tv);
                stack.Children.Add(line);

                RowsHost.Children.Add(stack);
                _groups["time"] = new GroupUi { Root = stack, Label = null, Value = tv, BaseFill = valueBrush };
                return;
            }

            var root = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 竖条要有框线但要细：条芯 1 DIP，边框取文字描边的一半
            // （描边是跨字形两侧各半画的，条上整份描边会显得比文字粗一圈）；
            // 描边关掉就回到裸条。
            double barStroke = strokeW > 0 ? Math.Max(1.0, strokeW * 0.5) : 0;
            var bar = new Border
            {
                Width = 1.0 + barStroke * 2,
                Height = Math.Round(fs * 0.82),
                Background = barBrush,
                BorderBrush = outlineBrush,
                BorderThickness = barStroke > 0 ? new Thickness(barStroke) : new Thickness(0),
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(gapBefore, 0, Math.Round(fs * 0.42), 0)
            };

            var val = new OutlineText
            {
                Text = "N/A",
                FontSize = fs,
                FontWeight = FontWeights.SemiBold,
                Fill = valueBrush,
                Outline = outlineBrush,
                OutlineWidth = strokeW,
                TextAlignment = TextAlignment.Left,
                Width = cellW,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                IsHitTestVisible = false
            };

            root.Children.Add(bar);
            root.Children.Add(val);
            RowsHost.Children.Add(root);

            _groups["time"] = new GroupUi { Root = root, Label = null, Value = val, BaseFill = valueBrush };
        }

        private static double StrokeWidth(double fs)
        {
            return Math.Max(2.0, fs * 0.11);
        }

        /// <summary>解析 "#RRGGBB"；失败回落纯白，不让一个坏配置把文字变透明。</summary>
        private static Color ParseColor(string hex)
        {
            try
            {
                if (!string.IsNullOrEmpty(hex))
                {
                    string h = hex.TrimStart('#');
                    if (h.Length == 6)
                    {
                        return Color.FromRgb(
                            Convert.ToByte(h.Substring(0, 2), 16),
                            Convert.ToByte(h.Substring(2, 2), 16),
                            Convert.ToByte(h.Substring(4, 2), 16));
                    }
                }
            }
            catch (Exception) { }
            return Colors.White;
        }

        /// <summary>
        /// 描边色按文字颜色自动取反：亮字配黑边，暗字配白边。
        /// 这样只需暴露「描边开/关」，不必再让用户选描边颜色。
        /// </summary>
        private static Brush ContrastOutline(Color c)
        {
            double lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            return lum > 0.5 ? Brushes.Black : Brushes.White;
        }

        /// <summary>用 FormattedText 精确量文字宽度（DIP），与布局系统无关。</summary>
        private static double TextWidth(string text, double fontSize, FontWeight weight)
        {
            try
            {
                var tf = PerfOverlay.Services.UiFonts.Typeface(weight);
                var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
                                           FlowDirection.LeftToRight, tf, fontSize, Brushes.Black, 1.0);
                return ft.WidthIncludingTrailingWhitespace;
            }
            catch (Exception)
            {
                return text.Length * fontSize * 0.62;
            }
        }

        private void AddGroup(string key, string label, double fs,
                              double labelW, double valueW, double labelGap, double groupGap,
                              double strokeW, Brush labelBrush, Brush valueBrush, Brush outlineBrush,
                              bool column)
        {
            var root = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                // 间距方向必须跟着排列方向走：横排的间隙在右边，竖排的要换到底边。
                // 只写一边，另一形态就变成「全都挤在一起」。
                Margin = column ? new Thickness(0, 0, 0, groupGap)
                                : new Thickness(0, 0, groupGap, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var lbl = new OutlineText
            {
                Text = label,
                FontSize = fs,
                Fill = labelBrush,
                Outline = outlineBrush,
                OutlineWidth = strokeW,
                TextAlignment = TextAlignment.Left,
                Width = labelW,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, labelGap, 2),
                IsHitTestVisible = false
            };

            var val = new OutlineText
            {
                Text = "N/A",
                FontSize = fs,
                FontWeight = FontWeights.SemiBold,
                Fill = valueBrush,
                Outline = outlineBrush,
                OutlineWidth = strokeW,
                // 数值改成左对齐：右对齐时数值被推到 valueW 的右端，
                // 「60」这种两位数前面会空出一大截，看着像 FPS 和 60 之间有大缝。
                // valueW 仍然固定，所以组与组的列位置照样不抖，只是数值紧贴自己的标签。
                TextAlignment = TextAlignment.Left,
                Width = valueW,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                IsHitTestVisible = false
            };

            root.Children.Add(lbl);
            root.Children.Add(val);
            RowsHost.Children.Add(root);

            _groups[key] = new GroupUi { Root = root, Label = lbl, Value = val, BaseFill = valueBrush };
        }

        // ==================================================================
        // 刷新
        // ==================================================================

        public void UpdateMetrics(MetricsSnapshot s)
        {
            if (!_settings.AnyMetricVisible()) return;

            if (_settings.ShowCpu)
                Set("cpu", s.CpuOk ? FormatPercent(s.CpuPercent) : null,
                    s.CpuOk ? null : L10n.T("L.TipCpuFail"));

            if (_settings.ShowMemory)
            {
                bool ok = s.MemoryTotal > 0;
                string tip = ok
                    ? L10n.F("L.TipUsedTotal", s.MemoryUsed / 1073741824.0, s.MemoryTotal / 1073741824.0)
                    : L10n.T("L.TipMemFail");
                Set("mem", ok ? FormatPercent(s.MemoryPercent) : null, tip);
            }

            if (_settings.ShowFps)
            {
                if (s.FpsOk)
                    Set("fps", ((int)Math.Round(s.Fps)).ToString(),
                        s.TargetProcess.Length > 0 ? L10n.F("L.TipForeground", s.TargetProcess) : null);
                else
                    Set("fps", null, s.FpsMessage);
            }

            if (_settings.ShowLowFps)
                Set("low", s.FpsOk ? ((int)Math.Round(s.LowFps)).ToString() : null,
                    s.FpsOk ? L10n.T("L.TipLowFps") : s.FpsMessage);

            if (_settings.ShowFrameTime)
            {
                // 值不带单位（跟 FPS 一样裸数字），毫秒数写进悬停提示。
                // 拿不到就显示 -- 而不是 0：0 会被读成「零延迟」。
                Set("ft", s.FrameTimeOk ? FormatFrameTime(s.FrameTimeMs) : null,
                    s.FrameTimeDetail, "--");
            }

            if (_settings.ShowVram)
            {
                if (s.VramOk)
                    Set("vram", FormatPercent(s.VramPercent),
                        L10n.F("L.TipUsedTotal",
                            s.VramUsed / 1073741824.0, s.VramBudget / 1073741824.0));
                else
                    Set("vram", null, L10n.T("L.TipVramNA"));
            }

            if (_settings.ShowClock)
                Set("time", string.IsNullOrEmpty(s.ClockText) ? null : s.ClockText, null);

            if (_settings.ShowGpu)
                Set("gpu", s.GpuOk ? FormatPercent(s.GpuPercent) : null,
                    s.GpuOk ? s.GpuDetail
                            : (string.IsNullOrEmpty(s.GpuDetail) ? L10n.T("L.TipGpuNA") : s.GpuDetail));

            if (_settings.ShowCpuTemp)
            {
                // CT = CPU 温度；读不到就把原因挂在 tooltip 上，别只留一个哑的 N/A
                Set("ct", s.TempCpuOk ? FormatTemp(s.TempCpuC) : null,
                    s.TempCpuOk ? s.TempCpuDetail
                                : (string.IsNullOrEmpty(s.TempCpuDetail) ? L10n.T("L.TipCpuTempNA") : s.TempCpuDetail),
                    "--");
            }

            if (_settings.ShowGpuTemp)
            {
                Set("gt", s.TempGpuOk ? FormatTemp(s.TempGpuC) : null,
                    s.TempGpuOk ? s.TempGpuDetail
                                : (string.IsNullOrEmpty(s.TempGpuDetail) ? L10n.T("L.TipGpuTempNA") : s.TempGpuDetail),
                    "--");
            }
        }

        private static string FormatTemp(double celsius)
        {
            return ((int)Math.Round(celsius)).ToString() + "°";
        }

        /// <summary>
        /// 帧时：100 ms 以下保留一位小数。6.9 与 7.4 在 144Hz 上是「差一帧 vs 差半帧」，
        /// 取整会把它们显示成同一个数；100 ms 以上一位小数没有意义。
        /// </summary>
        private static string FormatFrameTime(double ms)
        {
            return ms < 100 ? ms.ToString("0.0") : ((int)Math.Round(ms)).ToString();
        }

        private static string FormatPercent(double v)
        {
            return ((int)Math.Round(v)).ToString() + "%";
        }

        /// <summary>
        /// 是否越过内置阈值。只认带数字的显示值：
        /// 温度 ≥80℃、显存/内存 ≥90%。
        ///
        /// FPS 与帧时**故意不设阈值** —— 锁 30/40 帧的游戏会让红字常亮，
        /// 常亮等于没有警示作用，还让人以为程序坏了。
        /// </summary>
        private static bool IsHot(string key, string text)
        {
            double v;
            if (!TryParseLeadingNumber(text, out v)) return false;

            switch (key)
            {
                case "ct":
                case "gt":
                    return v >= ThresholdTempC;
                case "mem":
                case "vram":
                    return v >= ThresholdPercent;
                default:
                    return false;
            }
        }

        /// <summary>从 "82°" / "93%" 这类显示值里取出开头那段数字；取不到返回 false。</summary>
        private static bool TryParseLeadingNumber(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text)) return false;

            int end = 0;
            while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
            if (end == 0) return false;

            return double.TryParse(text.Substring(0, end),
                                   System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture,
                                   out value);
        }

        private void Set(string key, string text, string tooltip)
        {
            Set(key, text, tooltip, "N/A");
        }

        /// <summary>
        /// placeholder 是数值缺失时的占位。温度用 "--"：安装引导的文案里承诺的就是
        /// 「不装也不影响其它指标，CT 显示 --」，界面不该写成 N/A 跟文案打架。
        /// </summary>
        private void Set(string key, string text, string tooltip, string placeholder)
        {
            GroupUi g;
            if (!_groups.TryGetValue(key, out g)) return;

            // 三项都先判等再赋值。Opacity / ToolTip 原来是无条件写，
            // 每 0.5 秒就把所有依赖属性刷一遍 —— 值没变却白白触发属性变更通知。
            string show = string.IsNullOrEmpty(text) ? placeholder : text;
            bool changed = g.Value.Text != show;
            if (changed) g.Value.Text = show;

            double op = string.IsNullOrEmpty(text) ? 0.62 : 1.0;
            if (Math.Abs(g.Value.Opacity - op) > 0.001) g.Value.Opacity = op;

            // 阈值变色：只有真读到值才判。占位符（N/A / --）里没有数字，
            // 解析失败一律不变红 —— 否则「读不到温度」会被当成「温度超标」。
            Brush want = (!string.IsNullOrEmpty(text) && IsHot(key, text)) ? HotBrush : g.BaseFill;
            if (!ReferenceEquals(g.Value.Fill, want)) g.Value.Fill = want;

            // 显示值没变就不用管 tooltip（它同源，晚一拍更新无感）
            if (!changed) return;
            var curTip = g.Value.ToolTip as string;
            bool tipEmpty = string.IsNullOrEmpty(tooltip);
            if (tipEmpty ? curTip == null : string.Equals(curTip, tooltip, StringComparison.Ordinal)) return;
            g.Value.ToolTip = tipEmpty ? null : tooltip;
        }

        // ==================================================================
        // 定位：贴主屏右上角
        // ==================================================================

        public void Reposition()
        {
            // SizeToContent 下宽度由内容决定，必须用布局完成后的 ActualWidth；
            // 布局还没跑完时依次退回 Width / DesiredSize，保证 Show 之前也有个合理位置。
            double w = ActualWidth > 0 ? ActualWidth : Width;
            if (double.IsNaN(w) || w <= 0) w = DesiredSize.Width;
            if (double.IsNaN(w) || w <= 0) w = 200;

            double workLeft, workTop, workRight, workBottom;
            GetWorkAreaDip(out workLeft, out workTop, out workRight, out workBottom);

            // 基准位置仍按工作区算（默认贴右上角，不压任务栏），
            // 但边界夹紧按整块屏幕算 —— 用户往上拖到任务栏/屏幕底是合法操作。
            double left = workRight - w - EdgeRight + _settings.OffsetX;
            double top = workTop + EdgeTop + _settings.OffsetY;

            double scLeft, scTop, scRight, scBottom;
            GetScreenDip(out scLeft, out scTop, out scRight, out scBottom);
            ClampToScreen(ref left, ref top, w, WindowHeight(), scLeft, scTop, scRight, scBottom);

            Left = left;
            Top = top;
        }

        /// <summary>窗口高度：布局没跑完时依次退回 Height / DesiredSize。</summary>
        private double WindowHeight()
        {
            double h = ActualHeight > 0 ? ActualHeight : Height;
            if (double.IsNaN(h) || h <= 0) h = DesiredSize.Height;
            if (double.IsNaN(h) || h <= 0) h = 40;
            return h;
        }

        /// <summary>
        /// 把窗口矩形夹进**整块屏幕**（不是工作区）。
        ///
        /// 1.0.1 在这里犯了个方向性错误：把纵向夹到 <c>workBottom - h</c>，也就是工作区底边
        /// 往上收一整个窗口高度。而工作区底边 = 任务栏顶边，所以浮窗永远进不了任务栏那一块，
        /// 表现就是「拖到任务栏就停住 / 拖不上去」。这是把用户的诉求做反了 ——
        /// 用户要的恰恰是能贴到屏幕最底部、压在任务栏上（右下角那块常年空着，最适合放浮窗）。
        ///
        /// 现在基线换成 <c>Screen.Bounds</c>（含任务栏），只保证**至少留 VisibleGrip 能抓住**：
        /// - 纵向：可以一路拖到屏幕底，最多让窗口底部超出屏幕，但顶部必须留 24 DIP 在屏内；
        /// - 横向：留 40 DIP 在屏内，避免拖出屏幕后彻底找不回来。
        ///
        /// 压在任务栏之上这件事不归几何管 —— 那是 Z 序问题，由 TopmostGuard 负责。
        /// 位置放开但层级压不上去，视觉上仍然是"被任务栏盖住"，两件事必须一起修。
        /// </summary>
        private const double VisibleGrip = 24;

        private static void ClampToScreen(ref double left, ref double top,
            double w, double h, double screenLeft, double screenTop, double screenRight, double screenBottom)
        {
            if (left < screenLeft - (w - 40)) left = screenLeft - (w - 40);
            if (left > screenRight - 40) left = screenRight - 40;

            if (top < screenTop) top = screenTop;

            // 允许底部越出屏幕（贴着屏幕最底时必然发生），但顶部别走丢
            double maxTop = screenBottom - VisibleGrip;
            if (maxTop < screenTop) maxTop = screenTop;
            if (top > maxTop) top = maxTop;
        }

        /// <summary>
        /// 把浮窗横向贴到 0=左上 / 1=中上 / 2=右上。纵向一律回到顶部。
        /// 位置仍以 OffsetX 表达，「拖动」那条路径不用改。
        /// </summary>
        public void AlignHorizontal(int mode)
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            if (double.IsNaN(w) || w <= 0) w = DesiredSize.Width;
            if (double.IsNaN(w) || w <= 0) w = 200;

            double workLeft, workTop, workRight, workBottom;
            GetWorkAreaDip(out workLeft, out workTop, out workRight, out workBottom);

            double baseLeft = workRight - w - EdgeRight;
            double target;
            if (mode == 0) target = workLeft + EdgeRight;
            else if (mode == 1) target = workLeft + (workRight - workLeft - w) / 2.0;
            else target = baseLeft;

            _settings.OffsetX = target - baseLeft;
            _settings.OffsetY = 0;
            Reposition();
        }

        /// <summary>当前落在哪一档（0/1/2）；拖到别处就是 -1。容差 3 DIP。</summary>
        public int CurrentAlignMode()
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            if (double.IsNaN(w) || w <= 0) w = DesiredSize.Width;
            if (double.IsNaN(w) || w <= 0) w = 200;

            double workLeft, workTop, workRight, workBottom;
            GetWorkAreaDip(out workLeft, out workTop, out workRight, out workBottom);

            double baseLeft = workRight - w - EdgeRight;
            double left = baseLeft + _settings.OffsetX;

            if (Math.Abs(left - (workLeft + EdgeRight)) <= 3) return 0;
            if (Math.Abs(left - (workLeft + (workRight - workLeft - w) / 2.0)) <= 3) return 1;
            if (Math.Abs(left - baseLeft) <= 3) return 2;
            return -1;
        }

        /// <summary>诊断用：当前 DPI 缩放。</summary>
        public double GetDpiScale()
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return dpi.DpiScaleX;
        }

        /// <summary>窗口右边缘到工作区右边缘的距离（DIP），正常应等于 EdgeRight。</summary>
        public double RightMargin
        {
            get
            {
                double l, t, r, b;
                GetWorkAreaDip(out l, out t, out r, out b);
                return r - (Left + ActualWidth);
            }
        }

        /// <summary>窗口上边缘到工作区上边缘的距离（DIP），正常应等于 EdgeTop。</summary>
        public double TopMargin
        {
            get
            {
                double l, t, r, b;
                GetWorkAreaDip(out l, out t, out r, out b);
                return Top - t;
            }
        }

        /// <summary>诊断用：当前认定的工作区（DIP）与窗口实际矩形。</summary>
        public string GetWorkAreaText()
        {
            double l, t, r, b;
            GetWorkAreaDip(out l, out t, out r, out b);
            return string.Format("L={0:0.0} T={1:0.0} R={2:0.0} B={3:0.0}  |  Left={4:0.0} Top={5:0.0} Width={6:0.0} 右边距={7:0.0}",
                l, t, r, b, Left, Top, ActualWidth, r - (Left + ActualWidth));
        }

        /// <summary>
        /// 浮窗该落在哪块屏：优先配置里记住的设备名，找不到（拔了/换了接口）就回落主屏。
        /// 返回 null 表示连屏幕枚举都失败了，调用方走 SystemParameters 兜底。
        /// </summary>
        private System.Windows.Forms.Screen ResolveScreen()
        {
            try
            {
                string want = _settings.MonitorId;
                if (!string.IsNullOrEmpty(want))
                {
                    foreach (var sc in System.Windows.Forms.Screen.AllScreens)
                    {
                        if (string.Equals(sc.DeviceName, want, StringComparison.OrdinalIgnoreCase))
                            return sc;
                    }
                }
                return System.Windows.Forms.Screen.PrimaryScreen;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 窗口此刻压在哪块屏上（按与窗口矩形交集最大的一块算）。
        /// 拖动结束记屏幕用它 —— 只看「左上角落在哪」会在两个屏的交界处判错。
        /// </summary>
        private System.Windows.Forms.Screen ScreenUnderWindow()
        {
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

                double w = ActualWidth > 0 ? ActualWidth : 200;
                double left = double.IsNaN(Left) ? 0 : Left;
                double top = double.IsNaN(Top) ? 0 : Top;

                // Screen 用的是物理像素，窗口坐标是 DIP，先换算再判交集
                var rect = new System.Drawing.Rectangle(
                    (int)Math.Round(left * sx), (int)Math.Round(top * sy),
                    (int)Math.Round(w * sx), (int)Math.Round(WindowHeight() * sy));

                System.Windows.Forms.Screen best = null;
                long bestArea = -1;
                foreach (var sc in System.Windows.Forms.Screen.AllScreens)
                {
                    var r = System.Drawing.Rectangle.Intersect(rect, sc.Bounds);
                    long area = (long)r.Width * r.Height;
                    if (area > bestArea) { bestArea = area; best = sc; }
                }
                return best ?? ResolveScreen();
            }
            catch (Exception) { return ResolveScreen(); }
        }

        /// <summary>
        /// 全部显示器拼成的虚拟桌面（DIP，含任务栏）。
        /// 拖动时用它当边界：单块屏当边界会让窗口在跨屏那一刻「跳」一下 ——
        /// 一旦跨过去，另一块屏的边界只允许留 40 DIP 在屏内，窗口会被拽回去一大截。
        /// </summary>
        private void GetVirtualScreenDip(out double left, out double top, out double right, out double bottom)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
            double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

            try
            {
                var r = System.Windows.Forms.SystemInformation.VirtualScreen;
                left = r.Left / sx;
                top = r.Top / sy;
                right = r.Right / sx;
                bottom = r.Bottom / sy;
                return;
            }
            catch (Exception) { }

            GetScreenDip(out left, out top, out right, out bottom);
        }

        /// <summary>
        /// 主显示器工作区，换算成 WPF 的 DIP。
        /// 用 WinForms 的 WorkingArea（物理像素、已排除任务栏）——
        /// WPF 的 SystemParameters.WorkArea 在「任务栏停靠在顶部/侧边」或
        /// 多显示器混合 DPI 时会给出错误工作区（实测：顶部任务栏时它仍返回 Top=0，
        /// 浮窗直接被任务栏压住）。
        /// </summary>
        private void GetWorkAreaDip(out double left, out double top, out double right, out double bottom)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
            double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

            try
            {
                var sc = ResolveScreen();
                if (sc != null)
                {
                    var r = sc.WorkingArea;
                    left = r.Left / sx;
                    top = r.Top / sy;
                    right = r.Right / sx;
                    bottom = r.Bottom / sy;
                    return;
                }
            }
            catch (Exception) { }

            var wa = SystemParameters.WorkArea;
            left = wa.Left; top = wa.Top; right = wa.Right; bottom = wa.Bottom;
        }

        /// <summary>
        /// 整块屏幕的 DIP 矩形（含任务栏）。拖动边界用这个，不用工作区。
        /// 与 <see cref="GetWorkAreaDip"/> 一样先走 Screen.PrimaryScreen，失败再退回 SystemParameters。
        /// </summary>
        private void GetScreenDip(out double left, out double top, out double right, out double bottom)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
            double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

            try
            {
                var sc = ResolveScreen();
                if (sc != null)
                {
                    var r = sc.Bounds;
                    left = r.Left / sx;
                    top = r.Top / sy;
                    right = r.Right / sx;
                    bottom = r.Bottom / sy;
                    return;
                }
            }
            catch (Exception) { }

            // 退路：工作区 + 假定的任务栏高度（拿不到真实屏幕时只能这样兜底）
            double wl, wt, wr, wb;
            GetWorkAreaDip(out wl, out wt, out wr, out wb);
            left = wl; top = wt; right = wr; bottom = wb + 40;
        }

        // ==================================================================
        // 交互
        // ==================================================================

        private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                var h = SettingsRequested;
                if (h != null) h(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }
            if (_settings.LockPosition || _settings.ClickThrough) return;

            _dragging = true;
            _lastScreenPoint = PointToScreen(e.GetPosition(this));
            CaptureMouse();
            e.Handled = true;
        }

        private void OnCardMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;

            var cur = PointToScreen(e.GetPosition(this));
            var dpi = VisualTreeHelper.GetDpi(this);
            double dx = (cur.X - _lastScreenPoint.X) / dpi.DpiScaleX;
            double dy = (cur.Y - _lastScreenPoint.Y) / dpi.DpiScaleY;

            double left = Left + dx;
            double top = Top + dy;

            // 拖拽边界按**整个虚拟桌面**算，不按单块屏：
            // 单块屏当边界，跨屏那一刻另一块屏只允许留 40 DIP 在屏内，窗口会被拽回去一大截，
            // 表现就是「拖到第二块屏时跳一下」。任务栏那块仍然允许落脚。
            double sl, st, sr, sb;
            GetVirtualScreenDip(out sl, out st, out sr, out sb);
            ClampToScreen(ref left, ref top,
                ActualWidth > 0 ? ActualWidth : 200, WindowHeight(), sl, st, sr, sb);

            Left = left;
            Top = top;
            _lastScreenPoint = cur;
        }

        private void OnCardMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ReleaseMouseCapture();
            e.Handled = true;

            // 先记下窗口现在压在哪块屏，再用那块屏的工作区反算偏移 ——
            // 顺序反了就会拿旧屏的坐标去编码新屏的位置，下次启动直接跳到别处。
            var sc = ScreenUnderWindow();
            if (sc != null) _settings.MonitorId = sc.DeviceName;

            double wl, wt, wr, wb;
            GetWorkAreaDip(out wl, out wt, out wr, out wb);
            _settings.OffsetX = Left - (wr - ActualWidth - EdgeRight);
            _settings.OffsetY = Top - (wt + EdgeTop);

            var h = PositionChanged;
            if (h != null) h(this, _settings);
        }

        private void OnCardRightClick(object sender, MouseButtonEventArgs e)
        {
            if (_settings.ClickThrough) return;
            CtxMenu.PlacementTarget = this;
            CtxMenu.IsOpen = true;
            e.Handled = true;
        }

        private void OnMenuSettings(object sender, RoutedEventArgs e)
        {
            var h = SettingsRequested;
            if (h != null) h(this, EventArgs.Empty);
        }

        private void OnMenuHide(object sender, RoutedEventArgs e)
        {
            var h = HideRequested;
            if (h != null) h(this, EventArgs.Empty);
        }

        private void OnMenuExit(object sender, RoutedEventArgs e)
        {
            var h = ExitRequested;
            if (h != null) h(this, EventArgs.Empty);
        }

        private sealed class GroupUi
        {
            public StackPanel Root;
            public OutlineText Label;
            public OutlineText Value;
            /// <summary>该项的常规字色。阈值变色是「临时覆盖」，回落时要还原成这支笔刷。</summary>
            public Brush BaseFill;
        }
    }

    internal static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
    }
}
