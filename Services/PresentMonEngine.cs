using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PerfOverlay.Services
{
    public struct FrameSnapshot
    {
        public bool Available;
        public double Fps;
        public double LowFps;
        public int FrameCount;      // 统计窗口内的帧数
        public string TargetProcess;
        public string Message;
    }

    /// <summary>
    /// 帧数 / 1% Low 采集引擎。
    ///
    /// ── 数据来源 ────────────────────────────────────────────────
    /// ETW 的 Microsoft-Windows-DXGI provider 里，每次 SwapChain::Present 都有一条记录。
    /// 自己解析 EVENT_RECORD 要处理布局与 provider 版本差异，容易写错且难验证；
    /// 所以调用 Intel 开源的 PresentMon（MIT），只做子进程 + CSV 解析。
    /// 需要「管理员」或「Performance Log Users」组成员权限，否则报
    /// "failed to start trace session: access denied"。无权限时不启动、显示 N/A，绝不编数据。
    ///
    /// ── 1% Low 的口径（重点）────────────────────────────────────
    /// 定义：取最近 10 秒内所有帧的**帧时间**，按从大到小排序，取最慢的 1%
    ///       （至少 1 帧），求这些帧的**平均帧时间**，再 1000 / 平均 = 1% Low FPS。
    /// 与 CapFrameX / MSI Afterburner 的 "1% Low" 一致（用的是平均值法）。
    ///
    /// 三个容易踩错的地方，这里都处理了：
    /// 1) 必须用「帧时间」而不是「帧率」排序。按 FPS 排序再取 1% 会严重高估，
    ///    因为 1000/ms 是非线性的。
    /// 2) 不能只取第 99 百分位那一个点（P99），单点会被一次尖刺带偏；
    ///    业内口径是对最差 1% 取平均。
    /// 3) 一帧记录必须只来自一个 swapchain。多 swapchain（帧生成、覆盖层）
    ///    会把同一时刻的多次 present 重复计数，FPS 直接翻倍。这里按 PID + swapchain
    ///    分组，只统计该进程记录数最多的那条链。
    ///
    /// 帧时间优先取 CSV 的 msBetweenPresents；缺失（0/空）时退回用相邻
    /// TimeInSeconds 的差值，避免整段数据被判为无效。
    /// </summary>
    public sealed class PresentMonEngine : IDisposable
    {
        private const double FpsWindowSeconds = 1.0;    // FPS 统计窗
        private const double LowWindowSeconds = 10.0;   // 1% Low 统计窗
        private const int MinFramesForFps = 4;
        private const int MinFramesForLow = 100;        // 少于 100 帧谈 1% 没有意义
        private const double Percentile = 0.01;         // 1%
        private const double StaleSeconds = 2.5;        // 超过这个时间没新帧就判为停止提交

        private readonly object _gate = new object();
        private readonly string _exePath;

        // 备用采集器（PresentMon 1.10）。两个版本的 CSV 列名与指标口径一致，
        // 唯一的差别是命令行横线数量和 2.x 才有的缓冲参数，见 BuildArgs()。
        private readonly string _exePathAlt;
        private bool _useAlt;

        private Process _proc;

        // 本次 PresentMon 子进程使用的 ETW 会话名。必须每次启动都不同：
        // 进程被强杀（RecycleIfStarved / 应用退出）时内核会话不会被回收，
        // 固定名字下一次启动会撞 0xC0000035（对象名冲突），会话起不来、一帧都收不到，
        // 而 PresentMon 进程本身还活着，看起来「一切正常」却永远 N/A。
        // 会话名唯一 + Stop() 里主动清理，两头都不留残留。
        private string _sessionName = "";

        // PID → (swapchain 地址 → 帧队列)
        private readonly Dictionary<int, Dictionary<ulong, FrameQueue>> _queues
            = new Dictionary<int, Dictionary<ulong, FrameQueue>>();

        private int _targetPid;
        private string _targetName = "";
        private int _lastSeenPid;

        // PID → PresentMon 报的进程名（Application 列，如 "msedge.exe"）。
        // Chromium/Electron 系是多进程架构：持有前台窗口的进程不调用 Present，
        // 真正出帧的是同名的 GPU 进程。所以按 PID 找不到时必须能按名字回落。
        private readonly Dictionary<int, string> _appNameOf = new Dictionary<int, string>();

        // PID → 最后一次收到该进程帧行的「墙钟」秒数。
        // 清理队列必须用这个，绝不能用 TimeInSeconds：那是相对采集起点的秒数，
        // 跟 Environment.TickCount 不在同一时钟域，相减会把所有队列误判成过期。
        private readonly Dictionary<int, double> _lastWallOf = new Dictionary<int, double>();

        // 最后一次真正收到帧行的「墙钟」时刻。
        // 不能用 TimeInSeconds 跟系统时钟比：PresentMon 的 TimeInSeconds 是相对
        // 采集起点的秒数，量级与 Environment.TickCount 完全不同，直接相减会得出
        // 荒谬的过期判断。所以另外记一个本地时钟。
        private double _lastFrameWall;

        // header 索引（动态解析，不假设列序）。-1 表示该列不存在。
        private int _idxApp = -1;
        private int _idxPid = -1;
        private int _idxBetween = -1;
        private int _idxTime = -1;
        private int _idxSwapChain = -1;

        private string _lastError = "";

        // ── 通路自愈 ──────────────────────────────────────────────────────
        // 症状：PresentMon 进程活着、CPU 几乎不涨、stdout 连 CSV 表头都不吐。
        // 成因：内核 ETW 会话被历史残留堵死（实测重启系统后立刻恢复）。
        // 判据：只认「连表头都没有」——有表头说明管道是通的，此时零帧是目标进程
        //       自己的事，绝不能去动系统会话。
        private Thread _watchdog;
        private DateTime _startedAtUtc;   // 当前这一轮采集的启动时刻（诊断用）

        // ── 环形缓冲 ──────────────────────────────────────────────────────
        // PresentMon 默认 present 事件缓冲只有 2048（KB）。本机实测：默认值下 10 秒
        // 丢了 76465 个事件（stderr 明确报 "N ETW events were lost"），PresentMon
        // 一行帧都吐不出来，浮窗永远 N/A —— 而进程本身活得好好的、CPU 一动不动，
        // 看起来像「没在采集」，实际上是「采到了全被丢了」。
        // 所以默认给 32768，并在检测到丢事件时翻倍（上限 131072）。
        private int _bufferSize = DefaultBufferSize;
        private int _lostEvents;

        private const int DefaultBufferSize = 32768;
        private const int MinBufferSize = 2048;
        private const int MaxBufferSize = 131072;

        /// <summary>本次会话丢弃的 ETW 事件数（0 表示没丢）。诊断 N/A 的关键指标。</summary>
        public int LostEvents { get { lock (_gate) { return _lostEvents; } } }

        /// <summary>当前使用的环形缓冲大小（KB）。</summary>
        public int BufferSize { get { return _bufferSize; } }

        public bool IsRunning
        {
            get { var p = _proc; return p != null && !p.HasExited; }
        }

        public string LastError { get { return _lastError; } }
        public string ExePath { get { return _exePath; } }
        public bool PresentMonFound { get { return File.Exists(CurrentExe); } }

        /// <summary>最近一条帧行里出现的 PID（回放诊断用）。</summary>
        public int LastSeenPid { get { lock (_gate) { return _lastSeenPid; } } }

        /// <summary>当前队列概况：每个 PID 累计多少帧。诊断「PresentMon 到底有没有在出数据」用。</summary>
        public string QueueStat
        {
            get
            {
                lock (_gate)
                {
                    if (_queues.Count == 0) return "(空)";
                    var sb = new StringBuilder();
                    foreach (var kv in _queues)
                    {
                        int n = 0;
                        foreach (var c in kv.Value.Values) n += c.Count;
                        if (sb.Length > 0) sb.Append(' ');
                        string nm;
                        sb.Append(kv.Key);
                        if (_appNameOf.TryGetValue(kv.Key, out nm) && nm.Length > 0)
                            sb.Append('(').Append(NormalizeAppName(nm)).Append(')');
                        sb.Append(':').Append(n);
                    }
                    return sb.ToString();
                }
            }
        }

        /// <summary>当前目标 PID（诊断用）。</summary>
        public int TargetPid { get { lock (_gate) { return _targetPid; } } }

        /// <summary>所有进程累计解析到的帧数（不区分目标）。0 就是「一帧都没收到」。</summary>
        public int TotalFrames
        {
            get
            {
                lock (_gate)
                {
                    int n = 0;
                    foreach (var kv in _queues)
                        foreach (var c in kv.Value.Values) n += c.Count;
                    return n;
                }
            }
        }

        /// <summary>已登记的进程数（PresentMon 至少解析出过它的 Application 名）。</summary>
        public int QueueCount { get { lock (_gate) { return _queues.Count; } } }

        /// <summary>PresentMon 子进程 PID，0 表示当前没有存活子进程。</summary>
        public int ProcPid
        {
            get
            {
                try
                {
                    var p = _proc;
                    return (p != null && !p.HasExited) ? p.Id : 0;
                }
                catch (Exception) { return 0; }
            }
        }

        /// <summary>本次会话名（诊断用）。</summary>
        public string SessionName { get { return _sessionName; } }

        /// <summary>采集器自动切换的记录；为空表示一路正常。</summary>
        public string EngineNote { get { lock (_gate) { return _engineNote; } } }

        // PresentMon 的 stderr 全文（不只是拿来判失败）：provider 启用了几个、
        // 哪些被拒绝、丢了多少事件，全都只在这里出现。诊断 N/A 必须能看到它。
        private readonly StringBuilder _errText = new StringBuilder();

        // stdout 原始行（前几条）：区分「PM 一行都没吐」和「吐了但解析器不认」。
        private readonly StringBuilder _rawText = new StringBuilder();
        private int _rawCount;

        /// <summary>stdout 收到过多少行（含表头）。</summary>
        public int RawLineCount { get { lock (_gate) { return _rawCount; } } }

        /// <summary>stdout 前 4 行原文。</summary>
        public string RawLines { get { lock (_gate) { return _rawText.ToString(); } } }

        /// <summary>PresentMon stderr 最近 4KB 原文。</summary>
        public string ErrorText { get { lock (_gate) { return _errText.ToString(); } } }

        /// <summary>诊断用：整段替换 PresentMon 命令行（null/空 = 用生产参数）。</summary>
        public string ArgsOverride { get; set; }

        /// <summary>子进程退出码；还没退出返回 int.MinValue。诊断「静默退出」用。</summary>
        public int LastExitCode
        {
            get
            {
                try
                {
                    var p = _proc;
                    if (p == null) return int.MinValue;
                    return p.HasExited ? p.ExitCode : int.MinValue;
                }
                catch (Exception) { return int.MinValue; }
            }
        }

        public PresentMonEngine(string exePath, string exePathAlt = null)
        {
            _exePath = exePath;
            _exePathAlt = exePathAlt;
        }

        /// <summary>当前实际使用的采集器路径。</summary>
        private string CurrentExe
        {
            get { return _useAlt && HasAlt ? _exePathAlt : _exePath; }
        }

        /// <summary>备用采集器是否可用。</summary>
        public bool HasAlt
        {
            get { return !string.IsNullOrEmpty(_exePathAlt) && File.Exists(_exePathAlt); }
        }

        /// <summary>当前采集器标识，用于界面/诊断文案。</summary>
        public string EngineName
        {
            get { return _useAlt && HasAlt ? "备用 1.10" : "主 2.6"; }
        }

        /// <summary>当前是否在用备用采集器。</summary>
        public bool UsingAlt { get { return _useAlt && HasAlt; } }

        /// <summary>前台进程变化时调用。只统计该进程的 present，避免把浮窗自己也算进去。</summary>
        public void SetTarget(int pid, string name)
        {
            lock (_gate)
            {
                if (pid != _targetPid)
                {
                    _targetPid = pid;
                    _targetName = name ?? "";
                }
            }
        }

        public bool Start()
        {
            if (!PresentMonFound)
            {
                _lastError = "未找到 PresentMon.exe（应位于程序目录 tools\\PresentMon.exe）";
                return false;
            }
            if (IsRunning) return true;
            bool ok = StartProcess();
            if (ok) StartWatchdog();
            return ok;
        }

        /// <summary>
        /// 清掉同目录下残留的 PresentMon 进程。
        ///
        /// 为什么必须有这一步：Stop() 里一旦 Kill() 抛异常（进程句柄已失效、权限被抢、
        /// 或进程正好在建会话），那个子进程就没人管了 —— _proc 已经被置空，它成了孤儿，
        /// 却还占着一个 ETW 会话。两个会话同时订阅同一个 DXGI provider 时，**双方都收不到
        /// 事件**（实测两个进程的 CPU 都停在 0.0x 秒不动），表现就是「进程活着、权限也够、
        /// 却永远 N/A」，而且每 60 秒还会再叠一个进来。
        ///
        /// 只杀 exe 路径与本程序完全一致的那个：别的软件也带 PresentMon 时不能误伤；
        /// 路径读不到时（受保护进程）一律跳过，宁可漏杀不可错杀。
        /// </summary>
        private void KillOrphans()
        {
            try
            {
                // 主备两个二进制同名不同目录，收尸时要按路径精确比对，
                // 只认本程序释放出去的那两个，绝不波及用户自己的 PresentMon。
                var ours = new List<string>();
                foreach (string cand in new[] { _exePath, _exePathAlt })
                {
                    try { if (!string.IsNullOrEmpty(cand) && File.Exists(cand)) ours.Add(Path.GetFullPath(cand)); }
                    catch (Exception) { }
                }
                if (ours.Count == 0) return;

                var all = Process.GetProcessesByName("PresentMon");
                foreach (var q in all)
                {
                    try
                    {
                        string path = "";
                        try { if (q.MainModule != null) path = q.MainModule.FileName; }
                        catch (Exception) { path = ""; }
                        if (path.Length == 0) continue;
                        string full = Path.GetFullPath(path);
                        bool mine = false;
                        foreach (string cand in ours)
                        {
                            if (string.Equals(full, cand, StringComparison.OrdinalIgnoreCase)) { mine = true; break; }
                        }
                        if (!mine) continue;
                        if (_proc != null && q.Id == _proc.Id) continue;

                        ForceKill(q);
                    }
                    catch (Exception) { }
                    finally
                    {
                        try { q.Dispose(); } catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 把系统里所有本程序留下的 ETW 会话清掉。
        ///
        /// 为什么非清不可：强杀进程不会让内核回收 trace session。残留会话会和新会话
        /// 一起订阅同一个 DXGI present provider，**双方都收不到事件** —— 实测能堆到
        /// 三条（PerfOverlay_0583ba2c03 / 526acc0797 / 8398ef0f3d 同时存在，而当时
        /// 只有一个采集进程在跑）。表现就是界面上永远 N/A，进程却活得好好的、
        /// CPU 一动不动，重启程序也不会好（会话不随进程退出）。
        ///
        /// 不依赖 --terminate_existing_session：那条路径在强杀场景下经常清不掉。
        /// 直接问系统 logman 要会话清单，只认自己的 PerfOverlay_ 前缀，绝不碰别人的。
        /// </summary>
        private void StopStaleSessions(bool deep = false)
        {
            var names = new List<string>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "logman.exe",
                    Arguments = "query -ets",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.Default   // 中文系统的表头是 GBK
                };
                using (var q = Process.Start(psi))
                {
                    if (q == null) return;
                    string text = q.StandardOutput.ReadToEnd();
                    q.WaitForExit(3000);
                    foreach (Match m in StaleSessionRe.Matches(text))
                        if (!names.Contains(m.Value)) names.Add(m.Value);

                    // 深度清理只碰自己的命名空间，绝不碰系统会话。
                    //
                    // 曾经怀疑 "NT Kernel Logger" 有两条是残留元凶，实测不成立：
                    // 全新重启后依然两条（logman 对一个内核会话会重复列一次）。
                    // 停它对采集没有任何帮助，反而会打断系统/第三方正在用的追踪，
                    // 所以这里只把它记进诊断，不动手。
                    if (deep)
                    {
                        foreach (Match m in LegacyPmSessionRe.Matches(text))
                            if (!names.Contains(m.Value)) names.Add(m.Value);

                        _diagSessions = SummarizeSessions(text);
                    }
                }
            }
            catch (Exception) { return; }

            foreach (string name in names)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "logman.exe",
                        Arguments = "stop \"" + name + "\" -ets",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var s = Process.Start(psi))
                    {
                        if (s != null) s.WaitForExit(2000);
                    }
                }
                catch (Exception) { }
            }
        }

        /// <summary>把 logman 清单压成一行摘要：只看我们自己相关的那几条。</summary>
        private static string SummarizeSessions(string text)
        {
            var hit = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.IndexOf("PerfOverlay", StringComparison.OrdinalIgnoreCase) < 0
                    && line.IndexOf("PresentMon", StringComparison.OrdinalIgnoreCase) < 0) continue;
                int sp = line.IndexOf("  ", StringComparison.Ordinal);
                hit.Add(sp > 0 ? line.Substring(0, sp).Trim() : line);
            }
            return hit.Count == 0 ? "" : string.Join(" / ", hit.ToArray());
        }

        /// <summary>
        /// 采集通路看门狗。
        ///
        /// 盯的是一件事：PresentMon 起来之后，**有没有吐出 CSV 表头**。
        /// 表头是它建会话成功后的第一行输出，跟有没有帧无关 —— 所以这是一个
        /// 干净的「通路是否活着」信号。表头都不出，只可能是 ETW 采集链路被堵死。
        ///
        /// 堵死时 PresentMon 不会报错、不会退出、CPU 停在 0.0x 秒，界面上永远 N/A，
        /// 而且重启程序也没用（会话不随进程退出），实测只有重启系统才恢复。
        /// 这里把「重启系统」这一步自动化：停掉采集进程 → 深清会话 → 重新拉起。
        ///
        /// 只做一轮：如果深清之后还是不出表头，那不是残留问题，继续折腾只会
        /// 反复开关系统 trace 会话，代价大于收益，留给诊断报告说话。
        /// </summary>
        private void StartWatchdog()
        {
            StopWatchdog();
            var t = new Thread(WatchdogLoop);
            t.IsBackground = true;
            t.Name = "PresentMonWatchdog";
            _watchdog = t;
            t.Start();
        }

        private void StopWatchdog()
        {
            _watchdog = null;   // 线程自己看到引用变了就退出
        }

        private void WatchdogLoop()
        {
            Thread self = Thread.CurrentThread;

            // 三级递进，每一级给 12 秒证明自己。
            // 判据只有一个：PresentMon 有没有吐出 CSV 表头。表头是建会话成功后
            // 的第一行输出，跟有没有帧无关 —— 所以它是干净的「通路是否活着」信号。
            if (WaitOrGiveUp(self, 12)) return;

            // ① 主采集器完全没反应 → 换备用采集器（只换二进制，解析管线一字不改）
            if (HasAlt && !_useAlt)
            {
                Note("主采集器无输出，已自动切换到备用采集器");
                _useAlt = true;
                RestartCore();
                if (WaitOrGiveUp(self, 12)) { Settle(); return; }
            }

            // ② 备用也不行 → 清残留会话，回到主采集器再试一次
            Note("备用采集器也无输出，已清理残留会话后重试主采集器");
            _useAlt = false;
            StopStaleSessions(true);
            RestartCore();
            if (WaitOrGiveUp(self, 12)) { Settle(); return; }

            // ③ 两个都不行：收手。继续折腾只会反复开关系统 trace 会话，
            //    代价大于收益，把现场留下来供诊断。
            Note("主用与备用采集器均无输出"
                 + (_diagSessions.Length > 0 ? "；当时会话：" + _diagSessions : "")
                 + "；建议重启系统后再试");
        }

        /// <summary>
        /// 等通路恢复。返回 true 表示不必再往下走了 ——
        /// 要么表头已经出来了，要么看门狗被停/进程已退出。
        /// </summary>
        private bool WaitOrGiveUp(Thread self, int seconds)
        {
            for (int i = 0; i < seconds / 2; i++)
            {
                Thread.Sleep(2000);
                if (!ReferenceEquals(_watchdog, self)) return true;
                var p = _proc;
                if (p == null) return true;
                if (RawLineCount > 0) return true;
                try { if (p.HasExited) return true; } catch (Exception) { return true; }
            }
            return false;
        }

        private void RestartCore()
        {
            var p = _proc;
            _proc = null;
            if (p != null)
            {
                try { ForceKill(p); } catch (Exception) { }
                try { p.Dispose(); } catch (Exception) { }
            }
            Thread.Sleep(400);
            StartProcess();
        }

        /// <summary>写一条采集器状态说明（与 _lastError 分开：这不是故障，是切换记录）。</summary>
        private void Note(string text)
        {
            lock (_gate) { _engineNote = text; }
            try { App.LogInfo("Capture", text + "（当前：" + EngineName + "）"); } catch (Exception) { }
        }

        /// <summary>通路恢复后把切换记录收掉，避免界面一直挂着历史提示。</summary>
        private void Settle()
        {
            if (RawLineCount <= 0) return;
            lock (_gate) { if (!string.IsNullOrEmpty(_engineNote)) _engineNote = ""; }
        }

        // 会话名统一是 PerfOverlay_ + 10 位十六进制（见 StartProcess）。
        private static readonly Regex StaleSessionRe =
            new Regex(@"PerfOverlay_[0-9a-fA-F]{10}", RegexOptions.Compiled);

        // 早期版本用过不带随机后缀、甚至让 PresentMon 自取名的会话。
        // 这些残留同样会堵死新会话，但 PerfOverlay_[hex10] 的正则扫不到它们，
        // 于是「清过了却还是没清干净」。深清时按前缀兜底扫一遍。
        private static readonly Regex LegacyPmSessionRe =
            new Regex(@"(?im)^\s*((?:PerfOverlay|PresentMon)\w*)", RegexOptions.Compiled);

        // 最近一次深清时看到的会话清单（只用于报错文案，不做任何停止动作）。
        private string _diagSessions = "";

        // 采集器切换记录（主→备、清会话等），与故障 _lastError 分开存。
        private string _engineNote = "";

        /// <summary>
        /// 杀不干净就再来一次：Kill() 抛异常时退回 taskkill /F。
        /// 返回 true 表示进程确实已经退出 —— 调用方必须用这个返回值判断，
        /// 不能假定 Kill() 成功。
        /// </summary>
        private static bool ForceKill(Process p)
        {
            if (p == null) return true;
            try
            {
                if (p.HasExited) return true;
                p.Kill();
                if (p.WaitForExit(2000)) return true;
            }
            catch (Exception) { }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = "/F /PID " + p.Id,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var t = Process.Start(psi))
                {
                    if (t != null) t.WaitForExit(2500);
                }
                return p.WaitForExit(1500);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 按当前引擎拼命令行。
        ///
        /// 2.x 与 1.x 只差两处，但两处都致命：
        ///   ① 参数前缀：1.x 是单横线（-output_stdout），传双横线会被当成未知参数直接退出；
        ///   ② 参数本身也不同名：1.x 没有 -v1_metrics（默认就是 v1 指标）、
        ///      没有 -no_console_stats（控制台统计开关叫 -no_top）、
        ///      没有 --set_circular_buffer_size（2.x 才引入的环形缓冲）。
        /// 还有一个反直觉的坑：1.x 的 -no_csv 与 -output_stdout **互斥**，一起给会让
        /// stdout 失效（stderr 只留一句 warning，stdout 只剩 Started/Stopped recording），
        /// 所以绝不能加 -no_csv。实测单独给 -output_stdout 不会在工作目录留 CSV 文件。
        /// 会话名与进程过滤两边同名，可以共用。
        ///
        /// 指标口径不受影响：CSV 列名两边一致，解析管线一行都不用改。
        /// </summary>
        private string BuildArgs()
        {
            if (!string.IsNullOrEmpty(ArgsOverride)) return ArgsOverride.Replace("{session}", _sessionName);

            if (_useAlt && HasAlt)
                return "-output_stdout -no_top "
                     + "-session_name " + _sessionName + " -exclude PerfOverlay.exe";

            return "--output_stdout --no_console_stats --v1_metrics "
                 + "--set_circular_buffer_size " + _bufferSize + " "
                 + "--session_name " + _sessionName + " --exclude PerfOverlay.exe";
        }

        private bool StartProcess()
        {
            try
            {
                // 先清场：上一轮留下的孤儿会和新会话抢同一个 provider，两个都收不到帧
                KillOrphans();
                // 再把内核里残留的旧会话停掉 —— 僵尸会话比僵尸进程更难发现：
                // 进程列表里只有一个 PresentMon，logman 里却有仨。
                StopStaleSessions();

                _lostEvents = 0;
                _errText.Length = 0;
                _rawText.Length = 0;
                _rawCount = 0;

                _sessionName = "PerfOverlay_" + Guid.NewGuid().ToString("N").Substring(0, 10);
                string exe = CurrentExe;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    // ── 不要加 --exclude_dropped ──────────────────────────────
                    // PresentMon 把「没追踪到真正显示到屏幕」的帧判为 Dropped=1。
                    // 而 Independent Flip / 覆盖层 / Electron 这类路径上，
                    // msUntilDisplayed 与 msBetweenDisplayChange 恒为 0，追踪不到显示环节，
                    // 于是**每一帧都是 Dropped=1**。带上 --exclude_dropped 就会把整段帧
                    // 全部剔除，stdout 只剩表头，队列永远是空的 —— 表现为「提权了也拿不到帧数」。
                    // 这里统计的是 present 率（与主流 FPS 计数器口径一致），所以不剔除。
                    //
                    // 会话名每次唯一：靠 --stop_existing_session 清残留并不可靠（实测清不掉的
                    // 僵死会话会让之后每次启动都报 0xC0000035，帧数永久 N/A）。
                    // 残留由 Stop() 里 PresentMon 自带的 --terminate_existing_session 收尾。
                    Arguments = BuildArgs(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                };

                var p = new Process { StartInfo = psi };
                var sbErr = new StringBuilder();

                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    int lost;
                    bool overflow = TryReadLostEvents(e.Data, out lost);
                    lock (_gate)
                    {
                        if (sbErr.Length < 800) sbErr.AppendLine(e.Data);
                        if (_errText.Length < 4096) _errText.AppendLine(e.Data);
                        if (overflow && lost > 0)
                        {
                            _lostEvents = lost;
                            // 缓冲被写爆：翻倍，这一次会话已经丢的数据救不回来，
                            // 但下一次重启（RecycleIfStarved 60 秒）就能用更大的缓冲。
                            if (_bufferSize < MaxBufferSize) _bufferSize *= 2;
                        }
                    }
                };
                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (_gate)
                    {
                        _rawCount++;
                        if (_rawCount <= 4 && _rawText.Length < 1200)
                            _rawText.AppendLine(e.Data.Length > 400 ? e.Data.Substring(0, 400) + "…" : e.Data);
                    }
                    HandleLine(e.Data);
                };

                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                _proc = p;
                _startedAtUtc = DateTime.UtcNow;

                // 1.6 秒后仍未存活，把 stderr 当失败原因记下来（access denied 就在这里）
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Thread.Sleep(1600);
                        if (p.HasExited)
                        {
                            lock (_gate)
                            {
                                _lastError = sbErr.Length > 0
                                    ? sbErr.ToString().Trim()
                                    : ("PresentMon 退出码 " + p.ExitCode);
                            }
                        }
                    }
                    catch (Exception) { }
                });

                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return false;
            }
        }

        // ------------------------------------------------------------------
        // CSV 解析
        // ------------------------------------------------------------------

        /// <summary>
        /// 把一行 CSV 喂进解析管线。生产路径是 PresentMon 的 stdout，
        /// 诊断路径是回放录好的 CSV —— 两条路走同一份代码，回放才能证明解析没问题。
        /// </summary>
        public void FeedLine(string line)
        {
            HandleLine(line);
        }

        private void HandleLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;

            if (line.StartsWith("Application,", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ProcessID,", StringComparison.OrdinalIgnoreCase))
            {
                ParseHeader(line);
                return;
            }

            // ── 热路径：不做 string.Split ────────────────────────────────
            // v1_metrics 的 CSV 有二十多列，每帧 Split 一次会分配一个数组 + 二十多个子串。
            // 300fps 下就是每秒近七千次分配，是常驻进程里最大的一处 GC 来源。
            // 这里只扫描一遍逗号，把用得到的几列位置记下来，按需切片（每帧 2 个字符串）。
            int pidStart = -1, pidLen = 0;
            int msStart = -1, msLen = 0;
            int tStart = -1, tLen = 0;
            int chStart = -1, chLen = 0;
            int appStart = -1, appLen = 0;

            int col = 0, start = 0, total = line.Length;
            for (int i = 0; i <= total; i++)
            {
                if (i < total && line[i] != ',') continue;

                if (col == _idxPid) { pidStart = start; pidLen = i - start; }
                else if (col == _idxBetween) { msStart = start; msLen = i - start; }
                else if (col == _idxTime) { tStart = start; tLen = i - start; }
                else if (col == _idxSwapChain) { chStart = start; chLen = i - start; }
                else if (col == _idxApp) { appStart = start; appLen = i - start; }

                col++;
                start = i + 1;
            }

            // 没有表头时退回「第二列是 PID」的约定
            if (pidStart < 0) { pidStart = 0; pidLen = 0; }
            int pid;
            if (pidLen > 0)
            {
                if (!TryParseInt(line, pidStart, pidLen, out pid)) return;
            }
            else
            {
                // 无表头兜底：手工找第二列
                int first = line.IndexOf(',');
                if (first < 0) return;
                int second = line.IndexOf(',', first + 1);
                int len = (second < 0 ? total : second) - first - 1;
                if (!TryParseInt(line, first + 1, len, out pid)) return;
            }
            if (pid <= 0) return;

            double ms = 0;
            if (msLen > 0)
                double.TryParse(line.Substring(msStart, msLen), NumberStyles.Float, CultureInfo.InvariantCulture, out ms);

            double t = 0;
            bool haveT = false;
            if (tLen > 0)
                haveT = double.TryParse(line.Substring(tStart, tLen), NumberStyles.Float, CultureInfo.InvariantCulture, out t);
            if (!haveT) t = NowSeconds();

            // swapchain 用 ulong 当 key：地址是十六进制整数，解析成数值就不必每帧切字符串
            ulong chain = 0;
            if (chLen > 0) TryParseHex(line, chStart, chLen, out chain);

            lock (_gate)
            {
                _lastSeenPid = pid;
                _lastFrameWall = NowSeconds();
                // 应用名只在首次见到该 PID 时解析一次（每帧省一个子串 + Trim）
                if (appLen > 0 && !_appNameOf.ContainsKey(pid))
                {
                    string app = TrimQuotes(line, appStart, appLen);
                    if (app.Length > 0) _appNameOf[pid] = app;
                }
                _lastWallOf[pid] = _lastFrameWall;

                Dictionary<ulong, FrameQueue> perChain;
                if (!_queues.TryGetValue(pid, out perChain))
                {
                    perChain = new Dictionary<ulong, FrameQueue>(2);
                    _queues[pid] = perChain;
                }

                FrameQueue q;
                if (!perChain.TryGetValue(chain, out q))
                {
                    q = new FrameQueue();
                    perChain[chain] = q;
                }
                q.Push(t, ms);
            }
        }

        /// <summary>
        /// 解析 stderr 里的丢事件告警：PresentMon 打印形如
        /// "warning: 76465 ETW events were lost." —— 这行一旦出现，
        /// 说明 present 事件缓冲被写爆，这段采集基本等于没有，必须放大缓冲重来。
        /// </summary>
        private static bool TryReadLostEvents(string line, out int lost)
        {
            lost = 0;
            const string tail = "ETW events were lost";
            int at = line.IndexOf(tail, StringComparison.OrdinalIgnoreCase);
            if (at <= 0) return false;

            int end = at;
            while (end > 0 && line[end - 1] == ' ') end--;
            int start = end;
            while (start > 0 && line[start - 1] >= '0' && line[start - 1] <= '9') start--;
            if (start >= end) return false;
            return int.TryParse(line.Substring(start, end - start), out lost);
        }

        /// <summary>手写整数解析：热路径上避免 Substring 分配。</summary>
        private static bool TryParseInt(string s, int start, int len, out int value)
        {
            value = 0;
            int i = start, end = start + len;
            while (i < end && (s[i] == ' ' || s[i] == '"')) i++;
            while (end > i && (s[end - 1] == ' ' || s[end - 1] == '"')) end--;
            if (i >= end) return false;

            bool neg = false;
            if (s[i] == '-' || s[i] == '+') { neg = s[i] == '-'; i++; }
            if (i >= end) return false;

            int acc = 0;
            for (; i < end; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9') return false;
                acc = acc * 10 + (c - '0');
                if (acc > 100000000) return false;
            }
            value = neg ? -acc : acc;
            return true;
        }

        /// <summary>解析 "0x00000000A1B2C3D4" 这类十六进制地址。</summary>
        private static bool TryParseHex(string s, int start, int len, out ulong value)
        {
            value = 0;
            int i = start, end = start + len;
            while (i < end && s[i] == ' ') i++;
            if (i + 1 < end && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X')) i += 2;
            if (i >= end) return false;

            ulong acc = 0;
            for (; i < end; i++)
            {
                char c = s[i];
                int d;
                if (c >= '0' && c <= '9') d = c - '0';
                else if (c >= 'a' && c <= 'f') d = c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') d = c - 'A' + 10;
                else return false;
                acc = (acc << 4) | (uint)d;
            }
            value = acc;
            return true;
        }

        /// <summary>取一段并去掉首尾空白与引号（CSV 里带逗号的路径会被引号包起来）。</summary>
        private static string TrimQuotes(string s, int start, int len)
        {
            int i = start, end = start + len;
            while (i < end && (s[i] == ' ' || s[i] == '"')) i++;
            while (end > i && (s[end - 1] == ' ' || s[end - 1] == '"')) end--;
            return end > i ? s.Substring(i, end - i) : "";
        }

        private void ParseHeader(string line)
        {
            var cols = line.Split(',');
            lock (_gate)
            {
                // 没有 Application 列时保持 -1（不能回落成 0，那样会把 PID 列当进程名）
                _idxApp = IndexOf(cols, "Application");
                _idxPid = IndexOf(cols, "ProcessID");
                _idxBetween = IndexOf(cols, "msBetweenPresents");
                _idxTime = IndexOf(cols, "TimeInSeconds");
                _idxSwapChain = IndexOf(cols, "SwapChainAddress");
            }
        }

        private static int IndexOf(string[] cols, string name)
        {
            for (int i = 0; i < cols.Length; i++)
            {
                if (string.Equals(cols[i].Trim(), name, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        private static double NowSeconds()
        {
            // 必须用单调时钟：Environment.TickCount 是 32 位毫秒计数，
            // 49.7 天就回绕成负数。这程序是开机自启的常驻进程，跑满两个月必然翻车 ——
            // 回绕后「距上次出帧多久」会算成一个巨大的正数或负数，帧数永远显示"无新帧"。
            return Clock.Elapsed.TotalSeconds;
        }

        /// <summary>进程级单调秒表，替代会回绕的 Environment.TickCount。</summary>
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        // ------------------------------------------------------------------
        // 统计
        // ------------------------------------------------------------------

        public FrameSnapshot Snapshot()
        {
            var snap = new FrameSnapshot { Message = "" };

            lock (_gate)
            {
                if (_targetPid <= 0)
                {
                    snap.Message = "等待前台窗口";
                    return snap;
                }

                // 队列里的旧帧不能一直当作实时值显示（切窗口、画面静止、进程退出）
                if (_lastFrameWall > 0 && NowSeconds() - _lastFrameWall > StaleSeconds)
                {
                    snap.Message = "无新帧（画面静止或已切换）";
                    return snap;
                }

                FrameQueue q = PickBestChain();
                if (q == null || q.Count == 0)
                {
                    string blocked = BlockedHint();
                    snap.Message = blocked.Length > 0
                        ? blocked
                        : (_targetName.Length > 0 ? (_targetName + " 无画面提交") : "无画面提交");
                    return snap;
                }

                double now = q.LastTime;
                q.Trim(now - LowWindowSeconds);

                int count = q.Count;
                if (count < MinFramesForFps)
                {
                    snap.Message = "采样中";
                    return snap;
                }

                // ---- FPS：最近 1 秒的帧数 / 实际跨度 ----
                double winStart = now - FpsWindowSeconds;
                int inWin = 0;
                double firstTs = double.MaxValue;
                double lastTs = 0;

                var times = q.Times;
                for (int i = times.Count - 1; i >= 0; i--)
                {
                    var item = times[i];
                    if (item.Key < winStart) break;
                    inWin++;
                    if (item.Key < firstTs) firstTs = item.Key;
                    if (item.Key > lastTs) lastTs = item.Key;
                }

                if (inWin >= MinFramesForFps)
                {
                    double span = lastTs - firstTs;
                    double denom = span > 0.15 ? span : FpsWindowSeconds;
                    double fps = (inWin - 1) / denom;
                    if (fps < 0) fps = 0;
                    snap.Fps = fps;
                    snap.Available = true;
                }

                // ---- 1% Low：最差 1% 帧的「平均帧时间」取倒数（算法见 FrameStats）----
                if (count >= MinFramesForLow)
                {
                    double low = FrameStats.LowFps(q.FrameMs, Percentile);
                    if (low > 0)
                    {
                        snap.LowFps = low;
                        snap.Available = true;
                    }
                }

                snap.FrameCount = count;
                snap.TargetProcess = _targetName;
                return snap;
            }
        }

        /// <summary>
        /// 选出代表「当前前台应用」的帧队列，两级匹配：
        ///   1) PID 精确命中 —— 传统单进程游戏（大多数 exe）走这条；
        ///   2) 按进程名回落 —— Electron / Chromium（WorkBuddy、Edge、Chrome、Discord…）
        ///      是多进程架构，持有前台窗口的主进程**不调用 Present**，真正出帧的是
        ///      同名的 GPU 进程，PID 完全不同。按 PID 精确匹配会让这些应用永远拿不到帧。
        /// 多链时只取记录数最多的一条，避免帧生成/覆盖层把帧数算两遍。
        /// </summary>
        private FrameQueue PickBestChain()
        {
            // 1) PID 精确命中
            Dictionary<ulong, FrameQueue> perChain;
            if (_targetPid > 0 && _queues.TryGetValue(_targetPid, out perChain))
            {
                var exact = Densest(perChain);
                if (exact != null && exact.Count > 0) return exact;
            }

            // 2) 同名进程回落（PresentMon 的 "msedge.exe" vs 系统的 "msedge"）
            string want = NormalizeAppName(_targetName);
            if (want.Length == 0) return null;

            FrameQueue best = null;
            foreach (var kv in _queues)
            {
                string app;
                if (!_appNameOf.TryGetValue(kv.Key, out app)) continue;
                if (!string.Equals(NormalizeAppName(app), want, StringComparison.OrdinalIgnoreCase)) continue;

                var cand = Densest(kv.Value);
                if (cand != null && cand.Count > 0 && (best == null || cand.Count > best.Count)) best = cand;
            }
            return best;
        }

        private static FrameQueue Densest(Dictionary<ulong, FrameQueue> perChain)
        {
            FrameQueue best = null;
            foreach (var kv in perChain)
            {
                if (best == null || kv.Value.Count > best.Count) best = kv.Value;
            }
            return best;
        }

        /// <summary>"msedge.exe" 与 "msedge" 视为同一个应用。</summary>
        private static string NormalizeAppName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string t = name.Trim();
            if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 4);
            return t;
        }

        /// <summary>
        /// PresentMon 起来了、也没报错，却一个帧都收不到 —— 最常见的原因是反作弊/安全软件
        /// （如腾讯 ACE 的 SGuard64）拦截了 ETW 的 DXGI present 事件。
        /// 这种情况下任何采集器都拿不到数据，只能如实告知，不能编数。
        /// </summary>
        private string BlockedHint()
        {
            try
            {
                var p = _proc;
                if (p == null || p.HasExited) return "";
                double up = (DateTime.Now - p.StartTime).TotalSeconds;
                if (up < 8) return "";          // 刚启动，给会话一点建立时间
                lock (_gate) { if (_queues.Count > 0) return ""; }
                return "采集被拦截（反作弊/安全软件，退出游戏后恢复）";
            }
            catch (Exception) { return ""; }
        }

        /// <summary>清理超过 30 秒没有新帧的进程队列。</summary>
        public void SweepQueues()
        {
            lock (_gate)
            {
                if (_queues.Count <= 2) return;
                double now = NowSeconds();
                string want = NormalizeAppName(_targetName);
                var dead = new List<int>();
                foreach (var kv in _queues)
                {
                    if (kv.Key == _targetPid) continue;

                    // 同名的兄弟进程（Chromium 的 GPU 进程）就是当前目标，不能清
                    string app;
                    if (want.Length > 0 && _appNameOf.TryGetValue(kv.Key, out app)
                        && string.Equals(NormalizeAppName(app), want, StringComparison.OrdinalIgnoreCase))
                        continue;

                    double last;
                    if (!_lastWallOf.TryGetValue(kv.Key, out last) || last <= 0 || now - last > 30.0)
                        dead.Add(kv.Key);
                }
                for (int i = 0; i < dead.Count; i++)
                {
                    _queues.Remove(dead[i]);
                    _appNameOf.Remove(dead[i]);
                    _lastWallOf.Remove(dead[i]);
                }
            }
        }

        public void Stop()
        {
            StopWatchdog();
            var p = _proc;
            _proc = null;
            string session = _sessionName;
            _sessionName = "";

            // 收尾必须用「启动它的那个二进制 + 那套参数风格」，
            // 用错引擎的话 --terminate_existing_session 打在另一份 exe 上，会话清不掉。
            string exe = CurrentExe;
            bool alt = _useAlt && HasAlt;

            if (p != null)
            {
                // 必须确认它真的死了。原来只 Kill() 一次、异常吞掉，
                // 失败时进程留下来成了孤儿，还占着 ETW 会话（见 KillOrphans 的说明）。
                bool dead = ForceKill(p);
                if (!dead)
                {
                    lock (_gate) { _lastError = "旧的 PresentMon 未能结束（PID " + p.Id + "）"; }
                }
                try { p.Dispose(); } catch (Exception) { }
            }

            // 强杀不会通知内核回收 ETW 会话。用 PresentMon 自带的开关把本次会话名
            // 显式停掉（实测能把 logman 里那条残留会话清成「找不到数据收集器集」）。
            // 不清的话，同名会话残留 + 固定名字 = 下次启动必然 0xC0000035。
            if (session.Length == 0 || !File.Exists(exe)) return;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = alt
                        ? "-session_name " + session + " -terminate_existing -no_csv"
                        : "--session_name " + session + " --terminate_existing_session --no_csv",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var cleaner = Process.Start(psi))
                {
                    if (cleaner != null)
                    {
                        cleaner.WaitForExit(1500);
                        if (!cleaner.HasExited)
                        {
                            try { cleaner.Kill(); } catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception) { }

            // 上面那条只认「本次会话名」，历史遗留和终止失败的情况它救不了。
            // 退出时再全量扫一遍，别把僵尸会话留给下一次启动。
            StopStaleSessions();
        }

        public void Dispose()
        {
            Stop();
        }

        // ------------------------------------------------------------------

        private sealed class FrameQueue
        {
            public readonly List<KeyValuePair<double, double>> Times
                = new List<KeyValuePair<double, double>>(2048);
            public readonly List<double> FrameMs = new List<double>(2048);
            private const int MaxPoints = 3000;   // ≈ 300fps × 10s

            // 最后见过的帧时间戳，与「是否入队」解耦：
            // 若整列 msBetweenPresents 都是空，首帧因无参考被丢弃，
            // 入队队列就一直是空的，后面的帧也就永远拿不到参考 → 整段归零。
            private double _lastSeenT;

            public int Count { get { return Times.Count; } }

            public double LastTime
            {
                get { return Times.Count == 0 ? 0 : Times[Times.Count - 1].Key; }
            }

            /// <summary>ms 为 0（CSV 未给或首帧）时，用与上一帧的时间差补出来。</summary>
            public void Push(double t, double ms)
            {
                if (ms <= 0 && _lastSeenT > 0)
                {
                    double dt = t - _lastSeenT;
                    if (dt > 0 && dt < 1.0) ms = dt * 1000.0;
                }
                _lastSeenT = t;

                if (ms <= 0) return;   // 没有任何参考，丢掉这一帧，不要塞 0 污染统计

                Times.Add(new KeyValuePair<double, double>(t, ms));
                FrameMs.Add(ms);

                if (Times.Count > MaxPoints)
                {
                    int drop = Times.Count - MaxPoints;
                    Times.RemoveRange(0, drop);
                    FrameMs.RemoveRange(0, drop);
                }
            }

            public void Trim(double minTime)
            {
                int drop = 0;
                while (drop < Times.Count && Times[drop].Key < minTime) drop++;
                if (drop > 0)
                {
                    Times.RemoveRange(0, drop);
                    if (drop <= FrameMs.Count) FrameMs.RemoveRange(0, drop);
                }
            }
        }
    }
}
