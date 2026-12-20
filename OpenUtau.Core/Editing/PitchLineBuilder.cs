using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Editing {
    /// <summary>单次扫描压缩采样点。候选线段必须同时满足所有已略过采样点的音分误差上限。</summary>
    internal sealed class PitchLineBuilder(double tolerance) {
        readonly List<(int X, int Y)> points = [];
        (int X, int Y) pending;
        double low = double.NegativeInfinity, high = double.PositiveInfinity;

        /// <summary>按严格递增的 tick 加点。指定锚点时结束当前线段，保留精确位置。</summary>
        internal void Add(int x, int y, bool anchor = false) {
            if (points.Count == 0) {
                points.Add(pending = (x, y));
                return;
            }
            var left = points[^1];
            double slope = ((double)y - left.Y) / ((double)x - left.X);
            if (slope < low || slope > high) {
                points.Add(pending);
                left = pending;
                low = double.NegativeInfinity;
                high = double.PositiveInfinity;
            }
            pending = (x, y);
            if (anchor) {
                points.Add(pending);
                low = double.NegativeInfinity;
                high = double.PositiveInfinity;
            } else {
                double width = (double)x - left.X;
                double delta = (double)y - left.Y;
                low = Math.Max(low, (delta - tolerance) / width);
                high = Math.Min(high, (delta + tolerance) / width);
            }
        }

        internal IReadOnlyList<(int X, int Y)> Finish() {
            if (points.Count > 0 && points[^1].X != pending.X) points.Add(pending);
            return points;
        }
    }
}
