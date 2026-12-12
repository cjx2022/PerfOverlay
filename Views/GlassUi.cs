using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 玻璃质感试验版的纯 UI 工具层：程序化高斯模糊背景、圆角裁切、
    /// 内高光、克制进场动效。只作用于「有实体底」的界面——设置面板与两类右键菜单。
    /// 性能浮窗永远是裸描边字，本类不碰它。
    ///
    /// 背景方案（第二代：自绘光晕，不再抓屏/透视桌面）：
    ///   窗口背景是一张「程序化生成的抽象光晕底图」——几团不同色的柔光 + 高斯模糊，
    ///   一次生成、随窗口尺寸重画。它属于窗口自己的内容，窗口移动时自然跟着走，
    ///   不会像抓屏方案那样「背景定格成截图」；也不依赖 DWM 系统材质（WPF 拿不到）。
    ///   卡片、按钮、菜单则是半透明底 + 顶部内高光 + 1px 描边 + 柔和投影 —— 玻璃质感。
    ///   早期抓背后屏幕 + DWM 系统材质两代方案均已弃用（不跟随 / 在 WPF 上不生效）。
    ///
    /// 启用方式（任一即可，仅 UI，不改采样/配置/服务）：
    ///   · 运行名含 "glass-ui" 的 exe（交付的测试版直接双击就生效）
    ///   · 命令行 --glass-ui
    ///   · 环境变量 PERFOVERLAY_GLASS_UI=1
    /// </summary>
    internal static class GlassUi
    {
        public static readonly bool Enabled;

        static GlassUi()
        {
            bool byName = false, byArg = false, byEnv = false, diagnosticSwitch = false;
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                if (args.Length > 0)
                    byName = Path.GetFileNameWithoutExtension(args[0])
                        .IndexOf("glass-ui", StringComparison.OrdinalIgnoreCase) >= 0;

                // 只有「会 new 浮窗量几何」的自检探针才关掉试验 UI。绝不能写成
                // 「任何 -- 开关」：自动提权会注入 --startup --takeover
                // --elevated-attempt --manual，那样双击 glass-ui.exe 反而被关掉。
                // 清单与 App.IsDiagnosticRun / IsWindowlessProbe 对齐。
                string[] probes =
                {
                    "--selftest", "--measure", "--measure-settings", "--screen-audit",
                    "--shot", "--live-shot", "--readme-shot", "--menu-shot",
                    "--window-audit", "--theme-probe", "--align", "--tray-menu",
                    "--tray-icon-test", "--hotkey-test", "--latency-test",
                    "--temp-probe", "--gpu-probe", "--lhm-probe", "--pm-cols", "--replay",
                    "--drag-live", "--about", "--updated-geom", "--update-probe",
                    "--update-download-test", "--update-apply-test", "--repoint-probe",
                    "--shortcut-probe", "--clean-etw", "--clean-etw-system",
                    "--handle-cycle", "--handle-probe"
                };
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--glass-ui", StringComparison.OrdinalIgnoreCase)) byArg = true;
                    else if (Array.IndexOf(probes, a) >= 0) diagnosticSwitch = true;
                }
            }
            catch (Exception) { }
            try
            {
                byEnv = string.Equals(Environment.GetEnvironmentVariable("PERFOVERLAY_GLASS_UI"),
                    "1", StringComparison.Ordinal);
            }
            catch (Exception) { }

            // --glass-ui 显式优先；探针跑开发版 exe，本就不会误开，清单只防
            // 「拿 glass-ui.exe 跑 --selftest」这类少见情况。
            Enabled = byArg || (!diagnosticSwitch && (byName || byEnv));
        }

        public static bool IsDark
        {
            get { return ThemeManager.IsDark; }
        }

        public static Color ResourceColor(string key)
        {
            var b = Application.Current != null ? Application.Current.TryFindResource(key) as SolidColorBrush : null;
            return b == null ? Colors.Transparent : b.Color;
        }

        /// <summary>降级用的半透明底色：自绘磨砂不可用时的兜底。</summary>
        public static Color GlassFill(bool panel = true)
        {
            Color c = ResourceColor("GlassCardFillColor");
            if (c.A == 0)
                c = IsDark ? Color.FromArgb(0xE0, 0x16, 0x1D, 0x26)
                           : Color.FromArgb(0xE0, 0xF7, 0xFA, 0xFF);
            byte a = panel ? (byte)0xE0 : (byte)0x70;
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        /// <summary>
        /// DWM 实时 Acrylic 下窗口底色：必须很透才能让系统合成器的模糊透出来。
        /// 卡片自身另有半透明底保证文字对比度，所以这里 alpha 刻意压低。
        /// </summary>
        public static Color GlassFillDwm()
        {
            Color c = ResourceColor("GlassCardFillColor");
            if (c.A == 0)
                c = IsDark ? Color.FromArgb(0xFF, 0x16, 0x1D, 0x26)
                           : Color.FromArgb(0xFF, 0xF7, 0xFA, 0xFF);
            return Color.FromArgb(IsDark ? (byte)0x30 : (byte)0x26, c.R, c.G, c.B);
        }

        // ---------------- 程序化高斯模糊光晕背景（不抓屏，跟随窗口） ----------------
        //
        // 这是第二代背景方案的 core：一张由代码画出来、再整体高斯模糊的抽象底图。
        // 它必须由窗口自己 render（RenderTargetBitmap），所以是窗口内容的一部分，
        // 移动/缩放窗口时天然跟随，绝不出现「背景是截图、不随窗口动」的问题。
        // 配色走主题 token：深浅两套各有几团柔光，模糊后就是玻璃下面那层朦胧色。

        /// <summary>画一张 size 大小的高斯模糊光晕底图，随窗口尺寸生成。失败返回 null。</summary>
        public static ImageBrush CreateAuroraBrush(double width, double height)
        {
            try
            {
                int w = (int)Math.Max(1, Math.Round(width));
                int h = (int)Math.Max(1, Math.Round(height));
                if (w > 4096 || h > 4096) return null;

                // 底层实色：主题页底色，保证文字压在上面仍有可读对比
                Color baseCol = IsDark
                    ? Color.FromArgb(0xFF, 0x0E, 0x13, 0x1A)
                    : Color.FromArgb(0xFF, 0xF3, 0xF8, 0xFE);

                // 几团柔光的位置（相对 0..1）与颜色。深浅用不同明度的同色系，
                // 让冷暖在角落分布，模糊后像玻璃后面的光斑，而不是规则渐变。
                System.Func<double, double, double, double, Color, System.Windows.Shapes.Ellipse> makeBlob =
                    (cx, cy, rx, ry, col) => new System.Windows.Shapes.Ellipse
                    {
                        Width = w * rx,
                        Height = h * ry,
                        Fill = new RadialGradientBrush(col,
                            Color.FromArgb(0x00, col.R, col.G, col.B)),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(w * (cx - rx / 2.0), h * (cy - ry / 2.0), 0, 0)
                    };

                Blob[] blobs = IsDark
                    ? new[]
                      {
                          new Blob(0.10, 0.05, 0.55, 0.60, Color.FromArgb(0x66, 0x2C, 0x6B, 0xF0)),
                          new Blob(0.72, 0.00, 0.50, 0.55, Color.FromArgb(0x4D, 0x00, 0xC8, 0xB6)),
                          new Blob(0.40, 0.62, 0.60, 0.60, Color.FromArgb(0x3D, 0x7B, 0x4F, 0xF0)),
                          new Blob(0.88, 0.70, 0.45, 0.50, Color.FromArgb(0x33, 0xE8, 0x6A, 0x9C))
                      }
                    : new[]
                      {
                          new Blob(0.08, 0.00, 0.55, 0.62, Color.FromArgb(0x7A, 0x8F, 0xC4, 0xFF)),
                          new Blob(0.70, 0.02, 0.50, 0.55, Color.FromArgb(0x5C, 0x8E, 0xE8, 0xE0)),
                          new Blob(0.42, 0.60, 0.60, 0.62, Color.FromArgb(0x54, 0xB9, 0xA8, 0xFF)),
                          new Blob(0.90, 0.72, 0.45, 0.50, Color.FromArgb(0x44, 0xF2, 0xB6, 0xD8))
                      };

                var host = new Grid { Width = w, Height = h, Background = new SolidColorBrush(baseCol) };
                foreach (var b in blobs)
                {
                    var el = makeBlob(b.Cx, b.Cy, b.Rx, b.Ry, b.Color);
                    ((RadialGradientBrush)el.Fill).GradientOrigin = new Point(0.5, 0.5);
                    host.Children.Add(el);
                }

                // 整体高斯模糊：把离散的柔光糊成连续朦胧色。半径随窗口短边缩放，
                // 大窗口也不会显得「糊得不够」；上限 90 防止大窗口渲染过慢。
                double radius = Math.Max(36, Math.Min(90, Math.Min(w, h) * 0.16));
                host.Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian };
                host.Measure(new Size(w, h));
                host.Arrange(new Rect(0, 0, w, h));
                host.UpdateLayout();

                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(host);
                return new ImageBrush(rtb) { Stretch = Stretch.Fill };
            }
            catch (Exception) { return null; }
        }

        private sealed class Blob
        {
            public double Cx, Cy, Rx, Ry;
            public Color Color;
            public Blob(double cx, double cy, double rx, double ry, Color color)
            {
                Cx = cx; Cy = cy; Rx = rx; Ry = ry; Color = color;
            }
        }

        // ---------------- 自绘磨砂：定时抓背后屏幕 + 高斯模糊（动态跟随） ----------------
        //
        // 试过 Win11 的 DWMWA_SYSTEMBACKDROP_TYPE=Acrylic（系统合成器实时绘制），
        // 但在本项目的 WPF 无边框窗口上实测不跟随、也不透出 —— 弃用。
        // 改为应用侧定时抓屏：每 ~90ms 隐藏窗口抓它背后的画面 → 高斯模糊 → 更新背景刷，
        // 窗口移动/尺寸变化时立即重抓。这样在任意 WPF 窗口上都确定生效、肉眼可见跟随。

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeMethods.RECT rect);

        /// <summary>抓屏清空区域后恢复面板圆角（与 ApplyRoundRegion 的 14 DIP 一致）。</summary>
        private static void RestorePanelRegion(IntPtr hwnd)
        {
            try
            {
                NativeMethods.RECT r;
                if (!GetWindowRect(hwnd, out r)) return;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w <= 0 || h <= 0) return;
                double scale = 1.0;
                try { scale = NativeMethods.GetDpiForWindow(hwnd) / 96.0; } catch (Exception) { }
                int radius = (int)Math.Round(14 * Math.Max(1.0, scale));
                if (radius > Math.Min(w, h) / 2) radius = (int)Math.Round(Math.Min(w, h) / 2.0);
                IntPtr region = CreateRoundRectRgn(0, 0, w, h, radius, radius);
                if (region != IntPtr.Zero) SetWindowRgn(hwnd, region, true); // 成功则系统接管句柄
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 动态磨砂的抓屏入口。隐藏只覆盖 CopyFromScreen 那几毫秒，随即恢复显示，
        /// 模糊计算在窗口已恢复之后进行 —— 定时调用即可跟随窗口与背后内容变化。
        /// </summary>
        public static ImageBrush CaptureFrostLive(IntPtr hwnd, double radius = 22)
        {
            return CaptureFrost(hwnd, radius);
        }

        /// <summary>
        /// 抓窗口矩形「背后」的屏幕像素，四周多抓 2*radius 供模糊采样，
        /// 高斯模糊后裁回原尺寸。返回可直接当 Background 的 ImageBrush。
        /// 失败返回 null，调用方降级到半透明纯色兜底。
        /// </summary>
        public static ImageBrush CaptureFrost(IntPtr hwnd, double radius = 22)
        {
            if (hwnd == IntPtr.Zero) return null;
            try
            {
                NativeMethods.RECT r;
                if (!GetWindowRect(hwnd, out r)) return null;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;

                int rad = (int)Math.Max(1, Math.Round(radius));
                int pad = rad * 2;
                int cw = w + pad * 2, ch = h + pad * 2;

                // 临时把窗口可见区域清空再抓 —— 否则抓到的是窗口本身，不是背后内容。
                // 用空 Region 而不是 ShowWindow(SW_HIDE)：窗口保持 WS_VISIBLE，
                // 不会触发 IsVisibleChanged / 失焦 / Z 序变化，定时重抓也不闪。
                IntPtr empty = CreateRectRgn(0, 0, 0, 0);
                System.Drawing.Bitmap bmp = null;
                try
                {
                    if (empty != IntPtr.Zero) SetWindowRgn(hwnd, empty, false);
                    // 让 DWM 立刻应用空区域，否则 CopyFromScreen 可能仍抓到旧帧。
                    System.Threading.Thread.Sleep(2);
                    bmp = new System.Drawing.Bitmap(cw, ch,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(r.Left - pad, r.Top - pad, 0, 0,
                            new System.Drawing.Size(cw, ch),
                            System.Drawing.CopyPixelOperation.SourceCopy);
                    }
                }
                finally
                {
                    // 恢复圆角窗口区域（面板原本就是圆角裁切）。
                    RestorePanelRegion(hwnd);
                }
                if (bmp == null) return null;

                IntPtr hbmp = bmp.GetHbitmap();
                BitmapSource raw;
                try
                {
                    raw = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero,
                        Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                }
                finally
                {
                    DeleteObject(hbmp);
                    bmp.Dispose();
                }

                // WPF 自带的 Gaussian Blur：把它渲染到 RenderTargetBitmap 就成了真实模糊像素。
                var img = new Image { Source = raw, Width = cw, Height = ch, Stretch = Stretch.Fill };
                var host = new Grid { Width = cw, Height = ch, Background = Brushes.Transparent };
                host.Children.Add(img);
                host.Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian };
                host.Measure(new Size(cw, ch));
                host.Arrange(new Rect(0, 0, cw, ch));
                host.UpdateLayout();

                var rtb = new RenderTargetBitmap(cw, ch, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(host);
                // 裁掉四周供采样用的余量，取正中间原窗口大小的模糊图。
                var cropped = new CroppedBitmap(rtb, new Int32Rect(pad, pad, w, h));
                return new ImageBrush(cropped) { Stretch = Stretch.Fill };
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 把可视树里实色刷（标题栏、卡片、小块底色）改成半透明，
        /// 让下面的磨砂底透出来 —— 这一步是「看得见磨砂」的关键，
        /// 否则实色卡片会把模糊背景全盖住。
        /// </summary>
        public static void MakeTranslucent(DependencyObject root, byte alpha)
        {
            if (root == null) return;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                var be = c as Border;
                if (be != null)
                {
                    var sb = be.Background as SolidColorBrush;
                    if (sb != null && sb.Color.A == 255)
                    {
                        var col = sb.Color;
                        col.A = alpha;
                        be.Background = new SolidColorBrush(col);
                    }
                }
                var ctl = c as Control;
                if (ctl != null)
                {
                    var sb = ctl.Background as SolidColorBrush;
                    if (sb != null && sb.Color.A == 255)
                    {
                        var col = sb.Color;
                        col.A = alpha;
                        ctl.Background = new SolidColorBrush(col);
                    }
                }
                MakeTranslucent(c, alpha);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out System.Drawing.Point pt);

        /// <summary>抓光标周围一块屏幕、高斯模糊，返回 WPF ImageBrush（浮窗右键菜单背板）。</summary>
        public static ImageBrush CaptureFrostAtCursor(int w, int h, double radius = 16)
        {
            var bmp = CaptureFrostBitmapAtCursor(w, h, radius);
            if (bmp == null) return null;
            try
            {
                IntPtr hbmp = bmp.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero,
                        Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    return new ImageBrush(src) { Stretch = Stretch.Fill };
                }
                finally { DeleteObject(hbmp); }
            }
            catch (Exception) { return null; }
            finally { bmp.Dispose(); }
        }

        /// <summary>抓光标周围屏幕、模糊，返回 GDI+ Bitmap（托盘菜单 renderer 用）。</summary>
        public static System.Drawing.Bitmap CaptureFrostBitmapAtCursor(int w, int h, double radius = 16)
        {
            try
            {
                System.Drawing.Point pt;
                if (!GetCursorPos(out pt)) return null;
                return CaptureFrostBitmap(pt.X - w / 2, pt.Y - h / 2, w, h, radius);
            }
            catch (Exception) { return null; }
        }

        private static System.Drawing.Bitmap CaptureFrostBitmap(int x, int y, int w, int h, double radius)
        {
            try
            {
                if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
                int rad = (int)Math.Max(1, Math.Round(radius));
                int pad = rad * 2;
                int cw = w + pad * 2, ch = h + pad * 2;
                using (var bmp = new System.Drawing.Bitmap(cw, ch,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                        g.CopyFromScreen(x - pad, y - pad, 0, 0,
                            new System.Drawing.Size(cw, ch),
                            System.Drawing.CopyPixelOperation.SourceCopy);
                    IntPtr hbmp = bmp.GetHbitmap();
                    BitmapSource raw;
                    try
                    {
                        raw = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero,
                            Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    }
                    finally { DeleteObject(hbmp); }

                    var img = new Image { Source = raw, Width = cw, Height = ch, Stretch = Stretch.Fill };
                    var host = new Grid { Width = cw, Height = ch, Background = Brushes.Transparent };
                    host.Children.Add(img);
                    host.Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian };
                    host.Measure(new Size(cw, ch));
                    host.Arrange(new Rect(0, 0, cw, ch));
                    host.UpdateLayout();
                    var rtb = new RenderTargetBitmap(cw, ch, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(host);
                    var cropped = new CroppedBitmap(rtb, new Int32Rect(pad, pad, w, h));
                    // CroppedBitmap → BitmapSource copy → GDI+
                    var copy = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                    var host2 = new Grid { Width = w, Height = h };
                    host2.Children.Add(new Image { Source = cropped, Width = w, Height = h, Stretch = Stretch.Fill });
                    host2.Measure(new Size(w, h)); host2.Arrange(new Rect(0, 0, w, h)); host2.UpdateLayout();
                    copy.Render(host2);
                    int stride = w * 4;
                    var px = new byte[stride * h];
                    copy.CopyPixels(px, stride, 0);
                    var result = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var data = result.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                        System.Drawing.Imaging.ImageLockMode.WriteOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        for (int row = 0; row < h; row++)
                            Marshal.Copy(px, row * stride, IntPtr.Add(data.Scan0, row * data.Stride), stride);
                    }
                    finally { result.UnlockBits(data); }
                    return result;
                }
            }
            catch (Exception) { return null; }
        }

        // ---------------- 圆角：窗口区域裁切 ----------------

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

        /// <summary>把顶层窗口裁成圆角。radiusDip 传 0 时按短边取胶囊形。</summary>
        public static void ApplyRoundRegion(IntPtr hwnd, double radiusDip)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                NativeMethods.RECT r;
                if (!GetWindowRect(hwnd, out r)) return;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w <= 0 || h <= 0) return;
                double scale = 1.0;
                try { scale = NativeMethods.GetDpiForWindow(hwnd) / 96.0; } catch (Exception) { }
                int radius = radiusDip > 0
                    ? (int)Math.Round(radiusDip * Math.Max(1.0, scale))
                    : (int)Math.Round(Math.Min(w, h) / 2.0);
                if (radius > Math.Min(w, h) / 2) radius = (int)Math.Round(Math.Min(w, h) / 2.0);
                IntPtr region = CreateRoundRectRgn(0, 0, w, h, radius, radius);
                if (region != IntPtr.Zero && SetWindowRgn(hwnd, region, true) == 0)
                    DeleteObject(region);
            }
            catch (Exception) { }
        }

        // ---------------- 克制的进场动效 ----------------

        /// <summary>淡入 + 轻微放大到位（默认 0.97→1 / 160ms / CubicEase）。</summary>
        public static void PlayEnter(FrameworkElement el, double fromScale = 0.97, int ms = 160)
        {
            if (el == null) return;
            try
            {
                var sb = new Storyboard();

                var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, el);
                Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));
                sb.Children.Add(fade);

                if (fromScale < 1)
                {
                    var st = el.RenderTransform as ScaleTransform;
                    if (st == null)
                    {
                        st = new ScaleTransform(1, 1, 0.5, 0.5);
                        el.RenderTransform = st;
                    }
                    var sx = new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(ms))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    Storyboard.SetTarget(sx, el);
                    Storyboard.SetTargetProperty(sx,
                        new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));
                    sb.Children.Add(sx);
                    var sy = new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(ms))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    Storyboard.SetTarget(sy, el);
                    Storyboard.SetTargetProperty(sy,
                        new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));
                    sb.Children.Add(sy);
                }

                sb.Begin(el, true);
            }
            catch (Exception) { }
        }

        /// <summary>离屏渲染（探针/配图）用：跳过动画直接定格终态，避免 alpha 抓在中间帧。</summary>
        public static void SettleVisible(FrameworkElement el)
        {
            if (el == null) return;
            el.Opacity = 1;
            var st = el.RenderTransform as ScaleTransform;
            if (st != null) { st.ScaleX = 1; st.ScaleY = 1; }
        }
    }
}
