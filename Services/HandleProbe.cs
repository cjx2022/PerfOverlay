using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using Forms = System.Windows.Forms;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 句柄泄漏定位探针（v1.2.2）。
    ///
    /// 只测「算 USER、不算 GDI」的对象增长 —— 卡死那次 USER=10000 而 GDI=103，
    /// 元凶一定在这一类里。分四组独立小实验，每组单独跑、单独报数：
    ///   1) 反复 new System.Drawing.Icon + Dispose（对照，正常应平）
    ///   2) 反复 new Icon 不 Dispose（阳性对照，应稳步涨 —— 证明探针能测出泄漏）
    ///   3) 反复开关一个带 ToolTip 的 WPF 窗口（验证「开面板」是否漏）
    ///   4) 反复给 NotifyIcon.Icon 赋值（验证托盘刷新是否漏）
    ///
    /// 每组之间做 GC，避免把「还没回收的托管对象」误判成泄漏。
    /// 数据写 %TEMP%\perfoverlay-handle-probe.txt。
    /// </summary>
    internal static class HandleProbe
    {
        private static void Line(StringBuilder sb, string s)
        {
            sb.AppendLine(s);
        }

        private static HandleWatch.Sample Snapshot()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return HandleWatch.Capture();
        }

        public static int Run(int rounds)
        {
            if (rounds <= 0) rounds = 300;
            var sb = new StringBuilder();
            Line(sb, "句柄泄漏定位探针  rounds=" + rounds);
            Line(sb, "起始   " + HandleWatch.Format(Snapshot()));

            // ---- 1. 反复建 Icon 且 Dispose：对照组 ----
            var before = Snapshot();
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                for (int i = 0; i < rounds; i++)
                {
                    using (var st = asm.GetManifestResourceStream("PerfOverlay.tray-light.ico"))
                    {
                        if (st == null) break;
                        using (var ico = new Icon(st)) { }
                    }
                }
            }
            catch (Exception ex) { Line(sb, "  组1异常 " + ex.Message); }
            var after1 = Snapshot();
            Line(sb, "组1 Icon+Dispose   USER " + before.User + " → " + after1.User
                     + " (Δ" + (after1.User - before.User) + ") 期望≈0");

            // ---- 2. 反复建 Icon 不 Dispose：阳性对照 ----
            before = after1;
            var leaked = new List<Icon>();
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                for (int i = 0; i < rounds; i++)
                {
                    using (var st = asm.GetManifestResourceStream("PerfOverlay.tray-light.ico"))
                    {
                        if (st == null) break;
                        leaked.Add(new Icon(st));   // 故意持有，模拟不释放
                    }
                }
            }
            catch (Exception ex) { Line(sb, "  组2异常 " + ex.Message); }
            var after2 = Snapshot();
            Line(sb, "组2 Icon 不释放   USER " + before.User + " → " + after2.User
                     + " (Δ" + (after2.User - before.User) + ") 期望>0，证明探针有效");
            foreach (var ico in leaked) { try { ico.Dispose(); } catch (Exception) { } }
            leaked.Clear();
            Snapshot();
            Line(sb, "组2 释放后        " + HandleWatch.Format(Snapshot()));

            // ---- 3. new Icon(src,w,h) 缩放构造（ApplyTrayIcon 的写法），不释放 ----
            // 这是托盘按 DPI 选帧时走的路径。若它每次都新建 HICON 而调用方覆盖旧引用，
            // 每 2 秒一次的主题轮询就能在几小时内把 USER 顶到 10000。
            before = Snapshot();
            var scaled = new List<Icon>();
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var st = asm.GetManifestResourceStream("PerfOverlay.tray-light.ico"))
                using (var src = new Icon(st))
                {
                    for (int i = 0; i < rounds; i++)
                        scaled.Add(new Icon(src, 24, 24));   // 模拟 canReuse=false 的分支
                }
            }
            catch (Exception ex) { Line(sb, "  组3异常 " + ex.Message); }
            var after3 = Snapshot();
            Line(sb, "组3 Icon(src,w,h)  USER " + before.User + " → " + after3.User
                     + " (Δ" + (after3.User - before.User) + ") ← 关键");
            foreach (var ico in scaled) { try { ico.Dispose(); } catch (Exception) { } }
            scaled.Clear();
            Snapshot();

            // ---- 4. NotifyIcon.Icon 反复赋值同一对象（稳态轮询），看是否涨 ----
            before = Snapshot();
            Forms.NotifyIcon tray = null;
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var st = asm.GetManifestResourceStream("PerfOverlay.tray-light.ico"))
                using (var src = new Icon(st))
                {
                    tray = new Forms.NotifyIcon();
                    for (int i = 0; i < rounds; i++) tray.Icon = src;  // 同一引用反复赋
                }
            }
            catch (Exception ex) { Line(sb, "  组4异常 " + ex.Message); }
            var after4 = Snapshot();
            Line(sb, "组4 同Icon反复赋值 USER " + before.User + " → " + after4.User
                     + " (Δ" + (after4.User - before.User) + ") 期望≈0");
            try { if (tray != null) tray.Dispose(); } catch (Exception) { }
            Snapshot();

            // ---- 5. NotifyIcon.Icon 每次赋新对象（不复用），看是否涨 ----
            before = Snapshot();
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                tray = new Forms.NotifyIcon();
                for (int i = 0; i < rounds; i++)
                {
                    using (var st = asm.GetManifestResourceStream("PerfOverlay.tray-light.ico"))
                    using (var src = new Icon(st))
                    {
                        tray.Icon = new Icon(src, 24, 24);   // 每次新对象，旧的被 NotifyIcon 内部持有
                    }
                }
            }
            catch (Exception ex) { Line(sb, "  组5异常 " + ex.Message); }
            var after5 = Snapshot();
            Line(sb, "组5 每次新Icon赋值   USER " + before.User + " → " + after5.User
                     + " (Δ" + (after5.User - before.User) + ") ← 关键");
            try { if (tray != null) tray.Dispose(); } catch (Exception) { }
            Snapshot();

            string path = Path.Combine(Path.GetTempPath(), "perfoverlay-handle-probe.txt");
            try { File.WriteAllText(path, sb.ToString()); } catch (Exception) { }
            Console.WriteLine(sb.ToString());
            return 0;
        }
    }
}
