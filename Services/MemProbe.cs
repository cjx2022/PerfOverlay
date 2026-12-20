using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 内存体检（--mem）：把常驻占用拆成「托管堆 / 模块映射 / GDI 与 USER 对象」三块，
    /// 并量一次 EmptyWorkingSet 的真实效果——它只把页面推回分页文件，提交量一点没少。
    /// 数字摆在这里，省得把「任务管理器那列变小了」当成真的省了内存。
    /// </summary>
    internal static class MemProbe
    {
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool QueryWorkingSet(IntPtr hProcess, IntPtr pv, int cb);

        /// <summary>
        /// 把本进程的工作集页推回分页文件。注意它**不减少提交量**：
        /// Private 该多少还是多少，只是把「任务管理器里那一列」压下去。
        /// 只有在窗口不可见时调用才划算——可见时下一帧重绘又会把页全部读回来，
        /// 变成反复换页，越修越慢。
        /// </summary>
        public static void TrimWorkingSet()
        {
            try { EmptyWorkingSet(Process.GetCurrentProcess().Handle); }
            catch (Exception) { }
        }

        /// <summary>
        /// 专用工作集（Private Working Set，MB）—— 任务管理器「内存」列显示的就是这个数。
        /// 用 QueryWorkingSet 逐页统计：PSAPI_WORKING_SET_BLOCK 在 x64 上 Shared 是第 8 位，
        /// Shared=0 的页即私有页。进程自己查询本进程即可，不需要调试权限。
        /// </summary>
        public static double PrivateWorkingSetMb()
        {
            try
            {
                var p = Process.GetCurrentProcess();
                int size = 544 * 1024;   // 首块约 68000 页，不够按 ERROR_BAD_LENGTH 翻倍
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (QueryWorkingSet(p.Handle, buf, size))
                        {
                            long count = Marshal.ReadIntPtr(buf).ToInt64();
                            long priv = 0;
                            for (long i = 0; i < count; i++)
                            {
                                long flags = Marshal.ReadIntPtr(buf, IntPtr.Size * (int)(1 + i)).ToInt64();
                                if (((flags >> 8) & 1) == 0) priv++;
                            }
                            return priv * (Environment.SystemPageSize / 1048576.0);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                    size *= 2;
                }
            }
            catch (Exception) { }
            return double.NaN;
        }

        /// <summary>
        /// 单行紧凑内存采样（--mem-watch 用）：时间 / WS / Private / 专用工作集 / 托管堆 / GDI / USER /
        /// 句柄 / 线程 / GC 次数。长跑观察「缓慢增长」时按行 diff，比整份 Capture 好读。
        /// </summary>
        public static string CaptureLine()
        {
            try
            {
                var p = Process.GetCurrentProcess();
                p.Refresh();
                return string.Format(
                    "{0:HH:mm:ss} WS={1:0.0} Priv={2:0.0} PWS={11:0.0} Heap={3:0.0} GDI={4} USER={5} H={6} T={7} GC={8}/{9}/{10}",
                    DateTime.Now,
                    p.WorkingSet64 / 1048576.0,
                    p.PrivateMemorySize64 / 1048576.0,
                    GC.GetTotalMemory(false) / 1048576.0,
                    GetGuiResources(p.Handle, 0), GetGuiResources(p.Handle, 1),
                    p.HandleCount, p.Threads.Count,
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    PrivateWorkingSetMb());
            }
            catch (Exception ex)
            {
                return DateTime.Now.ToString("HH:mm:ss") + " ERR " + ex.GetType().Name;
            }
        }

        public static string Capture(bool trimWorkingSet)
        {
            var p = Process.GetCurrentProcess();
            p.Refresh();

            var sb = new StringBuilder();
            sb.AppendLine("== PerfOverlay 内存体检 ==");
            sb.AppendLine("时间 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(string.Format(
                "WorkingSet {0:N1} MB / Private {1:N1} MB / Paged {2:N1} MB / PeakWS {3:N1} MB",
                p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0,
                p.PagedMemorySize64 / 1048576.0, p.PeakWorkingSet64 / 1048576.0));
            sb.AppendLine(string.Format("线程 {0} / 句柄 {1} / GDI {2} / USER {3}",
                p.Threads.Count, p.HandleCount,
                GetGuiResources(p.Handle, 0), GetGuiResources(p.Handle, 1)));

            sb.AppendLine(string.Format("托管堆 {0:N1} MB（回收次数 Gen0 {1} / Gen1 {2} / Gen2 {3}）",
                GC.GetTotalMemory(false) / 1048576.0,
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)));

            var asms = AppDomain.CurrentDomain.GetAssemblies();
            sb.AppendLine("托管程序集 " + asms.Length + " 个：");
            foreach (var a in asms.OrderBy(x => x.GetName().Name, StringComparer.Ordinal))
                sb.AppendLine("  " + a.GetName().Name);

            ProcessModuleCollection mods = null;
            try { mods = p.Modules; }
            catch (Exception ex) { sb.AppendLine("模块读取失败：" + ex.GetType().Name); }

            if (mods != null)
            {
                var list = new List<ProcessModule>();
                foreach (ProcessModule m in mods) list.Add(m);
                sb.AppendLine("模块（按映射大小 top 15，共 " + list.Count + " 个）：");
                foreach (var m in list.OrderByDescending(x => x.ModuleMemorySize).Take(15))
                    sb.AppendLine(string.Format("  {0,-30} {1,6:N1} MB",
                        m.ModuleName, m.ModuleMemorySize / 1048576.0));
            }

            if (trimWorkingSet)
            {
                long wsBefore = p.WorkingSet64;
                TrimWorkingSet();
                p.Refresh();
                sb.AppendLine(string.Format(
                    "EmptyWorkingSet：WS {0:N1} → {1:N1} MB，但 Private 仍是 {2:N1} MB（提交量没变）",
                    wsBefore / 1048576.0, p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0));

                long heapBefore = GC.GetTotalMemory(false);
                long heapAfter = GC.GetTotalMemory(true);
                sb.AppendLine(string.Format("强制回收：托管堆 {0:N1} → {1:N1} MB",
                    heapBefore / 1048576.0, heapAfter / 1048576.0));
                p.Refresh();
                sb.AppendLine(string.Format("回收后 WorkingSet {0:N1} MB / Private {1:N1} MB",
                    p.WorkingSet64 / 1048576.0, p.PrivateMemorySize64 / 1048576.0));
            }
            else
            {
                sb.AppendLine("（本次不做强制回收 / 工作集修剪，保持真实常驻状态）");
            }

            sb.AppendLine();
            return sb.ToString();
        }
    }
}
