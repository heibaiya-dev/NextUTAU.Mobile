using System;
using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    /// <summary>写入一段手绘音高，撤销时只需原分段边界和被覆盖的采样值。</summary>
    internal sealed class MaskedCurveLineEdit {
        private const int Step = UMaskedCurve.interval;

        /// <summary>原段的起点、长度，以及本笔在段内覆盖的切片。仅相邻的段保留空切片。</summary>
        private readonly record struct SavedRun(int X, int Length, int Offset, float[] Values);

        private readonly int index;
        private readonly SavedRun[] saved = [];
        private readonly UMaskedCurve? snapshot;

        /// <summary>先用长整数计算相对距离，避免跨越负坐标时刻度差溢出。</summary>
        private static int StepsBetween(int from, int to) => (int)(((long)to - from) / Step);

        /// <summary>检查整条曲线的分段顺序和网格，同时找出需要合并的半开段索引范围。</summary>
        private static bool TryLocate(List<UMaskedRun> runs, int x0, int x1, out int first, out int after) {
            first = after = 0;
            long last = long.MinValue;
            foreach (var run in runs) {
                if (run.x % Step != 0 || run.ys.Length == 0 || run.x <= last + Step) return false;
                last = run.x + (run.ys.Length - 1L) * Step;
                if (last > int.MaxValue) return false;
                // 即使只补一个空格，也可能同时接上左右两段。
                if (last + Step < x0) ++first;
                if (run.x <= (long)x1 + Step) ++after;
            }
            return true;
        }

        /// <summary>整笔落在同一段内且数组不与其他段共用时，才可原地覆盖。</summary>
        private static bool CanOverwrite(List<UMaskedRun> runs, UMaskedRun line, int x0, int x1) {
            if (line.x > x0 || line.End < x1) return false;
            foreach (var run in runs) {
                if (run != line && run.ys == line.ys) return false;
            }
            return true;
        }

        /// <summary>以执行时的曲线为准记录增量，重做时重新捕获前一笔的结果。</summary>
        internal MaskedCurveLineEdit(UMaskedCurve curve, int x0, float y0, int x1, float y1) {
            x0 = UMaskedCurve.Snap(x0);
            x1 = UMaskedCurve.Snap(x1);
            if (x1 < x0) {
                (x0, y0, x1, y1) = (x1, y1, x0, y0);
            }
            var runs = curve.runs;
            if (!TryLocate(runs, x0, x1, out index, out int after)) {
                // 非网格切分、乱序或重叠段仍走原有按刻度写入的路径，撤销保留原顺序与相位。
                snapshot = curve.Clone();
                curve.Set(x0, y0, x1, y1);
                return;
            }

            saved = new SavedRun[after - index];
            for (int i = index; i < after; ++i) {
                var old = runs[i];
                int from = Math.Max(0, StepsBetween(old.x, x0));
                int to = Math.Min(old.ys.Length, StepsBetween(old.x, x1) + 1);
                saved[i - index] = new SavedRun(old.x, old.ys.Length, from, old.ys[from..to]);
            }

            UMaskedRun line;
            if (saved.Length == 1 && CanOverwrite(runs, runs[index], x0, x1)) {
                line = runs[index];
            } else {
                int start = index == after ? x0 : Math.Min(x0, runs[index].x);
                int last = index == after ? x1 : Math.Max(x1, runs[after - 1].End);
                line = new UMaskedRun { x = start, ys = new float[StepsBetween(start, last) + 1] };
                // 笔画区间内会全部重写，只需复制两端未覆盖的部分。
                if (start < x0) {
                    runs[index].ys.AsSpan(0, StepsBetween(start, x0)).CopyTo(line.ys);
                }
                if (last > x1) {
                    int tail = StepsBetween(x1, last);
                    runs[after - 1].ys.AsSpan(^tail..).CopyTo(line.ys.AsSpan(^tail..));
                }
                runs.RemoveRange(index, saved.Length);
                runs.Insert(index, line);
            }

            int offset = StepsBetween(line.x, x0);
            int count = StepsBetween(x0, x1) + 1;
            // 与 UMaskedCurve.Set 保持相同的浮点运算顺序，两端吸附到同一格时取末值。
            float width = (long)x1 - x0;
            for (int i = 0; i < count; ++i) {
                line.ys[offset + i] = x1 == x0 ? y1 : y0 + (y1 - y0) * ((long)i * Step) / width;
            }
        }

        /// <summary>按原边界拆回各段，再还原覆盖值；未被原段覆盖的区域恢复为空洞。</summary>
        internal void Undo(UMaskedCurve curve) {
            if (snapshot != null) {
                curve.runs = snapshot.runs;
                return;
            }
            var runs = curve.runs;
            var line = runs[index];
            if (saved.Length == 1 && saved[0].X == line.x && saved[0].Length == line.ys.Length) {
                saved[0].Values.CopyTo(line.ys, saved[0].Offset);
                return;
            }
            var restored = new UMaskedRun[saved.Length];
            for (int i = 0; i < saved.Length; ++i) {
                var old = saved[i];
                int start = StepsBetween(line.x, old.X);
                float[] values = line.ys[start..(start + old.Length)];
                old.Values.CopyTo(values, old.Offset);
                restored[i] = new UMaskedRun { x = old.X, ys = values };
            }
            runs.RemoveAt(index);
            runs.InsertRange(index, restored);
        }
    }
}
