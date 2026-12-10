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

                // ---- 2. 替换：新文件落成「新版本文件名」，旧文件让位成 .old ----
                // 这一段的重点已经从「占回原名」改成「文件名跟着版本走」：
                // PerfOverlay.exe → PerfOverlay-9.9.9.exe，旧名只剩 .old 残骸。
                string target = "PerfOverlay-9.9.9.exe";
                string landed, backup;
                bool swapped = UpdateChecker.SwapExecutable(cur, neu, target, out landed, out backup, out error);
                bool landedOk = swapped
                                && File.Exists(landed)
                                && Path.GetFileName(landed) == target
                                && Sha256Hex(File.ReadAllBytes(landed)) == sha
                                && !File.Exists(cur)
                                && File.Exists(backup) && Sha256Hex(File.ReadAllBytes(backup)) == Sha256Hex(oldBytes)
                                && !File.Exists(neu);
                sb.AppendLine("   替换改名  = " + (landedOk
                    ? "旧→" + Path.GetFileName(backup) + " / 新占 " + target + " / 旧名消失 OK"
                    : "FAIL " + error));
                if (!landedOk) fails++;

                // ---- 3. 回滚：新进程起不来时连名带文件都恢复 ----
                UpdateChecker.Rollback(landed, backup, cur);
                bool rolledBack = File.Exists(cur)
                                  && Sha256Hex(File.ReadAllBytes(cur)) == Sha256Hex(oldBytes)
                                  && !File.Exists(backup) && !File.Exists(landed);
                sb.AppendLine("   回滚      = " + (rolledBack ? "恢复原文件名与原文件 OK" : "FAIL"));
                if (!rolledBack) fails++;

                // ---- 4. 下次启动清理 .old：当前名的、以及上一代别的版本名留下的 ----
                File.WriteAllBytes(cur + ".old", oldBytes);
                File.WriteAllBytes(cur + ".old.1", oldBytes);
                File.WriteAllBytes(Path.Combine(dir, "PerfOverlay-9.9.9.exe.old"), oldBytes);
                UpdateChecker.CleanupOldFiles(dir, target);
                bool cleaned = !File.Exists(cur + ".old")
                               && !File.Exists(cur + ".old.1")
                               && !File.Exists(Path.Combine(dir, "PerfOverlay-9.9.9.exe.old"));
                sb.AppendLine("   清理 .old = " + (cleaned ? "含跨版本残骸全部删除 OK" : "仍有残留 FAIL"));
                if (!cleaned) fails++;

                // ---- 4b. 目标名解析：优先用资产名，缺了才按版本兜底 ----
                string n1 = UpdateChecker.TargetFileName("PerfOverlay-1.3.0.exe", "1.3.0", "PerfOverlay-1.2.0.exe");
                string n2 = UpdateChecker.TargetFileName("", "v1.3.0", "PerfOverlay-1.2.0.exe");
                string n3 = UpdateChecker.TargetFileName("PerfOverlay-1.3.0.msix", "", "PerfOverlay-1.2.0.exe");
                bool nameOk = n1 == "PerfOverlay-1.3.0.exe" && n2 == "PerfOverlay-1.3.0.exe"
                              && n3 == "PerfOverlay-1.2.0.exe";
                sb.AppendLine("   目标名    = " + (nameOk
                    ? "资产名优先 / 无资产名按版本兜底 / 非 exe 回退当前名 OK"
                    : "FAIL [" + n1 + "|" + n2 + "|" + n3 + "]"));
                if (!nameOk) fails++;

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
            string oldName = Path.GetFileName(exe);
            // local 模式拿一个假版本当目标名，专门验「文件名跟着版本变」这条；
            // 联网模式用资产真名，那才是用户装完会看到的文件名。
            string targetName = local
                ? UpdateChecker.TargetFileName("", "9.9.9", oldName)
                : UpdateChecker.TargetFileName("", "", oldName);
            string tmp = Path.Combine(Path.GetDirectoryName(exe), targetName + ".new");
            string error = "";
            string latestTag = "";

            if (local)
            {
                // 拿自身的副本当「新版本」。这里要验的不是网络，而是四条文件系统事实：
                // 运行中的 exe 能否改名、新文件能否落到新名字上、旧名是否消失、新进程能否起来并清掉 .old。
                try { File.Copy(exe, tmp, true); }
                catch (Exception ex2) { error = ex2.Message; ok = false; }
                sb.AppendLine("   预备     = " + (ok ? "OK  已复制自身为 " + Path.GetFileName(tmp) : "FAIL " + error));
                if (!ok) fails++;
            }
            else
            {
                var r = UpdateChecker.Check(15000);
                latestTag = r.Latest;
                targetName = UpdateChecker.TargetFileName(r.AssetName, r.Latest, oldName);
                tmp = Path.Combine(Path.GetDirectoryName(exe), targetName + ".new");
                sb.AppendLine("   latest = " + r.Latest + " / current = " + r.Current
                              + " / hasUpdate = " + r.HasUpdate
                              + " / 目标名 = " + targetName);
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
                string landed, backup;
                bool swapped = UpdateChecker.SwapExecutable(exe, tmp, targetName, out landed, out backup, out error);
                sb.AppendLine("   替换     = " + (swapped
                    ? "OK  " + nameBefore + " → " + Path.GetFileName(landed)
                      + "，旧名让位为 " + Path.GetFileName(backup)
                    : "FAIL " + error));
                if (!swapped) fails++;
                else
                {
                    // 用户明确要求：更新后磁盘上的文件名要换成新版本的文件名。
                    // 这条只能看磁盘，不能靠「SwapExecutable 传了 targetName」推断。
                    string nameAfter = Path.GetFileName(landed);
                    bool renamed = string.Equals(nameBefore, targetName, StringComparison.OrdinalIgnoreCase)
                                   || (File.Exists(landed)
                                       && string.Equals(nameAfter, targetName, StringComparison.OrdinalIgnoreCase)
                                       && !File.Exists(Path.Combine(Path.GetDirectoryName(exe), nameBefore)));
                    sb.AppendLine("   文件名   = " + nameAfter + (renamed
                        ? "  为目标名 OK（旧名已消失）"
                        : "  FAIL 仍是旧名"));
                    if (!renamed) fails++;

                    int pid;
                    // 真实升级路径要把 --updated / --from / --renamed 都带上，新进程才会弹
                    // 「更新成功」弹窗；local 模式也用假版本号走一遍，验弹窗链路本身通不通。
                    string extra = local
                        ? "--noelevate --updated 9.9.9 --from " + UpdateChecker.CurrentVersion
                          + " --renamed \"" + nameBefore + "\""
                        : "--noelevate --updated " + latestTag + " --from " + UpdateChecker.CurrentVersion
                          + " --renamed \"" + nameBefore + "\"";
                    bool launched = UpdateChecker.LaunchUpdated(landed, out pid, out error, extra);
                    sb.AppendLine("   启动     = " + (launched
                        ? "OK  pid=" + pid + "（本进程随后退出，由它清理 .old）"
                        : "FAIL " + error));
                    if (!launched)
                    {
                        UpdateChecker.Rollback(landed, backup, exe);
                        fails++;
                    }
                    else
                    {
                        sb.AppendLine("   待验证   = 新进程启动后 " + Path.GetFileName(backup) + " 应被删除"
                                      + "，并弹出「更新成功」弹窗");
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

        /// <summary>
        /// 开机启动项跟随改名：更新把 exe 换成新文件名后，HKCU\...\Run 里的旧路径会让自启失效。
        ///
        /// 会**临时**改写用户真实的 Run 值，所以全程 try/finally：先备份原值，写一个指向
        /// 不存在路径的假值，跑一次 RepointIfNeeded，断言被重指到当前 exe，最后无论成败都恢复原状
        /// （原来没有这个值就删掉）。跑出来的结论直接看注册表，不看返回值。
        /// </summary>
        public static int RunRepoint()
        {
            var sb = new StringBuilder();
            int fails = 0;
            const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string Name = "PerfOverlay";
            object original = null;
            bool hadValue = false;

            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) { Console.WriteLine("取不到 Run 键"); return 2; }
                    original = k.GetValue(Name, null);
                    hadValue = original != null;
                    sb.AppendLine("开机启动重指探针");
                    sb.AppendLine("   原值     = " + (hadValue ? "\"" + original + "\"" : "（未设置）"));

                    // 假装上一版留下的旧路径
                    k.SetValue(Name, "\"C:\\no-such-dir\\PerfOverlay-1.2.0.exe\" --startup",
                               Microsoft.Win32.RegistryValueKind.String);
                }

                bool repointed = StartupHelper.RepointIfNeeded();
                string now = "";
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false))
                    now = k == null ? "" : (k.GetValue(Name, "") as string ?? "");

                string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                bool okNow = now.IndexOf(self, StringComparison.OrdinalIgnoreCase) >= 0
                             && now.IndexOf("--startup", StringComparison.OrdinalIgnoreCase) >= 0;
                sb.AppendLine("   重指     = " + (repointed ? "执行了" : "未执行 FAIL"));
                sb.AppendLine("   现值     = " + now);
                sb.AppendLine("   断言     = " + (okNow ? "已指向当前 exe 且带 --startup OK" : "仍指向旧路径 FAIL"));
                if (!repointed || !okNow) fails++;

                // 已经是正确值了，再跑一次不该重复写（写成 false 才算「条件判断有效」）
                bool again = StartupHelper.RepointIfNeeded();
                sb.AppendLine("   重复调用 = " + (again ? "又写了一次 FAIL" : "不再动 OK"));
                if (again) fails++;
            }
            catch (Exception ex)
            {
                sb.AppendLine("   异常: " + ex.Message);
                fails++;
            }
            finally
            {
                try
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                    {
                        if (k != null)
                        {
                            if (hadValue)
                                k.SetValue(Name, original, Microsoft.Win32.RegistryValueKind.String);
                            else
                                k.DeleteValue(Name, false);
                        }
                    }
                    sb.AppendLine("   已恢复   = " + (hadValue ? "写回原值" : "删除测试值"));
                }
                catch (Exception ex) { sb.AppendLine("   恢复失败 = " + ex.Message); fails++; }
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 2;
        }

        /// <summary>
        /// 快捷方式重指探针：在临时目录里造三种 .lnk（指向旧文件 / 指向别的程序 / 同名但在别处），
        /// 跑 RepointIn 后只看磁盘上读回来的 TargetPath —— 只该改第一种。
        /// 走的是和产品完全相同的读写代码路径，只是目录换成临时目录，绝不动用户真实的桌面。
        /// </summary>
        public static int RunShortcut()
        {
            var sb = new StringBuilder();
            int fails = 0;
            string root = Path.Combine(Path.GetTempPath(), "perfoverlay-lnk-probe");
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception) { }
            string dir = Path.Combine(root, "app");
            string other = Path.Combine(root, "other");
            string links = Path.Combine(root, "links");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(other);
            Directory.CreateDirectory(links);

            string oldExe = Path.Combine(dir, "PerfOverlay-1.2.0.exe");
            string newExe = Path.Combine(dir, "PerfOverlay-1.2.1.exe");
            string strayExe = Path.Combine(other, "PerfOverlay-1.2.0.exe");
            string otherExe = Path.Combine(dir, "Notepad.exe");

            sb.AppendLine("快捷方式重指探针（" + root + "）");

            try
            {
                File.WriteAllBytes(oldExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(strayExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(newExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(otherExe, new byte[] { 0x4D, 0x5A });

                string lnkOld = Path.Combine(links, "指向旧文件.lnk");
                string lnkOther = Path.Combine(links, "指向别的程序.lnk");
                string lnkStray = Path.Combine(links, "同名但别处.lnk");
                if (!MakeLnk(lnkOld, oldExe) || !MakeLnk(lnkOther, otherExe) || !MakeLnk(lnkStray, strayExe))
                {
                    sb.AppendLine("   造样例   = FAIL（WScript.Shell 不可用）");
                    Console.WriteLine(sb.ToString());
                    return 2;
                }

                var rep = ShortcutFixer.RepointIn(new[] { links }, "PerfOverlay-1.2.0.exe", newExe);
                sb.AppendLine("   统计     = " + rep.Summary());

                string tOld = ReadLnk(lnkOld), tOther = ReadLnk(lnkOther), tStray = ReadLnk(lnkStray);
                bool a = string.Equals(tOld, newExe, StringComparison.OrdinalIgnoreCase);
                bool b = string.Equals(tOther, otherExe, StringComparison.OrdinalIgnoreCase);
                bool c = string.Equals(tStray, strayExe, StringComparison.OrdinalIgnoreCase);

                sb.AppendLine("   指向旧文件 = " + (a ? "已改为新文件 OK" : "未改 FAIL → " + tOld));
                sb.AppendLine("   指向别处   = " + (b ? "未被动 OK" : "被误改 FAIL → " + tOther));
                sb.AppendLine("   同名他目录 = " + (c ? "未被动 OK" : "被误改 FAIL → " + tStray));
                if (!a) fails++;
                if (!b) fails++;
                if (!c) fails++;
                if (rep.Changed != 1) { sb.AppendLine("   改动计数   = FAIL 期望 1"); fails++; }
                if (rep.Failed != 0) { sb.AppendLine("   失败计数   = FAIL 期望 0"); fails++; }
            }
            catch (Exception ex)
            {
                sb.AppendLine("   异常: " + ex.Message);
                fails++;
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-shortcut-probe.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 2;
        }

        /// <summary>
        /// 真实目录版：在用户桌面上造一个**明确命名**的测试快捷方式（指向临时目录里的假旧文件），
        /// 跑产品同款 RepointInstalled（桌面 + 公共桌面 + 开始菜单 + 任务栏 pin），
        /// 断言它被改到新文件、且扫描确实覆盖到了真实目录。finally 里删掉这一个 lnk，
        /// 判据严格到「同目录 + 同旧名」，不可能碰到用户自己的快捷方式。
        /// </summary>
        public static int RunShortcutReal()
        {
            var sb = new StringBuilder();
            int fails = 0;
            string dir = Path.Combine(Path.GetTempPath(), "perfoverlay-lnk-real");
            string deskLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "_PerfOverlay快捷方式测试.lnk");
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { }
            Directory.CreateDirectory(dir);

            string oldExe = Path.Combine(dir, "PerfOverlay-1.2.0.exe");
            string newExe = Path.Combine(dir, "PerfOverlay-1.2.1.exe");
            File.WriteAllBytes(oldExe, new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(newExe, new byte[] { 0x4D, 0x5A });

            sb.AppendLine("快捷方式真实目录探针");
            sb.AppendLine("   测试 lnk = " + deskLnk);
            try
            {
                if (!MakeLnk(deskLnk, oldExe))
                {
                    sb.AppendLine("   造样例   = FAIL（写不了桌面）");
                    fails++;
                }
                else
                {
                    sb.AppendLine("   造样例   = OK  已指向 " + Path.GetFileName(oldExe));
                    var rep = ShortcutFixer.RepointInstalled("PerfOverlay-1.2.0.exe", newExe);
                    sb.AppendLine("   统计     = " + rep.Summary()
                                  + "   目录数=" + ShortcutFixer.StandardDirs().Count);

                    string t = ReadLnk(deskLnk);
                    bool a = string.Equals(t, newExe, StringComparison.OrdinalIgnoreCase);
                    sb.AppendLine("   桌面 lnk = " + (a ? "已改为新文件 OK" : "未改 FAIL → " + t));
                    if (!a) fails++;
                    if (rep.Changed < 1) { sb.AppendLine("   改动计数 = FAIL 期望至少 1"); fails++; }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("   异常: " + ex.Message);
                fails++;
            }
            finally
            {
                try { if (File.Exists(deskLnk)) File.Delete(deskLnk); } catch (Exception) { }
                try { Directory.Delete(dir, true); } catch (Exception) { }
                sb.AppendLine("   已清理   = 测试 lnk 与临时目录已删除");
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "SUMMARY: ALL PASS" : "SUMMARY: FAIL (" + fails + ")");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-shortcut-real.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return fails == 0 ? 0 : 2;
        }

        /// <summary>
        /// 造一个 .lnk（探针辅助）。给端到端测试用：先在自己桌面上放一个指向假旧文件的快捷方式，
        /// 再真跑一次更新，看产品路径有没有把它改对。只在手动调试时用，不进产品流程。
        /// </summary>
        public static int MakeLnkProbe(string lnkPath, string target)
        {
            if (string.IsNullOrEmpty(lnkPath))
            {
                Console.WriteLine("用法：--lnk-make <lnk 路径> --to <目标 exe>");
                return 2;
            }
            // 不给 --to 就是只读：验证重指之后 lnk 到底指向谁
            if (string.IsNullOrEmpty(target))
            {
                Console.WriteLine(lnkPath + " -> " + ReadLnk(lnkPath));
                return 0;
            }
            bool ok = MakeLnk(lnkPath, target);
            Console.WriteLine((ok ? "OK  " : "FAIL ") + lnkPath + " -> " + target
                              + (ok ? "   回读=" + ReadLnk(lnkPath) : ""));
            return ok ? 0 : 2;
        }

        private static bool MakeLnk(string lnk, string target)
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return false;
                object shell = Activator.CreateInstance(t);
                object sc = shell.GetType().InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty,
                    null, sc, new object[] { target });
                sc.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                return File.Exists(lnk);
            }
            catch (Exception) { return false; }
        }

        private static string ReadLnk(string lnk)
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return "";
                object shell = Activator.CreateInstance(t);
                object sc = shell.GetType().InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return sc.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.GetProperty, null, sc, null) as string ?? "";
            }
            catch (Exception) { return ""; }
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
