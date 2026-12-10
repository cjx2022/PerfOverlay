using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 更新把 exe 换了文件名之后，桌面/开始菜单/任务栏上的 .lnk 还指着旧路径 ——
    /// 点一下就是「找不到文件」。这里把那批快捷方式改成指向新文件。
    ///
    /// 只动**目标完全等于「本程序目录 + 旧文件名」**的快捷方式。不猜、不按名字模糊匹配：
    /// 用户桌面上可能有别的同名程序，误改一次就是别人的东西打不开了。
    /// 改不了的（公共桌面/公共开始菜单通常要管理员）只计数，绝不阻断更新流程。
    /// </summary>
    public static class ShortcutFixer
    {
        public sealed class Report
        {
            public int Scanned;
            public int Changed;
            public int Failed;
            public readonly List<string> Names = new List<string>();

            public string Summary()
            {
                return "scanned=" + Scanned + " changed=" + Changed + " failed=" + Failed
                       + (Names.Count > 0 ? " [" + string.Join("; ", Names.ToArray()) + "]" : "");
            }
        }

        /// <summary>产品路径：本机标准快捷方式位置。</summary>
        public static Report RepointInstalled(string oldName, string newPath)
        {
            return RepointIn(StandardDirs(), oldName, newPath);
        }

        /// <summary>标准位置清单。桌面与开始菜单都要算上「当前用户」和「公共」两套。</summary>
        public static List<string> StandardDirs()
        {
            var dirs = new List<string>();
            Add(dirs, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Add(dirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            Add(dirs, Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
            Add(dirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Add(dirs, Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Add(dirs, Path.Combine(local, @"Microsoft\Windows\Start Menu\Programs"));
            return dirs;
        }

        private static void Add(List<string> list, string dir)
        {
            try { if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) list.Add(dir); }
            catch (Exception) { }
        }

        /// <summary>
        /// 在指定目录（递归）里改指向 oldName 的快捷方式。
        /// 独立成重载是为了探针能在临时目录里造 lnk 验证，不用去动用户真实的桌面。
        /// </summary>
        public static Report RepointIn(IEnumerable<string> dirs, string oldName, string newPath)
        {
            var rep = new Report();
            if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newPath)) return rep;
            string newDir;
            try { newDir = Path.GetDirectoryName(Path.GetFullPath(newPath)); }
            catch (Exception) { return rep; }

            foreach (var root in dirs)
            {
                List<string> files = new List<string>();
                try { Collect(root, files, 0); } catch (Exception) { continue; }

                foreach (var lnk in files)
                {
                    rep.Scanned++;
                    try
                    {
                        string target = ReadTarget(lnk);
                        if (string.IsNullOrEmpty(target)) continue;

                        // 目标必须是「同一个目录 + 同一个旧文件名」，一个字符不一样都不动
                        string tdir, tname;
                        try
                        {
                            tdir = Path.GetDirectoryName(Path.GetFullPath(target));
                            tname = Path.GetFileName(target);
                        }
                        catch (Exception) { continue; }

                        if (!string.Equals(tname, oldName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.Equals(tdir, newDir, StringComparison.OrdinalIgnoreCase)) continue;
                        // 不检查 File.Exists(target)：此刻旧名已经让位成 .old，原路径本来就不存在了，
                        // 拿「存在」当条件等于把所有该改的都跳过。判据就是「同目录 + 同旧名」。

                        if (WriteTarget(lnk, newPath))
                        {
                            rep.Changed++;
                            rep.Names.Add(Path.GetFileName(lnk));
                        }
                        else rep.Failed++;
                    }
                    catch (Exception) { rep.Failed++; }
                }
            }

            if (rep.Changed > 0) RefreshShell();
            return rep;
        }

        private static void Collect(string dir, List<string> outFiles, int depth)
        {
            if (depth > 4) return;
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.lnk")) outFiles.Add(f);
                foreach (var d in Directory.GetDirectories(dir)) Collect(d, outFiles, depth + 1);
            }
            catch (Exception) { }
        }

        // WScript.Shell 走反射：省一个 COM 互操作程序集，也不需要在 csproj 里加 Reference。
        // 按线程缓存：几十个快捷方式各建一次 COM 对象是纯浪费。
        [ThreadStatic] private static object _shell;

        private static object CreateShell()
        {
            if (_shell != null) return _shell;
            var t = Type.GetTypeFromProgID("WScript.Shell");
            _shell = t == null ? null : Activator.CreateInstance(t);
            return _shell;
        }

        private static string ReadTarget(string lnk)
        {
            object shell = CreateShell();
            if (shell == null) return "";
            object sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod,
                                                     null, shell, new object[] { lnk });
            if (sc == null) return "";
            return sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty,
                                             null, sc, null) as string ?? "";
        }

        private static bool WriteTarget(string lnk, string newPath)
        {
            object shell = CreateShell();
            if (shell == null) return false;
            object sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod,
                                                     null, shell, new object[] { lnk });
            if (sc == null) return false;
            sc.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { newPath });
            // 工作目录也跟过去：留空的话，某些快捷方式会以system32为起点解析相对路径
            try
            {
                sc.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty,
                                          null, sc, new object[] { Path.GetDirectoryName(newPath) });
            }
            catch (Exception) { }
            sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            return true;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        /// <summary>告诉资源管理器「关联/快捷方式变了」，否则任务栏上那个图标还是旧的。</summary>
        private static void RefreshShell()
        {
            try { SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception) { }
        }
    }
}
