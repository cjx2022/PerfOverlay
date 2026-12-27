using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 设置面板主题（v1.2.5）：纯色主题 + 渐变主题。
    ///
    /// 面板本体（PanelSurface 背景 / 描边 + PanelGloss 高光）的颜色全部放在主题字典里
    /// （PanelThemeSkyBg / PanelThemeSkyBorder / PanelThemeSkyDot…），
    /// 切换主题只换资源键引用，切明暗由 DynamicResource 自动跟随，零额外分配。
    ///
    /// 主题小窗里的一排小圆点同样只引用主题的 Bg / Border：浅色、深色字典各有一套
    /// 色值，明暗切换时圆点跟着自动换色，不用重建。
    ///
    /// 浮窗文字颜色可选「随主题」（TextColor = "theme"）：取 PanelTheme&lt;X&gt;Text，
    /// 与面板主题一一对应；默认仍是白色 "#FFFFFF"，不跟随。
    /// 极光主题没有单一文字色：随主题 + 极光时改用逐字渐变（按渐变色标给第 i 位字符上色）。
    /// 文字色预设 = 白（默认，不跟随）+ 七套面板主题各自的文字色（晴空…极光，极光逐字渐变）
    /// + 末尾「随主题」按钮（自动跟随当前面板主题）；预览色块与实际文字色同源。
    /// 右键菜单（浮窗 WPF 菜单 + 托盘 WinForms 菜单）默认也按当前面板主题取底色 / 包边 / 悬停色，
    /// 文字仍用主题字典的 TextPrimary（浅底深字 / 深底浅字），不会出现浅底白字。
    /// </summary>
    internal static class PanelTheme
    {
        public const string Sky = "Sky";
        public const string Mint = "Mint";
        public const string Sakura = "Sakura";
        public const string Sea = "Sea";
        public const string Dusk = "Dusk";
        public const string Latte = "Latte";
        public const string Aurora = "Aurora";

        public static readonly string[] Modes = { Sky, Mint, Sakura, Sea, Dusk, Latte, Aurora };

        public static string Normalize(string mode)
        {
            if (string.IsNullOrEmpty(mode)) return Sky;
            for (int i = 0; i < Modes.Length; i++)
                if (string.Equals(Modes[i], mode, StringComparison.OrdinalIgnoreCase)) return Modes[i];
            // 旧版（v1.2.5 开发期）材质名迁移到相近主题，避免老配置回退成默认
            switch (mode.Trim().ToLowerInvariant())
            {
                case "acrylic": return Sky;
                case "frosted": return Mint;
                case "prismatic": return Aurora;
                case "liquidglass": return Sea;
                default: return Sky;
            }
        }

        public static string LabelKey(string mode)
        {
            switch (Normalize(mode))
            {
                case Mint: return "L.ThemeMint";
                case Sakura: return "L.ThemeSakura";
                case Sea: return "L.ThemeSea";
                case Dusk: return "L.ThemeDusk";
                case Latte: return "L.ThemeLatte";
                case Aurora: return "L.ThemeAurora";
                default: return "L.ThemeSky";
            }
        }

        public static string Label(string mode)
        {
            return L10n.T(LabelKey(mode));
        }

        /// <summary>主题资源键前缀：PanelTheme + 主题名。</summary>
        public static string Prefix(string mode)
        {
            return "PanelTheme" + Normalize(mode);
        }

        /// <summary>把主题套到面板上：只挂资源引用，换主题/换明暗都不重建画刷。</summary>
        public static void Apply(Border surface, Border gloss, string mode)
        {
            if (surface == null) return;
            string prefix = Prefix(mode);
            surface.SetResourceReference(Border.BackgroundProperty, prefix + "Bg");
            surface.SetResourceReference(Border.BorderBrushProperty, prefix + "Border");
            if (gloss != null)
                gloss.SetResourceReference(Border.BackgroundProperty, "PanelGloss");
        }

        /// <summary>浮窗文字色选「随主题」时存的值（不是十六进制色）。</summary>
        public const string TextFollow = "theme";

        // ------------------------------------------------------------------
        // 文字色预设（v1.2.5 第 2 轮最终口径）：白 #FFFFFF（默认）+ 七套面板主题各自的
        // 文字色（晴空 / 薄荷 / 樱粉 / 海盐 / 暮紫 / 奶杏 / 极光，极光是逐字渐变），
        // 再加色块行末尾的「随主题」按钮自动跟随当前面板主题。
        // 七档显式预设 = 把文字色锁死在某个主题的文字色上（不随面板主题变）；
        // 「随主题」= 跟着面板主题走。两者对同一主题给出的颜色相同。
        // 配置里存 token（sky / mint / ... / aurora，小写）；白仍是 #FFFFFF，"theme" 仍跟随。
        // ------------------------------------------------------------------
        public static readonly string[] PresetSlots =
        {
            "sky", "mint", "sakura", "sea", "dusk", "latte", "aurora"
        };

        /// <summary>预设 token → 面板主题名（sky → Sky）；不是预设返回 null。</summary>
        public static string PresetMode(string textColor)
        {
            int i = PresetIndex(textColor);
            return i < 0 ? null : Modes[i];
        }

        /// <summary>预设档下标；不是预设 token 返回 -1。</summary>
        public static int PresetIndex(string baseHex)
        {
            string h = (baseHex ?? "").Trim().ToLowerInvariant();
            for (int i = 0; i < PresetSlots.Length; i++)
                if (PresetSlots[i] == h) return i;
            return -1;
        }

        public static bool IsPreset(string textColor) { return PresetIndex(textColor) >= 0; }

        /// <summary>
        /// 显式预设档的实际颜色：对应主题的文字色（PanelTheme&lt;X&gt;Text）。
        /// 「极光」预设走逐字渐变，这里的单色只当取不到渐变色标时的兜底。
        /// </summary>
        public static Color PresetColor(string textColor)
        {
            string mode = PresetMode(textColor);
            return mode == null ? Colors.Transparent : TextColor(mode);
        }

        /// <summary>
        /// 该文字色是否按逐字渐变渲染：选了「极光」预设（锁死极光），
        /// 或「随主题」且当前面板主题正是极光。
        /// </summary>
        public static bool IsGradientText(string textColor, string panelTheme)
        {
            if (string.Equals(PresetMode(textColor), Aurora, StringComparison.OrdinalIgnoreCase)) return true;
            return IsAuroraFollow(textColor, panelTheme);
        }

        /// <summary>"#RRGGBB" 解析；失败回落白色。</summary>
        public static Color HexColor(string hex)
        {
            try
            {
                string h = (hex ?? "").TrimStart('#');
                if (h.Length >= 6)
                    return Color.FromRgb(Convert.ToByte(h.Substring(0, 2), 16),
                                         Convert.ToByte(h.Substring(2, 2), 16),
                                         Convert.ToByte(h.Substring(4, 2), 16));
            }
            catch (Exception) { }
            return Colors.White;
        }

        /// <summary>
        /// 浮窗文字色的实际取值：随主题 → 当前主题文字色；七档预设 → 该主题固定的文字色
        /// （不随面板主题变）；其它 → 按十六进制解析。渐变字（极光预设 / 随主题+极光）
        /// 单独走 IsGradientText + AuroraTextStops。
        /// </summary>
        public static Color ResolveTextColor(string textColor, string panelTheme)
        {
            if (IsTextFollow(textColor)) return TextColor(panelTheme);
            if (IsPreset(textColor)) return PresetColor(textColor);
            return HexColor(textColor);
        }

        public static bool IsAurora(string mode)
        {
            return string.Equals(Normalize(mode), Aurora, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------
        // 极光文字色：极光面板是四段渐变，单个颜色代表不了它。
        // 文字照渐变色标「按位取色」：第 i 位字符取 t = i/(n-1) 处的颜色（单字取中点），
        // 组成逐字变色的渐变文字；这是离散的按字符上色，不是整段铺一条连续渐变。
        // ------------------------------------------------------------------

        /// <summary>文字色选「随主题」且面板主题是极光：极光文字用逐字渐变。</summary>
        public static bool IsAuroraFollow(string textColor, string panelTheme)
        {
            return IsTextFollow(textColor) && IsAurora(panelTheme);
        }

        /// <summary>
        /// 极光渐变文字的色标：取当前字典的 PanelThemeAuroraBorder（四段渐变）转为不透明色标。
        /// 浅色 / 深色字典各一套，明暗切换自动换；取不到返回 null（退回单色 Text）。
        /// </summary>
        public static GradientStopCollection AuroraTextStops()
        {
            Application app = Application.Current;
            if (app == null) return null;
            try
            {
                var gb = app.TryFindResource("PanelThemeAuroraBorder") as GradientBrush;
                if (gb == null || gb.GradientStops.Count == 0) return null;
                var col = new GradientStopCollection();
                foreach (var s in gb.GradientStops)
                {
                    Color c = s.Color; c.A = 255;
                    col.Add(new GradientStop(c, s.Offset));
                }
                col.Freeze();
                return col;
            }
            catch (Exception) { return null; }
        }

        /// <summary>按比例 t（0..1）在色标上取色。</summary>
        public static Color SampleGradient(GradientStopCollection stops, double t)
        {
            if (stops == null || stops.Count == 0) return Colors.White;
            if (stops.Count == 1) return stops[0].Color;
            if (t <= stops[0].Offset) return stops[0].Color;
            if (t >= stops[stops.Count - 1].Offset) return stops[stops.Count - 1].Color;
            for (int i = 0; i < stops.Count - 1; i++)
            {
                GradientStop a = stops[i], b = stops[i + 1];
                if (t < a.Offset || t > b.Offset) continue;
                double span = b.Offset - a.Offset;
                double k = span <= 0.0001 ? 0.5 : (t - a.Offset) / span;
                return Blend(a.Color, b.Color, k);
            }
            return stops[stops.Count - 1].Color;
        }

        /// <summary>
        /// 一段文字的逐字色：第 i 位取渐变色标 t = i/(n-1) 处的颜色（单字取中点），
        /// alpha 为整体不透明度系数（标签用 0xE6/255，与单色标签的透明度口径一致）。
        /// </summary>
        public static Color[] CharColors(string text, GradientStopCollection stops, double alpha)
        {
            if (string.IsNullOrEmpty(text) || stops == null || stops.Count == 0) return null;
            int n = text.Length;
            byte a = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, alpha)));
            var res = new Color[n];
            for (int i = 0; i < n; i++)
            {
                double t = n > 1 ? (double)i / (n - 1) : 0.5;
                Color c = SampleGradient(stops, t);
                c.A = a;
                res[i] = c;
            }
            return res;
        }

        /// <summary>TextColor 是不是「随主题」。空 / 十六进制色一律不是。</summary>
        public static bool IsTextFollow(string textColor)
        {
            return string.Equals((textColor ?? "").Trim(), TextFollow, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>「随主题」时浮窗文字实际用的颜色：读当前主题字典的 PanelTheme&lt;X&gt;Text。</summary>
        public static Color TextColor(string mode)
        {
            Color c = Resolve(Prefix(mode) + "Text");
            return c.A == 0 ? Colors.White : c;
        }

        /// <summary>主题面板底色（文字「随主题」色板、右键菜单底色共用）。拿不到返回透明。</summary>
        public static Color SurfaceColor(string mode) { return Resolve(Prefix(mode) + "Bg"); }

        /// <summary>主题面板包边色。拿不到返回透明。</summary>
        public static Color BorderColor(string mode) { return Resolve(Prefix(mode) + "Border"); }

        /// <summary>主题强调色（小圆点 / 悬停混合用）。</summary>
        public static Color DotColor(string mode) { return Resolve(Prefix(mode) + "Dot"); }

        /// <summary>
        /// 右键菜单悬停行底色：主题底上叠一层主题强调色（22%），不额外定义键，
        /// 7 套主题自动各自算出协调的高亮色。
        /// </summary>
        public static Color MenuHoverColor(string mode)
        {
            Color bg = SurfaceColor(mode), dot = DotColor(mode);
            if (bg.A == 0) return Colors.Transparent;
            // 深色主题：不能往亮里混，越混越亮会让悬停行上的浅蓝字（AccentText）对比掉到 2.5 以下
            // （实测极光深色：底 #1A536E 叠强调色 22% → 字对比 2.48 FAIL）。
            // 先压暗 30% 再带 7% 主题色相，既看得出高亮又不牺牲文字清晰度。
            if (Luminance(bg) < 0.35)
            {
                Color darker = Blend(bg, Colors.Black, 0.30);
                return dot.A == 0 ? darker : Blend(darker, dot, 0.07);
            }
            if (dot.A == 0) return bg;
            return Blend(bg, dot, 0.18);
        }

        private static double Luminance(Color c)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            r = r <= 0.03928 ? r / 12.92 : Math.Pow((r + 0.055) / 1.055, 2.4);
            g = g <= 0.03928 ? g / 12.92 : Math.Pow((g + 0.055) / 1.055, 2.4);
            b = b <= 0.03928 ? b / 12.92 : Math.Pow((b + 0.055) / 1.055, 2.4);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        /// <summary>右键菜单分隔线：主题底上往包边色调 70%。</summary>
        public static Color MenuSeparatorColor(string mode)
        {
            Color bg = SurfaceColor(mode), bd = BorderColor(mode);
            if (bg.A == 0) return Colors.Transparent;
            if (bd.A == 0) return bg;
            return Blend(bg, bd, 0.70);
        }

        /// <summary>
        /// 把面板主题（底色 / 包边 / 悬停 / 分隔线）套到浮窗右键菜单上：
        /// 只在这张菜单自己的 Resources 里覆盖 4 个键，不动应用级字典，其它界面不受影响。
        /// 文字颜色走 FloatingMenuItem 的 TextPrimary（已按浅 / 深自动取深字 / 浅字），不用覆盖。
        /// 每次菜单打开前调一次（菜单 Opened），切主题后立刻生效。
        /// </summary>
        public static void ApplyMenu(ContextMenu menu, string mode)
        {
            if (menu == null) return;
            Color bg = SurfaceColor(mode);
            if (bg.A == 0) return;
            var res = menu.Resources;
            res["MenuBg"] = Solid(bg);
            Color bd = BorderColor(mode);
            res["MenuBorder"] = Solid(bd.A == 0 ? bg : bd);
            res["MenuHover"] = Solid(MenuHoverColor(mode));
            res["MenuSeparator"] = Solid(MenuSeparatorColor(mode));
        }

        private static SolidColorBrush Solid(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static Color Blend(Color a, Color b, double t)
        {
            return Color.FromArgb(
                (byte)Math.Round(a.A + (b.A - a.A) * t),
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// <summary>从当前激活的主题字典取颜色；实色直接取，渐变（极光）取中点插值色。</summary>
        private static Color Resolve(string key)
        {
            Application app = Application.Current;
            if (app == null) return Colors.Transparent;
            try
            {
                var brush = app.TryFindResource(key) as Brush;
                if (brush == null) return Colors.Transparent;
                var sb = brush as SolidColorBrush;
                if (sb != null) return sb.Color;
                var gb = brush as GradientBrush;
                if (gb == null || gb.GradientStops.Count == 0) return Colors.Transparent;
                return MidColor(gb.GradientStops);
            }
            catch (Exception) { return Colors.Transparent; }
        }

        private static Color MidColor(GradientStopCollection stops)
        {
            if (stops.Count == 1) return stops[0].Color;
            double t = 0.5;
            // 找到夹住 t 的两个停靠点线性插值
            GradientStop lo = stops[0], hi = stops[stops.Count - 1];
            for (int i = 0; i < stops.Count - 1; i++)
            {
                if (stops[i].Offset <= t && t <= stops[i + 1].Offset) { lo = stops[i]; hi = stops[i + 1]; break; }
            }
            double span = hi.Offset - lo.Offset;
            double k = span <= 0.0001 ? 0.5 : (t - lo.Offset) / span;
            return Blend(lo.Color, hi.Color, k);
        }

        /// <summary>
        /// 主题预览圆点：直接取该主题面板的「底 + 包边」两个键（PanelTheme&lt;X&gt;Bg / Border），
        /// 所以圆点上看到的颜色就是切过去之后整窗的颜色，浅色 / 深色字典各自一套自动跟随；
        /// 极光的底与包边本来就是渐变画刷，圆点同样填渐变。不持有任何自建画刷。
        /// </summary>
        public static Border BuildDot(string mode, double size)
        {
            string prefix = Prefix(mode);
            var dot = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size / 2.0),
                BorderThickness = new Thickness(1.5),
                IsHitTestVisible = false
            };
            dot.SetResourceReference(Border.BackgroundProperty, prefix + "Bg");
            dot.SetResourceReference(Border.BorderBrushProperty, prefix + "Border");
            return dot;
        }
    }
}
