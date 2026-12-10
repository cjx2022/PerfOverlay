using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 更新成功后的弹窗。更新是一次「自己换掉自己再重启」的操作，用户看不见任何过程，
    /// 只有这一个窗口能证明它真的成了——所以是弹窗，不是一闪而过的小卡片。
    ///
    /// 为什么不用系统通知：专注助手/勿扰会把它静音，看不到等于没提示。
    /// 为什么不用 MessageBox：它会抢焦点、用系统样式、还放不下「打开文件夹」这种能自证的操作。
    /// 这里用 ShowActivated=False + 居中 + Topmost：看得见，但不打断正在玩/正在敲字的人。
    /// </summary>
    public partial class UpdateDoneWindow : Window
    {
        private readonly string _exe;

        private UpdateDoneWindow(string fromVersion, string toVersion, string renamedFrom, string fixedCount)
        {
            InitializeComponent();
            _exe = UpdateChecker.CurrentExePath;
            string fileName = _exe == "" ? "" : Path.GetFileName(_exe);

            TxtTitle.Text = L10n.T("L.UpdateDoneTitle");
            TxtBody.Text = string.IsNullOrEmpty(fromVersion)
                ? L10n.F("L.UpdateDoneBody", "?", toVersion)
                : L10n.F("L.UpdateDoneBody", fromVersion, toVersion);
            TxtFile.Text = L10n.F("L.UpdateDoneFile", fileName);

            // 只有真的换了文件名才提快捷方式那件事；同名替换说这句只会让人白找。
            bool renamed = !string.IsNullOrEmpty(renamedFrom)
                           && !string.Equals(renamedFrom, fileName, StringComparison.OrdinalIgnoreCase);
            TxtTip.Text = renamed ? L10n.T("L.UpdateDoneTip") : "";
            TxtTip.Visibility = renamed ? Visibility.Visible : Visibility.Collapsed;

            // fixedCount 形如 "2/0"（改成功几个 / 改不了几个）；空串表示这次没走重指流程。
            string sc = "";
            if (renamed && !string.IsNullOrEmpty(fixedCount))
            {
                string[] parts = fixedCount.Split('/');
                int ok = 0, bad = 0;
                int.TryParse(parts.Length > 0 ? parts[0] : "", out ok);
                if (parts.Length > 1) int.TryParse(parts[1], out bad);

                if (ok > 0) sc = L10n.F("L.UpdateDoneFixed", ok);
                else sc = L10n.T("L.UpdateDoneFixNone");
                if (bad > 0) sc += " " + L10n.F("L.UpdateDoneFixFail", bad);
            }
            TxtShortcut.Text = sc;
            TxtShortcut.Visibility = string.IsNullOrEmpty(sc) ? Visibility.Collapsed : Visibility.Visible;

            PreviewKeyDown += OnKeyDown;
            Loaded += (s, e) => { FitHeight(); Place(); };
            ContentRendered += (s, e) => Place();
        }

        /// <summary>
        /// 按内容自然高度定窗口高度。
        ///
        /// 不用 SizeToContent=Height：它只在第一次测量时算一次，而这里的正文是
        /// TextWrapping=Wrap 的长句 —— 换行后的行数要等按实际宽度排完才知道，
        /// 于是窗口高度按「少的那个」定下来，按钮下沿就被切掉。中英文各量一次都能复现。
        /// 改成：给 Border 一个「宽度固定、高度无限」的测量，拿到真实自然高度再定 Height。
        /// </summary>
        private void FitHeight()
        {
            try
            {
                RootBorder.Measure(new Size(Width, double.PositiveInfinity));
                double need = RootBorder.DesiredSize.Height;
                if (need <= 0) return;
                // +4：布局取整 + 描边在 125%/150% 缩放下可能多占 1~2 像素，
                // 宁可在底部多留 2 像素，也不要让按钮的圆角被窗口边缘切一口。
                Height = Math.Ceiling(need) + 4;
                UpdateLayout();
            }
            catch (Exception) { }
        }

        /// <summary>整块面板都能拖（无标题栏的窗口必须自带抓手）。点在按钮上不会走到这里。</summary>
        private void OnDragWindow(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); }
            catch (Exception) { }
        }

        /// <summary>入口。提示失败最多是「没看到这句话」，绝不许影响主程序启动。</summary>
        public static void ShowDone(string fromVersion, string toVersion, string renamedFrom, string fixedCount)
        {
            try { new UpdateDoneWindow(fromVersion, toVersion, renamedFrom, fixedCount).Show(); }
            catch (Exception) { }
        }

        /// <summary>几何探针用：拿到窗口对象但不 Show，交给 App 设成不可见再显示。</summary>
        internal static UpdateDoneWindow ForProbe(string fromVersion, string toVersion, string renamedFrom,
                                                  string fixedCount = "2/0")
        {
            return new UpdateDoneWindow(fromVersion, toVersion, renamedFrom, fixedCount);
        }

        /// <summary>工作区居中、略偏上：挡住正中会烦人，偏上更接近「通知」的视线位置。</summary>
        private void Place()
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Left + (wa.Width - ActualWidth) / 2;
                Top = wa.Top + Math.Max(24, (wa.Height - ActualHeight) * 0.28);
            }
            catch (Exception) { }
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape || e.Key == Key.Enter) Close();
        }

        private void OnOk(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnOpenFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_exe != "")
                    Process.Start("explorer.exe", "/select,\"" + _exe + "\"");
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 几何报告：按钮下沿是否被窗口边缘切掉、面板自然高度与实际高度差多少。
        /// 这几条只能量，不能靠截图「看着还行」—— 上一版就是这么漏掉被切 6 像素的。
        /// </summary>
        public string GeometryReport()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                UpdateLayout();
                RootBorder.Measure(new Size(Width, double.PositiveInfinity));
                double natural = Math.Ceiling(RootBorder.DesiredSize.Height);

                sb.AppendLine("window   = " + ActualWidth.ToString("F1") + " x " + ActualHeight.ToString("F1"));
                sb.AppendLine("panel    = " + RootBorder.ActualWidth.ToString("F1") + " x "
                              + RootBorder.ActualHeight.ToString("F1")
                              + "   自然高 = " + natural.ToString("F1"));
                sb.AppendLine("fit      = " + (ActualHeight + 0.5 >= natural ? "高度够 OK" : "高度不足 OVERFLOW"));

                foreach (var b in new System.Windows.Controls.Button[] { BtnFolder, BtnOk })
                {
                    var p = b.TranslatePoint(new Point(0, 0), this);
                    double bottom = p.Y + b.ActualHeight;
                    double slack = ActualHeight - bottom;
                    sb.AppendLine("btn[" + b.Content + "] top=" + p.Y.ToString("F1")
                                  + " h=" + b.ActualHeight.ToString("F1")
                                  + " bottom=" + bottom.ToString("F1")
                                  + " 距下沿=" + slack.ToString("F1")
                                  + " => " + (slack >= 1 ? "OK" : "CROPPED"));
                }

                // 两按钮与右边缘的间距：贴边到 0 也算画坏
                var op = BtnOk.TranslatePoint(new Point(0, 0), this);
                double rightSlack = ActualWidth - (op.X + BtnOk.ActualWidth);
                sb.AppendLine("右侧留白 = " + rightSlack.ToString("F1") + " => " + (rightSlack >= 1 ? "OK" : "CROPPED"));
            }
            catch (Exception ex) { sb.AppendLine("GEOMETRY FAILED: " + ex.Message); }
            return sb.ToString();
        }
    }
}
