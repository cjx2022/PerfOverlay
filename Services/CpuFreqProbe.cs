using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PerfOverlay.Services
{
    /// <summary>
    /// CPU 实际运行频率（MHz）：有效频率 = 当前 P-State 基准频率 × 性能比例。
    ///
    /// 数据来自两个 PDH 计数器（英文计数器名，不受系统语言影响）：
    ///   \Processor Information(_Total)\Processor Frequency   —— 当前标称/基准频率（MHz）
    ///   \Processor Information(_Total)\% Processor Performance —— 相对基准的实际性能比例（含加速）
    /// 两者相乘得到 Task Manager「速度」同口径的有效频率；降频时 % Processor Performance
    /// 会跌到 100% 以下，一眼能看出游戏中是不是被压频。
    ///
    /// 单实例计数器用 PdhGetFormattedCounterValue 直接读，结构体出来就完，无托管分配。
    /// 只在开关打开时创建查询，关掉立即 Dispose。
    /// </summary>
    public sealed class CpuFreqProbe : IDisposable
    {
        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint ERROR_SUCCESS = 0;

        private IntPtr _query = IntPtr.Zero;
        private IntPtr _freqCounter = IntPtr.Zero;
        private IntPtr _perfCounter = IntPtr.Zero;
        private bool _freqOk;
        private bool _perfOk;
        private bool _init;
        private bool _failed;
        private double _fallbackBaseMhz;

        public string Status { get; private set; }

        private bool EnsureOpen()
        {
            if (_init) return !_failed;
            _init = true;

            _fallbackBaseMhz = ReadRegistryBaseMhz();

            uint rc = PdhOpenQueryW(null, IntPtr.Zero, out _query);
            if (rc != ERROR_SUCCESS)
            {
                _query = IntPtr.Zero;
                _failed = true;
                Status = "PDH open failed 0x" + rc.ToString("X8");
                return false;
            }

            uint rc1 = PdhAddEnglishCounterW(_query,
                @"\Processor Information(_Total)\Processor Frequency", IntPtr.Zero, out _freqCounter);
            _freqOk = rc1 == ERROR_SUCCESS;

            uint rc2 = PdhAddEnglishCounterW(_query,
                @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out _perfCounter);
            _perfOk = rc2 == ERROR_SUCCESS;

            if (!_freqOk && !_perfOk)
            {
                CloseQuery();
                _failed = true;
                Status = "CPU frequency counters unavailable";
                return false;
            }

            // 第一次采集只建立基线，值可能还不可用
            PdhCollectQueryData(_query);
            return true;
        }

        private static double ReadRegistryBaseMhz()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(
                           @"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (k == null) return 0;
                    object v = k.GetValue("~MHz");
                    if (v == null) return 0;
                    double mhz = Convert.ToDouble(v);
                    return mhz > 0 && mhz < 20000 ? mhz : 0;
                }
            }
            catch (Exception) { return 0; }
        }

        /// <summary>采样一次：mhz = 有效频率，baseMhz = 当前标称频率，perfPct = 性能比例（100 = 基准）。</summary>
        public bool TrySample(out double mhz, out double baseMhz, out double perfPct)
        {
            mhz = 0; baseMhz = 0; perfPct = 100;
            if (!EnsureOpen()) return false;

            uint rc = PdhCollectQueryData(_query);
            if (rc != ERROR_SUCCESS)
            {
                Status = "PDH collect failed 0x" + rc.ToString("X8");
                return false;
            }

            double freq = 0, perf = 0;
            bool haveFreq = _freqOk && ReadCounter(_freqCounter, out freq) && freq > 0 && freq < 20000;
            bool havePerf = _perfOk && ReadCounter(_perfCounter, out perf) && perf > 0 && perf < 500;

            if (!haveFreq && !havePerf) return false;

            if (haveFreq) baseMhz = freq;
            else if (_fallbackBaseMhz > 0) baseMhz = _fallbackBaseMhz;
            else return false;

            if (havePerf) perfPct = perf;
            else if (_freqOk && !_perfOk) perfPct = 100;   // 只有标称频率可用：按 100% 显示
            else return false;

            double eff = baseMhz * perfPct / 100.0;
            if (eff < 50 || eff > 20000) return false;

            mhz = eff;
            return true;
        }

        private static bool ReadCounter(IntPtr counter, out double value)
        {
            value = 0;
            if (counter == IntPtr.Zero) return false;
            try
            {
                uint type;
                PDH_FMT_COUNTERVALUE v;
                uint rc = PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE, out type, out v);
                if (rc != ERROR_SUCCESS) return false;
                if (v.CStatus != 0 && v.CStatus != 1) return false;
                if (double.IsNaN(v.doubleValue) || double.IsInfinity(v.doubleValue)) return false;
                value = v.doubleValue;
                return true;
            }
            catch (Exception) { return false; }
        }

        private void CloseQuery()
        {
            if (_query != IntPtr.Zero)
            {
                try { PdhCloseQuery(_query); } catch (Exception) { }
            }
            _query = IntPtr.Zero;
            _freqCounter = IntPtr.Zero;
            _perfCounter = IntPtr.Zero;
        }

        public void Dispose()
        {
            CloseQuery();
            _freqOk = false;
            _perfOk = false;
            _init = false;
            _failed = false;
            Status = null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE
        {
            public uint CStatus;
            public double doubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath,
                                                         IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format,
                                                              out uint type, out PDH_FMT_COUNTERVALUE value);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);
    }
}
