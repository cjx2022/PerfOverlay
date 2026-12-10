using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 更新后的一次性提示：告诉用户已经换到新版本，并点明磁盘上的文件名不会跟着变。
    ///
    /// 为什么不用托盘气泡：Windows 的通知会被「专注助手 / 勿扰」直接吞掉，
    /// 用户看不到就等于没提示。为什么不用 MessageBox：更新成功是好事，
    /// 不该给一个必须点「确定」的模态窗。
    /// 存活 3.8 秒后淡出，期间点一下可立即关闭；不抢焦点（ShowActivated=False）。
    /// </summary>
    public partial class UpdateToastWindow : Window
    {
        private readonly DispatcherTimer _timer;

        public UpdateToastWindow(string version)
        {
            InitializeComponent();
            TxtToast.Text = L10n.F("L.UpdatedToast", version);
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.8) };
            _timer.Tick += (s, e) => { _timer.Stop(); FadeOut(); };
            ContentRendered += (s, e) => { Place(); _timer.Start(); };
        }

        /// <summary>入口。任何异常都不许影响主程序启动 —— 提示失败最多是「没看到这句话」。</summary>
        public static void ShowUpdated(string version)
        {
            try { new UpdateToastWindow(version).Show(); }
            catch (Exception) { }
        }

        /// <summary>贴工作区右下角。WorkArea 本身就是 DIP，不用再做 DPI 换算。</summary>
        private void Place()
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Right - ActualWidth - 24;
                Top = wa.Bottom - ActualHeight - 24;
            }
            catch (Exception) { }
        }

        private void FadeOut()
        {
            var anim = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(280));
            anim.Completed += (s, e) => { try { Close(); } catch (Exception) { } };
            BeginAnimation(OpacityProperty, anim);
        }

        private void OnClickClose(object sender, MouseButtonEventArgs e)
        {
            _timer.Stop();
            FadeOut();
        }
    }
}
