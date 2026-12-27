using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PerfOverlay.Services;

namespace PerfOverlay.Views
{
    /// <summary>
    /// 确认弹窗：替换系统 MessageBox 的主题化小窗。
    /// 系统 MessageBox 用 OS 自己的样式，不跟面板主题、不跟深浅色，按钮默认还是「是」。
    /// 这里用和设置面板同一张主题底（PanelSurface / PanelGloss + PanelTheme 资源），
    /// 标题 / 正文 / 按钮文案走语言字典；默认按钮固定为「取消」——回车、Esc、关窗都不会重置。
    /// </summary>
    public partial class ConfirmWindow : Window
    {
        /// <summary>对话框结果：true = 用户点了确认按钮。</summary>
        public bool Result { get; private set; }

        private ConfirmWindow(string panelTheme, string title, string message, string confirmText, string cancelText)
        {
            InitializeComponent();
            TxtTitle.Text = title;
            TxtMessage.Text = message;
            BtnConfirm.Content = confirmText;
            BtnCancel.Content = cancelText;
            PanelTheme.Apply(PanelSurface, PanelGloss, panelTheme);
            Loaded += (s, e) =>
            {
                FitHeight();
                CenterOnOwner();
                BtnCancel.Focus();
            };
        }

        /// <summary>
        /// 「恢复默认」的二次确认：确认返回 true；取消 / Esc / 关窗返回 false。
        /// 主题取当前设置面板的主题，弹窗与面板同一张皮。
        /// </summary>
        public static bool AskReset(Window owner, string panelTheme)
        {
            var w = new ConfirmWindow(
                string.IsNullOrEmpty(panelTheme) ? PanelTheme.Sky : panelTheme,
                L10n.T("L.ResetDefaults"),
                L10n.T("L.ResetDefaultsConfirm"),
                L10n.T("L.ResetDefaults"),
                L10n.T("L.Cancel"));
            if (owner != null)
            {
                w.Owner = owner;
                w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            w.ShowDialog();
            return w.Result;
        }

        /// <summary>探针入口：拿到窗口但不 Show（不看主题以外的东西）。</summary>
        internal static ConfirmWindow ForProbe(string panelTheme)
        {
            return new ConfirmWindow(
                string.IsNullOrEmpty(panelTheme) ? PanelTheme.Sky : panelTheme,
                L10n.T("L.ResetDefaults"),
                L10n.T("L.ResetDefaultsConfirm"),
                L10n.T("L.ResetDefaults"),
                L10n.T("L.Cancel"));
        }

        /// <summary>截图探针用：整窗主题表面。</summary>
        internal FrameworkElement SurfaceElement { get { return PanelSurface; } }

        /// <summary>探针用：模拟点击「取消 / 恢复默认」，返回 Result 并关窗。</summary>
        internal bool ClickForProbe(bool confirm)
        {
            if (confirm) BtnConfirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else BtnCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Result;
        }

        /// <summary>
        /// 按内容自然高度定窗口高度。
        /// 不用 SizeToContent=Height：换行文本要等按固定宽度排完才知道行数，
        /// 上一版就是这样把底部按钮切掉 6 像素的。这里按面板宽度量出自然高再定 Height。
        /// </summary>
        private void FitHeight()
        {
            try
            {
                PanelSurface.Measure(new Size(Width, double.PositiveInfinity));
                double need = PanelSurface.DesiredSize.Height;
                if (need <= 0) return;
                Height = Math.Ceiling(need) + 4;
                UpdateLayout();
            }
            catch (Exception) { }
        }

        private void CenterOnOwner()
        {
            try
            {
                if (Owner != null)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = Owner.Left + Math.Max(0, (Owner.ActualWidth - ActualWidth) / 2);
                    Top = Owner.Top + Math.Max(0, (Owner.ActualHeight - ActualHeight) / 2);
                }
            }
            catch (Exception) { }
        }

