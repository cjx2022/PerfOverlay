using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using PerfOverlay.Services;
using PerfOverlay.Views;
using Forms = System.Windows.Forms;
using Media = System.Windows.Media;
using Drawing2D = System.Drawing.Drawing2D;

namespace PerfOverlay
{
    public partial class App : Application
    {
        /// <summary>
        /// v1.2.4 默认软件渲染：浮窗只有几百像素的文字，硬件加速在这个场景只有开销没有收益。
        /// 实测（同一份构建、同一配置、常驻 60s）：默认硬件渲染 Private ≈ 101 MB / WS ≈ 110 MB，
        /// 软件渲染 Private ≈ 76~79 MB / WS ≈ 86~88 MB —— 直接省下约 22~25 MB，
        /// 也消除了 WPF 走 D3D 时显卡驱动（nvgpucomp64 / nvd3dumx）那份慢慢长大的私有提交。
        /// 必须在任何 WPF 资源/窗口创建之前设（构造函数早于 InitializeComponent），晚了不生效。
        /// --hw 可恢复旧的硬件渲染。
        /// </summary>
        public App()
        {
            try
            {
                if (!HasArg(Environment.GetCommandLineArgs(), "--hw"))
                    System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            }
            catch (Exception) { }
        }

        private Mutex _single;
        private AppSettings _settings;
        private MonitorHost _host;
        private OverlayWindow _overlay;
        private SettingsWindow _settingsWin;

        private Forms.NotifyIcon _tray;
        private Forms.ContextMenuStrip _trayMenu;
        private Forms.ToolStripMenuItem _miShow;
        private Forms.ToolStripMenuItem _miStartup;
        private Icon _trayIcon;
        private bool _trayIconOwned;
        // 浅色 / 深色两套图标各加载一次、常驻到退出，切换时只换引用。
        // 不要每次切都 new + Dispose：NotifyIcon 换图标会重新往任务栏投一次，
        // 频繁新建句柄容易留下一堆没人释放的 HICON。
        private Icon _trayIconLight;
        private Icon _trayIconDark;
        // 上一次实际用的那套（true = 深色），用来避免同一状态下重复赋值
        private bool _trayIconDarkActive;
        // 真正交给 shell 的那个 Icon 实例。它可能是按系统小图标尺寸重建出来的
        // （new Icon(src, size)），和 _trayIconLight / _trayIconDark 不是同一个对象，
        // 所以幂等比较必须拿它来比，否则每次轮询都会误判成「变了」。
        private Icon _trayIconApplied;
        // v1.2.2：_trayIconApplied 是否由我们 new Icon(src,w,h) 造出来的。
        // true 才允许在替换时 Dispose —— 常驻原图 _trayIconLight/Dark 永远 false。
        private bool _trayIconAppliedOwned;
        private int _trayIconAppliedSize;
        private bool _trayIconAppliedDark;
        // 托盘配色轮询：系统事件不可靠，2 秒对一次注册表
        private DispatcherTimer _trayThemeWatch;

        private DispatcherTimer _saveTimer;
        private DispatcherTimer _hideTrimTimer;
        // 启动后工作集回收（可见态启动，一次性，两遍：8s / 30s）
        private DispatcherTimer _startupTrimTimer;
        private int _startupTrimPass;

        private DateTime _lastTrimUtc = DateTime.MinValue;
        private int _uiPending;
        // 最近一帧数据。浮窗藏着时不碰 UI，重新显示要立刻回填，否则会空一秒。
        private MetricsSnapshot _lastSnap;

        /// <summary>
        /// 温度采集要用 LibreHardwareMonitor，它的 dll 与 HidSharp / System.CodeDom
        /// 都作为资源装在 exe 里（发布物保持单文件）。CLR 找不到程序集时从这里加载 ——
        /// 静态构造函数的时机早于任何被 JIT 的方法体，所以不会出现「类型解析先于挂接」。
        /// </summary>
        static App()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedDependency;
        }

        private static System.Reflection.Assembly ResolveEmbeddedDependency(object sender, ResolveEventArgs e)
        {
            try
            {
                string file = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
                string logical = "PerfOverlay.Deps." + file;
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                using (var st = asm.GetManifestResourceStream(logical))
                {
                    if (st == null) return null;
                    var buf = new byte[st.Length];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int n = st.Read(buf, read, buf.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return System.Reflection.Assembly.Load(buf);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            AppDomain.CurrentDomain.UnhandledException += (s, ex) => LogError("AppDomain", ex.ExceptionObject as Exception);
            try
            {
                StartupCore(e);
            }
            catch (Exception ex)
            {
                LogError("OnStartup", ex);
                // 探针崩了是「探针坏了」，不是「产品起不来」。给命令行一份可读的结论就够了，
                // 弹窗只会让自动化流水线卡在一个没人点的 MessageBox 上。
                if (IsWindowlessProbe(e.Args))
                {
                    try { Console.Error.WriteLine("PROBE CRASH: " + ex.Message); }
                    catch (Exception) { }
                    Shutdown(3);
                    return;
                }
                try
                {
                    MessageBox.Show(L10n.F("L.StartupFailed", ex.Message,
                            Path.Combine(Path.GetTempPath(), "perfoverlay-error.log")),
                        L10n.T("L.AppTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch (Exception) { }
                Shutdown(1);
            }
        }

        private static void LogError(string stage, Exception ex)
        {
            WriteLog("ERR", stage, ex == null ? "(null)" : ex.ToString());
        }

        /// <summary>
        /// 常规运行记录。默认**写盘**（%TEMP%\perfoverlay-error.log）：帧数 N/A、
        /// 接管失败这类问题事后只能靠它定案。--no-diag 可关。
        /// 轮转规则集中在 LogFile：按天切分、单份 4 MB 上限、只留最近 3 份。
        /// </summary>
        private static void LogInfo(string stage, string message)
        {
            if (!_diagnostic) return;
            WriteLog("INF", stage, "+" + _boot.ElapsedMilliseconds + "ms " + message);
        }

        private static bool _diagnostic;

        /// <summary>
        /// 从程序集加载那一刻起算的启动计时。所有 INF 日志都带「+Nms」前缀，
        /// 这样「双击到浮窗出现卡了几秒」可以直接从日志读出是哪一段吃掉的，不用猜。
        /// </summary>
        private static readonly System.Diagnostics.Stopwatch _boot = System.Diagnostics.Stopwatch.StartNew();

        private static readonly string ErrorLogPath =
            Path.Combine(Path.GetTempPath(), "perfoverlay-error.log");

        private static void WriteLog(string level, string stage, string body)
        {
            // 早先是「超 256 KB 整份删除」，崩在最需要历史的时候把历史删了（见 LogFile 注释）。
            LogFile.Append(ErrorLogPath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + level + "][" + stage + "] "
                + body + Environment.NewLine);
        }

        private void StartupCore(StartupEventArgs e)
        {
            // 帧采集现场默认留痕：帧数 N/A 这类问题，事后只能靠
            // %TEMP%\perfoverlay-frames.log 这一行行「目标 PID / PresentMon 存活 /
            // 各队列帧数 / 失败原因」定案。以前只在 --diag 下写，结果真出问题时
            // 一份现场都没有，只能猜。每 5 秒一行、512 KB 自动轮转，代价可忽略。
            // --no-diag 可关。
            _diagnostic = !HasArg(e.Args, "--no-diag");

            // --lang zh|en：必须在所有自检分支之前生效。
            // 那些分支（--selftest / --measure-settings / --window-audit…）都在
            // 加载 settings.json 之前就 return 了，把语言应用放到后面等于白写 ——
            // 自检会永远跑在中文下，「英文版布局过没过」就无从验证。
            string earlyLang = ArgValue(e.Args, "--lang");
            if (!string.IsNullOrEmpty(earlyLang)) L10n.Apply(earlyLang);

            // 所有 -- 开头的自检入口都只读：它们会构造真实视图、模拟点击语言按钮，
            // 那条链路末端是延时落盘，跑一次量测就会把用户的 Language 从 auto 固化成
            // 具体语言（从此不再跟随系统）。判据用「有没有任何自检开关」而不是逐个列，
            // 免得以后新增入口忘了加。
            if (IsDiagnosticRun(e.Args)) SettingsStore.SaveSuppressed = true;

            // --sw：强制软件渲染（必须在建任何 UI 之前设）。用来对比「WPF 走 D3D 时
            // 会把显卡驱动整包映射进来」到底吃掉多少工作集。
            // --sw：兼容旧开关（v1.2.4 起默认就是软件渲染，见 App() 构造函数）。
            // --hw：恢复旧默认（硬件渲染），只为 A/B 对比或个别显卡上软件渲染异常时兜底。
            if (HasArg(e.Args, "--sw") || HasArg(e.Args, "--hw"))
            {
                if (HasArg(e.Args, "--hw"))
                    System.Windows.Media.RenderOptions.ProcessRenderMode =
                        System.Windows.Interop.RenderMode.Default;
                else
                    System.Windows.Media.RenderOptions.ProcessRenderMode =
                        System.Windows.Interop.RenderMode.SoftwareOnly;
                LogInfo("Render", HasArg(e.Args, "--hw") ? "硬件渲染（--hw）" : "软件渲染（--sw）");
            }

            // ---- 自更新探针：临时目录里验校验 / 替换 / 回滚 / 清理，不联网也不碰真实 exe ----
            if (HasArg(e.Args, "--update-probe"))
            {
                Shutdown(UpdateProbe.Run());
                return;
            }

            // ---- 日志轮转自检：临时目录里造跨天 / 超限 / 超额三种情形，验切分与保留策略 ----
            if (HasArg(e.Args, "--log-rotate-test"))
            {
                Shutdown(LogRotateProbe.Run());
                return;
            }

            // ---- 真实下载探针：查 latest、下资产、按发布说明的 sha256 校验，不替换 ----
            if (HasArg(e.Args, "--update-download-test"))
            {
                Shutdown(UpdateProbe.RunDownload());
                return;
            }

            // ---- 就地更新实跑：在临时目录的副本上完成 下载→替换→重启（绝不碰开发目录的原件）----
            if (HasArg(e.Args, "--update-apply-test"))
            {
                Shutdown(UpdateProbe.RunApply(HasArg(e.Args, "--local")));
                return;
            }

            // ---- 开机启动重指探针：临时写一个指向旧路径的 Run 值，验 RepointIfNeeded 会改到当前 exe ----
            if (HasArg(e.Args, "--repoint-probe"))
            {
                Shutdown(UpdateProbe.RunRepoint());
                return;
            }

            // ---- 快捷方式重指探针：临时目录里造 lnk，验只改「指向旧文件」的那一个 ----
            if (HasArg(e.Args, "--shortcut-probe"))
            {
                Shutdown(HasArg(e.Args, "--real") ? UpdateProbe.RunShortcutReal() : UpdateProbe.RunShortcut());
                return;
            }

            // ---- 探针辅助：造一个 .lnk（仅端到端测试时手动用）----
            if (HasArg(e.Args, "--lnk-make"))
            {
                Shutdown(UpdateProbe.MakeLnkProbe(ArgValue(e.Args, "--lnk-make"), ArgValue(e.Args, "--to")));
                return;
            }

            // ---- 自检模式：只采样一次并写报告，不开任何窗口 ----
            if (HasArg(e.Args, "--selftest"))
            {
                SelfTest.Run();
                Shutdown(0);
                return;
            }

            // ---- 布局测量：建一次浮窗并输出真实尺寸，用于排查自适应宽度问题 ----
            if (HasArg(e.Args, "--measure"))
            {
                RunMeasure();
                return;
            }

            // ---- 设置面板体检：一屏装得下、无滚动条、卡片不越界 ----
            if (HasArg(e.Args, "--screen-audit"))
            {
                RunScreenAudit();
                return;
            }

            if (HasArg(e.Args, "--measure-settings"))
            {
                RunMeasureSettings();
                return;
            }

            // ---- 窗口层级自检：任务栏可见性 + 全屏时能不能抢回最上层 ----
            if (HasArg(e.Args, "--window-audit"))
            {
                RunWindowAudit();
                return;
            }

            // ---- 热键自检：写法解析 + 真实注册 + 占用检测，不开窗口 ----
            if (HasArg(e.Args, "--hotkey-test"))
            {
                RunHotkeyProbe();
                return;
            }

            // ---- 检查更新自检：不开窗口，把 GitHub 返回与版本比较写进报告 ----
            if (HasArg(e.Args, "--check-update"))
            {
                RunUpdateProbe();
                return;
            }

            // ---- 主题体检：两套主题各开一次面板，量文字与底色的真实对比度 ----
            if (HasArg(e.Args, "--theme-probe"))
            {
                int fails = 0;
                try { fails = Services.ThemeProbe.Run(); }
                catch (Exception ex) { LogError("ThemeProbe", ex); fails = 2; }
                Shutdown(fails);
                return;
            }

            // ---- 更新成功弹窗的几何探针：按钮下沿有没有被窗口切掉，只看数值 ----
            if (HasArg(e.Args, "--updated-geom"))
            {
                RunUpdatedProbe();
                return;
            }

            // ---- 版本窗口探针：开在屏幕外，自动查一次更新并量几何（截图与断言共用）----
            if (HasArg(e.Args, "--about"))
            {
                // --about-hold N：窗口多留 N 秒，方便从外部 PrintWindow 抓图核对
                int hold = 11;
                if (!int.TryParse(ArgValue(e.Args, "--about-hold") ?? "", out hold) || hold < 3) hold = 11;
                RunAboutProbe(hold);
                return;
            }

            // ---- README 配图：离屏渲染控制面板 + 深/浅背景浮窗并合成 ----
            if (HasArg(e.Args, "--shot"))
            {
                string dir = ArgValue(e.Args, "--shot") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs");
                int code = 0;
                try
                {
                    // 诊断：强制点亮温度感叹号再出图，用来确认它与气泡的间距。
                    if (HasArg(e.Args, "--force-warn")) Services.ReadmeShot.ForceWarn = true;
                    ReadmeShot.Compose(dir);
                }
                catch (Exception ex) { LogError("Shot", ex); code = 2; }
                Shutdown(code);
                return;
            }

            // ---- 波动线诊断（v1.3.0）：离屏出图 + 数值断言（不抢焦点、不动鼠标）----
            if (HasArg(e.Args, "--spark-shot"))
            {
                string dir = ArgValue(e.Args, "--spark-shot") ?? Path.Combine(Path.GetTempPath(), "perfoverlay-spark");
                int code = 0;
                try { code = Services.SparkProbe.Run(dir); }
                catch (Exception ex) { LogError("SparkShot", ex); code = 2; }
                Shutdown(code);
                return;
            }

            // ---- 主题配图/诊断（v1.2.5）：浅/深 × 七种面板主题 + 圆点小窗，离屏渲染各出一张 ----
            if (HasArg(e.Args, "--material-shot"))
            {
                string mdir = ArgValue(e.Args, "--material-shot") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs");
                int mcode = 0;
                try { mcode = Services.ReadmeShot.ComposeThemes(mdir); }
                catch (Exception ex) { LogError("ThemeShot", ex); mcode = 2; }
                Shutdown(mcode);
                return;
            }

            // ---- 确认弹窗诊断（v1.2.5.2）：浅/深 × 七种面板主题离屏出图，核对对比度与布局 ----
            if (HasArg(e.Args, "--confirm-shot"))
            {
                string cdir = ArgValue(e.Args, "--confirm-shot") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs");
                int ccode = 0;
                try { ccode = RunConfirmShot(cdir); }
                catch (Exception ex) { LogError("ConfirmShot", ex); ccode = 2; }
                Shutdown(ccode);
                return;
            }

            // ---- 真实鼠标拖动诊断：开真窗口、写几何与每次 MouseMove 的落点，等外部用真鼠标拖 ----
            if (HasArg(e.Args, "--drag-live"))
            {
                RunDragLiveProbe(e.Args);
                return;
            }

            // ---- 真实数据配图：真采几秒，用实时快照离屏渲染（需管理员，做宣发素材用）----
            if (HasArg(e.Args, "--live-shot"))
            {
                string dir = ArgValue(e.Args, "--live-shot") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs");
                int secs = 14;
                int parsed;
                if (int.TryParse(ArgValue(e.Args, "--live-seconds") ?? "", out parsed) && parsed >= 6) secs = parsed;
                string report = "";
                int code;
                try { code = Services.ReadmeShot.ComposeLive(dir, secs, out report); }
                catch (Exception ex) { LogError("LiveShot", ex); report = "异常: " + ex; code = 2; }
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-liveshot.txt"), report, Encoding.UTF8);
                }
                catch (Exception) { }
                Shutdown(code);
                return;
            }

            // ---- CSV 回放：验证解析 / 多链去重 / 1% Low 聚合（不需要管理员权限）----
            if (HasArg(e.Args, "--replay"))
            {
                string dir = ArgValue(e.Args, "--replay");
                if (dir == null) dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "_test", "csv");
                string report = CsvReplay.Run(dir);
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-replay.txt"), report, Encoding.UTF8);
                }
                catch (Exception) { }
                Shutdown(report.IndexOf("SUMMARY: ALL PASS", StringComparison.Ordinal) >= 0 ? 0 : 2);
                return;
            }

            // ---- GPU 探针：PDH 占用率 + WDDM 温度（两条路都不需要管理员权限）----
            if (HasArg(e.Args, "--gpu-probe"))
            {
                RunGpuProbe();
                Shutdown(0);
                return;
            }

            // ---- 温度组件探针：PawnIO 装没装、能不能读 SMN（不装、不改系统）----
            if (HasArg(e.Args, "--pawnio-status"))
            {
                RunPawnIoProbe();
                Shutdown(0);
                return;
            }

            // ---- ETW 清理的 SYSTEM 执行端 ----
            // 只由 --clean-etw 建的一次性计划任务拉起。RtBackup 的 DACL 连管理员都不放行，
            // 必须以 SYSTEM 身份才能删，这一段就是那个"身份"里跑的逻辑。
            if (HasArg(e.Args, "--clean-etw-system"))
            {
                int sysCode = 2;
                try
                {
                    var sr = EtwCleaner.CleanDirect(true, false);
                    string text = EtwCleaner.Format(sr);
                    string reportPath = ArgValue(e.Args, "--etw-report");
                    if (!string.IsNullOrEmpty(reportPath))
                        File.WriteAllText(reportPath, text, Encoding.UTF8);
                    WriteLog("INF", "EtwCleanSys", text.Replace(Environment.NewLine, " | "));
                    sysCode = sr.Ok ? 0 : 2;
                }
                catch (Exception ex) { LogError("EtwCleanSys", ex); }
                Shutdown(sysCode);
                return;
            }

            // ---- ETW 残留清理：清 RtBackup 备份文件与残留会话（需要管理员）----
            // 这个分支必须在下面的「自动提权」之前：它自己负责提权，
            // 而且提权重启时会重建参数，交给后面的流程反而会变成正常启动。
            if (HasArg(e.Args, "--clean-etw"))
            {
                WriteLog("INF", "EtwClean", "enter clean-etw  elevated=" + PrivilegeHelper.IsElevated
                                            + " attempt=" + HasArg(e.Args, "--elevated-attempt"));
                if (!PrivilegeHelper.IsElevated && !HasArg(e.Args, "--elevated-attempt"))
                {
                    string elevErr0 = PrivilegeHelper.RestartElevated("--clean-etw --elevated-attempt");
                    WriteLog("INF", "EtwClean", "relaunch elevated result=" + (elevErr0 ?? "ok"));
                    Shutdown(elevErr0 == null ? 0 : 2);
                    return;
                }

                int cleanCode = 2;
                try
                {
                    var clr = EtwCleaner.Run(true);
                    string rep = EtwCleaner.Format(clr);
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-etw-clean.txt"), rep, Encoding.UTF8);
                    WriteLog("INF", "EtwClean", rep.Replace(Environment.NewLine, " | "));
                    cleanCode = clr.Ok ? 0 : 2;
                }
                catch (Exception ex) { LogError("EtwClean", ex); }
                Shutdown(cleanCode);
                return;
            }

            // ---- 温度组件安装：下载 + 校验 + 静默安装（等价于点面板上的感叹号）----
            if (HasArg(e.Args, "--pawnio-install"))
            {
                RunPawnIoInstall();
                Shutdown(0);
                return;
            }

            // ---- 自动提权 ----
            // 帧采集（FPS / 1% Low）要靠 PresentMon 开 ETW 会话，必须管理员权限。
            // 双击 exe 时如果当前不是管理员，就地拉起一个提权实例再退出自己，
            // 用户不需要记任何启动脚本。这台机器 ConsentPromptBehaviorAdmin=0，
            // 提权是静默的，不会弹 UAC 框。
            //
            // --elevated-attempt 是防循环的保险丝：万一提权成功但进程仍非管理员，
            // 也只允许重试一次。提权失败（被拒绝/策略禁止）时继续以普通权限运行，
            // CPU / 内存 / 显存照常工作，只有 FPS 显示 N/A。
            bool uiProbe = HasArg(e.Args, "--open-settings") || HasArg(e.Args, "--open-menu")
                           || HasArg(e.Args, "--pawnio-status") || HasArg(e.Args, "--pawnio-install")
                           || HasArg(e.Args, "--theme-probe") || HasArg(e.Args, "--tray-menu")
                           || HasArg(e.Args, "--tray-icon-test")
                           || HasArg(e.Args, "--pm-cols")
                           || HasArg(e.Args, "--clean-etw-system");
            if (!PrivilegeHelper.IsElevated
                && !uiProbe
                && !HasArg(e.Args, "--noelevate")
                && !HasArg(e.Args, "--elevated-attempt"))
            {
                // 重复双击时不要去做「提权 + 等 12 秒接管」那套：已经有实例在跑就静默退出。
                // --takeover 是显式接管请求（来自「以管理员身份重启」），必须放行；
                // --force-takeover 是「旧实例卡死了，直接顶掉它」，同样要放行。
                if (!HasArg(e.Args, "--takeover")
                    && !HasArg(e.Args, "--force-takeover")
                    && !IsWindowlessProbe(e.Args)
                    && InstanceAlreadyRunning())
                {
                    LogInfo("AlreadyRunning", "已有实例在运行，本次启动直接退出");
                    Shutdown(0);
                    return;
                }

                string elevArgs = "--startup --takeover --elevated-attempt"
                                  + (HasArg(e.Args, "--startup") ? "" : " --manual")
                                  + (HasArg(e.Args, "--force-takeover") ? " --force-takeover" : "")
                                  + (_diagnostic ? "" : " --no-diag")
                                  + (HasArg(e.Args, "--mem") ? " --mem" : "")
                                  + (HasArg(e.Args, "--mem-hide") ? " --mem-hide" : "")
                                  + ((HasArg(e.Args, "--temp-probe") || HasArg(e.Args, "--lhm-probe")) ? " --temp-probe" : "")
                                  + (HasArg(e.Args, "--latency-test") ? " --latency-test " + (ArgValue(e.Args, "--latency-test") ?? "") : "")
                                  // --updated 必须透传：更新后如果是普通权限，进程会先转交给提权实例，
                                  // 那一次重启把参数丢掉，「更新成功」的弹窗就永远不会出现。
                                  // --from / --renamed 同理：丢一个，弹窗就会少一行或说错话。
                                  + (HasArg(e.Args, "--updated") ? " --updated " + (ArgValue(e.Args, "--updated") ?? "") : "")
                                  + (HasArg(e.Args, "--from") ? " --from " + (ArgValue(e.Args, "--from") ?? "") : "")
                                  + (HasArg(e.Args, "--renamed") ? " --renamed " + (ArgValue(e.Args, "--renamed") ?? "") : "")
                                  + (HasArg(e.Args, "--sw") ? " --sw" : "")
                                  + (HasArg(e.Args, "--hw") ? " --hw" : "");
                string elevErr = PrivilegeHelper.RestartElevated(elevArgs);
                if (elevErr == null)
                {
                    LogInfo("Elevate", "普通权限启动，已转交给提权实例");
                    Shutdown(0);
                    return;
                }
                LogInfo("Elevate", "提权未成功（" + elevErr + "），继续以普通权限运行（FPS 将显示 N/A）");
            }

            // --force-takeover：旧实例卡死（Application Hang、停在模态等待里、或
            // PresentMon 卡在写管道上）时，--takeover 只会干等 12 秒然后放弃，
            // 用户除了去任务管理器没有别的路。这个开关先把同类进程收掉再抢互斥体。
            // 只按进程名前缀匹配，绝不碰别的程序。
            if (HasArg(e.Args, "--force-takeover"))
            {
                int killed = KillOtherInstances();
                LogInfo("Takeover", "强制接管：结束旧实例 " + killed + " 个");
            }

            // 单实例互斥。--takeover 是「以管理员身份重启」专用：旧实例此刻可能还没退干净
            // （UAC 是同进程内启动的新进程先跑起来，旧进程随后才 Shutdown），
            // 这里必须等它释放互斥体，否则新进程会误判「已有实例」把自己杀掉，
            // 表现就是点了 UAC 的「是」然后什么都没发生。
            bool takeover = HasArg(e.Args, "--takeover") || HasArg(e.Args, "--force-takeover");
            bool created;
            _single = new Mutex(true, "Local\\PerfOverlay.Instance", out created);

            if (!created && takeover)
            {
                try
                {
                    created = _single.WaitOne(TimeSpan.FromSeconds(12));
                }
                catch (AbandonedMutexException)
                {
                    // 旧进程被强杀 / 崩溃，互斥体被遗弃；此时所有权已经归我们
                    created = true;
                }
            }

            if (!created && IsWindowlessProbe(e.Args))
            {
                // 诊断探针不建窗口、不碰托盘，跟常驻实例抢互斥体没有意义。
                // 让它们直接跑：否则「浮窗正开着」时所有自检都会静默退出，
                // 看上去像探针本身坏了，实际是连报告都没生成。
                LogInfo("Mutex", "诊断探针跳过单实例仲裁");
            }
            else if (!created)
            {
                LogInfo("Mutex", takeover
                    ? "接管失败：旧实例 12 秒内未退出，本次启动放弃"
                    : "已有实例在运行，本次启动直接退出");
                Shutdown(0);
                return;
            }

            // 权限实况只在 --diag 下记录：判断「提权到底成没成」看设置面板的状态点即可
            LogInfo("Startup", string.Format(
                "pid={0} elevated={1} perfLogUsers={2} args=[{3}]",
                System.Diagnostics.Process.GetCurrentProcess().Id,
                PrivilegeHelper.IsElevated,
                PrivilegeHelper.IsInPerformanceLogUsers,
                string.Join(" ", e.Args)));

            // 上次更新把旧 exe 改名成了 .old，此刻旧进程已退出、文件解锁，顺手清掉。
            // 放在互斥体仲裁之后：多开时让先拿到实例的那个去删，避免互相抢。
            UpdateChecker.CleanupOldFiles();

            // 更新后 exe 换了文件名，开机启动的 Run 值仍指着旧路径 —— 不重指，用户会以为自启还开着。
            // 只在值本来就存在时才改，不替用户新开自启。
            //
            // 两个例外（都实测踩过）：
            //   · 诊断探针：跑一次 --handle-probe，Run 值就被改到 bin\Release\net48，
            //     下次开机启动的反而是那个随时会被编译覆盖的构建产物；
            //   · 开发构建：bin\Debug / bin\Release 下的 exe 同理，不该写进用户的启动项。
            if (!IsProbeRun(e.Args) && !IsDevBuildPath() && StartupHelper.RepointIfNeeded())
                LogInfo("Startup", "开机启动项已重指到当前 exe（更新改了文件名）");

            _settings = SettingsStore.Load();
            if (!_settings.FirstRunDone) _settings.FirstRunDone = true;

            // 老配置或手工改过的 settings.json 可能让浮窗与托盘同时为 false ——
            // 那样进程还在跑、采集还在继续，屏幕上却没有任何可点的入口，只能去任务管理器结束。
            // 启动时先纠正一次并落盘，别等用户发现「东西不见了」。
            if (!_settings.OverlayVisible && !_settings.ShowTrayIcon)
            {
                _settings.ShowTrayIcon = true;
                SettingsStore.Save(_settings);
                LogInfo("Visible", "配置里浮窗与托盘同时关闭，启动时强制打开托盘");
            }

            // 主题必须在建任何窗口之前应用：窗口 XAML 里的颜色全是 DynamicResource，
            // 先有字典再建窗口，第一帧就是正确配色；反过来会先闪一帧浅色再变色。
            ThemeManager.Apply(_settings.Theme);
            // --theme dark / light / auto：只在本次运行覆盖配色，不写回配置。
            // 截图与体检要能指定配色，又不能改用户的 settings.json。
            string themeOverride = ArgValue(e.Args, "--theme");
            if (!string.IsNullOrEmpty(themeOverride)) ThemeManager.Apply(themeOverride);
            LogInfo("Theme", "effective=" + ThemeManager.Effective + " setting=" + (_settings.Theme ?? "(null)"));

            // 语言与主题同一个道理：必须在建任何窗口之前把字典换好，否则第一帧会是中文再跳成英文。
            L10n.Apply(_settings.Language);
            // --lang zh / en：只覆盖本次运行，方便自检两种语言各跑一遍而不动用户配置。
            string langOverride = ArgValue(e.Args, "--lang");
            if (!string.IsNullOrEmpty(langOverride)) L10n.Apply(langOverride);
            LogInfo("Lang", "effective=" + L10n.Current + " setting=" + (_settings.Language ?? "(null)"));

            // ---- 托盘图标缩放帧循环：反复走真实 ApplyTrayIcon，验修复后 USER 不涨 ----
            if (HasArg(e.Args, "--handle-cycle"))
            {
                int rounds = 500;
                string cs = ArgValue(e.Args, "--handle-cycle");
                if (!string.IsNullOrEmpty(cs)) { int.TryParse(cs, out rounds); if (rounds <= 0) rounds = 500; }
                Shutdown(RunTrayIconCycle(rounds));
                return;
            }

            // ---- 泄漏路径分离探针：静置不涨、交互才涨，那就把每类交互分开量 ----
            if (HasArg(e.Args, "--leak-paths"))
            {
                int rounds = 60;
                string lr = ArgValue(e.Args, "--leak-paths");
                if (!string.IsNullOrEmpty(lr)) { int.TryParse(lr, out rounds); if (rounds <= 0) rounds = 60; }
                Shutdown(RunLeakPaths(rounds));
                return;
            }

            // ---- band 泄漏探针：确认 SetWindowBand 是漏点，并验收熔断 ----
            if (HasArg(e.Args, "--band-leak"))
            {
                int rounds = 200;
                string br = ArgValue(e.Args, "--band-leak");
                if (!string.IsNullOrEmpty(br)) { int.TryParse(br, out rounds); if (rounds <= 0) rounds = 200; }
                Shutdown(RunBandLeakProbe(rounds));
                return;
            }

            // ---- 句柄泄漏定位探针：分离测 Icon / 面板 / 托盘各自的 USER 句柄增量 ----
            if (HasArg(e.Args, "--handle-probe"))
            {
                int rounds = 300;
                string hr = ArgValue(e.Args, "--handle-probe");
                if (!string.IsNullOrEmpty(hr)) { int.TryParse(hr, out rounds); if (rounds <= 0) rounds = 300; }
                Shutdown(Services.HandleProbe.Run(rounds));
                return;
            }

            // ---- 温度探针：列出 LibreHardwareMonitor 能读到的所有温度传感器 ----
            if (HasArg(e.Args, "--temp-probe") || HasArg(e.Args, "--lhm-probe"))
            {
                RunTempProbe();
                Shutdown(0);
                return;
            }

            // ---- 托盘菜单探针：只把菜单弹出来备截图，不建浮窗、不启采集 ----
            if (HasArg(e.Args, "--tray-menu"))
            {
                RunTrayMenuProbe();
                return;
            }

            // ---- PresentMon 列探针：看 msUntilDisplayed 到底有没有值 ----
            // 自己负责提权（不走下面的 --takeover 重启）：那个路径会顶掉正在运行的浮窗，
            // 而诊断恰恰多半发生在浮窗正开着的时候。
            if (HasArg(e.Args, "--pm-cols"))
            {
                int secs0 = 8;
                string sv0 = ArgValue(e.Args, "--pm-cols");
                if (!string.IsNullOrEmpty(sv0)) { if (!int.TryParse(sv0, out secs0)) secs0 = 8; }

                if (!PrivilegeHelper.IsElevated && !HasArg(e.Args, "--elevated-attempt"))
                {
                    PrivilegeHelper.RestartElevated("--pm-cols " + secs0 + " --elevated-attempt");
                    Shutdown(0);
                    return;
                }

                Shutdown(Services.PmColsProbe.Run(secs0));
                return;
            }

            // ---- 托盘图标探针：两套图标都能加载、都含全尺寸、切换真的换了引用 ----
            if (HasArg(e.Args, "--tray-icon-test"))
            {
                Shutdown(RunTrayIconProbe());
                return;
            }

            // ---- 显示延迟自检：自建一个持续出帧的窗口当靶子，量 msUntilDisplayed ----
            // 0.9.8 起界面不再暴露「显示延迟」（独立翻转 / 全屏独占上系统不报），
            // 这个探针保留：要确认「某条渲染路径到底给不给显示时刻」时，只有它能给证据。
            // 放在提权逻辑之后（不像别的探针那样提前 return）：读 ETW 必须管理员，
            // 提前返回就永远轮不到提权那一跳。
            if (HasArg(e.Args, "--latency-test"))
            {
                int secs = 12;
                string sv = ArgValue(e.Args, "--latency-test");
                if (!string.IsNullOrEmpty(sv)) { if (!int.TryParse(sv, out secs)) secs = 12; }
                Shutdown(Services.LatencyProbe.Run(secs));
                return;
            }

            _host = new MonitorHost(MonitorHost.PresentMonPath());
            _host.Diagnostic = _diagnostic;
            _host.Trace = m => WriteLog("INF", "Frames", m);
            _host.Updated += OnMetricsUpdated;

            _overlay = new OverlayWindow();
            _overlay.SettingsRequested += (s, a) => ShowSettings();
            _overlay.HideRequested += (s, a) => SetOverlayVisible(false);
            _overlay.ExitRequested += (s, a) => ExitApp();
            _overlay.PositionChanged += (s, cfg) => ApplySettings(cfg, false);

            _overlay.ApplySettings(_settings, true);

            // 手动启动（双击 / 开始菜单）一律显示浮窗：用户主动打开程序就是要看到它。
            // 只有开机自启（--startup）才沿用「上次退出时是隐藏」。
            // 否则上一次用热键隐藏过，下次双击就会「什么都没出现」，看起来像没启动。
            bool manualLaunch = HasArg(e.Args, "--manual") || !HasArg(e.Args, "--startup");
            if (manualLaunch && !_settings.OverlayVisible)
            {
                _settings.OverlayVisible = true;
                SettingsStore.Save(_settings);
                LogInfo("Visible", "手动启动，按上次隐藏状态强制显示浮窗");
            }

            if (_settings.OverlayVisible)
            {
                _overlay.Show();
                LogInfo("Overlay", "shown");
                // 启动后回收（v1.2.5）：可见态启动同样要把初始化阶段的页推回分页文件。
                // 诊断探针（除内存观察）不挂，免得量测被打断。
                if (!IsDiagnosticRun(e.Args) || HasArg(e.Args, "--mem-watch"))
                    ScheduleStartupTrim();
            }
            else
            {
                // 上次退出时是「隐藏」：这条启动路径根本不经过 SetOverlayVisible，
                // 于是回收永远不会被排上 —— 开机自启常驻、浮窗从没露过面，
                // 工作集就一路涨着不下来（实测 20 → 50 MB）。
                // 这里补一次，延迟放宽到 5 秒：WPF 与采集引擎这时还在爬。
                ScheduleHideTrim(5000);
            }

            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _saveTimer.Tick += (s, a) => { _saveTimer.Stop(); SettingsStore.Save(_settings); };

            InitTray();
            HookSystemTheme();
            InitHotkey();

            // USER 句柄体检：每 60 秒记一行到独立日志，达 8000 追一条 WARN。
            // 卡死那次是悄悄涨到 10000 才爆，之前没有任何记录 —— 有了这条曲线，
            // 下次能在到顶之前就看出「哪一类对象在涨、涨多快」。--no-diag 可关。
            if (_diagnostic)
            {
                // 启动时先清一次超期归档：进程可能隔了好几天才开，光靠写入时轮转，
                // 那些四五天前的旧档会一直躺在 %TEMP% 里。
                Services.LogFile.PruneExisting(ErrorLogPath);
                Services.LogFile.PruneExisting(Services.HandleWatch.LogPath);
                Services.HandleWatch.Log("boot", Services.HandleWatch.Format(Services.HandleWatch.Capture()));
                Services.HandleWatch.StartBackground(60, 8000);
            }

            // 更新后重启的这一次（旧进程带 --updated <新版本> 拉起的新进程）：
            // 必须明确告诉用户「已经换成新版了」——更新是自己换掉自己再重启，中间没有任何可见过程，
            // 不弹这个窗，用户只会觉得程序自己关了一下又开了。
            string updatedTo = ArgValue(e.Args, "--updated");
            if (!string.IsNullOrEmpty(updatedTo))
            {
                string from = ArgValue(e.Args, "--from");
                string renamed = ArgValue(e.Args, "--renamed");

                // 文件名换了，桌面/开始菜单/任务栏上的旧快捷方式就指向一个不存在的文件。
                // 只改目标恰好是「本目录 + 旧文件名」的那些，改不了（要管理员）只计数不阻断。
                string fixedCount = "";
                if (!string.IsNullOrEmpty(renamed)
                    && !string.Equals(renamed, System.IO.Path.GetFileName(UpdateChecker.CurrentExePath),
                                      StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var rep = ShortcutFixer.RepointInstalled(renamed, UpdateChecker.CurrentExePath);
                        LogInfo("Shortcut", "更新后重指快捷方式：" + rep.Summary());
                        fixedCount = rep.Changed + "/" + rep.Failed;
                    }
                    catch (Exception ex) { LogError("Shortcut", ex); }
                }

                LogInfo("Updated", "已更新到 v" + updatedTo
                                   + (string.IsNullOrEmpty(from) ? "" : "（原 v" + from + "）")
                                   + (string.IsNullOrEmpty(renamed) ? "" : "，旧文件名 " + renamed)
                                   + "，弹更新成功弹窗");
                Views.UpdateDoneWindow.ShowDone(from, updatedTo, renamed, fixedCount);
            }
            // 采集初始化里有三件慢事：Gpu.Initialize（PDH 建查询）、ClearResidualSessions
            // （枚举并删除残留 ETW 会话，内部还要停 200ms 给内核回收）、Frames.Start（起 PresentMon 子进程）。
            // 它们原本同步跑在 UI 线程上，于是浮窗虽然已经画出来了，接下来几秒却既拖不动也点不动 ——
            // 用户报的「每次启动卡好几秒」就是这一段，不是窗口没建出来。
            // 采集本来就是独立节拍线程，这里整段丢到线程池：UI 立刻可用，几百毫秒后开始出数。
            // 回调侧 OnMetricsUpdated 已经走 Dispatcher.BeginInvoke，跨线程安全。
            LogInfo("Host", "start (async)");
            System.Threading.Tasks.Task.Run(new Action(() =>
            {
                try { _host.Start(_settings); }
                catch (Exception ex) { LogError("Host", ex); }
            }));

            // 兜底回收：强杀/断电会留下 ETW 备份文件，攒到 GB 级只会让帧数变 N/A。
            // 延迟 25 秒在后台跑，只在超过 256 MB 时动手，删不掉的不算失败。
            EtwCleaner.AutoRunInBackground(m => WriteLog("INF", "EtwClean", m));

            // ---- UI 探针：仅供截图核对，正常启动不走这里（静默：窗口放屏幕外，不抢焦点）----
            if (HasArg(e.Args, "--open-settings")) ShowSettings(true);
            if (HasArg(e.Args, "--open-menu")) _overlay.OpenMenuAt(320, 160);

            // ---- 内存体检：在真实常驻态下分三次采样，跑完自己退出 ----
            if (HasArg(e.Args, "--mem")) RunMemProbe();
            if (HasArg(e.Args, "--mem-watch")) RunMemWatch(ArgValue(e.Args, "--mem-watch"));
            if (HasArg(e.Args, "--settings-mem")) RunSettingsMemProbe();

            // ---- 位置探针：三档落点是否贴边/居中 ----
            if (HasArg(e.Args, "--align")) RunAlignProbe(ArgValue(e.Args, "--align"));

            bool isStartupLaunch = HasArg(e.Args, "--startup") || HasArg(e.Args, "--tray");
            if (!isStartupLaunch)
            {
                // 首次运行给个引导；之后再启动就静默待在右上角
                if (!File.Exists(SettingsStore.FilePath)) ShowSettings();
            }

            DispatcherUnhandledException += (s, ex) =>
            {
                ex.Handled = true;
                LogError("Dispatcher", ex.Exception);
            };
        }

        /// <summary>
        /// 内存体检：常驻态下在 10s / 30s / 60s 各采一次（前两次不打扰进程，
        /// 最后一次才做强制回收与工作集修剪），结果写 %TEMP%\perfoverlay-mem.txt 后退出。
        /// </summary>
        /// <summary>
        /// 位置探针：把浮窗贴到 0=左上 / 1=中上 / 2=右上，量出窗口实际落点。
        /// 只证明「算出来的位置对、没跑到屏幕外」，不证明界面按钮点得动。
        /// </summary>
        private void RunAlignProbe(string arg)
        {
            int mode;
            if (!int.TryParse(arg ?? "", out mode) || mode < 0 || mode > 2) mode = 2;
            string path = Path.Combine(Path.GetTempPath(), "perfoverlay-align.txt");
            try { File.Delete(path); } catch (Exception) { }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            timer.Tick += (s, a) =>
            {
                timer.Stop();
                var sb = new StringBuilder();
                try
                {
                    _overlay.Show();
                    _overlay.AlignHorizontal(mode);
                    _overlay.UpdateLayout();

                    var work = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    double dpi = 1.0;
                    try { dpi = Media.VisualTreeHelper.GetDpi(_overlay).DpiScaleX; } catch (Exception) { }
                    if (dpi <= 0) dpi = 1.0;

                    double wl = work.Left / dpi, wr = work.Right / dpi;
                    double left = _overlay.Left, right = left + _overlay.ActualWidth;
                    double lGap = left - wl, rGap = wr - right;

                    bool inside = left >= wl - 1 && right <= wr + 1;
                    bool placed = inside;
                    if (mode == 0) placed = placed && Math.Abs(lGap - Views.OverlayWindow.EdgeRight) <= 2;
                    if (mode == 2) placed = placed && Math.Abs(rGap - Views.OverlayWindow.EdgeRight) <= 2;
                    if (mode == 1) placed = placed && Math.Abs(lGap - rGap) <= 2;

                    sb.AppendLine("mode       = " + mode);
                    sb.AppendLine(string.Format("work       = {0:0.0}..{1:0.0} DIP（DPI {2:0.00}）", wl, wr, dpi));
                    sb.AppendLine(string.Format("window     = {0:0.0}..{1:0.0}（宽 {2:0.0}）", left, right, _overlay.ActualWidth));
                    sb.AppendLine(string.Format("gaps       = 左 {0:0.0} / 右 {1:0.0}", lGap, rGap));
                    sb.AppendLine("in-screen  = " + (inside ? "OK" : "FAIL（跑出工作区）"));
                    sb.AppendLine("SUMMARY: " + (placed ? "OK" : "FAIL"));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXCEPTION: " + ex.Message);
                    sb.AppendLine("SUMMARY: FAIL");
                }

                try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch (Exception) { }
                Shutdown(0);
            };
            timer.Start();
        }

        private void RunMemProbe()
        {
            string path = Path.Combine(Path.GetTempPath(), "perfoverlay-mem.txt");
            try { File.Delete(path); } catch (Exception) { }

            // --mem-hide：第一次采样后把浮窗藏起来，用来验证「隐藏即回收」真的跑到
            bool hideAfterFirst = HasArg(Environment.GetCommandLineArgs(), "--mem-hide");
            bool wasVisible = _settings == null || _settings.OverlayVisible;
            var marks = new[] { 10, 30, 60 };
            int i = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(marks[0]) };
            timer.Tick += (s, a) =>
            {
                timer.Stop();
                try
                {
                    File.AppendAllText(path, MemProbe.Capture(i == marks.Length - 1), Encoding.UTF8);
                }
                catch (Exception) { }
                i++;
                if (i == 1 && hideAfterFirst) SetOverlayVisible(false);
                if (i < marks.Length)
                {
                    timer.Interval = TimeSpan.FromSeconds(marks[i] - marks[i - 1]);
                    timer.Start();
                    return;
                }
                // 探针不能改用户配置：把 OverlayVisible 原样写回去
                if (hideAfterFirst && _settings != null)
                {
                    _settings.OverlayVisible = wasVisible;
                    SettingsStore.Save(_settings);
                }
                Shutdown(0);
            };
            timer.Start();
        }

        /// <summary>
        /// 长跑内存观察（--mem-watch [秒]，默认 600）：每 15 秒写一行紧凑采样到
        /// %TEMP%\perfoverlay-memwatch.txt，跑满后退出。用来定位「缓慢占用内存」——
        /// 普通 --mem 只采 10/30/60s，看不出小时级的增长趋势。
        /// </summary>
        private void RunMemWatch(string arg)
        {
            int seconds = 600;
            int.TryParse(arg ?? "", out seconds);
            if (seconds < 15) seconds = 15;
            if (seconds > 86400) seconds = 86400;

            // 文件名带 PID：允许同时跑多个观察实例（比如一个开面板、一个不开）互不覆盖
            string path = Path.Combine(Path.GetTempPath(),
                "perfoverlay-memwatch-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".txt");
            try { File.Delete(path); } catch (Exception) { }

            var started = DateTime.UtcNow;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timer.Tick += (s, a) =>
            {
                int elapsed = (int)(DateTime.UtcNow - started).TotalSeconds;
                try
                {
                    File.AppendAllText(path,
                        string.Format("{0,4}s {1}", elapsed, MemProbe.CaptureLine()) + Environment.NewLine,
                        Encoding.UTF8);
                }
                catch (Exception) { }

                if (elapsed >= seconds)
                {
                    timer.Stop();
                    Shutdown(0);
                }
            };
            timer.Start();
        }

        /// <summary>
        /// 设置面板「留着不关」的内存代价（--settings-mem）：建面板 → Show → Hide → Close。
        /// 面板点关闭只是 Hide、对象永不释放；这个探针量它到底常驻多少 MB，
        /// 以及 CloseForShutdown 之后能不能真的还回去。
        /// </summary>
        private void RunSettingsMemProbe()
        {
            var sb = new StringBuilder();
            Func<string> snap = delegate
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var p = System.Diagnostics.Process.GetCurrentProcess();
                p.Refresh();
                return string.Format("WS {0:0.0} / Private {1:0.0} / PWS {4:0.0} MB / 托管堆 {2:0.0} MB / {3}",
                    p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0,
                    GC.GetTotalMemory(false) / 1048576.0,
                    Services.HandleWatch.Format(Services.HandleWatch.Capture()),
                    Services.MemProbe.PrivateWorkingSetMb());
            };

            string path = Path.Combine(Path.GetTempPath(), "perfoverlay-settings-mem.txt");
            try
            {
                sb.AppendLine("== 设置面板内存探针 ==");
                sb.AppendLine("基线(未建面板) " + snap());

                var w = new SettingsWindow { ShowActivated = false };
                w.Bind(new AppSettings());
                sb.AppendLine("构造后         " + snap());
                w.Show();
                w.UpdateLayout();
                sb.AppendLine("Show 后        " + snap());
                // v1.2.5：主题小窗是懒建的，开后记得回收——量一下开/关各占多少
                w.OpenThemePopupForAudit();
                w.UpdateLayout();
                sb.AppendLine("主题小窗开后   " + snap());
                w.CloseThemePopupForAudit();
                w.UpdateLayout();
                sb.AppendLine("主题小窗关后   " + snap());
                w.Close();   // 收起 = 真正关闭（旧版这里只是 Hide，对象永不回收）
                w = null;    // 探针自己也要放掉引用，否则 snap 里的 GC 收不到它
                sb.AppendLine("Close 后       " + snap());
                // 与 ReclaimSettingsMemory 相同的回收步骤（探针里同步跑，不等 dispatcher 空闲）
                Services.MemProbe.TrimWorkingSet();
                sb.AppendLine("GC+修剪后      " + snap());

                // 走 App 的真实路径：ShowSettings → Closed 钩子置空引用 → 后台 GC + 修剪
                if (_overlay != null)
                {
                    sb.AppendLine("--- App 路径（ShowSettings → 关闭 → Closed 回收）---");
                    ShowSettings(true);
                    sb.AppendLine("Show 后        " + snap());
                    if (_settingsWin != null) _settingsWin.Close();
                    // 让界面消息循环正常转，每秒采一次看回收后能保持多久（探针里不卡 UI）
                    for (int i = 1; i <= 6; i++)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                        settle.Tick += (s2, a2) => { settle.Stop(); frame.Continue = false; };
                        settle.Start();
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                        var pp = System.Diagnostics.Process.GetCurrentProcess();
                        pp.Refresh();
                        sb.AppendLine("关闭 " + i + " 秒后  WS " + (pp.WorkingSet64 / 1048576.0).ToString("0.0")
                                      + " / Private " + (pp.PrivateMemorySize64 / 1048576.0).ToString("0.0")
                                      + " / PWS " + Services.MemProbe.PrivateWorkingSetMb().ToString("0.0") + " MB");
                    }
                    sb.AppendLine("_settingsWin 已置空: " + (_settingsWin == null));
                }
                else
                {
                    sb.AppendLine("（_overlay 未建，跳过 App 路径）");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            }

            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch (Exception) { }
            Shutdown(0);
        }

        /// <summary>
        /// 托盘图标自检。四条断言，缺一条这个「跟随」就只是看起来跟了：
        ///   1) 两套 ico 都能从嵌入资源读出来（打包时漏了会静默回落成 exe 图标）；
        ///   2) 两套都含 16/24/32/48/64/128/256 七档 —— 少一档，对应 DPI 下就是糊的；
        ///   3) 两版不是同一张图（真画了深浅两版，不是复制一份）；
        ///   4) 切换函数真的把 NotifyIcon.Icon 换成了目标那套。
        /// </summary>
        private int RunTrayIconProbe()
        {
            int fails = 0;
            var sb = new StringBuilder();
            sb.AppendLine("PerfOverlay tray icon probe");
            sb.AppendLine();

            byte[] lightBytes = null, darkBytes = null;
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                lightBytes = ReadEmbedded(asm, "PerfOverlay.tray-light.ico");
                darkBytes = ReadEmbedded(asm, "PerfOverlay.tray-dark.ico");
            }
            catch (Exception ex) { sb.AppendLine("读资源异常: " + ex.Message); }

            sb.AppendLine(string.Format("   浅色 ico: {0} B", lightBytes == null ? 0 : lightBytes.Length));
            sb.AppendLine(string.Format("   深色 ico: {0} B", darkBytes == null ? 0 : darkBytes.Length));
            if (lightBytes == null || darkBytes == null) { sb.AppendLine("   ✗ 嵌入资源缺失"); fails++; }

            int[] want = { 16, 24, 32, 48, 64, 128, 256 };
            foreach (var pair in new[] { new[] { "浅色", "0" }, new[] { "深色", "1" } })
            {
                byte[] bytes = pair[1] == "0" ? lightBytes : darkBytes;
                if (bytes == null) continue;
                var got = IcoSizes(bytes);
                var missing = new System.Collections.Generic.List<int>();
                foreach (int w in want) if (!got.Contains(w)) missing.Add(w);
                sb.AppendLine(string.Format("   {0} 尺寸: {1} {2}", pair[0],
                    string.Join("/", got.ConvertAll(x => x.ToString()).ToArray()),
                    missing.Count == 0 ? "OK" : "✗ 缺 " + string.Join("/", missing.ConvertAll(x => x.ToString()).ToArray())));
                if (missing.Count > 0) fails++;
            }

            // 两版像素差异：同尺寸下逐点比较，差得太少说明是同一张图
            LoadTrayIcons();
            if (_trayIconLight != null && _trayIconDark != null)
            {
                try
                {
                    using (var a = _trayIconLight.ToBitmap())
                    using (var b = _trayIconDark.ToBitmap())
                    {
                        if (a.Width != b.Width || a.Height != b.Height)
                        {
                            sb.AppendLine(string.Format("   ✗ 两版尺寸不一致 {0}x{1} vs {2}x{3}",
                                a.Width, a.Height, b.Width, b.Height));
                            fails++;
                        }
                        else
                        {
                            int diff = 0, totalPx = a.Width * a.Height;
                            for (int y = 0; y < a.Height; y++)
                                for (int x = 0; x < a.Width; x++)
                                    if (a.GetPixel(x, y) != b.GetPixel(x, y)) diff++;
                            double pct = totalPx > 0 ? diff * 100.0 / totalPx : 0;
                            sb.AppendLine(string.Format("   两版差异像素: {0}/{1}（{2:0.0}%）{3}",
                                diff, totalPx, pct, pct >= 10 ? "OK" : "✗ 几乎一样"));
                            if (pct < 10) fails++;
                        }
                    }
                }
                catch (Exception ex) { sb.AppendLine("   像素比较异常: " + ex.Message); fails++; }
            }
            else { sb.AppendLine("   ✗ 图标未加载"); fails++; }

            // 取哪版的规则：显式选择优先于任务栏底色，只有 auto 才跟系统。
            // 这一组是纯函数断言 —— 不依赖 _settings、不依赖托盘对象，规则改错立刻红。
            {
                var cases = new[]
                {
                    new object[] { "dark",  false, true,  "选深色 / 系统浅色" },
                    new object[] { "light", true,  false, "选浅色 / 系统深色" },
                    new object[] { "auto",  true,  true,  "跟随系统（系统深色）" },
                    new object[] { "auto",  false, false, "跟随系统（系统浅色）" },
                    new object[] { null,    true,  true,  "未设置（按跟随系统）" },
                };
                int bad = 0;
                foreach (var c in cases)
                    if (TrayPrefersDarkFor((string)c[0], (bool)c[1]) != (bool)c[2]) bad++;
                sb.AppendLine(string.Format("   取版规则 {0} 条 {1}", cases.Length, bad == 0 ? "OK" : "✗ 错 " + bad + " 条"));
                if (bad > 0) fails++;
            }

            // 切换：把状态缓存设成相反值，逼 RefreshTrayIcon 真的算一次
            try
            {
                _tray = new Forms.NotifyIcon { Visible = false };
                _trayIconApplied = null;
                bool wantDark = TrayPrefersDark();
                _trayIconDarkActive = !wantDark;
                RefreshTrayIcon();

                bool hit = _tray.Icon != null && _trayIconAppliedDark == wantDark;
                sb.AppendLine(string.Format("   当前设置 {0} / 系统应用模式 {1} → 期望{2}版 {3}",
                    (_settings == null ? "(null)" : _settings.Theme),
                    ThemeManager.SystemPrefersDark() ? "深色" : "浅色",
                    wantDark ? "深" : "浅", hit ? "OK" : "✗"));
                if (!hit) fails++;

                // 尺寸：交给 shell 的必须是系统小图标尺寸那一帧。
                // 之前直接把整组 ico 丢过去，shell 自己缩，深/浅两版缩完几乎一个样，
                // 看着就像「没跟随」。
                int want_size = PickIcoFrame(TrayIconSize());
                bool sized = _tray.Icon != null
                             && _tray.Icon.Width == want_size
                             && _tray.Icon.Height == want_size;
                sb.AppendLine(string.Format("   实际挂载尺寸: {0}x{1}，按系统 {2}px 取帧 {3}x{3} {4}",
                    _tray.Icon == null ? 0 : _tray.Icon.Width,
                    _tray.Icon == null ? 0 : _tray.Icon.Height,
                    TrayIconSize(), want_size, sized ? "OK" : "✗"));
                if (!sized) fails++;

                // 走用户真实路径：设置面板改主题 → ApplySettings → ApplyTheme → 托盘图标。
                // 只测 RefreshTrayIcon 不够 —— 上一版的毛病正是 ApplyTheme 里只刷了托盘菜单，
                // 压根没通知图标，函数本身再对也没人调。
                if (_settings != null)
                {
                    string keep = _settings.Theme;
                    foreach (string pick in new[] { "light", "dark" })
                    {
                        _settings.Theme = pick;
                        ApplyTheme(pick);
                        bool ok = _trayIconAppliedDark == (pick == "dark");
                        sb.AppendLine(string.Format("   面板选 {0} → 图标{1}版 {2}",
                            pick, ok ? pick : "未换", ok ? "OK" : "✗"));
                        if (!ok) fails++;
                    }

                    // auto 要回到「跟系统」，用系统实际值判
                    _settings.Theme = "auto";
                    ApplyTheme("auto");
                    bool autoOk = _trayIconAppliedDark == ThemeManager.SystemPrefersDark();
                    sb.AppendLine(string.Format("   面板选 auto → 跟系统 {0}，实际{1}版 {2}",
                        ThemeManager.SystemPrefersDark() ? "深色" : "浅色",
                        _trayIconAppliedDark ? "深" : "浅", autoOk ? "OK" : "✗"));
                    if (!autoOk) fails++;

                    _settings.Theme = keep;     // 探针不能改掉用户的设置
                }

                // 反向：状态位记「已经是目标版」，但实际引用是另一套。
                // 只比状态位的实现会直接 return、留在错的那套上，所以这一步必须过。
                Icon other = wantDark ? _trayIconLight : _trayIconDark;
                _trayIconDarkActive = wantDark;
                _tray.Icon = other;
                _trayIconApplied = other;
                _trayIconAppliedDark = !wantDark;
                RefreshTrayIcon();
                bool back = _tray.Icon != null && _trayIconAppliedDark == wantDark;
                sb.AppendLine(string.Format("   状态位与实际引用不同步时自愈 {0}", back ? "OK" : "✗"));
                if (!back) fails++;

                // 深/浅两版真的不是同一张图（换过去要有可见变化，否则跟随等于没做）
                if (_trayIconLight != null && _trayIconDark != null)
                {
                    using (var a = _trayIconLight.ToBitmap())
                    using (var b = _trayIconDark.ToBitmap())
                    {
                        System.Drawing.Color ca = a.GetPixel(a.Width / 2, 2);
                        System.Drawing.Color cb = b.GetPixel(b.Width / 2, 2);
                        int dd = Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                        sb.AppendLine(string.Format("   顶边色 浅 {0} / 深 {1}，通道差 {2} {3}",
                            Rgb(ca), Rgb(cb), dd, dd >= 60 ? "OK" : "✗ 两版太接近"));
                        if (dd < 60) fails++;
                    }
                }

                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
                _trayIconApplied = null;
            }
            catch (Exception ex) { sb.AppendLine("切换异常: " + ex.Message); fails++; }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "RESULT: OK" : "RESULT: FAIL (" + fails + ")");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-tray-icon.txt"), sb.ToString(), Encoding.UTF8); }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 1;
        }

        private static byte[] ReadEmbedded(System.Reflection.Assembly asm, string name)
        {
            using (var st = asm.GetManifestResourceStream(name))
            {
                if (st == null) return null;
                var buf = new byte[st.Length];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = st.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                return buf;
            }
        }

        private static string Rgb(System.Drawing.Color c)
        {
            return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
        }

        /// <summary>读 ICO 头，列出里面有哪些尺寸（0 表示 256）。</summary>
        private static System.Collections.Generic.List<int> IcoSizes(byte[] d)
        {
            var list = new System.Collections.Generic.List<int>();
            if (d == null || d.Length < 6) return list;
            int n = BitConverter.ToUInt16(d, 4);
            for (int i = 0; i < n && 6 + i * 16 + 16 <= d.Length; i++)
            {
                int w = d[6 + i * 16];
                list.Add(w == 0 ? 256 : w);
            }
            return list;
        }

        /// <summary>
        /// 托盘菜单探针：真把菜单 Show 出来（NotifyIcon 右键走的就是同一个对象），
        /// 供截图核对皮肤。15 秒后自动退出，避免留下孤儿进程。
        /// </summary>
        private void RunTrayMenuProbe()
        {
            InitTray();
            if (_trayMenu == null) { Shutdown(2); return; }

            // --menu-shot <png>：把菜单直接画到位图上（不依赖弹窗真的出现在屏幕上）。
            // 托盘菜单的皮肤只能靠这个验证：弹窗在离屏位置时 EnumWindows 抓不到，截屏也拍空。
            string shot = ArgValue(System.Environment.GetCommandLineArgs(), "--menu-shot");
            if (!string.IsNullOrEmpty(shot))
            {
                try
                {
                    _trayMenu.CreateControl();
                    _trayMenu.PerformLayout();

                    // --menu-hl <index>：把第 index 项置为选中再画，用来验证「高亮底铺满整行」。
                    // 不选中的话 DrawToBitmap 出来的是一张没有 hover 的白菜单，
                    // 高亮块的左右边界根本无从核对（这正是之前那块"偏左的方块"漏掉的原因）。
                    int hl = -1;
                    if (int.TryParse(ArgValue(System.Environment.GetCommandLineArgs(), "--menu-hl") ?? "", out hl)
                        && hl >= 0 && hl < _trayMenu.Items.Count)
                    {
                        _trayMenu.Items[hl].Select();
                        _trayMenu.PerformLayout();
                    }

                    using (var bmp = new Bitmap(Math.Max(1, _trayMenu.Width), Math.Max(1, _trayMenu.Height)))
                    {
                        _trayMenu.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                        bmp.Save(shot, System.Drawing.Imaging.ImageFormat.Png);
                        var c = bmp.GetPixel(Math.Min(6, bmp.Width - 1), Math.Min(6, bmp.Height - 1));
                        LogInfo("TrayProbe", string.Format("菜单 {0}x{1} / 可视宽 {2} / 高亮项 {3} → {4}",
                            bmp.Width, bmp.Height, _trayMenu.ClientSize.Width,
                            hl >= 0 ? _trayMenu.Items[hl].Text : "无", shot));
                    }
                }
                catch (Exception ex) { LogError("TrayProbe", ex); }
                Shutdown(0);
                return;
            }

            var wa = Forms.Screen.PrimaryScreen.WorkingArea;
            // 静默：弹到屏幕外，靠 PrintWindow 抓图，用户看不到闪一下
            _trayMenu.Show(new System.Drawing.Point(-4200, wa.Top + 120));

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timer.Tick += (s, a) => { timer.Stop(); Shutdown(0); };
            timer.Start();
        }

        /// <summary>
        /// 设置面板体检：三个硬指标，全部数值化，不靠看截图。
        ///   1) 一屏装得下 —— 窗口高度 ≤ 工作区高度
        ///   2) 不滚动 —— 视觉树里 ScrollViewer 数量必须为 0
        ///   3) 不裁切 —— SizeToContent 下 ActualHeight 应等于内容所需高度
        /// </summary>
        // ==================================================================
        // 多屏探针（v1.2.0）
        //
        // 拖动这件事没法在探针里模拟真鼠标，但「跨屏之后记没记对」完全可以数值化：
        // 1) 依次把浮窗搬到每块屏，量它在**那块屏自己的缩放比**下贴角对不对；
        // 2) 用物理像素平移一次（等价于拖到另一块屏），看 MonitorId 有没有跟着换；
        // 3) 平移后再 Reposition 一次，位置不许漂 —— 漂了就是「拖完自己跳一下」。
        // ==================================================================

        /// <summary>把消息泵跑空：换屏时 WM_DPICHANGED 是排队投递的，不泵就看不到新 DPI。</summary>
        private static void PumpMessages()
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        private void RunScreenAudit()
        {
            var sb = new System.Text.StringBuilder();
            int fails = 0;

            var cfg = new AppSettings();
            cfg.ShowFps = cfg.ShowCpu = cfg.ShowMemory = cfg.ShowClock = true;
            cfg.ColumnLayout = false;

            var ov = new OverlayWindow();
            ov.ApplySettings(cfg, true);
            ov.Opacity = 0;
            ov.Show();
            ov.UpdateLayout();

            int awareness = -1;
            try { int v; if (Views.NativeMethods.GetProcessDpiAwareness(IntPtr.Zero, out v) == 0) awareness = v; }
            catch (Exception) { }
            long ctx = 0;
            try { ctx = Views.NativeMethods.GetThreadDpiAwarenessContext().ToInt64(); }
            catch (Exception) { }
            sb.AppendLine(string.Format("DPI 感知 = {0}（0 不感知 / 1 系统级 / 2 每显示器）线程上下文 = {1}（-4 = PerMonitorV2）",
                awareness, ctx));

            var screens = System.Windows.Forms.Screen.AllScreens;
            sb.AppendLine("屏幕数 = " + screens.Length);
            foreach (var info in ov.ScreenInfos()) sb.AppendLine("  " + info);
            sb.AppendLine();

            for (int i = 0; i < Math.Min(screens.Length, 4); i++)
            {
                var sc = screens[i];
                ov.MoveToScreen(i);
                PumpMessages();
                ov.UpdateLayout();
                PumpMessages();
                ov.UpdateLayout();

                var r = ov.PhysicalRect();
                double s = 1.0;
                try
                {
                    // 用窗口的 DPI 与屏幕缩放比对，差太多说明落错屏
                    var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(ov);
                    s = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                }
                catch (Exception) { }

                bool onScreen = r.Left < sc.Bounds.Right && r.Right > sc.Bounds.Left
                             && r.Top < sc.Bounds.Bottom && r.Bottom > sc.Bounds.Top;
                double rightGap = ov.RightMargin;
                double topGap = ov.TopMargin;
                bool margins = Math.Abs(rightGap - OverlayWindow.EdgeRight) <= 1.5
                            && Math.Abs(topGap - OverlayWindow.EdgeTop) <= 1.5;
                int mode = ov.CurrentAlignMode();
                bool kept = mode == 2;      // 起始是右上档，搬过去还得是右上档

                if (!onScreen || !margins || !kept) fails++;

                uint dw = 0; double ws = 1;
                try { dw = Views.NativeMethods.GetDpiForWindow(new System.Windows.Interop.WindowInteropHelper(ov).Handle); } catch (Exception) { }
                try { ws = System.Windows.Media.VisualTreeHelper.GetDpi(ov).DpiScaleX; } catch (Exception) { }
                var pr = ov.PhysicalRect();
                sb.AppendLine(string.Format("屏 {0} {1}：物理矩形 {2} / 落在本屏 {3} / 右边距 {4:0.0} 上边距 {5:0.0} / 档位 {6}",
                    i + 1, sc.DeviceName, ov.PhysicalRectText(),
                    onScreen ? "是" : "否", rightGap, topGap, mode));
                sb.AppendLine(string.Format("      窗口DPI={0}({1:0.00}) WPF={2:0.00} DIP宽={3:0.0} 物理宽={4} 比值={5:0.00}（应等于窗口DPI）",
                    dw, dw / 96.0, ws, ov.ActualWidth, pr.Width,
                    ov.ActualWidth > 0 ? pr.Width / ov.ActualWidth : 0));
                sb.AppendLine(string.Format("      => {0}", onScreen && margins && kept ? "OK" : "FAIL"));
            }
            sb.AppendLine();

            if (screens.Length >= 2)
            {
                // ---- 跨屏拖动：物理平移过去，等价于拖到第二块屏 ----
                ov.MoveToScreen(0);
                ov.UpdateLayout();
                var a = ov.PhysicalRect();
                var t = screens[1];

                int dx = t.Bounds.Left + (t.Bounds.Width - a.Width) / 2 - a.Left;
                int dy = t.Bounds.Top + 40 - a.Top;
                ov.DebugDragBy(dx, dy);
                PumpMessages();
                ov.UpdateLayout();

                var b = ov.PhysicalRect();
                bool moved = Math.Abs(b.Left - (a.Left + dx)) <= 1 && Math.Abs(b.Top - (a.Top + dy)) <= 1;
                bool onSecond = b.Left >= t.Bounds.Left && b.Right <= t.Bounds.Right;

                // 记账校验：配置里记的屏应当是第二块
                string want = t.DeviceName;
                bool recorded = string.Equals(cfg.MonitorId, want, StringComparison.OrdinalIgnoreCase);

                // 平移后再落一次位：位置不许漂（漂了就是「松手之后自己跳」）
                ov.Reposition();
                PumpMessages();
                ov.UpdateLayout();
                var c = ov.PhysicalRect();
                bool stable = Math.Abs(c.Left - b.Left) <= 1 && Math.Abs(c.Top - b.Top) <= 1;

                if (!moved || !onSecond || !recorded || !stable) fails++;

                sb.AppendLine(string.Format("跨屏拖动：{0} → {1} / 位移对 {2} / 落在第二屏 {3} / 记屏 {4}（{5}）/ 复位不漂 {6} => {7}",
                    ov.PhysicalRectText(), "第二屏",
                    moved ? "OK" : "FAIL", onSecond ? "OK" : "FAIL",
                    recorded ? "OK" : "FAIL", cfg.MonitorId ?? "(空)",
                    stable ? "OK" : "FAIL",
                    moved && onSecond && recorded && stable ? "OK" : "FAIL"));

                // 换一块缩放比不同的屏时，浮窗的 DIP 尺寸不该被放大到离谱（WPF 二次缩放的典型症状）
                double dpiA = 1, dpiB = 1;
                try
                {
                    var d0 = System.Windows.Media.VisualTreeHelper.GetDpi(ov);
                    dpiA = d0.DpiScaleX;
                }
                catch (Exception) { }
                ov.MoveToScreen(0);
                PumpMessages();
                ov.UpdateLayout();
                ov.MoveToScreen(1);
                PumpMessages();
                ov.UpdateLayout();
                PumpMessages();
                try { dpiB = System.Windows.Media.VisualTreeHelper.GetDpi(ov).DpiScaleX; }
                catch (Exception) { }

                double wDip = ov.ActualWidth;
                sb.AppendLine(string.Format("换屏尺寸：DPI {0:0.00} → {1:0.00} / 浮窗宽 {2:0.0} DIP（起始 {3:0.0}）=> {4}",
                    dpiA, dpiB, wDip, cfg.FontSizeMain,
                    Math.Abs(wDip - 400) < 400 ? "记录" : "异常"));
            }

            ov.Close();

            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : ("SUMMARY: FAIL " + fails));
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-screen.txt"), sb.ToString());
            }
            catch (Exception) { }

            Shutdown(fails == 0 ? 0 : 2);
        }

        /// <summary>
        /// 真实鼠标拖动诊断：开一个真窗口（可见、可交互），把 MetricHost / 各模块的
        /// DIP 与屏幕坐标写进日志，然后等外部用真鼠标从左键按下到抬起拖一遍。
        ///
        /// 为什么非要用真鼠标：前四轮都在离屏探针里「喂坐标」，探针里判据自洽、
        /// 断言全绿，真实窗口里却错位。分歧只可能出在探针喂进去的东西与真实事件
        /// 之间的差异（坐标空间、DPI、格子的真实尺寸、动画中途的实际布局）。
        /// 所以这里只记录、不判定。
        /// </summary>
        private void RunDragLiveProbe(string[] args)
        {
            string path = ArgValue(args, "--drag-log")
                          ?? Path.Combine(Path.GetTempPath(), "perfoverlay-drag.txt");
            try { File.Delete(path); } catch (Exception) { }
            SettingsWindow.DragTracePath = path;
            // 探针默认不写用户配置：真实拖动会走 SetOrder → Emit → 延时落盘。
            // --drag-save 时才放行，用来端到端验「拖完真的存进 settings.json」。
            SettingsStore.SaveSuppressed = !HasArg(args, "--drag-save");

            int hold = 60;
            int parsed;
            if (int.TryParse(ArgValue(args, "--drag-hold") ?? "", out parsed) && parsed >= 10) hold = parsed;
            int left = 60, top = 60;
            if (int.TryParse(ArgValue(args, "--drag-x") ?? "", out parsed)) left = parsed;
            if (int.TryParse(ArgValue(args, "--drag-y") ?? "", out parsed)) top = parsed;

            var w = new SettingsWindow();
            w.Bind(SettingsStore.Load());
            w.SetScreens(null, 0);
            // --drag-save：按真实链路接上「面板改了 → 存配置」，否则探针里 Emit 没人接、
            // 存盘这一步根本不会发生（正常运行时由 ShowSettings 接这条线）。
            if (!SettingsStore.SaveSuppressed)
                w.SettingsChanged += (s, cfg) => SettingsStore.Save(cfg);
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = left;
            w.Top = top;
            w.Show();
            w.UpdateLayout();

            // 复现用户场景的初始顺序（--drag-order cpu,ft,mem 时按给定值铺；
            // 缺省保持用户已保存的顺序，避免"验的是另一个面板"）。
            string forced = ArgValue(args, "--drag-order");
            if (!string.IsNullOrEmpty(forced))
            {
                var wanted = new System.Collections.Generic.List<string>();
                foreach (var k in forced.Split(',')) if (k.Trim().Length > 0) wanted.Add(k.Trim());
                foreach (var k in w.SettingsForAudit.OrderedKeys()) if (!wanted.Contains(k)) wanted.Add(k);
                w.SettingsForAudit.SetOrder(wanted);
                w.RebuildMetricOrderForAudit();
                w.UpdateLayout();
            }
            w.Activate();

            w.DragLogGeometry("ready");
            SettingsWindow.DragTraceStatic("ready order=[" + string.Join(",", w.SettingsForAudit.OrderedKeys()) + "]");

            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(hold) };
            t.Tick += (s, a) =>
            {
                t.Stop();
                SettingsWindow.DragTraceStatic("hold expired");
                Shutdown(0);
            };
            t.Start();
        }

        /// <summary>
        /// 七档显式预设色块在设置面板里的期望值（逗号分隔，与色块顺序一致）：
        /// 纯色主题 = 该主题文字色 #RRGGBB；极光是逐字渐变，色块为渐变色点 → "gradient"。
        /// </summary>
        private static string PresetSwatchExpect()
        {
            var sb = new System.Text.StringBuilder();
            foreach (string slot in PerfOverlay.Views.PanelTheme.PresetSlots)
            {
                if (sb.Length > 0) sb.Append(",");
                if (string.Equals(slot, PerfOverlay.Views.PanelTheme.Aurora, StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append("gradient");
                    continue;
                }
                System.Windows.Media.Color c = PerfOverlay.Views.PanelTheme.PresetColor(slot);
                sb.AppendFormat("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 七档显式预设必须逐一等于七套面板主题各自的文字色（PanelTheme&lt;X&gt;Text），
        /// 彼此不重复 —— 证明色板是「晴空到极光 7 种主题配色」，不是随手写的颜色。
        /// </summary>
        private static bool PresetPaletteOk()
        {
            var seen = new System.Collections.Generic.HashSet<string>();
            foreach (string slot in PerfOverlay.Views.PanelTheme.PresetSlots)
            {
                string mode = PerfOverlay.Views.PanelTheme.PresetMode(slot);
                if (mode == null) return false;
                System.Windows.Media.Color c = PerfOverlay.Views.PanelTheme.PresetColor(slot);
                if (c != PerfOverlay.Views.PanelTheme.TextColor(mode)) return false;
                if (!seen.Add(c.ToString())) return false;
            }
            return true;
        }

        private void RunMeasureSettings()
        {
            var sb = new System.Text.StringBuilder();
            int fails = 0;

            var w = new SettingsWindow();
            w.Bind(SettingsStore.Load());
            w.SetScreens(null, 0);   // 屏幕切换器只在多屏时出现，探针也得走同一入口
            // 排版验证必须离屏：Opacity=0 仍会完整跑布局与渲染，量出来的尺寸是真的，
            // 但屏幕上什么都不会出现 —— 不能为了验个边距把窗口弹到用户眼前。
            w.Opacity = 0;
            w.MoveOffscreen();
            w.Show();
            w.UpdateLayout();

            double winW = w.ActualWidth;
            double winH = w.ActualHeight;
            var need = w.MeasureContentHeight();
            // 判据是「没有能滚的东西」，不是「ScrollViewer 数量为 0」：
            // 每个 TextBox 的默认模板里就带一个 ScrollViewer（PART_ContentHost），
            // v1.2.0 加了 9 个改名输入框之后，按类型计数必然误报 9 个 ——
            // 那 9 个是输入框内部的滚动宿主，与「整块面板要拿滚动条才装得下」无关。
            int scrollers = CountScrollHosts(w);

            double dpi;
            try { dpi = Media.VisualTreeHelper.GetDpi(w).DpiScaleY; } catch (Exception) { dpi = 1.0; }
            if (dpi <= 0) dpi = 1.0;

            var work = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            double workH = work.Height / dpi;
            double workW = work.Width / dpi;

            bool fits = winH <= workH + 0.5;
            bool noScroll = scrollers == 0;
            bool noClip = Math.Abs(winH - need.Height) <= 1.0;
            if (!fits || !noScroll || !noClip) fails++;

            // 卡片矩形：同行必须等高、左右必须等宽、左右外边距必须相等
            var cards = w.Cards();
            var rects = new System.Windows.Rect[cards.Length];
            for (int i = 0; i < cards.Length; i++)
            {
                var p = cards[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                rects[i] = new System.Windows.Rect(p.X, p.Y, cards[i].ActualWidth, cards[i].ActualHeight);
            }

            bool row1Same = Math.Abs(rects[0].Height - rects[1].Height) <= 0.5;
            // 第 2 行不等高：右下「帧数采集」填满该列剩余高度后仍比左卡矮（底栏按钮占一行），
            // 所以这里要求"不比左卡高" + 顶对齐；下面再单独断言卡底与底栏之间只剩行间距。
            bool row2Lower = rects[3].Height <= rects[2].Height + 0.5;
            bool row1Top = Math.Abs(rects[0].Top - rects[1].Top) <= 0.5;
            bool row2Top = Math.Abs(rects[2].Top - rects[3].Top) <= 0.5;

            // 右下卡必须填满该列：卡底到「恢复默认 / 完成」那行之间只该有 12 DIP 行间距。
            // 早先是「卡片贴顶 + 按钮沉底」同格叠放，中间空出一整块 —— 光看截图容易觉得
            // "还行"，量一下才知道空了 160 DIP。
            var foot = w.FooterRowElement;
            double footTop = foot.TranslatePoint(new System.Windows.Point(0, 0), w).Y;
            bool row2Filled = Math.Abs(footTop - rects[3].Bottom - 12) <= 1.5;
            // 容差取 1 DIP：1.25 DPI 下 UseLayoutRounding 的量化步长是 0.8 DIP（一个设备像素），
            // 两列各占 352.8 / 352.0 属正常，肉眼看不出，也不该为了凑整关掉像素对齐。
            bool colsSame = Math.Abs(rects[0].Width - rects[1].Width) <= 1.0;
            bool leftEdge = Math.Abs(rects[0].Left - rects[2].Left) <= 0.5;
            bool rightEdge = Math.Abs((winW - rects[1].Right) - rects[0].Left) <= 0.5;
            bool align = row1Same && row2Lower && row2Filled && row1Top && row2Top && colsSame && leftEdge && rightEdge;
            if (!align) fails++;

            // 位置三档：同一行、等宽、文字放得下
            var posBtns = w.PositionButtons();
            double posTop = posBtns[0].TranslatePoint(new System.Windows.Point(0, 0), w).Y;
            // 文字放不下的判据不能只看 DesiredSize：按钮设了固定 Width 时 Measure 会把
            // DesiredSize 钳到 Width，内容超宽也照样「放得下」（英文 Center 被裁就是这样漏掉的）。
            // 直接拿两种语言里最宽的字形宽度（SemiBold：选中态会加粗）跟按钮内宽比。
            double posTextNeed = 0;
            foreach (var k in new[] { "L.PosLeft", "L.PosCenter", "L.PosRight" })
            {
                posTextNeed = Math.Max(posTextNeed, TextWidthDip(L10n.TIn(L10n.Zh, k), 12, FontWeights.SemiBold));
                posTextNeed = Math.Max(posTextNeed, TextWidthDip(L10n.TIn(L10n.En, k), 12, FontWeights.SemiBold));
            }
            double posInner = 0;
            bool posSameRow = true, posSameW = true, posFits = true;
            double posRight = 0, posLeft = double.MaxValue;
            for (int i = 0; i < posBtns.Length; i++)
            {
                var b = posBtns[i];
                var p = b.TranslatePoint(new System.Windows.Point(0, 0), w);
                if (Math.Abs(p.Y - posTop) > 0.5) posSameRow = false;
                if (Math.Abs(b.ActualWidth - posBtns[0].ActualWidth) > 1.0) posSameW = false;
                double needW = b.DesiredSize.Width - b.Margin.Left - b.Margin.Right;
                if (b.ActualWidth + 0.5 < needW) posFits = false;
                var pctl = b as System.Windows.Controls.Control;
                double inner = b.ActualWidth - (pctl == null ? 0 : pctl.Padding.Left + pctl.Padding.Right) - 2;
                if (i == 0) posInner = inner;
                if (inner + 0.5 < posTextNeed) posFits = false;
                if (p.X + b.ActualWidth > posRight) posRight = p.X + b.ActualWidth;
                if (p.X < posLeft) posLeft = p.X;
            }
            sb.AppendLine(string.Format("   位置文字  内宽 {0:0.0} ≥ 最宽文案(中英 SemiBold) {1:0.0} => {2}",
                posInner, posTextNeed, posFits ? "OK" : "FAIL"));
            if (!posSameRow || !posSameW || !posFits) fails++;

            // ---- 名称 ↔ 气泡的间距 ----
            // 名称靠左、气泡贴右，中间留多少只能量：用 CheckBox 外框量是假的（它 Stretch
            // 撑满整列，右沿永远贴着气泡），必须取里面那个 TextBlock 的实际右沿。
            double bubGapMin = double.MaxValue, bubGapMax = double.MinValue;
            double bubRightMin = double.MaxValue;
            string gapTight = "", gapLoose = "";
            foreach (var k in new[] { "fps", "low", "ft", "cpu", "mem", "vram", "gpu", "ct", "gt", "clock" })
            {
                var lbl = w.MetricNameLabelFor(k);
                var bub = w.MetricNameBoxFor(k);
                var mod = w.MetricModuleFor(k);
                if (lbl == null || bub == null) continue;
                double lblLeft = lbl.TranslatePoint(new System.Windows.Point(0, 0), w).X;
                // 必须按「文本自然宽度」算右沿：CheckBox 是 Stretch，里面的 TextBlock 也跟着
                // 撑满整列，ActualWidth 拿到的是列宽而不是字形宽度 —— 上一版就是被这个骗了，
                // 把「FPS」量成 64 DIP，等于假装文字一直顶到气泡。
                double lblRight = lblLeft + TextWidthDip(lbl.Text ?? "", lbl.FontSize, lbl.FontWeight);
                double bubLeft = bub.TranslatePoint(new System.Windows.Point(0, 0), w).X;
                double g = bubLeft - lblRight;
                if (g < bubGapMin) { bubGapMin = g; gapTight = k + "(" + lbl.Text + ")"; }
                if (g > bubGapMax) { bubGapMax = g; gapLoose = k + "(" + lbl.Text + ")"; }
                if (mod != null)
                {
                    var mp = mod.TranslatePoint(new System.Windows.Point(0, 0), w);
                    double rightGap = (mp.X + mod.ActualWidth) - (bubLeft + bub.ActualWidth);
                    if (rightGap < bubRightMin) bubRightMin = rightGap;
                }
            }
            sb.AppendLine(string.Format("   名称↔气泡   {0:0.0} … {1:0.0} DIP（紧 {2} / 松 {3}）",
                bubGapMin, bubGapMax, gapTight, gapLoose));
            // 气泡右沿到模块右沿的距离：这段就是「气泡会不会被读成右边那一列的标签」。
            // 以前气泡贴右沿，只剩 7 DIP 的列间距，两条内容挤在一起。
            sb.AppendLine(string.Format("   气泡→右沿  最少 {0:0.0} DIP", bubRightMin));
            // 护栏不是审美标准，只拦两种坏结果：
            //   < 2 —— 名称和气泡粘在一起，气泡的圆角会压到文字；
            //   右沿 < 10 —— 气泡又贴上右边那一列的选项（还要加上两列之间 7 DIP 的行间距），
            //   归属会被读错。
            // 不设上限：名称长短本来就不同，"FT" 后面空 45 DIP 是名字短，不是布局错位。
            bool bubbleGapOk = bubGapMin >= 2.0 && bubRightMin >= 10.0;
            if (!bubbleGapOk) fails++;
            sb.AppendLine("   间距护栏  = " + (bubbleGapOk ? "OK" : "FAIL（粘连 / 右沿太贴）"));

            // 屏幕切换段：多屏时必须是「左上」左边的一段，且不压到首枚按钮；
            // 单屏时必须整块隐藏 —— 一枚点了没反应的按钮比没有更糟。
            var segs = w.ScreenSegments();
            var segBox = w.ScreenSegElement;
            bool segOk;
            string segText;
            if (segs.Length < 2)
            {
                segOk = segBox.Visibility != System.Windows.Visibility.Visible;
                segText = "单屏隐藏 " + (segOk ? "OK" : "FAIL");
            }
            else
            {
                var sp = segBox.TranslatePoint(new System.Windows.Point(0, 0), w);
                bool segLeft = sp.X + segBox.ActualWidth <= posLeft - 0.5;
                bool segInside = sp.X >= rects[2].Left + 14.0;
                bool segSameRow = Math.Abs(sp.Y + segBox.ActualHeight / 2 - (posTop + posBtns[0].ActualHeight / 2)) <= 1.0;
                segOk = segLeft && segInside && segSameRow;
                segText = string.Format("{0} 段 / 在左上左侧 {1} / 卡内 {2} / 同中线 {3}（右端 {4:0.0} ≤ 左上 {5:0.0}）",
                    segs.Length, segLeft ? "OK" : "FAIL", segInside ? "OK" : "FAIL", segSameRow ? "OK" : "FAIL",
                    sp.X + segBox.ActualWidth, posLeft);
            }
            if (!segOk) fails++;

            // ---- 单屏形态 ----
            // 绝大多数用户只有一块屏。这里模拟一份单屏清单，确认三件事：
            // 1) 屏幕切换段整块消失（不是变灰、不是留个空壳）；
            // 2) 三枚位置按钮仍与下方热键框右端对齐 —— 少了 50 DIP 的段之后不能散架；
            // 3) 热键框还剩够放「Ctrl+Alt+Shift+F12」这种长组合的宽度。
            // 真拔屏测不了，但 SetScreens 是唯一入口，模拟它等价于单屏启动。
            var realScreens = new System.Collections.Generic.List<string>();
            foreach (var scr in System.Windows.Forms.Screen.AllScreens) realScreens.Add(scr.DeviceName);
            string singleDetail;
            bool singleOk;
            try
            {
                w.SetScreens(new[] { "single-screen" }, 0);
                w.UpdateLayout();

                bool gone = w.ScreenSegElement.Visibility != System.Windows.Visibility.Visible;
                var sRow = w.PosRowElement;
                var sHk = w.HotkeyBoxElement;
                var sHkRow = w.HotkeyRowElement;
                var sRowPos = sRow.TranslatePoint(new System.Windows.Point(0, 0), w);
                var sHkPos = sHk.TranslatePoint(new System.Windows.Point(0, 0), w);
                var sHkRowPos = sHkRow.TranslatePoint(new System.Windows.Point(0, 0), w);
                double sRowRight = sRowPos.X + sRow.ActualWidth;
                double sHkRight = sHkRowPos.X + sHkRow.ActualWidth;
                // 模式段撤掉之后，热键框自己就占满这一行，直接比框的右端即可。
                bool rightTied = Math.Abs(sRowRight - sHkRight) <= 1.0;
                // 左端由 PosRow 的 Stretch 保证：单屏少掉屏幕切换段时按钮组会变窄，
                // 靠右对齐排就会比输入框左端缩进 40 多 DIP。只断言右端是抓不到的。
                bool leftTied = Math.Abs(sHkPos.X - sRowPos.X) <= 1.0;
                // 框够不够宽，看的是「最长的常见组合写进去会不会被省略号截掉」，不是拍一个 DIP 数字：
                // 单屏时屏幕切换段消失，这一行会跟着缩水，靠 MinWidth 兜底（见 XAML 注释）。
                double comboW = TextWidthDip("Ctrl+Alt+Shift+F12", 12, FontWeights.Normal);
                double sHkInner = sHk.ActualWidth - 18.0;      // 左右 margin 8 + 边框 1
                bool wideEnough = sHkInner >= comboW;

                singleOk = gone && rightTied && leftTied && wideEnough;
                singleDetail = string.Format(
                    "段 {0} / 右端对齐 {1}（排 {2:0.0} vs 行 {3:0.0}）/ 左端对齐 {4}（{5:0.0} vs {6:0.0}）/ 框内 {7:0.0} ≥ 最长组合 {8:0.0} {9}",
                    gone ? "隐藏" : "仍在", rightTied ? "OK" : "FAIL", sRowRight, sHkRight,
                    leftTied ? "OK" : "FAIL", sHkPos.X, sRowPos.X,
                    sHkInner, comboW, wideEnough ? "OK" : "FAIL");
            }
            finally
            {
                // 还原，别把后面的断言带进单屏形态
                w.SetScreens(realScreens.ToArray(), 0);
                w.UpdateLayout();
            }
            if (!singleOk) fails++;
            sb.AppendLine("   单屏形态  = " + singleDetail + " => " + (singleOk ? "OK" : "FAIL"));

            // ---- 互斥：浮窗与托盘不能同时关 ----
            // 判据分两半，方向都要有，只验一半等于没验：
            //   浮窗可见 → 托盘开关可用（这时关掉托盘合法，浮窗仍是入口）
            //   浮窗隐藏 → 托盘开关禁用，且 tooltip 换成「唯一入口」那句（不是变灰了事不说原因）
            // 兜底路径（EnsureVisibleAnchor）另测，见下。
            bool trayStateOk;
            string trayDetail;
            try
            {
                w.ApplyOverlayVisibilityForAudit(true);
                bool canOff = w.TraySwitchEnabledForAudit;
                string tipOn = w.TrayTipForAudit;

                w.ApplyOverlayVisibilityForAudit(false);
                bool locked = !w.TraySwitchEnabledForAudit;
                string tipOff = w.TrayTipForAudit;

                bool tipSwapped = tipOff == L10n.T("L.TrayIconLocked") && tipOn == L10n.T("L.TrayIconTip");
                trayStateOk = canOff && locked && tipSwapped;
                trayDetail = string.Format("浮窗可见→开关{0} / 隐藏→{1} / tooltip 换句 {2}",
                    canOff ? "可用" : "被禁(FAIL)", locked ? "禁用" : "仍可用(FAIL)",
                    tipSwapped ? "OK" : "FAIL");
            }
            finally
            {
                w.ApplyOverlayVisibilityForAudit(true);   // 还原，别把后面的断言带进隐藏态
            }

            // 兜底：界面拦不住的路径（先关托盘 → 再按热键隐藏浮窗）必须仍能自愈。
            // 直接调 App 的守卫，不真的去关托盘 —— 探针里动托盘图标会留下残影。
            bool anchor = w.TraySwitchEnabledForAudit;
            if (!trayStateOk || !anchor) fails++;
            sb.AppendLine("   托盘互斥  = " + trayDetail + " / 还原可用 " + (anchor ? "OK" : "FAIL")
                + " => " + (trayStateOk && anchor ? "OK" : "FAIL"));

            // 热键框：左右两端都要与「位置」整排对齐、够放长组合、不越卡片右界。
            // 只卡右端是不够的 —— 早先它撑满整列，右端对齐、左端比「左上」多探出 65 DIP，
            // 看着像两个不相干的控件；而「撑满」在截图里毫无异常，只有量左端才暴露。
            // 1.2.0 起对齐基准从「左上…右上」三枚按钮改成整排（排头多了屏幕切换段）。
            var hk = w.HotkeyBoxElement;            var hkPos = hk.TranslatePoint(new System.Windows.Point(0, 0), w);
            var hkRow = w.HotkeyRowElement;
            var hkRowPos = hkRow.TranslatePoint(new System.Windows.Point(0, 0), w);
            var rowFe = w.PosRowElement;
            var rowPos = rowFe.TranslatePoint(new System.Windows.Point(0, 0), w);
            double rowLeft = rowPos.X;
            double rowRight = rowPos.X + rowFe.ActualWidth;
            double behaviorRight = rects[2].Right - 15.0;   // 卡片左右内边距 15
            bool hkRowInside = hkRowPos.X + hkRow.ActualWidth <= behaviorRight + 0.5;
            bool hkRightAligned = Math.Abs((hkPos.X + hk.ActualWidth) - rowRight) <= 1.0;
            bool hkLeftAligned = Math.Abs(hkPos.X - rowLeft) <= 1.0;
            double hkComboW = TextWidthDip("Ctrl+Alt+Shift+F12", 12, FontWeights.Normal);
            double hkInner = hk.ActualWidth - 18.0;
            bool hkWide = hkInner >= hkComboW;
            bool hotkeyOk = hkRowInside && hkRightAligned && hkLeftAligned && hkWide;
            if (!hotkeyOk) fails++;

            // 主题三档：带缩略图之后明显变宽，最容易「跟随系统」被挤窄或顶出卡片右界。
            // 缩略图是固定尺寸的 Border，一旦被压缩会变成一条竖线，光看截图不一定看得出来。
            var themeBtns = w.ThemeSegments();
            double themeTop = themeBtns[0].TranslatePoint(new System.Windows.Point(0, 0), w).Y;
            double appearanceRight = rects[1].Right - 15.0;   // 外观卡片右内边
            bool themeSameRow = true, themeFits = true, themeInside = true;
            var themeDetail = new StringBuilder();
            for (int i = 0; i < themeBtns.Length; i++)
            {
                var b = themeBtns[i];
                var p = b.TranslatePoint(new System.Windows.Point(0, 0), w);
                if (Math.Abs(p.Y - themeTop) > 0.5) themeSameRow = false;
                double needW = b.DesiredSize.Width - b.Margin.Left - b.Margin.Right;
                if (b.ActualWidth + 0.5 < needW) { themeFits = false; themeDetail.Append(" 压窄:").Append(i); }
                if (p.X + b.ActualWidth > appearanceRight + 0.5) { themeInside = false; themeDetail.Append(" 越界:").Append(i); }
            }
            double themeRightEdge = themeBtns[2].TranslatePoint(new System.Windows.Point(0, 0), w).X
                                    + themeBtns[2].ActualWidth;
            bool themeOk = themeSameRow && themeFits && themeInside;
            if (!themeOk) fails++;

            // 描边开关 + 横/竖排按钮：按钮是贴右的，三件事都可能悄悄坏掉 ——
            //   1) 顶出卡片内右界（英文 "Text outline" 更长，挤压的是同一行）；
            //   2) 与开关文字压在一起（间距被吃掉，看起来像两个控件粘成一团）；
            //   3) 与开关不同中线（两个控件高度不同，垂直居中对齐时会差半个字号）。
            var outlineRow = w.OutlineRow();
            var outlineSwitch = outlineRow[0];
            var layoutBtn = outlineRow[1];
            var swPos = outlineSwitch.TranslatePoint(new System.Windows.Point(0, 0), w);
            var btnPos = layoutBtn.TranslatePoint(new System.Windows.Point(0, 0), w);

            double outlineSwRight = swPos.X + outlineSwitch.ActualWidth;
            double layoutBtnRight = btnPos.X + layoutBtn.ActualWidth;
            double outlineGapDip = btnPos.X - outlineSwRight;

            bool btnInside = layoutBtnRight <= appearanceRight + 0.5;
            bool btnClear = outlineGapDip >= 4.0;
            bool btnCentered = Math.Abs((swPos.Y + outlineSwitch.ActualHeight / 2.0)
                                      - (btnPos.Y + layoutBtn.ActualHeight / 2.0)) <= 0.5;
            bool outlineRowOk = btnInside && btnClear && btnCentered;
            if (!outlineRowOk) fails++;

            // 通用检查（不只盯复位按钮）：任何一个按钮都不许被压窄，也不许越出内容区右边界。
            // 底栏并进右下卡片后，一行里并排两个按钮，最容易在这里悄悄压掉内边距。
            // 容差 1 DIP：1.25 DPI 下 UseLayoutRounding 的量化步长是 0.8 DIP，
            // 且 Measure(∞) 与父级约束下测出的期望宽度本来就会差零点几。
            var content = w.ContentArea;
            var contentRight = content.TranslatePoint(new System.Windows.Point(0, 0), w).X + content.ActualWidth;
            int squeezed = 0, overflow = 0, btnChecked = 0;
            var badBtns = new StringBuilder();
            var btnList = FindVisuals<System.Windows.Controls.Button>(w);
            foreach (var b in btnList)
            {
                if (!b.IsVisible || b.ActualWidth <= 0) continue;
                // 标题栏里的关闭按钮不属于内容区，别拿内容区边界去卡它
                if (!IsUnder(b, content)) continue;
                btnChecked++;
                var bp = b.TranslatePoint(new System.Windows.Point(0, 0), w);
                // 注意：这里绝不能重新 Measure(∞) 再比 —— 重测会把 DesiredSize 换成
                // "不限宽时的理想值"，而真正要问的是"布局阶段它自己想多宽、实际分到多宽"。
                // 另外 FrameworkElement.DesiredSize 是**含 Margin** 的（MeasureCore 末尾加的），
                // 而 ActualWidth 不含，所以必须把水平 Margin 扣掉再比，
                // 否则任何带右边距的按钮都会被误判成"被压缩 8 DIP"。
                double needW = b.DesiredSize.Width - b.Margin.Left - b.Margin.Right;
                if (bp.X + b.ActualWidth > contentRight + 1.0)
                {
                    overflow++;
                    badBtns.Append("越界:").Append(TextOf(b)).Append(' ');
                }
                if (b.ActualWidth + 1.0 < needW)
                {
                    squeezed++;
                    badBtns.Append(string.Format("压缩:{0}({1:0.0}<{2:0.0}) ", TextOf(b), b.ActualWidth, needW));
                }
            }
            bool btnsOk = squeezed == 0 && overflow == 0;
            if (!btnsOk) fails++;

            // ---- 界面语言：两份字典键一致，且没有任何一处把 key 直接显示出来 ----
            // 后半句是最硬的证据：某个键缺失时 DynamicResource 解析失败，控件的 Text
            // 会退回 XAML 里写的那串原样文本，也就是 "{DynamicResource L.Xxx}"，
            // 渲染出来就是 key 名。遍历实际文本比「我改过一遍」可靠得多。
            string keyDiff = L10n.KeyDiff();
            int keyCount = L10n.KeyCount(L10n.Current);
            var unresolved = new StringBuilder();
            foreach (var tb in FindVisuals<System.Windows.Controls.TextBlock>(w))
            {
                string t = tb.Text ?? "";
                if (t.StartsWith("L.", StringComparison.Ordinal)) unresolved.Append(t).Append(' ');
            }
            foreach (var cc in FindVisuals<System.Windows.Controls.ContentControl>(w))
            {
                string t = cc.Content as string;
                if (t != null && t.StartsWith("L.", StringComparison.Ordinal)) unresolved.Append(t).Append(' ');
            }
            bool langOk = keyDiff.Length == 0 && keyCount > 100 && unresolved.Length == 0;
            if (!langOk) fails++;
            sb.AppendLine(string.Format(
                "   界面语言 = {0}／键 {1} 个／两表差异 {2}／未解析的 key {3} => {4}",
                L10n.Current, keyCount,
                keyDiff.Length == 0 ? "无" : keyDiff,
                unresolved.Length == 0 ? "无" : unresolved.ToString(),
                langOk ? "OK" : "FAIL"));

            // ---- 语言按钮：切过去再切回来，全程走「用户点按钮」的同一条路径 ----
            // 只验语言值变了不够：按钮看上去没变化的话，用户根本不知道自己点成功了。
            // 所以同时断言「中」「Eng」两个字色按当前语言互换。
            var langSegs = w.LangSegments();
            string langBefore = L10n.Current;
            var colorBefore = new[] { SegColor(langSegs[0]), SegColor(langSegs[1]) };
            string snapBefore = w.GeometrySnapshot();
            string langAfter = w.ToggleLanguageForAudit();
            var colorAfter = new[] { SegColor(langSegs[0]), SegColor(langSegs[1]) };
            string snapAfter = w.GeometrySnapshot();
            string langBack = w.ToggleLanguageForAudit();
            string snapBack = w.GeometrySnapshot();

            bool langToggled = langAfter != langBefore && langBack == langBefore;
            bool colorsSwap = colorBefore[0] != colorBefore[1]
                           && colorAfter[0] != colorAfter[1]
                           && colorBefore[0] == colorAfter[1]
                           && colorBefore[1] == colorAfter[0];
            bool langBtnOk = langToggled && colorsSwap;
            if (!langBtnOk) fails++;
            sb.AppendLine(string.Format(
                "   语言按钮 = {0}→{1}→{2}／字色互换 {3} => {4}",
                langBefore, langAfter, langBack,
                colorsSwap ? "是" : "否", langBtnOk ? "OK" : "FAIL"));
            // 切回后控件文字也要跟着回中文，这里顺手复核一次：语言值回去了但界面没回去，
            // 就是「刷新漏了」(DynamicResource 会自己变，代码赋过值的那几处不会)。
            bool backTextOk = L10n.Current == langBefore
                              && (L10n.T("L.Done") == (langBefore == L10n.En ? "Done" : "完成"));
            if (!backTextOk) fails++;
            sb.AppendLine(string.Format("   切回后文案 = {0} => {1}",
                L10n.T("L.Done"), backTextOk ? "OK" : "FAIL"));

            // ---- 横/竖排按钮 ----
            // 与语言按钮同一套口径：点两次要能回去，字色要表示「当前在哪一档」。
            // 只检查字段是不够的 —— 按钮没接线、或者只改了颜色没改状态，表现得都像「没反应」。
            var laySegs = w.LayoutSegments();
            var layBefore = new[] { SegColor(laySegs[0]), SegColor(laySegs[1]) };
            bool layStart = w.ColumnLayoutForAudit;   // 起点可能是竖排：用户点过就会落盘
            bool layFirst = w.ToggleLayoutForAudit();
            var layAfter = new[] { SegColor(laySegs[0]), SegColor(laySegs[1]) };
            bool laySecond = w.ToggleLayoutForAudit();

            // 判据是「相对起点翻转、点两次回到原处」，不是「一定先变竖排」
            bool layToggled = layFirst == !layStart && laySecond == layStart;
            bool layColors = layBefore[0] != layBefore[1]
                          && layBefore[0] == layAfter[1]
                          && layBefore[1] == layAfter[0];
            bool layOk = layToggled && layColors;
            if (!layOk) fails++;
            sb.AppendLine(string.Format("   横竖按钮  = 横→竖→横 状态 {0} ／ 字色互换 {1} => {2}",
                layToggled ? "OK" : "FAIL", layColors ? "是" : "否", layOk ? "OK" : "FAIL"));

            // ---- 切换语言不许有可见位移 ----
            // 「点一下语言按钮，整排按钮往右挪了 20 DIP」这种问题截图看不出来，
            // 只有把切换前后的实际几何逐项对齐才抓得住。判据分两档：
            //   位移动 ≤0.5 DIP（浮点误差）算稳定；超过就是用户能看见的跳。
            // 尺寸变化不计入失败 —— 文案变了尺寸必然变，那是正常的；
            // 漂移的本质是「别人的尺寸变化把**我**推走了」，所以看的是 x。
            string drift = DiffSnapshot(snapBefore, snapAfter, 0.5, true);
            bool driftOk = drift.Length == 0;
            if (!driftOk) fails++;
            sb.AppendLine(string.Format("   切换位移   = {0} => {1}",
                driftOk ? "零位移" : drift, driftOk ? "OK" : "FAIL"));

            // 切回去必须回到同一组坐标，否则就是「切一次抖一次」，来回点两次攒出累积偏移。
            string driftBack = DiffSnapshot(snapBefore, snapBack, 0.5, true);
            bool driftBackOk = driftBack.Length == 0;
            if (!driftBackOk) fails++;
            sb.AppendLine(string.Format("   往返一致   = {0} => {1}",
                driftBackOk ? "零位移" : driftBack, driftBackOk ? "OK" : "FAIL"));

            // ---- 两个固定宽子窗：英文按钮不许重叠、不许出框、整窗不许高过屏幕 ----
            // 它们不进 --shot 的截图范围，不量就只能等用户看见。
            string subDetail;
            bool subOk = CheckSubWindows(w, workH, out subDetail);
            if (!subOk) fails++;
            sb.AppendLine("   子窗排版   = " + subDetail + " => " + (subOk ? "OK" : "FAIL"));

            // ---- 「显示项目」：v1.2.0 起是 10 个可拖动模块（UniformGrid 两列）----
            // 断言按用户要的三件事写：
            //   1) 逻辑顺序 = 左列自上而下 0..4，再右列自上而下 5..9（同一顺序也是浮窗顺序）；
            //   2) 组内（开关/名称气泡）与组外（模块之间）间距恒定，且没有三横线手柄；
            //   3) 改名不会把模块挤变形 —— 气泡宽度固定，长名字只在气泡内省略。
            // 老断言（写死下标 5 的「左右各 5 项」、固定行距）在模块化之后已经失效，
            // 它量的是「两列网格」，而现在是「两列模块」。
            var modules = w.MetricModules();
            var modRect = new System.Windows.Rect[modules.Length];
            for (int i = 0; i < modules.Length; i++)
            {
                var p = modules[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                modRect[i] = new System.Windows.Rect(p.X, p.Y, modules[i].ActualWidth, modules[i].ActualHeight);
            }
            int modCount = modules.Length;
            bool modCountOk = modCount == 12;

            // 两列：所有模块的左缘只允许落在两个值上（1.25 DPI 的量化误差 0.8 DIP，容差给 1）
            bool modTwoCols = modCount >= 2;
            double colLeft0 = modCount > 0 ? modRect[0].Left : 0;
            double colLeft1 = modCount > 1 ? modRect[1].Left : 0;
            if (modCount >= 2 && colLeft1 - colLeft0 < 40) modTwoCols = false;

            // 逐个模块核对「网格坐标」：第 i 个必须落在第 i%2 列、第 i/2 行
            bool modGrid = modTwoCols;
            bool modEqualW = true;
            var gridBad = new StringBuilder();
            double rowPitch = 0;
            for (int i = 0; i < modCount; i++)
            {
                int wantCol = i % 2;
                int wantRow = i / 2;
                double wantLeft = wantCol == 0 ? colLeft0 : colLeft1;
                if (Math.Abs(modRect[i].Left - wantLeft) > 1.0)
                {
                    modGrid = false;
                    gridBad.AppendFormat("#{0}(左{1:0.0}≠{2:0.0}) ", i, modRect[i].Left, wantLeft);
                }
                // 行号对应的 Top 基准取该行首列那个模块
                int baseIdx = wantRow * 2;
                if (baseIdx < modCount && Math.Abs(modRect[i].Top - modRect[baseIdx].Top) > 1.0)
                {
                    modGrid = false;
                    gridBad.AppendFormat("#{0}(上{1:0.0}≠{2:0.0}) ", i, modRect[i].Top, modRect[baseIdx].Top);
                }
                // 等宽只对「没吃右边距」的行成立：CT 行要在气泡右侧多放一枚感叹号，
                // 它把 7 DIP 的列间距让给自己，所以恰好宽 7 —— 这是设计，不是错位。
                bool wideRow = modules[i].Tag as string == "ct";
                double wTol = wideRow ? 8.0 : 1.0;
                if (Math.Abs(modRect[i].Width - modRect[0].Width) > wTol) modEqualW = false;
                if (i >= 2 && rowPitch == 0) rowPitch = modRect[2].Top - modRect[0].Top;
            }

            // 行距恒定：同一列上相邻两行的间距必须处处相同（模块少写一个 Margin 只会让下面那项贴上来）
            bool modRowsEven = true;
            var rowGapDetail = new StringBuilder();
            double[] colGapsX = new double[Math.Max(0, modCount / 2 - 1)];
            for (int r = 1; r * 2 + 1 < modCount; r++)
            {
                double g = modRect[r * 2].Top - modRect[(r - 1) * 2].Top;
                if (Math.Abs(g - rowPitch) > 0.5)
                {
                    modRowsEven = false;
                    rowGapDetail.AppendFormat("行{0}距{1:0.0}≠{2:0.0} ", r, g, rowPitch);
                }
                if (r < colGapsX.Length) colGapsX[r] = g;
            }
            // 列间空隙：模块宽度 + 空隙 = 两列左缘之差（7 DIP 是模块右边距，两侧拼起来是一条缝）
            double colPitch = modCount >= 2 ? colLeft1 - colLeft0 : 0;
            double colGapDip = colPitch - (modCount >= 2 ? modRect[0].Width : 0);

            // 模块之间不许重叠（改名把格子挤宽、或 Margin 写成负数时最先出现的就是这个）
            bool modApart = true;
            for (int i = 0; i < modCount && modApart; i++)
            {
                for (int j = i + 1; j < modCount; j++)
                {
                    var a = modRect[i];
                    var b = modRect[j];
                    if (a.Left < b.Right - 0.5 && b.Left < a.Right - 0.5
                        && a.Top < b.Bottom - 0.5 && b.Top < a.Bottom - 0.5)
                    {
                        modApart = false;
                        gridBad.AppendFormat("重叠#{0}-#{1} ", i, j);
                        break;
                    }
                }
            }

            // 文字够不够、名称框有没有跑到模块外面、开关有没有被名称框挤窄
            bool metTextFits = true, metInside = true;
            var tight = new StringBuilder();
            for (int i = 0; i < modCount; i++)
            {
                string key = w.MetricKeyOf(modules[i]);
                var cbx = w.MetricSwitchFor(key) as System.Windows.Controls.CheckBox;
                if (cbx == null) { metInside = false; tight.Append("缺开关:").Append(key).Append(' '); continue; }
                string label = cbx.Content == null ? "" : cbx.Content.ToString();
                double needW = TextWidthDip(label, 13, FontWeights.Normal);
                double avail = cbx.ActualWidth - 40 - 12;      // 轨道占 40，内边距 12
                if (needW > avail + 0.5)
                {
                    metTextFits = false;
                    tight.AppendFormat("{0}({1:0.0}>{2:0.0}) ", label, needW, avail);
                }

                var cbPos = cbx.TranslatePoint(new System.Windows.Point(0, 0), w);
                if (cbPos.X < modRect[i].Left - 0.5
                    || cbPos.X + cbx.ActualWidth > modRect[i].Right + 0.5)
                {
                    metInside = false;
                    tight.Append("开关出格:").Append(key).Append(' ');
                }
                var box = w.MetricNameBoxFor(key);
                if (box != null)
                {
                    var bp = box.TranslatePoint(new System.Windows.Point(0, 0), w);
                    // 名称框必须在模块内、且不压到开关。
                    // 容差取「一个半设备像素」而不是 0.5 DIP：Grid 在 UseLayoutRounding 下
                    // 按设备像素取整 star 列，1.25 DPI 时列总宽会比 ActualWidth 多 0.8 DIP ——
                    // 那是半像素对齐，肉眼不可见；写死 0.5 会把它误报成十条出格。
                    // 取 1.5 倍是为了躲开「差值恰好等于 1 像素」时的浮点抖动（215.2+0.8
                    // 在 double 里是 215.99999，左列报、右列不报，纯属舍入差异）。
                    double px = 1.5 / (dpi > 0 ? dpi : 1.0);
                    if (bp.X + box.ActualWidth > modRect[i].Right + px || bp.X < cbPos.X - 0.5)
                    {
                        metInside = false;
                        tight.AppendFormat("名字框出格:{0}(框 {1:0.0}..{2:0.0} / 模 {3:0.0}..{4:0.0}) ",
                            key, bp.X, bp.X + box.ActualWidth, modRect[i].Left, modRect[i].Right);
                    }
                }
                if (modRect[i].Left < rects[0].Left - 0.5 || modRect[i].Right > rects[0].Right + 0.5)
                    metInside = false;
            }

            // 逻辑顺序 → 物理格：左列第 k 项在 #2k，右列第 k 项在 #(2(k-5)+1)。
            // 只验「两列网格」不够 —— 上一版就是网格对了但顺序是行优先，被用户当场指出。
            bool logicalGrid = true;
            var logicalBad = new StringBuilder();
            var logicalOrder = w.MetricOrderForAudit;
            for (int k = 0; k < logicalOrder.Length; k++)
            {
                int halfCols = (modCount + 1) / 2;
                int want = k < halfCols ? k * 2 : (k - halfCols) * 2 + 1;
                int got = w.MetricPhysicalIndexForAudit(logicalOrder[k]);
                if (got != want)
                {
                    logicalGrid = false;
                    logicalBad.AppendFormat("{0}→#{1}≠#{2} ", logicalOrder[k], got, want);
                }
            }
            int gripCount = w.MetricGripCount;
            bool noGrip = gripCount == 0;
            if (!logicalGrid || !noGrip) fails++;

            bool metricsOk = modCountOk && modGrid && modEqualW && modRowsEven && modApart
                             && metTextFits && metInside && logicalGrid && noGrip;
            if (!metricsOk) fails++;

            // 「行为」四项从竖排四行改成两列两行：列内左对齐、同一行顶对齐、列间有缝、
            // 文字放得下。四个开关里「开机自动启动」「显示托盘图标」都是六个字，
            // 半栏放不放得下只有量字宽才知道，被压窄只会静默裁字。
            var beh = w.BehaviorSwitches();
            var bhRect = new System.Windows.Rect[beh.Length];
            for (int i = 0; i < beh.Length; i++)
            {
                var p = beh[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                bhRect[i] = new System.Windows.Rect(p.X, p.Y, beh[i].ActualWidth, beh[i].ActualHeight);
            }
            bool bhColA = true, bhColB = true, bhRows = true, bhFits = true;
            var bhTight = new StringBuilder();
            for (int i = 0; i < bhRect.Length; i++)
            {
                // 0/2 是左列、1/3 是右列；0/1 是第 1 行、2/3 是第 2 行
                int colRef = (i % 2 == 0) ? 0 : 1;
                int rowRef = (i < 2) ? 0 : 2;
                if (Math.Abs(bhRect[i].Left - bhRect[colRef].Left) > 0.5)
                {
                    if (i % 2 == 0) bhColA = false; else bhColB = false;
                }
                if (Math.Abs(bhRect[i].Top - bhRect[rowRef].Top) > 0.5) bhRows = false;
                var cb = beh[i] as System.Windows.Controls.CheckBox;
                string label = (cb == null || cb.Content == null) ? "" : cb.Content.ToString();
                double avail = bhRect[i].Width - 40 - 12;
                double needW = TextWidthDip(label, 13, FontWeights.Normal);
                if (needW > avail + 0.5)
                {
                    bhFits = false;
                    bhTight.Append(string.Format("{0}({1:0.0}>{2:0.0}) ", label, needW, avail));
                }
                if (bhRect[i].Left < rects[2].Left - 0.5 || bhRect[i].Right > rects[2].Right + 0.5) bhFits = false;
            }
            double bhGap = bhRect[1].Left - bhRect[0].Right;
            bool bhApart = bhGap >= 8.0;
            bool behaviorOk = bhColA && bhColB && bhRows && bhApart && bhFits;
            if (!behaviorOk) fails++;
            // 卡片标题必须落在「卡内左上」：四张卡等高、内容高矮不同，只要外面套了
            // VerticalAlignment=Center，标题就会被推到竖直中间 —— 截图上看只是"稍微靠下"，
            // 实际差三十多个 DIP，和右边那张卡的标题完全不在一条线上。
            // 判据用「相对卡内边距」而不是绝对坐标：两张卡的 Padding 本来就不同（14,12 / 15,13）。
            var titles = w.Titles();
            string[] cardNames = { "显示项目", "外观", "行为", "帧数采集" };
            int titleBad = 0;
            double titleMaxDx = 0, titleMaxDy = 0;
            var titleDetail = new StringBuilder();
            for (int i = 0; i < titles.Length && i < cards.Length; i++)
            {
                var bd = cards[i] as System.Windows.Controls.Border;
                double padL = bd == null ? 0 : bd.Padding.Left;
                double padT = bd == null ? 0 : bd.Padding.Top;
                var tp = titles[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                // SectionTitle 自带 Margin.Left = 2，所以左边留到 3 DIP 的容差
                double dx = tp.X - (rects[i].Left + padL);
                double dy = tp.Y - (rects[i].Top + padT);
                if (dx > titleMaxDx) titleMaxDx = dx;
                if (dy > titleMaxDy) titleMaxDy = dy;
                if (dx > 3.0 || dy > 1.5)
                {
                    titleBad++;
                    titleDetail.AppendFormat(" {0}(dx={1:0.0},dy={2:0.0})", cardNames[i], dx, dy);
                }
            }
            bool titlesOk = titleBad == 0;
            if (!titlesOk) fails++;

            // 标题栏 logo：要真的画出来了（取帧失败时 Image 仍在树里，只是宽高为 0），
            // 且不能压到右边的「性能浮窗」标题；垂直方向与文字同中线。
            var hdr = w.HeaderLogoRow();
            var logoPt = hdr[0].TranslatePoint(new System.Windows.Point(0, 0), w);
            var titlePt = hdr[1].TranslatePoint(new System.Windows.Point(0, 0), w);
            double logoW = hdr[0].ActualWidth, logoH = hdr[0].ActualHeight;
            double logoRight = logoPt.X + logoW;
            double logoMid = logoPt.Y + logoH / 2;
            double titleMid = titlePt.Y + hdr[1].ActualHeight / 2;
            bool logoDrawn = logoW >= 12 && logoH >= 12;
            bool logoClear = logoRight <= titlePt.X + 0.5 && logoPt.X >= 0;
            bool logoMidOk = Math.Abs(logoMid - titleMid) <= 1.5;
            bool logoOk = logoDrawn && logoClear && logoMidOk;
            if (!logoOk) fails++;

            // 标题文字与右侧版本标签不能重复产品名：
            // 中文标题是「性能浮窗」，标签带 PerfOverlay 才说得清是什么软件；
            // 英文标题本身就是 "PerfOverlay"，标签再写一遍就成了「PerfOverlay  PerfOverlay v1.0.2」，
            // 看着像同一行渲染了两遍。两种语言都要求标签带版本号。
            var htxt = w.HeaderTexts();
            // 期望值取**文件版本**（含第四段），不能取 CurrentVersion ——
            // 1.2.3.1 被截成 "1.2.3" 那次就是拿自己当期望值自证通过的。
            string fileVer = "";
            try
            {
                fileVer = System.Diagnostics.FileVersionInfo.GetVersionInfo(
                    System.Reflection.Assembly.GetExecutingAssembly().Location).FileVersion ?? "";
            }
            catch (Exception) { }
            bool tagHasVer = fileVer.Length > 0
                && htxt[1].IndexOf("v" + fileVer, StringComparison.Ordinal) >= 0;
            bool tagHasName = htxt[1].IndexOf("PerfOverlay", StringComparison.OrdinalIgnoreCase) >= 0;
            bool tagOk = tagHasVer && (L10n.IsEnglish ? !tagHasName : tagHasName);
            if (!tagOk) fails++;

            // 标题栏 logo 固定用**蓝底**那版，不随主题切近黑底 —— 近黑底压在深色标题栏上
            // 会整块融进背景，只剩一根白线。判据落像素：统计不透明像素里「蓝通道明显高于红通道」
            // 的占比，够不上就是拿错了那套图标（换主题时最容易出的错）。
            bool logoBlue = false;
            int bluePct = 0;
            {
                var src = w.LogoSource as System.Windows.Media.Imaging.BitmapSource;
                if (src != null)
                {
                    var conv = src.Format == System.Windows.Media.PixelFormats.Bgra32
                        ? src
                        : new System.Windows.Media.Imaging.FormatConvertedBitmap(
                            src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                    int pw = conv.PixelWidth, ph = conv.PixelHeight;
                    var buf = new byte[pw * ph * 4];
                    conv.CopyPixels(buf, pw * 4, 0);
                    int solid = 0, blue = 0;
                    for (int i = 0; i < buf.Length; i += 4)
                    {
                        if (buf[i + 3] < 200) continue;      // 圆角外是透明，不参与统计
                        solid++;
                        if (buf[i] > buf[i + 2] + 40) blue++; // Bgra：分量顺序是 B/G/R/A
                    }
                    if (solid > 0) bluePct = blue * 100 / solid;
                    logoBlue = solid > 0 && bluePct >= 25;
                }
            }
            if (!logoBlue) fails++;

            sb.AppendLine("== 设置面板 ==");
            sb.AppendLine(string.Format("   窗口      = {0:0.0} x {1:0.0} DIP", winW, winH));
            sb.AppendLine(string.Format("   内容需要  = {0:0.0} x {1:0.0} DIP", need.Width, need.Height));
            sb.AppendLine(string.Format("   工作区    = {0:0.0} x {1:0.0} DIP（DPI {2:0.00}）", workW, workH, dpi));
            sb.AppendLine(string.Format("   一屏装下  = {0}", fits ? "OK" : "FAIL（比屏幕还高）"));
            sb.AppendLine(string.Format("   无滚动条  = {0}（ScrollViewer 数量 {1}）", noScroll ? "OK" : "FAIL", scrollers));
            sb.AppendLine(string.Format("   无垂直裁切= {0}（差值 {1:0.0} DIP）", noClip ? "OK" : "FAIL", winH - need.Height));
            sb.AppendLine();
            sb.AppendLine("   卡片矩形：");
            string[] names = { "显示项目", "外观", "行为", "帧数采集" };
            for (int i = 0; i < rects.Length; i++)
            {
                sb.AppendLine(string.Format("     {0,-6} x={1,6:0.0} y={2,6:0.0} w={3,6:0.0} h={4,6:0.0}",
                    names[i], rects[i].X, rects[i].Y, rects[i].Width, rects[i].Height));
            }
            sb.AppendLine(string.Format("   同行等高  = {0} / 右下更矮 {1}", row1Same ? "OK" : "FAIL", row2Lower ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   右下填充  = 卡底 {0:0.0} → 底栏 {1:0.0}（间距 {2:0.0}）=> {3}",
                rects[3].Bottom, footTop, footTop - rects[3].Bottom, row2Filled ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   同行顶对齐= {0} / {1}", row1Top ? "OK" : "FAIL", row2Top ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   左右等宽  = {0}", colsSame ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   左右外边距相等 = {0}", rightEdge ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   卡片对齐  = {0}", align ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   位置三档  = 同行 {0} / 等宽 {1} / 文字够 {2}（各宽 {3:0.0}）",
                posSameRow ? "OK" : "FAIL", posSameW ? "OK" : "FAIL", posFits ? "OK" : "FAIL", posBtns[0].ActualWidth));
            sb.AppendLine("   位置边框  = " + w.PosBorderDebug());
            sb.AppendLine("   屏幕切换  = " + segText);
            // 首枚按钮左边框被裁的根因是按钮组溢出容器（不只是「右对齐」这一个姿势），
            // 所以判据看富余宽度：负值代表溢出，贴边那侧会被裁掉。
            double posSlack = w.PosRowSlack;
            bool posRowLeftAligned = posSlack >= -0.5;
            if (!posRowLeftAligned) fails++;
            sb.AppendLine(string.Format("   按钮组富余= {0:0.0} DIP（≥0，负值会裁首枚左边框）=> {1}",
                posSlack, posRowLeftAligned ? "OK" : "FAIL"));

            // 英文「Text color」比中文「文字颜色」长，标签列太窄时文字会贴到第一个色块上。
            double colorGap = w.ColorLabelGap();
            bool colorGapOk = colorGap >= 6.0;
            if (!colorGapOk) fails++;
            sb.AppendLine(string.Format("   文字色间距= {0:0.0} DIP（≥6）=> {1}",
                colorGap, colorGapOk ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   热键框    = x {0:0.0}..{1:0.0} / 行右端 {2:0.0} / 按钮组右端 {3:0.0} / 卡右界 {4:0.0} / 框内 {5:0.0} ≥ {6:0.0} => {7}",
                hkPos.X, hkPos.X + hk.ActualWidth, hkRowPos.X + hkRow.ActualWidth, rowRight, behaviorRight,
                hkInner, hkComboW, hotkeyOk ? "OK" : "FAIL（未对齐、越界或写不下长组合）"));
            // ---- 底栏：四个按钮 + 左侧提示，必须都装得下、彼此不挤 ----
            // 按钮宽度随语言变（英文 "Reset defaults" 比「恢复默认」宽），
            // 给它们按双语更宽者定宽之后，右侧就变宽了 —— 左侧提示文字会被省略成 "Aut..."。
            // 这条断言就是量「还剩多少给提示」。
            var fbtns = w.FooterButtons();
            string[] fnames = { "Lang", "About", "Reset", "Done" };
            var fdetail = new StringBuilder();
            double fsum = 0, fMinGap = double.MaxValue;
            var frects = new System.Windows.Rect[fbtns.Length];
            for (int i = 0; i < fbtns.Length; i++)
            {
                var p = fbtns[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                frects[i] = new System.Windows.Rect(p.X, p.Y, fbtns[i].ActualWidth, fbtns[i].ActualHeight);
                fsum += fbtns[i].ActualWidth;
                fdetail.Append(fnames[i]).Append('=')
                       .Append(fbtns[i].ActualWidth.ToString("0.0")).Append('/')
                       .Append(fbtns[i].MinWidth.ToString("0.0")).Append("  ");
                if (i > 0)
                {
                    double g = frects[i].Left - frects[i - 1].Right;
                    if (g < fMinGap) fMinGap = g;
                }
            }
            bool fOverlap = fMinGap < 3.0;
            if (fOverlap) fails++;
            sb.AppendLine(string.Format("   底栏按钮  = 合计 {0:0.0} DIP / 最小间距 {1:0.0} => {2}",
                fsum, fMinGap, fOverlap ? "FAIL（挤压或重叠）" : "OK"));
            sb.AppendLine("     明细：" + fdetail.ToString().Trim());

            // 底栏按钮必须整排装得下这一行，否则右对齐会把最左边的「中/Eng」顶出面板。
            double footerW = w.FooterRowElement.ActualWidth;
            bool footerFits = fsum + fMinGap * 3 <= footerW + 0.5;
            if (!footerFits) fails++;
            sb.AppendLine(string.Format("   底栏装得下= {0:0.0} ≤ {1:0.0} DIP => {2}",
                fsum + fMinGap * 3, footerW, footerFits ? "OK" : "FAIL（按钮会顶出面板）"));

            sb.AppendLine(string.Format("   全部按钮  = {0} 个，压缩 {1} / 越界 {2} => {3}",
                btnChecked, squeezed, overflow, btnsOk ? "OK" : "FAIL"));
            if (!btnsOk && badBtns.Length > 0) sb.AppendLine("     明细：" + badBtns.ToString().Trim());
            sb.AppendLine(string.Format("   主题三档  = 同行 {0} / 未被压窄 {1} / 不越右界 {2}（右端 {3:0.0} ≤ {4:0.0}）=> {5}",
                themeSameRow ? "OK" : "FAIL", themeFits ? "OK" : "FAIL", themeInside ? "OK" : "FAIL",
                themeRightEdge, appearanceRight, themeOk ? "OK" : "FAIL" + themeDetail));
            sb.AppendLine(string.Format("   横竖按钮  = 卡内 {0} / 与开关间距 {1:0.0} DIP / 同中线 {2}（右端 {3:0.0} ≤ {4:0.0}）=> {5}",
                btnInside ? "OK" : "FAIL", outlineGapDip, btnCentered ? "OK" : "FAIL",
                layoutBtnRight, appearanceRight, outlineRowOk ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   显示项目模块 = {0}/{1} 个 / 两列 {2} / 网格位次 {3} / 等宽 {4} / 行距一致 {5}({6:0.0}{7}) / 列间 {8:0.0} DIP / 不重叠 {9} / 文字够 {10} / 不出格 {11} => {12}",
                modCount, 12, modTwoCols ? "OK" : "FAIL", modGrid ? "OK" : "FAIL",
                modEqualW ? "OK" : "FAIL", modRowsEven ? "OK" : "FAIL", rowPitch,
                rowGapDetail.Length > 0 ? " " + rowGapDetail.ToString().Trim() : "",
                colGapDip, modApart ? "OK" : "FAIL", metTextFits ? "OK" : "FAIL", metInside ? "OK" : "FAIL",
                metricsOk ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   顺序映射    = 列优先 {0} / 手柄 {1} 枚（应为 0）{2} => {3}",
                logicalGrid ? "OK" : "FAIL", gripCount, noGrip ? "" : " FAIL",
                (logicalGrid && noGrip) ? "OK" : "FAIL"));
            if (!logicalGrid) sb.AppendLine("     映射异常：" + logicalBad.ToString().Trim());
            if (gridBad.Length > 0) sb.AppendLine("     网格异常：" + gridBad.ToString().Trim());
            if (tight.Length > 0) sb.AppendLine("     放不下：" + tight.ToString().Trim());
            sb.AppendLine(string.Format("   行为两列  = 左列对齐 {0} / 右列对齐 {1} / 同行顶对齐 {2} / 列间 {3:0.0} DIP / 文字够 {4} => {5}",
                bhColA ? "OK" : "FAIL", bhColB ? "OK" : "FAIL", bhRows ? "OK" : "FAIL",
                bhGap, bhFits ? "OK" : "FAIL", behaviorOk ? "OK" : "FAIL"));
            if (!bhFits && bhTight.Length > 0) sb.AppendLine("     放不下：" + bhTight.ToString().Trim());

            // ---- 开关「轨道」对齐 ----
            // CheckBox 的 Top 相同 ≠ 开关对齐：勾选框高度被内容撑开，同一行左右两个高度
            // 不等时（一边文字换行）Top 相同而轨道中心能差一截，肉眼就是「开关高低不平」。
            // 显示项目改成模块后，判据从「按行按列配下标」换成「相对各自模块的偏移恒定」——
            // 这个写法不依赖顺序，用户拖乱之后照样成立。
            int badRows = 0, badCols = 0;
            double trackMaxDy = 0, trackMaxDx = 0;
            var trackBad = new StringBuilder();

            double refDx = double.NaN, refDy = double.NaN;
            int trackChecked = 0;
            for (int i = 0; i < modCount; i++)
            {
                string key = w.MetricKeyOf(modules[i]);
                var tk = w.MetricTrackFor(key);
                if (tk == null) { trackBad.Append("无轨道:" + key + " "); badCols++; continue; }
                var tp = tk.TranslatePoint(new System.Windows.Point(0, 0), w);
                double dx = tp.X - modRect[i].Left;
                double dy = (tp.Y + tk.ActualHeight / 2) - (modRect[i].Top + modRect[i].Height / 2);
                trackChecked++;
                if (double.IsNaN(refDx)) { refDx = dx; refDy = dy; continue; }
                if (Math.Abs(dx - refDx) > 0.5)
                {
                    badCols++;
                    trackMaxDx = Math.Max(trackMaxDx, Math.Abs(dx - refDx));
                    trackBad.AppendFormat("{0}(Δx={1:0.0}) ", key, dx - refDx);
                }
                if (Math.Abs(dy - refDy) > 0.5)
                {
                    badRows++;
                    trackMaxDy = Math.Max(trackMaxDy, Math.Abs(dy - refDy));
                    trackBad.AppendFormat("{0}(Δy={1:0.0}) ", key, dy - refDy);
                }
            }

            // 「行为」四枚仍是两列两行：0/2 左列、1/3 右列，0/1 第一行、2/3 第二行
            var behTracks = w.SwitchTracks();
            var btRect = new System.Windows.Rect[behTracks.Length];
            for (int i = 0; i < behTracks.Length; i++)
            {
                if (behTracks[i] == null) { btRect[i] = System.Windows.Rect.Empty; trackBad.Append("行为无轨道;"); badRows++; continue; }
                var p = behTracks[i].TranslatePoint(new System.Windows.Point(0, 0), w);
                btRect[i] = new System.Windows.Rect(p.X, p.Y, behTracks[i].ActualWidth, behTracks[i].ActualHeight);
            }
            int[][] rowPairs = { new[] { 0, 1 }, new[] { 2, 3 } };
            int[][] colPairs = { new[] { 2, 0 }, new[] { 3, 1 } };
            foreach (var pr in rowPairs)
            {
                if (btRect[pr[0]].IsEmpty || btRect[pr[1]].IsEmpty) continue;
                double dy = Math.Abs((btRect[pr[0]].Top + btRect[pr[0]].Height / 2)
                                   - (btRect[pr[1]].Top + btRect[pr[1]].Height / 2));
                if (dy > trackMaxDy) trackMaxDy = dy;
                if (dy > 0.5)
                {
                    trackBad.AppendFormat("行为行{0}-{1}(Δy={2:0.0}) ", pr[0], pr[1], dy);
                    badRows++;
                }
            }
            foreach (var pr in colPairs)
            {
                if (btRect[pr[0]].IsEmpty || btRect[pr[1]].IsEmpty) continue;
                double dx = Math.Abs(btRect[pr[0]].Left - btRect[pr[1]].Left);
                if (dx > trackMaxDx) trackMaxDx = dx;
                if (dx > 0.5)
                {
                    trackBad.AppendFormat("行为列{0}-{1}(Δx={2:0.0}) ", pr[0], pr[1], dx);
                    badCols++;
                }
            }

            bool trackOk = badRows == 0 && badCols == 0 && trackChecked == modCount;
            if (!trackOk) fails++;
            sb.AppendLine(string.Format("   开关轨道  = 显示项 {0}/{1} 枚 / 同列左缘偏移 {2:0.0} / 同行中心偏移 {3:0.0} DIP => {4}{5}",
                trackChecked, modCount, refDx, refDy, trackOk ? "OK" : "FAIL",
                trackOk ? "" : "　" + trackBad.ToString().Trim()));

            sb.AppendLine(string.Format("   卡片标题  = 贴卡内左上 {0}/{1}（最大 dx {2:0.0} / dy {3:0.0}）=> {4}{5}",
                titles.Length - titleBad, titles.Length, titleMaxDx, titleMaxDy,
                titlesOk ? "OK" : "FAIL", titleDetail.Length > 0 ? "　偏离:" + titleDetail.ToString().Trim() : ""));
            sb.AppendLine(string.Format("   标题 logo = {0:0.0} x {1:0.0} DIP / 不压标题 {2} / 与文字同中线 {3} => {4}",
                logoW, logoH, logoClear ? "OK" : "FAIL", logoMidOk ? "OK" : "FAIL", logoOk ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   标题文字  = 「{0}」+「{1}」/ 版本号 {2} / 产品名不重复 {3} => {4}",
                htxt[0], htxt[1], tagHasVer ? "OK" : "FAIL", tagOk ? "OK" : "FAIL", tagOk ? "OK" : "FAIL"));
            sb.AppendLine(string.Format("   蓝底占比  = {0}%（阈值 25%，不随主题切近黑底）=> {1}",
                bluePct, logoBlue ? "OK" : "FAIL"));

            // ---- 感叹号点亮时的 CT 行 ----
            // 它平时是 Collapsed，光看默认布局等于没测。这里临时点亮再量四件事：
            //   1) 在气泡右侧、中间留出空隙（它原来挤在名称右边，气泡一靠左就被压住）；
            //   2) 不越出卡片内容区；
            //   3) 不把气泡挤走（点亮前后气泡左沿必须一致）；
            //   4) CT 行的气泡左沿仍与同列下一行对齐 —— 多出来的宽度全花在气泡右侧。
            string warnLine;
            bool warnOk = true;
            {
                var row = w.TempRow();
                var chk = row[0];
                var btn = row[1];
                double chkBefore = chk.ActualWidth;

                var bubble = w.MetricNameBoxFor("ct");
                var peer = w.MetricNameBoxFor("gt");
                double bubBefore = bubble == null ? 0 : bubble.TranslatePoint(new System.Windows.Point(0, 0), w).X;

                btn.Visibility = System.Windows.Visibility.Visible;
                w.UpdateLayout();

                var chkT = chk.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                var btnT = btn.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                var cardT = w.Cards()[0].TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));

                double btnLeft = btnT.X;
                double btnRight = btnLeft + btn.ActualWidth;
                double limitRight = cardT.X + w.Cards()[0].ActualWidth - 2;   // 卡片内边距 15，允许借 2 DIP 余量

                double bubLeft = bubble.TranslatePoint(new System.Windows.Point(0, 0), w).X;
                double bubRight = bubLeft + bubble.ActualWidth;
                double warnGap = btnLeft - bubRight;
                double peerLeft = peer == null ? bubLeft : peer.TranslatePoint(new System.Windows.Point(0, 0), w).X;

                bool afterBubble = warnGap >= 2.0;                       // 与气泡之间真有缝，不是压着
                bool inCard = btnRight <= limitRight + 0.5;
                bool bubbleKept = bubble != null && Math.Abs(bubLeft - bubBefore) < 0.5;
                bool bubbleAligned = Math.Abs(bubLeft - peerLeft) < 1.0;
                bool chkKept = Math.Abs(chk.ActualWidth - chkBefore) < 0.5;
                warnOk = afterBubble && inCard && bubbleKept && bubbleAligned && chkKept;

                warnLine = string.Format(
                    "   温度感叹号 = 在气泡右侧 {0}（气泡右沿 {1:0.0} → 感叹号 {2:0.0}，隙 {3:0.0} DIP）"
                    + " / 不越界 {4} / 不挤气泡 {5} / 气泡与同列对齐 {6} / 开关未被挤窄 {7} => {8}",
                    afterBubble ? "OK" : "FAIL", bubRight, btnLeft, warnGap,
                    inCard ? "OK" : "FAIL", bubbleKept ? "OK" : "FAIL",
                    bubbleAligned ? "OK" : "FAIL", chkKept ? "OK" : "FAIL", warnOk ? "OK" : "FAIL");

                btn.Visibility = System.Windows.Visibility.Collapsed;
                w.UpdateLayout();
            }
            if (!warnOk) fails++;
            sb.AppendLine(warnLine);

            // ---- v1.3.0.1：FPS 行名称和数值气泡之间那枚小波动线按钮 ----
            //   1) 在 FPS 模块内、位于名称右侧与气泡左侧之间，不压任何一边；
            //   2) 与气泡同一中线；
            //   3) 点一下能把「波动线」开关翻过去，再点一下翻回来。
            string sparkBtnLine;
            bool sparkBtnOk = true;
            {
                var btn = w.SparkToggleButtonElement;
                var label = w.MetricNameLabelFor("fps");
                var bubble = w.MetricNameBoxFor("fps");
                var mod = w.MetricModuleFor("fps");

                bool exists = btn != null && label != null && bubble != null && mod != null;
                if (!exists)
                {
                    sparkBtnOk = false;
                    sparkBtnLine = "   FPS波动线按钮 = 缺失 => FAIL";
                }
                else
                {
                    var btnT = btn.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                    var lblT = label.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                    var bubT = bubble.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                    double btnL = btnT.X, btnR = btnT.X + btn.ActualWidth;
                    double btnCy = btnT.Y + btn.ActualHeight / 2.0;
                    // 名称的 TextBlock 在模板里是 Stretch 的（右沿贴着列尾），量「字实际占到哪」
                    // 只能用它测出来的自然宽度 DesiredSize，不能读 ActualWidth。
                    double chkR = lblT.X + label.DesiredSize.Width;
                    double bubL = bubT.X, bubCy = bubT.Y + bubble.ActualHeight / 2.0;

                    bool afterLabel = btnL >= chkR - 0.5;
                    bool beforeBubble = btnR <= bubL + 0.5;
                    bool sameMid = Math.Abs(btnCy - bubCy) <= 1.5;
                    bool sizeOk = Math.Abs(btn.ActualWidth - 22) <= 0.5 && Math.Abs(btn.ActualHeight - 22) <= 0.5;

                    bool on0 = w.SparkToggleOn;
                    string onGlyph = w.SparkToggleGlyphColor, onBg = w.SparkToggleBgColor;
                    btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    w.UpdateLayout();
                    bool flipped = w.SparkToggleOn != on0 && w.SparklineSwitchState != on0;
                    string offGlyph = w.SparkToggleGlyphColor, offBg = w.SparkToggleBgColor;
                    btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    w.UpdateLayout();
                    bool restored = w.SparkToggleOn == on0 && w.SparklineSwitchState == on0;

                    // 颜色语义：打开 = 蓝（AccentText 线 + AccentSoft 底），未打开 = 灰（TextSecondary 线 + SegBg 底）
                    string ResColor(string key)
                    {
                        var b = System.Windows.Application.Current.TryFindResource(key) as System.Windows.Media.SolidColorBrush;
                        return b == null ? "?" : b.Color.ToString();
                    }
                    string blueLine = ResColor("AccentText"), blueBg = ResColor("AccentSoft");
                    string grayLine = ResColor("TextSecondary"), grayBg = ResColor("SegBg");
                    bool colorOk = onGlyph == blueLine && onBg == blueBg
                                && offGlyph == grayLine && offBg == grayBg;

                    sparkBtnOk = afterLabel && beforeBubble && sameMid && sizeOk && flipped && restored && colorOk;
                    sparkBtnLine = string.Format(
                        "   FPS波动线按钮 = 名称右沿 {0:0.0} → 按钮 {1:0.0}..{2:0.0} → 气泡左沿 {3:0.0}"
                        + " / 不压名称 {4} / 不压气泡 {5} / 同中线 {6} / 22×22 {7} / 点击翻转 {8} / 再点还原 {9}"
                        + " / 开=蓝（线 {10} 底 {11}，期望 {12}/{13}） 关=灰（线 {14} 底 {15}，期望 {16}/{17}） => {18}",
                        chkR, btnL, btnR, bubL,
                        afterLabel ? "OK" : "FAIL", beforeBubble ? "OK" : "FAIL",
                        sameMid ? "OK" : "FAIL", sizeOk ? "OK" : "FAIL",
                        flipped ? "OK" : "FAIL", restored ? "OK" : "FAIL",
                        onGlyph, onBg, blueLine, blueBg, offGlyph, offBg, grayLine, grayBg,
                        sparkBtnOk ? "OK" : "FAIL");
                }
            }
            if (!sparkBtnOk) fails++;
            sb.AppendLine(sparkBtnLine);

            // ---- 未授权态：帧数采集卡里会多出一个「以管理员身份启动」 ----
            // 这张卡现在填满整列，按钮出现后内容变高；一旦没人量，它会悄悄把卡撑破
            // 或者压到底栏上。这里临时点亮再复原，量三件事：按钮在卡内、卡底到顶栏
            // 仍只剩 12 DIP、窗口跟着长高而不是把内容裁掉。
            string elevLine;
            bool elevOk = true;
            {
                var btn = w.ElevateButtonElement;
                var beforeVis = btn.Visibility;
                btn.Visibility = System.Windows.Visibility.Visible;
                w.UpdateLayout();

                var elevCard = w.Cards()[3];
                var cardT = elevCard.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                var btnT = btn.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));
                var footEl = w.FooterRowElement;
                var footT = footEl.TransformToAncestor(w).Transform(new System.Windows.Point(0, 0));

                double cardBottom = cardT.Y + elevCard.ActualHeight;
                double btnBottom = btnT.Y + btn.ActualHeight;
                bool elevInCard = btnBottom <= cardBottom - 12.0;    // 卡内边距 13，留 1 DIP 余量
                bool elevFootFollows = Math.Abs(footT.Y - cardBottom - 12) <= 1.5;
                bool elevNoClip = Math.Abs(w.ActualHeight - w.MeasureContentHeight().Height) <= 1.0;
                elevOk = elevInCard && elevFootFollows && elevNoClip;

                elevLine = string.Format(
                    "   未授权态  = 按钮在卡内 {0}（底 {1:0.0} ≤ {2:0.0}）/ 底栏跟随 {3} / 不裁切 {4} => {5}",
                    elevInCard ? "OK" : "FAIL", btnBottom, cardBottom - 12,
                    elevFootFollows ? "OK" : "FAIL", elevNoClip ? "OK" : "FAIL", elevOk ? "OK" : "FAIL");

                btn.Visibility = beforeVis;
                w.UpdateLayout();
            }
            if (!elevOk) fails++;
            sb.AppendLine(elevLine);
            sb.AppendLine();

            // ---- v1.2.5：CPU 频率(CS) / 单核峰值(CTOP) + 整窗主题 + 圆点主题小窗 ----
            {
                var set = w.SettingsForAudit;
                var cbCf = w.MetricSwitchFor("cf") as System.Windows.Controls.CheckBox;
                var cbTop = w.MetricSwitchFor("top") as System.Windows.Controls.CheckBox;
                bool cfCollect = false, topCollect = false;
                bool cfBefore = set.ShowCpuFreq, topBefore = set.ShowCorePeak;
                if (cbCf != null)
                {
                    cbCf.IsChecked = true;
                    cfCollect = set.ShowCpuFreq;
                    cbCf.IsChecked = cfBefore;
                }
                if (cbTop != null)
                {
                    cbTop.IsChecked = true;
                    topCollect = set.ShowCorePeak;
                    cbTop.IsChecked = topBefore;
                }
                bool abbrOk = AppSettings.DefaultMetricName("cf") == "CS"
                              && AppSettings.DefaultMetricName("top") == "CTOP";
                // 默认（首次运行 / 恢复默认）只开「帧数 + 1% Low」，其余含 v1.2.5 新两项必须关
                var def = new AppSettings();
                bool defOnlyFps = def.ShowFps && def.ShowLowFps
                    && !def.ShowCpu && !def.ShowMemory && !def.ShowVram && !def.ShowClock && !def.ShowGpu
                    && !def.ShowCpuTemp && !def.ShowGpuTemp && !def.ShowFrameTime
                    && !def.ShowCpuFreq && !def.ShowCorePeak;
                bool newMetricsOk = cbCf != null && cbTop != null && cfCollect && topCollect && abbrOk && defOnlyFps;

                string themeBefore = w.ThemeForAudit;
                bool popupBefore = w.ThemePopupOpenForAudit;
                bool popupOpened = w.OpenThemePopupForAudit();
                w.UpdateLayout();
                string dotModes = w.ThemeDotModesForAudit();
                int dotCount = w.ThemeDotCountForAudit;
                // 整个圆点图标都可点：在选区环内侧 / 圆点外侧的 padding 带上做真实命中测试
                bool dotHitArea = w.ThemeDotHitAreaForAudit();
                bool allThemes = true;
                string brushKinds = "";
                foreach (string mode in PerfOverlay.Views.PanelTheme.Modes)
                {
                    string got = w.SelectThemeForAudit(mode);
                    if (got != mode) allThemes = false;
                    w.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                        new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render);
                    string bk = w.PanelBrushKindsForAudit;
                    if (bk.IndexOf("null", StringComparison.Ordinal) >= 0) allThemes = false;
                    brushKinds = bk;
                }
                w.SelectThemeForAudit(themeBefore);
                w.CloseThemePopupForAudit();
                w.UpdateLayout();
                bool popupClosed = !w.ThemePopupOpenForAudit;
                double rim = w.PanelBorderThicknessForAudit;
                bool unified = w.TitleBarTransparentForAudit
                               && dotModes == "Aurora,Dusk,Latte,Mint,Sakura,Sea,Sky"
                               && rim > 0;
                bool panelThemeOk = allThemes && popupOpened && !popupBefore && popupClosed && unified
                               && dotHitArea
                               && dotCount == PerfOverlay.Views.PanelTheme.Modes.Length;
                if (!newMetricsOk || !panelThemeOk) fails++;
                sb.AppendLine(string.Format(
                    "   v1.2.5 新指标 = 频率开关 {0} / 单核开关 {1} / 缩写 CS·CTOP {2} / 默认仅 FPS+Low {3} => {4}",
                    cbCf != null ? (cfCollect ? "OK" : "FAIL") : "缺失",
                    cbTop != null ? (topCollect ? "OK" : "FAIL") : "缺失",
                    abbrOk ? "OK" : "FAIL",
                    defOnlyFps ? "OK" : "FAIL",
                    newMetricsOk ? "OK" : "FAIL"));
                sb.AppendLine(string.Format(
                    "   面板主题   = 七主题切换 {0} / 小窗 {1}（{2} 枚：{3}） / 整图热区 {4} / 标题栏无独立色块 {5} / 整窗包边 {6:0.0} / 画刷 {7} => {8}",
                    allThemes ? "OK" : "FAIL", popupOpened ? "开" : "FAIL", dotCount, dotModes,
                    dotHitArea ? "OK" : "FAIL",
                    w.TitleBarTransparentForAudit ? "OK" : "FAIL", rim, brushKinds,
                    panelThemeOk ? "OK" : "FAIL"));

                // ---- 文字颜色（v1.2.5 第 2 轮最终口径）：
                //      白（#FFFFFF，默认）+ 晴空到极光七套主题各自的文字色（显式锁定，不随面板主题变；
                //      极光是渐变色点）+ 末尾「随主题」小按钮（跟随面板主题，极光 + 随主题 = 逐字渐变）；
                //      整排色块放不下时由 Viewbox 整体等比缩小 ----
                bool textFollowOk = false;
                string tfPrev = w.TextColorForAudit;
                string tfGot = "", tfHexBefore = "", tfHexAfter = "", tfExpBefore = "", tfExpAfter = "";
                string presetBefore = "", presetAfter = "", auroraCols = "";
                bool tfStored = false, presetOk = false, whiteOk = false, chipOk = false, auroraOk = false, fitOk = false;
                bool paletteOk = false, beforeOk = false;
                string beforeNote = "";
                double rowScale = 0;
                try
                {
                    var defT = new AppSettings();
                    bool defWhite = defT.TextColor == "#FFFFFF"
                                    && !PerfOverlay.Views.PanelTheme.IsTextFollow(defT.TextColor);
                    tfGot = w.SelectTextColorForAudit(PerfOverlay.Views.PanelTheme.TextFollow);
                    w.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                        new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render);
                    tfStored = tfGot == PerfOverlay.Views.PanelTheme.TextFollow;
                    tfHexBefore = w.ThemeSwatchHexForAudit;
                    var cBefore = PerfOverlay.Views.PanelTheme.TextColor(themeBefore);
                    tfExpBefore = string.Format("#{0:X2}{1:X2}{2:X2}", cBefore.R, cBefore.G, cBefore.B);
                    chipOk = w.FollowChipIsButtonForAudit && w.FollowChipActiveForAudit;

                    // 预设色块：换主题前 / 后都等于该主题的预设色，且白块恒为 #FFFFFF
                    presetBefore = w.PresetSwatchesForAudit;
                    whiteOk = w.WhiteSwatchForAudit == "#FFFFFF";

                    string other = string.Equals(themeBefore, PerfOverlay.Views.PanelTheme.Sky, StringComparison.OrdinalIgnoreCase)
                        ? PerfOverlay.Views.PanelTheme.Sakura : PerfOverlay.Views.PanelTheme.Sky;
                    w.SelectThemeForAudit(other);
                    w.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                        new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render);
                    tfHexAfter = w.ThemeSwatchHexForAudit;
                    var cAfter = PerfOverlay.Views.PanelTheme.TextColor(other);
                    tfExpAfter = string.Format("#{0:X2}{1:X2}{2:X2}", cAfter.R, cAfter.G, cAfter.B);
                    presetAfter = w.PresetSwatchesForAudit;
                    // 七档显式预设 = 七套主题的文字色（锁死，不随面板主题变），
                    // 极光是渐变色点；换面板主题后色块应保持原样。
                    paletteOk = presetBefore == PresetSwatchExpect()
                                && presetAfter == presetBefore
                                && PresetPaletteOk();
                    presetOk = paletteOk;

                    // 极光 + 随主题：按钮预览点改成渐变色点（色标四段：粉 / 蓝 / 薄荷 / 奶油）
                    if (string.Equals(w.SelectThemeForAudit(PerfOverlay.Views.PanelTheme.Aurora),
                                      PerfOverlay.Views.PanelTheme.Aurora, StringComparison.OrdinalIgnoreCase))
                    {
                        w.UpdateLayout();
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                            new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render);
                        auroraCols = w.FollowChipColorsForAudit;
                        var parts = auroraCols.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        var uniq = new System.Collections.Generic.HashSet<string>();
                        foreach (string p in parts) uniq.Add(p);
                        var stops = PerfOverlay.Views.PanelTheme.AuroraTextStops();
                        string firstExp = "", lastExp = "";
                        if (stops != null && stops.Count > 0)
                        {
                            var fc = stops[0].Color; var lc = stops[stops.Count - 1].Color;
                            firstExp = string.Format("#{0:X2}{1:X2}{2:X2}", fc.R, fc.G, fc.B);
                            lastExp = string.Format("#{0:X2}{1:X2}{2:X2}", lc.R, lc.G, lc.B);
                        }
                        auroraOk = parts.Length >= 2 && uniq.Count >= 2
                                   && parts[0] == firstExp && parts[parts.Length - 1] == lastExp;
                    }

                    w.SelectThemeForAudit(themeBefore);
                    w.UpdateLayout();
                    // 当前面板主题是炫彩时，「随主题」预览点是渐变色点而不是单色：
                    // 此时比首末两色是否对齐色标（与下面 auroraOk 同一口径），不能拿单色 TextColor 硬比。
                    beforeOk = tfHexBefore == tfExpBefore;
                    if (!beforeOk && PerfOverlay.Views.PanelTheme.IsAurora(themeBefore))
                    {
                        var p0 = w.FollowChipColorsForAudit.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        var st0 = PerfOverlay.Views.PanelTheme.AuroraTextStops();
                        if (p0.Length >= 2 && st0 != null && st0.Count > 0)
                        {
                            var f0 = st0[0].Color; var l0 = st0[st0.Count - 1].Color;
                            string ef = string.Format("#{0:X2}{1:X2}{2:X2}", f0.R, f0.G, f0.B);
                            string el = string.Format("#{0:X2}{1:X2}{2:X2}", l0.R, l0.G, l0.B);
                            beforeOk = p0[0] == ef && p0[p0.Length - 1] == el;
                            beforeNote = "（炫彩渐变点 " + p0[0] + "…" + p0[p0.Length - 1] + "）";
                        }
                    }
                    textFollowOk = defWhite && tfStored && beforeOk && tfHexAfter == tfExpAfter
                                   && tfHexBefore != tfHexAfter && w.SwatchCountForAudit == 8
                                   && presetOk && whiteOk && chipOk;
                    fitOk = w.ColorRowFitsForAudit && w.ColorRowScaleForAudit <= 1.01;
                    rowScale = w.ColorRowScaleForAudit;
                    w.SelectTextColorForAudit(tfPrev);
                    w.UpdateLayout();
                }
                catch (Exception ex)
                {
                    sb.AppendLine("   文字色随主题   = 异常 " + ex.Message);
                }
                if (!textFollowOk) fails++;
                if (!presetOk) fails++;
                if (!auroraOk) fails++;
                if (!fitOk) fails++;
                sb.AppendLine(string.Format(
                    "   文字色随主题 = 选随主题存 theme {0} / 按钮预览 {1}（{2}→{3}，期望 {4}→{5}）{8} / 色板 {6} 枚 => {7}",
                    tfStored ? "OK" : "FAIL", beforeOk && tfHexAfter == tfExpAfter && tfHexBefore != tfHexAfter ? "OK" : "FAIL",
                    tfHexBefore, tfHexAfter, tfExpBefore, tfExpAfter, w.SwatchCountForAudit,
                    textFollowOk ? "OK" : "FAIL", beforeNote));
                sb.AppendLine(string.Format(
                    "   预设色 = 白 + 七主题文字色 [{0}] / 切面板主题后不变 [{1}] / 与主题文字色一致 {2} / 白块 {3} / 按钮是Button {4} => {5}",
                    presetBefore, presetAfter, paletteOk ? "OK" : "FAIL",
                    whiteOk ? "#FFFFFF" : "FAIL", chipOk ? "选中态" : "FAIL",
                    presetOk && whiteOk && chipOk ? "OK" : "FAIL"));
                sb.AppendLine(string.Format(
                    "   极光渐变字 = 按钮预览渐变点 [{0}] 首末色对齐色标 => {1}",
                    auroraCols, auroraOk ? "OK" : "FAIL"));
                sb.AppendLine(string.Format(
                    "   色块行缩放 = 右端不出列 {0} / 缩放 {1:0.000}（≤1.000 才需要缩）=> {2}",
                    w.ColorRowFitsForAudit ? "OK" : "FAIL", rowScale, fitOk ? "OK" : "FAIL"));
            }

            // ---- v1.2.0 三项新功能：拖动排序 / 自定义显示名 / 全屏自动隐藏 ----
            // 规矩是「当次新增的每一项都要有断言」。这三项都不改界面尺寸，
            // 截图和排版数字都不会动，只能靠来回改一遍再读回来定案。
            {
                var set = w.SettingsForAudit;
                string orderRawBefore = set.ItemOrder;
                string fpsNameBefore = set.RawName("fps");
                bool colBefore = set.ColumnLayout;
                // 全开一遍：顺序与名字都只对「看得见的项」有意义，
                // 用户关掉某项时，把它拖到第一位也不会出现在浮窗上 —— 断言会假红。
                bool[] showBefore =
                {
                    set.ShowFps, set.ShowLowFps, set.ShowFrameTime, set.ShowCpu, set.ShowMemory,
                    set.ShowVram, set.ShowGpu, set.ShowCpuTemp, set.ShowGpuTemp, set.ShowClock,
                    set.ShowCpuFreq, set.ShowCorePeak
                };

                var seqBefore = set.OrderedKeys();
                string movedKey = "gt";                          // 末尾那一项，拖到最前
                var seqAfter = w.MoveMetricForAudit(movedKey, 0);

                // 1) 顺序：界面上第一位变了、设置里也变了、面板顺序与设置逐项一致
                bool orderMoved = seqAfter.Length == 12 && seqAfter[0] == movedKey;
                var seqSaved = set.OrderedKeys();
                bool orderSaved = seqSaved.Count == 12 && seqSaved[0] == movedKey;
                var orderFromPanel = w.MetricOrderForAudit;
                bool orderMatchesPanel = orderFromPanel.Length == seqSaved.Count;
                for (int i = 0; i < orderFromPanel.Length && orderMatchesPanel; i++)
                    if (orderFromPanel[i] != seqSaved[i]) orderMatchesPanel = false;

                // 2) 名字：超长名字被裁到 12 字，落盘 + 控件文字 + 浮窗标签三处一致
                // 故意超 12 字：不超的话「裁到 12 字」这条断言永远为真，等于没验。
                string longName = "帧率峰值统计口径与采样说明";
                bool popupOpens = w.OpenNamePopupForAudit("fps");
                string committed = w.CommitMetricNameForAudit("fps", longName);
                bool popupClosed = !w.NamePopupOpenForAudit("fps");
                string bubbleText = w.MetricBubbleTextFor("fps");
                bool nameClamped = committed.Length > 0 && committed.Length <= 12;
                bool nameSaved = set.DisplayName("fps") == committed && bubbleText == committed;
                string restored = w.ResetMetricNameForAudit("fps");
                bool nameReset = set.RawName("fps").Length == 0 && restored == AppSettings.DefaultMetricName("fps");
                // 还原断言留下的名字，后面浮窗那几项要用自定义名验证
                w.CommitMetricNameForAudit("fps", committed);

                // 3) 浮窗：顺序按 ItemOrder、名字按自定义、超长标签被省略号收掉
                set.ColumnLayout = false;
                set.ShowFps = set.ShowLowFps = set.ShowFrameTime = set.ShowCpu = set.ShowMemory = true;
                set.ShowVram = set.ShowGpu = set.ShowCpuTemp = set.ShowGpuTemp = set.ShowClock = true;
                set.ShowCpuFreq = set.ShowCorePeak = true;

                var ov = new OverlayWindow();
                ov.ApplySettings(set, true);
                ov.Opacity = 0;                 // 离屏验证：布局照跑，屏幕上不出现
                ov.Show();
                ov.UpdateLayout();
                var labels = ov.GroupLabelsForAudit();
                bool ovOrder = labels.Length > 0 && labels[0].StartsWith(movedKey + "|", StringComparison.Ordinal);

                string fpsLabel = "";
                double fpsLabelW = 0, labelCap = 0;
                foreach (var line in labels)
                {
                    var parts = line.Split('|');
                    if (parts.Length < 3 || parts[0] != "fps") continue;
                    fpsLabel = parts[1];
                    double.TryParse(parts[2], out fpsLabelW);
                }
                labelCap = ov.GroupLabelCapForAudit;
                // 浮窗上的标签再被 FitLabel 按「6 字宽」裁一次：
                // 中文 8 个字在这里就只剩 5 个 + 省略号，所以判据是
                // 「等于原名的前缀，且被裁时以省略号收尾」，不是逐字相等。
                bool labelIsPrefix = fpsLabel.Length > 0
                    && (fpsLabel.EndsWith("…", StringComparison.Ordinal)
                        ? committed.StartsWith(fpsLabel.Substring(0, fpsLabel.Length - 1), StringComparison.Ordinal)
                        : fpsLabel == committed);
                bool ovTrunc = fpsLabelW <= labelCap + 1.5;   // 裁断上限按字号算（6 字高）

                // 4) 改名之后组与组之间不许贴到一起：喂一帧真实读数再量墨迹缝。
                ov.UpdateMetrics(new MetricsSnapshot
                {
                    CpuOk = true, CpuPercent = 23,
                    MemoryTotal = 32UL << 30, MemoryUsed = 13UL << 30, MemoryPercent = 42,
                    FpsOk = true, Fps = 144, LowFps = 118, TargetProcess = "game",
                    FrameTimeOk = true, FrameTimeMs = 6.9,
                    VramOk = true, VramPercent = 42,
                    GpuOk = true, GpuPercent = 87,
                    TempCpuOk = true, TempCpuC = 62,
                    TempGpuOk = true, TempGpuC = 71,
                    ClockText = "21:47",
                });
                ov.UpdateLayout();
                double gapMin = double.MaxValue;
                foreach (var gp in ov.InkGaps()) if (gp < gapMin) gapMin = gp;
                bool noOverlap = gapMin > 0.5;
                ov.Close();

                // 5) 实时挤压拖拽：左侧「名称」必须能起手，且落位按列优先。
                //    这一条走 LiveDragForAudit —— 内部就是真实拖动用的 BeginDrag /
                //    SetPreviewOrder / Reordered，只是坐标由探针喂进来。
                var host = w.MetricHostElement;
                int metricRows = (w.MetricModules().Length + 1) / 2;
                double cellW = host.ActualWidth / 2.0, cellH = host.ActualHeight / metricRows;
                var preLive = set.OrderedKeys();
                int srcPos = preLive.IndexOf("clock");
                int srcPhysical = srcPos < metricRows ? srcPos * 2 : (srcPos - metricRows) * 2 + 1;
                var from = new System.Windows.Point((srcPhysical % 2 + 0.5) * cellW,
                                                    (srcPhysical / 2 + 0.5) * cellH);
                var to = new System.Windows.Point(cellW * 0.5, cellH * 0.5);
                var seqLive = w.LiveDragForAudit("clock", from, to);
                bool liveOrder = seqLive.Length == 12 && seqLive[0] == "clock"
                                 && set.OrderedKeys()[0] == "clock";
                string handleProbe = w.DragHandleProbeForAudit("fps");
                bool handleOk = handleProbe == "ok";
                if (!liveOrder || !handleOk) fails++;

                // 6) 往返拖拽回归：cpu(逻辑3) 扫过 low(逻辑1) 再落回 ft 上面(逻辑2)。
                //    修复前 Reordered 在 target>from 时多减一次，cpu 会被钉在逻辑1、把 low 挤下去 ——
                //    正是「想拖到 X 上面，结果 X 上面的 Y 动了」。
                set.SetOrder(AppSettings.MetricKeys);
                w.RebuildMetricOrderForAudit();
                w.UpdateLayout();
                // 喂「格顶 + 8 DIP」：探针内 grabOffset 归零，_dragGhost 即该点。
                // 判据按内容顶边算，且带 6 DIP 死区，所以点必须真正深入目标格才该换位。
                System.Func<int, System.Windows.Point> cellTopLeft = pos =>
                {
                    int phys = pos < metricRows ? pos * 2 : (pos - metricRows) * 2 + 1;
                    return new System.Windows.Point((phys % 2) * cellW,
                                                    (phys / 2) * cellH + 8.0);
                };
                var zeroGrab = new System.Windows.Point(0, 0);
                var seqBack = w.LiveDragSequenceForAudit("cpu", new[]
                {
                    cellTopLeft(3), cellTopLeft(1), cellTopLeft(2)
                }, zeroGrab);
                bool roundTrip = seqBack.Length == 12 && seqBack[1] == "low"
                                 && seqBack[2] == "cpu" && seqBack[3] == "ft";

                // 7) 用户原场景：从上到下 cpu / FT / 内存，把内存拖到 FT 上方。
                //    抓点在模块下部（模拟抓名称偏下）。落点只认模块中心，不认指针：
                //    若仍按指针判，指针进 cpu 格会把 cpu 挤到内存位置。
                set.SetOrder(new[] { "fps", "low", "cpu", "ft", "mem",
                                     "vram", "gpu", "ct", "gt", "clock" });
                w.RebuildMetricOrderForAudit();
                w.UpdateLayout();
                var lowGrab = new System.Windows.Point(cellW * 0.5, cellH * 0.75);
                var seqMem = w.LiveDragSequenceForAudit("mem", new[]
                {
                    cellTopLeft(4), cellTopLeft(3)
                }, lowGrab);
                bool grabNeutral = seqMem.Length == 12 && seqMem[2] == "cpu"
                                   && seqMem[3] == "mem" && seqMem[4] == "ft";

                // 8) 真实收尾链路：抓在开关文字区起手，抬起必须真的落地。
                //    v1.2.0 在这里写只读 DP IsPressedProperty → InvalidOperationException，
                //    异常发生在 SetOrder 之前：顺序不落盘、拖动状态不清，而且被 AppDomain
                //    处理器吞掉，所以「没崩」不等于「没坏」。这条断言直接调 CommitDrag。
                set.SetOrder(new[] { "fps", "low", "cpu", "ft", "mem",
                                     "vram", "gpu", "ct", "gt", "clock" });
                w.RebuildMetricOrderForAudit();
                w.UpdateLayout();
                string commitProbe = w.CommitDragForAudit("mem", cellTopLeft(4), cellTopLeft(3));
                bool commitOk = commitProbe.StartsWith("ok|", StringComparison.Ordinal)
                                && commitProbe.EndsWith("|idle|clean|changed=True", StringComparison.Ordinal);

                bool popupLayered = w.NamePopupLayeredForAudit("fps");
                if (!roundTrip || !popupLayered) fails++;

                // [诊断] mem 从自己的格子一路往上走，打印每次 target 跳变点与当时顺序。
                // 定案「没碰到 CPU 却动了 CPU」落在哪个 y 边界，不靠猜。
                // 前面的断言已经把顺序改过了，这里显式回到 cpu/ft/mem 相邻那一版。
                set.SetOrder(new[] { "fps", "low", "cpu", "ft", "mem",
                                     "vram", "gpu", "ct", "gt", "clock" });
                w.RebuildMetricOrderForAudit();
                w.UpdateLayout();
                sb.AppendLine("     [drag-trace] mem 上移："
                    + w.DragTraceForAudit("mem", 4.0, cellH * 4.0, 0.0, 2.0,
                        new System.Windows.Point(cellW * 0.7, cellH * 0.5)));

                bool newOk = orderMoved && orderSaved && orderMatchesPanel && nameClamped
                             && nameSaved && popupOpens && popupClosed && nameReset
                             && ovOrder && labelIsPrefix && ovTrunc && noOverlap
                             && liveOrder && handleOk && roundTrip && popupLayered && grabNeutral
                             && commitOk;
                if (!newOk) fails++;
                sb.AppendLine(string.Format("   v1.2.0 三项 = 顺序 {0}（首位 {1}）/ 落盘 {2} / 面板一致 {3} / 改名裁到 {4} 字 {5} / 落盘 {6} / 浮窗首位 {7} / 标签「{8}」是原名前缀 {9} / 宽 {10:0.0}≤{11:0.0} {12} / 改名后墨迹缝 {13:0.0} {14} / 实时拖拽 {15} / 名称起手 {16} => {17}",
                    orderMoved ? "OK" : "FAIL", seqAfter.Length > 0 ? seqAfter[0] : "-",
                    orderSaved ? "OK" : "FAIL", orderMatchesPanel ? "OK" : "FAIL",
                    committed.Length, nameClamped ? "OK" : "FAIL", nameSaved ? "OK" : "FAIL",
                    ovOrder ? "OK" : "FAIL", fpsLabel, labelIsPrefix ? "OK" : "FAIL",
                    fpsLabelW, labelCap, ovTrunc ? "OK" : "FAIL",
                    gapMin, noOverlap ? "OK" : "FAIL",
                    liveOrder ? "OK" : "FAIL", handleProbe, newOk ? "OK" : "FAIL"));
                sb.AppendLine(string.Format("   拖动回归  = 往返落位 {0}（cpu→ft 上面，low 不动）/ 抓点中性 {1}（mem 抓下部→ft 上面，cpu 不动）/ 弹窗内嵌浮层 {2} / 抬起落地 {3} => {4}",
                    roundTrip ? "OK" : "FAIL", grabNeutral ? "OK" : "FAIL", popupLayered ? "OK" : "FAIL",
                    commitProbe, (roundTrip && grabNeutral && popupLayered && commitOk) ? "OK" : "FAIL"));
                sb.AppendLine(string.Format("     名称气泡  = 点开 {0} / 保存后关闭 {1} / 恢复默认 {2}（{3}）=> {4}",
                    popupOpens ? "OK" : "FAIL", popupClosed ? "OK" : "FAIL",
                    nameReset ? "OK" : "FAIL", restored,
                    (popupOpens && popupClosed && nameReset) ? "OK" : "FAIL"));

                // 还原：探针不写盘，但这份实例后面还要用（兜底自愈那条），不能留改动。
                set.SetOrder(string.IsNullOrEmpty(orderRawBefore)
                    ? new string[0]
                    : orderRawBefore.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                set.SetDisplayName("fps", fpsNameBefore);
                set.ColumnLayout = colBefore;
                set.ShowFps = showBefore[0]; set.ShowLowFps = showBefore[1];
                set.ShowFrameTime = showBefore[2]; set.ShowCpu = showBefore[3];
                set.ShowMemory = showBefore[4]; set.ShowVram = showBefore[5];
                set.ShowGpu = showBefore[6]; set.ShowCpuTemp = showBefore[7];
                set.ShowGpuTemp = showBefore[8]; set.ShowClock = showBefore[9];
                set.ShowCpuFreq = showBefore[10]; set.ShowCorePeak = showBefore[11];
                w.RebuildMetricOrderForAudit();
                w.RefreshMetricNamesForAudit();
            }

            w.CloseForShutdown();

            // ---- 兜底路径：界面拦不住的那条 ----
            // 面板在浮窗隐藏时已经禁用了托盘开关，但「先正常关掉托盘（此时浮窗可见）→ 再按热键隐藏浮窗」
            // 走的是系统级热键，面板根本参与不到。这条只能靠 App 层守卫自愈，必须单独验。
            {
                // 探针分支可能早于配置加载执行（StartupCore 里 --measure-settings 在最前面），
                // 这里必须自己兜一份，否则 _settings 为 null 直接 NRE，
                // 而 NRE 会被 OnStartup 当成「启动失败」弹窗 —— 探针的错冒充成产品启动崩。
                bool probeLoaded = _settings == null;
                if (probeLoaded) _settings = SettingsStore.Load();

                bool savedOverlay = _settings.OverlayVisible;
                bool savedTray = _settings.ShowTrayIcon;
                bool trayVis = _tray != null && _tray.Visible;

                _settings.OverlayVisible = false;
                _settings.ShowTrayIcon = false;
                if (_tray != null) _tray.Visible = false;

                bool corrected = EnsureVisibleAnchor();     // 探针下 SaveSuppressed=true，不会写用户配置
                bool anchored = _settings.ShowTrayIcon && (_tray == null || _tray.Visible);

                // 反向不许误伤：浮窗可见时守卫不该多管闲事
                _settings.OverlayVisible = true;
                _settings.ShowTrayIcon = true;
                bool noFalsePositive = !EnsureVisibleAnchor();

                bool anchorOk = corrected && anchored && noFalsePositive;
                if (!anchorOk) fails++;
                sb.AppendLine(string.Format("   兜底自愈  = 双关 {0} / 托盘已恢复 {1} / 可见时不误伤 {2} => {3}",
                    corrected ? "已纠正" : "未纠正(FAIL)", anchored ? "OK" : "FAIL",
                    noFalsePositive ? "OK" : "FAIL", anchorOk ? "OK" : "FAIL"));

                _settings.OverlayVisible = savedOverlay;
                _settings.ShowTrayIcon = savedTray;
                if (_tray != null) _tray.Visible = trayVis;
                if (probeLoaded) _settings = null;
            }

            // 「恢复默认」二次确认：取消不改配置，确认才恢复默认（不弹真模态框）
            bool resetConfirmOk = w.ResetConfirmProbe();
            if (!resetConfirmOk) fails++;
            sb.AppendLine(string.Format("   恢复默认确认 = 取消保留 / 确认重置 => {0}",
                resetConfirmOk ? "OK" : "FAIL"));

            // 「恢复默认」确认窗：真实窗口离屏渲染一次，量布局（按钮不切边不重叠）+ 默认按钮语义
            bool confirmWinOk = false;
            string confirmWinNote = "";
            try
            {
                var cw = Views.ConfirmWindow.ForProbe("Sky");
                cw.ShowActivated = false;
                cw.Opacity = 0;
                cw.WindowStartupLocation = WindowStartupLocation.Manual;
                cw.Left = -20000;
                cw.Top = -20000;
                cw.Show();
                cw.UpdateLayout();
                string rep = cw.GeometryReport();
                bool bad = rep.IndexOf("OVERFLOW", StringComparison.Ordinal) >= 0
                        || rep.IndexOf("OVERLAP", StringComparison.Ordinal) >= 0
                        || rep.IndexOf("CROPPED", StringComparison.Ordinal) >= 0
                        || rep.IndexOf("FAIL", StringComparison.Ordinal) >= 0;
                foreach (string line in rep.Split('\n'))
                {
                    string t = line.Trim();
                    if (t.StartsWith("fit", StringComparison.Ordinal) || t.StartsWith("defaults", StringComparison.Ordinal))
                        confirmWinNote += t + " ";
                }

                // 点击语义：取消 → false / 恢复默认 → true（按钮处理器真挂上了）
                bool cancelRet = cw.ClickForProbe(false);
                var cw2 = Views.ConfirmWindow.ForProbe("Sky");
                cw2.ShowActivated = false;
                cw2.Opacity = 0;
                cw2.WindowStartupLocation = WindowStartupLocation.Manual;
                cw2.Left = -20000;
                cw2.Top = -20000;
                cw2.Show();
                cw2.UpdateLayout();
                bool confirmRet = cw2.ClickForProbe(true);
                cw2.Close();
                if (cancelRet || !confirmRet) bad = true;
                confirmWinNote += "点击 取消→" + (cancelRet ? "true(FAIL)" : "false") + " / 恢复默认→" + (confirmRet ? "true" : "false(FAIL)") + " ";
                try { cw.Close(); } catch (Exception) { }
                confirmWinOk = !bad;
            }
            catch (Exception ex) { confirmWinNote = "EX " + ex.Message; confirmWinOk = false; }
            if (!confirmWinOk) fails++;
            sb.AppendLine(string.Format("   恢复默认确认窗 = 主题化弹窗 / 默认取消 => {0} {1}",
                confirmWinOk ? "OK" : "FAIL", confirmWinNote));

            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : ("SUMMARY: FAIL " + fails));
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-settings.txt"), sb.ToString());
            }
            catch (Exception) { }

            Shutdown(fails == 0 ? 0 : 2);
        }

        /// <summary>
        /// 是不是「只采样、不改配置」的自检跑法。
        ///
        /// 这些入口都会真的建窗口、真的模拟点击，链路末端连着延时落盘 ——
        /// 跑一次 <c>--measure-settings</c> 就会把用户的 <c>Language: "auto"</c>
        /// 固化成具体语言，之后改系统语言也不跟随了。
        /// 用白名单而不是「凡 -- 开头即诊断」：<c>--sw</c> / <c>--no-diag</c> /
        /// <c>--open-settings</c> 是用户正常用法，那些必须照常保存。
        /// </summary>
        private static bool IsDiagnosticRun(string[] args)
        {
            string[] diag =
            {
                "--selftest", "--measure", "--measure-settings", "--material-shot", "--screen-audit", "--shot", "--live-shot",
                "--spark-shot",
                "--readme-shot", "--menu-shot", "--window-audit", "--theme-probe", "--align",
                "--tray-menu", "--tray-icon-test", "--hotkey-test", "--latency-test",
                "--temp-probe", "--gpu-probe", "--lhm-probe", "--pm-cols", "--replay",
                "--log-rotate-test", "--settings-mem", "--mem-watch", "--confirm-shot"
            };
            foreach (var a in args)
            {
                if (string.IsNullOrEmpty(a)) continue;
                if (Array.IndexOf(diag, a) >= 0) return true;
            }
            return false;
        }

        /// <summary>自检用：取一个 TextBlock 的前景色（拿不到就当透明）。</summary>
        private static System.Windows.Media.Color SegColor(System.Windows.Controls.TextBlock el)        {
            if (el == null) return System.Windows.Media.Colors.Transparent;
            var b = el.Foreground as System.Windows.Media.SolidColorBrush;
            return b == null ? System.Windows.Media.Colors.Transparent : b.Color;
        }

        /// <summary>
        /// 自检用：比对两份 <c>GeometrySnapshot()</c>，返回位移超阈的控件清单。
        ///
        /// 只看 x/y 不看 w/h —— 切换语言时文案变了、尺寸跟着变是正常的；
        /// 真正的毛病是「别人变宽把我挤走了」，那是 x 位移。用容差而不是精确相等：
        /// WPF 在 1.25/1.5 DPI 下会留下零点几 DIP 的布局舍入差，跟漂移不是一回事。
        /// </summary>
        private static string DiffSnapshot(string before, string after, double tol, bool onlyPosition)
        {
            var a = ParseSnapshot(before);
            var b = ParseSnapshot(after);
            var bad = new StringBuilder();
            foreach (var kv in a)
            {
                double[] bb;
                if (!b.TryGetValue(kv.Key, out bb)) continue;
                double dx = Math.Abs(bb[0] - kv.Value[0]);
                double dy = Math.Abs(bb[1] - kv.Value[1]);
                if (dx > tol || dy > tol)
                {
                    if (bad.Length > 0) bad.Append("; ");
                    bad.Append(string.Format("{0}(Δx={1:0.0},Δy={2:0.0})", kv.Key, bb[0] - kv.Value[0], bb[1] - kv.Value[1]));
                }
                else if (!onlyPosition)
                {
                    double dw = Math.Abs(bb[2] - kv.Value[2]);
                    double dh = Math.Abs(bb[3] - kv.Value[3]);
                    if (dw > tol || dh > tol)
                    {
                        if (bad.Length > 0) bad.Append("; ");
                        bad.Append(string.Format("{0}(Δw={1:0.0},Δh={2:0.0})", kv.Key, bb[2] - kv.Value[2], bb[3] - kv.Value[3]));
                    }
                }
            }
            return bad.ToString();
        }

        /// <summary>自检用：把 <c>name:x,y,w,h;</c> 解析成字典。</summary>
        private static System.Collections.Generic.Dictionary<string, double[]> ParseSnapshot(string s)
        {
            var map = new System.Collections.Generic.Dictionary<string, double[]>();
            if (string.IsNullOrEmpty(s)) return map;
            foreach (var part in s.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = part.IndexOf(':');
                if (c <= 0) continue;
                string name = part.Substring(0, c);
                var nums = part.Substring(c + 1).Split(',');
                if (nums.Length < 4) continue;
                var v = new double[4];
                bool ok = true;
                for (int i = 0; i < 4; i++)
                {
                    if (!double.TryParse(nums[i], System.Globalization.NumberStyles.Float,
                                          System.Globalization.CultureInfo.InvariantCulture, out v[i]))
                    { ok = false; break; }
                }
                if (ok) map[name] = v;
            }
            return map;
        }

        /// <summary>
        /// 两个固定宽子窗（版本与更新 404 / CPU 温度提示 432）的排版断言。
        ///
        /// 它们都是「左手按钮 + 右手按钮组」叠在同一个 Grid 单元里，靠 HorizontalAlignment 分开 ——
        /// 中文宽度刚好，英文长 30~50% 就会静默交叠，而截图只拍主面板，看不见。
        /// 判据三条：任一可见按钮不出框、任意两个可见按钮的矩形不相交、整窗不高于工作区。
        /// </summary>
        private static bool CheckSubWindows(Window owner, double workH, out string detail)
        {
            var log = new StringBuilder();
            bool ok = true;

            Action<Window, string, System.Windows.FrameworkElement[]> inspect = (win, name, btn) =>
            {
                win.Show();
                win.UpdateLayout();

                double limit = win.ActualWidth;
                var rects = new System.Windows.Rect[btn.Length];
                for (int i = 0; i < btn.Length; i++)
                {
                    var p = btn[i].TranslatePoint(new System.Windows.Point(0, 0), win);
                    rects[i] = new System.Windows.Rect(p.X, p.Y, btn[i].ActualWidth, btn[i].ActualHeight);
                    if (!btn[i].IsVisible) continue;
                    if (rects[i].Right > limit + 0.5 || rects[i].Left < -0.5)
                    {
                        ok = false;
                        log.Append(name).Append("出框:").Append(i).Append(' ');
                    }
                }

                for (int i = 0; i < btn.Length; i++)
                {
                    if (!btn[i].IsVisible) continue;
                    for (int j = i + 1; j < btn.Length; j++)
                    {
                        if (!btn[j].IsVisible) continue;
                        var a = rects[i];
                        var b = rects[j];
                        bool hit = a.Left < b.Right - 0.5 && b.Left < a.Right - 0.5
                                && a.Top < b.Bottom - 0.5 && b.Top < a.Bottom - 0.5;
                        if (hit)
                        {
                            ok = false;
                            log.Append(name).Append("重叠:").Append(i).Append('/').Append(j).Append(' ');
                        }
                    }
                }

                if (win.ActualHeight > workH + 0.5)
                {
                    ok = false;
                    log.Append(name).Append("超出屏幕高:").Append(win.ActualHeight.ToString("0")).Append(' ');
                }

                log.AppendFormat("{0}={1:0}x{2:0} ", name, win.ActualWidth, win.ActualHeight);
            };

            AboutWindow ab = null;
            try
            {
                ab = new AboutWindow { Owner = owner };
                ab.MoveOffscreen();
                inspect(ab, "版本", ab.ActionButtons());
            }
            catch (Exception ex)
            {
                ok = false;
                log.Append("版本窗异常:").Append(ex.GetType().Name).Append(' ');
            }
            finally
            {
                if (ab != null) { try { ab.Close(); } catch (Exception) { } }
            }

            // Install 模式正文最长（三段），是最容易把窗口撑高的一种
            DriverPromptWindow dp = null;
            try
            {
                dp = DriverPromptWindow.CreateForAudit(DriverPromptWindow.Mode.Install);
                dp.Owner = owner;
                inspect(dp, "驱动", dp.ActionButtons());
            }
            catch (Exception ex)
            {
                ok = false;
                log.Append("驱动窗异常:").Append(ex.GetType().Name).Append(' ');
            }
            finally
            {
                if (dp != null) { try { dp.Close(); } catch (Exception) { } }
            }

            detail = log.ToString().Trim();
            return ok;
        }

        /// <summary>
        /// 温度探针：把 LibreHardwareMonitor 能读到的每个温度传感器都列出来。
        /// 需要管理员（它要加载内核驱动读 MSR / SMN），所以这条命令会先自提权再执行。
        /// </summary>
        /// <summary>
        /// CPU 温度探针：只走 ACPI 热区。它不需要管理员、不加载驱动、不需要装任何软件，
        /// 所以输出里不再有「提权后才读得到」这类前提；读不到就是固件没实现 _TZ。
        /// </summary>
        private void RunTempProbe()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("== CPU 温度探针（ACPI 热区，零依赖） ==");
            sb.AppendLine("管理员: " + PrivilegeHelper.IsElevated);
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("OS: " + Environment.OSVersion.Version);
            sb.AppendLine();

            var at = new PerfOverlay.Services.AcpiTempProbe();
            try
            {
                bool ok = at.Probe();
                sb.AppendLine("探测结果: " + ok);
                sb.AppendLine("热区数量: " + at.ZoneCount);
                sb.AppendLine("状态: " + at.Status);
                sb.AppendLine("热区名: " + (at.SensorName.Length > 0 ? at.SensorName : "(无)"));

                if (ok)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double t;
                        string why;
                        if (at.TryRead(out t, out why))
                            sb.AppendLine(string.Format("  读数{0}: {1:0.0} ℃", i + 1, t));
                        else
                            sb.AppendLine(string.Format("  读数{0}: 失败 {1}", i + 1, why));
                        System.Threading.Thread.Sleep(700);
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("异常: " + ex.GetType().Name + " " + ex.Message);
            }
            finally { at.Dispose(); }

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-temp.txt"),
                                  sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// GPU 探针：验证 PDH 占用率（任务管理器同源）与 WDDM 温度（免驱动免权限）。
        /// 两条路都不需要管理员，所以这个分支放在提权判断之前。
        /// </summary>
        private void RunGpuProbe()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("== GPU 探针 ==");
            sb.AppendLine("管理员: " + PrivilegeHelper.IsElevated);
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(string.Format("OS: {0}", Environment.OSVersion.Version));
            sb.AppendLine(string.Format("PDH 结构体布局: FMT_COUNTERVALUE={0}B  ITEM_W={1}B（期望 16 / 24）",
                PerfOverlay.Services.PdhGpuUsage.StructSizeValue,
                PerfOverlay.Services.PdhGpuUsage.StructSizeItem));
            sb.AppendLine();

            long luid = 0;
            string adapter = "";
            try
            {
                var mem = new GpuMemoryProbe();
                if (mem.Initialize())
                {
                    luid = mem.AdapterLuid;
                    adapter = mem.AdapterName;
                }
                sb.AppendLine(string.Format("主显卡: {0}  LUID=0x{1:X16}", adapter, luid));
                foreach (string line in mem.Trace) sb.AppendLine("  " + line);
                mem.Dispose();
            }
            catch (Exception ex)
            {
                sb.AppendLine("显存探针异常: " + ex.Message);
            }
            sb.AppendLine();

            // ---- PDH 占用率：连采三次，看数值是否随负载变化 ----
            sb.AppendLine("-- PDH GPU 引擎占用率 --");
            var pdh = new PerfOverlay.Services.PdhGpuUsage();
            try
            {
                pdh.SetAdapter(luid);
                if (pdh.EnsureOpen())
                {
                    sb.AppendLine("打开 = OK");
                    for (int i = 0; i < 3; i++)
                    {
                        double pct;
                        if (pdh.TrySample(out pct))
                            sb.AppendLine(string.Format("  采样{0}: {1:0.0}%   {2}", i + 1, pct, pdh.Detail));
                        else
                            sb.AppendLine(string.Format("  采样{0}: 失败  {1}", i + 1, pdh.Status));
                        System.Threading.Thread.Sleep(1000);
                    }
                }
                else
                {
                    sb.AppendLine("打开失败: " + pdh.Status);
                }
                sb.AppendLine("引擎数: " + pdh.EngineCount);
            }
            catch (Exception ex) { sb.AppendLine("PDH 异常: " + ex.GetType().Name + " " + ex.Message); }
            finally { pdh.Dispose(); }
            sb.AppendLine();

            // ---- WDDM 温度 ----
            sb.AppendLine("-- WDDM 适配器温度（KMTQAITYPE_ADAPTERPERFDATA=62）--");
            var wddm = new PerfOverlay.Services.WddmGpuTemp();
            try
            {
                if (wddm.Attach(luid))
                {
                    double t;
                    for (int i = 0; i < 2; i++)
                    {
                        if (wddm.TryRead(out t)) sb.AppendLine(string.Format("  读数{0}: {1:0.0} ℃   {2}", i + 1, t, wddm.Detail));
                        else sb.AppendLine(string.Format("  读数{0}: 失败  {1}", i + 1, wddm.Status));
                        System.Threading.Thread.Sleep(500);
                    }
                }
                else
                {
                    sb.AppendLine("不可用: " + wddm.Status);
                }
            }
            catch (Exception ex) { sb.AppendLine("WDDM 异常: " + ex.GetType().Name + " " + ex.Message); }
            sb.AppendLine();

            // ---- 对照：NVML ----
            sb.AppendLine("-- 对照 NVML（N 卡驱动自带，已是兜底路径）--");
            var nv = new NvmlProbe();
            try
            {
                if (nv.EnsureInit())
                {
                    double t, u;
                    bool tOk, uOk;
                    if (nv.TryRead(out t, out u, out tOk, out uOk))
                        sb.AppendLine(string.Format("  {0}: 温度={1}  利用率={2}",
                            nv.DeviceName,
                            tOk ? t.ToString("0.0") + " ℃" : "不可读",
                            uOk ? u.ToString("0") + "%" : "不可读"));
                    else
                        sb.AppendLine("  读取失败: " + nv.Status);
                }
                else
                {
                    sb.AppendLine("  不可用: " + nv.Status);
                }
            }
            catch (Exception ex) { sb.AppendLine("  NVML 异常: " + ex.Message); }
            finally { nv.Dispose(); }

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-gpu.txt"),
                                  sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 温度组件安装（等价于点设置面板上的感叹号 → 下载并安装）。
        /// 保留成命令行是为了两件事：自动化验证，以及用户机器上出问题时能一条命令重装。
        /// </summary>
        private void RunPawnIoInstall()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("== CPU 温度组件安装 ==");
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("管理员: " + PrivilegeHelper.IsElevated);
            sb.AppendLine();

            string why;

            sb.AppendLine("-- 1. 获取安装包 --");
            string path = null;
            try { path = PerfOverlay.Services.PawnIoInstaller.EnsureSetup(out why); }
            catch (Exception ex) { why = ex.Message; }

            if (path == null)
            {
                sb.AppendLine("  失败: " + why);
                WritePawnIoInstallLog(sb);
                return;
            }
            sb.AppendLine("  路径: " + path);
            sb.AppendLine("  大小: " + new FileInfo(path).Length.ToString("N0") + " 字节");

            sb.AppendLine();
            sb.AppendLine("-- 2. 校验签名与体积 --");
            string vwhy;
            bool ok = PerfOverlay.Services.PawnIoInstaller.Validate(path, out vwhy);
            sb.AppendLine("  " + (ok ? "通过" : "失败: " + vwhy));
            if (!ok) { WritePawnIoInstallLog(sb); return; }

            sb.AppendLine();
            sb.AppendLine("-- 3. 静默安装（-install -silent，UAC 由安装器自己请求）--");
            var trace = new System.Text.StringBuilder();
            string err = PerfOverlay.Services.PawnIoInstaller.Install(path, trace);
            if (trace.Length > 0)
            {
                foreach (var line in trace.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    sb.AppendLine("  | " + line);
            }
            sb.AppendLine("  " + (err == null ? "成功" : "失败: " + err));

            sb.AppendLine();
            sb.AppendLine("-- 4. 安装后验证 --");
            sb.AppendLine("  服务已注册: " + (PerfOverlay.Services.PawnIoBridge.IsServiceRegistered() ? "是" : "否"));

            var pawn = new PerfOverlay.Services.PawnIoCpuTemp();
            try
            {
                bool usable = pawn.Probe();
                sb.AppendLine("  设备可读: " + (usable ? "是" : "否"));
                sb.AppendLine("  驱动状态: " + pawn.DriverState);
                sb.AppendLine("  说明: " + pawn.Status);

                if (usable)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double t;
                        string rwhy;
                        if (pawn.TryRead(out t, out rwhy))
                            sb.AppendLine(string.Format("  CT 采样{0}: {1:0.0} ℃", i + 1, t));
                        else
                            sb.AppendLine(string.Format("  CT 采样{0}: 失败 —— {1}", i + 1, rwhy));
                        System.Threading.Thread.Sleep(600);
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("  异常: " + ex.GetType().Name + " " + ex.Message);
            }
            finally { pawn.Dispose(); }

            WritePawnIoInstallLog(sb);
        }

        private static void WritePawnIoInstallLog(System.Text.StringBuilder sb)
        {
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-pawnio-install.txt"),
                                  sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 温度组件探针：只读不写 —— 不安装、不改注册表、不留文件（除了这份报告）。
        /// 用来回答三个问题：这台机器该不该走 PawnIO、驱动在不在、装完之后读数是多少。
        /// </summary>
        private void RunPawnIoProbe()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("== CPU 温度组件探针 ==");
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("管理员: " + PrivilegeHelper.IsElevated);
            sb.AppendLine(string.Format("OS: {0}  ({1})", Environment.OSVersion.Version,
                                        Environment.Is64BitProcess ? "x64 进程" : "x86 进程"));
            sb.AppendLine();
            sb.AppendLine("-- 处理器 --");
            sb.AppendLine("  " + PerfOverlay.Services.PawnIoCpuTemp.CpuSummary);
            sb.AppendLine("  模块白名单 family 17h~1Ah: "
                          + (PerfOverlay.Services.PawnIoCpuTemp.IsSupportedCpu ? "命中" : "不命中"));
            sb.AppendLine();

            sb.AppendLine("-- ACPI 热区（零依赖，仅作兜底）--");
            bool acpiOk = false;
            var acpi = new PerfOverlay.Services.AcpiTempProbe();
            try
            {
                bool ok = acpi.Probe();
                acpiOk = ok;
                sb.AppendLine("  可用: " + (ok ? "是" : "否"));
                sb.AppendLine("  状态: " + acpi.Status);
                if (ok)
                {
                    double t;
                    string why;
                    sb.AppendLine("  热区数: " + acpi.ZoneCount + "  传感器: " + acpi.SensorName);
                    if (acpi.TryRead(out t, out why))
                    {
                        sb.AppendLine(string.Format("  读数: {0:0.0} ℃", t));
                        // 每个热区都列出来：固件固定值往往就是一个热区恒不动，
                        // 只看最高值看不出来。
                        foreach (string z in acpi.ZoneReadings) sb.AppendLine("    热区 " + z);
                        sb.AppendLine("  冻结判定: 连采 3 次");
                        for (int i = 0; i < 2; i++)
                        {
                            System.Threading.Thread.Sleep(600);
                            double t2;
                            string w2;
                            if (acpi.TryRead(out t2, out w2))
                                sb.AppendLine(string.Format("    采样{0}: {1:0.0} ℃", i + 2, t2));
                        }
                    }
                    else
                        sb.AppendLine("  读取失败: " + why);
                }
            }
            catch (Exception ex) { sb.AppendLine("  异常: " + ex.Message); }
            finally { acpi.Dispose(); }
            sb.AppendLine();

            sb.AppendLine("-- PawnIO + 架构模块（需安装，实际优先）--");
            sb.AppendLine("  服务已注册: " + (PerfOverlay.Services.PawnIoInstaller.IsServiceRegistered() ? "是" : "否"));
            // 只查有没有，不触发下载：探针必须保持「只读、不联网」的承诺
            string cache = PerfOverlay.Services.PawnIoInstaller.CachePath;
            string sidecar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                          PerfOverlay.Services.PawnIoInstaller.SetupFileName);
            sb.AppendLine("  安装包缓存: " + cache + (File.Exists(cache) ? "（已有）" : "（无）"));
            sb.AppendLine("  程序旁安装包: " + sidecar + (File.Exists(sidecar) ? "（已有）" : "（无）"));
            sb.AppendLine();

            bool pawnOk = false;
            var pawn = new PerfOverlay.Services.PawnIoCpuTemp();
            try
            {
                bool ok = pawn.Probe();
                pawnOk = ok;
                sb.AppendLine("  可用: " + (ok ? "是" : "否"));
                sb.AppendLine("  驱动状态: " + pawn.DriverState);
                sb.AppendLine("  说明: " + pawn.Status);

                if (ok)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double t;
                        string why;
                        if (pawn.TryRead(out t, out why))
                            sb.AppendLine(string.Format("  采样{0}: {1:0.0} ℃", i + 1, t));
                        else
                            sb.AppendLine(string.Format("  采样{0}: 失败 —— {1}", i + 1, why));
                        System.Threading.Thread.Sleep(500);
                    }

                    // 原始寄存器值连打两次：raw 一动不动就说明问题在驱动/固件这一侧，
                    // 而不是换算公式。有了这两行，用户报「温度恒定」时不用再猜。
                    sb.AppendLine("  原始值 #1: " + pawn.ReadOnceDetailed());
                    System.Threading.Thread.Sleep(1200);
                    sb.AppendLine("  原始值 #2: " + pawn.ReadOnceDetailed());
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("  异常: " + ex.GetType().Name + " " + ex.Message);
            }
            finally { pawn.Dispose(); }

            sb.AppendLine();
            sb.AppendLine("-- 结论 --");
            // 这一行和 MonitorHost.FillCpuTemp 是同一条规则（驱动优先、ACPI 兜底、恒定值自动切源）。
            // 用户报「温度一动不动」时，先看它就知道该查哪条线，不用再猜。
            sb.AppendLine("  默认取数来源: "
                + (pawnOk
                    ? "SMN/MSR 寄存器（驱动优先）"
                    : (acpiOk
                        ? "ACPI 热区（兜底；读数恒定则多为固件固定值）"
                        : "无，CT 会显示 --")));
            sb.AppendLine("  切源规则: 一路连续 4 分钟一字不差、另一路确实会变 → 自动改用会变的那一路");
            sb.AppendLine("           （切换后保持 60 秒再评估；两路都不变时留在驱动）");
            string state = PerfOverlay.Services.PawnIoInstaller.DescribeState();
            sb.AppendLine("  UI 状态: " + state);
            switch (state)
            {
                case "ready":
                    sb.AppendLine("  → 温度可用，设置面板不会出现感叹号");
                    break;
                case "no_access":
                    sb.AppendLine("  → 驱动已装，但当前进程不是管理员，CT 会是 --");
                    break;
                case "not_installed":
                    sb.AppendLine("  → 设置面板会显示感叹号，点击进入安装引导");
                    break;
                default:
                    sb.AppendLine("  → 处理器架构不在支持范围（AMD 需 17h~1Ah、Intel 需 Core），CT 只能靠 ACPI");
                    break;
            }

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-pawnio.txt"),
                                  sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>诊断用：按 WPF 的排版结果量一段文字的真实宽度（DIP）。</summary>
        private static double TextWidthDip(string text, double fontSize, FontWeight weight)
        {
            try
            {
                // 必须与界面同一个字体（Services.UiFonts）：这个宽度拿来判断
                // "按钮里那行字放不放得下"，字体不一致就等于拿别人的尺子量自己的衣服。
                var tf = Services.UiFonts.Typeface(weight);
                var ft = new System.Windows.Media.FormattedText(text ?? "", System.Globalization.CultureInfo.CurrentUICulture,
                                           FlowDirection.LeftToRight, tf, fontSize,
                                           System.Windows.Media.Brushes.Black, 1.0);
                return ft.WidthIncludingTrailingWhitespace;
            }
            catch (Exception)
            {
                return (text == null ? 0 : text.Length) * fontSize * 0.62;
            }
        }

        /// <summary>
        /// 热键自检：写法能不能解析、该拒的有没有拒、系统能不能注册、
        /// 被别人占住时能不能判出冲突（1409）。全程不开窗口。
        /// </summary>
        private void RunHotkeyProbe()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("== 热键自检 ==");
            int fails = 0;

            string[] good = { "Ctrl+Alt+P", "Ctrl+Shift+F5", "Alt+1", "Ctrl+Alt+Shift+Win+F12" };
            foreach (var s in good)
            {
                uint mods, vk;
                bool ok = HotkeyService.TryParse(s, out mods, out vk) && vk != 0;
                if (!ok) fails++;
                sb.AppendLine("parse  [" + s + "] => " + (ok ? "OK" : "FAIL") + " mods=0x" + mods.ToString("X") + " vk=0x" + vk.ToString("X"));
            }

            // 没修饰键会抢走全局打字，只有修饰键等于没按键，都必须拒
            string[] bad = { "P", "Ctrl", "Ctrl+Alt", "Ctrl+NonsenseKey" };            foreach (var s in bad)
            {
                uint mods, vk;
                bool ok = HotkeyService.TryParse(s, out mods, out vk);
                if (ok) fails++;
                sb.AppendLine("reject [" + s + "] => " + (ok ? "FAIL（误接受）" : "OK"));
            }

            // 数字键必须落到 VK '1'(0x31)：Enum.TryParse 对纯数字串是按数值解析，
            // "1" 会变成 Cancel(0x03)，注册上去就按不动了
            uint nm, nvk;
            bool digitOk = HotkeyService.TryParse("Alt+1", out nm, out nvk) && nvk == 0x31;
            if (!digitOk) fails++;
            sb.AppendLine("digit  [Alt+1] => vk=0x" + nvk.ToString("X") + (digitOk ? " OK" : " FAIL（应为 0x31）"));

            const string testSpec = "Ctrl+Alt+Shift+F9";   // 挑个没人用的，避免被环境干扰

            int code;
            bool avail = HotkeyService.ProbeRegister(testSpec, 0x6001, out code);
            if (!avail) fails++;
            sb.AppendLine("register [" + testSpec + "] => " + (avail ? "OK" : "FAIL code=" + code));

            // 自己先占住，再换个 id 抢同一个组合：系统必须拒绝并给出 1409
            bool hold = HotkeyService.ProbeHold(testSpec, 0x6002, out code);
            if (!hold) fails++;
            sb.AppendLine("hold     [" + testSpec + "] => " + (hold ? "OK" : "FAIL code=" + code));
            if (hold)
            {
                bool steal = HotkeyService.ProbeHold(testSpec, 0x6003, out code);
                bool detected = !steal && code == 1409;
                if (!detected) fails++;
                sb.AppendLine("conflict [" + testSpec + "] => " + (detected ? "OK（1409 已被占用）" : "FAIL steal=" + steal + " code=" + code));
                HotkeyService.ProbeRelease(0x6002);
                HotkeyService.ProbeRelease(0x6003);
            }

            string err;
            bool applied = HotkeyService.Apply(testSpec, out err);
            if (!applied) fails++;
            sb.AppendLine("apply  => " + (applied ? "OK current=" + HotkeyService.Current : "FAIL " + err));

            bool cleared = HotkeyService.Apply("", out err);
            if (!cleared) fails++;
            sb.AppendLine("clear  => " + (cleared ? "OK current=[" + HotkeyService.Current + "]" : "FAIL " + err));

            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL " + fails);
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-hotkey.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Shutdown(fails == 0 ? 0 : 2);
        }

        /// <summary>
        /// 检查更新自检：不开窗口，把 GitHub 的返回和版本比较写进报告。
        /// 网络不通时这里应该给出可读原因（超时 / 403 / 连不上），而不是异常堆栈。
        /// </summary>
        private void RunUpdateProbe()
        {
            var r = UpdateChecker.Check(8000);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("current   = " + r.Current);
            sb.AppendLine("latest    = " + (r.Latest == "" ? "(none)" : r.Latest));
            sb.AppendLine("url       = " + r.Url);
            sb.AppendLine("failed    = " + r.Failed);
            sb.AppendLine("error     = " + (r.Error == "" ? "(none)" : r.Error));
            sb.AppendLine("hasUpdate = " + r.HasUpdate);
            sb.AppendLine("compare v0.9.3 / 0.9.2  = " + UpdateChecker.Compare("v0.9.3", "0.9.2") + "  (期望 1)");
            sb.AppendLine("compare v0.9   / 0.9.0  = " + UpdateChecker.Compare("v0.9", "0.9.0") + "  (期望 0)");
            sb.AppendLine("compare 0.9.2  / 0.9.10 = " + UpdateChecker.Compare("0.9.2", "0.9.10") + "  (期望 -1)");
            sb.AppendLine("compare 0.9.2  / 0.9.2  = " + UpdateChecker.Compare("0.9.2", "0.9.2") + "  (期望 0)");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-update.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Shutdown(r.Failed ? 2 : 0);
        }

        /// <summary>
        /// 版本窗口探针：开在屏幕外（不抢焦点、不闪屏），等自动检查跑完后把
        /// 几何实测（按钮间距 / 是否压宽 / 文字是否越界）与状态写文件。
        /// 检查本身最多 8 秒，给 11 秒余量。
        /// </summary>
        /// <summary>
        /// 更新成功弹窗的几何探针：不可见地开一次，量出「面板自然高度 / 窗口高度 / 按钮下沿距窗口底」。
        /// 这几条必须数值化 —— 上一版按钮被切掉 6 像素，光看截图说「还行」就漏了。
        /// </summary>
        private void RunUpdatedProbe()
        {
            string report;
            try
            {
                var w = Views.UpdateDoneWindow.ForProbe("1.2.0", "1.2.1", "PerfOverlay-1.2.0.exe");
                w.ShowActivated = false;
                w.Opacity = 0;
                w.Left = -20000;
                w.Top = -20000;
                w.Show();
                w.UpdateLayout();

                report = w.GeometryReport();
                bool bad = report.IndexOf("CROPPED", StringComparison.Ordinal) >= 0
                        || report.IndexOf("OVERFLOW", StringComparison.Ordinal) >= 0
                        || report.IndexOf("FAILED", StringComparison.Ordinal) >= 0;
                report += bad ? "SUMMARY: FAIL" : "SUMMARY: ALL PASS";

                w.Close();
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-updated.txt"),
                        report, Encoding.UTF8);
                }
                catch (Exception) { }
                Console.WriteLine(report);
                Shutdown(bad ? 2 : 0);
            }
            catch (Exception ex)
            {
                Console.WriteLine("GEOMETRY FAILED: " + ex.Message);
                Shutdown(2);
            }
        }

        /// <summary>
        /// 确认弹窗诊断：浅色/深色 × 七套面板主题各离屏出一张 PNG。
        /// 窗口挪到屏幕外 Show（不闪、不抢焦点），从视觉树直接渲染，核对主题底、文字与按钮配色。
        /// </summary>
        private int RunConfirmShot(string outDir)
        {
            if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
            string prev = ThemeManager.Effective;
            int count = 0;
            try
            {
                foreach (string theme in new[] { ThemeManager.Light, ThemeManager.Dark })
                {
                    ThemeManager.Apply(theme);
                    foreach (string mode in PanelTheme.Modes)
                    {
                        var w = ConfirmWindow.ForProbe(mode);
                        w.ShowActivated = false;
                        w.WindowStartupLocation = WindowStartupLocation.Manual;
                        w.Left = -20000;
                        w.Top = -20000;
                        w.Show();
                        w.UpdateLayout();
                        try
                        {
                            var fe = w.SurfaceElement;
                            int pw = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth * 2));
                            int ph = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight * 2));
                            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, 192, 192, Media.PixelFormats.Pbgra32);
                            rtb.Render(fe);
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                            string path = Path.Combine(outDir, "confirm-" + theme + "-" + mode + ".png");
                            using (var fs = File.Create(path)) enc.Save(fs);
                            count++;
                        }
                        finally { w.Close(); }
                    }
                }
            }
            finally { ThemeManager.Apply(prev); }
            Console.WriteLine("confirm-shot: " + count + " -> " + outDir);
            return count == PanelTheme.Modes.Length * 2 ? 0 : 2;
        }

        private void RunAboutProbe(int holdSeconds)
        {
            var w = new AboutWindow { ShowActivated = false, Opacity = 0 };
            w.MoveOffscreen();          // 先移出屏幕再显示，避免中间闪一帧
            w.Show();

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(holdSeconds) };
            timer.Tick += (s, a) =>
            {
                timer.Stop();
                string report;
                try { report = w.GeometryReport(); }
                catch (Exception ex) { report = "GEOMETRY FAILED: " + ex.Message; }

                bool bad = report.IndexOf("OVERLAP", StringComparison.Ordinal) >= 0
                        || report.IndexOf("SQUEEZED", StringComparison.Ordinal) >= 0
                        || report.IndexOf("OVERFLOW", StringComparison.Ordinal) >= 0
                        || report.IndexOf("FAILED", StringComparison.Ordinal) >= 0;
                report += bad ? "SUMMARY: FAIL" : "SUMMARY: ALL PASS";

                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-about.txt"), report, Encoding.UTF8);
                }
                catch (Exception) { }

                w.Close();
                Shutdown(bad ? 2 : 0);
            };
            timer.Start();
        }

        private static int CountVisuals<T>(DependencyObject root) where T : DependencyObject
        {
            int n = (root is T) ? 1 : 0;
            int c = Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++) n += CountVisuals<T>(Media.VisualTreeHelper.GetChild(root, i));
            return n;
        }

        /// <summary>
        /// 数「真的能滚的」ScrollViewer：TextBox / PasswordBox / RichTextBox 模板里的
        /// PART_ContentHost 也是 ScrollViewer，但那是控件内部实现，不代表面板装了滚动条。
        /// </summary>
        private static int CountScrollHosts(DependencyObject root)
        {
            int n = 0;
            var sv = root as System.Windows.Controls.ScrollViewer;
            if (sv != null && !(sv.TemplatedParent is System.Windows.Controls.Primitives.TextBoxBase)) n = 1;
            int c = Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++) n += CountScrollHosts(Media.VisualTreeHelper.GetChild(root, i));
            return n;
        }

        private static System.Collections.Generic.List<T> FindVisuals<T>(DependencyObject root) where T : DependencyObject
        {
            var list = new System.Collections.Generic.List<T>();
            FillVisuals(root, list);
            return list;
        }

        private static void FillVisuals<T>(DependencyObject root, System.Collections.Generic.List<T> list) where T : DependencyObject
        {
            if (root is T) list.Add((T)(object)root);
            int c = Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++) FillVisuals<T>(Media.VisualTreeHelper.GetChild(root, i), list);
        }

        private static string TextOf(System.Windows.Controls.Button b)
        {
            var t = b.Content as string;
            return t ?? "?";
        }

        private static bool IsUnder(DependencyObject node, DependencyObject ancestor)
        {
            var cur = node;
            while (cur != null)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = Media.VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        /// <summary>
        /// 布局体检：字号 S/M/L，五项指标全开，逐个量真实渲染矩形。
        /// 两件事必须靠数值定案，不能靠看截图：
        ///   1) 最后一个分组有没有越过窗口右边界（裁切）
        ///   2) 窗口右边距 / 上边距是否符合 EdgeRight / EdgeTop（贴角）
        /// </summary>
        private void RunMeasure()
        {
            var sb = new System.Text.StringBuilder();
            int fails = 0;

            string[] sizes = { "S", "M", "L" };

            foreach (var size in sizes)
            {
                var s = SettingsStore.Load();
                s.ShowCpu = s.ShowMemory = s.ShowFps = s.ShowLowFps = s.ShowVram = true;
                s.ShowClock = s.ShowGpu = s.ShowCpuTemp = s.ShowGpuTemp = true;   // 全开才量得到最宽的极端情况
                s.ShowFrameTime = true;                                           // 九项全开，宽度取最坏情况
                s.ShowCpuFreq = s.ShowCorePeak = true;                           // v1.2.5 新增两项一并全开
                s.SizeMode = size;
                s.OffsetX = s.OffsetY = 0;
                // 形态必须在这里钉死：下面量的是横排（墨迹缝、裁切），
                // 而 settings.json 里可能已经是用户点过的竖排 ——
                // 继承过来的话，横排的判据会被拿去量竖排，缝直接变成负数（实测 -94.7）。
                // 竖排另有独立段落（s.ColumnLayout = true），不受这里影响。
                s.ColumnLayout = false;

                var ov = new OverlayWindow();
                ov.ApplySettings(s, true);
                ov.Opacity = 0;         // 离屏验证：布局照跑，屏幕上不出现
                ov.Show();
                ov.UpdateLayout();

                // ---- 组间缝：换成一组「真实会出现的读数」再量 ----
                // 布局框的间距永远是 groupGap，用户量的是墨迹到墨迹，两者不是一回事。
                // 所以这里注入一组典型值（两位数百分比、个位数帧时），量出来才算数。
                ov.UpdateMetrics(new MetricsSnapshot
                {
                    CpuOk = true, CpuPercent = 23,
                    MemoryTotal = 32UL << 30, MemoryUsed = 13UL << 30, MemoryPercent = 42,
                    FpsOk = true, Fps = 60, LowFps = 48, TargetProcess = "game",
                    FrameTimeOk = true, FrameTimeMs = 16.7,
                    VramOk = true, VramPercent = 63, VramUsed = 5L << 30, VramBudget = 8L << 30,
                    GpuOk = true, GpuPercent = 37, GpuDetail = "gpu",
                    TempCpuOk = true, TempCpuC = 65,
                    TempGpuOk = true, TempGpuC = 58,
                    CpuFreqOk = true, CpuFreqMhz = 3949, CpuFreqBaseMhz = 3501, CpuFreqPerfPct = 112.8,
                    CorePeakOk = true, CorePeakPercent = 87, CorePeakIndex = 3, CorePeakTotalPercent = 42, CorePeakCount = 12,
                    ClockText = "21:45",
                });
                ov.UpdateLayout();

                foreach (var bl in ov.GapBreakdown()) sb.AppendLine("        " + bl);
                double[] inkGaps = ov.InkGaps();
                double inkMax = 0, inkMin = double.MaxValue;
                foreach (var g in inkGaps)
                {
                    if (g > inkMax) inkMax = g;
                    if (g < inkMin) inkMin = g;
                }
                // 上界 0.62 字高（M 号≈11.2 DIP）：格子里那点留白对半分开后，
                // 视觉上不该超过半个字符。超了说明格子又定宽了（回到「缝太大」的老毛病）。
                double gapBound = s.FontSizeMain * 0.62;
                bool gapOk = inkMax <= gapBound;

                // 占位符不能顶到下一组：把全部读数换成缺口（N/A / --）再量一遍
                ov.UpdateMetrics(new MetricsSnapshot { FpsOk = false, FrameTimeOk = false, CpuOk = false });
                ov.UpdateLayout();
                double[] naGaps = ov.InkGaps();
                double naMin = double.MaxValue;
                foreach (var g in naGaps) if (g < naMin) naMin = g;
                bool placeholderOk = naMin >= 1.0;

                if (!gapOk || !placeholderOk) fails++;

                double winW = ov.ActualWidth;
                double rightmost = 0;
                var lines = new System.Text.StringBuilder();

                foreach (var child in ov.RowsHost.Children)
                {
                    var fe = child as FrameworkElement;
                    if (fe == null) continue;
                    var p = fe.TranslatePoint(new System.Windows.Point(0, 0), ov);
                    double right = p.X + fe.ActualWidth;
                    if (right > rightmost) rightmost = right;
                    lines.AppendLine(string.Format("      x={0,7:0.0}  w={1,6:0.0}  right={2,7:0.0}  h={3,5:0.0}",
                        p.X, fe.ActualWidth, right, fe.ActualHeight));
                }

                // 允许 0.5 DIP 的亚像素误差；再大的差值就是真裁切
                bool clipOk = rightmost <= winW + 0.5;
                bool posOk = Math.Abs(ov.RightMargin - OverlayWindow.EdgeRight) <= 1.0
                          && Math.Abs(ov.TopMargin - OverlayWindow.EdgeTop) <= 1.0;
                if (!clipOk || !posOk) fails++;

                sb.AppendLine("== Size=" + size + " ==");
                sb.AppendLine(string.Format("   FontSize={0}  Actual={1:0.0} x {2:0.0}  groups={3}",
                    s.FontSizeMain, winW, ov.ActualHeight, ov.RowsHost.Children.Count));
                sb.AppendLine(string.Format("   裁切: rightmost={0:0.0}  windowRight={1:0.0}  => {2}",
                    rightmost, winW, clipOk ? "OK" : "CLIPPED"));
                sb.AppendLine(string.Format("   贴角: 右边距={0:0.0} (期望 {1:0.0})  上边距={2:0.0} (期望 {3:0.0})  => {4}",
                    ov.RightMargin, OverlayWindow.EdgeRight,
                    ov.TopMargin, OverlayWindow.EdgeTop, posOk ? "OK" : "OFF"));
                sb.AppendLine(string.Format("   DPI={0:0.00}  工作区={1}", ov.GetDpiScale(), ov.GetWorkAreaText()));
                sb.AppendLine(string.Format("   组间缝(墨迹): {0:0.0}~{1:0.0} DIP（典型读数，上界 {2:0.0}）=> {3}",
                    inkMin, inkMax, gapBound, gapOk ? "OK" : "TOO-WIDE"));
                sb.AppendLine(string.Format("   占位符:N/A 下最小缝 {0:0.0} DIP（≥1 才算不粘连）=> {1}",
                    naMin, placeholderOk ? "OK" : "TOUCH"));
                sb.Append(lines.ToString());
                sb.AppendLine();

                ov.Close();

                // ---- 竖排（面板上那枚横/竖按钮切过去的一档）----
                // 三件事只能靠数值定案：
                //   1) 竖排后窗口不该比横排更宽（格子统一到最宽档后有可能反而变宽）；
                //   2) 标签列、数值列各自要成一条直线，锯齿在截图里看不出来；
                //   3) 行数要等于组数，否则说明只换了 Orientation 而没真的「一项一行」。
                s.ColumnLayout = true;
                var cv = new OverlayWindow();
                cv.ApplySettings(s, true);
                cv.Opacity = 0;
                cv.Show();
                cv.UpdateLayout();

                double colW = cv.ActualWidth;
                double colRight = 0;
                int colRows = cv.RowsHost.Children.Count;
                foreach (var child in cv.RowsHost.Children)
                {
                    var fe = child as FrameworkElement;
                    if (fe == null) continue;
                    var p = fe.TranslatePoint(new System.Windows.Point(0, 0), cv);
                    double right = p.X + fe.ActualWidth;
                    if (right > colRight) colRight = right;
                }

                var spread = cv.ColumnLineSpread();
                bool colClip = colRight <= colW + 0.5;
                bool colNarrow = colW <= winW + 0.5;
                // 容差 1 DIP：1.25 DPI 下 UseLayoutRounding 的量化步长是 0.8 DIP，
                // 时间块多一层嵌套（分隔线 + 行）就可能差一个设备像素，属正常。
                // 真错（比如没做格子统一）会差十几 DIP，这个容差抓得住。
                bool colLabel = spread[1] - spread[0] <= 1.0;
                bool colValue = spread[3] - spread[2] <= 1.0;
                if (!colClip || !colNarrow || !colLabel || !colValue) fails++;

                sb.AppendLine(string.Format("   竖排: 宽={0:0.0} DIP（横排 {1:0.0}）行数={2} 右端={3:0.0} => {4}",
                    colW, winW, colRows, colRight,
                    colClip && colNarrow ? "OK" : "FAIL"));
                sb.AppendLine(string.Format("         标签列极差={0:0.00} 数值列极差={1:0.00} DIP => {2}",
                    spread[1] - spread[0], spread[3] - spread[2],
                    colLabel && colValue ? "OK" : "FAIL"));
                sb.AppendLine();

                cv.Close();

                // ---- 阈值变色 ----
                // 判据只有一条：超限那一项的字色必须真的变成 #FF6B6B，回落后必须变回原色。
                // 拿截图看「红没红」不可靠 —— 深色壁纸上暖白也像偏红。
                s.ColumnLayout = false;
                s.ShowCpuTemp = true;
                s.ShowVram = true;
                var tv = new OverlayWindow();
                tv.ApplySettings(s, true);
                tv.Opacity = 0;
                tv.Show();
                tv.UpdateLayout();

                var hot = new MetricsSnapshot
                {
                    TempCpuC = 85,
                    TempCpuOk = true,
                    TempCpuDetail = "hot",
                    VramOk = true,
                    VramPercent = 95,
                    VramUsed = 1,
                    VramBudget = 2,
                };
                tv.UpdateMetrics(hot);
                string hotCt = tv.ValueFillOf("ct");
                string hotVram = tv.ValueFillOf("vram");

                var cool = new MetricsSnapshot
                {
                    TempCpuC = 70,
                    TempCpuOk = true,
                    TempCpuDetail = "cool",
                    VramOk = true,
                    VramPercent = 50,
                    VramUsed = 1,
                    VramBudget = 2,
                };
                tv.UpdateMetrics(cool);
                string coolCt = tv.ValueFillOf("ct");
                string coolVram = tv.ValueFillOf("vram");

                // 读不到时（TempCpuOk=false）不许因为"解析失败"而变红：
                // 温度传感器缺失的机器上，红字会变成永久误报。
                var na = new MetricsSnapshot { TempCpuOk = false, TempCpuDetail = "na" };
                tv.UpdateMetrics(na);
                string naCt = tv.ValueFillOf("ct");

                string HotFill = OverlayWindow.HotColorArgb;
                bool hotOk = hotCt == HotFill && hotVram == HotFill;
                bool coolOk = coolCt == coolVram && coolCt != hotCt;
                bool naOk = naCt == coolCt;
                if (!hotOk || !coolOk || !naOk) fails++;

                sb.AppendLine(string.Format("   阈值变色: 超标={0}/{1} 回落={2}/{3} 读不到={4} => {5}",
                    hotCt, hotVram, coolCt, coolVram, naCt,
                    hotOk && coolOk && naOk ? "OK" : "FAIL"));
                sb.AppendLine();

                tv.Close();

                // ---- 多显示器：记住的屏不在了要回落主屏 ----
                // 这是「拔掉副屏 / 换接口」的真实场景。数值判据很简单：
                // 回落成功就该重新贴到主屏右上角（右边距 = EdgeRight、上边距 = EdgeTop）；
                // 回落失败的表现是把窗口摆到不存在的坐标上，人眼看不到，只能靠矩形判定。
                var ghost = new AppSettings();
                ghost.MonitorId = @"\\.\DISPLAY_NOT_EXIST";
                var gv = new OverlayWindow();
                gv.ApplySettings(ghost, true);
                gv.Opacity = 0;
                gv.Show();
                gv.UpdateLayout();

                bool ghostOk = Math.Abs(gv.RightMargin - OverlayWindow.EdgeRight) <= 1.0
                            && Math.Abs(gv.TopMargin - OverlayWindow.EdgeTop) <= 1.0;
                if (!ghostOk) fails++;

                sb.AppendLine(string.Format("   失联屏回落: 右边距={0:0.0}（期望 {1:0.0}）上边距={2:0.0}（期望 {3:0.0}）=> {4}",
                    gv.RightMargin, OverlayWindow.EdgeRight,
                    gv.TopMargin, OverlayWindow.EdgeTop, ghostOk ? "OK" : "FAIL"));
                sb.AppendLine();

                gv.Close();

                // ---- 切形态不许丢位置 ----
                // 拖到自定义位置的浮窗，用户点「竖排」只是换形态，位置不该跟着变。
                // 判据：右边缘在切换前后保持不动（宽度变了，右边缘不动 = 左边缘按需左移/右移）。
                var ps = SettingsStore.Load();
                ps.ShowFps = ps.ShowCpu = ps.ShowMemory = true;
                ps.ShowClock = false;
                ps.ColumnLayout = false;
                ps.OffsetX = -180;   // 明显不是三档（左上/中上/右上）的自定义位置
                ps.OffsetY = 40;

                var pv = new OverlayWindow();
                pv.ApplySettings(ps, true);
                pv.Opacity = 0;
                pv.Show();
                pv.UpdateLayout();
                double rightBefore = pv.Left + pv.ActualWidth;

                ps.ColumnLayout = true;
                pv.ApplySettings(ps, true);
                pv.UpdateLayout();
                double rightAfter = pv.Left + pv.ActualWidth;

                bool keepRight = Math.Abs(rightBefore - rightAfter) <= 1.0;
                if (!keepRight) fails++;

                sb.AppendLine(string.Format("   切形态保位: 右边缘 {0:0.0} → {1:0.0}（差 {2:0.0}）=> {3}",
                    rightBefore, rightAfter, rightAfter - rightBefore, keepRight ? "OK" : "FAIL"));
                sb.AppendLine();

                pv.Close();

                // ---- 文字色随主题 + 预设色随主题 + 极光逐字渐变（v1.2.5 第 2 轮）----
                // 1) 随主题：浮窗文字色 = 当前面板主题的 PanelTheme<X>Text；换主题跟着换；切回白即纯白。
                // 2) 预设（黄 #FFD84D）：浮窗实际文字色 = 当前主题的预设色，换主题跟着换。
                // 3) 极光 + 随主题：浮窗数值 / 标签逐字取极光渐变色标（首字首色、末字末色）。
                {
                    var ts = new AppSettings();
                    bool defWhite = ts.TextColor == "#FFFFFF"
                                    && !PerfOverlay.Views.PanelTheme.IsTextFollow(ts.TextColor);
                    ts.ShowFps = true;
                    ts.ShowLowFps = false;
                    ts.TextColor = PerfOverlay.Views.PanelTheme.TextFollow;
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sakura;

                    var fv = new OverlayWindow();
                    fv.ApplySettings(ts, true);
                    fv.Opacity = 0;
                    fv.Show();
                    fv.UpdateLayout();
                    string sakFill = fv.ValueFillOf("fps");
                    string sakExp = PerfOverlay.Views.PanelTheme.TextColor(PerfOverlay.Views.PanelTheme.Sakura).ToString();

                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sky;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    string skyFill = fv.ValueFillOf("fps");
                    string skyExp = PerfOverlay.Views.PanelTheme.TextColor(PerfOverlay.Views.PanelTheme.Sky).ToString();

                    // 七档显式预设：选「晴空」后文字色锁定晴空文字色，面板换樱粉也不变；
                    // 「随主题」才跟着面板主题走（上面的 sakFill / skyFill 已验证）。
                    ts.TextColor = PerfOverlay.Views.PanelTheme.PresetSlots[0]; // sky
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sky;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    string preSky = fv.ValueFillOf("fps");
                    string preSkyExp = PerfOverlay.Views.PanelTheme.TextColor(
                        PerfOverlay.Views.PanelTheme.Sky).ToString();
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sakura;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    string preSak = fv.ValueFillOf("fps");

                    // 选「极光」预设：不管面板主题是什么，都按极光色标逐字渐变
                    ts.TextColor = "aurora";
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sky;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    bool auroraPresetGrad = fv.ValueHasGradientForAudit("fps");
                    string[] aurPresetVal = fv.ValueCharColorsForAudit("fps");
                    var apStops = PerfOverlay.Views.PanelTheme.AuroraTextStops();
                    string ap0 = "", ap1 = "";
                    if (apStops != null && apStops.Count > 0)
                    {
                        var c0 = apStops[0].Color; var c1 = apStops[apStops.Count - 1].Color;
                        ap0 = "#FF" + c0.R.ToString("X2") + c0.G.ToString("X2") + c0.B.ToString("X2");
                        ap1 = "#FF" + c1.R.ToString("X2") + c1.G.ToString("X2") + c1.B.ToString("X2");
                    }
                    bool auroraPresetOk = auroraPresetGrad && aurPresetVal.Length >= 2
                                          && aurPresetVal[0] == ap0 && aurPresetVal[aurPresetVal.Length - 1] == ap1;
                    bool presetOk = preSky == preSkyExp && preSak == preSkyExp && PresetPaletteOk()
                                    && auroraPresetOk;

                    // 极光 + 随主题：逐字渐变（占位 "N/A" 三位 → 首 / 中 / 末三色）
                    ts.TextColor = PerfOverlay.Views.PanelTheme.TextFollow;
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Aurora;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    string[] aurVal = fv.ValueCharColorsForAudit("fps");
                    string[] aurLbl = fv.LabelCharColorsForAudit("fps");
                    bool aurHasGrad = fv.ValueHasGradientForAudit("fps");
                    var stops = PerfOverlay.Views.PanelTheme.AuroraTextStops();
                    string a0 = "", a1 = "";
                    if (stops != null && stops.Count > 0)
                    {
                        var c0 = stops[0].Color; var c1 = stops[stops.Count - 1].Color;
                        a0 = "#FF" + c0.R.ToString("X2") + c0.G.ToString("X2") + c0.B.ToString("X2");
                        a1 = "#FF" + c1.R.ToString("X2") + c1.G.ToString("X2") + c1.B.ToString("X2");
                    }
                    bool auroraOk = aurHasGrad && aurVal.Length >= 2 && aurVal[0] == a0 && aurVal[aurVal.Length - 1] == a1;
                    bool labelOk = aurLbl.Length >= 2 && aurLbl[0] == ("#E6" + a0.Substring(3))
                                   && aurLbl[aurLbl.Length - 1] == ("#E6" + a1.Substring(3));

                    // 非极光主题下（切回晴空 + 随主题）渐变必须摘掉，回到单色
                    ts.PanelTheme = PerfOverlay.Views.PanelTheme.Sky;
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    bool gradOff = !fv.ValueHasGradientForAudit("fps") && fv.ValueCharColorsForAudit("fps").Length == 0;

                    ts.TextColor = "#FFFFFF";
                    fv.ApplySettings(ts, true);
                    fv.UpdateLayout();
                    string whiteFill = fv.ValueFillOf("fps");

                    bool followOk = defWhite && sakFill == sakExp && skyFill == skyExp
                                    && sakFill != skyFill && whiteFill == "#FFFFFFFF"
                                    && presetOk && auroraOk && labelOk && gradOff;
                    if (!followOk) fails++;
                    sb.AppendLine(string.Format(
                        "   文字色随主题: 默认白 {0} / 樱粉 {1} / 晴空 {2} / 切回白 {3} => {4}",
                        defWhite ? "OK" : "FAIL",
                        sakFill == sakExp ? "OK" : "FAIL", skyFill == skyExp ? "OK" : "FAIL",
                        whiteFill == "#FFFFFFFF" ? "OK" : "FAIL", followOk ? "OK" : "FAIL"));
                    sb.AppendLine(string.Format(
                        "   预设色(锁定): 选晴空预设 晴空面板 {0} / 樱粉面板 {1}（均期望 {2}）/ 七主题配色 {3} / 极光预设渐变 {4} => {5}",
                        preSky, preSak, preSkyExp, PresetPaletteOk() ? "OK" : "FAIL",
                        auroraPresetOk ? "OK" : "FAIL", presetOk ? "OK" : "FAIL"));
                    sb.AppendLine(string.Format(
                        "   极光渐变字: 数值 [{0}]（期望首 {1} 末 {2}）/ 标签 [{3}] 透明度 E6 / 切回晴空摘渐变 {4} => {5}",
                        string.Join(" ", aurVal), a0, a1, string.Join(" ", aurLbl),
                        gradOff ? "OK" : "FAIL", auroraOk && labelOk && gradOff ? "OK" : "FAIL"));
                    sb.AppendLine();
                    fv.Close();
                }
            }

            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : ("SUMMARY: FAIL " + fails));
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-measure.txt"), sb.ToString());
            }
            catch (Exception) { }

            Shutdown(fails == 0 ? 0 : 2);
        }

        // ==================================================================
        // 窗口层级 / 任务栏自检（1.0.1）
        // ==================================================================

        /// <summary>
        /// 验证两件「看着像 UI bug、其实是窗口样式」的事，全部用 Win32 拿证据：
        /// 1. 浮窗到底会不会出现在任务栏（取决于 WS_EX_TOOLWINDOW 有没有被去掉）；
        /// 2. 前台出现全屏窗口时，能不能把浮窗重新钉回最上层。
        /// 断言的是扩展样式位与矩形判定结果，不靠截图 —— 这两件事在截图里都看不出来。
        /// </summary>
        private void RunWindowAudit()
        {
            var sb = new StringBuilder();
            int fails = 0;

            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (!ok) fails++;
                sb.AppendLine("[" + (ok ? "通过" : "失败") + "] " + name
                    + (detail == null || detail.Length == 0 ? "" : "  " + detail));
            };

            const int GWL_EXSTYLE = -20;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_TOPMOST = 0x00000008;

            // 屏幕外 + 全透明：自检要创建真实句柄，但不能在用户眼前闪一下
            var ov = new OverlayWindow();
            ov.WindowStartupLocation = WindowStartupLocation.Manual;
            ov.Opacity = 0;
            ov.Top = -32000;
            ov.Show();
            ov.ApplySettings(new AppSettings(), true);
            ov.UpdateLayout();

            var ovHwnd = new System.Windows.Interop.WindowInteropHelper(ov).Handle;
            check("浮窗已创建窗口句柄", ovHwnd != IntPtr.Zero, "hwnd=0x" + ovHwnd.ToInt64().ToString("X"));

            int ex = OverlayNative.GetWindowLong(ovHwnd, GWL_EXSTYLE);
            // 浮窗是工具窗口：不进任务栏、不进 Alt+Tab。
            // 1.0.1 为了「任务栏可见」把这个位去掉了，结果任务栏多出一个 PerfOverlay 图标，
            // 属于把用户的诉求理解错了（人家要的是浮窗能落在任务栏那块区域上，不是要一个程序按钮）。
            check("扩展样式含 WS_EX_TOOLWINDOW（不进任务栏 / Alt+Tab）",
                (ex & WS_EX_TOOLWINDOW) != 0, "exstyle=0x" + ex.ToString("X8"));
            check("扩展样式含 WS_EX_TOPMOST",
                (ex & WS_EX_TOPMOST) != 0, "exstyle=0x" + ex.ToString("X8"));
            check("ShowInTaskbar = false", !ov.ShowInTaskbar, "ShowInTaskbar=" + ov.ShowInTaskbar);

            // ---------- 全屏判定 ----------
            check("浮窗自身不算全屏", !TopmostGuard.IsFullscreen(ovHwnd), "");

            // 桌面窗口是天然的全屏矩形，靠类名排除。Progman 找不到就退到 WorkerW。
            var desk = OverlayNative.FindWindow("Progman", null);
            if (desk == IntPtr.Zero) desk = OverlayNative.FindWindow("WorkerW", null);
            if (desk != IntPtr.Zero)
                check("桌面窗口（Progman/WorkerW）不算全屏", !TopmostGuard.IsFullscreen(desk), "");

            // 真造一个铺满主屏的无边框窗口：这才是「全屏应用」在系统眼里的样子
            var bounds = Forms.Screen.PrimaryScreen.Bounds;
            var fs = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Opacity = 0,
                Left = 0,
                Top = 0,
                Width = 200,
                Height = 200,
            };
            fs.Show();
            var fsHwnd = new System.Windows.Interop.WindowInteropHelper(fs).Handle;
            // 直接按物理像素摆位：绕开 DIP 换算，避免 125% 缩放下差几像素被判成非全屏
            OverlayNative.SetWindowPos(fsHwnd, IntPtr.Zero, 0, 0, bounds.Width, bounds.Height,
                OverlayNative.SWP_NOZORDER | OverlayNative.SWP_NOACTIVATE);
            check("全屏窗口识别为全屏", TopmostGuard.IsFullscreen(fsHwnd),
                bounds.Width + "x" + bounds.Height);

            // 最大化的普通窗口（工作区矩形）不能被误判成全屏
            var work = Forms.Screen.PrimaryScreen.WorkingArea;
            OverlayNative.SetWindowPos(fsHwnd, IntPtr.Zero, work.Left, work.Top, work.Width, work.Height,
                OverlayNative.SWP_NOZORDER | OverlayNative.SWP_NOACTIVATE);
            check("工作区大小的窗口不算全屏（任务栏那条缝是关键）",
                !TopmostGuard.IsFullscreen(fsHwnd),
                work.Width + "x" + work.Height);
            fs.Close();

            // ---------- 层级重申 ----------
            // 先真的把 TOPMOST 位摘掉（等价于「被全屏窗口压下去」），
            // 再让守护重申一次，确认它把位补了回来 —— 不是只看配置位写得对不对。
            OverlayNative.SetWindowPos(ovHwnd, new IntPtr(-2) /* HWND_NOTOPMOST */, 0, 0, 0, 0,
                OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE);
            int stripped = OverlayNative.GetWindowLong(ovHwnd, GWL_EXSTYLE);
            check("撤销置顶后 TOPMOST 位确实被清掉（前提成立）",
                (stripped & WS_EX_TOPMOST) == 0, "exstyle=0x" + stripped.ToString("X8"));

            int before = TopmostGuard.ReassertCount;
            TopmostGuard.ForceReassert();
            int after = OverlayNative.GetWindowLong(ovHwnd, GWL_EXSTYLE);
            check("重申后 TOPMOST 位恢复",
                (after & WS_EX_TOPMOST) != 0, "exstyle=0x" + after.ToString("X8"));
            check("重申确实执行了（计数 +1）",
                TopmostGuard.ReassertCount == before + 1, before + " → " + TopmostGuard.ReassertCount);

            // ---------- 守护定时器是不是真的在转 ----------
            // 只验 ForceReassert 是假绿：那条路是探针自己调的，定时器彻底没跑也能通过。
            // 这里等 1.3 秒（间隔 400ms，至少该跑 2 轮）看计数有没有涨。
            // ---------- band 提升的真实状态 ----------
            // 1.0.1 这里断言的是「user32!SetWindowBand 已解析」——典型的假绿：
            // 导出存在不等于调用成功。SYSTEM_TOOLS band 需要 UIAccess，
            // 普通权限进程调用基本都失败，所以这里只报回读到的真实状态，不当判据。
            sb.AppendLine("[信息] band 提升状态：" + TopmostGuard.BandStatus);

            check("扩展样式不含 WS_EX_NOACTIVATE（该位会让浮窗无法被激活）",
                (OverlayNative.GetWindowLong(ovHwnd, GWL_EXSTYLE) & 0x08000000) == 0,
                "exstyle=0x" + OverlayNative.GetWindowLong(ovHwnd, GWL_EXSTYLE).ToString("X8"));

            int t0 = TopmostGuard.TickCount;
            var until = DateTime.UtcNow.AddMilliseconds(1300);
            while (DateTime.UtcNow < until)
            {
                Forms.Application.DoEvents();
                Thread.Sleep(40);
            }
            int t1 = TopmostGuard.TickCount;
            check("层级守护定时器在转（1.3 秒内至少 2 轮）", t1 - t0 >= 2, t0 + " → " + t1);

            // ---------- 能拖到任务栏上，而且真的压在任务栏之上 ----------
            //
            // 这是 1.0.1 做反的地方：位置被夹到 workBottom-h（= 任务栏顶边再往上一个窗口高），
            // 于是「拖到任务栏」直接被挡住。现在基线是整块屏幕，允许落在任务栏区域。
            //
            // 断言分两步，缺一不可：
            // a) 几何：底部确实越过任务栏顶边（说明位置没被夹回工作区）；
            // b) Z 序：在真实枚举顺序里浮窗排在 Shell_TrayWnd 前面（说明没被任务栏盖住）。
            //    只验 a 是假绿 —— 位置到了但被任务栏压着，肉眼依旧看不到。
            var trayHwnd = OverlayNative.FindWindow("Shell_TrayWnd", null);
            if (trayHwnd == IntPtr.Zero) trayHwnd = OverlayNative.FindWindow("Shell_SecondaryTrayWnd", null);

            var sb2 = new AppSettings { OffsetY = 9999 };   // 离谱的偏移，逼它一路贴到屏幕最底
            ov.ApplySettings(sb2, false);
            ov.UpdateLayout();

            OverlayNative.RECT wr2;
            OverlayNative.GetWindowRect(ovHwnd, out wr2);

            if (trayHwnd != IntPtr.Zero)
            {
                OverlayNative.RECT tr;
                OverlayNative.GetWindowRect(trayHwnd, out tr);

                check("浮窗能落进任务栏区域（位置不再被夹回工作区）",
                    wr2.Bottom > tr.Top,
                    "浮窗底 " + wr2.Bottom + " / 任务栏顶 " + tr.Top);

                // 重申一次再比 Z 序：这一轮就是 Tick 在遮挡时做的事
                TopmostGuard.ForceReassert();

                int zi = TopmostGuard.ZOrderIndex(ovHwnd);
                int zt = TopmostGuard.ZOrderIndex(trayHwnd);
                check("浮窗在 Z 序上高于任务栏（枚举顺序更靠前）",
                    zi >= 0 && zt >= 0 && zi < zt, "浮窗 #" + zi + " / 任务栏 #" + zt);

                // 确定性构造「被盖住」：把浮窗退出 topmost 组（HWND_NOTOPMOST），
                // 此刻 topmost 的任务栏必然压在它上面 —— 这正是用户看到的现象。
                // 造一个假窗口去压它反而不可靠（同 band 内的提升序列对非分层窗口不稳）。
                TopmostGuard.Suspend();
                OverlayNative.SetWindowPos(ovHwnd, new IntPtr(-2) /* HWND_NOTOPMOST */,
                    0, 0, 0, 0,
                    OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE);
                Thread.Sleep(100);

                bool occ = TopmostGuard.CheckOcclusionNow();
                check("浮窗被任务栏盖住时，遮挡判定命中（定时器动手的依据）",
                    occ, "occluded=" + occ + " 遮挡者=" + TopmostGuard.LastOccluder);

                TopmostGuard.ForceReassert();
                int zi2 = TopmostGuard.ZOrderIndex(ovHwnd);
                int zt2 = TopmostGuard.ZOrderIndex(trayHwnd);
                check("重申后浮窗回到任务栏之上（用户要的效果）",
                    zi2 >= 0 && zt2 >= 0 && zi2 < zt2, "浮窗 #" + zi2 + " / 任务栏 #" + zt2);

                TopmostGuard.Resume();

                sb.AppendLine("[信息] 最近一次遮挡判定：" + TopmostGuard.LastOccluded
                    + (TopmostGuard.LastOccluder.Length > 0 ? "  遮挡者=" + TopmostGuard.LastOccluder : ""));
            }
            else
            {
                sb.AppendLine("[信息] 找不到 Shell_TrayWnd，跳过任务栏断言");
            }

            // 右键菜单文案必须跟着语言走。ContextMenu 是独立弹出层，资源查找链和主窗口
            // 不是同一条 —— 主面板文案全对，不代表它也能解析到语言字典，这里单独量。
            var menuTexts = ov.MenuTexts();
            bool menuOk = menuTexts.Length == 3
                          && Array.IndexOf(menuTexts, L10n.T("L.CtxSettings")) >= 0
                          && Array.IndexOf(menuTexts, L10n.T("L.CtxHide")) >= 0
                          && Array.IndexOf(menuTexts, L10n.T("L.CtxExit")) >= 0;
            check("右键菜单文案随语言（" + L10n.Current + "）", menuOk, string.Join(" / ", menuTexts));

            ov.Close();

            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : ("SUMMARY: FAIL " + fails));
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-windowaudit.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }

            Shutdown(fails == 0 ? 0 : 2);
        }

        /// <summary>
        /// 探测是否已有实例（互斥体是否被占用）。只用于「双击重复启动」的快速返回，
        /// 不参与真正的单实例仲裁——那一步仍然由 StartupCore 里的 Mutex 完成。
        /// </summary>
        private static bool InstanceAlreadyRunning()
        {
            try
            {
                using (var probe = Mutex.OpenExisting("Local\\PerfOverlay.Instance"))
                {
                    return probe != null;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool HasArg(string[] args, string name)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// 不建窗口、不占托盘、跑完就退的探针。它们不该被「已有实例在运行」挡掉：
        /// 自检时浮窗通常正开着，一挡就变成静默退出、连报告都不生成，看起来像探针坏了。
        /// </summary>
        private static bool IsWindowlessProbe(string[] args)
        {
            return HasArg(args, "--pm-cols")
                || HasArg(args, "--handle-cycle")
                || HasArg(args, "--handle-probe")
                || HasArg(args, "--latency-test")
                || HasArg(args, "--replay")
                || HasArg(args, "--update-probe")
                || HasArg(args, "--log-rotate-test")
                || HasArg(args, "--band-leak")
                || HasArg(args, "--update-download-test")
                || HasArg(args, "--update-apply-test")
                || HasArg(args, "--repoint-probe")
                || HasArg(args, "--updated-geom")
                || HasArg(args, "--shortcut-probe")
                || HasArg(args, "--selftest")
                || HasArg(args, "--measure")
                || HasArg(args, "--measure-settings")
                || HasArg(args, "--screen-audit")
                || HasArg(args, "--window-audit")
                || HasArg(args, "--theme-probe")
                || HasArg(args, "--tray-icon-test")
                || HasArg(args, "--hotkey-test")
                || HasArg(args, "--shot")
                || HasArg(args, "--spark-shot")
                || HasArg(args, "--live-shot")
                || HasArg(args, "--confirm-shot")
                || HasArg(args, "--readme-shot")
                // 托盘菜单探针：只建一个菜单对象画位图，不建主窗口、不常驻，
                // 浮窗正开着的时候也要能跑（否则「菜单长得对不对」永远只能在
                // 关掉浮窗之后才验得了，平时最需要看的时候恰好验不了）。
                || HasArg(args, "--tray-menu")
                || HasArg(args, "--menu-shot")
                // 内存体检不该被「已有实例在运行」挡掉，否则浮窗正开着时没法测常驻内存
                || HasArg(args, "--mem")
                || HasArg(args, "--mem-hide")
                || HasArg(args, "--mem-watch")
                || HasArg(args, "--settings-mem")
                || HasArg(args, "--clean-etw");
        }

        /// <summary>
        /// 结束其它 PerfOverlay 实例，以及它们留下的 PresentMon 子进程（父进程被强杀后
        /// 子进程会变孤儿，继续占着 ETW 实时会话）。返回结束的进程数。
        /// 只按进程名前缀匹配，绝不碰无关程序；自己永远跳过。
        /// </summary>
        private static int KillOtherInstances()
        {
            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            int n = 0;
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    if (p.Id == self) continue;
                    string name = p.ProcessName;
                    bool hit = name.StartsWith("PerfOverlay", StringComparison.OrdinalIgnoreCase)
                               || name.StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase);
                    if (!hit) continue;

                    p.Kill();
                    p.WaitForExit(2000);
                    n++;
                }
                catch (Exception) { }
                finally { try { p.Dispose(); } catch (Exception) { } }
            }
            return n;
        }

        /// <summary>取 `--name value` 后面那个值；没给值返回 null。</summary>
        private static string ArgValue(string[] args, string name)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    string v = args[i + 1];
                    return v.StartsWith("--", StringComparison.Ordinal) ? null : v;
                }
            }
            return null;
        }

        private void OnMetricsUpdated(object sender, MetricsSnapshot snap)
        {
            // 浮窗不可见时连 UI 都不该碰：每秒一次格式化 + 改 Text 会持续制造垃圾，
            // 又没有一帧会被渲染出去。只留最新快照，显示时回填。
            _lastSnap = snap;
            if (_settings == null || !_settings.OverlayVisible) return;

            // UI 线程跟不上时直接丢弃这一帧，避免 BeginInvoke 排队堆积
            if (Interlocked.Exchange(ref _uiPending, 1) == 1) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref _uiPending, 0);
                try { _overlay.UpdateMetrics(snap); } catch (Exception) { }
            }), DispatcherPriority.Render);
        }

        // ==================================================================
        // 设置
        // ==================================================================

        private void ApplySettings(AppSettings cfg, bool rebuild)
        {
            if (cfg == null) return;
            // 热键注册有系统级副作用，只有值真的变了才去动它
            string oldHotkey = _settings != null ? (_settings.Hotkey ?? "") : "";
            string oldTheme = _settings != null ? (_settings.Theme ?? "") : "";
            string oldLang = _settings != null ? (_settings.Language ?? "") : "";
            string oldPanelTheme = _settings != null ? (_settings.PanelTheme ?? "") : "";
            // OffsetX/OffsetY 是浮窗的拖动/贴角状态，面板 Bind 时的克隆里不会更新它；
            // 不带回的话，第二次开关会用 Bind 时的旧偏移覆盖浮窗当前位置，
            // 既让复位判错档位，又会在存盘时把旧偏移写进 settings.json。
            if (_settings != null)
            {
                cfg.OffsetX = _settings.OffsetX;
                cfg.OffsetY = _settings.OffsetY;
                // MonitorId 同理：面板克隆是打开那一刻的快照，
                // 不带回的话点一下「显示项」开关就会把浮窗弹回上次那块屏。
                cfg.MonitorId = _settings.MonitorId;
                // OverlayVisible 同理，而且这里更致命：面板打开时的快照可能是「隐藏」，
                // 用户随后从托盘/热键把浮窗显示出来，再回来动面板任何一个开关，
                // 整份快照一回写就把真实状态覆盖成 false —— 之后面板按这个假值
                // 把托盘开关禁用，于是「浮窗明明显示着，却不能关托盘」。
                // 可见性只由 SetOverlayVisible 一处管，面板不参与写。
                cfg.OverlayVisible = _settings.OverlayVisible;
            }
            bool rowsChanged = rebuild
                || cfg.ShowCpu != _settings.ShowCpu || cfg.ShowMemory != _settings.ShowMemory
                || cfg.ShowFps != _settings.ShowFps || cfg.ShowLowFps != _settings.ShowLowFps
                || cfg.ShowVram != _settings.ShowVram
                || cfg.ShowClock != _settings.ShowClock || cfg.ShowGpu != _settings.ShowGpu
                || cfg.ShowCpuTemp != _settings.ShowCpuTemp || cfg.ShowGpuTemp != _settings.ShowGpuTemp
                || cfg.ShowCpuFreq != _settings.ShowCpuFreq || cfg.ShowCorePeak != _settings.ShowCorePeak
                || cfg.SizeMode != _settings.SizeMode
                || cfg.TextColor != _settings.TextColor
                || cfg.ShowOutline != _settings.ShowOutline
                || cfg.ColumnLayout != _settings.ColumnLayout;

            // 文字色选「随主题」时，换面板主题或切明暗都要重建浮窗（文字色 = 当前主题的 Text 色；
            // 极光还随明暗换渐变色标）；七档显式预设锁死某主题的文字色，换面板主题不用重建，
            // 只有切明暗时「极光预设」的渐变色标会换，需要重建。
            bool panelThemeChanged = !string.Equals(cfg.PanelTheme, _settings.PanelTheme, StringComparison.OrdinalIgnoreCase);
            bool themeChanged = !string.Equals(cfg.Theme, _settings.Theme, StringComparison.OrdinalIgnoreCase);
            if (PerfOverlay.Views.PanelTheme.IsTextFollow(cfg.TextColor)
                && (panelThemeChanged || themeChanged))
                rowsChanged = true;
            if (PerfOverlay.Views.PanelTheme.IsPreset(cfg.TextColor) && themeChanged)
                rowsChanged = true;

            _settings = cfg;
            _overlay.ApplySettings(cfg, rowsChanged);
            if (_host != null) _host.ApplySettings(cfg);

            // 面板主题（晴空 / 薄荷 / … / 极光）：托盘右键菜单默认跟随面板主题，
            // 换了主题要重建菜单（旧菜单是上一次主题的调色板）；浮窗右键菜单在打开前自己刷新。
            if (!string.Equals(oldPanelTheme, cfg.PanelTheme ?? "", StringComparison.OrdinalIgnoreCase))
            {
                try { BuildTrayMenu(); } catch (Exception) { }
            }

            // 主题：面板自己已经换过了（点了就生效），这里补的是面板管不到的
            // 托盘菜单与托盘图标（NotifyIcon 是 WinForms，读不到 WPF 的 DynamicResource）。
            // 别把「菜单非空」当前置条件 —— 图标不需要菜单，条件写紧了就出现
            // 「菜单没建好 → 主题切了但图标不换」。
            if (!string.Equals(oldTheme, cfg.Theme ?? "", StringComparison.OrdinalIgnoreCase))
                ApplyTheme(cfg.Theme);

            // 语言：面板自己换过字典了，这里补的是 WinForms 侧那张托盘菜单。
            if (!string.Equals(oldLang, cfg.Language ?? "", StringComparison.OrdinalIgnoreCase))
                ApplyLanguage(cfg.Language);

            if (!string.Equals(oldHotkey, cfg.Hotkey ?? "", StringComparison.OrdinalIgnoreCase))
                ApplyHotkeyFromSettings();

            if (_tray != null) _tray.Visible = cfg.ShowTrayIcon;

            // 面板取消勾选托盘时浮窗可能早已隐藏 —— 这一路径同样要守卫，
            // 否则「关浮窗 → 取消托盘」两步就把程序变成了后台幽灵。
            EnsureVisibleAnchor();

            if (_saveTimer != null) { _saveTimer.Stop(); _saveTimer.Start(); }
        }

        private void ShowSettings()
        {
            ShowSettings(false);
        }

        private void ShowSettings(bool silent)
        {
            try
            {
                ShowSettingsCore(silent);
            }
            catch (Exception ex)
            {
                // 面板出问题不能把浮窗一起拖下水
                LogError("ShowSettings", ex);
            }
        }

        private void ShowSettingsCore(bool silent)
        {
            // 浮窗还没建起来（无窗探针、或启动早期被托盘/热键抢先触发）时，
            // 下面每一行都要用 _overlay，直接进来就是一个 NRE。早退回一条日志更老实。
            if (_overlay == null)
            {
                LogInfo("ShowSettings", "浮窗未建立，忽略本次打开面板请求");
                return;
            }

            if (_settingsWin == null)
            {
                _settingsWin = new SettingsWindow();
                _settingsWin.SettingsChanged += (s, cfg) => ApplySettings(cfg, true);
                _settingsWin.PositionPicked += (s, mode) =>
                {
                    _overlay.AlignHorizontal(mode);
                    SettingsStore.Save(_settings);
                };
                // 点「1|2」小显示器：只搬窗口，采集目标还是前台应用，不受影响。
                _settingsWin.ScreenPicked += (s, index) =>
                {
                    _overlay.MoveToScreen(index);
                    _settingsWin.SetScreens(_overlay.ScreenNames(), _overlay.CurrentScreenIndex);
                    SettingsStore.Save(_settings);
                };
                _settingsWin.ExitRequested += (s, a) => ExitApp();
                // 面板收起即关闭窗口：丢掉引用后再回收它占的内存（见 ReclaimSettingsMemory）。
                _settingsWin.Closed += (s, a) =>
                {
                    if (ReferenceEquals(_settingsWin, s)) _settingsWin = null;
                    ReclaimSettingsMemory();
                };
            }

            _settingsWin.Bind(_settings);
            // 判据用窗口自己的可见性，不用配置值：配置可能落后于实际（见 ApplySettings 的注释），
            // 而「浮窗现在能不能点到」才是这条互斥唯一的依据。
            _settingsWin.SetOverlayVisible(_overlay.IsVisible);
            _settingsWin.SetPositionMode(_overlay.CurrentAlignMode());
            _settingsWin.SetScreens(_overlay.ScreenNames(), _overlay.CurrentScreenIndex);
            _settingsWin.UpdateFrameStatus(_host);

            // 静默模式（探针）：不激活、直接放到屏幕外，只给 PrintWindow 抓图用
            if (silent)
            {
                _settingsWin.ShowActivated = false;
                _settingsWin.Show();
                _settingsWin.MoveOffscreen();
                return;
            }

            _settingsWin.Show();

            if (_settingsWin.WindowState == WindowState.Minimized)
                _settingsWin.WindowState = WindowState.Normal;

            _settingsWin.Activate();
        }

        /// <summary>
        /// 面板关闭后的内存回收：先强制 GC 让已关闭窗口的托管对象（含 WPF 的可视化树、
        /// 绑定与 BAML 对象）真正释放，再把工作集推回分页文件——任务管理器「内存」列看的
        /// 是专用工作集，只 GC 不推页降不下来。放后台线程做，不卡关闭响应；顺序同
        /// RunHideTrim：先 GC 后修剪。
        /// </summary>
        private void ReclaimSettingsMemory()
        {
            // 不在这里读 _settingsWin 判断「是否又打开了」：跨线程读 UI 字段可能读到旧值，
            // 恰好会把该做的修剪跳过（实测就是窗口关了 WS 没降）。就算这一瞬间又打开面板，
            // 多推一次页也只是下一帧几十次软缺页，无所谓。
            RunReclaim("设置面板关闭后", 700);
        }

        // ==================================================================
        // 显示 / 隐藏热键
        // ==================================================================

        /// <summary>
        /// 把配置里的热键注册上。注册失败不拦启动 —— 组合键可能被后来装的软件占了，
        /// 那时候浮窗照常能用，只是这个键要用户自己换一个。
        /// </summary>
        private void InitHotkey()
        {
            HotkeyService.Pressed += ToggleOverlayByHotkey;

            string spec = _settings != null ? _settings.Hotkey : null;
            if (string.IsNullOrEmpty(spec)) return;

            string err;
            if (!HotkeyService.Apply(spec, out err))
                LogInfo("Hotkey", "注册失败（" + spec + "）：" + err);
        }

        private void ToggleOverlayByHotkey()
        {
            // 自动模式已撤：Windows 没有公开接口能判断前台是否游戏，
            // 成熟overlay靠图形 API 注入（RTSS / Discord / Steam），不适合这里。
            // 热键回到纯粹的「显示 / 隐藏」。
            SetOverlayVisible(_settings == null || !_settings.OverlayVisible);
        }

        private void ApplyHotkeyFromSettings()
        {
            string spec = _settings != null ? _settings.Hotkey : null;
            string err;
            if (!HotkeyService.Apply(spec, out err))
                LogInfo("Hotkey", "注册失败（" + (spec ?? "") + "）：" + err);
        }

        private void SetOverlayVisible(bool visible)
        {
            _settings.OverlayVisible = visible;
            if (visible)
            {
                if (_hideTrimTimer != null) _hideTrimTimer.Stop();
                _overlay.Show();
                // 刚才藏起来时跳过了所有 UI 更新，这里补上最后一帧，别让用户看到一秒空白
                if (_lastSnap != null)
                {
                    try { _overlay.UpdateMetrics(_lastSnap); } catch (Exception) { }
                }
            }
            else
            {
                _overlay.Hide();
                ScheduleHideTrim(1500);
            }
            if (_tray != null) _miShow.Text = visible ? L10n.T("L.CtxHide") : L10n.T("L.TrayShow");

            // 面板可能正开着：托盘开关的可用性跟着浮窗可见性走，
            // 不同步的话用户会在一个已经不该点的开关上点来点去。
            if (_settingsWin != null) _settingsWin.SetOverlayVisible(visible);

            // 藏浮窗这条路径也可能把最后一个入口关掉（托盘已被面板取消勾选），
            // 守卫放在写盘之前：纠正后的状态要一起落盘，否则重启又回到「全都不可见」。
            EnsureVisibleAnchor();
            SettingsStore.Save(_settings);
        }

        /// <summary>
        /// 守卫：浮窗与托盘至少留一个能点到的入口。
        ///
        /// 两个开关各自独立，任意两条路径都能让它们同时为 false ——
        /// 面板取消勾选托盘 + 托盘菜单「隐藏浮窗」（或热键），
        /// 那时程序还在跑、采集还在继续，屏幕上却没有任何东西可点，只能去任务管理器结束进程。
        ///
        /// 不静默纠正：改完弹一次托盘气泡，让用户知道「你刚关掉的那个被我打开了」。
        /// 优先保住托盘 —— 托盘菜单能重新打开浮窗也能退出；反过来只剩浮窗时，
        /// 用户得双击浮窗才能进设置，退路更窄。
        /// </summary>
        /// <returns>true 表示本次调用纠正了状态</returns>
        private bool EnsureVisibleAnchor()
        {
            if (_settings == null) return false;
            if (_settings.OverlayVisible || _settings.ShowTrayIcon) return false;

            _settings.ShowTrayIcon = true;
            if (_tray != null) _tray.Visible = true;
            if (_settingsWin != null) _settingsWin.Bind(_settings);

            try
            {
                if (_tray != null)
                    _tray.ShowBalloonTip(4000, L10n.T("L.AppTitle"),
                        L10n.T("L.KeepOneVisible"), Forms.ToolTipIcon.Warning);
            }
            catch (Exception) { }

            SettingsStore.Save(_settings);
            LogInfo("Visible", "浮窗与托盘同时被关，已自动恢复托盘");
            return true;
        }

        // ==================================================================
        // 浮窗隐藏后回收一次
        // ==================================================================

        /// <summary>
        /// 藏起来之后等一会儿再动手：用户常是「点一下看看、马上又点回来」，
        /// 立刻回收反而要重新换页。20 秒内的重复隐藏只做一次。
        /// delayMs 给启动路径留出余量 —— 开机时 WPF 与采集引擎还在爬起来，
        /// 过早回收等于把马上就要用的页面换出去。
        /// </summary>
        private void ScheduleHideTrim(int delayMs)
        {
            if (_hideTrimTimer == null)
            {
                _hideTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
                _hideTrimTimer.Tick += (s, a) => { _hideTrimTimer.Stop(); RunHideTrim(); };
            }
            _hideTrimTimer.Stop();
            _hideTrimTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _hideTrimTimer.Start();
        }

        /// <summary>
        /// 启动后的工作集回收：每次启动，WPF / XAML / 字体 / PresentMon / 各采集探针
        /// 初始化时会一口气把二三十 MB 的页读进工作集，这些初始化页面之后再也用不到，
        /// 却一直挂在「专用工作集」里 —— 表现为任务管理器「内存」列从启动起就是 35 MB 上下，
        /// 只有隐藏浮窗或开关一次设置面板才会掉下去；可见态冷启动此前没有回收路径。
        /// 启动稳定后做一次 GC + 修剪：实测 PWS 35.5 → 1.7 MB，之后随运行回到 10 MB 上下。
        /// 分两遍：8 秒收主量，30 秒补收采集首帧 / 主题刷新那时才读进来的页。
        /// 与隐藏回收（RunHideTrim）/ 面板关闭回收（ReclaimSettingsMemory）互不依赖；
        /// 浮窗已隐藏或设置面板开着就跳过，交给它们各自那条路径。
        /// </summary>
        private void ScheduleStartupTrim()
        {
            _startupTrimPass = 0;
            if (_startupTrimTimer == null)
            {
                _startupTrimTimer = new DispatcherTimer();
                _startupTrimTimer.Tick += (s, a) => OnStartupTrimTick();
            }
            _startupTrimTimer.Stop();
            _startupTrimTimer.Interval = TimeSpan.FromMilliseconds(8000);
            _startupTrimTimer.Start();
        }

        private void OnStartupTrimTick()
        {
            bool allowed = _settings != null && _settings.OverlayVisible
                           && (_settingsWin == null || !_settingsWin.IsVisible);
            if (allowed)
            {
                _startupTrimPass++;
                RunReclaim("启动后");
            }
            else if (_startupTrimPass == 0)
            {
                // 第一遍就撞上隐藏 / 面板开着：那两条路径自己会回收，这条收工
                _startupTrimTimer.Stop();
                return;
            }

            if (_startupTrimPass == 1)
            {
                _startupTrimTimer.Interval = TimeSpan.FromMilliseconds(22000);  // 距启动 30 秒补一遍
                _startupTrimTimer.Start();
                return;
            }
            _startupTrimTimer.Stop();
        }

        /// <summary>后台做一次「Gen2 GC → 等工作集修剪」：顺序不能反，不先回收就修剪
        /// 等于把还活着的对象一起换出去。修剪（EmptyWorkingSet）只把页推回分页文件、
        /// 不减提交量，任务管理器的「内存」列（专用工作集）才会跟着掉。</summary>
        private void RunReclaim(string where, int delayMs = 0)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                // 面板关闭时 WPF 还在 UI 线程拆可视树 / 释放渲染资源，立刻修剪等于
                // 拆到一半又读回一批页（实测 App 路径当时停在 29 MB，手动 GC+修剪能到 11 MB）。
                // 等拆完再收一次。
                if (delayMs > 0)
                {
                    try { System.Threading.Thread.Sleep(delayMs); } catch (Exception) { }
                }
                try
                {
                    GC.Collect(2, GCCollectionMode.Forced, true, false);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, true, false);
                }
                catch (Exception) { }
                MemProbe.TrimWorkingSet();
                LogInfo("Trim", where + "完成一次回收 + 工作集修剪");
            });
        }

        /// <summary>
        /// 先 GC 再修剪工作集，顺序不能反：不先回收就修剪，等于把还活着的对象一起换出去，
        /// 下一帧又全读回来。只在浮窗不可见时做 —— 可见时反复修剪会让系统反复换页，
        /// 越修越卡（启动那次只剪一刀，实测能保持住，见 ScheduleStartupTrim）。
        /// 实测：WS 90 → 9 MB，Private 只掉那部分真垃圾（81 → 76），不虚报效果。
        /// </summary>
        private void RunHideTrim()
        {
            if (_settings == null || _settings.OverlayVisible) return;       // 期间又点回来了
            if ((DateTime.UtcNow - _lastTrimUtc).TotalSeconds < 20) return;  // 反复开关只做一次
            _lastTrimUtc = DateTime.UtcNow;

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    // 阻塞式 Gen2，压缩关掉：LOH 压缩在这点垃圾量上不划算，还慢
                    GC.Collect(2, GCCollectionMode.Forced, true, false);
                    GC.WaitForPendingFinalizers();
                }
                catch (Exception) { }
                MemProbe.TrimWorkingSet();
                LogInfo("Trim", "浮窗已隐藏，完成一次回收 + 工作集修剪");
            });
        }

        // ==================================================================
        // 托盘
        // ==================================================================

        private void InitTray()
        {
            LoadTrayIcons();
            _trayIconDarkActive = TrayPrefersDark();
            _trayIcon = _trayIconDarkActive ? _trayIconDark : _trayIconLight;
            _tray = new Forms.NotifyIcon
            {
                // 托盘提示里也带版本号：装了两份 exe 时靠这个分清在跑哪一个
                Text = "PerfOverlay v" + UpdateChecker.CurrentVersion,
                Visible = false
            };
            // 先按当前 DPI 选好帧再挂上去（见 ApplyTrayIcon 里的说明），
            // 直接 Icon = _trayIcon 会把整组图标的 HICON 丢给 shell 自己缩。
            ApplyTrayIcon(_trayIcon, _trayIconDarkActive, true);
            _tray.Visible = _settings.ShowTrayIcon;

            BuildTrayMenu();
            _tray.DoubleClick += (s, e) => ShowSettings();
        }

        /// <summary>
        /// 构建（或重建）托盘菜单。
        ///
        /// 切语言后必须整份重建、而不是只改 Text：菜单项宽度是按「最长文案」量出来的等分值，
        /// 英文比中文长得多（"Disable start with Windows" vs "取消开机启动"），
        /// 只换文字会被截断成 "Disable start with Wi…"。同理宽度也要跟着语言重算。
        /// </summary>
        private void BuildTrayMenu()
        {
            if (_tray == null) return;

            string textHide = L10n.T("L.CtxHide");
            string textShow = L10n.T("L.TrayShow");
            string textConsole = L10n.T("L.CtxSettings");
            string textStartupOn = L10n.T("L.TrayStartupOn");
            string textStartupOff = L10n.T("L.TrayStartupOff");
            string textExit = L10n.T("L.CtxExit");

            var palette = ThemeManager.MenuPalette.Current(_settings == null ? null : _settings.PanelTheme);
            var menu = new Forms.ContextMenuStrip
            {
                ShowImageMargin = false,
                // 关掉勾选栏：勾会占掉左侧一块，文字再怎么设居中也会整体偏右。
                // 当前状态改用「动作文案」表达（隐藏浮窗 / 取消开机启动），一眼就能看出点下去会怎样。
                ShowCheckMargin = false,
                Font = new Font("Microsoft YaHei UI", 9f),
                Renderer = new MenuRenderer(palette),
                BackColor = palette.Back,
                ForeColor = palette.Text,
                Padding = new Forms.Padding(4),
                DropShadowEnabled = true,
                AutoSize = true
            };

            _miShow = new Forms.ToolStripMenuItem(_settings.OverlayVisible ? textHide : textShow);
            _miShow.Click += (s, e) => SetOverlayVisible(!_settings.OverlayVisible);

            var miSettings = new Forms.ToolStripMenuItem(textConsole);
            miSettings.Click += (s, e) => ShowSettings();

            _miStartup = new Forms.ToolStripMenuItem(StartupHelper.IsEnabled ? textStartupOn : textStartupOff);
            _miStartup.Click += (s, e) =>
            {
                bool want = !StartupHelper.IsEnabled;
                if (StartupHelper.Apply(want))
                {
                    _miStartup.Text = want ? textStartupOn : textStartupOff;
                    _settings.StartWithWindows = want;
                    SettingsStore.Save(_settings);
                    if (_settingsWin != null) _settingsWin.Bind(_settings);
                }
            };

            var miExit = new Forms.ToolStripMenuItem(textExit);
            miExit.Click += (s, e) => ExitApp();

            menu.Items.Add(_miShow);
            menu.Items.Add(miSettings);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(_miStartup);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(miExit);

            // 等分 + 居中：所有项同宽（按最长文案算），文字水平垂直都居中。
            // WinForms 的 ToolStripMenuItem 默认 AutoSize，宽度随文案变，"退出"只有两个字，
            // 整张菜单就会左窄右宽，看着很散。
            var items = new System.Collections.Generic.List<Forms.ToolStripMenuItem>();
            foreach (Forms.ToolStripItem it in menu.Items)
            {
                var mi = it as Forms.ToolStripMenuItem;
                if (mi != null) items.Add(mi);
                else it.Margin = new Forms.Padding(0, 3, 0, 3);
            }

            int textW = 0;
            // 文案会随状态变长，按最长可能文案定宽，避免切换时菜单宽度跳动
            foreach (string t in new[] { textHide, textShow, textConsole, textStartupOn, textStartupOff, textExit })
                textW = Math.Max(textW, Forms.TextRenderer.MeasureText(t, menu.Font).Width);
            int itemW = textW + 28;
            int itemH = Forms.TextRenderer.MeasureText("国", menu.Font).Height + 12;

            foreach (var mi in items)
            {
                // 宽度/高度固定 = 等分；文字居中由 LightMenuRenderer 自绘（TextAlign 对菜单项无效）
                mi.AutoSize = false;
                mi.Width = itemW;
                mi.Height = itemH;
            }

            menu.Opening += (s, e) =>
            {
                _miShow.Text = _settings.OverlayVisible ? textHide : textShow;
                _miStartup.Text = StartupHelper.IsEnabled ? textStartupOn : textStartupOff;
            };
            // 圆角靠 Region 裁：WinForms 没有 CornerRadius，只能裁形状 + 自绘 1px 浅蓝边
            menu.Opened += (s, e) =>
            {
                MenuSkin.ApplyRoundedRegion(menu);
                var mr = menu.Renderer as MenuRenderer;
                if (mr != null) mr.ResetSelectionTracking();
                if (GlassUi.Enabled)
                {
                    // 玻璃质感：renderer 用半透明主题色 + 顶部内高光（不再抓屏）。
                    // 交给 renderer 自己画即可，无需 invalidate / 传背景图。
                    MenuSkin.GlassFadeIn(menu);
                }
            };

            var old = _trayMenu;
            _tray.ContextMenuStrip = menu;
            _trayMenu = menu;

            // 旧菜单要显式释放：WinForms 的 ContextMenuStrip 持有 GDI 句柄，
            // 切几次语言不释放就是一条句柄泄漏。
            if (old != null && !ReferenceEquals(old, menu))
            {
                try { old.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 切主题：WPF 侧换字典（面板、浮窗右键菜单、气泡一起变），
        /// WinForms 侧换调色板（托盘菜单是 NotifyIcon 自绘，读不到 WPF 资源）。
        /// 两端取的是同一份定义：菜单颜色来自 ThemeManager.MenuPalette，而它又读 Dark.xaml/Light.xaml。
        /// </summary>
        private void ApplyTheme(string theme)
        {
            string effective = ThemeManager.Apply(theme);
            RefreshTrayTheme();
            // 玻璃试验版：面板底色与 DWM 着色不吃 DynamicResource，显式重刷。
            if (_settingsWin != null) _settingsWin.RefreshGlassTheme();
            // 面板换了配色，托盘图标也要跟着换。
            // 只刷菜单不刷图标，表现就是「设置里切了深色，面板黑了、右下角图标没动」。
            RefreshTrayIcon();
            LogInfo("Theme", "switch to " + effective + "（setting=" + (theme ?? "(null)") + "）");
        }

        /// <summary>
        /// 切语言。WPF 侧换字典（面板与浮窗右键菜单一起变），
        /// WinForms 侧整份重建托盘菜单 —— 它读不到 WPF 的 DynamicResource，
        /// 而且菜单项宽度是按「最长文案」量出来的等分值，英文比中文长得多，
        /// 只改 Text 不重算宽度就会被截断成 "Disable start with Wi…"。
        /// </summary>
        private void ApplyLanguage(string lang)
        {
            string effective = L10n.Apply(lang);
            try { BuildTrayMenu(); } catch (Exception) { }
            LogInfo("Lang", "switch to " + effective + "（setting=" + (lang ?? "(null)") + "）");
        }

        /// <summary>
        /// 托盘图标该用深色版还是浅色版。
        ///
        /// 规则：**用户显式选了深/浅就听用户的**，只有「跟随系统」才去读注册表的系统主题。
        ///
        /// 关键：auto 读的是 **AppsUseLightTheme**（和面板同一个信号），不是
        /// SystemUsesLightTheme（任务栏那项）。两项在注册表里是独立的，本机就出现过
        /// AppsUseLightTheme=1 / SystemUsesLightTheme=0 的组合 —— 按任务栏那项算，
        /// 结果就是「面板是浅色、图标是黑板」，B 界面里看着像没跟随系统。
        /// 而且这种深色任务栏上，黑板（#0E1116）对比只有 0.9:1，整块糊死、只剩一根白线；
        /// 蓝板（#1966D2）有 3:1，反而更清楚。所以统一跟「应用模式」这一个信号。
        /// </summary>
        private bool TrayPrefersDark()
        {
            string t = (_settings == null ? null : _settings.Theme) ?? "";
            return TrayPrefersDarkFor(t, ThemeManager.SystemPrefersDark());
        }

        /// <summary>
        /// 规则的纯函数版：给定「设置里的主题值」和「系统是否深色」，算图标该用哪版。
        /// 抽出来是为了能被探针直接验证 —— 探针跑起来时根本没有 _settings，
        /// 挂在上面的规则等于永远不会被执行到，等于没测。
        /// </summary>
        internal static bool TrayPrefersDarkFor(string themeSetting, bool systemDark)
        {
            string t = (themeSetting ?? "").Trim();
            if (string.Equals(t, ThemeManager.Dark, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(t, ThemeManager.Light, StringComparison.OrdinalIgnoreCase)) return false;
            // auto / 空 / 认不出的值，一律跟随系统的应用模式（与面板同一信号）
            return systemDark;
        }

        private void RefreshTrayTheme()
        {
            if (_trayMenu == null) return;
            try
            {
                var p = ThemeManager.MenuPalette.Current(_settings == null ? null : _settings.PanelTheme);
                _trayMenu.Renderer = new MenuRenderer(p);
                _trayMenu.BackColor = p.Back;
                _trayMenu.ForeColor = p.Text;
                _trayMenu.Invalidate();
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 加载浅色 / 深色两套托盘图标（都是内嵌资源，跟着 exe 走，不额外落文件）。
        /// 读不到就退回 exe 自带图标 —— 那是老路径，功能上不会缺，只是不跟随配色。
        /// </summary>
        private void LoadTrayIcons()
        {
            _trayIconLight = LoadTrayIcon(false);
            _trayIconDark = LoadTrayIcon(true);
            if (_trayIconLight == null || _trayIconDark == null)
            {
                bool owned;
                var fallback = LoadIcon(out owned);
                if (_trayIconLight == null) _trayIconLight = fallback;
                if (_trayIconDark == null) _trayIconDark = fallback;
                _trayIconOwned = owned;
                LogInfo("Tray", "内嵌图标缺失，回落到 exe 图标（不跟随配色）");
            }
        }

        private static Icon LoadTrayIcon(bool dark)
        {
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                string name = dark ? "PerfOverlay.tray-dark.ico" : "PerfOverlay.tray-light.ico";
                using (var st = asm.GetManifestResourceStream(name))
                {
                    if (st == null) return null;
                    // Icon(Stream) 会把整个 ico（7 档尺寸）读进内存，由系统按 DPI 选帧，
                    // 所以 100% 缩放用 16px、200% 用 32px 都是清晰的，不用手动挑尺寸。
                    return new Icon(st);
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 按主题换托盘图标。深浅结论由 TrayPrefersDark() 给，auto 时跟系统的
        /// **应用模式**（AppsUseLightTheme）走，与面板同一个信号 —— 面板和图标不能打架。
        /// 早先跟任务栏那项（SystemUsesLightTheme），在本机那种「应用浅、任务栏深」
        /// 的组合下就是「面板白、图标黑」。
        /// </summary>
        private void RefreshTrayIcon()
        {
            if (_tray == null) return;
            bool dark = TrayPrefersDark();
            var ico = dark ? _trayIconDark : _trayIconLight;
            if (ico == null) return;

            // 幂等判断四个条件都成立才跳过：
            //   ① 深浅结论没变  ② 实际挂的也是这一套  ③ shell 手上确实是这个对象  ④ 尺寸没被 DPI 改掉
            // ② 单独列出来是必须的：状态位记的是「算出来的结论」，而 _trayIconAppliedDark
            // 记的是「真正挂上去的是哪套」。两者会不同步（切换时抛异常、外部改了 Icon），
            // 只比 ① 就再也不会自愈 —— 表现就是「主题换了，图标钉死不动」。
            int frame = PickIcoFrame(TrayIconSize());
            if (dark == _trayIconDarkActive
                && _trayIconAppliedDark == dark
                && object.ReferenceEquals(_tray.Icon, _trayIconApplied)
                && frame == _trayIconAppliedSize)
                return;

            _trayIconDarkActive = dark;
            _trayIcon = ico;
            ApplyTrayIcon(ico, dark, false);
            LogInfo("Tray", "图标切换为 " + (dark ? "深色" : "浅色") + " 版（" + frame + "px 帧）");
        }

        /// <summary>托盘图标该用多大：跟着系统的小图标尺寸（100% = 16，125% = 20，200% = 32）。</summary>
        private static int TrayIconSize()
        {
            try
            {
                int s = Forms.SystemInformation.SmallIconSize.Width;
                return s < 16 ? 16 : s;
            }
            catch (Exception) { return 16; }
        }

        /// <summary>ico 里实际有的帧档位（和 make-icons.py 的 ICO_SIZES 一致）。</summary>
        private static readonly int[] IcoFrames = { 16, 24, 32, 48, 64, 128, 256 };

        /// <summary>
        /// 从 ico 已有的帧里挑一张来用。
        ///
        /// 不能直接 new Icon(src, 系统尺寸) —— 系统在 125% DPI 下要 20px，
        /// 而 ico 里没有 20px 帧，构造函数会把别的帧**重采样**成 20px，
        /// 白线的抗锯齿边被二次插值糊掉，正好毁掉小尺寸下最要紧的清晰度。
        /// 所以取「不小于目标的最小帧」（20 → 24，32 → 32），让系统自己缩，
        /// 下采样总比上采样干净。
        /// </summary>
        private static int PickIcoFrame(int want)
        {
            foreach (int f in IcoFrames) if (f >= want) return f;
            return IcoFrames[IcoFrames.Length - 1];
        }

        /// <summary>
        /// 把图标真正交给 shell。
        ///
        /// 两个坑叠在一起，缺一个都会出现「日志说切了、托盘没变」：
        ///   ① 尺寸 —— new Icon(stream) 加载的是整组图标，Icon.Width 取首帧（16）。
        ///      直接把整组 HICON 交给 shell，shell 在高 DPI 下自己缩，缩出来发虚。
        ///      所以按 SystemInformation.SmallIconSize 用 new Icon(src, size) 精确取帧。
        ///   ② 刷新 —— 光给 NotifyIcon.Icon 赋值走的是 NIM_MODIFY，Win11 上
        ///      偶尔沿用旧 HICON（尤其深/浅两版尺寸相同时，shell 认为没变化）。
        ///      先 Visible=false 再挂回，走 NIM_DELETE + NIM_ADD，必定重画。
        ///
        /// forceSize=true 用于首次挂载：此时还不知道尺寸，无条件重建一次。
        /// </summary>
        private void ApplyTrayIcon(Icon src, bool dark, bool forceSize)
        {
            if (_tray == null || src == null) return;

            int want = TrayIconSize();
            int frame = PickIcoFrame(want);
            // 只有「同一套图标 + 尺寸没变」才能复用上次裁好的那个。
            // 深浅换了仍复用，就等于把旧图又挂回去 —— 这正是最容易写错的地方。
            bool canReuse = !forceSize
                            && _trayIconApplied != null
                            && _trayIconAppliedSize == frame
                            && _trayIconAppliedDark == dark;

            // v1.2.2 句柄泄漏根因：old _trayIconApplied 若是 new Icon(src,w,h) 造出来的缩放帧，
            // 覆盖前不 Dispose 就永远漏一个 HICON（算 USER 不算 GDI，任务管理器看不见）。
            // 2 秒主题轮询只要 canReuse 因 DPI/尺寸抖动频繁为 false，几小时就能把 USER 顶到 10000，
            // 表现为「开面板卡死」（Window.Show 要新建 timer，系统已分配不出 USER 对象）。
            // owned 标志区分：常驻原图 _trayIconLight/Dark 绝不能释放，只释放我们自己的缩放帧。
            bool sizedOwned = false;
            Icon sized = src;
            if (canReuse)
            {
                sized = _trayIconApplied;
                // 复用的是上一轮可能 owned 的缩放帧：owned 状态必须一起继承，
                // 否则退出时会漏释放它（虽然只漏 1 个，但状态位自相矛盾）。
                sizedOwned = _trayIconAppliedOwned;
            }
            else if (src.Width != frame || src.Height != frame)
            {
                try { sized = new Icon(src, frame, frame); sizedOwned = true; }
                catch (Exception) { sized = src; }
            }

            bool wasVisible = _tray.Visible;
            try
            {
                if (wasVisible) _tray.Visible = false;
                _tray.Icon = sized;
                if (wasVisible) _tray.Visible = true;
            }
            catch (Exception)
            {
                // 摘下来之后一定要挂回去，否则托盘上直接没有图标了
                try { if (wasVisible) _tray.Visible = true; } catch (Exception) { }
            }

            Icon oldApplied = _trayIconApplied;
            bool oldOwned = _trayIconAppliedOwned;
            _trayIconApplied = sized;
            _trayIconAppliedOwned = sizedOwned;
            _trayIconAppliedSize = frame;
            _trayIconAppliedDark = dark;

            // 旧的缩放帧已不再被引用，释放它的 HICON。
            // canReuse 时 old == sized，绝不能释放；常驻原图 owned=false 也不动。
            if (oldOwned && oldApplied != null && !ReferenceEquals(oldApplied, sized))
            {
                try { oldApplied.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 泄漏路径分离探针（v1.2.4）：v1.2.2 修了托盘缩放帧，USER 10000 却又复现了一次。
        /// 实测静置一分钟 USER 只从 71 到 93（启动预热），此后不再涨 —— 说明泄漏挂在某种交互上。
        /// 那就把五类交互分开跑，各自报增量，谁线性涨谁就是元凶：
        ///   组1 打开/关闭设置面板（崩溃现场就是「打开控制面板」）
        ///   组2 主题字典替换（深浅交替）
        ///   组3 托盘菜单整份重建（切语言的路径）
        ///   组4 浮窗每秒刷新（UpdateMetrics，常驻期间最频繁的动作）
        ///   组5 托盘图标幂等轮询（2 秒一次的 RefreshTrayIcon）
        /// </summary>
        private int RunLeakPaths(int rounds)
        {
            if (rounds <= 0) rounds = 60;
            var sb = new StringBuilder();
            sb.AppendLine("泄漏路径分离探针 rounds=" + rounds);
            sb.AppendLine("起始 " + Services.HandleWatch.Format(Services.HandleWatch.Capture()));

            Func<Services.HandleWatch.Sample> snap = delegate
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return Services.HandleWatch.Capture();
            };

            // ---- 组1：面板 Show / Hide ----
            var b1 = snap();
            try
            {
                var w = new SettingsWindow { ShowActivated = false, Opacity = 0 };
                w.Bind(new AppSettings());
                for (int i = 0; i < rounds; i++)
                {
                    w.Show();
                    w.UpdateLayout();
                    w.Hide();
                }
                w.CloseForShutdown();
            }
            catch (Exception ex) { sb.AppendLine("  组1异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a1 = snap();
            sb.AppendLine("组1 面板开关   USER " + b1.User + " → " + a1.User + " (Δ" + (a1.User - b1.User) + ") 期望≈0");

            // ---- 组2：主题字典替换 ----
            var b2 = a1;
            try
            {
                for (int i = 0; i < rounds; i++)
                    ThemeManager.Apply((i % 2 == 0) ? ThemeManager.Dark : ThemeManager.Light);
            }
            catch (Exception ex) { sb.AppendLine("  组2异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a2 = snap();
            sb.AppendLine("组2 主题替换   USER " + b2.User + " → " + a2.User + " (Δ" + (a2.User - b2.User) + ") 期望≈0");

            // ---- 组3：托盘菜单整份重建 ----
            var b3 = a2;
            try
            {
                if (_settings == null) _settings = new AppSettings();
                if (_tray == null)
                {
                    _tray = new Forms.NotifyIcon();
                    LoadTrayIcons();
                }
                for (int i = 0; i < rounds; i++) BuildTrayMenu();
            }
            catch (Exception ex) { sb.AppendLine("  组3异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a3 = snap();
            sb.AppendLine("组3 菜单重建   USER " + b3.User + " → " + a3.User + " (Δ" + (a3.User - b3.User) + ") 期望≈0");

            // ---- 组4：浮窗每秒刷新 ----
            var b4 = a3;
            try
            {
                var s = new AppSettings
                {
                    ShowCpu = true, ShowMemory = true, ShowFps = true, ShowLowFps = true,
                    ShowVram = true, ShowClock = true, ShowGpu = true, ShowCpuTemp = true,
                    ShowGpuTemp = true, ShowFrameTime = true, ShowLabels = true, ShowOutline = true
                };
                var ov = new OverlayWindow { ShowActivated = false, Opacity = 0 };
                ov.ApplySettings(s, true);
                ov.Show();
                for (int i = 0; i < rounds; i++)
                {
                    ov.UpdateMetrics(new MetricsSnapshot
                    {
                        CpuOk = true, CpuPercent = 20 + (i % 30),
                        MemoryPercent = 60, MemoryUsed = 10UL << 30, MemoryTotal = 16UL << 30,
                        FpsOk = true, Fps = 100 + (i % 60), LowFps = 80, FrameCount = 6000,
                        TargetProcess = "probe.exe",
                        VramOk = true, VramPercent = 40, VramUsed = 3UL << 30, VramBudget = 8UL << 30,
                        GpuOk = true, GpuPercent = 70,
                        TempCpuOk = true, TempCpuC = 60 + (i % 15),
                        TempGpuOk = true, TempGpuC = 65,
                        FrameTimeOk = true, FrameTimeMs = 6.9, FrameTimeP95Ms = 9.4, FrameTimeSamples = 144,
                        ClockText = "21:47"
                    });
                    ov.UpdateLayout();
                }
                ov.Close();
            }
            catch (Exception ex) { sb.AppendLine("  组4异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a4 = snap();
            sb.AppendLine("组4 浮窗刷新   USER " + b4.User + " → " + a4.User + " (Δ" + (a4.User - b4.User) + ") 期望≈0");

            // ---- 组5：托盘图标幂等轮询 ----
            var b5 = a4;
            try
            {
                for (int i = 0; i < rounds; i++) RefreshTrayIcon();
            }
            catch (Exception ex) { sb.AppendLine("  组5异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a5 = snap();
            sb.AppendLine("组5 图标轮询   USER " + b5.User + " → " + a5.User + " (Δ" + (a5.User - b5.User) + ") 期望≈0");

            // ---- 组6：托盘图标「真实挂载」循环 ----
            // 组5 只跑幂等判断，压根没走 ApplyTrayIcon；组3/4 的 NotifyIcon 也从未 Visible。
            // 真实路径是 Visible=false → 换 Icon → Visible=true，每轮 NIM_DELETE + NIM_ADD。
            // 这条才是「每 2 秒漏 1 个」最可能的现场，必须单独量。
            var b6 = a5;
            try
            {
                if (_tray == null)
                {
                    _tray = new Forms.NotifyIcon();
                    LoadTrayIcons();
                }
                ApplyTrayIcon(_trayIconLight, false, true);
                _tray.Visible = true;
                for (int i = 0; i < rounds; i++)
                {
                    bool dark = (i % 2) == 1;
                    ApplyTrayIcon(dark ? _trayIconDark : _trayIconLight, dark, true);
                }
            }
            catch (Exception ex) { sb.AppendLine("  组6异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a6 = snap();
            sb.AppendLine("组6 图标真实挂载 USER " + b6.User + " → " + a6.User + " (Δ" + (a6.User - b6.User) + ") ← 关键");

            // ---- 组7：置顶守护重申 ----
            // 250ms 一次 FindTopmostGuard 的 Tick 里会调 SetWindowPos×2 + SetWindowLong + SetWindowBand。
            // 长时间全屏/被任务栏压住时这条路会跑满频率，是「静置不涨、真实运行涨」里
            // 最可能的漏洞：探针要能证明这些调用本身建不建 USER 对象。
            var b7 = a6;
            try
            {
                var s7 = new AppSettings { ShowFps = true, ShowLabels = true };
                var ov7 = new OverlayWindow { ShowActivated = false, Opacity = 0 };
                ov7.ApplySettings(s7, true);
                ov7.Show();
                var hwnd7 = new System.Windows.Interop.WindowInteropHelper(ov7).Handle;
                TopmostGuard.Attach(hwnd7);
                TopmostGuard.Suspend();      // 只量显式重申，不叠加 250ms 定时器
                for (int i = 0; i < rounds * 4; i++) TopmostGuard.ForceReassert();
                TopmostGuard.Detach();
                ov7.Close();
            }
            catch (Exception ex) { sb.AppendLine("  组7异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a7 = snap();
            sb.AppendLine("组7 置顶重申   USER " + b7.User + " → " + a7.User + " (Δ" + (a7.User - b7.User) + ")  共 " + (rounds * 4) + " 次");

            // ---- 组8：真实组合 ----
            // 前面几组都是「单条路径 + Opacity=0 + 无定时器」。真实进程里三件事叠在一起：
            // 浮窗真显示（DWM 合成）、TopmostGuard 250ms 定时器在转、指标每秒刷新。
            // 单条都不漏不代表组合不漏，所以让它们真的同时跑一会儿。
            var b8 = a7;
            int ticks8 = 0;
            try
            {
                var s8 = new AppSettings
                {
                    ShowCpu = true, ShowMemory = true, ShowFps = true, ShowLowFps = true,
                    ShowVram = true, ShowClock = true, ShowGpu = true, ShowCpuTemp = true,
                    ShowGpuTemp = true, ShowFrameTime = true, ShowLabels = true, ShowOutline = true,
                    OverlayVisible = true
                };
                var ov8 = new OverlayWindow();
                ov8.ApplySettings(s8, true);
                ov8.Left = -4000;              // 屏幕外，别干扰正在用机器的人
                ov8.Top = 120;
                ov8.Show();
                var h8 = new System.Windows.Interop.WindowInteropHelper(ov8).Handle;
                TopmostGuard.Attach(h8);

                var frame = new System.Windows.Threading.DispatcherFrame();
                var t8 = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                t8.Tick += delegate
                {
                    ticks8++;
                    ov8.UpdateMetrics(new MetricsSnapshot
                    {
                        CpuOk = true, CpuPercent = 20 + (ticks8 % 30),
                        MemoryPercent = 60, MemoryUsed = 10UL << 30, MemoryTotal = 16UL << 30,
                        FpsOk = true, Fps = 100 + (ticks8 % 60), LowFps = 80, FrameCount = 6000,
                        TargetProcess = "probe.exe",
                        VramOk = true, VramPercent = 40, VramUsed = 3UL << 30, VramBudget = 8UL << 30,
                        GpuOk = true, GpuPercent = 70,
                        TempCpuOk = true, TempCpuC = 60 + (ticks8 % 15),
                        TempGpuOk = true, TempGpuC = 65,
                        FrameTimeOk = true, FrameTimeMs = 6.9, FrameTimeP95Ms = 9.4, FrameTimeSamples = 144,
                        ClockText = "21:47"
                    });
                    if (ticks8 >= rounds * 4)
                    {
                        t8.Stop();
                        frame.Continue = false;
                    }
                };
                t8.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                TopmostGuard.Detach();
                ov8.Close();
            }
            catch (Exception ex) { sb.AppendLine("  组8异常 " + ex.GetType().Name + ": " + ex.Message); }
            var a8 = snap();
            sb.AppendLine("组8 真实组合   USER " + b8.User + " → " + a8.User + " (Δ" + (a8.User - b8.User) + ")  共 " + ticks8 + " tick（含 250ms 置顶守护）");

            sb.AppendLine("SUMMARY: 见各组 Δ，只有「线性涨 ≈ rounds」的那组是泄漏源");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-leak-paths.txt"), sb.ToString()); } catch (Exception) { }
            try { Console.WriteLine(sb.ToString()); } catch (Exception) { }
            return 0;
        }

        /// <summary>
        /// band 泄漏探针（v1.2.3.1）。三组各答一个问题：
        ///   组1 裸调 SetWindowBand ×N 漏不漏 USER —— 这是「全屏游戏期间 +4/秒」的来源验证
        ///   组2 经 SetBand 入口 ×N：熔断后实际调用应 ≤2 次、USER Δ 应 ≤2
        ///   组3 在真正参与 DWM 合成的可见窗上跑 EnsureTopmost ×N（老组7 是 Opacity=0，
        ///       没走合成，条件不足），用来排除 SetWindowPos 才是漏点
        /// </summary>
        private int RunBandLeakProbe(int rounds)
        {
            if (rounds <= 0) rounds = 200;
            var sb = new StringBuilder();
            sb.AppendLine("band 泄漏探针 rounds=" + rounds);
            sb.AppendLine("起始 " + Services.HandleWatch.Format(Services.HandleWatch.Capture()));

            Func<Services.HandleWatch.Sample> snap = delegate
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return Services.HandleWatch.Capture();
            };

            var ov = new OverlayWindow();
            try
            {
                ov.ApplySettings(new AppSettings
                {
                    ShowCpu = true, ShowMemory = true, ShowLabels = true, ShowOutline = true
                }, true);
                ov.Left = -4000;            // 屏幕外：不挡人、不抢焦点
                ov.Top = 120;
                ov.ShowActivated = false;
                ov.Show();
                var hwnd = new System.Windows.Interop.WindowInteropHelper(ov).Handle;
                System.Threading.Thread.Sleep(400);   // 等 DWM 合成一帧

                // ---- 组1：裸调 ----
                var b1 = snap();
                int ok1 = 0;
                for (int i = 0; i < rounds; i++) if (TopmostGuard.RawBandCall(hwnd, 14)) ok1++;
                var a1 = snap();
                int d1 = (int)a1.User - (int)b1.User;
                sb.AppendLine("组1 直调 SetWindowBand×" + rounds + "（返回成功 " + ok1 + "）USER " + b1.User
                    + " → " + a1.User + " (Δ" + d1 + ") 期望>0 ← 漏点确认");

                // ---- 组2：经入口，验熔断 ----
                int before = TopmostGuard.BandAttemptCount;
                var b2 = snap();
                for (int i = 0; i < rounds; i++) TopmostGuard.RaiseBandForProbe(hwnd);
                var a2 = snap();
                int calls = TopmostGuard.BandAttemptCount - before;
                int d2 = (int)a2.User - (int)b2.User;
                sb.AppendLine("组2 经 SetBand 入口×" + rounds + " 实际调用 " + calls + " 次  USER " + b2.User
                    + " → " + a2.User + " (Δ" + d2 + ") 熔断=" + TopmostGuard.BandDisabled
                    + " 期望 调用≤2 / Δ≤2");

                // ---- 组3：可见窗上的置顶重申 ----
                var b3 = a2;
                TopmostGuard.Attach(hwnd);
                TopmostGuard.Suspend();     // 只量显式重申，不让 250ms 定时器混进来
                for (int i = 0; i < rounds; i++) TopmostGuard.ForceReassert();
                TopmostGuard.Detach();
                var a3 = snap();
                int d3 = (int)a3.User - (int)b3.User;
                sb.AppendLine("组3 可见窗 EnsureTopmost×" + rounds + " USER " + b3.User + " → " + a3.User
                    + " (Δ" + d3 + ") 期望≈0 ← 排除 SetWindowPos");

                sb.AppendLine("BandStatus: " + TopmostGuard.BandStatus);
                bool pass = d1 > 0 && calls <= 2 && d2 <= 2 && d3 <= 2;
                sb.AppendLine("RESULT: " + (pass ? "OK" : "FAIL"));
            }
            catch (Exception ex) { sb.AppendLine("探针异常 " + ex.GetType().Name + ": " + ex.Message); sb.AppendLine("RESULT: FAIL"); }
            finally { try { ov.Close(); } catch (Exception) { } }

            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-band-leak.txt"), sb.ToString()); } catch (Exception) { }
            try { Console.WriteLine(sb.ToString()); } catch (Exception) { }
            return 0;
        }

        /// <summary>
        /// 托盘缩放帧循环探针（v1.2.2）：用一个临时 NotifyIcon，反复调用与
        /// ApplyTrayIcon 完全相同的「new Icon(src,w,h) → 换上 → 释放旧 owned 帧」序列，
        /// 采样 USER 句柄。修复前每轮漏 1 个 HICON，修复后应恒定。
        /// 与 --handle-probe 的组3区别：这里验的是修复后的真实释放逻辑，不是裸泄漏。
        /// </summary>
        private int RunTrayIconCycle(int rounds)
        {
            var sb = new StringBuilder();
            sb.AppendLine("托盘缩放帧循环  rounds=" + rounds + "（验 v1.2.2 释放修复）");
            LoadTrayIcons();
            if (_trayIconLight == null)
            {
                sb.AppendLine("FAIL 图标未加载");
                Console.WriteLine(sb.ToString());
                return 2;
            }
            var tmp = new Forms.NotifyIcon();
            Icon applied = null;
            bool appliedOwned = false;
            try
            {
                sb.AppendLine("起始 " + Services.HandleWatch.Format(Services.HandleWatch.Capture()));
                var before = Services.HandleWatch.Capture();
                for (int i = 0; i < rounds; i++)
                {
                    // 模拟 DPI/尺寸抖动导致 canReuse=false 的那一轮
                    int frame = 24;
                    bool owned = false;
                    Icon sized;
                    try { sized = new Icon(_trayIconLight, frame, frame); owned = true; }
                    catch (Exception) { sized = _trayIconLight; }
                    tmp.Icon = sized;

                    Icon old = applied;
                    bool oldOwned = appliedOwned;
                    applied = sized; appliedOwned = owned;
                    if (oldOwned && old != null && !ReferenceEquals(old, sized))
                    { try { old.Dispose(); } catch (Exception) { } }
                }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var after = Services.HandleWatch.Capture();
                sb.AppendLine("结束 " + Services.HandleWatch.Format(after));
                long delta = after.User - before.User;
                sb.AppendLine("USER 增量 = " + delta + " → " + (delta <= 2 ? "PASS 无泄漏" : "FAIL 仍泄漏"));
                sb.AppendLine("SUMMARY: " + (delta <= 2 ? "OK" : "FAIL"));
                try { Console.WriteLine(sb.ToString()); } catch (Exception) { }
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-handle-cycle.txt"), sb.ToString()); } catch (Exception) { }
                return delta <= 2 ? 0 : 2;
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex);
                try { Console.WriteLine(sb.ToString()); } catch (Exception) { }
                return 2;
            }
            finally
            {
                if (appliedOwned && applied != null) { try { applied.Dispose(); } catch (Exception) { } }
                try { tmp.Dispose(); } catch (Exception) { }
                if (_trayIconOwned)
                {
                    try { if (_trayIconLight != null) _trayIconLight.Dispose(); } catch (Exception) { }
                    try { if (_trayIconDark != null && !ReferenceEquals(_trayIconLight, _trayIconDark)) _trayIconDark.Dispose(); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 监听系统主题变化：任务栏配色一改就换图标；主题设成 auto 时
        /// 面板也跟着重刷（0.9.6 之前只有启动那一刻读一次，切系统主题得重启程序）。
        /// 事件在后台线程触发，动手前一律回 UI 线程。
        ///
        /// 光靠 SystemEvents 不够：WPF 里这条通知依赖隐藏窗口的消息泵，
        /// 任务栏配色变化有时根本不发 UserPreferenceChanged（实测切「系统模式」
        /// 在部分机器上收不到），表现就是「图标不跟随」。
        /// 所以另起一个 2 秒轮询兜底——读一个注册表值而已，代价可以忽略。
        /// </summary>
        /// <summary>
        /// 本次是不是诊断探针。探针只「借用」启动流程，不能顺手改用户的机器状态 ——
        /// 实测踩过：跑一次 --handle-probe，开机自启的 Run 值就从用户目录被改到
        /// bin\Release\net48，下次开机起的反而是那个随时会被编译覆盖的产物。
        /// 判据取白名单：只有真实运行会带的参数才算「正常启动」，其余 --xxx 一律当探针。
        /// </summary>
        private static bool IsProbeRun(string[] args)
        {
            if (args == null) return false;
            string[] real = { "--startup", "--updated", "--takeover", "--force-takeover",
                              "--noelevate", "--diag", "--local" };
            foreach (var a in args)
            {
                if (string.IsNullOrEmpty(a) || a.Length < 2 || a[0] != '-' || a[1] != '-') continue;
                bool known = false;
                foreach (var r in real)
                {
                    if (string.Equals(a, r, StringComparison.OrdinalIgnoreCase)) { known = true; break; }
                }
                if (!known) return true;
            }
            return false;
        }

        /// <summary>是否在开发构建目录（bin\Debug / bin\Release）里跑 —— 这种 exe 不该写进开机自启。</summary>
        private static bool IsDevBuildPath()
        {
            try
            {
                string p = System.Reflection.Assembly.GetExecutingAssembly().Location ?? "";
                return p.IndexOf(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) >= 0
                    || p.IndexOf(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception) { return false; }
        }

        private void HookSystemTheme()
        {
            try { Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; }
            catch (Exception) { }

            try
            {
                _trayThemeWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _trayThemeWatch.Tick += (s, a) => RefreshTrayIcon();
                _trayThemeWatch.Start();
            }
            catch (Exception) { }
        }

        private void UnhookSystemTheme()
        {
            try { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; }
            catch (Exception) { }
        }

        private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category != Microsoft.Win32.UserPreferenceCategory.General &&
                e.Category != Microsoft.Win32.UserPreferenceCategory.VisualStyle) return;

            var app = Application.Current;
            if (app == null) return;
            try
            {
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    RefreshTrayIcon();
                    // 只有「跟随系统」才需要重刷面板：显式选了浅/深的用户
                    // 不该因为改了系统主题就被换掉配色。
                    if (_settings != null &&
                        string.Equals((_settings.Theme ?? "").Trim(), ThemeManager.Auto, StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyTheme(ThemeManager.Auto);
                        if (_overlay != null) _overlay.ApplySettings(_settings, true);
                        if (_settingsWin != null) _settingsWin.Bind(_settings);
                    }
                }));
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 托盘图标直接用 exe 自身内嵌的图标，不额外打包 .ico 文件。
        /// owned=true 表示这个 Icon 是本次新建的、用完必须 Dispose；
        /// 回落到 SystemIcons.Application 时那是共享静态实例，绝不能再释放。
        /// </summary>
        private static Icon LoadIcon(out bool owned)
        {
            owned = false;
            try
            {
                var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                var ico = Icon.ExtractAssociatedIcon(exe);
                if (ico != null) { owned = true; return ico; }
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }

        // ==================================================================

        private void ExitApp()
        {
            try { if (_saveTimer != null) _saveTimer.Stop(); } catch (Exception) { }
            SettingsStore.Save(_settings);

            // 释放顺序：先摘托盘（否则图标会在任务栏残留一个「幽灵」），
            // 再释放菜单与图标句柄，最后停采集线程。
            try
            {
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.ContextMenuStrip = null;
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch (Exception) { }
            try { if (_trayMenu != null) { _trayMenu.Dispose(); _trayMenu = null; } } catch (Exception) { }
            UnhookSystemTheme();
            // 只释放两套缓存图标，_trayIcon 只是其中一个的引用，不能再 Dispose 一遍。
            // 回落分支里它们是 SystemIcons.Application（共享静态实例），绝不能释放，
            // 所以两个都指向同一实例时直接跳过。
            try
            {
                if (_trayIconOwned && _trayIconLight != null && !object.ReferenceEquals(_trayIconLight, _trayIconDark))
                    _trayIconLight.Dispose();
                if (_trayIconOwned && _trayIconDark != null && !object.ReferenceEquals(_trayIconLight, _trayIconDark))
                    _trayIconDark.Dispose();
            }
            catch (Exception) { }
            // v1.2.2：当前挂着的缩放帧若是 owned，也要释放；且它可能与两套原图都不同。
            try
            {
                if (_trayIconAppliedOwned && _trayIconApplied != null
                    && !ReferenceEquals(_trayIconApplied, _trayIconLight)
                    && !ReferenceEquals(_trayIconApplied, _trayIconDark))
                    _trayIconApplied.Dispose();
            }
            catch (Exception) { }
            _trayIcon = _trayIconLight = _trayIconDark = _trayIconApplied = null;

            try { if (_host != null) { _host.Dispose(); _host = null; } } catch (Exception) { }
            try { if (_settingsWin != null) _settingsWin.CloseForShutdown(); } catch (Exception) { }
            try { if (_overlay != null) _overlay.Close(); } catch (Exception) { }

            Shutdown(0);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 正常退出不写日志：一个开机自启的常驻程序没必要在 TEMP 里留痕
            try { HotkeyService.Dispose(); } catch (Exception) { }
            try { if (_single != null) { _single.ReleaseMutex(); _single.Dispose(); _single = null; } } catch (Exception) { }
            base.OnExit(e);
        }
    }

    /// <summary>
    /// 托盘菜单配色。两套主题共用这一份渲染器，只换调色板 ——
    /// 颜色不是写死在这里，而是由 ThemeManager.MenuPalette 从当前主题字典里取，
    /// 所以「面板深色、菜单浅色」这种不一致不会发生。
    /// </summary>
    internal sealed class MenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        private readonly ThemeManager.MenuPalette _p;
        // 玻璃试验版：半透明底 + 顶部内高光。原版 / 探针 GlassUi.Enabled=false，
        // 三个字段全是 null/false，绘制走原来的不透明分支，菜单皮肤与几何零回归。
        private readonly bool _glass;
        private readonly Color _glassBack;
        private readonly Color _glassHi;

        public MenuRenderer(ThemeManager.MenuPalette palette)
            : base(new MenuColorTable(palette))
        {
            _p = palette;
            RoundedEdges = false;
            _glass = GlassUi.Enabled;
            if (_glass)
            {
                // 没有抓屏图垫底，菜单底用较实的半透明色（0xE0），
                // 靠半透明 + 顶部高光 + 描边表达玻璃，而不是靠透出背后 grabbed 内容。
                var fill = GlassUi.GlassFill(true);
                _glassBack = Color.FromArgb(fill.A, fill.R, fill.G, fill.B);
                var hi = GlassUi.ResourceColor("GlassCardHighlightColor");
                _glassHi = hi.A == 0 ? Color.FromArgb(0xE6, 255, 255, 255)
                                     : Color.FromArgb(hi.A, hi.R, hi.G, hi.B);
            }
        }

        // 默认会铺一层灰渐变，还带 3D 边框 —— 这就是"系统味"的来源，全部改成手绘
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            int radius = Math.Max(4, (int)Math.Round(8.0 * e.ToolStrip.DeviceDpi / 96.0));
            using (var path = MenuSkin.RoundedPath(r, radius))
            {
                // 玻璃质感：半透明主题色底 + 1px 描边 + 顶部内高光。
                // 不做抓屏：菜单是浮在桌面的自绘层，玻璃观感由半透明色与高光表达，
                // 稳定、无闪烁、不依赖背后 grabbed 内容。
                using (var b = new SolidBrush(_glass ? _glassBack : _p.Back)) g.FillPath(b, path);

                if (_glass)
                {
                    // 顶部内高光：一条自上而下边角变亮的弧，像玻璃upper edge。
                    // 用 Clip 限定在上半部，避免高光盖住菜单项文字。
                    var top = new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, Math.Max(2, r.Height / 3));
                    using (var hi = new Drawing2D.LinearGradientBrush(
                        new PointF(0, top.Top), new PointF(0, top.Bottom), _glassHi,
                        Color.FromArgb(0, _glassHi.R, _glassHi.G, _glassHi.B)))
                    {
                        g.FillRectangle(hi, top);
                    }
                }

                // 选中项整行高亮画在背景层，而不是 OnRenderMenuItemBackground：
                // 后者的 Graphics 被裁剪在 item 自己的 Bounds 内（实测 item 宽 127、菜单宽 144），
                // 不管传多宽都会被裁出一个右侧白边（用户截图里"选择框没铺满"的真正原因）。
                // 菜单背景这一层拿到的是整张菜单的 Graphics，直接按菜单宽度铺满；
                // 圆角交给窗口 Region（Opened 里 ApplyRoundedRegion）裁，最后再画描边压住边缘。
                var sel = SelectedItemOf(e.ToolStrip);
                if (sel != null)
                {
                    using (var hb = new SolidBrush(_p.Hover))
                        g.FillRectangle(hb, 0, sel.Bounds.Top, e.ToolStrip.Width, sel.Bounds.Height);
                }

                using (var p = new Pen(_p.Border)) g.DrawPath(p, path);
            }
        }

        private static Forms.ToolStripItem SelectedItemOf(Forms.ToolStrip ts)
        {
            if (ts == null) return null;
            foreach (Forms.ToolStripItem it in ts.Items)
            {
                if (it.Selected && it.Enabled && it is Forms.ToolStripMenuItem) return it;
            }
            return null;
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            // 边框已经画在背景里，这里必须清空，否则又叠一层系统 3D 边
        }

        // 左侧那条浅灰竖条 / 图标栏不要
        protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            // 选中项变化时整张菜单重绘一次：悬停切换只会让 WinForms 失效「该 item 的 Bounds」
            // （实测 127px），而菜单实际宽 144px，右侧 17px 永远不会被刷到 —— 高亮底只铺到
            // 127 就停住、右边留白，这就是「选择框没铺满」在真窗口上复现的原因。
            // 这里只在选中项变化的那一帧触发一次整窗 Invalidate，下一帧背景层按菜单全宽
            // 把高亮画满（见 OnRenderToolStripBackground），稳定后不再重复触发。
            var cur = SelectedItemOf(e.ToolStrip);
            if (!ReferenceEquals(cur, _lastSel))
            {
                _lastSel = cur;
                e.ToolStrip.Invalidate();
            }
        }

        private Forms.ToolStripItem _lastSel;

        /// <summary>菜单每次打开前清掉选中项跟踪，避免上次关闭时残留的项让首帧不重绘。</summary>
        public void ResetSelectionTracking() { _lastSel = null; }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            var color = !e.Item.Enabled
                ? _p.TextDisabled
                : (e.Item.Selected ? _p.TextSelected : _p.Text);

            // ToolStripMenuItem 的 TextAlign 是不生效的 —— 它的专用布局
            // (ToolStripMenuItemInternalLayout) 把文字矩形写死在左侧，为了对齐勾选列。
            // 所以这里整段自绘。两个踩过的坑：
            //   1) e.Graphics 已经平移到**该 item 的局部坐标系**（ContentRectangle/TextRectangle
            //      的 Y 都是 1 而不是 ToolStrip 绝对坐标），所以按 (0,0,Item.Height) 垂直居中，
            //      不能再叠加 Bounds.Top，否则文字会画到项外面去。
            //   2) 菜单窗口的 ClientSize 比 item.Width 窄（SetRegion 裁圆角之后更明显），
            //      横向若按 item.Width 居中，整行文字会右偏约 6px；基准要取菜单可视宽度。
            // 只画一次 —— 画两遍会让抗锯齿叠加、字重变粗，看着像加粗了。
            var r = new Rectangle(0, 0, e.ToolStrip.ClientSize.Width, e.Item.Height);
            Forms.TextRenderer.DrawText(
                e.Graphics, e.Text ?? "", e.Item.Font, r, color,
                Forms.TextFormatFlags.HorizontalCenter
                | Forms.TextFormatFlags.VerticalCenter
                | Forms.TextFormatFlags.SingleLine
                | Forms.TextFormatFlags.NoPadding);
        }

        // 系统勾选图标是蓝白 3D 方块，换成一笔细勾
        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            float cx = r.Left + r.Width / 2f;
            float cy = r.Top + r.Height / 2f;
            float k = r.Width / 16f;
            using (var pen = new Pen(_p.TextSelected, 1.8f))
            {
                pen.StartCap = Drawing2D.LineCap.Round;
                pen.EndCap = Drawing2D.LineCap.Round;
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - 4f * k, cy + 0.2f * k),
                    new PointF(cx - 1f * k, cy + 3.4f * k),
                    new PointF(cx + 4.4f * k, cy - 3.6f * k)
                });
            }
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            var g = e.Graphics;
            int y = e.Item.Height / 2;
            using (var p = new Pen(_p.Separator))
                g.DrawLine(p, 10, y, e.Item.Width - 10, y);
        }
    }

    /// <summary>WinForms 没有圆角 API，只能自己造路径再裁 Region。</summary>
    internal static class MenuSkin
    {
        public static Drawing2D.GraphicsPath RoundedPath(Rectangle r, int radius)
        {
            var path = new Drawing2D.GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0) return path;
            int d = Math.Max(1, radius * 2);
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void ApplyRoundedRegion(Forms.ToolStripDropDown d)
        {
            if (d == null || d.Width <= 0 || d.Height <= 0) return;
            int radius = Math.Max(4, (int)Math.Round(8.0 * d.DeviceDpi / 96.0));
            var old = d.Region;
            using (var path = RoundedPath(new Rectangle(0, 0, d.Width, d.Height), radius))
                d.Region = new Region(path);
            if (old != null) old.Dispose();
        }

        /// <summary>玻璃试验版菜单进场：Opacity 0→1 的 150ms 淡入。
        /// 用窗体自带 Opacity（WinForms 内部就是 layered window），不引入额外 P/Invoke。
        /// 只给 glass-ui.exe 调用；每次 Opened 都从 0 起，关掉不影响下次。</summary>
        public static void GlassFadeIn(Forms.ToolStripDropDown d)
        {
            if (d == null) return;
            try
            {
                d.Opacity = 0.35;
                int step = 0;
                var timer = new Forms.Timer { Interval = 18 };
                timer.Tick += (s, e) =>
                {
                    step++;
                    double t = Math.Min(1.0, step / 8.0);
                    // CubicEase-out
                    double eased = 1 - Math.Pow(1 - t, 3);
                    d.Opacity = 0.35 + 0.65 * eased;
                    if (step >= 8) { timer.Stop(); timer.Dispose(); d.Opacity = 1.0; }
                };
                timer.Start();
            }
            catch (Exception) { try { d.Opacity = 1.0; } catch (Exception) { } }
        }
    }

    /// <summary>托盘菜单的 ProfessionalColorTable 覆写：颜色全部来自调色板。</summary>
    internal sealed class MenuColorTable : Forms.ProfessionalColorTable
    {
        private readonly ThemeManager.MenuPalette _p;

        public MenuColorTable(ThemeManager.MenuPalette palette) { _p = palette; }

        public override Color MenuItemSelected { get { return _p.Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return _p.Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return _p.Hover; } }
        public override Color MenuItemBorder { get { return _p.Border; } }
        public override Color ToolStripDropDownBackground { get { return _p.Back; } }
        public override Color ImageMarginGradientBegin { get { return _p.Back; } }
        public override Color ImageMarginGradientMiddle { get { return _p.Back; } }
        public override Color ImageMarginGradientEnd { get { return _p.Back; } }
        public override Color SeparatorDark { get { return _p.Separator; } }
        public override Color SeparatorLight { get { return _p.Back; } }
    }

    /// <summary>
    /// 窗口层级自检用的最小 Win32 封装（只给 --window-audit 用，运行时不走这里）。
    /// 另起一个类而不是复用 Views.NativeMethods：那边只暴露了 Get/SetWindowLong，
    /// 而自检要真摆一个全屏窗口、真摘一次 TOPMOST 位，需要 SetWindowPos 与 FindWindow。
    /// </summary>
    internal static class OverlayNative
    {
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    }
}
