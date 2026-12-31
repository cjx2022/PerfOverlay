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

        // v1.2.5 新增两项（默认关闭；关闭时不建探针、不占资源）：
        // CS = CPU 频率（观察游戏里是否降频），CTOP = 最忙单核占用（单线程瓶颈）。
        [DataMember(Order = 51)] public bool ShowCpuFreq = false;
        [DataMember(Order = 52)] public bool ShowCorePeak = false;

        // v1.2.5 设置面板主题：Sky / Mint / Sakura / Sea / Dusk / Latte / Aurora
        [DataMember(Order = 53)] public string PanelTheme = "Sky";

        /// <summary>
        /// FT 帧时：相邻两次 Present 的间隔（毫秒），取 1 秒窗口的中位数。
        /// 0.9.8 起取代原来的「显示延迟」——出屏延迟在独立翻转 / 全屏独占下系统不上报，
        /// 而帧时与 FPS 同源，任何路径都有值。
        ///
        /// JSON 键名沿用旧的 ShowDisplayLatency：DataContractJsonSerializer 按 Name 匹配，
        /// 老配置里那一格的开关状态会原样接过来，升级后不会凭空多出一项、也不会丢选择。
        /// </summary>
        [DataMember(Name = "ShowDisplayLatency", Order = 29)] public bool ShowFrameTime = false;

        /// <summary>配置结构版本。1 = CT/GT 已拆分；2 = 新增波动线（老配置升级默认开启）。</summary>
        [DataMember(Order = 27)] public int SchemaVersion = 2;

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
        // 浮窗文字色：十六进制色（默认 #FFFFFF 白，不跟随），或 "theme" = 随面板主题
        // （取 PanelTheme<X>Text，切主题 / 明暗自动跟随）。
        [DataMember(Order = 19)] public string TextColor = "#FFFFFF";
        /// <summary>是否给文字加描边（关掉后只剩纯色文字）。</summary>
        [DataMember(Order = 20)] public bool ShowOutline = true;

        /// <summary>
        /// 波动线：在文字下方画一条与文字等宽的 FPS 曲线（整条只画 FPS），
        /// 显示最近约 5 分钟的走势。颜色与数值文字一致，描边口径同文字（默认白线包黑边）。
        /// 新对象默认开；老配置由 Migrate 的 SchemaVersion&lt;2 分支补开。
        /// </summary>
        [DataMember(Order = 54)] public bool ShowSparkline = true;

        /// <summary>
        /// 显示 / 隐藏浮窗的全局热键，形如 "Ctrl+Alt+P"。空串 = 不设。
        /// 旧配置文件里没有这个字段，反序列化后会是 null，用之前一律判空。
        /// </summary>
        [DataMember(Order = 21)] public string Hotkey = "";

        // ---- v1.2.0：显示项顺序与自定义名称 ----
        /// <summary>
        /// 浮窗显示项的顺序，逗号分隔的 key 列表，如 "fps,low,cpu,mem"。
        ///
        /// 空串 = 用内置默认顺序（与 v1.1.0 完全一致），所以老配置升级后不会突然换排列。
        /// 解析时按 MetricKeys 的白名单过滤，未知 key 直接丢掉；缺的项自动补到末尾 ——
        /// 手改配置少写一项，不该让那一项从浮窗上消失。
        /// </summary>
        [DataMember(Order = 40)] public string ItemOrder = "";

        // 浮窗上的自定义名称。空串 = 用内置默认名（FPS / low(1%) / CPU …）。
        // 单独字段而不是 Dictionary：DataContractJsonSerializer 对字典的序列化是键值数组，
        // 手改不直观，而且缺字段时的默认值也不好控。
        [DataMember(Order = 41)] public string NameFps = "";
        [DataMember(Order = 42)] public string NameLowFps = "";
        [DataMember(Order = 43)] public string NameFrameTime = "";
        [DataMember(Order = 44)] public string NameCpu = "";
        [DataMember(Order = 45)] public string NameMemory = "";
        [DataMember(Order = 46)] public string NameVram = "";
        [DataMember(Order = 47)] public string NameGpu = "";
        [DataMember(Order = 48)] public string NameCpuTemp = "";
        [DataMember(Order = 49)] public string NameGpuTemp = "";
        [DataMember(Order = 50)] public string NameClock = "";
        [DataMember(Order = 54)] public string NameCpuFreq = "";
        [DataMember(Order = 55)] public string NameCorePeak = "";

        /// <summary>显示项 key 的白名单与默认顺序（也是默认名称的索引）。</summary>
        public static readonly string[] MetricKeys =
        {
            "fps", "low", "ft", "cpu", "mem", "vram", "gpu", "ct", "gt", "clock",
            "cf", "top"
        };

        /// <summary>浮窗上的默认标签。时间块没有标签，给空串。</summary>
        public static string DefaultMetricName(string key)
        {
            switch (key)
            {
                case "fps": return "FPS";
                case "low": return "low(1%)";
                case "ft": return "FT";
                case "cpu": return "CPU";
                case "mem": return "MEM";
                case "vram": return "VRAM";
                case "gpu": return "GPU";
                case "ct": return "CT";
                case "gt": return "GT";
                case "cf": return "CS";
                case "top": return "CTOP";
                default: return "";
            }
        }

        /// <summary>按 ItemOrder 解析出的完整顺序（白名单过滤 + 缺项补末尾）。</summary>
        public List<string> OrderedKeys()
        {
            var result = new List<string>();
            if (!string.IsNullOrEmpty(ItemOrder))
            {
                string[] parts = ItemOrder.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string k = (parts[i] ?? "").Trim().ToLowerInvariant();
                    if (k.Length == 0) continue;
                    if (Array.IndexOf(MetricKeys, k) < 0) continue;
                    if (result.Contains(k)) continue;
                    result.Add(k);
                }
            }
            for (int i = 0; i < MetricKeys.Length; i++)
            {
                if (!result.Contains(MetricKeys[i])) result.Add(MetricKeys[i]);
            }
            return result;
        }

        public void SetOrder(IList<string> keys)
        {
            if (keys == null || keys.Count == 0) { ItemOrder = ""; return; }
            var clean = new List<string>();
            for (int i = 0; i < keys.Count; i++)
            {
                string k = (keys[i] ?? "").Trim().ToLowerInvariant();
                if (Array.IndexOf(MetricKeys, k) >= 0 && !clean.Contains(k)) clean.Add(k);
            }
            ItemOrder = string.Join(",", clean.ToArray());
        }

        /// <summary>取某项的浮窗显示名：自定义优先，空则回落默认名。</summary>
        public string DisplayName(string key)
        {
            string v = null;
            switch (key)
            {
                case "fps": v = NameFps; break;
                case "low": v = NameLowFps; break;
                case "ft": v = NameFrameTime; break;
                case "cpu": v = NameCpu; break;
                case "mem": v = NameMemory; break;
                case "vram": v = NameVram; break;
                case "gpu": v = NameGpu; break;
                case "ct": v = NameCpuTemp; break;
                case "gt": v = NameGpuTemp; break;
                case "clock": v = NameClock; break;
                case "cf": v = NameCpuFreq; break;
                case "top": v = NameCorePeak; break;
            }
            if (string.IsNullOrEmpty(v)) return DefaultMetricName(key);
            return v;
        }

        /// <summary>
        /// 自定义名的原始值（未设置时为空串）。与 <see cref="DisplayName"/> 的区别是**不回落默认名** ——
        /// 自检要先把用户的原值存下来、改完再放回去，拿到 "FPS" 这种回落值是还不回去的。
        /// </summary>
        public string RawName(string key)
        {
            switch (key)
            {
                case "fps": return NameFps ?? "";
                case "low": return NameLowFps ?? "";
                case "ft": return NameFrameTime ?? "";
                case "cpu": return NameCpu ?? "";
                case "mem": return NameMemory ?? "";
                case "vram": return NameVram ?? "";
                case "gpu": return NameGpu ?? "";
                case "ct": return NameCpuTemp ?? "";
                case "gt": return NameGpuTemp ?? "";
                case "clock": return NameClock ?? "";
                case "cf": return NameCpuFreq ?? "";
                case "top": return NameCorePeak ?? "";
                default: return "";
            }
        }

        public void SetDisplayName(string key, string value)
        {
            string v = value == null ? "" : value.Trim();
            switch (key)
            {
                case "fps": NameFps = v; break;
                case "low": NameLowFps = v; break;
                case "ft": NameFrameTime = v; break;
                case "cpu": NameCpu = v; break;
                case "mem": NameMemory = v; break;
                case "vram": NameVram = v; break;
                case "gpu": NameGpu = v; break;
                case "ct": NameCpuTemp = v; break;
                case "gt": NameGpuTemp = v; break;
                case "clock": NameClock = v; break;
                case "cf": NameCpuFreq = v; break;
                case "top": NameCorePeak = v; break;
            }
        }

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
                || ShowClock || ShowGpu || ShowCpuTemp || ShowGpuTemp || ShowFrameTime
                || ShowCpuFreq || ShowCorePeak;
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

            if (s.SchemaVersion < 2)
            {
                // 1.3.0 起有波动线。旧配置里没有这个字段，反序列化出来是 false，
                // 但它是外观增强的默认项（和描边一样默认开），这里补成 true 并落版本号；
                // 之后用户手动关掉就会以 false 存盘（版本已是 2），不会再被强行打开。
                s.ShowSparkline = true;
                s.SchemaVersion = 2;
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

            // 1.2.5 起有面板主题。非法值 / 旧配置缺字段（null）一律回落晴空，
            // 开发期旧材质名（Acrylic 等）在这里一并迁到相近主题。
            s.PanelTheme = Views.PanelTheme.Normalize(s.PanelTheme);

            // 1.2.5 起文字色多一档 "theme"（随主题）与七档主题预设 token（sky..aurora）；
            // 空值回落白，十六进制统一大写。
            if (string.IsNullOrEmpty(s.TextColor)) s.TextColor = "#FFFFFF";
            else if (Views.PanelTheme.IsTextFollow(s.TextColor)) s.TextColor = Views.PanelTheme.TextFollow;
            else if (Views.PanelTheme.IsPreset(s.TextColor))
                s.TextColor = Views.PanelTheme.PresetMode(s.TextColor).ToLowerInvariant();
            else
            {
                string up = s.TextColor.Trim().ToUpperInvariant();
                // 开发期（未发布）的旧五色槽位迁移到最接近的主题预设
                switch (up)
                {
                    case "#FFD84D": case "#FF9F45": s.TextColor = "latte"; break;
                    case "#5CE1E6": s.TextColor = "sea"; break;
                    case "#7DFF9E": s.TextColor = "mint"; break;
                    case "#101418": s.TextColor = "#FFFFFF"; break;
                    default: s.TextColor = up; break;
                }
            }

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
