using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace PerfOverlay.Services
{
    /// <summary>用户配置。用 DataContractJsonSerializer 序列化，避免第三方依赖。</summary>
    [DataContract]
    public class AppSettings
    {
        // ---- 显示项 ----
        // 首次启动只开「帧数」两项，其余一律关。理由：这两个是核心诉求，而且
        // 不需要驱动 / 管理员权限之外的东西就能拿到；CPU、内存、显存这些想看
        // 自己去设置里勾，浮窗因此默认只占很短一条。
        // 注意：仅影响「没有配置文件」的首启。反序列化不走初始化器，老配置原样保留。
        [DataMember(Order = 1)] public bool ShowCpu = false;
        [DataMember(Order = 2)] public bool ShowMemory = false;
        [DataMember(Order = 3)] public bool ShowFps = true;
        [DataMember(Order = 4)] public bool ShowLowFps = true;
        [DataMember(Order = 5)] public bool ShowVram = false;

        // 0.9.4 新增三项：默认关闭，关闭时连采样器都不初始化（不占资源）。
        // 注意 DataContractJsonSerializer 反序列化不走构造函数，缺字段时取类型默认值 false，
        // 正好等于「默认关闭」；以后若要加默认开启的字段，必须在 Load 之后做版本迁移。
        [DataMember(Order = 22)] public bool ShowClock = false;   // 时间（时:分）
        [DataMember(Order = 23)] public bool ShowGpu = false;     // GPU 利用率

        /// <summary>
        /// 旧版的合并开关「温度 CT/GT」。0.9.5 起拆成 CT / GT 两个独立开关，
        /// 这个字段只为迁移旧配置而保留：Load 时若 SchemaVersion 还是 0，
        /// 会把它的值分给下面两项，用户升级后不会莫名其妙丢掉温度显示。
        /// </summary>
        [DataMember(Order = 24)] public bool ShowTemp = false;

        [DataMember(Order = 25)] public bool ShowCpuTemp = false;  // CT：CPU 温度
        [DataMember(Order = 26)] public bool ShowGpuTemp = false;  // GT：GPU 温度

        /// <summary>
        /// FT 帧时：相邻两次 Present 的间隔（毫秒），取 1 秒窗口的中位数。
        /// 0.9.8 起取代原来的「显示延迟」——出屏延迟在独立翻转 / 全屏独占下系统不上报，
        /// 而帧时与 FPS 同源，任何路径都有值。
        ///
        /// JSON 键名沿用旧的 ShowDisplayLatency：DataContractJsonSerializer 按 Name 匹配，
        /// 老配置里那一格的开关状态会原样接过来，升级后不会凭空多出一项、也不会丢选择。
        /// </summary>
        [DataMember(Name = "ShowDisplayLatency", Order = 29)] public bool ShowFrameTime = false;

        /// <summary>配置结构版本。1 = CT/GT 已拆分。新对象直接是 1，旧文件读出来是 0。</summary>
        [DataMember(Order = 27)] public int SchemaVersion = 1;

        // ---- 外观 ----
        /// <summary>
        /// 界面主题：light / dark / auto（跟随系统「应用模式」）。
        /// DataContractJsonSerializer 不走初始化器，老配置读出来是 null，用之前一律判空，
        /// 判空后按 light 处理（见 ThemeManager.Resolve）—— 升级用户不该突然被换配色。
        /// </summary>
        [DataMember(Order = 28)] public string Theme = "light";

        /// <summary>
        /// 界面语言：zh / en / auto（跟随 Windows 的界面语言）。
        /// 老配置里没有这个字段，反序列化得到 null —— 用之前判空，判空后按 auto 处理，
        /// 于是升级用户的语言跟着系统走（中文系统仍是中文，不会突然变英文）。
        /// </summary>
        [DataMember(Order = 30)] public string Language = "auto";

        [DataMember(Order = 6)] public int RefreshMs = 500;
        [DataMember(Order = 7)] public double Opacity = 1.0;
        [DataMember(Order = 8)] public string SizeMode = "M";     // S / M / L
        [DataMember(Order = 9)] public bool Compact = false;      // 已废弃，保留字段以兼容旧配置
        [DataMember(Order = 10)] public bool ShowLabels = true;   // 是否显示 FPS/CPU 等前缀

        // ---- 行为 ----
        [DataMember(Order = 11)] public bool LockPosition = false;
        [DataMember(Order = 12)] public bool ClickThrough = false;
        [DataMember(Order = 13)] public bool StartWithWindows = false;
        [DataMember(Order = 14)] public bool ShowTrayIcon = true;
        [DataMember(Order = 15)] public bool OverlayVisible = true;

        // ---- 位置（相对「当前所在显示器」工作区右上角的偏移，DIP）----
        [DataMember(Order = 16)] public double OffsetX = 0;   // >0 表示距右边距
        [DataMember(Order = 17)] public double OffsetY = 0;

        /// <summary>
        /// 浮窗所在显示器的设备名（如 "\\.\DISPLAY2"）。空 = 主屏（老配置天然就是这个值）。
        ///
        /// 存设备名而不是屏幕序号：插拔显示器后序号会整体错位，昨天记的「2 号屏」
        /// 今天可能变成另一块。设备名跟着那块屏走，更稳。
        /// 该屏不在时（拔了）回落主屏 —— 别把浮窗丢到一个不存在的坐标上。
        /// </summary>
        [DataMember(Order = 32)] public string MonitorId = "";

        [DataMember(Order = 18)] public bool FirstRunDone = false;

        // ---- 文字外观 ----
        /// <summary>
        /// 浮窗布局：false = 横排（所有指标挤在一行，默认），true = 竖排（每项一行）。
        ///
        /// 早先的做法是「行宽超过屏幕就自动折列」，但那是程序替用户做决定：
        /// 窗口一窄就自己变竖排，用户既不知道为什么变，也没法钉住自己喜欢的形态。
        /// 现在改成外观卡片里一枚显式按钮，只有用户点它才变。
        /// </summary>
        [DataMember(Order = 31)] public bool ColumnLayout = false;

        /// <summary>文字颜色 "#RRGGBB"。默认纯白。</summary>
        [DataMember(Order = 19)] public string TextColor = "#FFFFFF";
        /// <summary>是否给文字加描边（关掉后只剩纯色文字）。</summary>
        [DataMember(Order = 20)] public bool ShowOutline = true;

        /// <summary>
        /// 显示 / 隐藏浮窗的全局热键，形如 "Ctrl+Alt+P"。空串 = 不设。
        /// 旧配置文件里没有这个字段，反序列化后会是 null，用之前一律判空。
        /// </summary>
        [DataMember(Order = 21)] public string Hotkey = "";

        /// <summary>可选文字颜色（控制面板上的色块）。</summary>
        public static readonly string[] ColorChoices =
        {
            "#FFFFFF", // 白
            "#FFD84D", // 黄
            "#5CE1E6", // 青
            "#7DFF9E", // 绿
            "#FF9F45", // 橙
            "#101418", // 近黑
        };

        // ---- 运行时派生 ----
        public static readonly int[] RefreshChoices = { 250, 500, 1000, 2000 };

        public int FontSizeMain
        {
            get
            {
                if (SizeMode == "S") return 15;
                if (SizeMode == "L") return 22;
                return 18;
            }
        }

        public int FontSizeLabel
        {
            get
            {
                if (SizeMode == "S") return 11;
                if (SizeMode == "L") return 15;
                return 13;
            }
        }

        public AppSettings Clone()
        {
            return (AppSettings)MemberwiseClone();
        }

        public bool AnyMetricVisible()
        {
            return ShowCpu || ShowMemory || ShowFps || ShowLowFps || ShowVram
                || ShowClock || ShowGpu || ShowCpuTemp || ShowGpuTemp || ShowFrameTime;
        }

        /// <summary>是否需要向 nvml.dll 要数据（GPU 温度与 GPU 利用率共用一份句柄）。</summary>
        public bool NeedsGpuProbe()
        {
            return ShowGpu || ShowGpuTemp;
        }

        /// <summary>
        /// 旧配置迁移。DataContractJsonSerializer 不使用构造函数，缺字段一律取类型默认值，
        /// 所以「旧文件」和「新对象」只能靠 SchemaVersion 区分。
        /// </summary>
        internal static AppSettings Migrate(AppSettings s)
        {
            if (s.SchemaVersion < 1)
            {
                // 0.9.5 之前温度是一个开关：拆开后两项都跟随旧值，
                // 这样升级不会让用户之前开着的温度凭空消失。
                s.ShowCpuTemp = s.ShowTemp;
                s.ShowGpuTemp = s.ShowTemp;
                s.SchemaVersion = 1;
            }

            // 0.9.6 起有主题了。老配置里没有这个字段，反序列化得到 null，
            // 这里补成 light 并落盘，避免「null / "light"」两种写法在不同地方各自判空。
            if (string.IsNullOrEmpty(s.Theme)) s.Theme = ThemeManager.Light;

            // 1.0.2 起有语言了。同样补成 auto 并落盘，避免 null / "auto" 两种写法到处判空。
            // 注意空串不能当「用户选择了中文」——它只可能是老配置文件。
            if (string.IsNullOrEmpty(s.Language)) s.Language = L10n.Auto;

            // 1.1.0 起记屏幕。空串的语义就是「主屏」，与老配置的行为一致，不需要额外分支；
            // 这里只是把 null 归一成空串，省得序列化出一堆 "MonitorId":null。
            if (s.MonitorId == null) s.MonitorId = "";

            return s;
        }
    }

    public static class SettingsStore
    {
        private static string _dir;
        private static string _filePath;

        // 序列化器构造要反射整个类型，没必要每次存盘都做一遍。
        // DataContractJsonSerializer 的 Read/Write 不是线程安全的，所以配一把锁串行用。
        private static readonly object SerGate = new object();
        private static DataContractJsonSerializer _ser;

        private static DataContractJsonSerializer Ser
        {
            get
            {
                if (_ser == null) _ser = new DataContractJsonSerializer(typeof(AppSettings));
                return _ser;
            }
        }

        public static string Dir
        {
            get
            {
                if (_dir != null) return _dir;
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PerfOverlay");
                try { if (!Directory.Exists(d)) Directory.CreateDirectory(d); } catch (Exception) { }
                _dir = d;
                return _dir;
            }
        }

        public static string FilePath
        {
            get
            {
                if (_filePath == null) _filePath = Path.Combine(Dir, "settings.json");
                return _filePath;
            }
        }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new AppSettings();
                lock (SerGate)
                {
                    using (var fs = File.OpenRead(FilePath))
                    {
                        var s = (AppSettings)Ser.ReadObject(fs);
                        if (s != null) return AppSettings.Migrate(s);
                    }
                }
            }
            catch (Exception)
            {
                // 配置损坏不应阻塞启动：回落默认值，旧文件留作 .bak
                try
                {
                    var bak = FilePath + ".bak";
                    if (File.Exists(bak)) File.Delete(bak);
                    if (File.Exists(FilePath)) File.Move(FilePath, bak);
                }
                catch (Exception) { }
            }
            return new AppSettings();
        }

        /// <summary>
        /// 「只读模式」：自检入口（--selftest / --measure-settings / --window-audit / --shot）
        /// 会构造真实视图、模拟点击语言按钮，那条链路末端是延时落盘 ——
        /// 于是跑一次布局量测就把用户的 Language 从 auto 固化成具体语言，
        /// 从此不再跟随系统。自检分支一律先把它置 true。
        /// </summary>
        public static bool SaveSuppressed;

        public static bool Save(AppSettings s)
        {
            if (s == null) return false;
            if (SaveSuppressed) return true;   // 当作成功：调用方不需要区分「没写」和「写失败」
            try
            {
                // 先写临时文件再替换：掉电/强杀时不会留下半个 JSON
                var tmp = FilePath + ".tmp";
                lock (SerGate)
                {
                    using (var fs = File.Create(tmp)) Ser.WriteObject(fs, s);
                }
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
