using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using PerfOverlay.Views;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 诊断出图 + 数值体检：浮窗波动线（v1.3.0）。
    ///
    /// 为什么不用 --shot：--shot 只喂一次读数（历史只有 1 个点，画不出波动），
    /// 而这里要验证的正是「攒够一段历史之后曲线怎么画、颜色/描边/宽度对不对」。
    ///
    /// 全程离屏：窗口 Opacity=0 显示在屏幕透明层上（ShowActivated=False，不抢焦点、
    /// 不动鼠标），用 RenderTargetBitmap 直接渲染内容再合成到深/浅底图，不点界面。
    /// </summary>
    internal static class SparkProbe
    {
        private const double Scale = 2.0;
        private const string OutlineBlack = "#FF000000";

        private static readonly Color DarkBg = Color.FromArgb(0xFF, 0x23, 0x27, 0x2E);
        private static readonly Color LightBg = Color.FromArgb(0xFF, 0xEC, 0xEF, 0xF3);

        private sealed class Card
        {
            public string Name;
            public Bitmap Shot;
            public Color Bg;
        }

        public static int Run(string outDir)
        {
            if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(Path.GetTempPath(), "perfoverlay-spark");
            Directory.CreateDirectory(outDir);

            var sb = new StringBuilder();
            int fails = 0;
            sb.AppendLine("=== 波动线诊断 (--spark-shot) ===");
            sb.AppendLine("输出目录: " + outDir);

            // ------------------------------------------------------------------
            // A. 白色 · 横排 4 项（照草稿：FPS / low(1%) / CPU / MEM）→ 深底 + 浅底
            // ------------------------------------------------------------------
            var cards = new List<Card>();
            double hOn;
            {
                var w = Open(BaseSettings());
                try
                {
                Feed(w, 600);
                w.UpdateLayout();

                bool vis = w.SparkVisibleForAudit;
                double tw = w.TextRowWidthForAudit;
                double sw = w.SparkRowWidthForAudit;
                double sh = w.SparkRowHeightForAudit;
                hOn = w.ActualHeight;

                Check(sb, ref fails, "横排 + 开关开：波动线可见", vis, "可见=" + vis);
                Check(sb, ref fails, "整排宽度 = 文字行宽度（±1 DIP）",
                    Math.Abs(tw - sw) <= 1.0,
                    string.Format("文字={0:0.0}  波动线={1:0.0}  差={2:0.0}", tw, sw, sw - tw));
                Check(sb, ref fails, "整排有高度（应≈1.6 字高）", sh > 24 && sh < 40,
                    "高=" + sh.ToString("0.0") + " DIP  窗口高=" + hOn.ToString("0.0"));

                // 整条线只画 FPS：线色 = FPS 数值的字色，黑描边，600 个 FPS 采样点（5 分钟 @0.5s）
                string vf = w.ValueFillOf("fps");
                string sf = w.SparkStrokeForAudit;
                string so = w.SparkOutlineForAudit;
                int pts = w.SparkPointsForAudit;
                bool ok = sf.Length > 0 && sf == vf && so == OutlineBlack && pts == 600;
                Check(sb, ref fails, "整条线 = FPS：线色跟字色 / 黑描边 / 600 点（5 分钟）", ok,
                    string.Format("线={0} 字={1} 描边={2} 点数={3} 线粗={4:0.00}", sf, vf, so, pts, w.SparkThicknessForAudit));
                Check(sb, ref fails, "线粗减半（< 2.0 DIP）", w.SparkThicknessForAudit > 0.5 && w.SparkThicknessForAudit < 2.0,
                    "线粗=" + w.SparkThicknessForAudit.ToString("0.00") + " DIP");

                var dark = Snap(w);
                var light = Snap(w);
                cards.Add(new Card { Name = "默认白色 · 深底", Shot = dark, Bg = DarkBg });
                cards.Add(new Card { Name = "默认白色 · 浅底（黑描边保可读）", Shot = light, Bg = LightBg });
                dark.Save(Path.Combine(outDir, "spark-white-dark.png"), ImageFormat.Png);
                light.Save(Path.Combine(outDir, "spark-white-light.png"), ImageFormat.Png);
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // B. 阈值热态：内存 93% → 数值变红，波动线应一起变红（其余段不受影响）
            // ------------------------------------------------------------------
            {
                var w = Open(BaseSettings());
                try
                {
                Feed(w, 600);
                w.UpdateMetrics(SampleAt(40, 93));
                w.UpdateLayout();

                string hot = OverlayWindow.HotColorArgb;
                string hv = w.ValueFillOf("mem");
                string fv = w.ValueFillOf("fps");
                string fs = w.SparkStrokeForAudit;

                Check(sb, ref fails, "热态：内存数值变红", hv == hot, string.Format("字={0} 期望={1}", hv, hot));
                Check(sb, ref fails, "热态：FPS 整条线保持常规字色（不跟内存变红）",
                    fs == fv && fs != hot, string.Format("fps 线={0} 字={1}", fs, fv));

                var shot = Snap(w);
                cards.Add(new Card { Name = "内存 93% 阈值热态 · 线只画 FPS 不变红", Shot = shot, Bg = DarkBg });
                shot.Save(Path.Combine(outDir, "spark-hot.png"), ImageFormat.Png);
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // C. 极光渐变字：波动线按整行位置采样同一组渐变色标
            // ------------------------------------------------------------------
            {
                var w = Open(AuroraSettings());
                try
                {
                Feed(w, 600);
                w.UpdateLayout();

                bool gradText = w.ValueHasGradientForAudit("fps");
                string sf = w.SparkStrokeForAudit;
                Check(sb, ref fails, "极光渐变：文字是逐字渐变、整条线也是渐变",
                    gradText && sf == "gradient",
                    string.Format("文字渐变={0} fps线={1}", gradText, sf));

                var shot = Snap(w);
                cards.Add(new Card { Name = "极光渐变字 · 整条线随文字渐变", Shot = shot, Bg = DarkBg });
                shot.Save(Path.Combine(outDir, "spark-aurora.png"), ImageFormat.Png);
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // D. 关闭开关：整排折叠，窗口回到原来的高度（不改变老外观）
            // ------------------------------------------------------------------
            {
                var w = Open(OffSettings());
                try
                {
                Feed(w, 600);
                w.UpdateLayout();
                double hOff = w.ActualHeight;
                bool ok = !w.SparkVisibleForAudit && hOff < hOn - 3;
                Check(sb, ref fails, "关闭开关：整排折叠、窗口变矮", ok,
                    string.Format("开={0:0.0} 关={1:0.0} 差={2:0.0}", hOn, hOff, hOn - hOff));
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // E. 竖排：波动线不显示（仅横排支持），竖排几何不受影响
            // ------------------------------------------------------------------
            {
                var w = Open(ColumnSettings());
                try
                {
                Feed(w, 600);
                w.UpdateLayout();
                Check(sb, ref fails, "竖排：不显示波动线", !w.SparkVisibleForAudit,
                    "可见=" + w.SparkVisibleForAudit + "  高=" + w.ActualHeight.ToString("0.0"));
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // F. 历史滚动：喂 650 次，窗口只保留 600 个槽位（5 分钟 @0.5s）
            // ------------------------------------------------------------------
            {
                var w = Open(BaseSettings());
                try
                {
                Feed(w, 650);
                int pts = w.SparkPointsForAudit;
                Check(sb, ref fails, "历史滚动：650 次采样后仍只留 600 点（5 分钟 @0.5s）", pts == 600, "点数=" + pts);
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // G. 暴跌：先在 110~140 波动，再掉到 30 → 线应明显掉下去（纵轴固定，不随数据缩）
            // ------------------------------------------------------------------
            {
                var w = Open(BaseSettings());
                try
                {
                // 先喂 560 个高位点（5 分钟窗口里铺满左侧 93%），再掉到 30 喂 40 个点（占最右 6.7%）：
                // 高位段落在左侧大片、低位段贴在最右端，两段才都够宽来量落差
                for (int i = 0; i < 560; i++)
                {
                    w.UpdateMetrics(DropSampleAt(i, 138 + 5.0 * Math.Sin(i * 0.55)));
                }
                double ceilHigh = w.SparkScaleMaxForAudit;

                for (int i = 0; i < 40; i++)
                {
                    w.UpdateMetrics(DropSampleAt(560 + i, 30 + (i % 3)));
                }
                w.UpdateLayout();

                double ceilLow = w.SparkScaleMaxForAudit;
                Check(sb, ref fails, "纵轴固定：上沿只升不降（暴跌后不缩回）",
                    ceilHigh >= 144 && ceilLow == ceilHigh,
                    string.Format("暴跌前上限={0:0}  暴跌后上限={1:0}", ceilHigh, ceilLow));

                var shot = Snap(w);
                if (shot != null)
                {
                    int bandTop = Math.Max(0, (int)Math.Floor(shot.Height - w.SparkRowHeightForAudit * Scale) - 2);
                    double yHigh = LineCenterY(shot, bandTop, 0.08, 0.40);
                    double yLow = LineCenterY(shot, bandTop, 0.945, 0.995);
                    Check(sb, ref fails, "暴跌肉眼可见：高位段与低位段落差够大",
                        yHigh > 0 && yLow > 0 && (yLow - yHigh) >= 8.0,
                        string.Format("高位中线 y={0:0.0}  低位中线 y={1:0.0}  落差={2:0.0} px(2×)", yHigh, yLow, yLow - yHigh));

                    cards.Add(new Card { Name = "暴跌 130+ → 30：纵轴固定，应明显下坠", Shot = shot, Bg = DarkBg });
                    shot.Save(Path.Combine(outDir, "spark-drop.png"), ImageFormat.Png);
                }

                // 低位再拖过整整一个窗口（650 次 @0.5s > 300s）：高位样本全被挤掉，
                // 窗口里只剩 31 帧。量程这时才该回落到低位档（旧峰值已经不在图上了）；
                // 在此之前（高位还在窗口里）上沿不缩 —— 上面那条断言守的就是这个。
                for (int i = 0; i < 650; i++)
                {
                    w.UpdateMetrics(DropSampleAt(600 + i, 31));
                }
                w.UpdateLayout();
                double ceilAfter = w.SparkScaleMaxForAudit;
                var shot2 = Snap(w);
                if (shot2 != null)
                {
                    shot2.Save(Path.Combine(outDir, "spark-drop-stable.png"), ImageFormat.Png);
                    int bandTop2 = Math.Max(0, (int)Math.Floor(shot2.Height - w.SparkRowHeightForAudit * Scale) - 2);
                    double yStill = LineCenterY(shot2, bandTop2, 0.04, 0.96);
                    // 用「距底占整段 band 的比例」判，不写死像素：线高改过多次，像素阈值每次都失准。
                    // 高位滚出窗口后上限 → 60 档，31 帧应落在这段的中部（≈52%）；
                    // 若仍死守 165 档则贴底（≈19%）。
                    double rel = (shot2.Height - yStill) / Math.Max(1.0, shot2.Height - bandTop2);
                    Check(sb, ref fails, "旧高位滚出窗口后量程回落到低位档（不永久顶死）",
                        ceilAfter == 60 && rel >= 0.35 && rel <= 0.70,
                        string.Format("上限={0:0}  整条中线 y={1:0.0}  距底占比={2:0.0}%（165 档时≈19%，60 档≈52%）  2× 位图高={3}",
                            ceilAfter, yStill, rel * 100.0, shot2.Height));
                }
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // G2. 毛刺不顶量程：160 一线 → 中间夹一帧 527 的误报 → 再掉到 30
            //   旧逻辑里这一帧会把上限顶到最高档 480，之后 160→30 只剩 27% 高度，
            //   看起来「没怎么动」。现在峰值取窗口内第三高，一帧毛刺不参与。
            // ------------------------------------------------------------------
            {
                var w = Open(BaseSettings());
                try
                {
                for (int i = 0; i < 80; i++)
                {
                    w.UpdateMetrics(DropSampleAt(i, 160 + (i % 5) - 2));   // 158~162，三高 ≈ 162 → 180 档
                }
                double ceilBase = w.SparkScaleMaxForAudit;
                w.UpdateMetrics(DropSampleAt(80, 527.1));                   // 单帧毛刺（真实日志 15:48:03 的形状）
                double ceilSpike = w.SparkScaleMaxForAudit;
                for (int i = 0; i < 20; i++)
                {
                    w.UpdateMetrics(DropSampleAt(81 + i, 30 + (i % 3)));
                }
                w.UpdateLayout();
                double ceilLow = w.SparkScaleMaxForAudit;
                Check(sb, ref fails, "单帧毛刺不顶量程：160 一线夹一帧 527，上限仍是 180 档",
                    ceilBase == 180 && ceilSpike == 180 && ceilLow == 180,
                    string.Format("基准上限={0:0}  夹毛刺后={1:0}  掉到 30 后={2:0}  窗口峰值={3:0.0}",
                        ceilBase, ceilSpike, ceilLow, w.SparkPeakForAudit));

                var shot = Snap(w);
                if (shot != null)
                {
                    cards.Add(new Card { Name = "160→30 夹一帧 527 毛刺：量程仍 180，落差七成", Shot = shot, Bg = DarkBg });
                    shot.Save(Path.Combine(outDir, "spark-spike.png"), ImageFormat.Png);

                    int bandTop = Math.Max(0, (int)Math.Floor(shot.Height - w.SparkRowHeightForAudit * Scale) - 2);
                    // 101 个点靠右排（槽位 600）：高位占 0.833..0.965，低位占 0.968..0.998
                    double yHigh = LineCenterY(shot, bandTop, 0.85, 0.945);
                    double yLow = LineCenterY(shot, bandTop, 0.975, 0.997);
                    double bandH = w.SparkRowHeightForAudit * Scale;      // 2× 像素
                    Check(sb, ref fails, "160→30 落差够大（≥55% 线高，180 档理论 ≈72%）",
                        yHigh > 0 && yLow > 0 && (yLow - yHigh) >= 0.55 * bandH,
                        string.Format("高位 y={0:0.0}  低位 y={1:0.0}  落差={2:0.0} px / 线高 {3:0.0} px（{4:0}%）",
                            yHigh, yLow, yLow - yHigh, bandH, bandH > 0 ? (yLow - yHigh) / bandH * 100.0 : 0));
                }
                }
                finally { w.Close(); }
            }

            // ------------------------------------------------------------------
            // H. 更新说明用的效果图：高波动走势下的白色（默认）与极光彩色（随主题）两种配色
            // ------------------------------------------------------------------
            {
                var showcase = new List<Card>();
                foreach (var aurora in new[] { false, true })
                {
                    var w = Open(aurora ? AuroraSettings() : BaseSettings());
                    try
                    {
                        for (int i = 0; i < 600; i++) w.UpdateMetrics(ShowcaseSampleAt(i));
                        w.UpdateLayout();
                        showcase.Add(new Card
                        {
                            Name = aurora ? "极光渐变 · 随主题彩色" : "默认白色 · 深色背景",
                            Shot = Snap(w),
                            Bg = DarkBg
                        });
                    }
                    finally { w.Close(); }
                }

                try
                {
                    using (var board = ComposeBoard(showcase, 1))
                        board.Save(Path.Combine(outDir, "spark-showcase.png"), ImageFormat.Png);
                }
                finally
                {
                    foreach (var c in showcase) { try { c.Shot.Dispose(); } catch (Exception) { } }
                }
            }

            // ---- 合成预览板 ----
            try
            {
                using (var board = ComposeBoard(cards))
                    board.Save(Path.Combine(outDir, "spark-preview.png"), ImageFormat.Png);
            }
            catch (Exception ex)
            {
                sb.AppendLine("  合成预览板失败: " + ex.Message);
            }

            foreach (var c in cards) { try { c.Shot.Dispose(); } catch (Exception) { } }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "结论: 全部通过" : "结论: FAIL " + fails + " 项");
            string report = sb.ToString();
            try { File.WriteAllText(Path.Combine(outDir, "spark-report.txt"), report, Encoding.UTF8); } catch (Exception) { }
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-spark.txt"), report, Encoding.UTF8); } catch (Exception) { }
            return fails == 0 ? 0 : 2;
        }

        // ------------------------------------------------------------------

        private static AppSettings BaseSettings()
        {
            return new AppSettings
            {
                ShowCpu = true, ShowMemory = true, ShowFps = true, ShowLowFps = true,
                SizeMode = "M",
                TextColor = "#FFFFFF",
                ShowOutline = true,
                ShowSparkline = true,
                RefreshMs = 500,
                ColumnLayout = false,
                Opacity = 1.0,
                OffsetX = 0, OffsetY = 0,
                Hotkey = "",
                FirstRunDone = true
            };
        }

        private static AppSettings OffSettings()
        {
            var s = BaseSettings();
            s.ShowSparkline = false;
            return s;
        }

        private static AppSettings ColumnSettings()
        {
            var s = BaseSettings();
            s.ColumnLayout = true;
            return s;
        }

        private static AppSettings AuroraSettings()
        {
            var s = BaseSettings();
            s.TextColor = "aurora";
            s.PanelTheme = "Aurora";
            return s;
        }

        private static OverlayWindow Open(AppSettings s)
        {
            var w = new OverlayWindow();
            w.ApplySettings(s, true);
            w.Opacity = 0;              // 必须在 Show 之前置 0：屏幕上不可见
            w.Show();
            w.UpdateLayout();
            Settle(80);
            w.UpdateLayout();
            return w;
        }

        private static void Feed(OverlayWindow w, int n)
        {
            for (int i = 0; i < n; i++)
            {
                w.UpdateMetrics(SampleAt(i));
                w.UpdateLayout();
            }
        }

        /// <summary>确定性的示例读数：几条不同相位的正弦叠起来，像真实使用时的波动。</summary>
        private static MetricsSnapshot SampleAt(int i, double memOverride = double.NaN)
        {
            double t = i;
            double fps = 58 + 5.0 * Math.Sin(t * 0.55) + 3.0 * Math.Sin(t * 1.7 + 0.6);
            double low = 46 + 8.0 * Math.Sin(t * 0.61 + 0.9) + 4.0 * Math.Sin(t * 2.2);
            double cpu = 34 + 18.0 * Math.Sin(t * 0.42) + 9.0 * Math.Sin(t * 1.45 + 1.2);
            double mem = 83 + 2.5 * Math.Sin(t * 0.35 + 0.4) + 1.2 * Math.Sin(t * 1.1);
            if (!double.IsNaN(memOverride)) mem = memOverride;

            const ulong total = 32UL << 30;
            return new MetricsSnapshot
            {
                FpsOk = true,
                Fps = fps,
                LowFps = low,
                TargetProcess = "game",
                CpuOk = true,
                CpuPercent = cpu,
                MemoryTotal = total,
                MemoryUsed = (ulong)(total * mem / 100.0),
                MemoryPercent = mem
            };
        }

        /// <summary>
        /// 效果图用的高波动走势。掉帧/回升走**关键帧之间的平滑斜坡**（每段 20~30 秒），
        /// 不是阶跃：真实掉帧与恢复都是渐变过程，垂直台阶画出来像硬折线，不合理。
        /// </summary>
        private static MetricsSnapshot ShowcaseSampleAt(int i)
        {
            int[] at =    {   0, 120, 160, 200, 260, 310, 360, 410, 460, 520, 560, 600 };
            double[] val = { 140, 134,  30,  34, 120, 142, 138,  56,  60, 140,  34, 110 };

            double fps = val[val.Length - 1];
            if (i <= at[0])
            {
                fps = val[0];
            }
            else
            {
                for (int k = 0; k < at.Length - 1; k++)
                {
                    if (i > at[k + 1]) continue;
                    double t = (double)(i - at[k]) / (at[k + 1] - at[k]);
                    t = t * t * (3.0 - 2.0 * t);                 // smoothstep：两端平缓接上
                    fps = val[k] + (val[k + 1] - val[k]) * t;
                    break;
                }
            }

            fps += 3.0 * Math.Sin(i * 0.55) + 1.5 * Math.Sin(i * 1.7 + 0.6);

            var s = SampleAt(i);
            s.Fps = fps;
            s.LowFps = Math.Max(10, fps - 16 + 3.0 * Math.Sin(i * 0.4));
            return s;
        }

        /// <summary>暴跌场景用：FPS 由调用方给定，其它项沿用 SampleAt。</summary>
        private static MetricsSnapshot DropSampleAt(int i, double fps)
        {
            var s = SampleAt(i);
            s.Fps = fps;
            s.LowFps = fps;
            return s;
        }

        /// <summary>
        /// 在 [x0Frac, x1Frac] 这几列、y ≥ topY 的范围内找白线像素（R/G/B 都 ≥ 220），
        /// 返回它们所在行的平均值（2× 位图坐标）。找不到返回 -1。
        /// </summary>
        private static double LineCenterY(Bitmap bmp, int topY, double x0Frac, double x1Frac)
        {
            int x0 = Math.Max(0, (int)Math.Floor(bmp.Width * x0Frac));
            int x1 = Math.Min(bmp.Width - 1, (int)Math.Ceiling(bmp.Width * x1Frac));
            int y0 = Math.Max(0, topY);
            double sum = 0;
            int n = 0;
            for (int y = y0; y < bmp.Height; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    Color c = bmp.GetPixel(x, y);
                    if (c.A > 128 && c.R >= 220 && c.G >= 220 && c.B >= 220)
                    {
                        sum += y;
                        n++;
                    }
                }
            }
            return n > 0 ? sum / n : -1;
        }

        private static void Check(StringBuilder sb, ref int fails, string name, bool ok, string detail)
        {
            if (!ok) fails++;
            sb.AppendLine((ok ? "  [OK]   " : "  [FAIL] ") + name + "  |  " + detail);
        }

        private static void Settle(int ms)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    new Action(() => frame.Continue = false),
                    System.Windows.Threading.DispatcherPriority.Background);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
        }

        /// <summary>把窗口内容（RootHost）按 2× 渲染成位图，不依赖窗口是否可见。</summary>
        private static Bitmap Snap(OverlayWindow w)
        {
            var fe = w.Content as System.Windows.FrameworkElement;
            if (fe == null) throw new InvalidOperationException("浮窗视觉树为空");

            int pw = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth * Scale));
            int ph = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight * Scale));

            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                pw, ph, 96 * Scale, 96 * Scale, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(fe);

            var bmp = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                rtb.CopyPixels(new System.Windows.Int32Rect(0, 0, pw, ph), data.Scan0, data.Stride * ph, data.Stride);
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        /// <summary>场景预览板：两列卡片，每张卡把浮窗摆到该卡右侧（贴右上角的观感）。</summary>
        private static Bitmap ComposeBoard(List<Card> cards, int cols = 2)
        {
            int maxW = 0, maxH = 0;
            foreach (var c in cards)
            {
                if (c.Shot.Width > maxW) maxW = c.Shot.Width;
                if (c.Shot.Height > maxH) maxH = c.Shot.Height;
            }

            const int pad = 34, head = 30, gap = 16;
            int cardW = maxW + pad * 2;
            int cardH = maxH + pad * 2 + head;
            int rows = (cards.Count + cols - 1) / cols;
            int boardW = cols * cardW + (cols + 1) * gap;
            int boardH = rows * cardH + (rows + 1) * gap;

            var board = new Bitmap(boardW, boardH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(board))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(0xFF, 0x12, 0x15, 0x1A));

                for (int i = 0; i < cards.Count; i++)
                {
                    int cx = gap + (i % cols) * (cardW + gap);
                    int cy = gap + (i / cols) * (cardH + gap);
                    var rect = new Rectangle(cx, cy, cardW, cardH);

                    using (var bg = new SolidBrush(cards[i].Bg))
                        g.FillRectangle(bg, rect);

                    bool onDark = cards[i].Bg.GetBrightness() < 0.45f;
                    using (var f = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var tb = new SolidBrush(onDark
                        ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0xCC, 0x30, 0x3A, 0x48)))
                        g.DrawString(cards[i].Name, f, tb, cx + 16, cy + 10);

                    // 浮窗贴在卡片右上，右边距/上下居中
                    var shot = cards[i].Shot;
                    int ox = rect.Right - pad - shot.Width;
                    int oy = cy + head + pad + (maxH - shot.Height) / 2;
                    g.DrawImage(shot, new Rectangle(ox, oy, shot.Width, shot.Height));
                }
            }
            return board;
        }
    }
}
