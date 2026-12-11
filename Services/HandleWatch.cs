using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 进程句柄体检：USER / GDI / 内核句柄 + 本进程 HWND 数。
    ///
    /// 背景（v1.2.2）：曾有一次卡死，实测 USER=10000（Windows 单进程上限），
    /// GDI 却只有 103、HWND 只有 26 —— USER 满而其它正常，说明漏的是
    /// 「算 USER 不算 GDI」的对象（HICON / Win32 timer / HOOK / 窗口类）。
    /// 这类对象在任务管理器里看不见，光看内存和 CPU 永远查不出来，
    /// 所以单独做一个探针把它们数值化，才能定位是谁在涨。
    ///
    /// 只用 GetGuiResources，不依赖 WPF，也不依赖 UI 线程 —— 句柄满时照样能跑。
    /// </summary>
    internal static class HandleWatch
    {
        [DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

        /// <summary>一次采样。</summary>
        public sealed class Sample
        {
            public uint User;
            public uint Gdi;
            public int Kernel;
            public int Hwnd;
            public string TopClasses;
        }

        public static Sample Capture()
        {
            var s = new Sample();
            try
            {
                IntPtr p = GetCurrentProcess();
                s.User = GetGuiResources(p, 1);   // GR_USEROBJECTS
                s.Gdi = GetGuiResources(p, 0);    // GR_GDIOBJECTS
                s.Kernel = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
            }
            catch (Exception) { }

            try
            {
                uint me;
                GetWindowThreadProcessId(IntPtr.Zero, out me); // 只为拿类型，pid 不重要
                me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                var classes = new Dictionary<string, int>();
                int count = 0;
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == me)
                    {
                        count++;
                        var sb = new StringBuilder(128);
                        int n = GetClassName(h, sb, sb.Capacity);
                        string cn = n > 0 ? sb.ToString(0, n) : "?";
                        int c;
                        classes.TryGetValue(cn, out c);
                        classes[cn] = c + 1;
                    }
                    return true;
                }, IntPtr.Zero);
                s.Hwnd = count;
                var parts = new List<string>();
                foreach (var kv in classes) parts.Add(kv.Key + "×" + kv.Value);
                s.TopClasses = string.Join(", ", parts.ToArray());
            }
            catch (Exception) { }
            return s;
        }

        public static string Format(Sample s)
        {
            return string.Format("USER={0} GDI={1} kernel={2} HWND={3} [{4}]",
                                 s.User, s.Gdi, s.Kernel, s.Hwnd, s.TopClasses);
        }

        /// <summary>写一行到独立日志（不跟 error.log 抢，避免被 191 条报错刷掉）。</summary>
        public static void Log(string stage, string msg)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "perfoverlay-handles.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 262144)
                {
                    try { File.Delete(path); } catch (Exception) { }
                }
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " [" + stage + "] " + msg + Environment.NewLine);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 常驻监控：每 intervalSec 秒采样一次。用 Thread.Sleep 而不是 DispatcherTimer ——
        /// 后者本身就要占一个 Win32 timer（USER 对象），在句柄将满时恰恰起不来。
        /// 阈值以上改成高频记录，留给事后定位。
        /// </summary>
        public static void StartBackground(int intervalSec, int warnAt)
        {
            try
            {
                var t = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            var s = Capture();
                            string line = Format(s);
                            Log("tick", line);
                            if (warnAt > 0 && s.User >= warnAt)
                                Log("WARN", "USER 句柄达 " + s.User + "（上限 10000），" + line);
                        }
                        catch (Exception) { }
                        Thread.Sleep(intervalSec * 1000);
                    }
                });
                t.IsBackground = true;
                t.Name = "PerfOverlay.HandleWatch";
                t.Start();
            }
            catch (Exception) { }
        }
    }
}
