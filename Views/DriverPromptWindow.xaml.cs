using System;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 「CPU 温度需要一次安装」的提示窗。
    ///
    /// 这里的分寸很关键：程序自己**绝不**偷偷装东西。用户在设置面板看到感叹号、
    /// 点开、读完说明、按下「下载并安装」，才会有下面这一串动作：
    ///   下载官方安装器 → 校验 PE + 数字签名者 → 以管理员身份 -install -silent → 验证设备可开
    /// 任何一步失败都如实显示原因，不重试、不换源、不静默降级。
    /// </summary>
    public partial class DriverPromptWindow : Window
    {
        public enum Mode
        {
            /// <summary>还没装：主按钮是「下载并安装」。</summary>
            Install,
            /// <summary>装好了但当前不是管理员：主按钮是「以管理员身份重启」。</summary>
            Elevate,
            /// <summary>装完了：主按钮变「完成」，1 秒后自己关。</summary>
            Done
        }

        private Mode _mode;
        private readonly Action _onInstalled;
        private bool _busy;

        private DriverPromptWindow(Mode mode, Action onInstalled)
        {
            InitializeComponent();
            _onInstalled = onInstalled;
            ApplyMode(mode);
        }

        /// <summary>诊断用：造一个实例量布局。挪到屏幕外 + 全透明，且不进模态。</summary>
        internal static DriverPromptWindow CreateForAudit(Mode mode)
        {
            var w = new DriverPromptWindow(mode, null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4200,
                Top = 0,
                Opacity = 0
            };
            return w;
        }

        /// <summary>诊断用：底部两个按钮。英文文案比中文长得多，固定 432 宽下最容易挤在一起。</summary>
        public System.Windows.FrameworkElement[] ActionButtons()
        {
            return new System.Windows.FrameworkElement[] { BtnCancel, BtnPrimary };
        }

        /// <summary>打开提示窗（模态）。onInstalled 在安装成功后调用，用于刷新采集端状态。</summary>
        public static void ShowPrompt(Window owner, Mode mode, Action onInstalled)
        {
            var w = new DriverPromptWindow(mode, onInstalled);
            if (owner != null && owner.IsVisible) w.Owner = owner;
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.ShowDialog();
        }

        // ==================================================================

        private void ApplyMode(Mode mode)
        {
            _mode = mode;

            switch (mode)
            {
                case Mode.Elevate:
                    TxtHead.Text = L10n.T("L.DrvElevateHead");
                    TxtBody.Text = L10n.T("L.DrvElevateBody");
                    BtnPrimary.Content = L10n.T("L.DrvElevateBtn");
                    break;

                case Mode.Done:
                    TxtHead.Text = L10n.T("L.DrvReadyHead");
                    TxtBody.Text = L10n.T("L.DrvReadyBody");
                    BtnPrimary.Content = L10n.T("L.Done");
                    break;

                default:
                    TxtHead.Text = L10n.T("L.DrvInstallHead");
                    TxtBody.Text = BuildInstallText();
                    BtnPrimary.Content = L10n.T("L.DrvInstallBtn");
                    break;
            }
        }

        private static string BuildInstallText()
        {
            string vendor = PawnIoCpuTemp.IsIntel ? "Intel" : "AMD";
            string source = PawnIoCpuTemp.IsIntel
                ? L10n.T("L.DrvSourceMsr")
                : L10n.T("L.DrvSourceSmn");

            return L10n.F("L.DrvBody", vendor, source);
        }

        private void SetStatus(string text, bool isError)
        {
            BoxStatus.Visibility = Visibility.Visible;
            // 一律走资源引用：new 一个固定画刷会在换主题后留下「红底浅字」这种半旧配色
            BoxStatus.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
                isError ? "DangerSoft" : "SoftBox");
            TxtStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
                isError ? "Danger" : "TextPrimary");
            TxtStatus.Text = text;
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            BtnPrimary.IsEnabled = !busy;
            BtnCancel.IsEnabled = !busy;
        }

        // ==================================================================
        // 交互
        // ==================================================================

        private void OnPrimaryClick(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            switch (_mode)
            {
                case Mode.Done:
                    Close();
                    return;

                case Mode.Elevate:
                    RestartElevated();
                    return;

                default:
                    StartInstall();
                    return;
            }
        }

        private void RestartElevated()
        {
            SetBusy(true);
            SetStatus(L10n.T("L.DrvRequestAdmin"), false);

            // 复用程序已有的提权链路：与「以管理员身份启动」按钮同一条路
            string err = PrivilegeHelper.RestartElevated("--startup --takeover");
            if (err == null)
            {
                Application.Current.Shutdown();
                return;
            }

            SetBusy(false);
            SetStatus(L10n.F("L.DrvElevateFail", err), true);
        }

        private void StartInstall()
        {
            SetBusy(true);
            SetStatus(L10n.T("L.DrvDownloading"), false);
            BtnPrimary.Content = L10n.T("L.DrvInstalling");

            // 网络下载 + 安装器等待都是阻塞调用，扔后台线程，别冻住界面
            var t = new Thread(InstallWorker) { IsBackground = true, Name = "PerfOverlay.PawnIoInstall" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        private void InstallWorker()
        {
            string why;

            string path = PawnIoInstaller.EnsureSetup(out why);
            if (path == null)
            {
                Fail(L10n.F("L.DrvDownloadFail", why, PawnIoInstaller.OfficialUrl, PawnIoInstaller.CachePath));
                return;
            }

            Ui(() => SetStatus(L10n.T("L.DrvInstallingDrv"), false));

            string err = PawnIoInstaller.Install(path);
            if (err != null)
            {
                // err 自带「安装未生效：…（诊断：…）」这类完整描述，不要再加前缀
                Fail(err);
                return;
            }

            Ui(() =>
            {
                if (_onInstalled != null)
                {
                    try { _onInstalled(); } catch (Exception) { }
                }
            });

            // 装完再验一遍：设备能打开才叫真的可用（-silent 下退出码不代表什么）
            string openWhy;
            bool usable = false;
            try { usable = PawnIoInstaller.CanOpenDevice(out openWhy); }
            catch (Exception) { openWhy = ""; }

            if (usable)
            {
                Ui(() =>
                {
                    ApplyMode(Mode.Done);
                    SetStatus(L10n.T("L.DrvInstallDone"), false);
                    SetBusy(false);
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
                    timer.Tick += delegate
                    {
                        timer.Stop();
                        Close();
                    };
                    timer.Start();
                });
            }
            else
            {
                Ui(() =>
                {
                    ApplyMode(Mode.Elevate);
                    SetStatus(L10n.F("L.DrvNoAccess", openWhy), false);
                    SetBusy(false);
                });
            }
        }

        private void Fail(string message)
        {
            Ui(() =>
            {
                BtnPrimary.Content = L10n.T("L.DrvRetry");
                SetBusy(false);
                SetStatus(message, true);
            });
        }

        private void Ui(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else Dispatcher.Invoke(action);
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            Close();
        }

        private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            try { DragMove(); } catch (Exception) { }
        }
    }
}
