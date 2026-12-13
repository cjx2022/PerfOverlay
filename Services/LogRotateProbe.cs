using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 日志轮转自检（--log-rotate-test）。
    ///
    /// 轮转逻辑本身是「删文件」的代码 —— 这类代码一旦写错，删掉的就是唯一的现场，
    /// 而且要到下次出事才发现。所以四个情形逐个造一遍、逐个断言：
    ///   1) 首写：只有当前文件，没有归档；
    ///   2) 跨天：昨天的整份改名成 -yyyy-MM-dd.log，当前文件重新开始，旧行一字不丢；
    ///   3) 单份超限：当日再切一份，归档大小保持在阈值以上而当前文件回到小尺寸；
    ///   4) 保留策略：份数收敛到 3 份（当前 + 2 归档），超过 3 天的按日期删掉。
    /// 全部在 %TEMP% 下的临时目录里做，不碰真实日志。
    /// </summary>
    internal static class LogRotateProbe
    {
        public static int Run()
        {
            var sb = new StringBuilder();
            int fails = 0;
            sb.AppendLine("日志轮转自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("规则：按天切分 / 单份 " + (LogFile.MaxSegmentBytes / 1024 / 1024)
                          + " MB 上限 / 只留 " + LogFile.KeepFiles + " 份");
            sb.AppendLine();

            string root = Path.Combine(Path.GetTempPath(),
                "perfoverlay-logrot-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(root);
                fails += CaseBasic(root, sb);
                fails += CaseNewDay(root, sb);
                fails += CaseSizeCap(root, sb);
                fails += CaseRetention(root, sb);
            }
            catch (Exception ex)
            {
                fails++;
                sb.AppendLine("探针异常：" + ex);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }

            sb.AppendLine();
            sb.AppendLine(fails == 0 ? "RESULT: OK" : "RESULT: FAIL (" + fails + ")");
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "perfoverlay-log-rotate.txt"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
            try { Console.Write(sb.ToString()); } catch (Exception) { }
            return fails == 0 ? 0 : 1;
        }

        private static string NewDir(string root, string name)
        {
            string d = Path.Combine(root, name);
            Directory.CreateDirectory(d);
            return d;
        }

        private static List<string> Segments(string basePath)
        {
            return LogFile.EnumerateSegments(basePath).ToList();
        }

        private static void Check(StringBuilder sb, ref int fails, string what, bool ok, string detail)
        {
            if (!ok) fails++;
            sb.AppendLine("  " + (ok ? "OK  " : "FAIL") + "  " + what + (detail.Length > 0 ? " —— " + detail : ""));
        }

        /// <summary>情形 1：首写只有当前文件。</summary>
        private static int CaseBasic(string root, StringBuilder sb)
        {
            int fails = 0;
            sb.AppendLine("[1] 首写");
            string dir = NewDir(root, "basic");
            string path = Path.Combine(dir, "perfoverlay-error.log");

            LogFile.Append(path, "第一条\n");

            var seg = Segments(path);
            bool only = seg.Count == 1 && seg[0] == path;
            Check(sb, ref fails, "只有当前文件、无归档", only,
                "实际 " + seg.Count + " 份：" + string.Join(", ", seg.Select(Path.GetFileName)));
            Check(sb, ref fails, "当前文件名未改（探针与弹窗都指着它）",
                Path.GetFileName(path) == "perfoverlay-error.log", Path.GetFileName(path));
            sb.AppendLine();
            return fails;
        }

        /// <summary>情形 2：跨天切分，旧内容不丢。</summary>
        private static int CaseNewDay(string root, StringBuilder sb)
        {
            int fails = 0;
            sb.AppendLine("[2] 跨天切分");
            string dir = NewDir(root, "newday");
            string path = Path.Combine(dir, "perfoverlay-error.log");

            LogFile.Append(path, "昨天的第一行\n");
            LogFile.Append(path, "昨天的第二行\n");
            DateTime yesterday = DateTime.Now.Date.AddDays(-1).AddHours(23).AddMinutes(41);
            File.SetLastWriteTime(path, yesterday);

            // 跨天后的第一次写入应当触发轮转
            LogFile.Append(path, "今天的第一行\n");

            var seg = Segments(path);
            string wantArchive = Path.Combine(dir,
                "perfoverlay-error-" + yesterday.ToString("yyyy-MM-dd") + ".log");
            bool archOk = File.Exists(wantArchive);
            Check(sb, ref fails, "生成按昨天日期命名的归档", archOk, Path.GetFileName(wantArchive));
            Check(sb, ref fails, "当前文件仍在原路径", File.Exists(path), Path.GetFileName(path));
            Check(sb, ref fails, "总份数 2（当前 + 1 归档）", seg.Count == 2, "实际 " + seg.Count);

            string archText = archOk ? File.ReadAllText(wantArchive) : "";
            string curText = File.ReadAllText(path);
            Check(sb, ref fails, "归档里保留了昨天的两行",
                archText.Contains("昨天的第一行") && archText.Contains("昨天的第二行"),
                archOk ? "" : "归档缺失");
            Check(sb, ref fails, "当前文件从今天重新开始",
                curText.Contains("今天的第一行") && !curText.Contains("昨天的第一行"), "");
            Check(sb, ref fails, "轮转动作本身留了痕",
                curText.Contains("[LogRotate]"), "");

            DateTime? stamp = LogFile.DateOfArchive(wantArchive);
            Check(sb, ref fails, "归档日期可从文件名解析",
                stamp.HasValue && stamp.Value.Date == yesterday.Date,
                stamp.HasValue ? stamp.Value.ToString("yyyy-MM-dd") : "解析失败");
            sb.AppendLine();
            return fails;
        }

        /// <summary>情形 3：单份超过 4 MB 时当日再切一份。</summary>
        private static int CaseSizeCap(string root, StringBuilder sb)
        {
            int fails = 0;
            sb.AppendLine("[3] 单份超限（当日二次切分）");
            string dir = NewDir(root, "size");
            string path = Path.Combine(dir, "perfoverlay-handles.log");

            // 先造一份超过阈值的当前文件（模拟错误刷屏几个小时）
            var pad = new StringBuilder();
            while (pad.Length < LogFile.MaxSegmentBytes + 200 * 1024) pad.Append("2026-12-13 17:00:00 [tick] USER=9999 GDI=86 kernel=825 HWND=23\n");
            File.WriteAllText(path, pad.ToString());
            long beforeBytes = new FileInfo(path).Length;

            // 当天已经切过一次的场景：同名归档先占位，这一次必须落到 -2
            DateTime today = DateTime.Now.Date;
            string firstOfDay = Path.Combine(dir, "perfoverlay-handles-" + today.ToString("yyyy-MM-dd") + ".log");
            File.WriteAllText(firstOfDay, "当天第一次切分\n");

            LogFile.Append(path, "轮转边界之后的这一行\n");

            var seg = Segments(path);
            long curBytes = new FileInfo(path).Length;
            bool curSmall = curBytes < 64 * 1024;
            string archive = seg.FirstOrDefault(s => s != path && s != firstOfDay);

            Check(sb, ref fails, "归档已生成", archive != null,
                archive == null ? "无归档" : Path.GetFileName(archive));
            Check(sb, ref fails, "归档大小 ≥ 阈值（证明整份搬走而不是删掉）",
                archive != null && new FileInfo(archive).Length >= LogFile.MaxSegmentBytes,
                archive == null ? "" : beforeBytes / 1024 + " KB");
            Check(sb, ref fails, "当前文件回到小尺寸", curSmall, curBytes / 1024 + " KB");
            Check(sb, ref fails, "份数仍为 3（当前 + 当天首次 + 本次）", seg.Count == 3, "实际 " + seg.Count);
            Check(sb, ref fails, "新行落在当前文件",
                File.ReadAllText(path).Contains("轮转边界之后的这一行"), "");

            Check(sb, ref fails, "当日第二次切分带 -2 后缀",
                archive != null && Path.GetFileName(archive).Contains(today.ToString("yyyy-MM-dd") + "-2"),
                archive == null ? "" : Path.GetFileName(archive));
            Check(sb, ref fails, "当天第一次切分的那份没被动过",
                File.Exists(firstOfDay) && File.ReadAllText(firstOfDay).Contains("当天第一次切分"), "");
            sb.AppendLine();
            return fails;
        }

        /// <summary>情形 4：保留 3 份、超过 3 天的删掉。</summary>
        private static int CaseRetention(string root, StringBuilder sb)
        {
            int fails = 0;
            sb.AppendLine("[4] 保留策略（3 份 / 3 天）");
            string dir = NewDir(root, "retain");
            string path = Path.Combine(dir, "perfoverlay-error.log");

            // 造 4 份历史归档：昨天、前天、大前天、五天前
            int[] daysAgo = { 1, 2, 3, 5 };
            foreach (int d in daysAgo)
            {
                DateTime t = DateTime.Now.Date.AddDays(-d).AddHours(20);
                string f = Path.Combine(dir, "perfoverlay-error-" + t.ToString("yyyy-MM-dd") + ".log");
                File.WriteAllText(f, "历史归档 " + d + " 天前\n");
                File.SetLastWriteTime(f, t);
            }
            LogFile.Append(path, "当前\n");
            int before = Segments(path).Count;

            LogFile.PruneExisting(path);

            var seg = Segments(path);
            var archives = seg.Where(s => s != path).ToList();
            bool countOk = seg.Count <= LogFile.KeepFiles;
            bool oldGone = !Directory.GetFiles(dir, "perfoverlay-error-*.log")
                .Any(f => f.Contains(DateTime.Now.Date.AddDays(-5).ToString("yyyy-MM-dd")));
            bool recentKept = archives.Any(f => f.Contains(DateTime.Now.Date.AddDays(-1).ToString("yyyy-MM-dd")));

            Check(sb, ref fails, "清理前份数超额（构造前提成立）", before > LogFile.KeepFiles,
                before + " 份");
            Check(sb, ref fails, "清理后 ≤ " + LogFile.KeepFiles + " 份", countOk,
                seg.Count + " 份：" + string.Join(", ", seg.Select(Path.GetFileName)));
            Check(sb, ref fails, "5 天前的归档被删", oldGone, "");
            Check(sb, ref fails, "昨天的归档仍保留", recentKept,
                string.Join(", ", archives.Select(Path.GetFileName)));
            sb.AppendLine();
            return fails;
        }
    }
}
