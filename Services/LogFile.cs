using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 日志落盘与轮转（error / handles / frames 三个流共用）。
    ///
    /// **为什么改**：v1.2.3 及以前是「文件超过 256 KB 就把整份删掉」。2026-12-13 那次
    /// USER 句柄耗尽崩溃，最需要的那段历史正好被这条规则抹掉了 —— 句柄日志只剩
    /// 「16:10 USER=10000」这一行，看不到它是从多少、用多久涨上去的；error.log 的第一行
    /// 就是那条「窗口管理器句柄已用尽」，之前的 221 条重试记录和对应的启动记录全没了。
    /// 排查时只能看到结果，看不到起点和速率 —— 这才是那次定位绕远的真正原因。
    ///
    /// **现在的规则**（三条，按优先级）：
    ///   1. 按天切分：跨天后的第一次写入，把昨天那份整体改名成
    ///      &lt;base&gt;-yyyy-MM-dd.log，当前文件继续用原名。
    ///      原名不变是有意的 —— 启动失败弹窗里的提示、几个探针的报告都直接指着
    ///      %TEMP%\perfoverlay-error.log，改路径等于把它们全打断。
    ///   2. 单日超 4 MB 再切一份（同名已存在就加 -2、-3），防止一句错误每秒刷一次
    ///      把单个文件撑到几十 MB。
    ///   3. 只留 3 份：今天 + 前两天。更早的按文件名/时间删掉，三天之外不占地方。
    ///
    /// 全程只有一次 FileInfo 探测 + 一次追加，没有额外句柄、没有后台线程 ——
    /// 这条日志本身就是在「句柄已经用满」的场景下才要看，不能再依赖任何资源。
    /// </summary>
    internal static class LogFile
    {
        /// <summary>单份上限。按实测：句柄日志约 100 KB/小时、错误密集时约 200 KB/小时，
        /// 4 MB 一天根本到不了，只有病态刷屏才会触发当日内二次切分。</summary>
        public const long MaxSegmentBytes = 4L * 1024 * 1024;

        /// <summary>总份数上限（含当前正在写的那份）。</summary>
        public const int KeepFiles = 3;

        /// <summary>按路径分锁：句柄日志由后台线程写，error.log 由 UI 线程写，
        /// 共享一把锁会让 UI 偶尔等后台的磁盘 IO。</summary>
        private static readonly ConcurrentDictionary<string, object> Gates =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        /// <summary>改名失败后的退避截止时间。</summary>
        private static readonly ConcurrentDictionary<string, DateTime> _failUntil =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>追加一行；超限或跨天时先轮转。</summary>
        public static void Append(string basePath, string line)
        {
            if (string.IsNullOrEmpty(basePath)) return;
            try
            {
                var gate = Gates.GetOrAdd(basePath, _ => new object());
                lock (gate)
                {
                    RotateIfNeeded(basePath);
                    File.AppendAllText(basePath, line);
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 启动时清一次过期归档：进程可能隔了好几天才启动，光靠「写入时轮转」
        /// 那些四五天前的旧档会一直躺着。
        /// </summary>
        public static void PruneExisting(string basePath)
        {
            if (string.IsNullOrEmpty(basePath)) return;
            try
            {
                var gate = Gates.GetOrAdd(basePath, _ => new object());
                lock (gate) { Prune(basePath); }
            }
            catch (Exception) { }
        }

        private static void RotateIfNeeded(string basePath)
        {
            var fi = new FileInfo(basePath);
            if (!fi.Exists || fi.Length == 0) return;

            // 跨天：上一次写入是昨天（或更早），说明这份文件装的是旧日期的内容。
            bool newDay = fi.LastWriteTime.Date != DateTime.Now.Date;
            bool tooBig = fi.Length > MaxSegmentBytes;
            if (!newDay && !tooBig) return;

            DateTime until;
            if (_failUntil.TryGetValue(basePath, out until) && DateTime.Now < until) return;

            string archived = Archive(basePath, fi.LastWriteTime);
            if (archived == null)
            {
                // 改名失败（多半是另一个进程正开着）：退避一分钟再试，
                // 否则一句一秒的错误会变成一秒钟一次 File.Move 尝试。
                _failUntil[basePath] = DateTime.Now.AddSeconds(60);
                return;
            }
            Prune(basePath);
            Probe.Trace(basePath, archived, newDay ? "day" : "size", fi.Length);
        }

        /// <summary>把当前文件改名成归档名。<paramref name="stampTime"/> 决定日期后缀。</summary>
        private static string Archive(string basePath, DateTime stampTime)
        {
            string dir = Path.GetDirectoryName(basePath) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(basePath);
            string ext = Path.GetExtension(basePath);
            string stamp = stampTime.ToString("yyyy-MM-dd");

            string target = Path.Combine(dir, stem + "-" + stamp + ext);
            for (int i = 2; File.Exists(target) && i < 100; i++)
                target = Path.Combine(dir, stem + "-" + stamp + "-" + i + ext);

            try
            {
                File.Move(basePath, target);
                return target;
            }
            catch (Exception)
            {
                // 改不了名就别动它：下一轮写入继续追加，总比把内容删掉强。
                return null;
            }
        }

        /// <summary>删掉超期与超量的归档。当前文件不算在内（它有内容时才会被轮转）。</summary>
        private static void Prune(string basePath)
        {
            string dir = Path.GetDirectoryName(basePath);
            if (string.IsNullOrEmpty(dir)) return;
            string stem = Path.GetFileNameWithoutExtension(basePath);
            string ext = Path.GetExtension(basePath);

            List<FileInfo> archives;
            try
            {
                archives = new DirectoryInfo(dir)
                    .GetFiles(stem + "-*" + ext, SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => f.LastWriteTime)
                    .ToList();
            }
            catch (Exception) { return; }

            // 当前那份占掉一个名额，归档只留 KeepFiles-1 份。
            int quota = KeepFiles - 1;
            DateTime oldestKeptDay = DateTime.Now.Date.AddDays(-(KeepFiles - 1));
            for (int i = 0; i < archives.Count; i++)
            {
                var a = archives[i];
                bool tooMany = i >= quota;
                bool tooOld = a.LastWriteTime.Date < oldestKeptDay;
                if (!tooMany && !tooOld) continue;
                try { a.Delete(); } catch (Exception) { }
            }
        }

        /// <summary>归档文件名里的日期（用于自检核对，避免各处重复解析格式）。</summary>
        public static DateTime? DateOfArchive(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path) ?? "";
            int dash = name.LastIndexOf('-');
            while (dash > 0)
            {
                string tail = name.Substring(dash + 1);
                DateTime d;
                if (tail.Length == 10 &&
                    DateTime.TryParseExact(tail, "yyyy-MM-dd", null,
                        System.Globalization.DateTimeStyles.None, out d))
                    return d;
                dash = name.LastIndexOf('-', dash - 1);
            }
            return null;
        }

        /// <summary>列出某个流现存全部文件（当前 + 归档），按时间升序。</summary>
        public static IEnumerable<string> EnumerateSegments(string basePath)
        {
            string dir = Path.GetDirectoryName(basePath);
            string stem = Path.GetFileNameWithoutExtension(basePath);
            string ext = Path.GetExtension(basePath);
            var list = new List<string>();
            if (string.IsNullOrEmpty(dir)) return list;
            try
            {
                if (File.Exists(basePath)) list.Add(basePath);
                list.AddRange(new DirectoryInfo(dir).GetFiles(stem + "-*" + ext)
                    .OrderBy(f => f.LastWriteTime).Select(f => f.FullName));
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>
        /// 轮转留痕：轮转本身要能在日志里看见，否则「历史为什么没了」又会变成一次猜谜。
        /// 只写一行，且必须在轮转之后写 —— 写在新文件的第一行。
        /// </summary>
        private static class Probe
        {
            public static void Trace(string basePath, string archived, string reason, long bytes)
            {
                try
                {
                    File.AppendAllText(basePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [INF][LogRotate] "
                        + (reason == "day" ? "跨天切分" : "超出单份上限")
                        + "（" + (archived == null ? "改名失败，继续追加" : "归档为 " + Path.GetFileName(archived))
                        + "，原 " + (bytes / 1024) + " KB）" + Environment.NewLine);
                }
                catch (Exception) { }
            }
        }
    }
}
