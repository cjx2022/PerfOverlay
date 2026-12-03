using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 版本与更新：报当前版本，向 GitHub 查一次最新版本，
    /// 需要时可以一键下载并替换成新版 exe。
    ///
    /// 替换不是在本进程里做的 —— 常驻托盘的程序自己删不掉自己的映像，
    /// 下载校验完成后会拉起同一个 exe 的 --apply-update 分支去干替换的活，
    /// 本进程随即退出（见 UpdateChecker.Apply）。
    /// </summary>
    public partial class AboutWindow : Window
    {
        private bool _busy;
        private UpdateResult _result;
        private CancellationTokenSource _cancel;
        private bool _installing;

        /// <summary>诊断用：底部按钮（左：打开 GitHub；右：前往下载 / 立即更新 / 检查更新）。</summary>
        public System.Windows.FrameworkElement[] ActionButtons()
        {
            return new System.Windows.FrameworkElement[] { BtnRepo, BtnDownload, BtnInstall, BtnCheck };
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
            if (_busy || _installing) return;
            _busy = true;
            _result = null;
            BtnCheck.IsEnabled = false;
            BtnCheck.Content = L10n.T("L.Checking");
            BtnInstall.Visibility = Visibility.Collapsed;
            BtnDownload.Visibility = Visibility.Collapsed;
            BarProgress.Visibility = Visibility.Collapsed;
            SetStatus(L10n.T("L.CheckingLatest"), "#FF7189A6", "#FFB9C8DA");
            RunCheckAsync();
        }

        /// <summary>探针用：当前状态文字。</summary>
        public string StatusText { get { return TxtStatus.Text; } }

        /// <summary>探针用：下载按钮是否已出现。</summary>
        public bool DownloadVisible { get { return BtnDownload.Visibility == Visibility.Visible; } }

        /// <summary>探针用：一键更新按钮是否已出现。</summary>
        public bool InstallVisible { get { return BtnInstall.Visibility == Visibility.Visible; } }

        /// <summary>探针用：结果落一个字符串，便于无头断言。</summary>
        public string ResultSummary
        {
            get
            {
                return string.Format("{0}|{1}|{2}|{3}", TxtStatus.Text,
                    DownloadVisible ? "download" : "nodownload",
                    InstallVisible ? "install" : "noinstall",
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
            BtnCheck.IsEnabled = true;
            BtnCheck.Content = L10n.T("L.CheckAgain");

            if (r == null)
            {
                SetStatus(L10n.T("L.CheckFailed"), "#FFC0392B", "#FFE08A80");
                BtnDownload.Visibility = Visibility.Collapsed;
                BtnInstall.Visibility = Visibility.Collapsed;
                return;
            }

            if (r.Failed)
            {
                SetStatus(r.Error, "#FFC0392B", "#FFE08A80");
                BtnDownload.Visibility = Visibility.Collapsed;
                BtnInstall.Visibility = Visibility.Collapsed;
                return;
            }

            _result = r;

            if (r.HasUpdate)
            {
                SetStatus(L10n.F("L.NewVersion", r.Latest, r.Current), "#FF2C6BF0", "#FF2C6BF0");
                // 有直链 + 摘要就给一键更新；缺一样就退回「前往下载」，
                // 让用户自己去 release 页拿，绝不装无法校验的文件。
                if (r.CanSelfUpdate)
                {
                    BtnInstall.Visibility = Visibility.Visible;
                    BtnDownload.Visibility = Visibility.Collapsed;
                }
                else
                {
                    BtnInstall.Visibility = Visibility.Collapsed;
                    BtnDownload.Visibility = Visibility.Visible;
                }
            }
            else
            {
                SetStatus(L10n.F("L.UpToDate", r.Current), "#FF1F9D55", "#FF5CC98B");
                BtnDownload.Visibility = Visibility.Collapsed;
                BtnInstall.Visibility = Visibility.Collapsed;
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

        private void OnOpenDownload(object sender, RoutedEventArgs e)
        {
            OpenUrl(UpdateChecker.ReleasesUrl);
        }

        private void OnOpenRepo(object sender, RoutedEventArgs e)
        {
            OpenUrl(UpdateChecker.RepoUrl);
        }

        /// <summary>
        /// 一键更新：下载 → 校验 → 拉起安装器 → 退出当前进程。
        ///
        /// 只有全部步骤都成功才退出；任何一步失败都留在窗口里报错并恢复按钮，
        /// 磁盘上最多多一个已校验的暂存文件，下次更新会覆盖它。
        /// </summary>
        private async void OnInstallUpdate(object sender, RoutedEventArgs e)
        {
            if (_installing || _busy || _result == null || !_result.CanSelfUpdate) return;

            _installing = true;
            _cancel = new CancellationTokenSource();
            BtnInstall.IsEnabled = false;
            BtnCheck.IsEnabled = false;
            BtnRepo.IsEnabled = false;
            BtnDownload.Visibility = Visibility.Collapsed;
            BarProgress.Visibility = Visibility.Visible;
            BarProgress.Value = 0;
            SetStatus(L10n.F("L.UpdDownloading", _result.Latest), "#FF2C6BF0", "#FF2C6BF0");

            var progress = new Progress<double>(p =>
            {
                if (p < 0)
                {
                    BarProgress.IsIndeterminate = true;
                }
                else
                {
                    BarProgress.IsIndeterminate = false;
                    BarProgress.Value = p;
                }
            });

            string stage = null;
            string error = null;
            try
            {
                var token = _cancel.Token;
                var found = _result;
                stage = await Task.Run(() => UpdateChecker.Download(found, p =>
                {
                    ((IProgress<double>)progress).Report(p);
                }, token));
            }
            catch (OperationCanceledException)
            {
                error = L10n.T("L.UpdCancelled");
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error != null || stage == null)
            {
                _installing = false;
                BarProgress.Visibility = Visibility.Collapsed;
                BarProgress.IsIndeterminate = false;
                BtnInstall.IsEnabled = true;
                BtnCheck.IsEnabled = true;
                BtnRepo.IsEnabled = true;
                SetStatus(string.IsNullOrEmpty(error) ? L10n.T("L.UpdFailed") : error, "#FFC0392B", "#FFE08A80");
                return;
            }

            SetStatus(L10n.T("L.UpdRestarting"), "#FF2C6BF0", "#FF2C6BF0");
            try
            {
                UpdateChecker.Install(stage, _result);
            }
            catch (Exception ex)
            {
                _installing = false;
                BarProgress.Visibility = Visibility.Collapsed;
                BtnInstall.IsEnabled = true;
                BtnCheck.IsEnabled = true;
                BtnRepo.IsEnabled = true;
                SetStatus(L10n.F("L.UpdLaunchFailed", ex.Message), "#FFC0392B", "#FFE08A80");
                return;
            }

            // 安装器已在跑，它要等本进程退出才动文件 —— 这里必须真的退出。
            try { Application.Current.Shutdown(0); }
            catch (Exception) { }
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

        protected override void OnClosed(EventArgs e)
        {
            try { if (_cancel != null) _cancel.Cancel(); } catch (Exception) { }
            base.OnClosed(e);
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
            bool hasInstall = BtnInstall.Visibility == Visibility.Visible;
            var dlScreen = hasInstall ? Box(BtnInstall, this)
                         : hasDownload ? Box(BtnDownload, this)
                         : new Rect();

            // 布局是两行：上行「下载 / 更新 + 重新检查」，下行「打开 GitHub」。
            // 所以「左右两组有没有撞」这条判据换成两条更贴事实的：
            //   ① 同一行里的按钮不许横向重叠；
            //   ② 上行的右端不许超出窗口可用宽度（曾经三按钮同排时就被压窄 8 DIP）。
            sb.AppendLine("leftButton = [" + repoScreen.Left.ToString("F1") + ".." + repoScreen.Right.ToString("F1") + "]");
            sb.AppendLine("rightGroup = [" + ((hasDownload || hasInstall) ? dlScreen.Left : checkScreen.Left).ToString("F1")
                          + ".." + checkScreen.Right.ToString("F1") + "]");

            double rowTop = (hasDownload || hasInstall) ? dlScreen.Top : checkScreen.Top;
            bool sameRowAsRepo = Math.Abs(rowTop - repoScreen.Top) < 4.0;
            double gap = (hasDownload || hasInstall)
                ? dlScreen.Left - repoScreen.Right
                : checkScreen.Left - repoScreen.Right;
            sb.AppendLine("gap = " + gap.ToString("F1") + " => " + (!sameRowAsRepo || gap >= 0 ? "OK" : "OVERLAP"));
            sb.AppendLine("buttonsOnTwoRows = " + (!sameRowAsRepo));
            sb.AppendLine("downloadVisible = " + hasDownload);
            sb.AppendLine("installVisible = " + hasInstall);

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
            foreach (var b in new[] { BtnRepo, BtnDownload, BtnInstall, BtnCheck })
            {
                if (b.Visibility != Visibility.Visible) continue;
                double actual = b.ActualWidth;
                b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                // DesiredSize 含 Margin，ActualWidth 不含 —— 直接比会把我自己加的右边距
                // 算成「被压窄 8 DIP」。两边都归到「内容宽度」再比。
                double need = b.DesiredSize.Width - b.Margin.Left - b.Margin.Right;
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