        private void OnDragWindow(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); }
            catch (Exception) { }
        }

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            Result = false;
            Close();
        }

        private void OnConfirm(object sender, RoutedEventArgs e)
        {
            Result = true;
            Close();
        }

        /// <summary>
        /// 几何 / 语义自检：窗口高度是否包住按钮、按钮有没有压边或互相重叠、
        /// 文本有没有越界、默认按钮是不是「取消」。
        /// </summary>
        public string GeometryReport()
        {
            var sb = new StringBuilder();
            try
            {
                UpdateLayout();
                PanelSurface.Measure(new Size(Width, double.PositiveInfinity));
                double natural = Math.Ceiling(PanelSurface.DesiredSize.Height);
                sb.AppendLine("window   = " + ActualWidth.ToString("F1") + " x " + ActualHeight.ToString("F1"));
                sb.AppendLine("panel    = " + PanelSurface.ActualWidth.ToString("F1") + " x "
                              + PanelSurface.ActualHeight.ToString("F1")
                              + "   自然高 = " + natural.ToString("F1"));
                sb.AppendLine("fit      = " + (ActualHeight + 0.5 >= natural ? "高度够 OK" : "高度不足 OVERFLOW"));

                double maxBottom = 0, prevRight = double.MinValue, minGap = double.MaxValue;
                foreach (var b in new[] { BtnCancel, BtnConfirm })
                {
                    var p = b.TranslatePoint(new Point(0, 0), this);
                    double bottom = p.Y + b.ActualHeight;
                    if (bottom > maxBottom) maxBottom = bottom;
                    if (prevRight > double.MinValue)
                    {
                        double gap = p.X - prevRight;
                        if (gap < minGap) minGap = gap;
                    }
                    prevRight = p.X + b.ActualWidth;
                    double slack = ActualHeight - bottom;
                    sb.AppendLine("btn[" + b.Content + "] top=" + p.Y.ToString("F1")
                                  + " h=" + b.ActualHeight.ToString("F1")
                                  + " bottom=" + bottom.ToString("F1")
                                  + " 距下沿=" + slack.ToString("F1")
                                  + " => " + (slack >= 1 ? "OK" : "CROPPED"));
                }
                double rightSlack = ActualWidth - prevRight;
                sb.AppendLine("buttonRow gap=" + minGap.ToString("F1") + " 右侧留白=" + rightSlack.ToString("F1")
                              + " => " + (minGap >= 0 && rightSlack >= 1 ? "OK" : "OVERLAP"));

                var mp = TxtMessage.TranslatePoint(new Point(0, 0), this);
                double msgRightSlack = ActualWidth - (mp.X + TxtMessage.ActualWidth);
                sb.AppendLine("message  宽=" + TxtMessage.ActualWidth.ToString("F1")
                              + " 右侧留白=" + msgRightSlack.ToString("F1")
                              + " => " + (msgRightSlack >= 1 ? "OK" : "OVERFLOW"));

                bool btnTextOk = BtnCancel.Content != null && BtnConfirm.Content != null
                                 && !string.IsNullOrEmpty(BtnCancel.Content.ToString())
                                 && !string.IsNullOrEmpty(BtnConfirm.Content.ToString());
                bool titleOk = !string.IsNullOrEmpty(TxtTitle.Text)
                               && TxtTitle.Text.IndexOf("L.", StringComparison.Ordinal) != 0
                               && TxtMessage.Text.IndexOf("L.", StringComparison.Ordinal) != 0;
                sb.AppendLine("texts    title=" + (titleOk ? "OK" : "FAIL")
                              + " buttons=" + (btnTextOk ? "OK" : "FAIL"));

                bool defaultOk = BtnCancel.IsDefault && BtnCancel.IsCancel && !BtnConfirm.IsDefault;
                sb.AppendLine("defaults 取消=默认+Esc / 确认=false => " + (defaultOk ? "OK" : "FAIL"));
            }
            catch (Exception ex) { sb.AppendLine("GEOMETRY FAILED: " + ex.Message); }
            return sb.ToString();
        }
    }
}
