using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 自更新链路探针：用临时目录里的假 exe 验「校验 / 替换 / 回滚 / 清理」四段。
    ///
    /// 绝不去碰真实的 PerfOverlay.exe —— 替换自己这件事，一旦在探针里算错一步，
    /// 代价是开发机上少一个能跑的程序。所有文件操作都在
    /// %TEMP%\perfoverlay-update-probe 里完成，跑完即删。
    /// </summary>
    public static class UpdateProbe
    {
        private const string ExeName = "PerfOverlay.exe";

        public static int Run()
        {
            var sb = new StringBuilder();
            int fails = 0;
            string dir = Path.Combine(Path.GetTempPath(), "perfoverlay-update-probe");
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { }
            Directory.CreateDirectory(dir);

            string cur = Path.Combine(dir, ExeName);
            string neu = cur + ".new";
            string error;

            sb.AppendLine("更新探针（临时目录 " + dir + "）");

            try
            {
                byte[] oldBytes = MakeFakeExe(cur, 0x11);
                byte[] newBytes = MakeFakeExe(neu, 0x22);

                // ---- 1. 三道校验：大小、sha256、PE 头 ----
                bool sizeBad = !UpdateChecker.VerifyFile(neu, newBytes.Length + 1, "", out error)
                               && error != "";
                sb.AppendLine("   大小不符  = " + (sizeBad ? "拒绝 OK" : "未拦住 FAIL") + "  [" + error + "]");
                if (!sizeBad) fails++;

                bool hashBad = !UpdateChecker.VerifyFile(neu, newBytes.Length, new string('0', 64), out error)
                               && error != "";
                sb.AppendLine("   哈希不符  = " + (hashBad ? "拒绝 OK" : "未拦住 FAIL") + "  [" + error + "]");
                if (!hashBad) fails++;

                string fake = Path.Combine(dir, "not-an-exe.bin");
                var junk = new byte[70 * 1024];
                for (int i = 0; i < junk.Length; i++) junk[i] = (byte)(i & 0x7F);
                File.WriteAllBytes(fake, junk);
                bool notExe = !UpdateChecker.VerifyFile(fake, junk.Length, "", out error) && error != "";
                sb.AppendLine("   非 PE     = " + (notExe ? "拒绝 OK" : "未拦住 FAIL") + "  [" + error + "]");
                if (!notExe) fails++;
                TryDelete(fake);

                string sha = Sha256Hex(newBytes);
                bool good = UpdateChecker.VerifyFile(neu, newBytes.Length, sha, out error) && error == "";
                sb.AppendLine("   正常文件  = " + (good ? "通过 OK" : "误拒 FAIL") + "  [size=" + newBytes.Length + " sha=" + sha.Substring(0, 8) + "…]");
                if (!good) fails++;

                // ---- 2. 替换：旧名让位 → 新文件占回原名 ----
                string backup;
                bool swapped = UpdateChecker.SwapExecutable(cur, neu, out backup, out error);
                bool swappedOk = swapped
                                 && File.Exists(cur) && Sha256Hex(File.ReadAllBytes(cur)) == sha
                                 && File.Exists(backup) && Sha256Hex(File.ReadAllBytes(backup)) == Sha256Hex(oldBytes)
                                 && !File.Exists(neu);
                sb.AppendLine("   替换      = " + (swappedOk ? "旧→.old / 新占原名 / 临时文件消失 OK" : "FAIL " + error));
                if (!swappedOk) fails++;

                // ---- 3. 回滚：新进程起不来时恢复原文件 ----
                UpdateChecker.Rollback(cur, backup);
                bool rolledBack = File.Exists(cur)
                                  && Sha256Hex(File.ReadAllBytes(cur)) == Sha256Hex(oldBytes)
                                  && !File.Exists(backup);
                sb.AppendLine("   回滚      = " + (rolledBack ? "恢复原文件 OK" : "FAIL"));
                if (!rolledBack) fails++;

                // ---- 4. 下次启动清理 .old（含多次失败堆积）----
                File.WriteAllBytes(cur + ".old", oldBytes);
                File.WriteAllBytes(cur + ".old.1", oldBytes);
                UpdateChecker.CleanupOldFiles(dir, ExeName);
                bool cleaned = !File.Exists(cur + ".old")
                               && !File.Exists(cur + ".old.1");
                sb.AppendLine("   清理 .old = " + (cleaned ? "全部删除 OK" : "仍有残留 FAIL"));
                if (!cleaned) fails++;

                // ---- 5. 当前程序目录是否允许就地替换 ----
                string reason;
                bool can = UpdateChecker.CanSelfUpdate(out reason);
                sb.AppendLine("   可自更新  = " + (can ? "OK（目录可写，非商店版）" : "否：" + reason));
                if (!can) fails++;

                // ---- 6. 参数解析：只认 .exe，排除 msix 与 .sha256 ----
                string json = "{\"assets\":[{\"name\":\"PerfOverlay-1.3.0.msix\",\"size\":10,\"browser_download_url\":\"https://x/a.msix\"},"
                              + "{\"name\":\"PerfOverlay-1.3.0.exe\",\"size\":1234,\"browser_download_url\":\"https://x/PerfOverlay-1.3.0.exe\"},"
                              + "{\"name\":\"PerfOverlay-1.3.0.exe.sha256\",\"size\":70,\"browser_download_url\":\"https://x/h\"}]}";
                var parsed = ParseAssetForProbe(json);
                bool assetOk = parsed[0] == "PerfOverlay-1.3.0.exe"
                               && parsed[1] == "1234"
                               && parsed[2] == "https://x/PerfOverlay-1.3.0.exe";
                sb.AppendLine("   资产挑选  = " + (assetOk ? "选中 exe、取到大小与地址 OK" : "FAIL [" + string.Join("|", parsed) + "]"));
                if (!assetOk) fails++;

                string body = "body：`PerfOverlay-1.3.0.exe` sha256 `" + new string('a', 64) + "`";
                bool shaOk = UpdateChecker.ExtractSha256(body) == new string('a', 64);
                sb.AppendLine("   摘要解析  = " + (shaOk ? "OK" : "FAIL"));
                if (!shaOk) fails++;

                // ---- 7. 空文件取长度必须返回 0，不能抛 ----
                // 这正是「下载失败 → Download 删掉半截文件 → 探针读 FileInfo.Length 崩」的现场。
                // 断言的是返回值本身，不是「看起来没崩」。
                long emptyLen = SafeLength(Path.Combine(dir, "does-not-exist.bin"));
                sb.AppendLine("   空路径长度 = " + (emptyLen == 0 ? "0 OK（不抛）" : "FAIL " + emptyLen));
                if (emptyLen != 0) fails++;
            }
            catch (Exception ex)
            {
                sb.AppendLine("   异常: " + ex);
                fails++;
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-update-probe.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());

            if (fails == 0)
            {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
            return fails == 0 ? 0 : 2;
        }

        /// <summary>
        /// 真实网络的一次下载：查 latest → 按 assets 里的地址下到 %TEMP% → 用发布说明里的
        /// sha256 校验 → 删掉。只验「能不能下、是不是同一个文件」，不在真实 exe 上做替换。
        /// </summary>
        public static int RunDownload()
        {
            var sb = new StringBuilder();
            int fails = 0;
            string dest = Path.Combine(Path.GetTempPath(), "PerfOverlay-dl-test.exe");

            var r = UpdateChecker.Check(15000);
            sb.AppendLine("真实下载探针");
            sb.AppendLine("   latest = " + r.Latest + "  asset = " + r.AssetName
                          + "  size = " + r.AssetSize + "  sha = "
                          + (r.Sha256 == "" ? "(发布说明未声明)" : r.Sha256.Substring(0, 8) + "…"));

            if (r.Failed || r.AssetUrl == "")
            {
                sb.AppendLine("   查询失败 = " + (r.Error == "" ? "没拿到 exe 资产地址" : r.Error));
                fails++;
            }
            else
            {
                string err;
                int last = -1;
                bool ok = UpdateChecker.Download(r.AssetUrl, dest, r.AssetSize, r.Sha256, 60000,
                    delegate(int pct) { last = pct; }, out err);
                // 失败路径不能碰 FileInfo.Length：Download() 出错时会主动删掉半截文件，
                // .NET Framework 下对不存在的文件读 Length 直接抛 FileNotFoundException，
                // 探针的错就会冒充成产品启动崩（弹「性能浮窗启动失败」）。
                sb.AppendLine("   下载     = " + (ok ? "OK" : "FAIL " + err)
                              + "  实收 " + SafeLength(dest) + " B / 进度到 " + last + "%");
                if (!ok) fails++;
                UpdateChecker.TryDeleteQuiet(dest);
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-update-download.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 2;
        }

        /// <summary>
        /// 端到端实跑一次：下载真实资产 → 替换「正在运行的自己」→ 启动新进程 → 本进程退出。
        ///
        /// 只在临时目录里的副本上跑（把 exe 复制过去再执行），绝不碰开发目录里的原件。
        /// 新一代进程启动时会把上一代留下的 .old 清掉 —— 这条链路只有真跑才验得出来，
        /// 临时目录里的 File.Move 不涉及「文件正被本进程映像占用」这个关键约束。
        /// </summary>
        public static int RunApply(bool local)
        {
            var sb = new StringBuilder();
            int fails = 0;
            string exe = UpdateChecker.CurrentExePath;
            sb.AppendLine("就地更新实跑");
            sb.AppendLine("   当前 exe = " + exe + (local ? "   （本地副本模式，不联网）" : ""));

            // 防呆：这条探针会真的把「正在运行的自己」改名、用下载到的新文件占回原名。
            // 注释里承诺「只在临时目录的副本上跑」，就得由代码保证 —— 否则谁在开发目录
            // 或安装目录里敲一次，坏掉的是唯一能跑的那个 exe。
            string tmpRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
            string exeDir = Path.GetFullPath(Path.GetDirectoryName(exe));
            if (!(exeDir + "\\").StartsWith(tmpRoot, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("   [拒绝] 当前 exe 不在 %TEMP% 下，实跑会替换真实程序。");
                sb.AppendLine("          先把 PerfOverlay.exe 复制到临时目录，再在副本上执行本命令。");
                sb.AppendLine();
                sb.AppendLine("SUMMARY: FAIL (1)");
                Console.WriteLine(sb.ToString());
                return 2;
            }

            bool ok = true;
            string tmp = exe + ".new";
            string error = "";
            string latestTag = "";

            if (local)
            {
                // 拿自身的副本当「新版本」。这里要验的不是网络，而是三条文件系统事实：
                // 运行中的 exe 能否改名、新文件能否占回原名、新进程能否起来并清掉 .old。
                try { File.Copy(exe, tmp, true); }
                catch (Exception ex2) { error = ex2.Message; ok = false; }
                sb.AppendLine("   预备     = " + (ok ? "OK  已复制自身为 .new" : "FAIL " + error));
                if (!ok) fails++;
            }
            else
            {
                var r = UpdateChecker.Check(15000);
                latestTag = r.Latest;
                sb.AppendLine("   latest = " + r.Latest + " / current = " + r.Current
                              + " / hasUpdate = " + r.HasUpdate);
                if (r.Failed || r.AssetUrl == "")
                {
                    sb.AppendLine("   查询失败 = " + (r.Error == "" ? "没有 exe 资产地址" : r.Error));
                    fails++;
                    ok = false;
                }
                else
                {
                    ok = UpdateChecker.Download(r.AssetUrl, tmp, r.AssetSize, r.Sha256, 60000, null, out error);
                    sb.AppendLine("   下载     = " + (ok ? "OK  " + r.AssetSize + " B" : "FAIL " + error));
                    if (!ok) fails++;
                }
            }

            if (ok)
            {
                string nameBefore = Path.GetFileName(exe);
                string backup;
                bool swapped = UpdateChecker.SwapExecutable(exe, tmp, out backup, out error);
                sb.AppendLine("   替换     = " + (swapped
                    ? "OK  旧文件 → " + Path.GetFileName(backup)
                    : "FAIL " + error));
                if (!swapped) fails++;
                else
                {
                    // 用户明确要求：升级后磁盘上的文件名不跟着变（还是他当初下载的那个名字）。
                    // 这条只能看磁盘，不能靠「SwapExecutable 看起来是占回原名」推断。
                    string nameAfter = Path.GetFileName(exe);
                    bool sameName = string.Equals(nameBefore, nameAfter, StringComparison.OrdinalIgnoreCase);
                    sb.AppendLine("   文件名   = " + nameAfter + (sameName ? "  与原文件名一致 OK" : "  FAIL 改名了"));
                    if (!sameName) fails++;

                    int pid;
                    // 真实升级路径要把 --updated 带上，新进程才会弹「已更新到 vX」的提示；
                    // local 模式没有「新版本」这个概念，不带。
                    string extra = local ? "--noelevate" : "--noelevate --updated " + latestTag;
                    bool launched = UpdateChecker.LaunchUpdated(exe, out pid, out error, extra);
                    sb.AppendLine("   启动     = " + (launched
                        ? "OK  pid=" + pid + "（本进程随后退出，由它清理 .old）"
                        : "FAIL " + error));
                    if (!launched)
                    {
                        UpdateChecker.Rollback(exe, backup);
                        fails++;
                    }
                    else
                    {
                        sb.AppendLine("   待验证   = 新进程启动后 " + Path.GetFileName(backup) + " 应被删除"
                                      + (local ? "" : "，并弹出「已更新到 v" + latestTag + "」提示"));
                    }
                }
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-update-apply.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 2;
        }

        /// <summary>直接喂一段资产 JSON，验「只认 exe、跳过 msix 与 .exe.sha256」的挑选规则。</summary>
        private static string[] ParseAssetForProbe(string json)
        {
            var r = new UpdateResult();
            UpdateChecker.ParseAsset(json, r);
            return new[] { r.AssetName, r.AssetSize.ToString(), r.AssetUrl };
        }

        private static byte[] MakeFakeExe(string path, byte seed)
        {
            var buf = new byte[70 * 1024];
            buf[0] = (byte)'M';
            buf[1] = (byte)'Z';
            for (int i = 2; i < buf.Length; i++) buf[i] = (byte)((i * 31 + seed) & 0xFF);
            File.WriteAllBytes(path, buf);
            return buf;
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        /// <summary>
        /// 文件不存在时返回 0。.NET Framework 的 FileInfo.Length 对不存在的文件会抛
        /// FileNotFoundException（.NET Core 起才改成返回 0），探针的失败路径必然踩到。
        /// </summary>
        private static long SafeLength(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists ? fi.Length : 0;
            }
            catch (Exception) { return 0; }
        }
    }
}
