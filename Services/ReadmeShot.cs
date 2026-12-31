using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PerfOverlay.Views;
using Drawing2D = System.Drawing.Drawing2D;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;
using Pen = System.Drawing.Pen;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace PerfOverlay.Services
{
    /// <summary>
    /// README 配图生成：把「控制面板」「深色背景上的浮窗」「浅色背景上的浮窗」离屏渲染并合成一张。
    ///
    /// 为什么不用屏幕截图：截屏要求窗口真的显示出来，会抢焦点、会闪一下，
    /// 而且浮窗压在壁纸上时底色不可控（壁纸亮度随时变）。
    /// 这里用 RenderTargetBitmap 直接渲染视觉树得到带 alpha 的位图，再自己铺底色 ——
    /// 颜色固定、可复现、随时能重出。
    ///
    /// 窗口仍然 Show（WPF 的布局/DPI 依赖真实 Hwnd），但整个过程 Opacity=0，
    /// 屏幕上不会出现任何东西。
    /// </summary>
    public static class ReadmeShot
    {
        private const int Scale = 2;                 // 2x 渲染，README 里缩放后依然清晰

        /// <summary>
        /// 诊断开关：出图时把温度感叹号点亮。真实运行里它只在「组件没装」时出现，
        /// 本机装过驱动就永远是 Collapsed —— 想看一眼间距只能强制点亮。
        /// </summary>
        public static bool ForceWarn;
        private static readonly Color DarkBackdrop = Color.FromArgb(0x14, 0x18, 0x1E);
        private static readonly Color LightBackdrop = Color.FromArgb(0xF2, 0xF5, 0xF9);
        private static readonly Color CanvasBackdrop = Color.FromArgb(0xFF, 0xFF, 0xFF);

        public static string Compose(string outDir)
        {
            if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);

            // 配图固定浅色打头：README 的图必须可复现，不能因为生成图的那台机器
            // 设了深色主题就换一套配色。深色面板另外单独出一张 console-dark.png。
            //
            // 浮窗只需要一张：深浅底上压的是同一张图（浮窗文字颜色由配置决定，跟主题无关）。
            string prev = ThemeManager.Effective;
            try
            {
                using (var ov = RenderOverlay())
                using (var panel = RenderPanel(ThemeManager.Light))
                {
                    var hero = ComposeHero(panel, ov);
                    string heroPath = Path.Combine(outDir, "screenshot.png");
                    hero.Save(heroPath, ImageFormat.Png);
                    hero.Dispose();

                    // 顺带输出几张单独的图，README 里可以按需引用
                    Save(ov, Path.Combine(outDir, "overlay-dark.png"), DarkBackdrop);
                    Save(ov, Path.Combine(outDir, "overlay-light.png"), LightBackdrop);
                    Save(panel, Path.Combine(outDir, "console.png"), CanvasBackdrop);

                    using (var darkPanel = RenderPanel(ThemeManager.Dark))
                        Save(darkPanel, Path.Combine(outDir, "console-dark.png"), DarkBackdrop);

                    // 单出改名小窗：三枚按钮是代码写的，不走 XAML 预览，
                    // 只有把它单独渲染出来才能确认它不是系统灰方块。
                    using (var namePopup = RenderNamePopup())
                        Save(namePopup, Path.Combine(outDir, "name-popup.png"), CanvasBackdrop);

                    return heroPath;
                }
            }
            finally
            {
                ThemeManager.Apply(prev);
            }
        }

        // ------------------------------------------------------------------

        /// <summary>
        /// 截图前让 WPF 把动画跑完。开关滑块的 IsChecked 动画是 180ms，
        /// Show + UpdateLayout 之后立刻 Snap 会抓到滑块停在轨道中间的半成品；
        /// 靠"再跑一次"或肉眼看不出，必须显式等一小会儿并持续泵 dispatcher。
        /// </summary>
        private static void Settle(int ms)
        {
            var until = System.DateTime.UtcNow.AddMilliseconds(ms);
            while (System.DateTime.UtcNow < until)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    new System.Action(() => frame.Continue = false),
                    System.Windows.Threading.DispatcherPriority.Background);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
        }

        // ------------------------------------------------------------------

        /// <summary>
        /// 浮窗：九项指标全开（配图要展示全部能力）、中等字号、默认白字带描边，填一组示例数值。
        /// </summary>
        private static Bitmap RenderOverlay()
        {
            return RenderOverlayWith(OverlaySettings());
        }

        /// <summary>诊断出图：按给定配置开一张离屏浮窗，填同一组示例数值后截图。</summary>
        private static Bitmap RenderOverlayWith(AppSettings s)
        {
            var w = new OverlayWindow();
            w.ApplySettings(s, true);
            w.Opacity = 0;              // 必须在 Show 之前置 0，否则窗口会闪一下
            w.Show();
            w.UpdateLayout();
            Settle(320);

            // 波动线要攒一段历史才画得出来：只填一次读数时线是空的（窗口底部会空一条），
            // 这里先灌满 5 分钟窗口（默认 0.5s 一格 = 600 点，≈ 最近 300 秒），再压上最终示例读数。
            for (int i = 0; i < 600; i++)
            {
                w.UpdateMetrics(OverlayWaveSnapshot(i));
                w.UpdateLayout();
            }

            // 用真实观感的示例数值，比一排 N/A 更能说明这是什么东西
            w.UpdateMetrics(SampleSnapshot());

            w.UpdateLayout();           // 数值位数变了，宽度要重排
            var bmp = Snap(w.Content as Visual);
            w.Close();
            return bmp;
        }

        /// <summary>
        /// 配图用的历史波形：以 <see cref="SampleSnapshot"/> 的值为中心叠几组不同相位的正弦，
        /// 让每个指标的波动线都有可见起伏。确定性 —— 每次出图完全一致。
        /// </summary>
        private static MetricsSnapshot OverlayWaveSnapshot(int i)
        {
            double t = i;
            double fps = 144 + 6.0 * Math.Sin(t * 0.55) + 3.0 * Math.Sin(t * 1.7 + 0.6);
            double low = 118 + 8.0 * Math.Sin(t * 0.61 + 0.9) + 4.0 * Math.Sin(t * 2.2);
            double ft = 6.9 + 1.2 * Math.Sin(t * 0.8 + 0.3);
            double cpu = 23 + 9.0 * Math.Sin(t * 0.42) + 4.0 * Math.Sin(t * 1.45 + 1.2);
            double mem = 61 + 2.2 * Math.Sin(t * 0.35 + 0.4) + 1.0 * Math.Sin(t * 1.1);
            double vram = 42 + 4.0 * Math.Sin(t * 0.5 + 0.3);
            double gpu = 87 + 5.0 * Math.Sin(t * 0.47 + 0.8);
            double ct = 62 + 3.0 * Math.Sin(t * 0.3);
            double gt = 71 + 4.0 * Math.Sin(t * 0.33 + 1.0);
            double cf = 3.949 + 0.18 * Math.Sin(t * 0.6 + 0.5);
            double top = 87 + 4.0 * Math.Sin(t * 0.5 + 0.2);

            const ulong memTotal = 16UL << 30;
            const ulong vramBudget = 8UL << 30;
            return new MetricsSnapshot
            {
                CpuOk = true, CpuPercent = cpu,
                MemoryPercent = mem,
                MemoryUsed = (ulong)(memTotal * mem / 100.0), MemoryTotal = memTotal,
                FpsOk = true, Fps = fps, LowFps = low, TargetProcess = "game",
                VramOk = true, VramPercent = vram,
                VramUsed = (ulong)(vramBudget * vram / 100.0), VramBudget = vramBudget,
                GpuOk = true, GpuPercent = gpu,
                TempCpuOk = true, TempCpuC = ct,
                TempGpuOk = true, TempGpuC = gt,
                CpuFreqOk = true, CpuFreqMhz = cf * 1000.0, CpuFreqBaseMhz = 3501,
                CpuFreqPerfPct = cf / 3.501 * 100.0,
                CorePeakOk = true, CorePeakPercent = top, CorePeakIndex = 3,
                CorePeakTotalPercent = 42, CorePeakCount = 12,
                FrameTimeOk = true, FrameTimeMs = ft, FrameTimeP95Ms = ft * 1.35, FrameTimeSamples = 144,
                ClockText = "21:47"
            };
        }

        /// <summary>配图 / 探针共用的示例读数（离屏构造，不依赖真机）。</summary>
        private static MetricsSnapshot SampleSnapshot()
        {
            return new MetricsSnapshot
            {
                CpuOk = true, CpuPercent = 23,
                MemoryPercent = 61, MemoryUsed = 10UL << 30, MemoryTotal = 16UL << 30,
                FpsOk = true, Fps = 144, LowFps = 118, FrameCount = 1440, TargetProcess = "game",
                VramOk = true, VramPercent = 42, VramUsed = 3UL << 30, VramBudget = 8UL << 30,
                GpuOk = true, GpuPercent = 87,
                TempCpuOk = true, TempCpuC = 62,
                TempGpuOk = true, TempGpuC = 71,
                CpuFreqOk = true, CpuFreqMhz = 3949, CpuFreqBaseMhz = 3501, CpuFreqPerfPct = 112.8,
                CorePeakOk = true, CorePeakPercent = 87, CorePeakIndex = 3, CorePeakTotalPercent = 42, CorePeakCount = 12,
                FrameTimeOk = true, FrameTimeMs = 6.9, FrameTimeP95Ms = 9.4, FrameTimeSamples = 144,
                // 时间项：不填就会显示 N/A（真机路径由 MonitorHost 每拍写入，配图是离屏构造的）。
                // 固定值而不是 DateTime.Now，配图要可复现、不带"生成时刻"这种一次性信息。
                ClockText = "21:47"
            };
        }

        /// <summary>
        /// 配图用的浮窗设置：十项指标全开、中等字号、默认白字带描边。
        /// 同 RenderPanel：不读本机配置，保证图可复现、不带个人痕迹。
        /// </summary>
        private static AppSettings OverlaySettings()
        {
            return new AppSettings
            {
                ShowCpu = true, ShowMemory = true, ShowFps = true, ShowLowFps = true, ShowVram = true,
                ShowClock = true, ShowGpu = true, ShowCpuTemp = true, ShowGpuTemp = true,
                ShowCpuFreq = true, ShowCorePeak = true,
                SizeMode = "M",
                TextColor = "#FFFFFF",
                ShowLabels = true,
                ShowOutline = true,
                ShowFrameTime = true,        // v1 的完整指标集：帧时也在图上
                Opacity = 1.0,
                OffsetX = 0,
                OffsetY = 0,
                Hotkey = "",
                FirstRunDone = true
            };
        }

        /// <summary>控制面板：与用户实际打开时完全一样的视觉树（显示项全开，配图才看得出两列布局）。</summary>
        private static Bitmap RenderPanel()
        {
            return RenderPanel(ThemeManager.Light);
        }

        private static Bitmap RenderPanel(string theme)
        {
            string prev = ThemeManager.Effective;
            ThemeManager.Apply(theme);
            try
            {
                return RenderPanelCore(theme);
            }
            finally
            {
                ThemeManager.Apply(prev);
            }
        }

        private static Bitmap RenderPanelCore(string theme)
        {
            // 顺序不能改：ApplyShotState 必须在 Show 之前，否则两处文案是窗口已经排完版
            // 之后再改的，出图会跟历史配图差半个像素（看着一样，sha 不一样）。
            var w = new SettingsWindow();
            w.Bind(PanelSettings(theme));
            w.ApplyShotState(false);   // 自启关、帧采集显示正常态：图可复现且不带本机状态
            if (ForceWarn) w.ForceTempWarn();   // 诊断出图：把感叹号点亮再拍
            w.ShowActivated = false;
            w.Opacity = 0;
            w.MoveOffscreen();
            w.Show();
            w.UpdateLayout();
            Settle(320);               // 等开关滑块走完 180ms 动画，再补一次布局
            w.UpdateLayout();

            var bmp = Snap(w.Content as Visual);
            w.CloseForShutdown();
            return bmp;
        }

        /// <summary>
        /// 配图用的面板设置。必须可复现、且不带任何本机痕迹：刻意从 new AppSettings() 起，
        /// 不读 SettingsStore —— 否则用户的热键（如 Ctrl+F）、开机自启勾选、
        /// 字号档位会跟着进图，既不可复现也等于把本机配置贴到公开仓库里。
        /// </summary>
        private static AppSettings PanelSettings(string theme)
        {
            return new AppSettings
            {
                ShowCpu = true, ShowMemory = true, ShowFps = true, ShowLowFps = true, ShowVram = true,
                ShowClock = true, ShowGpu = true, ShowCpuTemp = true, ShowGpuTemp = true,
                ShowFrameTime = true, ShowCpuFreq = true, ShowCorePeak = true,
                Hotkey = "",
                StartWithWindows = false,
                SizeMode = "S",
                RefreshMs = 1000,
                TextColor = "#FFFFFF",
                ShowLabels = true,
                ShowOutline = true,
                Opacity = 1.0,
                LockPosition = false,
                ClickThrough = false,
                ShowTrayIcon = true,
                OverlayVisible = true,
                // 主题分段按钮要跟实际配色一致：深色图里点亮「浅色」会自相矛盾
                Theme = theme,
                FirstRunDone = true
            };
        }

        private static Bitmap RenderNamePopup()
        {
            var w = new SettingsWindow();
            w.Bind(PanelSettings(ThemeManager.Light));
            w.ShowActivated = false;
            w.Opacity = 0;
            w.MoveOffscreen();
            w.Show();
            w.UpdateLayout();
            Settle(320);
            w.OpenNamePopupForAudit("fps");
            w.UpdateLayout();
            Settle(320);
            var visual = w.NamePopupVisualForAudit("fps");
            visual.UpdateLayout();
            var bmp = Snap(visual);
            w.CloseForShutdown();
            return bmp;
        }

        /// <summary>按配图状态开一张离屏面板（不抢焦点、不显示）；调用方负责 CloseForShutdown。</summary>
        private static SettingsWindow OpenPanel(string theme)
        {
            var w = new SettingsWindow();
            w.Bind(PanelSettings(theme));
            w.ShowActivated = false;
            w.Opacity = 0;
            w.MoveOffscreen();
            w.Show();
            w.UpdateLayout();
            Settle(320);
            w.UpdateLayout();
            return w;
        }

        // ------------------------------------------------------------------
        // 真实数据版：先真采几秒，再用实时快照出图
        // ------------------------------------------------------------------

        /// <summary>
        /// 用**真实采集数据**出图：真的起一次 PresentMon 采几秒，再把最好的一帧快照灌进浮窗与
        /// 面板，渲染路径与 --shot 完全一致。
        ///
        /// 为什么另开一个入口：--shot 填的是示例数值（不需要权限、每次出图一模一样），
        /// 但配图一旦要拿去讲「这软件真的在测」，数字就得是这台机器当下的读数 —— 否则一眼假。
        /// 代价是必须管理员运行，且每次出图都不同，所以只在做宣发素材时才跑。
        /// </summary>
        public static int ComposeLive(string outDir, int seconds, out string report)
        {
            if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
            if (!PrivilegeHelper.CanCaptureFrames)
            {
                report = "未取得管理员权限：PresentMon 起不来，出不了真实数据配图。";
                return 3;
            }

            var sb = new StringBuilder();
            string prev = ThemeManager.Effective;
            var so = OverlaySettings();
            OverlayWindow ov = null;
            SettingsWindow panel = null;
            MonitorHost host = null;
            Bitmap vBmp = null, pLight = null, pDark = null;
            try
            {
                ov = new OverlayWindow();
                ov.ApplySettings(so, true);
                ov.Opacity = 0;         // 与 --shot 同理：全程不出现在屏幕上
                ov.Show();
                ov.UpdateLayout();

                panel = OpenPanel(ThemeManager.Light);

                // 回调在采集线程上，这里只存对象，不碰 UI（WPF 有线程亲和）
                MetricsSnapshot last = null, best = null;
                int ticks = 0;
                host = new MonitorHost(MonitorHost.PresentMonPath());
                host.Updated += delegate(object a, MetricsSnapshot b)
                {
                    last = b;
                    ticks++;
                    if (b.FpsOk && (best == null || b.FrameTimeSamples > best.FrameTimeSamples)) best = b;
                };
                host.Start(so);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                // 采到够用的样本就提前收工；满 N 秒还没拿到就按满 N 秒判失败，
                // 别让「前台没程序出帧」这种情况白等成两倍时长。
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    System.Threading.Thread.Sleep(200);
                    if (best != null && best.FrameTimeSamples >= 45 && sw.Elapsed.TotalSeconds >= 6) break;
                }
                host.Stop();
                System.Threading.Thread.Sleep(400);   // 等 PresentMon 收尾，别把半截数据当结论

                sb.AppendLine("=== 真实数据配图 ===");
                string hNote = host.FramesHealthNote ?? "";
                sb.AppendLine(string.Format("采集 {0:0.0}s / 回调 {1} 次 / 健康度 {2}{3}",
                    sw.Elapsed.TotalSeconds, ticks, host.FramesHealth ?? "?",
                    hNote.Length > 0 ? "（" + hNote + "）" : ""));

                var snap = best ?? last;
                if (snap == null) { report = sb + "✗ 一帧快照都没有：PresentMon 没有输出。"; return 4; }

                sb.AppendLine(string.Format(
                    "快照 fps_ok={0} fps={1} low={2} 帧数={3} | ft_ok={4} ft={5:0.00} p95={6:0.00} 样本={7} | 目标={8}({9})",
                    snap.FpsOk, snap.Fps, snap.LowFps, snap.FrameCount,
                    snap.FrameTimeOk, snap.FrameTimeMs, snap.FrameTimeP95Ms, snap.FrameTimeSamples,
                    snap.TargetProcess, host.FramesTargetPid));

                if (!snap.FpsOk || snap.Fps <= 0)
                {
                    report = sb + "✗ 没有拿到正数帧数：前台没有程序在出帧（PresentMon 只测有画面提交的进程）。";
                    return 5;
                }

                ov.UpdateMetrics(snap);
                ov.UpdateLayout();      // 位数变了，宽度要重排
                vBmp = Snap(ov.Content as Visual);

                panel.UpdateFrameStatus(host);   // 采集目标 / 状态行用真实值
                panel.UpdateLayout();
                pLight = Snap(panel.Content as Visual);
                panel.CloseForShutdown();
                panel = null;

                ThemeManager.Apply(ThemeManager.Dark);
                panel = OpenPanel(ThemeManager.Dark);
                panel.UpdateFrameStatus(host);
                panel.UpdateLayout();
                pDark = Snap(panel.Content as Visual);

                Save(vBmp, Path.Combine(outDir, "overlay-light.png"), LightBackdrop);
                Save(vBmp, Path.Combine(outDir, "overlay-dark.png"), DarkBackdrop);
                Save(pLight, Path.Combine(outDir, "console.png"), CanvasBackdrop);
                Save(pDark, Path.Combine(outDir, "console-dark.png"), DarkBackdrop);
                using (var hero = ComposeHero(pLight, vBmp))
                    hero.Save(Path.Combine(outDir, "screenshot.png"), ImageFormat.Png);

                sb.AppendLine("输出目录: " + outDir);
                sb.AppendLine("RESULT: OK");
                report = sb.ToString();
                return 0;
            }
            finally
            {
                if (panel != null) panel.CloseForShutdown();
                if (ov != null) ov.Close();
                if (host != null) host.Stop();
                if (vBmp != null) vBmp.Dispose();
                if (pLight != null) pLight.Dispose();
                if (pDark != null) pDark.Dispose();
                ThemeManager.Apply(prev);
            }
        }

        /// <summary>
        /// v1.2.5 主题配图/诊断：浅色与深色两套主题 × 七种面板主题（晴空 / 薄荷 / 樱粉 /
        /// 海盐 / 暮紫 / 奶杏 / 极光）+ 圆点预览小窗，各出一张。只供 --material-shot 调用。
        /// </summary>
        public static int ComposeThemes(string outDir)
        {
            if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
            string prev = ThemeManager.Effective;
            var sb = new StringBuilder();
            try
            {
                string[] themes = { ThemeManager.Light, ThemeManager.Dark };
                foreach (string theme in themes)
                {
                    ThemeManager.Apply(theme);
                    var w = OpenPanel(theme);
                    try
                    {
                        foreach (string mode in PanelTheme.Modes)
                        {
                            w.SelectThemeForAudit(mode);
                            w.UpdateLayout();
                            Settle(120);
                            using (var bmp = Snap(w.Content as Visual))
                                Save(bmp, Path.Combine(outDir, "theme-" + theme + "-" + mode + ".png"), CanvasBackdrop);
                        }
                        w.SelectThemeForAudit(PanelTheme.Aurora);
                        w.UpdateLayout();
                        if (!w.OpenThemePopupForAudit())
                        {
                            sb.AppendLine(theme + ": 主题小窗打不开 FAIL");
                            continue;
                        }
                        w.UpdateLayout();
                        Settle(180);
                        sb.AppendLine(theme + ": 主题小窗打开 OK / 圆点 " + w.ThemeDotCountForAudit + " 枚");
                        using (var bmp = Snap(w.Content as Visual))
                            Save(bmp, Path.Combine(outDir, "theme-popup-" + theme + ".png"), CanvasBackdrop);
                    }
                    finally { w.CloseForShutdown(); }

                    // 浮窗出图（v1.2.5 第 2 轮）：
                    //  1) 极光 + 随主题 → 逐字渐变字（浅 / 深两套渐变色标各一张）
                    //  2) 樱粉 + 预设「黄」→ 预设色随主题（浮窗实际字色 = 樱粉黄）
                    ThemeManager.Apply(theme);
                    var sa = OverlaySettings();
                    sa.PanelTheme = PanelTheme.Aurora;
                    sa.TextColor = PanelTheme.TextFollow;
                    using (var ov = RenderOverlayWith(sa))
                        Save(ov, Path.Combine(outDir, "overlay-aurora-" + theme + ".png"),
                             theme == ThemeManager.Dark ? DarkBackdrop : LightBackdrop);

                    var sp = OverlaySettings();
                    sp.PanelTheme = PanelTheme.Sakura;
                    sp.TextColor = PanelTheme.PresetSlots[0];
                    using (var ovp = RenderOverlayWith(sp))
                        Save(ovp, Path.Combine(outDir, "overlay-preset-" + theme + ".png"),
                             theme == ThemeManager.Dark ? DarkBackdrop : LightBackdrop);
                }
                sb.AppendLine("输出目录: " + outDir);
            }
            finally { ThemeManager.Apply(prev); }
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-material-shot.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            return sb.ToString().IndexOf("FAIL", StringComparison.Ordinal) >= 0 ? 2 : 0;
        }

        private static Bitmap Snap(Visual v)
        {
            if (v == null) throw new InvalidOperationException("视觉树为空");
            var fe = v as FrameworkElement;
            if (fe == null) throw new InvalidOperationException("视觉树不是 FrameworkElement");

            int pw = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth * Scale));
            int ph = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight * Scale));

            var rtb = new RenderTargetBitmap(pw, ph, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            rtb.Render(v);

            var bmp = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                rtb.CopyPixels(new Int32Rect(0, 0, pw, ph), data.Scan0, data.Stride * ph, data.Stride);
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        // ------------------------------------------------------------------

        private static Bitmap ComposeHero(Bitmap panel, Bitmap overlay)
        {
            const int pad = 30;
            const int gap = 24;
            int panelW = 780;
            int panelH = (int)Math.Round(panel.Height * (double)panelW / panel.Width);
            int rightW = 900;

            int blockH = Math.Max((int)(rightW * 0.30), overlay.Height + 64);
            int bodyH = Math.Max(panelH, blockH * 2 + gap);

            int totalW = pad * 2 + panelW + gap + rightW;
            int totalH = pad * 2 + bodyH;

            var canvas = new Bitmap(totalW, totalH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(canvas))
            {
                g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
                g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(CanvasBackdrop);

                // 左：控制面板（白底 + 细边框）
                var panelRect = new Rectangle(pad, pad + (bodyH - panelH) / 2, panelW, panelH);
                FillRounded(g, panelRect, Color.White, Color.FromArgb(0xD5, 0xE2, 0xF2), 8);
                g.DrawImage(panel, Inside(panelRect, 1));

                // 右侧两块整体在 bodyH 内垂直居中，和左边的面板上下对齐
                int rightTop = pad + (bodyH - (blockH * 2 + gap)) / 2;

                // 右上：深色背景
                var darkRect = new Rectangle(pad + panelW + gap, rightTop, rightW, blockH);
                DrawStage(g, darkRect, DarkBackdrop, overlay, "深色背景");

                // 右下：浅色背景
                var lightRect = new Rectangle(pad + panelW + gap, rightTop + blockH + gap, rightW, blockH);
                DrawStage(g, lightRect, LightBackdrop, overlay, "浅色背景");
            }
            return canvas;
        }

        /// <summary>把浮窗按「右上角贴边」的观感摆进背景块。</summary>
        private static void DrawStage(Graphics g, Rectangle rect, Color backdrop, Bitmap overlay, string label)
        {
            FillRounded(g, rect, backdrop, Color.FromArgb(30, 90, 110, 140), 8);

            double k = Math.Min(1.0, (rect.Width * 0.68) / overlay.Width);
            int ow = (int)Math.Round(overlay.Width * k);
            int oh = (int)Math.Round(overlay.Height * k);
            int ox = rect.Right - 30 - ow;
            int oy = rect.Top + (rect.Height - oh) / 2;

            g.DrawImage(overlay, new Rectangle(ox, oy, ow, oh));
            Label(g, rect, label, backdrop.GetBrightness() < 0.45);
        }

        private static void Label(Graphics g, Rectangle rect, string text, bool onDark)
        {
            using (var f = new Font("Microsoft YaHei UI", 11f * Scale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(onDark
                ? Color.FromArgb(110, 255, 255, 255)
                : Color.FromArgb(140, 90, 110, 140)))
            {
                var sz = g.MeasureString(text, f);
                g.DrawString(text, f, b, rect.Left + 16, rect.Bottom - sz.Height - 8);
            }
        }

        private static void Save(Bitmap content, string path, Color backdrop)
        {
            int m = 48;
            using (var bmp = new Bitmap(content.Width + m * 2, content.Height + m * 2, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(backdrop);
                    g.DrawImage(content, m, m);
                }
                bmp.Save(path, ImageFormat.Png);
            }
        }

        // ------------------------------------------------------------------

        private static Rectangle Inside(Rectangle r, int inset)
        {
            return new Rectangle(r.X + inset, r.Y + inset, r.Width - inset * 2, r.Height - inset * 2);
        }

        private static void FillRounded(Graphics g, Rectangle r, Color fill, Color border, int radius)
        {
            using (var path = Rounded(r, radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (border.A > 0)
                {
                    using (var p = new Pen(border, 1f)) g.DrawPath(p, path);
                }
            }
        }

        private static Drawing2D.GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new Drawing2D.GraphicsPath();
            int d = Math.Max(2, radius * 2);
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
