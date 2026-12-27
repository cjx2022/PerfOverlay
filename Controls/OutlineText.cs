using System;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace PerfOverlay.Controls
{
    /// <summary>
    /// 带真正描边的文字元素。
    ///
    /// 为什么不用 TextBlock + DropShadowEffect：阴影是高斯模糊，靠字形边缘一层很淡的
    /// 渐隐，遇到接近纯白的背景（实测桌面壁纸区域亮度 0.87）白字对比度只有 1.30:1，
    /// 等于看不见。改成「先把字形轮廓用黑色描一圈、再填白色」之后，字形四周是实心黑，
    /// 对比度直接到 21:1，任何底色上都读得清。
    ///
    /// 实现方式是取 FormattedText.BuildGeometry() 的字形轮廓，先用 Pen 描边（Pen 宽度取
    /// 目标描边宽度的 2 倍，因为 WPF 的描边是以路径为中心向两侧各扩一半），再填色覆盖内侧。
    ///
    /// 代价：形状绘制走灰度抗锯齿，不像 TextBlock 那样有 ClearType 次像素渲染。
    /// 在浮窗这种「压在任意画面上」的场景里，可读性远比次像素锐度重要，所以这样取舍。
    /// </summary>
    public sealed class OutlineText : FrameworkElement
    {
        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register("Text", typeof(string), typeof(OutlineText),
                new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure
                                                | FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty FontSizeProperty =
            DependencyProperty.Register("FontSize", typeof(double), typeof(OutlineText),
                new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure
                                                   | FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty FontWeightProperty =
            DependencyProperty.Register("FontWeight", typeof(FontWeight), typeof(OutlineText),
                new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.AffectsMeasure
                                                                | FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty FillProperty =
            DependencyProperty.Register("Fill", typeof(Brush), typeof(OutlineText),
                new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty OutlineProperty =
            DependencyProperty.Register("Outline", typeof(Brush), typeof(OutlineText),
                new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty OutlineWidthProperty =
            DependencyProperty.Register("OutlineWidth", typeof(double), typeof(OutlineText),
                new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsMeasure
                                                 | FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TextAlignmentProperty =
            DependencyProperty.Register("TextAlignment", typeof(TextAlignment), typeof(OutlineText),
                new FrameworkPropertyMetadata(TextAlignment.Left, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>
        /// 逐字渐变（极光文字色）：非空时按色标给每个字符单独取色（第 i 位取 i/(n-1) 处），
        /// 一字符一色拼成渐变字；为空时走原来的单色 Fill。只影响渲染，不影响测量宽度。
        /// </summary>
        public static readonly DependencyProperty GradientStopsProperty =
            DependencyProperty.Register("GradientStops", typeof(GradientStopCollection), typeof(OutlineText),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>渐变字的整体不透明度系数（1 = 不透明；标签用 0xE6/255）。</summary>
        public static readonly DependencyProperty CharAlphaProperty =
            DependencyProperty.Register("CharAlpha", typeof(double), typeof(OutlineText),
                new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public string Text
        {
            get { return (string)GetValue(TextProperty); }
            set { SetValue(TextProperty, value); }
        }

        public double FontSize
        {
            get { return (double)GetValue(FontSizeProperty); }
            set { SetValue(FontSizeProperty, value); }
        }

        public FontWeight FontWeight
        {
            get { return (FontWeight)GetValue(FontWeightProperty); }
            set { SetValue(FontWeightProperty, value); }
        }

        public Brush Fill
        {
            get { return (Brush)GetValue(FillProperty); }
            set { SetValue(FillProperty, value); }
        }

        public Brush Outline
        {
            get { return (Brush)GetValue(OutlineProperty); }
            set { SetValue(OutlineProperty, value); }
        }

        /// <summary>描边总厚度（向外扩出去的部分是它的一半）。0 = 不描边。</summary>
        public double OutlineWidth
        {
            get { return (double)GetValue(OutlineWidthProperty); }
            set { SetValue(OutlineWidthProperty, value); }
        }

        public TextAlignment TextAlignment
        {
            get { return (TextAlignment)GetValue(TextAlignmentProperty); }
            set { SetValue(TextAlignmentProperty, value); }
        }

        public GradientStopCollection GradientStops
        {
            get { return (GradientStopCollection)GetValue(GradientStopsProperty); }
            set { SetValue(GradientStopsProperty, value); }
        }

        public double CharAlpha
        {
            get { return (double)GetValue(CharAlphaProperty); }
            set { SetValue(CharAlphaProperty, value); }
        }

        // 字体统一从 Services.UiFonts 取，别在这里另写一份字面量：
        // 浮窗的宽高是「先按这个字体量字宽、再定 SizeToContent」算出来的，
        // 一旦这里与界面的 UiFont 不是同一个，浮窗就会按错误的宽度自适应（表现为文字贴边或被裁）。
        private static readonly FontFamily Face = PerfOverlay.Services.UiFonts.Family;

        // FormattedText 的构造要查字体、排版、算字宽，比看上去贵。
        // 每次 UpdateMetrics 都会走「Measure → Render」两遍，文本相同就没必要建两遍，
        // 所以按 (文本, 字号, 字重, DPI) 缓存最近一次的结果。
        private FormattedText _ft;
        private string _ftText;
        private double _ftSize;
        private double _ftPpd;
        private FontWeight _ftWeight;

        // 渐变字用的逐字缓存：每个字符一份 FormattedText + 一支冻结实色刷。
        // 只在 Text / 字号 / 字重 / DPI / 色标 / 透明度 任一变化时重建，其余渲染复用；
        // 只存最近一次，数量等于当前文本字数（几位到十几位），换值即整组替换。
        private FormattedText[] _gcChars;
        private SolidColorBrush[] _gcBrushes;
        private string _gcText;
        private double _gcSize;
        private FontWeight _gcWeight;
        private double _gcPpd;
        private GradientStopCollection _gcStops;
        private double _gcAlpha;

        private static readonly System.Collections.Generic.Dictionary<FontWeight, Typeface> Typefaces
            = new System.Collections.Generic.Dictionary<FontWeight, Typeface>();

        private Pen _pen;
        private Brush _penBrush;
        private double _penWidth = -1;

        private static Typeface TypefaceFor(FontWeight weight)
        {
            Typeface tf;
            if (!Typefaces.TryGetValue(weight, out tf))
            {
                tf = new Typeface(Face, FontStyles.Normal, weight, FontStretches.Normal);
                Typefaces[weight] = tf;
            }
            return tf;
        }

        private Pen PenFor(Brush outline, double width)
        {
            if (_pen != null && ReferenceEquals(_penBrush, outline) && _penWidth == width) return _pen;
            var pen = new Pen(outline, width)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();
            _pen = pen;
            _penBrush = outline;
            _penWidth = width;
            return pen;
        }

        private FormattedText Build(double pixelsPerDip)
        {
            string text = Text ?? "";
            if (_ft != null && _ftText == text && _ftSize == FontSize
                && _ftPpd == pixelsPerDip && _ftWeight == FontWeight)
            {
                return _ft;
            }

            var tf = TypefaceFor(FontWeight);
            _ft = new FormattedText(text,
                                    CultureInfo.CurrentUICulture,
                                    FlowDirection.LeftToRight,
                                    tf, FontSize, Brushes.White, pixelsPerDip);
            _ftText = text;
            _ftSize = FontSize;
            _ftPpd = pixelsPerDip;
            _ftWeight = FontWeight;
            return _ft;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double ppd = 1.0;
            try { ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch (Exception) { }

            var ft = Build(ppd);
            // 描边向外扩 OutlineWidth/2，测量值要把这一圈算进去，否则最后一位会被切
            double pad = Math.Max(0, OutlineWidth);
            return new Size(ft.WidthIncludingTrailingWhitespace + pad, ft.Height + pad);
        }

        protected override void OnRender(DrawingContext dc)
        {
            // 浮窗是 AllowsTransparency 的分层窗口，WPF 只把「脏区」贴到屏幕上。
            // 数值从 N/A 变成 "22%" 时，旧字形轮廓（尤其是描边外扩的那一圈）会有一部分
            // 落在脏区之外，于是屏幕上留下碎块 —— 实测表现为项与项之间凭空出现小方框和斜线，
            // 用 PrintWindow 抓窗口却是干净的（视觉树对、合成结果错）。
            // 显式铺一层透明矩形把整块控件纳入重绘范围，旧像素就会被真正擦掉。
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

            if (string.IsNullOrEmpty(Text)) return;

            double ppd = 1.0;
            try { ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch (Exception) { }

            var ft = Build(ppd);
            double pad = Math.Max(0, OutlineWidth) / 2.0;

            double textW = ft.WidthIncludingTrailingWhitespace;
            double x = pad;
            if (TextAlignment == TextAlignment.Right) x = ActualWidth - textW - pad;
            else if (TextAlignment == TextAlignment.Center) x = (ActualWidth - textW) / 2.0;
            if (x < 0) x = 0;

            var geo = ft.BuildGeometry(new Point(x, pad));
            if (geo == null) return;

            var outline = Outline;
            if (outline != null && OutlineWidth > 0)
            {
                dc.DrawGeometry(outline, PenFor(outline, OutlineWidth), geo);
            }

            // 逐字渐变：描边仍是整段一次画（形状不变），填色按字符逐位取渐变色。
            GradientStopCollection stops = GradientStops;
            if (stops != null && stops.Count > 0)
            {
                EnsureCharCache(ppd);
                if (_gcChars != null)
                {
                    double cx = x;
                    for (int i = 0; i < _gcChars.Length; i++)
                    {
                        var cg = _gcChars[i].BuildGeometry(new Point(cx, pad));
                        if (cg != null) dc.DrawGeometry(_gcBrushes[i], null, cg);
                        cx += _gcChars[i].WidthIncludingTrailingWhitespace;
                    }
                    return;
                }
            }

            if (Fill != null) dc.DrawGeometry(Fill, null, geo);
        }

        /// <summary>
        /// 渐变字缓存：按当前文本逐字建 FormattedText，每字颜色取 PanelTheme.CharColors
        /// （第 i 位 = 色标 t=i/(n-1) 处颜色 × CharAlpha）。缓存键不匹配才重建。
        /// </summary>
        private void EnsureCharCache(double pixelsPerDip)
        {
            string text = Text ?? "";
            GradientStopCollection stops = GradientStops;
            double alpha = CharAlpha;
            if (_gcChars != null && _gcText == text && _gcSize == FontSize
                && _gcWeight == FontWeight && _gcPpd == pixelsPerDip
                && ReferenceEquals(_gcStops, stops) && _gcAlpha == alpha)
                return;

            int n = text.Length;
            var chars = new FormattedText[n];
            var brushes = new SolidColorBrush[n];
            var tf = TypefaceFor(FontWeight);
            Color[] cols = PerfOverlay.Views.PanelTheme.CharColors(text, stops, alpha);
            for (int i = 0; i < n; i++)
            {
                chars[i] = new FormattedText(text.Substring(i, 1), CultureInfo.CurrentUICulture,
                                             FlowDirection.LeftToRight, tf, FontSize, Brushes.White, pixelsPerDip);
                Color c = cols != null && i < cols.Length ? cols[i] : Colors.White;
                var b = new SolidColorBrush(c);
                b.Freeze();
                brushes[i] = b;
            }
            _gcChars = chars;
            _gcBrushes = brushes;
            _gcText = text;
            _gcSize = FontSize;
            _gcWeight = FontWeight;
            _gcPpd = pixelsPerDip;
            _gcStops = stops;
            _gcAlpha = alpha;
        }

        /// <summary>
        /// 诊断用：当前渐变字每个字符实际用的颜色（#AARRGGBB 列表）；单色模式返回空数组。
        /// 与渲染走同一套 PanelTheme.CharColors，不另算一份。
        /// </summary>
        public string[] CharColorsForAudit()
        {
            if (GradientStops == null || GradientStops.Count == 0) return new string[0];
            Color[] cols = PerfOverlay.Views.PanelTheme.CharColors(Text ?? "", GradientStops, CharAlpha);
            if (cols == null) return new string[0];
            var res = new string[cols.Length];
            for (int i = 0; i < cols.Length; i++)
                res[i] = "#" + cols[i].A.ToString("X2") + cols[i].R.ToString("X2")
                             + cols[i].G.ToString("X2") + cols[i].B.ToString("X2");
            return res;
        }
    }
}
