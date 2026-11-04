using System;
using System.IO;
using System.Reflection;

namespace PerfOverlay.Services
{
    /// <summary>
    /// PresentMon.exe 的取用策略。
    ///
    /// 发布物是**单个 exe**，所以 PresentMon 以嵌入资源的形式打进程序集，
    /// 首次运行时释放到 %LOCALAPPDATA%\PerfOverlay\bin\&lt;版本&gt;\PresentMon.exe。
    /// 用版本号做子目录：升级程序后自然换到新目录，不会用到旧版本的旧二进制。
    ///
    /// 如果程序目录下已有 tools\PresentMon.exe（例如用户想自己换一个更新版本），
    /// 优先用那个 —— 这样不必重新编译程序。
    /// </summary>
    public static class PresentMonProvider
    {
        private const string ResourceName = "PerfOverlay.PresentMon.exe";
        private const string ExeName = "PresentMon.exe";

        // ── 备用采集器 ───────────────────────────────────────────────────
        // 2.6 在某些系统上会出现「进程活着、一帧不吐」的完全静默失败。
        // 留一个 1.10 兜底：代码路径、CSV 列名、指标口径都一样，只换二进制。
        // 两个版本都叫 PresentMon.exe，但放在不同目录，进程名一致便于统一收尸。
        private const string ResourceNameAlt = "PerfOverlay.PresentMon110.exe";
        private const string AltSidecarName = "PresentMon-1.10.exe";

        private static string _resolved;
        private static string _resolvedAlt;

        /// <summary>备用采集器（PresentMon 1.10）路径；不可用时返回 null。</summary>
        public static string ResolveAlt()
        {
            if (_resolvedAlt != null) return _resolvedAlt;
            string v = ResolveCore(ResourceNameAlt, AltSidecarName, Path.Combine("alt", ExeName));
            return _resolvedAlt = (v != null && File.Exists(v) ? v : null);
        }

        /// <summary>解析（按需释放）出可用的 PresentMon 路径。失败时返回程序目录下的候选路径。</summary>
        public static string Resolve()
        {
            if (_resolved != null) return _resolved;
            string v = ResolveCore(ResourceName, ExeName, ExeName);
            return _resolved = v;
        }

        /// <summary>
        /// 释放嵌入资源并返回落盘路径。
        ///
        /// subPath 相对 bin\&lt;版本&gt;：主采集器直接平铺，备用采集器放 alt\ 子目录。
        /// 两者文件名都叫 PresentMon.exe —— 进程名一致，清理孤儿时不用两套规则。
        ///
        /// 返回 null 表示资源缺失且侧车文件也不存在。
        /// </summary>
        private static string ResolveCore(string resourceName, string sidecarName, string subPath)
        {
            string sidecar = Path.Combine(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools"), sidecarName);
            if (File.Exists(sidecar)) return sidecar;

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var probe = asm.GetManifestResourceStream(resourceName))
                {
                    if (probe == null) return null;

                    long length = probe.Length;
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PerfOverlay", "bin", VersionTag(asm));
                    string target = Path.Combine(dir, subPath);

                    // 已经释放过（长度一致）就不再写盘：正常启动只是两次 IO 判断
                    var fi = new FileInfo(target);
                    if (fi.Exists && fi.Length == length) return target;

                    string parent = Path.GetDirectoryName(target);
                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);

                    string tmp = target + ".tmp";
                    using (var dst = File.Create(tmp)) probe.CopyTo(dst);
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(tmp, target);

                    return target;
                }
            }
            catch (Exception)
            {
                // 释放失败不该让程序起不来：回落成「找不到 PresentMon」，
                // 帧数显示 N/A，其余指标照常工作。
                return File.Exists(sidecar) ? sidecar : null;
            }
        }

        private static string VersionTag(Assembly asm)
        {
            try
            {
                var v = asm.GetName().Version;
                return v.Major + "." + v.Minor + "." + v.Build;
            }
            catch (Exception) { return "0.0.0"; }
        }
    }
}
