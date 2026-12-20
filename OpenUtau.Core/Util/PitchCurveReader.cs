using System;

namespace OpenUtau.Core.Util {
    /// <summary>同一乐句中按时间递增读取音高点。只在开头定位，之后沿快照前进。</summary>
    internal ref struct PitchCurveReader {
        readonly ReadOnlySpan<int> xs, ys, breaks;
        readonly int baseline;
        int next, gap;

        internal PitchCurveReader(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> breaks,
                int baseline, int start) {
            this.xs = xs;
            this.ys = ys;
            this.breaks = breaks;
            this.baseline = baseline;
            next = LowerBound(xs, start);
            gap = breaks.IsEmpty || next == 0 ? 0 : LowerBound(breaks, xs[next - 1]);
        }

        static int LowerBound(ReadOnlySpan<int> values, int tick) {
            int i = values.BinarySearch(tick);
            return i < 0 ? ~i : i;
        }

        /// <summary>与 UCurve.Sample 一致。断点只切断两端之间的插值，不影响锚点本身。</summary>
        internal int Sample(int tick) {
            while (next < xs.Length && xs[next] < tick) next++;
            if (next == xs.Length) return baseline;
            if (xs[next] == tick) {
                // 导入或合并的旧工程可能在同一 tick 有多个锚点，保持原二分查找的取值。
                if (next + 1 < xs.Length && xs[next + 1] == tick) return ys[xs.BinarySearch(tick)];
                return ys[next];
            }
            if (next == 0) return baseline;
            int left = xs[next - 1], right = xs[next];
            while (gap < breaks.Length && breaks[gap] <= left) gap++;
            if (gap < breaks.Length && breaks[gap] < right) return baseline;
            return (int)Math.Round(MusicMath.Linear(left, right, ys[next - 1], ys[next], tick));
        }
    }
}
