using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PerfOverlay.Services
{
    /// <summary>一次检查更新的结果。</summary>
    public sealed class UpdateResult
    {
        /// <summary>当前程序版本，如 1.1.0。</summary>
        public string Current = "";
        /// <summary>GitHub 上最新版本，如 1.1.1；查询失败时为空。</summary>
        public string Latest = "";
        /// <summary>发布页地址（releases/latest 会自动跳到最新 tag）。</summary>
        public string Url = "";
        /// <summary>最新版本比当前新。</summary>
        public bool HasUpdate;
        /// <summary>这次检查没成功，原因在 Error 里。</summary>
        public bool Failed;
        /// <summary>失败原因，直接给用户看的一句话。</summary>
        public string Error = "";

        /// <summary>
        /// 更新包的直链与摘要。GitHub 的 asset 里带了 digest 才填；
        /// 没有摘要就不允许自动下载——宁可退回「前往下载」，也不装一个无法校验的文件。
        /// </summary>
        public string AssetUrl = "";
        public string AssetName = "";
        public string AssetSha256 = "";
        public long AssetBytes;

        /// <summary>能不能走一键更新（有直链 + 有摘要 + 是同一版）。</summary>
        public bool CanSelfUpdate
        {
            get
            {
                return HasUpdate && !Failed
                       && AssetUrl.Length > 0 && AssetSha256.Length == 64 && AssetBytes > 0;
            }
        }
    }

    /// <summary>
    /// 更新器：查 GitHub Releases、下载新版 exe、校验大小与 SHA-256，
    /// 然后**另起一个进程**把正在运行的 exe 换掉再拉起新版。
    ///
    /// 为什么不原地替换：本程序常驻托盘、按住单实例互斥体、还挂着 ETW 采集会话，
    /// 运行中的 exe 自己删自己会被 Windows 拒绝（文件被映像占用），而且中途崩掉
    /// 就只剩半个 exe。所以分工是——当前进程只负责「下载 + 校验 + 拉起安装器」，
    /// 安装器等当前进程退干净后才改文件，改失败就把原文件放回去。
    ///
    /// 只依赖 .NET Framework 自带部件：不引第三方 JSON / HTTP 库，
    /// 保住「单文件零依赖」这条边界。
    /// </summary>
    public static class UpdateChecker
    {
        public const string RepoUrl = "https://github.com/cjx2022/PerfOverlay";
        public const string ReleasesUrl = "https://github.com/cjx2022/PerfOverlay/releases/latest";

        private const string ApiUrl = "https://api.github.com/repos/cjx2022/PerfOverlay/releases/latest";

        /// <summary>更新相关文件都放这里（%LOCALAPPDATA%\PerfOverlay\update）。</summary>
        public static string UpdateDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PerfOverlay", "update");
            }
        }

        /// <summary>当前版本，如 "1.1.0"。取程序集版本，改版本号只改 csproj。</summary>
        public static string CurrentVersion
        {
            get
            {
                try
                {
                    var v = Assembly.GetExecutingAssembly().GetName().Version;
                    return v == null ? "0.0.0" : string.Format("{0}.{1}.{2}", v.Major, v.Minor, v.Build);
                }
                catch (Exception) { return "0.0.0"; }
            }
        }

        /// <summary>同步查询（几秒），调用方必须放到后台线程，别在 UI 线程上直接调。</summary>
        public static UpdateResult Check(int timeoutMs)
        {
            var r = new UpdateResult { Current = CurrentVersion, Url = ReleasesUrl };
            try
            {
                string json = GetString(ApiUrl, "application/vnd.github+json", r.Current, timeoutMs);

                string tag = JsonField(json, "tag_name");
                if (tag == "")
                {
                    r.Failed = true;
                    r.Error = L10n.T("L.ErrNoVersion");
                    return r;
                }

                r.Latest = Normalize(tag);
                string page = JsonField(json, "html_url");
                if (page != "") r.Url = page;

                r.HasUpdate = Compare(r.Latest, r.Current) > 0;

                // 从 assets 里挑出可用的 exe。GitHub 会给每个 asset 一个 digest
                // （sha256:...），有它才能保证「下载到的就是发布者传上去的那一份」。
                PickAsset(json, r);
                return r;
            }
            catch (WebException we)
            {
                r.Failed = true;
                r.Error = DescribeWebError(we);
                return r;
            }
            catch (Exception ex)
            {
                r.Failed = true;
                r.Error = L10n.F("L.ErrCheckPrefix", Short(ex.Message));
                return r;
            }
        }

        /// <summary>
        /// 取一个 URL 的文本。
        ///
        /// 先按系统代理走（挂着 Clash / 公司代理的机器靠它出网），失败再直连一次。
        /// 反过来不行：直连成功时走代理可能仍然失败，而代理坏掉时的表现就是
        /// 「明明浏览器能开 GitHub，程序却报 TLS / 连接被重置」——本机实测就是这样，
        /// 系统代理端口 accept 了连接但握手失败，直连却 200。
        /// 两次都失败时抛第一条异常：用户看到的应该是「首选路径为什么不通」。
        /// </summary>
        private static string GetString(string url, string accept, string version, int timeoutMs)
        {
            // .NET 4.8 默认走系统默认协议，但机器上被组策略改过时会落到 TLS 1.0 而被 GitHub 拒，
            // 显式补一条最省事。
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch (Exception) { }

            Exception first = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    // GitHub API 强制要求 User-Agent，缺了直接 403
                    req.UserAgent = "PerfOverlay/" + version;
                    if (!string.IsNullOrEmpty(accept)) req.Accept = accept;
                    req.Timeout = timeoutMs;
                    req.ReadWriteTimeout = timeoutMs;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    // 第一次用系统/注册表里的代理，第二次直连（API 域名直连通常可用）
                    req.Proxy = attempt == 0 ? (ResolveProxy() ?? WebRequest.DefaultWebProxy) : null;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var stream = resp.GetResponseStream())
                    using (var sr = new StreamReader(stream, Encoding.UTF8))
                    {
                        if (attempt > 0) LogDirectFallback(url);
                        return sr.ReadToEnd();
                    }
                }
                catch (Exception ex)
                {
                    if (first == null) first = ex;
                    // 注意：这里**不能**因为「拿到了 HTTP 响应」就放弃重试。
                    // 坏掉的本地代理也会给一个 403/407 的响应，看响应有无根本分不清是谁答的；
                    // 多打一次直连的代价是一秒钟，代价远小于「永远更新不了」。
                }
            }
            throw first;
        }

        /// <summary>
        /// 显式构造系统代理。
        ///
        /// 不能只靠 HttpWebRequest 的默认代理：它走 WinINET 的「Internet 选项」，
        /// 在没有交互式会话的进程里经常读到空值，于是请求直连出去 ——
        /// 实测表现为「明明挂着 Clash，程序却连 20.247.166.64 然后超时」。
        /// 这里直接读注册表里的 Enable/Server，拿到就用；读不到才退回默认。
        /// </summary>
        private static IWebProxy ResolveProxy(bool ignoreEnabledFlag = false)
        {
            try
            {
                const string key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, false))
                {
                    if (k == null) return null;
                    string server = k.GetValue("ProxyServer") as string;
                    if (string.IsNullOrEmpty(server)) return null;
                    if (!ignoreEnabledFlag)
                    {
                        object enabled = k.GetValue("ProxyEnable");
                        if (enabled == null || Convert.ToInt32(enabled) == 0) return null;
                    }

                    // "127.0.0.1:7897" 或 "http=...;https=..." 两种常见写法
                    string host = server;
                    if (server.IndexOf('=') >= 0)
                    {
                        host = "";
                        foreach (var part in server.Split(';'))
                        {
                            int eq = part.IndexOf('=');
                            if (eq <= 0) continue;
                            string scheme = part.Substring(0, eq).Trim();
                            if (scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                                || scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
                            {
                                host = part.Substring(eq + 1).Trim();
                                if (scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) break;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(host)) return null;
                    if (host.IndexOf("://", StringComparison.Ordinal) < 0) host = "http://" + host;
                    return new WebProxy(host, false);
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 丢掉这个 URL 上缓存的连接与 DNS 结果，让下一次重试重新解析。
        ///
        /// GitHub 在国内 DNS 会返回多个地址，其中有些连不通。.NET 会把解析结果
        /// 按 ServicePoint 缓存（默认约 2 分钟），于是「第一次解析到坏 IP」会让
        /// 后面几次重试全部打到同一个坏 IP 上——重试等于没重试。
        /// CloseConnectionGroup 会让下一次请求新建连接；DNS 则由清空
        /// ServicePointManager 的解析缓存兜住。
        /// </summary>
        private static void DropCachedConnection(string url)
        {
            try
            {
                // 空组名 = 默认连接组：把这条 URL 上的空闲连接全部关掉，
                // 下一次请求会重新建连、重新解析。
                var sp = ServicePointManager.FindServicePoint(new Uri(url));
                if (sp != null) sp.CloseConnectionGroup("");
            }
            catch (Exception) { }
            try
            {
                // 让下一次解析不吃缓存（不依赖反射改私有字段：设 0 等于「立即过期」）
                ServicePointManager.DnsRefreshTimeout = 0;
            }
            catch (Exception) { }
        }

        /// <summary>失败留痕：更新走不通时，事后只能靠这一行判断卡在哪一层。</summary>
        private static void LogWarn(string stage, string message)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " [WRN][" + stage + "] " + message + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        private static void LogDirectFallback(string url)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " [INF][Update] 系统代理不可用，已改直连 " + url + Environment.NewLine);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 在 release 的 assets 数组里找 PerfOverlay-&lt;版本&gt;.exe。
        /// 只认带 sha256 digest 的那一个：宁可少一个更新入口，也不装无法校验的文件。
        /// </summary>
        private static void PickAsset(string json, UpdateResult r)
        {
            string want = "PerfOverlay-" + r.Latest + ".exe";

            // 不用「按花括号切对象」那套：asset 里嵌了 uploader 子对象，
            // 单层正则根本切不出来。改成以文件名当锚点——GitHub 的这个字段排在
            // uploader 之后，digest / size / browser_download_url 都紧跟其后。
            int at = json.IndexOf("\"name\":\"" + want + "\"", StringComparison.OrdinalIgnoreCase);
            if (at < 0) at = json.IndexOf("\"name\": \"" + want + "\"", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return;

            string window = json.Substring(at, Math.Min(2000, json.Length - at));

            string digest = JsonField(window, "digest");
            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                r.AssetSha256 = digest.Substring(7).Trim().ToLowerInvariant();
            if (r.AssetSha256.Length != 64) return;

            r.AssetUrl = JsonField(window, "browser_download_url");
            r.AssetName = want;

            long size;
            if (long.TryParse(JsonNumber(window, "size"), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out size) && size > 0)
                r.AssetBytes = size;
        }

        /// <summary>失败原因翻成一句人话，别把 .NET 的英文堆栈丢给用户。</summary>
        private static string DescribeWebError(WebException we)
        {
            var resp = we.Response as HttpWebResponse;
            if (resp != null)
            {
                int code = (int)resp.StatusCode;
                if (code == 403 || code == 429) return L10n.F("L.Err403", code);
                if (code == 404) return L10n.T("L.Err404");
                if (code >= 500) return L10n.F("L.Err500", code);
                return L10n.F("L.ErrHttp", code);
            }

            switch (we.Status)
            {
                case WebExceptionStatus.Timeout: return L10n.T("L.ErrTimeout");
                case WebExceptionStatus.NameResolutionFailure: return L10n.T("L.ErrDns");
                case WebExceptionStatus.ProxyNameResolutionFailure: return L10n.T("L.ErrProxyDns");
                case WebExceptionStatus.ConnectFailure: return L10n.T("L.ErrConnect");
                case WebExceptionStatus.TrustFailure: return L10n.T("L.ErrTrust");
                case WebExceptionStatus.SecureChannelFailure: return L10n.T("L.ErrTls");
                default: return L10n.F("L.ErrNetwork", Short(we.Message));
            }
        }

        private static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return L10n.T("L.ErrUnknown");
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 60 ? s.Substring(0, 60) + "…" : s;
        }

        /// <summary>从 JSON 里取一个字符串字段（只处理字符串值，够用）。</summary>
        private static string JsonField(string json, string name)
        {
            if (string.IsNullOrEmpty(json)) return "";
            var m = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return "";
            try { return Regex.Unescape(m.Groups[1].Value); }
            catch (Exception) { return m.Groups[1].Value; }
        }

        /// <summary>从 JSON 里取一个数字字段的原文（不处理字符串形式）。</summary>
        private static string JsonNumber(string json, string name)
        {
            if (string.IsNullOrEmpty(json)) return "";
            var m = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*(\\d+)");
            return m.Success ? m.Groups[1].Value : "";
        }

        /// <summary>"v0.9.3" / "0.9.3" / "0.9.3-beta" → "0.9.3"。</summary>
        private static string Normalize(string tag)
        {
            string s = (tag ?? "").Trim();
            if (s.StartsWith("v") || s.StartsWith("V")) s = s.Substring(1);
            int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut > 0) s = s.Substring(0, cut);
            return s;
        }

        /// <summary>按点分段比大小：新版本返回正数，相同返回 0。缺的段按 0 算（1.0 == 1.0.0）。</summary>
        public static int Compare(string a, string b)
        {
            var pa = Split(a);
            var pb = Split(b);
            int n = Math.Max(pa.Count, pb.Count);
            for (int i = 0; i < n; i++)
            {
                int va = i < pa.Count ? pa[i] : 0;
                int vb = i < pb.Count ? pb[i] : 0;
                if (va != vb) return va - vb;
            }
            return 0;
        }

        private static System.Collections.Generic.List<int> Split(string s)
        {
            var list = new System.Collections.Generic.List<int>();
            if (string.IsNullOrEmpty(s)) return list;
            foreach (var part in Normalize(s).Split('.'))
            {
                int n;
                if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) list.Add(n);
                else break;
            }
            return list;
        }

        // ==================================================================
        // 下载与安装
        // ==================================================================

        /// <summary>
        /// 下载新版 exe 到 &lt;update&gt;\stage&lt;pid&gt;.exe 并校验大小与 SHA-256。
        /// 成功返回落地路径；失败抛异常，异常消息直接可给用户看。
        /// progress 参数是 0~1 的比例，-1 表示长度未知。
        /// </summary>
        public static string Download(UpdateResult r, Action<double> progress, CancellationToken cancel)
        {
            if (!r.CanSelfUpdate) throw new InvalidOperationException(L10n.T("L.UpdNoAsset"));

            Directory.CreateDirectory(UpdateDir);
            string stage = Path.Combine(UpdateDir, "stage" + Process.GetCurrentProcess().Id + ".exe");
            try { if (File.Exists(stage)) File.Delete(stage); } catch (Exception) { }

            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch (Exception) { }

            // 下载只走默认路径（系统代理）。不要在这里「失败就直连」：
            // GitHub 的 release 资产在国内直连会被重置，一次重试要白等几十秒超时，
            // 而真正能下载的往往正是代理那条路。检查更新可以直连兜底（API 域名直连可用），
            // 下载不行 —— 实测直连 40 秒后 Connection reset，代理 6 秒 1.4 MB。
            Exception last = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(r.AssetUrl);
                    req.UserAgent = "PerfOverlay/" + r.Current;
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 30000;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                    // 代理策略：
                    //   第 1 次 —— 系统代理开着就用（关着就直连）；
                    //   第 2 次 —— 如果上一次是直连且失败，改用「注册表里登记过但被关掉的代理地址」；
                    //   第 3 次 —— 回到上一次用的那套，换个连接重来。
                    //
                    // 第 2 步看着反直觉，但它救的是真实现场：Clash 这类工具常以 TUN 模式工作，
                    // ProxyEnable 是 0，可本地代理端口照样在监听、也照样能下载。
                    // 而 GitHub 资产的直连在国内时通时不通（同一台机器，刚才 7 秒下一个，
                    // 一分钟后连续 3 次超时）。多一条路，用户就少一次「更新失败」。
                    IWebProxy proxy = null;
                    if (attempt == 0) proxy = ResolveProxy();
                    else if (attempt == 1) proxy = ResolveProxy(ignoreEnabledFlag: true);
                    else proxy = ResolveProxy();
                    if (proxy != null) req.Proxy = proxy;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var net = resp.GetResponseStream())
                    using (var file = new FileStream(stage, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buf = new byte[81920];
                        long total = 0;
                        long expected = r.AssetBytes;
                        int n;
                        while ((n = net.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (cancel.IsCancellationRequested) throw new OperationCanceledException();
                            file.Write(buf, 0, n);
                            total += n;
                            if (progress != null)
                            {
                                try { progress(expected > 0 ? Math.Min(1.0, (double)total / expected) : -1); }
                                catch (Exception) { }
                            }
                        }
                    }
                    last = null;
                    break;
                }
                catch (OperationCanceledException) { TryDelete(stage); throw; }
                catch (Exception ex)
                {
                    TryDelete(stage);
                    last = ex;
                    LogWarn("Update", "下载第 " + (attempt + 1) + " 次失败: " + ex.GetType().Name + " " + ex.Message);
                    // 网络抖动重试前等一下；被取消就直接出去
                    if (cancel.IsCancellationRequested) throw new OperationCanceledException();
                    DropCachedConnection(r.AssetUrl);
                    try { System.Threading.Thread.Sleep(1000 * (attempt + 1)); } catch (Exception) { }
                }
            }
            if (last != null) throw last;

            long got = new FileInfo(stage).Length;
            if (r.AssetBytes > 0 && got != r.AssetBytes)
            {
                TryDelete(stage);
                throw new InvalidDataException(L10n.F("L.UpdSizeMismatch", got, r.AssetBytes));
            }

            string sha = Sha256(stage);
            if (!string.Equals(sha, r.AssetSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(stage);
                throw new InvalidDataException(L10n.F("L.UpdHashMismatch", Short(sha)));
            }

            return stage;
        }

        /// <summary>
        /// 拉起安装器：把「当前 exe 路径 / 暂存文件名 / 目标版本 / 父进程 PID」写进一个小文本，
        /// 再用同一个 exe 加 --apply-update 启动。安装器是一个独立进程，
        /// 所以本进程随后的退出不会带走它。
        /// </summary>
        public static void Install(string stage, UpdateResult r)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string plan = Path.Combine(UpdateDir, "apply" + Process.GetCurrentProcess().Id + ".txt");
            var sb = new StringBuilder();
            sb.AppendLine("target=" + exe);
            sb.AppendLine("stage=" + stage);
            sb.AppendLine("version=" + r.Latest);
            sb.AppendLine("sha256=" + r.AssetSha256);
            sb.AppendLine("parent=" + Process.GetCurrentProcess().Id);
            // 把本次启动参数带过去：用户是 --startup 起的就还是 --startup，
            // 带 --noelevate 的（自检 / 拒绝提权的场景）也不该被强行弹一次 UAC。
            sb.AppendLine("args=" + RelaunchArgs());
            // 更新后要落成的文件名：跟 release 附件名一致（PerfOverlay-1.1.0.exe）。
            // 不带这一项时退化为「沿用原文件名」，方便老计划文件继续能跑。
            sb.AppendLine("asset=" + r.AssetName);
            // 不带 BOM：这份文件随后会被 --apply-update 分支按行解析，
            // 第一行前面多一个 U+FEFF 会让 "target=" 前缀对不上。
            File.WriteAllText(plan, sb.ToString(), new UTF8Encoding(false));

            // 安装器从 %TEMP% 的一份副本运行，而不是直接跑当前 exe。
            //
            // 原因：安装器要把被换下来的旧 exe 删掉。如果它自己就是那个文件
            // （旧实现是「把 target 改名成 .old，再用 target 当安装器」），
            // Windows 不允许删除正在运行的映像，结果就是程序目录里永远留一个 .old ——
            // 而且没有任何后续进程会来收它（下一个版本可能是别人发的构建，没有清理逻辑）。
            // 从 TEMP 跑，旧文件就是普通文件，删得掉；代价只是 TEMP 里多一份 1 MB 多的副本。
            string updater = Path.Combine(Path.GetTempPath(), "PerfOverlay-updater-" + Process.GetCurrentProcess().Id + ".exe");
            try { File.Copy(exe, updater, true); }
            catch (Exception ex) { throw new IOException(L10n.F("L.UpdUpdaterCopy", ex.Message), ex); }

            var psi = new ProcessStartInfo
            {
                FileName = updater,
                Arguments = "--apply-update \"" + plan + "\"",
                UseShellExecute = false,
                WorkingDirectory = Path.GetTempPath()
            };
            Process.Start(psi);
        }

        /// <summary>
        /// 安装器本体（由主程序以 --apply-update 启动）。
        ///
        /// 顺序：等父进程退出 → 旧 exe 改名备份 → 暂存文件挪到目标位置 → 拉起新版 → 删备份。
        /// 任何一步失败都把备份改回去再抛异常，保证「换失败 = 还是原来那个能跑的程序」。
        /// </summary>
        public static int Apply(string planPath, Action<string> note)
        {
            var map = ReadPlan(planPath);
            string target = map["target"];
            string stage = map["stage"];
            string wantVersion = map["version"];
            string wantSha = map["sha256"];
            string planArgs;
            map.TryGetValue("args", out planArgs);
            if (string.IsNullOrEmpty(planArgs)) planArgs = "--manual";
            int parent;
            if (!int.TryParse(map["parent"], out parent)) parent = 0;

            if (note != null) note("wait");
            WaitExit(parent, 60000);

            if (!File.Exists(stage)) throw new FileNotFoundException(L10n.T("L.UpdStageMissing"));
            // 暂存文件可能在等待期间被别的东西改写，替换前再验一次。
            if (!string.Equals(Sha256(stage), wantSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L10n.T("L.UpdHashMismatch2"));

            string dir = Path.GetDirectoryName(target);
            string name = Path.GetFileName(target);

            // 更新后落成的文件名 = release 附件名，和 Releases 页上看到的那个一致。
            // 不这么做的话，重命名过的拷贝（比如 PerfOverlay-1.0.2.exe）更新完还叫旧名字，
            // 文件里却是 1.1.0 —— 版本号只能靠右键属性看，和发布页对不上。
            string asset;
            if (!map.TryGetValue("asset", out asset) || string.IsNullOrEmpty(asset))
                asset = name;
            // 只取文件名部分并校验是 .exe：计划文件被篡改也换不到别的路径去。
            asset = Path.GetFileName(asset);
            if (!asset.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) asset = name;
            string destination = Path.Combine(dir, asset);

            string incoming = Path.Combine(dir, name + ".new");
            // 备份挪到 TEMP：安装器从 TEMP 运行，旧 exe 已退出，这里删它没有任何占用。
            // 放在程序目录会让「失败要回滚」时更省事，但会留下肉眼可见的 .old，
            // 而回滚只需要在 TEMP 和目标目录之间 Move（同卷时是改名，跨卷才复制）。
            string backup = Path.Combine(Path.GetTempPath(), name + ".old-" + Process.GetCurrentProcess().Id);

            if (note != null) note("replace");
            try { if (File.Exists(backup)) { File.SetAttributes(backup, FileAttributes.Normal); File.Delete(backup); } }
            catch (Exception) { }

            // 先在同目录落一个 .new：跨卷 Move 不是原子操作，同目录改名才是。
            try { if (File.Exists(incoming)) { File.SetAttributes(incoming, FileAttributes.Normal); File.Delete(incoming); } }
            catch (Exception) { }
            File.Copy(stage, incoming, true);

            bool movedOld = false;
            // 目标文件名已被别的文件占着（同目录里已有同名新版）就不要动：
            // 覆盖别人的文件比「更新失败」严重得多。
            bool renaming = !string.Equals(destination, target, StringComparison.OrdinalIgnoreCase);
            if (renaming && File.Exists(destination))
                throw new IOException(L10n.F("L.UpdNameTaken", asset));

            try
            {
                File.Move(target, backup);
                movedOld = true;
                File.Move(incoming, destination);
            }
            catch (Exception ex)
            {
                // 回滚：旧文件挪走了就放回原处；已经落到新名字上的也撤回，
                // 别留下一个「半更新」的目录。
                try { if (File.Exists(incoming)) File.Delete(incoming); } catch (Exception) { }
                if (renaming)
                {
                    try { if (File.Exists(destination)) File.Delete(destination); } catch (Exception) { }
                }
                if (movedOld && !File.Exists(target))
                {
                    try { File.Move(backup, target); } catch (Exception) { }
                }
                throw new IOException(L10n.F("L.UpdReplaceFailed", ex.Message), ex);
            }

            if (note != null) note("launch");

            bool started = false;
            try
            {
                // 版本参数原样带过去（见 RelaunchArgs）：原来怎么起的，现在还怎么起。
                var psi = new ProcessStartInfo
                {
                    FileName = destination,
                    Arguments = planArgs,
                    UseShellExecute = false,
                    WorkingDirectory = dir
                };
                Process.Start(psi);
                started = true;

                // 文件改名了，开机启动项还指着旧名字 —— 下一次开机就会「找不到程序」。
                // 这里同步改掉：只在真的改名时动注册表，且只在原来就开着自启的情况下。
                if (renaming) RetargetStartup(target, destination);
            }
            catch (Exception ex)
            {
                // 新版本起不来：把旧文件换回去，至少用户还能用原来的程序。
                try
                {
                    if (File.Exists(destination)) File.Delete(destination);
                    if (File.Exists(backup)) File.Move(backup, target);
                }
                catch (Exception) { }
                throw new IOException(L10n.F("L.UpdLaunchFailed", ex.Message), ex);
            }

            if (started)
            {
                // 备份在 TEMP，没有任何进程占用它，直接删。
                DeleteWithRetry(backup);
                try { File.Delete(stage); } catch (Exception) { }
                try { File.Delete(planPath); } catch (Exception) { }
                PruneOldStages();
            }

            // 安装器自己的那份 TEMP 副本：进程还活着时删不掉自己的映像，
            // 但它是普通文件（不是程序目录里的 exe），可以借一个 detached cmd 在退出后删。
            ScheduleSelfDelete();

            // 历史上可能存在旧实现留下的备份：程序目录里的 <exe名>.old。
            // 顺手收掉，免得用户升级完还看见那个文件。
            try
            {
                string legacy = target + ".old";
                if (File.Exists(legacy)) SchedulePathDelete(legacy);
            }
            catch (Exception) { }

            if (note != null) note("done " + wantVersion);
            return 0;
        }

        /// <summary>
        /// 选出重启时该原样带上的参数。
        ///
        /// 只放行「决定运行姿态」的那几个：是不是开机自启、要不要提权、界面语言与主题覆盖。
        /// 安装计划路径、探针开关这些一次性参数不能带过去 —— 尤其 --apply-update，
        /// 带上去会让新版一启动又跑去当安装器。
        /// </summary>
        private static string RelaunchArgs()
        {
            string[] keep = { "--startup", "--tray", "--manual", "--noelevate", "--force-takeover", "--mem", "--sw" };
            string[] keepWithValue = { "--lang", "--theme" };

            var raw = Environment.GetCommandLineArgs();
            var sb = new StringBuilder();
            for (int i = 1; i < raw.Length; i++)
            {
                string a = raw[i];
                if (string.IsNullOrEmpty(a)) continue;

                if (Array.IndexOf(keep, a) >= 0)
                {
                    sb.Append(' ').Append(a);
                    continue;
                }
                if (Array.IndexOf(keepWithValue, a) >= 0 && i + 1 < raw.Length)
                {
                    sb.Append(' ').Append(a).Append(' ').Append(Quote(raw[i + 1]));
                    i++;
                }
            }

            // 新版至少要被当成一次正常的手动启动，否则浮窗可能不显示。
            if (sb.Length == 0) sb.Append(" --manual");
            return sb.ToString().Trim();
        }

        /// <summary>带空格的参数值补一对引号，其余原样（重启时不走 cmd，不需要更复杂的转义）。</summary>
        private static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            return s.IndexOf(' ') >= 0 ? "\"" + s + "\"" : s;
        }

        /// <summary>
        /// 旧实现留下的待删清单（一行一个绝对路径）。现在只读不写：
        /// 备份已经改放 TEMP 并当场删掉，不再需要跨进程传递。
        /// 留着读的代码，是为了把用旧版本更新过的机器收拾干净。
        /// </summary>
        private static string CleanupFile { get { return Path.Combine(UpdateDir, "cleanup.txt"); } }

        /// <summary>
        /// 启动时收尾：删掉上一次更新留下的旧版备份。
        ///
        /// 收两类东西，且都要再核一遍形态才动手：
        ///   · 历史上旧实现登记在清单里的备份；
        ///   · 旧实现留在程序目录里的「&lt;自己的文件名&gt;.old」。
        /// 新实现不再往程序目录放备份（见 Apply），这里纯属给升级过来的用户收尾。
        /// 绝不按通配符乱扫，删错一个 exe 是没法撤销的。
        /// </summary>
        public static void CleanupLeftovers()
        {
            try
            {
                string self = Process.GetCurrentProcess().MainModule.FileName;
                string dir = Path.GetDirectoryName(self);

                // 旧实现留下的那份备份：普通文件，直接删得掉。
                string mine = self + ".old";
                if (File.Exists(mine)) DeleteWithRetry(mine);

                if (!File.Exists(CleanupFile)) return;
                var paths = File.ReadAllLines(CleanupFile, Encoding.UTF8);
                foreach (var raw in paths)
                {
                    // 顺手剥掉 BOM / 零宽字符：旧版本写出来的清单可能带。
                    string path = (raw ?? "").Trim().Trim('\uFEFF', ' ', '\t');
                    if (path.Length == 0) continue;
                    try
                    {
                        var full = Path.GetFullPath(path);
                        // 只认「本目录里、以 .old 结尾」的备份：清单被改坏也不至于删到别处。
                        if (!string.Equals(Path.GetDirectoryName(full), dir, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!full.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) continue;
                        DeleteWithRetry(full);
                    }
                    catch (Exception) { }
                }
                try { File.Delete(CleanupFile); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 声明「本进程退出后删掉这个路径」：起一个隐藏的 cmd，先等几秒再 del。
        ///
        /// 只用于**非程序目录**的文件（安装器副本、历史遗留备份），
        /// 换下来的主程序备份不走这条路——它在 TEMP 里，同步删得掉，不需要绕。
        /// 用 ping 当延时：无窗口会话里 timeout 会直接失败，ping 一直可用。
        /// </summary>
        private static void SchedulePathDelete(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 4 127.0.0.1 >nul & del /f /q \"" + path + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetTempPath()
                };
                Process.Start(psi);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 改名之后把开机启动项指到新文件。
        ///
        /// 启动项里存的是绝对路径，文件一改名它就指向一个不存在的 exe，
        /// 表现为「更新完挺正常，下次开机什么也没启动」。
        /// 只在原来确实登记过、且登记的正是被换掉的那个路径时才动——
        /// 用户自己改过的启动项不碰。
        /// </summary>
        private static void RetargetStartup(string oldPath, string newPath)
        {
            const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string ValueName = "PerfOverlay";
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    string cur = k.GetValue(ValueName) as string;
                    if (string.IsNullOrEmpty(cur)) return;
                    // 形如 "\"C:\...\PerfOverlay-1.0.2.exe\" --startup"
                    if (cur.IndexOf(oldPath, StringComparison.OrdinalIgnoreCase) < 0) return;
                    k.SetValue(ValueName, cur.Replace(oldPath, newPath),
                               Microsoft.Win32.RegistryValueKind.String);
                }
            }
            catch (Exception) { }
        }

        /// <summary>删除安装器自己的副本（必须等本进程退出）。</summary>
        private static void ScheduleSelfDelete()
        {
            try
            {
                if (!IsTempUpdater()) return;
                SchedulePathDelete(Process.GetCurrentProcess().MainModule.FileName);
            }
            catch (Exception) { }
        }

        /// <summary>本进程是不是从 TEMP 跑的那份安装器副本。</summary>
        private static bool IsTempUpdater()
        {
            try
            {
                string self = Process.GetCurrentProcess().MainModule.FileName;
                string dir = (Path.GetDirectoryName(self) ?? "").TrimEnd('\\');
                return string.Equals(dir, Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                       && Path.GetFileName(self).StartsWith("PerfOverlay-updater-", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        /// <summary>删文件给几次机会：刚换完位时安全软件常会短暂占用。</summary>
        private static void DeleteWithRetry(string path)
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return;
                }
                catch (Exception)
                {
                    try { System.Threading.Thread.Sleep(200); } catch (Exception) { }
                }
            }
        }

        /// <summary>清理历史上失败留下的暂存文件（同目录只该有一个）。</summary>
        private static void PruneOldStages()
        {
            try
            {
                foreach (var f in Directory.GetFiles(UpdateDir, "stage*.exe"))
                {
                    try { File.Delete(f); } catch (Exception) { }
                }
                foreach (var f in Directory.GetFiles(UpdateDir, "apply*.txt"))
                {
                    try { File.Delete(f); } catch (Exception) { }
                }
                // 上次替换时没能删掉的旧版备份（被安全软件短暂占用）。
                foreach (var f in Directory.GetFiles(UpdateDir, "*.old"))
                {
                    DeleteWithRetry(f);
                }
            }
            catch (Exception) { }
        }

        private static System.Collections.Generic.Dictionary<string, string> ReadPlan(string path)
        {
            var map = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            foreach (var key in new[] { "target", "stage", "version", "sha256", "parent" })
            {
                if (!map.ContainsKey(key) || map[key].Length == 0)
                    throw new InvalidDataException(L10n.T("L.UpdPlanInvalid"));
            }
            return map;
        }

        /// <summary>等父进程退出。父进程若卡住不退，也不能让安装器无限等下去。</summary>
        private static void WaitExit(int pid, int timeoutMs)
        {
            if (pid <= 0) return;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (!p.WaitForExit(timeoutMs))
                        throw new TimeoutException(L10n.T("L.UpdParentAlive"));
                }
            }
            catch (ArgumentException)
            {
                // 进程已经不在了，正是我们要的结果
            }
        }

        public static string Sha256(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                var hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
