using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace PerfOverlay.Services
{
    /// <summary>一次检查更新的结果。</summary>
    public sealed class UpdateResult
    {
        /// <summary>当前程序版本，如 0.9.2。</summary>
        public string Current = "";
        /// <summary>GitHub 上最新版本，如 0.9.3；查询失败时为空。</summary>
        public string Latest = "";
        /// <summary>发布页地址（releases/latest 会自动跳到最新 tag）。</summary>
        public string Url = "";
        /// <summary>最新版本比当前新。</summary>
        public bool HasUpdate;
        /// <summary>这次检查没成功，原因在 Error 里。</summary>
        public bool Failed;
        /// <summary>失败原因，直接给用户看的一句话。</summary>
        public string Error = "";
        /// <summary>最新版本 exe 的直接下载地址（assets 里的 browser_download_url）。</summary>
        public string AssetUrl = "";
        /// <summary>资产文件名，如 PerfOverlay-1.3.0.exe。</summary>
        public string AssetName = "";
        /// <summary>资产字节数，用于下载后校验；0 = 未知。</summary>
        public long AssetSize;
        /// <summary>发布说明里声明的 sha256（可选），用于下载后校验。</summary>
        public string Sha256 = "";
    }

    /// <summary>
    /// 检查并执行更新：问一次 GitHub 的 releases/latest，把 tag 跟程序集版本比一下；
    /// 有新版就下载同一个 release 里的 exe，校验后用它替换自己并重启。
    ///
    /// 替换为什么不是「删掉旧 exe 再写新的」：Windows 对正在运行的映像加锁，
    /// File.Delete 必然失败。合法做法只有「同卷改名」——旧 exe 先改成 .old，
    /// 新文件再占回原名，旧进程退出后由下一次启动清理 .old。
    ///
    /// 解析不引第三方 JSON 库：整个程序只有这一个 HTTP 调用，需要的就是几个短字符串，
    /// 手写正则比拖进 Newtonsoft 更划算（也保住了「单文件零依赖」）。
    /// </summary>
    public static class UpdateChecker
    {
        public const string RepoUrl = "https://github.com/cjx2022/PerfOverlay";
        public const string ReleasesUrl = "https://github.com/cjx2022/PerfOverlay/releases/latest";

        private const string ApiUrl = "https://api.github.com/repos/cjx2022/PerfOverlay/releases/latest";

        /// <summary>当前版本，如 "0.9.2" 或 "1.2.3.1"。取程序集版本，改版本号只改 csproj。</summary>
        public static string CurrentVersion
        {
            get
            {
                try
                {
                    var v = Assembly.GetExecutingAssembly().GetName().Version;
                    if (v == null) return "0.0.0";
                    // Revision 非 0 时必须带上第四段：只取三段会把 1.2.3.1 说成 "1.2.3"，
                    // 于是 Compare(latest="1.2.3.1", current="1.2.3") 永远 > 0 ——
                    // 更新装成功了却每次都还提示有新版，反复下载、反复重启。
                    return v.Revision > 0
                        ? string.Format("{0}.{1}.{2}.{3}", v.Major, v.Minor, v.Build, v.Revision)
                        : string.Format("{0}.{1}.{2}", v.Major, v.Minor, v.Build);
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
                // .NET 4.8 默认走系统默认协议，但机器上被组策略改过时会落到 TLS 1.0 而被 GitHub 拒，
                // 显式补一条最省事。
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
                catch (Exception) { }

                var req = (HttpWebRequest)WebRequest.Create(ApiUrl);
                // GitHub API 强制要求 User-Agent，缺了直接 403
                req.UserAgent = "PerfOverlay/" + r.Current;
                req.Accept = "application/vnd.github+json";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                string json;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var stream = resp.GetResponseStream())
                using (var sr = new StreamReader(stream, Encoding.UTF8))
                {
                    json = sr.ReadToEnd();
                }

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

                ParseAsset(json, r);
                r.Sha256 = ExtractSha256(JsonField(json, "body"));

                r.HasUpdate = Compare(r.Latest, r.Current) > 0;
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

        /// <summary>
        /// 从 releases/latest 的 JSON 里挑出 exe 资产。仓库里同时有 msix 与 exe，只认以 .exe
        /// 结尾的地址（`.exe.sha256` 自然被排除）。
        ///
        /// 不能用「name…size…url」一条正则贯穿：asset 中间的 uploader 是嵌套对象，
        /// 带自己的大括号，`[^}]*?` 会在那里断掉（1.2.0 实测 Selector 直接空手而归）。
        /// 改成先定位每个 browser_download_url，再往前取最近的 name / size。
        /// </summary>
        internal static void ParseAsset(string json, UpdateResult r)
        {
            if (string.IsNullOrEmpty(json)) return;
            foreach (Match um in Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\""))
            {
                string url = um.Groups[1].Value;
                if (!url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                r.AssetUrl = url;
                // 往前 3000 字符足够覆盖同一个 asset 的 name / size；取「最近的一个」
                // 就不会串到前一个资产上去。
                string head = json.Substring(0, um.Index);
                int from = Math.Max(0, head.Length - 3000);
                string window = head.Substring(from);

                var nm = Regex.Matches(window, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                if (nm.Count > 0) r.AssetName = nm[nm.Count - 1].Groups[1].Value;

                var sz = Regex.Matches(window, "\"size\"\\s*:\\s*(\\d+)");
                if (sz.Count > 0)
                {
                    long n;
                    if (long.TryParse(sz[sz.Count - 1].Groups[1].Value, out n)) r.AssetSize = n;
                }
                return;
            }
        }

        /// <summary>发布说明里写了 `sha256 &lt;64 hex&gt;` 就取出来，没写返回空。</summary>
        public static string ExtractSha256(string body)
        {
            if (string.IsNullOrEmpty(body)) return "";
            var m = Regex.Match(body, "sha256[^0-9a-fA-F]{0,10}([0-9a-fA-F]{64})");
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
        }

        /// <summary>当前进程正在跑的 exe 完整路径。</summary>
        public static string CurrentExePath
        {
            get
            {
                try { return System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName; }
                catch (Exception)
                {
                    try { return System.Reflection.Assembly.GetExecutingAssembly().Location; }
                    catch (Exception) { return ""; }
                }
            }
        }

        /// <summary>
        /// 能不能就地替换自己。两条硬门槛：
        /// 1) 不是 MSIX / 商店安装 —— WindowsApps 下的 exe 只读，只能由商店更新；
        /// 2) 所在目录可写 —— 放在 Program Files 又没提权时，rename 必然失败。
        /// 不满足就退回「打开下载页」，让用户手动替换。
        /// </summary>
        public static bool CanSelfUpdate(out string reason)
        {
            reason = "";
            string exe = CurrentExePath;
            if (exe == "") { reason = L10n.T("L.UpdNoPath"); return false; }
            if (exe.IndexOf("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = L10n.T("L.UpdMsix");
                return false;
            }
            try
            {
                string dir = Path.GetDirectoryName(exe);
                string probe = Path.Combine(dir, ".perfoverlay-write-probe");
                File.WriteAllBytes(probe, new byte[] { 1 });
                File.Delete(probe);
            }
            catch (Exception)
            {
                reason = L10n.T("L.UpdNeedWritable");
                return false;
            }
            return true;
        }

        /// <summary>
        /// 下载到 exe 同目录的临时文件 —— 必须同卷，否则最后一步 rename 会跨卷失败。
        /// 下完立刻校验大小 / sha256 / PE 头，不合格就删掉，绝不把半个文件留在原地。
        /// </summary>
        public static bool Download(string url, string destPath, long expectedSize, string expectedSha,
                                    int timeoutMs, Action<int> progress, out string error)
        {
            error = "";
            try
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
                catch (Exception) { }

                var req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "PerfOverlay/" + CurrentVersion;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                // releases/download 会 302 到 objects.githubusercontent.com，必须跟随
                req.AllowAutoRedirect = true;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var input = resp.GetResponseStream())
                using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    long total = resp.ContentLength > 0 ? resp.ContentLength : expectedSize;
                    var buf = new byte[64 * 1024];
                    long got = 0;
                    int n;
                    while ((n = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        output.Write(buf, 0, n);
                        got += n;
                        if (progress != null && total > 0)
                        {
                            int pct = (int)(got * 100 / total);
                            if (pct > 100) pct = 100;
                            progress(pct);
                        }
                    }
                }

                var fi = new FileInfo(destPath);
                if (!VerifyFile(destPath, expectedSize, expectedSha, out error))
                {
                    TryDeleteQuiet(destPath);
                    return false;
                }
                return true;
            }
            catch (WebException we)
            {
                error = DescribeWebError(we);
                TryDeleteQuiet(destPath);
                return false;
            }
            catch (Exception ex)
            {
                error = L10n.F("L.ErrCheckPrefix", Short(ex.Message));
                TryDeleteQuiet(destPath);
                return false;
            }
        }

        /// <summary>
        /// 新版本落到磁盘上该叫什么名字。
        ///
        /// 优先用发布资产的真名（`PerfOverlay-1.2.1.exe`）—— 那才是用户点下载会拿到的名字，
        /// 装完和官网给的完全一致。资产名缺失或不合规时按「PerfOverlay-版本.exe」兜底，
        /// 再不行才沿用当前名。只用文件名，绝不让 URL 里的路径跑进本地目录。
        /// </summary>
        public static string TargetFileName(string assetName, string latest, string fallbackName)
        {
            string n = "";
            try { n = Path.GetFileName((assetName ?? "").Trim()); }
            catch (Exception) { n = ""; }
            if (n.Length > 4 && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && n.IndexOfAny(new[] { '\\', '/', ':', '*' }) < 0)
                return n;

            if (!string.IsNullOrEmpty(latest))
            {
                string v = latest.Trim().TrimStart('v', 'V');
                if (v.Length > 0 && v.IndexOfAny(new[] { '\\', '/', ':', '*', '?' }) < 0)
                {
                    string prod = ProductPrefix(Path.GetFileName(fallbackName ?? ""));
                    if (prod == "") prod = "PerfOverlay";
                    return prod + "-" + v + ".exe";
                }
            }

            string fb = "";
            try { fb = Path.GetFileName(fallbackName ?? ""); }
            catch (Exception) { fb = ""; }
            return fb;
        }

        /// <summary>
        /// 「PerfOverlay-1.2.0」→「PerfOverlay」：去掉尾部版本数字段，拿到产品族前缀。
        /// 清理旧文件时靠它认出「同一个程序的其他版本」，而不是误删别人的 exe.old。
        /// 认不出（本来就没有版本段、或前缀太短）就返回空，调用方跳过族扫描。
        /// </summary>
        private static string ProductPrefix(string exeName)
        {
            try
            {
                string stem = Path.GetFileNameWithoutExtension(exeName ?? "");
                var m = Regex.Match(stem, @"^(.*?)[\-_ .]?[vV]?\d+(\.\d+)*$");
                if (!m.Success) return "";
                string p = m.Groups[1].Value.TrimEnd('-', '_', '.', ' ');
                return p.Length >= 3 ? p : "";
            }
            catch (Exception) { return ""; }
        }

        private static bool IsSamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                                     StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 把下载好的新文件落成「新版本应有的文件名」，并让正在运行的旧 exe 让位。
        ///
        /// Windows 不允许删除正在运行的映像，但**允许在同一卷内改名**它。顺序是刻意的：
        ///   ① 新文件先放到目标名（这步失败，旧 exe 一根毫毛都没动，最坏等于什么都没发生）
        ///   ② 旧 exe → .old（改名不是删除；失败就把刚放好的新文件删掉，回到零改动）
        ///   ③ 由调用方启动目标文件
        /// 目标名与当前名相同时（资产名不带版本号）退化成「占回原名」，行为与旧版一致。
        /// 真正的删除交给下一次启动的 CleanupOldFiles()（那时旧进程已退出、文件不再被锁）。
        /// </summary>
        public static bool SwapExecutable(string currentExe, string newFile, string targetName,
                                          out string targetPath, out string backupPath, out string error)
        {
            targetPath = "";
            backupPath = currentExe + ".old";
            error = "";
            try
            {
                string dir = Path.GetDirectoryName(currentExe);
                if (string.IsNullOrEmpty(dir)) { error = L10n.T("L.UpdNoPath"); return false; }
                if (string.IsNullOrEmpty(targetName)) targetName = Path.GetFileName(currentExe);
                targetPath = Path.Combine(dir, targetName);
            }
            catch (Exception ex)
            {
                error = L10n.F("L.UpdRenameFailed", Short(ex.Message));
                return false;
            }

            try { if (File.Exists(backupPath)) File.Delete(backupPath); }
            catch (Exception) { }

            bool sameName = IsSamePath(targetPath, currentExe);

            if (!sameName)
            {
                // 目标位置上的同名旧文件（上次半途而废、或用户手动放的）必须先清掉，
                // 否则 File.Move 直接失败。清不掉说明被别的进程占着，此时报错不前进。
                if (File.Exists(targetPath))
                {
                    try { File.Delete(targetPath); }
                    catch (Exception ex)
                    {
                        error = L10n.F("L.UpdRenameFailed", Short(ex.Message));
                        return false;
                    }
                }
            }

            try
            {
                File.Move(newFile, targetPath);
            }
            catch (Exception ex)
            {
                error = L10n.F("L.UpdRenameFailed", Short(ex.Message));
                return false;
            }

            try
            {
                File.Move(currentExe, backupPath);
            }
            catch (Exception ex)
            {
                // 旧 exe 没能让位：把刚落成的新文件撤掉，别留两个并存的身份
                if (!sameName) TryDeleteQuiet(targetPath);
                error = L10n.F("L.UpdRenameFailed", Short(ex.Message));
                return false;
            }

            return true;
        }

        /// <summary>旧版两参调用（目标名与当前名相同）的兼容入口，自检与老探针用。</summary>
        public static bool SwapExecutable(string currentExe, string newFile,
                                          out string backupPath, out string error)
        {
            string landed;
            return SwapExecutable(currentExe, newFile, Path.GetFileName(currentExe),
                                  out landed, out backupPath, out error);
        }

        /// <summary>启动新 exe。带 --takeover：新进程要等旧进程释放单实例互斥体再继续。</summary>
        public static bool LaunchUpdated(string exePath, out string error)
        {
            int pid;
            return LaunchUpdated(exePath, out pid, out error);
        }

        /// <summary>同 4 参版，只是调用方不关心 pid（产品路径都走这条）。</summary>
        public static bool LaunchUpdated(string exePath, out string error, string extraArgs)
        {
            int pid;
            return LaunchUpdated(exePath, out pid, out error, extraArgs);
        }

        /// <summary>同上，另带出新进程 pid（端到端探针要能杀掉自己拉起的那个实例）。</summary>
        public static bool LaunchUpdated(string exePath, out int pid, out string error, string extraArgs = null)
        {
            pid = 0;
            error = "";
            try
            {
                // --takeover 必须带：新进程要等旧进程释放单实例互斥体。
                // extraArgs 只有探针会用（加 --noelevate 避免自动提权弹 UAC 打断自动化）。
                string args = "--takeover" + (string.IsNullOrEmpty(extraArgs) ? "" : " " + extraArgs);
                var psi = new System.Diagnostics.ProcessStartInfo(exePath, args);
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exePath);
                var p = System.Diagnostics.Process.Start(psi);
                if (p != null) pid = p.Id;
                return true;
            }
            catch (Exception ex)
            {
                error = L10n.F("L.UpdLaunchFailed", Short(ex.Message));
                return false;
            }
        }

        /// <summary>
        /// 启动时清理上次更新留下的 .old（此刻旧进程已退出，文件解锁）。
        /// 删不掉就留着，下次启动再试 —— 绝不因为清理失败影响启动。
        /// </summary>
        public static void CleanupOldFiles()
        {
            try
            {
                string exe = CurrentExePath;
                if (exe == "") return;
                CleanupOldFiles(Path.GetDirectoryName(exe), Path.GetFileName(exe));
            }
            catch (Exception) { }
        }

        /// <summary>指定目录的清理版本；自检用临时目录，不必去动真实 exe 的邻居。</summary>
        public static void CleanupOldFiles(string dir, string exeName)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(exeName)) return;
                if (!Directory.Exists(dir)) return;

                // ① 本次更新留下的：<新文件名>.old
                foreach (var f in Directory.GetFiles(dir, exeName + ".old*"))
                {
                    try { File.Delete(f); } catch (Exception) { }
                }

                // ② 历史上别的版本名留下的：PerfOverlay-1.1.0.exe.old
                //    没有这一条，「文件名随版本变」之后就永远没人来收拾上一代的残骸（当前名对不上）。
                //    限定产品族前缀 + 必须形如 *.exe.old，别人的 exe.old 不会被碰。
                string prefix = ProductPrefix(exeName);
                if (prefix == "") return;
                foreach (var f in Directory.GetFiles(dir, prefix + "*"))
                {
                    string leaf = Path.GetFileName(f);
                    if (leaf.IndexOf(".exe.old", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try { File.Delete(f); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 下载后的三道校验，缺一道都可能把半个文件或别人的文件装成程序：
        /// 大小（对上 asset 声明的字节数）→ sha256（发布说明里写了才查）→ PE 头 + 最低体量。
        /// 独立成方法是为了自检能直接喂坏文件，不用真联网。
        /// </summary>
        public static bool VerifyFile(string path, long expectedSize, string expectedSha, out string error)
        {
            error = "";
            var fi = new FileInfo(path);
            if (!fi.Exists) { error = L10n.T("L.UpdNotExe"); return false; }
            if (expectedSize > 0 && fi.Length != expectedSize)
            {
                error = L10n.F("L.UpdSizeMismatch", fi.Length, expectedSize);
                return false;
            }
            if (!string.IsNullOrEmpty(expectedSha) && Sha256Of(path) != expectedSha)
            {
                error = L10n.T("L.UpdHashMismatch");
                return false;
            }
            if (fi.Length < 64 * 1024 || !LooksLikeExe(path))
            {
                error = L10n.T("L.UpdNotExe");
                return false;
            }
            return true;
        }

        /// <summary>
        /// 替换后新进程没起来：删掉刚落成的新文件，把 .old 改回原名，恢复成能跑的原文件。
        /// landed 与 restoreTo 相同（同名替换）时就是「删新文件 → 改回原名」。
        /// </summary>
        public static void Rollback(string landed, string backup, string restoreTo)
        {
            try
            {
                if (!File.Exists(backup)) return;
                if (!IsSamePath(landed, restoreTo))
                {
                    try { if (File.Exists(landed)) File.Delete(landed); }
                    catch (Exception) { }
                }
                try { if (File.Exists(restoreTo)) File.Delete(restoreTo); }
                catch (Exception) { }
                File.Move(backup, restoreTo);
            }
            catch (Exception) { }
        }

        /// <summary>两参版：目标名与原名相同（旧调用点与自检用）。</summary>
        public static void Rollback(string currentExe, string backup)
        {
            Rollback(currentExe, backup, currentExe);
        }

        public static void TryDeleteQuiet(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        private static bool LooksLikeExe(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int a = fs.ReadByte(), b = fs.ReadByte();
                    return a == 'M' && b == 'Z';
                }
            }
            catch (Exception) { return false; }
        }

        private static string Sha256Of(string path)
        {
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var hash = sha.ComputeHash(fs);
                    var sb = new StringBuilder(hash.Length * 2);
                    foreach (var b in hash) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch (Exception) { return ""; }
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

        private static List<int> Split(string s)
        {
            var list = new List<int>();
            if (string.IsNullOrEmpty(s)) return list;
            foreach (var part in Normalize(s).Split('.'))
            {
                int n;
                if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) list.Add(n);
                else break;
            }
            return list;
        }
    }
}
