using System;
using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Util
{
    /// <summary>使用显式栈简化表达曲线，避免长笔画递归过深。</summary>
    public static class CurveSimplifier
    {
        /// <summary>按移动端原有的容差和距离规则简化曲线，保留首尾点和原始点序。</summary>
        public static void Simplify(UCurve? curve)
        {
            if (curve?.xs == null || curve.xs.Count < 3) return;

            List<int> xs = curve.xs, ys = curve.ys;
            double tolerance = Math.Min(5, (curve.descriptor.max - curve.descriptor.min) * 0.005);
            int minY = ys[0], maxY = ys[0];
            bool sorted = true;
            for (int i = 1; i < xs.Count; ++i)
            {
                minY = Math.Min(minY, ys[i]);
                maxY = Math.Max(maxY, ys[i]);
                sorted &= xs[i] >= xs[i - 1];
            }

            // 先处理左段。每个完成段的终点就是下一段的起点，无需再排序。
            List<int> newXs = [xs[0]], newYs = [ys[0]];
            Stack<int> ends = [];
            ends.Push(xs.Count - 1);
            int first = 0;
            while (ends.TryPeek(out int last))
            {
                int split = FindSplit(first, last);
                if (split >= 0)
                {
                    ends.Push(split);
                    continue;
                }
                ends.Pop();
                newXs.Add(xs[last]);
                newYs.Add(ys[last]);
                first = last;
            }
            curve.xs = newXs;
            curve.ys = newYs;

            int FindSplit(int a, int b)
            {
                if (b - a < 2) return -1;
                double dx = (double)xs[b] - xs[a];
                double dy = (double)ys[b] - ys[a];
                double maxOffset = Math.Max((double)ys[b] - minY, (double)maxY - ys[b]);
                double bound = dx * maxOffset;
                double best = 0;
                int split = -1;
                for (int i = b - 1; i > a; --i)
                {
                    // 仅当横坐标有序时，更早点的距离上界 |dy| + bound / u 不会增大。
                    double u = (double)xs[b] - xs[i];
                    if (sorted && u > 0 && (best - Math.Abs(dy) - 1) * u > bound) break;
                    double v = (double)ys[b] - ys[i];
                    if (u == 0 && v == 0) continue;

                    // 原算法测量起点到候选点与终点所成直线的距离。逆序扫描时同分取较早点。
                    double height = Math.Abs(dx * v - dy * u) / Math.Sqrt(u * u + v * v);
                    if (height > 0 && height >= best)
                    {
                        best = height;
                        split = i;
                    }
                }
                return best > tolerance ? split : -1;
            }
        }
    }
}
