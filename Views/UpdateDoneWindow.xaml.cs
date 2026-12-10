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

        private UpdateDoneWindow(string fromVersion, string toVersion, string renamedFrom)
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

            PreviewKeyDown += OnKeyDown;
            ContentRendered += (s, e) => Place();
        }

        /// <summary>入口。提示失败最多是「没看到这句话」，绝不许影响主程序启动。</summary>
        public static void ShowDone(string fromVersion, string toVersion, string renamedFrom)
        {
            try { new UpdateDoneWindow(fromVersion, toVersion, renamedFrom).Show(); }
            catch (Exception) { }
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
    }
}
