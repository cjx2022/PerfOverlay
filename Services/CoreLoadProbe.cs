using System;
using System.Runtime.InteropServices;

namespace PerfOverlay.Services
{
    /// <summary>
    /// 逐逻辑处理器占用率（单核峰值）。
    ///
    /// 走 NtQuerySystemInformation(SystemProcessorPerformanceInformation)：
    /// 返回每个逻辑处理器自己的 Idle / Kernel / User 累计时间，纯内核读，一次调用
    /// 拷 3 KB 左右，没有句柄、没有 WMI / PDH 查询对象。游戏大多受单线程（主线程）
    /// 限制，整机 CPU 平均 30% 时某一个核可能已顶到 100% —— 这个值就是把那一核拎出来。
    ///
    /// 缓冲只分配一次（按逻辑处理器数），关闭该指标时 Dispose 立即释放。
    /// </summary>
    public sealed class CoreLoadProbe : IDisposable
    {
        private const int SystemProcessorPerformanceInformation = 8;
        // 64 位下每项 48 字节：Idle/Kernel/User/Dpc/Interrupt 五个 LARGE_INTEGER + ULONG InterruptCount(+4 对齐)
        private const int ItemSize = 48;

        private IntPtr _buf;
        private int _bufSize;
        private int _count;
        private long[] _prevIdle;
        private long[] _prevKernel;
        private long[] _prevUser;
        private bool _hasPrev;
        private bool _failed;

        public int CoreCount { get { return _count; } }

        /// <summary>采样一次，返回最忙单核的占用率（0~100）、核序号（0 基）与整机平均。</summary>
        public bool TrySample(out double maxPercent, out int maxIndex, out double totalPercent, out int count)
        {
            maxPercent = 0; maxIndex = 0; totalPercent = 0; count = 0;
            if (_failed) return false;

            if (_buf == IntPtr.Zero)
            {
                // 先按系统报告的逻辑处理器数留余量（多留 16 个，防止热插拔/大小核枚举差异）
                int guess = Math.Max(1, Environment.ProcessorCount) + 16;
                _bufSize = guess * ItemSize;
                _buf = Marshal.AllocHGlobal(_bufSize);
            }

            uint ret;
            int st = NtQuerySystemInformation(SystemProcessorPerformanceInformation,
                                              _buf, (uint)_bufSize, out ret);
            if (st != 0)
            {
                // 缓冲不够时按返回长度扩一次
                if ((uint)st == 0xC0000004 && ret > (uint)_bufSize && ret < 1024 * 1024)
                {
                    Marshal.FreeHGlobal(_buf);
                    _bufSize = (int)ret + ItemSize;
                    _buf = Marshal.AllocHGlobal(_bufSize);
                    st = NtQuerySystemInformation(SystemProcessorPerformanceInformation,
                                                  _buf, (uint)_bufSize, out ret);
                }
                if (st != 0) { _failed = true; return false; }
            }

            int n = (int)(ret / ItemSize);
            if (n <= 0) { _failed = true; return false; }

            if (_prevIdle == null || _prevIdle.Length != n)
            {
                _prevIdle = new long[n];
                _prevKernel = new long[n];
                _prevUser = new long[n];
                _hasPrev = false;
                _count = n;
            }

            double max = 0, sum = 0;
            int maxIdx = 0, used = 0;
            bool anyDelta = false;

            for (int i = 0; i < n; i++)
            {
                IntPtr p = new IntPtr(_buf.ToInt64() + (long)i * ItemSize);
                long idle = Marshal.ReadInt64(p, 0);
                long kernel = Marshal.ReadInt64(p, 8);
                long user = Marshal.ReadInt64(p, 16);

                if (_hasPrev)
                {
                    long dIdle = idle - _prevIdle[i];
                    long dKernel = kernel - _prevKernel[i];
                    long dUser = user - _prevUser[i];
                    long total = dKernel + dUser;
                    if (dIdle >= 0 && total > 0 && dKernel >= 0 && dUser >= 0)
                    {
                        double busy = (double)(total - dIdle);
                        if (busy < 0) busy = 0;
                        if (busy > total) busy = total;
                        double pct = busy * 100.0 / total;
                        anyDelta = true;
                        used++;
                        sum += pct;
                        if (pct > max) { max = pct; maxIdx = i; }
                    }
                }
                _prevIdle[i] = idle;
                _prevKernel[i] = kernel;
                _prevUser[i] = user;
            }

            _hasPrev = true;
            if (!anyDelta) return false;

            maxPercent = max;
            maxIndex = maxIdx;
            totalPercent = used > 0 ? sum / used : 0;
            count = n;
            return true;
        }

        public void Dispose()
        {
            if (_buf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buf);
                _buf = IntPtr.Zero;
            }
            _bufSize = 0;
            _count = 0;
            _prevIdle = null;
            _prevKernel = null;
            _prevUser = null;
            _hasPrev = false;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr info,
                                                           uint length, out uint returnLength);
    }
}
