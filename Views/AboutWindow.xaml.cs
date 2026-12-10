using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 版本与更新：报当前版本，按需向 GitHub 查一次最新版本；有新版可以就地替换并重启。
    ///
    /// 替换不是「删掉旧 exe 再写新的」—— 正在运行的映像被系统锁着，删不掉。
    /// 实际顺序是旧 exe 改名 .old → 新文件占回原名 → 启动新进程（--takeover）→ 自身退出，
    /// .old 由下一次启动清理。见 UpdateChecker.SwapExecutable。
    /// </summary>
    public partial class AboutWindow : Window
    {
        private bool _busy;
        private bool _applying;
        private UpdateResult _last;

        /// <summary>诊断用：底部四个按钮（左：打开 GitHub；右：手动下载 / 自动更新 / 检查更新）。</summary>
        public System.Windows.FrameworkElement[] ActionButtons()
        {
            return new System.Windows.FrameworkElement[] { BtnRepo, BtnManual, BtnDownload, BtnCheck };
        }

        public AboutWindow()
        {
            InitializeComponent();
            TxtVersion.Text = "v" + UpdateChecker.CurrentVersion;
            Loaded += (s, e) => StartCheck();
        }

        /// <summary>探针用：把「检查更新」跑一遍（窗口不用真的显示出来）。</summary>
        public void StartCheck()
        {
            if (_busy) return;
            _busy = true;
            BtnCheck.IsEnabled = false;
            BtnCheck.Content = L10n.T("L.Checking");
            SetStatus(L10n.T("L.CheckingLatest"), "#FF7189A6", "#FFB9C8DA");
            RunCheckAsync();
        }

        /// <summary>探针用：当前状态文字。</summary>
        public string StatusText { get { return TxtStatus.Text; } }

        /// <summary>探针用：下载按钮是否已出现。</summary>
        public bool DownloadVisible { get { return BtnDownload.Visibility == Visibility.Visible; } }

        /// <summary>探针用：结果落一个字符串，便于无头断言。</summary>
        public string ResultSummary
        {
            get
            {
                return string.Format("{0}|{1}|{2}", TxtStatus.Text, DownloadVisible ? "download" : "nodownload",
                    BtnCheck.Content);
            }
        }

        private async void RunCheckAsync()
        {
            UpdateResult r = null;
            try
            {
                // 网络请求放后台线程：GitHub 慢的时候（几秒）绝不能让面板假死
                r = await Task.Run(() => UpdateChecker.Check(8000));
            }
            catch (Exception) { }

            _busy = false;
            _last = r;
            BtnCheck.IsEnabled = true;
            BtnCheck.Content = L10n.T("L.CheckAgain");

            if (r == null)
            {
                SetStatus(L10n.T("L.CheckFailed"), "#FFC0392B", "#FFE08A80");
                BtnDownload.Visibility = Visibility.Collapsed;
                return;
            }

            if (r.Failed)
            {
                SetStatus(r.Error, "#FFC0392B", "#FFE08A80");
                BtnDownload.Visibility = Visibility.Collapsed;
                return;
            }

            if (r.HasUpdate)
            {
                SetStatus(L10n.F("L.NewVersion", r.Latest, r.Current), "#FF2C6BF0", "#FF2C6BF0");
                BtnDownload.Visibility = Visibility.Visible;
            }
            else
            {
                SetStatus(L10n.F("L.UpToDate", r.Current), "#FF1F9D55", "#FF5CC98B");
                BtnDownload.Visibility = Visibility.Collapsed;
            }
        }

        private void SetStatus(string text, string textColor, string dotColor)
        {
            TxtStatus.Text = text;
            try
            {
                TxtStatus.Foreground = (Brush)new BrushConverter().ConvertFromString(textColor);
                DotStatus.Fill = (Brush)new BrushConverter().ConvertFromString(dotColor);
            }
            catch (Exception) { }
        }

        private void OnCheckUpdate(object sender, RoutedEventArgs e)
        {
            StartCheck();
        }

        /// <summary>
        /// 就地更新：下载 → 校验 → 替换 → 重启。
        /// 做不到就地替换时（商店版 / 目录只读 / 没有 exe 资产）退回打开下载页，并把原因说清楚 ——
        /// 这是「条件不满足」，不是「更新失败」，两者要分开报。
        /// </summary>
        private async void OnApplyUpdate(object sender, RoutedEventArgs e)
        {
            if (_applying || _busy) return;
            var r = _last;
            if (r == null || !r.HasUpdate) return;

            string reason;
            if (string.IsNullOrEmpty(r.AssetUrl))
            {
                SetStatus(L10n.T("L.UpdNoAsset"), "#FFC0392B", "#FFE08A80");
                OpenUrl(UpdateChecker.ReleasesUrl);
                return;
            }
            if (!UpdateChecker.CanSelfUpdate(out reason))
            {
                SetStatus(reason, "#FFC0392B", "#FFE08A80");
                OpenUrl(UpdateChecker.ReleasesUrl);
                return;
            }

            string exe = UpdateChecker.CurrentExePath;
            if (string.IsNullOrEmpty(exe)) return;
            string oldName = System.IO.Path.GetFileName(exe);
            // 新版本落到磁盘上用它的发行名（PerfOverlay-1.2.1.exe），不是「占回旧名」。
            // 下载临时文件也跟着目标名走，最后一步才是同卷 rename。
            string targetName = UpdateChecker.TargetFileName(r.AssetName, r.Latest, oldName);
            // 必须落在同目录：跨卷时最后的 File.Move 会失败
            string tmp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(exe), targetName + ".new");

            _applying = true;
            BtnDownload.IsEnabled = false;
            BtnCheck.IsEnabled = false;
            BtnDownload.Content = L10n.T("L.Updating");
            SetStatus(L10n.F("L.UpdDownloading", 0), "#FF2C6BF0", "#FF2C6BF0");

            string error = "";
            int shown = -1;
            bool downloaded = await Task.Run(delegate
            {
                string inner;
                bool ok = UpdateChecker.Download(r.AssetUrl, tmp, r.AssetSize, r.Sha256, 45000,
                    delegate(int pct)
                    {
                        if (pct == shown) return;
                        shown = pct;
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus(L10n.F("L.UpdDownloading", pct), "#FF2C6BF0", "#FF2C6BF0");
                        }));
                    }, out inner);
                error = inner;
                return ok;
            });

            if (!downloaded)
            {
                Fail(error);
                return;
            }

            SetStatus(L10n.T("L.UpdApplying"), "#FF2C6BF0", "#FF2C6BF0");

            string landed, backup;
            if (!UpdateChecker.SwapExecutable(exe, tmp, targetName, out landed, out backup, out error))
            {
                UpdateChecker.TryDeleteQuiet(tmp);
                Fail(error);
                return;
            }

            SetStatus(L10n.T("L.UpdRestarting"), "#FF1F9D55", "#FF5CC98B");

            // --updated：让新进程启动后弹「更新成功」的弹窗（版本从哪到哪、文件名换成了什么）。
            // --from / --renamed 让弹窗能把话说全：只给新版本号，用户看不出「1.2.0 → 1.2.1」。
            string args = "--updated " + r.Latest
                          + " --from " + UpdateChecker.CurrentVersion
                          + " --renamed \"" + oldName + "\"";
            if (!UpdateChecker.LaunchUpdated(landed, out error, args))
            {
                // 新进程没起来：把旧文件改回来，别让用户面前只剩一个没在跑的新 exe
                UpdateChecker.Rollback(landed, backup, exe);
                Fail(error);
                return;
            }

            // 新进程已起来，带 --takeover 等互斥体；这里立刻退出让路
            try { Application.Current.Shutdown(0); }
            catch (Exception) { }
        }

        /// <summary>下载/替换失败：按钮回到可重试状态，原因留在状态行，不弹第二个窗。</summary>
        private void Fail(string error)
        {
            _applying = false;
            BtnDownload.IsEnabled = true;
            BtnCheck.IsEnabled = true;
            BtnDownload.Content = L10n.T("L.UpdateNow");
            SetStatus(L10n.F("L.UpdFailed", error), "#FFC0392B", "#FFE08A80");
        }

        private void OnOpenDownload(object sender, RoutedEventArgs e)
        {
            OpenUrl(UpdateChecker.ReleasesUrl);
        }

        /// <summary>手动更新：只打开下载页，不碰本地文件。给目录不可写 / 商店版 / 想自己挑版本的人。</summary>
        private void OnManualDownload(object sender, RoutedEventArgs e)
        {
            OpenUrl(UpdateChecker.ReleasesUrl);
        }

        private void OnOpenRepo(object sender, RoutedEventArgs e)
        {
            OpenUrl(UpdateChecker.RepoUrl);
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception) { }
        }

        private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>探针用：把窗口挪到屏幕外，不抢焦点也不闪。</summary>
        public void MoveOffscreen()
        {
            Left = -20000;
            Top = -20000;
        }

        /// <summary>
        /// 探针用：把几何量出来定案。
        /// 这一窗最容易出的事是「左下按钮和右下按钮组撞在一起」（窗口只有 404 宽），
        /// 肉眼看截图不一定发现 1~2 DIP 的贴合，所以这里按矩形算间距与越界。
        /// </summary>
        public string GeometryReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("window = " + ActualWidth.ToString("F1") + " x " + ActualHeight.ToString("F1"));

            var repoScreen = Box(BtnRepo, this);

            // 右侧现在最多三个按钮（手动下载 / 自动更新 / 检查更新）。
            // 判据不能只量最左那个与左侧按钮的间距 —— 三个按钮自己之间也可能压在一起，
            // 所以逐个求最左/最右，并把相邻按钮的最小间距也记下来。
            double groupLeft = double.MaxValue, groupRight = double.MinValue;
            double prevRight = double.MinValue, minInner = double.MaxValue;
            bool innerOverlap = false;
            int visible = 0;
            foreach (var b in new[] { BtnManual, BtnDownload, BtnCheck })
            {
                if (b.Visibility != Visibility.Visible) continue;
                visible++;
                var r2 = Box(b, this);
                if (r2.Left < groupLeft) groupLeft = r2.Left;
                if (r2.Right > groupRight) groupRight = r2.Right;
                if (prevRight > double.MinValue)
                {
                    double g2 = r2.Left - prevRight;
                    if (g2 < minInner) minInner = g2;
                    if (g2 < -0.5) innerOverlap = true;
                }
                prevRight = r2.Right;
            }

            double gap = groupLeft - repoScreen.Right;
            sb.AppendLine("leftButton = [" + repoScreen.Left.ToString("F1") + ".." + repoScreen.Right.ToString("F1") + "]");
            sb.AppendLine("rightGroup = [" + groupLeft.ToString("F1") + ".." + groupRight.ToString("F1")
                          + "] buttons=" + visible);
            sb.AppendLine("gap = " + gap.ToString("F1") + " => " + (gap >= 0 ? "OK" : "OVERLAP"));
            sb.AppendLine("innerGap = " + (minInner == double.MaxValue ? "n/a" : minInner.ToString("F1"))
                          + " => " + (innerOverlap ? "OVERLAP" : "OK"));
            sb.AppendLine("downloadVisible = " + (BtnDownload.Visibility == Visibility.Visible));

            // 状态文字不许越过它所在卡片的右边界（- 内边距）
            var card = (FrameworkElement)VisualTreeHelper.GetParent(TxtStatus);
            var cardBorder = VisualTreeHelper.GetParent(card) as FrameworkElement;
            if (cardBorder != null)
            {
                var cb = Box(cardBorder, this);
                var tb = Box(TxtStatus, this);
                bool inside = tb.Right <= cb.Right - 11.5 + 0.5;
                sb.AppendLine("statusRight = " + tb.Right.ToString("F1") + " / cardRight = " + cb.Right.ToString("F1")
                              + " => " + (inside ? "OK" : "OVERFLOW"));
            }

            // 按钮不许被压窄：先用布局期 ActualWidth 记账，再拿 Measure(∞) 的期望宽度比。
            // 注意 Margin：DesiredSize 是含 Margin 的，直接比会把「有右边距的按钮」全判成
            // SQUEEZED（假红）。量之前把 Margin 临时清零，量完还原。
            foreach (var b in new[] { BtnRepo, BtnManual, BtnDownload, BtnCheck })
            {
                if (b.Visibility != Visibility.Visible) continue;
                double actual = b.ActualWidth;
                var margin = b.Margin;
                b.Margin = new Thickness(0);
                b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double need = b.DesiredSize.Width;
                b.Margin = margin;
                bool ok = actual + 0.5 >= need;
                sb.AppendLine("btn[" + b.Content + "] actual=" + actual.ToString("F1")
                              + " need=" + need.ToString("F1")
                              + " => " + (ok ? "OK" : "SQUEEZED"));
            }

            sb.AppendLine("status = " + TxtStatus.Text);
            return sb.ToString();
        }

        private static Rect Box(FrameworkElement e, UIElement root)
        {
            var p = e.TranslatePoint(new Point(0, 0), root);
            return new Rect(p.X, p.Y, e.ActualWidth, e.ActualHeight);
        }
    }
}
