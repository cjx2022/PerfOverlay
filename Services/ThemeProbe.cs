using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PerfOverlay.Views;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 主题体检：把「深色主题看着对不对」变成数值断言，而不是靠眼睛扫截图。
    ///
    /// 四项检查，任何一项不过就返回非 0：
    ///   1) 两套主题字典的键集合完全一致（少一个键，那个控件就会退回系统默认黑白）；
    ///   2) 底色确实是深的 / 浅的（亮度阈值），防止「换了字典但页面还是白的」这种假成功；
    ///   3) 面板里每一段文字与它背后实际底色的对比度 —— 硬性线 3.0，4.5 以下记警告；
    ///   4) 托盘菜单调色板（WinForms 自绘取的是同一份颜色）文字对比度 ≥ 4.5。
    ///
    /// 为什么要遍历视觉树取「真实底色」：控件背景一层套一层（Window → Card → Grid），
    /// 只看 Window.Background 会把卡片里的文字当成压在页面底色上算，算出来的对比度是假的。
    /// </summary>
    public static class ThemeProbe
    {
        private const double HardMin = 3.0;    // 低于这条基本看不清，判失败
        private const double AaMin = 4.5;      // WCAG AA 正文
        private const int MinTextNodes = 25;   // 少于这个数说明遍历本身出了问题（假绿）

        public static int Run()
        {
            var sb = new StringBuilder();
            int fails = 0;

            sb.AppendLine("== 主题体检 ==");
            sb.AppendLine("系统偏好深色：" + (ThemeManager.SystemPrefersDark() ? "是" : "否"));

            string diff = ThemeManager.KeyDiff();
            sb.AppendLine(string.Format("字典键数：Light={0} Dark={1}  差异=[{2}]",
                ThemeManager.KeyCount(ThemeManager.Light),
                ThemeManager.KeyCount(ThemeManager.Dark),
                diff.Length == 0 ? "无" : diff));
            if (diff.Length > 0) { fails++; sb.AppendLine("  ✗ 两套主题的键不一致"); }

            foreach (string theme in new[] { ThemeManager.Light, ThemeManager.Dark })
            {
                ThemeManager.Apply(theme);
                bool dark = theme == ThemeManager.Dark;

                var page = ThemeManager.ColorOf("PageBg");
                double pageLum = Luminance(page);
                sb.AppendLine();
                sb.AppendLine(string.Format("-- {0}：PageBg=#{1:X2}{2:X2}{3:X2} 亮度={4:0.000}",
                    dark ? "深色" : "浅色", page.R, page.G, page.B, pageLum));

                bool lumOk = dark ? pageLum < 0.10 : pageLum > 0.70;
                sb.AppendLine("   底色方向：" + (lumOk ? "OK" : "✗ 不符合主题"));
                if (!lumOk) fails++;

                // ---- 控制面板 ----
                var w = new SettingsWindow();
                w.Bind(new AppSettings());
                w.Opacity = 0;
                w.MoveOffscreen();
                w.Show();
                w.UpdateLayout();

                int nodes, hard, warn;
                double worst;
                hard = MeasureWindow(w, dark ? "深色" : "浅色", sb, out nodes, out warn, out worst);
                sb.AppendLine(string.Format("   面板文字节点 {0} 个：硬性不足 {1}，AA 未达 {2}，最低 {3:0.00}",
                    nodes, hard, warn, worst));
                if (nodes < MinTextNodes) { fails++; sb.AppendLine("   ✗ 文字节点过少，遍历可能没跑起来（假绿）"); }
                if (hard > 0) fails++;

                // ---- 浮窗右键菜单（WPF ContextMenu，独立弹窗）----
                var ov = new OverlayWindow();
                ov.ApplySettings(new AppSettings(), true);
                ov.Opacity = 0;
                ov.Show();
                ov.UpdateLayout();
                ov.OpenMenuAt(20, 20);
                ov.UpdateLayout();

                int menuNodes = 0, menuHard = 0;
                double menuWorst = 99;
                foreach (var t in CollectText(ov.CtxMenuForProbe))
                {
                    menuNodes++;
                    double ratio = Contrast(t.Item1, t.Item2);
                    if (ratio < menuWorst) menuWorst = ratio;
                    if (ratio < HardMin) menuHard++;
                }
                sb.AppendLine(string.Format("   浮窗菜单文字 {0} 项：硬性不足 {1}，最低 {2:0.00}",
                    menuNodes, menuHard, menuWorst));
                if (menuNodes == 0 || menuHard > 0) fails++;

                // ---- v1.2.5：右键菜单默认跟随面板主题（7 套逐个核对）----
                // WinForms 托盘菜单：底色必须等于该主题 Bg，文字 / 选中文字对比度达标（浅底深字、深底浅字）；
                // WPF 浮窗右键菜单：ApplySettings 后本地资源 MenuBg 必须就是该主题底色。
                bool menuFollow = true;
                double followTextWorst = 99, followSelWorst = 99;
                foreach (string pm in PanelTheme.Modes)
                {
                    var pal = ThemeManager.MenuPalette.Current(pm);
                    var pbg = PanelTheme.SurfaceColor(pm);
                    var gdi = System.Drawing.Color.FromArgb(pbg.R, pbg.G, pbg.B);
                    double rText = Contrast(Wpf(pal.Text), Wpf(pal.Back));
                    double rSel = Contrast(Wpf(pal.TextSelected), Wpf(pal.Hover));
                    if (pal.Back.ToArgb() != gdi.ToArgb()) menuFollow = false;
                    if (rText < AaMin || rSel < HardMin) menuFollow = false;
                    if (rText < followTextWorst) followTextWorst = rText;
                    if (rSel < followSelWorst) followSelWorst = rSel;

                    var ms = new AppSettings();
                    ms.PanelTheme = pm;
                    ov.ApplySettings(ms, false);
                    ov.CtxMenuForProbe.IsOpen = false;
                    ov.OpenMenuAt(20, 20);
                    ov.UpdateLayout();
                    var localBg = ov.CtxMenuForProbe.Resources["MenuBg"] as SolidColorBrush;
                    if (localBg == null || localBg.Color != pbg) menuFollow = false;
                    // 真实渲染核对：展开后菜单里每一项文字背后找到的底色必须就是这个主题的 Bg
                    var seen = CollectText(ov.CtxMenuForProbe);
                    if (seen.Count == 0) menuFollow = false;
                    foreach (var t in seen)
                        if (t.Item2 != pbg) menuFollow = false;
                }
                sb.AppendLine(string.Format("   右键菜单随面板主题（7 套）：底/文字最低 {0:0.00}，选中/悬浮最低 {1:0.00} => {2}",
                    followTextWorst, followSelWorst, menuFollow ? "OK" : "FAIL"));
                if (!menuFollow) fails++;

                ov.Close();

                // ---- 托盘菜单调色板（WinForms 自绘，颜色来自同一份主题字典）----
                var p = ThemeManager.MenuPalette.Current();
                double trayRatio = Contrast(Wpf(p.Text), Wpf(p.Back));
                double traySel = Contrast(Wpf(p.TextSelected), Wpf(p.Hover));
                sb.AppendLine(string.Format("   托盘菜单：文字/底色 {0:0.00}，选中/悬浮底 {1:0.00}",
                    trayRatio, traySel));
                if (trayRatio < AaMin || traySel < HardMin) { fails++; sb.AppendLine("   ✗ 托盘菜单配色对比度不足"); }

                w.CloseForShutdown();
            }

            // ---- 在线切换：同一个窗口不重建，直接把字典换掉，然后**全量重测** ----
            // 这一段才是这个功能的真身，也是唯一能抓住「颜色在窗口创建那一刻被定死」的断言。
            // 踩过的坑：视图里用 StaticResource 引用颜色 token，窗口建好时就把当时那套颜色
            // 冻在元素上，之后再换字典也不跟着变 —— 表现是「浅色下几个标签发白、深色下同样
            // 几个标签发黑」，而且**看起来是随机的**（取决于窗口是在哪套主题下建出来的）。
            // 按主题各建一个窗口的测法永远测不出来：重建就重新解析资源，怎么测都是对的。
            // 只有在活窗口上切换再全区重测，才会当场全军覆没。
            sb.AppendLine();
            sb.AppendLine("-- 在线切换（同一窗口，不重建，切换后全量重测）--");
            ThemeManager.Apply(ThemeManager.Light);
            var live = new SettingsWindow();
            live.Bind(new AppSettings());
            live.Opacity = 0;
            live.MoveOffscreen();
            live.Show();
            live.UpdateLayout();

            int n, wa;
            double worstLive;
            int hardLight = MeasureWindow(live, "浅色（建窗时）", sb, out n, out wa, out worstLive);

            // 取「监控项本体」里的文字色，而不是按文本内容全树搜：
            // 气泡里也有同一句「CPU 使用率」，按文本搜会撞上气泡；找不到时
            // FirstTextColor 返回 Transparent，Hex 打成 #FFFFFF，看起来像真失败（假红）。
            Color cBefore = FirstTextColor(live.MetricSwitchFor("cpu"));
            ThemeManager.Apply(ThemeManager.Dark);
            live.UpdateLayout();
            Color cAfter = FirstTextColor(live.MetricSwitchFor("cpu"));
            int hardAfterDark = MeasureWindow(live, "切到深色后", sb, out n, out wa, out worstLive);

            ThemeManager.Apply(ThemeManager.Light);
            live.UpdateLayout();
            Color cBack = FirstTextColor(live.MetricSwitchFor("cpu"));
            int hardBackLight = MeasureWindow(live, "切回浅色后", sb, out n, out wa, out worstLive);

            ThemeManager.Apply(ThemeManager.Dark);
            Color darkToken = ThemeManager.ColorOf("TextPrimary");
            ThemeManager.Apply(ThemeManager.Light);
            Color lightToken = ThemeManager.ColorOf("TextPrimary");
            live.CloseForShutdown();

            bool toDark = Same(cAfter, darkToken) && !Same(cAfter, cBefore);
            bool toLight = Same(cBack, lightToken) && !Same(cBack, cAfter);
            sb.AppendLine(string.Format("   浅→深 token：{0} → {1}（深色 token {2}）{3}",
                Hex(cBefore), Hex(cAfter), Hex(darkToken), toDark ? "OK" : "✗"));
            sb.AppendLine(string.Format("   深→浅 token：{0} → {1}（浅色 token {2}）{3}",
                Hex(cAfter), Hex(cBack), Hex(lightToken), toLight ? "OK" : "✗"));
            if (!toDark || !toLight) fails++;
            if (hardLight > 0 || hardAfterDark > 0 || hardBackLight > 0)
            {
                fails++;
                sb.AppendLine("   ✗ 就地切换后仍有文字看不清 —— 多半是视图里用 StaticResource 引了颜色 token");
            }

            // ---- 代码构建的控件：名称气泡 / 位置档位 ----
            // 这两类是 XAML 测不到的：它们的颜色由 C# 赋值，不是写在控件上的 DynamicResource。
            // 踩过的坑：用 FindResource 取出一把刷子再赋给 Background，等于把「当时的颜色」
            // 冻在元素上，换字典后纹丝不动 —— 表现为「切主题后气泡还是旧色，点一下位置按钮
            // 才跟着变」（点按钮让模板 Trigger 重跑了一次）。这里逐项量实际像素色。
            sb.AppendLine();
            sb.AppendLine("-- 代码构建控件（气泡 / 位置档位）--");

            ThemeManager.Apply(ThemeManager.Light);
            var cc = new SettingsWindow();
            cc.Bind(new AppSettings());
            cc.Opacity = 0;
            cc.MoveOffscreen();
            cc.Show();
            cc.UpdateLayout();
            cc.SetPositionMode(0);
            cc.UpdateLayout();

            var bubble = cc.MetricNameBoxFor("cpu");
            Color bubbleLight = BrushColor(bubble, Border.BackgroundProperty);
            Color bubbleTextLight = FirstTextColor(bubble);
            Color posLight = TemplateBackground(cc.PositionButtons()[0]);
            Color posTextLight = BrushColor(cc.PositionButtons()[0], Control.ForegroundProperty);

            ThemeManager.Apply(ThemeManager.Dark);
            cc.UpdateLayout();

            Color bubbleDark = BrushColor(bubble, Border.BackgroundProperty);
            Color bubbleTextDark = FirstTextColor(bubble);
            Color posDark = TemplateBackground(cc.PositionButtons()[0]);
            Color posTextDark = BrushColor(cc.PositionButtons()[0], Control.ForegroundProperty);

            Color wantBubbleDark = ThemeManager.ColorOf("SegBg");
            Color wantTextDark = ThemeManager.ColorOf("TextSecondary");
            Color wantPosDark = ThemeManager.ColorOf("AccentSoft");
            Color wantPosTextDark = ThemeManager.ColorOf("AccentText");

            bool bubbleOk = Same(bubbleDark, wantBubbleDark) && !Same(bubbleDark, bubbleLight);
            bool bubbleTextOk = Same(bubbleTextDark, wantTextDark) && !Same(bubbleTextDark, bubbleTextLight);
            bool posOk = Same(posDark, wantPosDark) && !Same(posDark, posLight);
            bool posTextOk = Same(posTextDark, wantPosTextDark) && !Same(posTextDark, posTextLight);

            sb.AppendLine(string.Format("   气泡底：浅 {0} → 深 {1}（深色 token {2}）{3}",
                Hex(bubbleLight), Hex(bubbleDark), Hex(wantBubbleDark), bubbleOk ? "OK" : "✗"));
            sb.AppendLine(string.Format("   气泡字：浅 {0} → 深 {1}（深色 token {2}）{3}",
                Hex(bubbleTextLight), Hex(bubbleTextDark), Hex(wantTextDark), bubbleTextOk ? "OK" : "✗"));
            sb.AppendLine(string.Format("   位置档位底：浅 {0} → 深 {1}（深色 token {2}）{3}",
                Hex(posLight), Hex(posDark), Hex(wantPosDark), posOk ? "OK" : "✗"));
            sb.AppendLine(string.Format("   位置档位字：浅 {0} → 深 {1}（深色 token {2}）{3}",
                Hex(posTextLight), Hex(posTextDark), Hex(wantPosTextDark), posTextOk ? "OK" : "✗"));
            if (!bubbleOk) fails++;
            if (!bubbleTextOk) fails++;
            if (!posOk) fails++;
            if (!posTextOk) fails++;

            cc.CloseForShutdown();

            // ---- 反向：深色下建窗，再切浅色（用户报的第二种场景）----
            // 正向已经证明「建窗时浅色 → 切深色」会跟；反向必须单独测：
            // 有些写法只在「当前值恰好等于某套主题」时才碰巧对，方向一换就露馅。
            ThemeManager.Apply(ThemeManager.Dark);
            var cd = new SettingsWindow();
            cd.Bind(new AppSettings());
            cd.Opacity = 0;
            cd.MoveOffscreen();
            cd.Show();
            cd.UpdateLayout();

            var bubble2 = cd.MetricNameBoxFor("cpu");
            Color darkBuildBubble = BrushColor(bubble2, Border.BackgroundProperty);
            Color darkBuildText = FirstTextColor(bubble2);

            ThemeManager.Apply(ThemeManager.Light);
            cd.UpdateLayout();

            Color lightAfterBubble = BrushColor(bubble2, Border.BackgroundProperty);
            Color lightAfterText = FirstTextColor(bubble2);
            Color wantBubbleLight = ThemeManager.ColorOf("SegBg");
            Color wantTextLight = ThemeManager.ColorOf("TextSecondary");

            bool revBubble = Same(lightAfterBubble, wantBubbleLight) && !Same(lightAfterBubble, darkBuildBubble);
            bool revText = Same(lightAfterText, wantTextLight) && !Same(lightAfterText, darkBuildText);

            sb.AppendLine(string.Format("   反向（深色建窗→浅色）气泡底：{0} → {1}（浅色 token {2}）{3}",
                Hex(darkBuildBubble), Hex(lightAfterBubble), Hex(wantBubbleLight), revBubble ? "OK" : "✗"));
            sb.AppendLine(string.Format("   反向（深色建窗→浅色）气泡字：{0} → {1}（浅色 token {2}）{3}",
                Hex(darkBuildText), Hex(lightAfterText), Hex(wantTextLight), revText ? "OK" : "✗"));
            if (!revBubble) fails++;
            if (!revText) fails++;

            cd.CloseForShutdown();

            ThemeManager.Apply(ThemeManager.Light);

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "RESULT: OK" : "RESULT: FAIL (" + fails + ")");

            string path = Path.Combine(Path.GetTempPath(), "perfoverlay-theme.txt");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 1;
        }

        // ==================================================================

        /// <summary>
        /// 量一棵视觉树里所有可见文字与各自真实底色的对比度，返回「硬性不足」的条数。
        /// 低于 HardMin 的逐条打出来（最多 8 条，够定位是哪一块），方便一眼看出是全盘失效
        /// 还是只有某几个标签。
        /// </summary>
        private static int MeasureWindow(DependencyObject root, string label, StringBuilder sb,
                                         out int nodes, out int warn, out double worst)
        {
            nodes = 0; warn = 0; worst = 99;
            int hard = 0;
            string worstDesc = "";

            foreach (var t in CollectText(root))
            {
                Color fg = t.Item1, bg = t.Item2;
                double ratio = Contrast(fg, bg);
                nodes++;
                if (ratio < worst) { worst = ratio; worstDesc = t.Item3; }
                if (ratio < HardMin)
                {
                    hard++;
                    if (hard <= 8)
                        sb.AppendLine(string.Format("   ✗ [{0}] 对比度 {1:0.00}：{2}  字#{3:X2}{4:X2}{5:X2} 底#{6:X2}{7:X2}{8:X2}",
                            label, ratio, t.Item3, fg.R, fg.G, fg.B, bg.R, bg.G, bg.B));
                }
                else if (ratio < AaMin) warn++;
            }

            sb.AppendLine(string.Format("   [{0}] 节点 {1}，硬性不足 {2}，AA 未达 {3}，最低 {4:0.00}（{5}）",
                label, nodes, hard, warn, worst, worstDesc));
            return hard;
        }

        /// <summary>按文字内容找第一个可见 TextBlock 的前景色（在线切换断言用）。</summary>
        private static Color FindTextColor(DependencyObject root, string text)
        {
            if (root == null) return Colors.Transparent;
            var tb = root as TextBlock;
            if (tb != null && tb.Text == text && tb.Visibility == Visibility.Visible)
                return SolidColor(tb.Foreground);

            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                Color c = FindTextColor(VisualTreeHelper.GetChild(root, i), text);
                if (c.A != 0) return c;
            }
            return Colors.Transparent;
        }

        private static bool Same(Color a, Color b)
        {
            return a.R == b.R && a.G == b.G && a.B == b.B;
        }

        /// <summary>取某个元素上某个 Brush 属性的实际颜色；不是实色就返回透明。</summary>
        private static Color BrushColor(DependencyObject d, DependencyProperty prop)
        {
            var fe = d as FrameworkElement;
            if (fe == null) return Colors.Transparent;
            var b = fe.GetValue(prop) as SolidColorBrush;
            return b == null ? Colors.Transparent : b.Color;
        }

        /// <summary>子树里第一个 TextBlock 的前景色（气泡里的文字）。</summary>
        private static Color FirstTextColor(DependencyObject root)
        {
            if (root == null) return Colors.Transparent;
            var tb = root as TextBlock;
            if (tb != null) return SolidColor(tb.Foreground);
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                Color c = FirstTextColor(VisualTreeHelper.GetChild(root, i));
                if (c.A != 0) return c;
            }
            return Colors.Transparent;
        }

        /// <summary>
        /// 分段按钮模板里那枚 "Bd" Border 的实际底色 —— 选中态就画在它上面。
        /// 必须 ApplyTemplate 之后才能 FindName：没应用模板时拿到 null，会假绿成「透明 = 透明」。
        /// </summary>
        private static Color TemplateBackground(FrameworkElement ctl)
        {
            try
            {
                var c = ctl as Control;
                if (c == null) return Colors.Transparent;
                c.ApplyTemplate();
                var bd = c.Template == null ? null : c.Template.FindName("Bd", c) as Border;
                if (bd == null) return Colors.Transparent;
                var b = bd.Background as SolidColorBrush;
                return b == null ? Colors.Transparent : b.Color;
            }
            catch (Exception) { return Colors.Transparent; }
        }

        private static string Hex(Color c)
        {
            return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
        }

        /// <summary>遍历视觉树，收集 (文字色, 实际底色, 描述)。</summary>
        private static List<Tuple<Color, Color, string>> CollectText(DependencyObject root)
        {
            var list = new List<Tuple<Color, Color, string>>();
            if (root == null) return list;
            Walk(root, list);
            return list;
        }

        private static void Walk(DependencyObject d, List<Tuple<Color, Color, string>> outList)
        {
            var tb = d as TextBlock;
            if (tb != null)
            {
                string text = tb.Text;
                bool hidden = tb.Visibility != Visibility.Visible || string.IsNullOrEmpty(text)
                              || tb.ActualWidth < 1 || tb.Opacity < 0.05;
                if (!hidden)
                {
                    Color fg = SolidColor(tb.Foreground);
                    Color bg;
                    if (DebugTarget != null && text == DebugTarget)
                    {
                        DebugChain = new StringBuilder();
                        TryFindBackground(tb, out bg);
                        DebugChain.Insert(0, "链（" + text + " 字#" + Describe(tb.Foreground) + "）：" + Environment.NewLine);
                    }
                    else if (TryFindBackground(tb, out bg))
                        outList.Add(Tuple.Create(fg, bg, "「" + Trim(text) + "」 " + SizeDesc(tb)));
                }
            }

            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(d, i), outList);
        }

        private static string Trim(string s)
        {
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 14 ? s.Substring(0, 14) + "…" : s;
        }

        private static string SizeDesc(TextBlock tb)
        {
            return tb.FontSize.ToString("0") + "px" + (tb.FontWeight.ToOpenTypeWeight() >= 600 ? "/粗" : "");
        }

        /// <summary>从元素往上找第一个不透明的背景色（Border/Panel/Control 的 Background）。</summary>
        private static bool TryFindBackground(DependencyObject start, out Color color)
        {
            color = Colors.Transparent;
            var cur = start;
            for (int guard = 0; cur != null && guard < 64; guard++)
            {
                var fe = cur as FrameworkElement;
                if (fe != null && fe.Opacity < 0.05) return false;   // 整块是隐藏的，不算

                Brush b = null;
                var border = cur as Border;
                if (border != null) b = border.Background;
                if (b == null)
                {
                    var panel = cur as Panel;
                    if (panel != null) b = panel.Background;
                }
                if (b == null)
                {
                    var ctl = cur as Control;
                    if (ctl != null) b = ctl.Background;
                }

                if (DebugChain != null)
                    DebugChain.Append("    ↑ " + cur.GetType().Name + " bg=" + Describe(b) + Environment.NewLine);

                var solid = b as SolidColorBrush;
                if (solid != null && solid.Color.A >= 200)
                {
                    color = solid.Color;
                    return true;
                }

                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        private static string Describe(Brush b)
        {
            if (b == null) return "(null)";
            var s = b as SolidColorBrush;
            if (s != null) return string.Format("A{0:X2} #{1:X2}{2:X2}{3:X2}", s.Color.A, s.Color.R, s.Color.G, s.Color.B);
            return b.GetType().Name;
        }

        /// <summary>排障开关：非 null 时把每次向上找底色的整条链记进来。</summary>
        internal static StringBuilder DebugChain;

        /// <summary>
        /// 排障开关：设了 PERFOVERLAY_THEME_DEBUG=&lt;某段文字&gt; 时，
        /// 会把它向上找底色的整条祖先链打进报告（判断「底色为什么算错」时用）。
        /// </summary>
        internal static string DebugTarget =
            Environment.GetEnvironmentVariable("PERFOVERLAY_THEME_DEBUG");

        private static Color SolidColor(Brush b)
        {
            var solid = b as SolidColorBrush;
            if (solid != null) return solid.Color;
            return Colors.Black;
        }

        private static Color Wpf(System.Drawing.Color c)
        {
            return Color.FromRgb(c.R, c.G, c.B);
        }

        private static double Luminance(Color c)
        {
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }

        private static double Ch(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        private static double Contrast(Color a, Color b)
        {
            double l1 = Luminance(a), l2 = Luminance(b);
            if (l1 < l2) { double t = l1; l1 = l2; l2 = t; }
            return (l1 + 0.05) / (l2 + 0.05);
        }
    }
}
