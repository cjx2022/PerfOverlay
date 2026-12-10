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

        /// <summary>诊断用：底部三个按钮（左：打开 GitHub；右：立即更新 + 检查更新）。</summary>
        public System.Windows.FrameworkElement[] ActionButtons()
        {
            return new System.Windows.FrameworkElement[] { BtnRepo, BtnDownload, BtnCheck };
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
            // 必须落在同目录：跨卷时最后的 File.Move 会失败
            string tmp = exe + ".new";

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

            string backup;
            if (!UpdateChecker.SwapExecutable(exe, tmp, out backup, out error))
            {
                UpdateChecker.TryDeleteQuiet(tmp);
                Fail(error);
                return;
            }

            SetStatus(L10n.T("L.UpdRestarting"), "#FF1F9D55", "#FF5CC98B");

            if (!UpdateChecker.LaunchUpdated(exe, out error))
            {
                // 新进程没起来：把旧文件改回来，别让用户面前只剩一个没在跑的新 exe
                UpdateChecker.Rollback(exe, backup);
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
            var checkScreen = Box(BtnCheck, this);
            bool hasDownload = BtnDownload.Visibility == Visibility.Visible;
            var dlScreen = hasDownload ? Box(BtnDownload, this) : new Rect();

            double gap = hasDownload
                ? dlScreen.Left - repoScreen.Right
                : checkScreen.Left - repoScreen.Right;
            sb.AppendLine("leftButton = [" + repoScreen.Left.ToString("F1") + ".." + repoScreen.Right.ToString("F1") + "]");
            sb.AppendLine("rightGroup = [" + (hasDownload ? dlScreen.Left : checkScreen.Left).ToString("F1")
                          + ".." + checkScreen.Right.ToString("F1") + "]");
            sb.AppendLine("gap = " + gap.ToString("F1") + " => " + (gap >= 0 ? "OK" : "OVERLAP"));
            sb.AppendLine("downloadVisible = " + hasDownload);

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

            // 按钮不许被压窄：先用布局期 ActualWidth 记账，再拿 Measure(∞) 的期望宽度比
            foreach (var b in new[] { BtnRepo, BtnDownload, BtnCheck })
            {
                if (b.Visibility != Visibility.Visible) continue;
                double actual = b.ActualWidth;
                b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                bool ok = actual + 0.5 >= b.DesiredSize.Width;
                sb.AppendLine("btn[" + b.Content + "] actual=" + actual.ToString("F1")
                              + " need=" + b.DesiredSize.Width.ToString("F1")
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
