using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 界面语言：中文 / 英文。
    ///
    /// 做法与 ThemeManager 完全一致 —— 把 Themes/Lang.zh.xaml 或 Lang.en.xaml 整份换掉，
    /// XAML 里一律 {DynamicResource L.Xxx}，换完字典已经开着的窗口自己重绘，
    /// 不需要重建窗口、也不用逐个控件赋值。
    ///
    /// 为什么文案放 ResourceDictionary 而不是 .resx：
    ///   1) 与主题同一套机制，切语言和切主题不会互相踩；
    ///   2) XAML 能直接 DynamicResource 引用，C# 侧 TryFindResource 也能取，
    ///      一份数据两边用，不存在「XAML 翻译了、代码里还留着中文」的漏网。
    ///
    /// 三条约束（违反任意一条都会出现「切了一半」）：
    ///   · 语言字典必须是 MergedDictionaries 里的独立一项；
    ///   · 文案引用一律 DynamicResource，StaticResource 会把值冻住；
    ///   · 换字典时先插入新项再删旧项，中间不留空档（否则会闪一下键缺失的默认值）。
    /// </summary>
    public static class L10n
    {
        public const string Auto = "auto";
        public const string Zh = "zh";
        public const string En = "en";

        private const string ZhDict = "Themes/Lang.zh.xaml";
        private const string EnDict = "Themes/Lang.en.xaml";

        private static string _current = Zh;

        /// <summary>当前生效的语言（Auto 已解析成 zh / en）。</summary>
        public static string Current { get { return _current; } }

        public static bool IsEnglish { get { return _current == En; } }

        [DllImport("kernel32.dll")]
        private static extern ushort GetUserDefaultUILanguage();

        /// <summary>
        /// 读 Windows 的「用户界面语言」。LANGID 的低 10 位是主语言 ID：
        /// 0x04 = 中文（含简繁各分支），0x09 = 英文。
        /// 不认识的语种一律回落英文 —— 只有两套字典，给个能读懂的比给中文保险。
        /// </summary>
        public static string DetectSystem()
        {
            try
            {
                ushort langid = GetUserDefaultUILanguage();
                int primary = langid & 0x3FF;
                if (primary == 0x04) return Zh;
                return En;
            }
            catch (Exception) { }

            // P/Invoke 不可用时退一步看 .NET 的 UI 区域
            try
            {
                var c = CultureInfo.CurrentUICulture;
                if (c != null && c.TwoLetterISOLanguageName == "zh") return Zh;
            }
            catch (Exception) { }

            return En;
        }

        /// <summary>把配置值归一成实际语言。null / 空 / auto 都按系统语言解析。</summary>
        public static string Resolve(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return DetectSystem();
            string t = raw.Trim().ToLowerInvariant();
            if (t == Zh) return Zh;
            if (t == En) return En;
            if (t == Auto) return DetectSystem();
            return DetectSystem();
        }

        /// <summary>按配置应用语言，返回实际生效值。</summary>
        public static string Apply(string raw)
        {
            string want = Resolve(raw);
            var app = Application.Current;
            if (app == null) { _current = want; return _current; }

            var merged = app.Resources.MergedDictionaries;

            // 已经是这个语言就什么都不做：避免同一件事重绘两遍
            if (_current == want && IsLoaded(want)) return _current;

            var target = new ResourceDictionary
            {
                Source = new Uri(want == En ? EnDict : ZhDict, UriKind.Relative)
            };

            int slot = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source;
                if (src == null) continue;
                string s = src.OriginalString.Replace('\\', '/');
                if (s.IndexOf("Lang.zh.xaml", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    s.IndexOf("Lang.en.xaml", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    slot = i;
                    break;
                }
            }

            if (slot >= 0)
            {
                // 先插新项再删旧项：中间不留一刻「键缺失」，否则文字会闪成空
                merged.Insert(slot, target);
                merged.RemoveAt(slot + 1);
            }
            else
            {
                merged.Add(target);
            }

            _current = want;
            return _current;
        }

        private static bool IsLoaded(string lang)
        {
            try
            {
                string name = lang == En ? EnDict : ZhDict;
                foreach (var d in Application.Current.Resources.MergedDictionaries)
                {
                    if (d.Source == null) continue;
                    if (d.Source.OriginalString.Replace('\\', '/')
                            .IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// 取一条文案。key 形如 "L.SecDisplay"。
        /// 取不到时**返回 key 本身**而不是空串 —— 界面上出现 "L.SecDisplay"
        /// 一眼就知道漏了哪条，比空白好查。
        /// </summary>
        public static string T(string key)
        {
            try
            {
                var app = Application.Current;
                if (app != null)
                {
                    object v = app.TryFindResource(key);
                    if (v is string) return (string)v;
                }
            }
            catch (Exception) { }
            return key;
        }

        /// <summary>带占位符的文案，内部走 string.Format。</summary>
        public static string F(string key, params object[] args)
        {
            string fmt = T(key);
            try { return string.Format(CultureInfo.CurrentCulture, fmt, args); }
            catch (Exception) { return fmt; }
        }

        /// <summary>
        /// 取**指定语言**的文案，不看当前生效语言。
        ///
        /// 用途只有一个：切换语言时按钮不能左右跳，所以要按「两种语言里更宽的那个」
        /// 给按钮定宽。定宽就必须能同时读到另一语言的文案，而 <see cref="T(string)"/>
        /// 只能读当前字典 —— 这里直接按需加载对应字典，与生效语言互不干扰。
        /// </summary>
        public static string TIn(string lang, string key)
        {
            try
            {
                var d = Dict(lang);
                if (d != null)
                {
                    object v = d[key];
                    if (v is string) return (string)v;
                }
            }
            catch (Exception) { }
            return key;
        }

        private static ResourceDictionary _zhDict;
        private static ResourceDictionary _enDict;

        /// <summary>按语言懒加载字典并缓存（同一个 ResourceDictionary 可被多次读取）。</summary>
        private static ResourceDictionary Dict(string lang)
        {
            try
            {
                if (lang == En)
                    return _enDict ?? (_enDict = new ResourceDictionary { Source = new Uri(EnDict, UriKind.Relative) });
                return _zhDict ?? (_zhDict = new ResourceDictionary { Source = new Uri(ZhDict, UriKind.Relative) });
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 语言名（按钮与提示里用）。这个不走字典 —— 两种语言下都该显示
        /// 「中 / Eng」，用户才知道按下去会变成什么。
        /// </summary>
        public static string ShortName(string lang)
        {
            return lang == En ? "Eng" : "中";
        }

        // ==================================================================
        // 自检：两份字典的键必须完全一致，否则切过去有键缺失 → 控件显示成 key
        // ==================================================================

        public static string KeyDiff()
        {
            var zh = LoadKeys(Zh);
            var en = LoadKeys(En);
            if (zh.Count == 0 || en.Count == 0) return "语言字典加载失败";

            var missingInEn = new System.Collections.Generic.List<string>();
            var missingInZh = new System.Collections.Generic.List<string>();
            foreach (string k in zh) if (!en.Contains(k)) missingInEn.Add(k);
            foreach (string k in en) if (!zh.Contains(k)) missingInZh.Add(k);

            if (missingInEn.Count == 0 && missingInZh.Count == 0) return "";
            return (missingInEn.Count > 0 ? "en 缺: " + string.Join(",", missingInEn.ToArray()) + "  " : "")
                 + (missingInZh.Count > 0 ? "zh 缺: " + string.Join(",", missingInZh.ToArray()) : "");
        }

        public static int KeyCount(string lang)
        {
            return LoadKeys(lang).Count;
        }

        private static System.Collections.Generic.List<string> LoadKeys(string lang)
        {
            var keys = new System.Collections.Generic.List<string>();
            try
            {
                var d = new ResourceDictionary
                {
                    Source = new Uri(lang == En ? EnDict : ZhDict, UriKind.Relative)
                };
                foreach (object k in d.Keys) keys.Add(Convert.ToString(k));
            }
            catch (Exception) { }
            return keys;
        }
    }
}
