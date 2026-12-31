using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace PerfOverlay.Controls
{
    /// <summary>
    /// 浮窗文字下方的波动线（sparkline）。描边口径与 <see cref="OutlineText"/> 一致：
    /// 先画一遍更粗的描边色（Pen 以路径为中心，每侧多出 OutlineWidth/2），再画线本体 ——
    /// 默认白线包黑边，亮底上也能看清；关掉文字描边时这里也不描边。
    ///
    /// 数据按时间顺序（旧 → 新）。NaN 表示该点缺失，线在缺口处断开；
    /// 少于 2 个有效点画不出波动，不绘制。传入 slots &gt; 点数时，数据靠右对齐
    /// （最新点在右端，未攒满时线从右往左长）。
    /// </summary>
    public sealed class Sparkline : FrameworkElement
    {
        private double[] _values = new double[0];
        private int _slots;
        private double _min = double.NaN;
        private double _max = double.NaN;
        private Brush _stroke;
        private Brush _outline;
        private double _strokeThickness = 2.0;
        private double _outlineWidth;

        /// <summary>线本体颜色。阈值变红 / 渐变字时由浮窗换笔刷。</summary>
        public Brush Stroke
        {
            get { return _stroke; }
            set
            {
                if (ReferenceEquals(_stroke, value)) return;
                _stroke = value;
                InvalidateVisual();
            }
        }

        /// <summary>描边颜色（与文字同一支 ContrastOutline 笔刷）；null = 不描边。</summary>
        public Brush Outline
        {
            get { return _outline; }
            set
            {
                if (ReferenceEquals(_outline, value)) return;
                _outline = value;
                InvalidateVisual();
            }
        }

        public double StrokeThickness
        {
            get { return _strokeThickness; }
            set
            {
                if (Math.Abs(_strokeThickness - value) < 1e-9) return;
                _strokeThickness = value;
                InvalidateVisual();
            }
        }

        public double OutlineWidth
        {
            get { return _outlineWidth; }
            set
            {
                if (Math.Abs(_outlineWidth - value) < 1e-9) return;
                _outlineWidth = value;
                InvalidateVisual();
            }
        }

        /// <summary>当前有多少个采样点（含 NaN 缺失点）。诊断用。</summary>
        public int PointCount { get { return _values.Length; } }

        public void Clear()
        {
            if (_values.Length == 0 && _slots == 0) return;
            _values = new double[0];
            _slots = 0;
            _min = _max = double.NaN;
            InvalidateVisual();
        }

        /// <summary>
        /// 灌入一段历史。<paramref name="values"/> 旧→新；<paramref name="slots"/> 是横轴槽位数
        /// （固定时间窗对应的采样点数）；<paramref name="min"/> / <paramref name="max"/> 是纵轴量程。
        /// </summary>
        public void SetSeries(IList<double> values, int slots, double min, double max)
        {
            if (values == null || values.Count == 0
                || double.IsNaN(min) || double.IsNaN(max) || max <= min)
            {
                Clear();
                return;
            }

            int n = values.Count;
            slots = Math.Max(slots, n);

            // 值没变就不重绘：每 0.5 秒所有项都会走一遍这里
            if (n == _values.Length && slots == _slots
                && _min.Equals(min) && _max.Equals(max))
            {
                bool same = true;
                for (int i = 0; i < n; i++)
                {
                    if (!_values[i].Equals(values[i])) { same = false; break; }
                }
                if (same) return;
            }

            var arr = new double[n];
            for (int i = 0; i < n; i++) arr[i] = values[i];
            _values = arr;
            _slots = slots;
            _min = min;
            _max = max;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            // 与 OutlineText 一样铺一层透明底，保证这块区域参与渲染与命中统计
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

            if (_values.Length < 2) return;
            if (double.IsNaN(_min) || double.IsNaN(_max) || _max <= _min) return;

            double thick = Math.Max(0.5, _strokeThickness);
            double ow = (_outline != null && _outlineWidth > 0) ? _outlineWidth : 0;
            // 外描边笔宽 = thick + ow，每侧伸出 (thick + ow)/2，两端都不让它被窗口裁掉
            double pad = (thick + ow) / 2.0;
            double innerW = w - pad * 2.0;
            double innerH = h - pad * 2.0;
            if (innerW <= 0 || innerH <= 0) return;

            int n = _values.Length;
            int slots = Math.Max(_slots, n);
            double span = _max - _min;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                bool open = false;
                for (int i = 0; i < n; i++)
                {
                    double v = _values[i];
                    if (double.IsNaN(v))
                    {
                        // 缺口：断开，不把前后两点连起来
                        open = false;
                        continue;
                    }

                    double t = (v - _min) / span;
                    if (t < 0) t = 0;
                    else if (t > 1) t = 1;

                    double x = slots <= 1
                        ? pad + innerW / 2.0
                        : pad + ((double)(slots - n + i) / (slots - 1)) * innerW;
                    double y = pad + (1.0 - t) * innerH;
                    var pt = new Point(x, y);

                    if (!open)
                    {
                        ctx.BeginFigure(pt, false, false);
                        open = true;
                    }
                    else
                    {
                        ctx.LineTo(pt, true, true);
                    }
                }
            }
            geo.Freeze();

            if (ow > 0 && _outline != null)
            {
                var op = new Pen(_outline, thick + ow)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                op.Freeze();
                dc.DrawGeometry(null, op, geo);
            }

            if (_stroke != null)
            {
                var sp = new Pen(_stroke, thick)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                sp.Freeze();
                dc.DrawGeometry(null, sp, geo);
            }
        }
    }
}
