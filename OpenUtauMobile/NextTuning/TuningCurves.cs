using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtauMobile.NextTuning;

/// <summary>按片段内的左闭右开区间写入，首尾控制点分别在 Start 和 End - 1。</summary>
internal sealed record CurveShape(int Start, int End, IReadOnlyList<(int X, int Y)> Points);

/// <summary>在移动版的普通 UCurve 上合并独立选区，不改动未选音符间的静音段。</summary>
internal static class TuningCurves
{
    /// <summary>只合并相连的区间，留出未选中的音符和休止。</summary>
    internal static List<(int Start, int End)> Intervals(IEnumerable<UNote> notes, int duration)
    {
        List<(int Start, int End)> intervals = [];
        foreach (UNote note in notes.OrderBy(note => note.position))
        {
            int start = Math.Max(0, note.position);
            int end = Math.Min(duration, note.End);
            if (start >= end) continue;
            if (intervals.Count > 0 && intervals[^1].End >= start)
            {
                intervals[^1] = (intervals[^1].Start, Math.Max(intervals[^1].End, end));
            }
            else
            {
                intervals.Add((start, end));
            }
        }
        return intervals;
    }

    /// <summary>按时间顺序扫描一次控制点；相邻区间共用边界，避免后一段覆盖前一段的收尾。</summary>
    internal static UCurve Overlay(UExpressionDescriptor descriptor, UCurve? before, List<CurveShape> shapes)
    {
        UCurve result = new(descriptor);
        int baseline = (int)descriptor.defaultValue;
        int index = 0;
        for (int i = 0; i < shapes.Count; i++)
        {
            CurveShape shape = shapes[i];
            CopyUntil(shape.Start);
            if (before != null)
            {
                while (index < before.xs.Count && before.xs[index] < shape.End) index++;
            }
            if (i == 0 || shapes[i - 1].End < shape.Start)
            {
                int left = shape.Start - 1;
                Append(left, before?.Sample(left) ?? baseline);
            }
            foreach ((int x, int y) in shape.Points) Append(x, y);
            if (i == shapes.Count - 1 || shapes[i + 1].Start > shape.End)
            {
                Append(shape.End, before?.Sample(shape.End) ?? baseline);
            }
        }
        CopyUntil(long.MaxValue);
        return result;

        void CopyUntil(long end)
        {
            if (before == null) return;
            while (index < before.xs.Count && before.xs[index] < end)
            {
                Append(before.xs[index], before.ys[index]);
                index++;
            }
        }

        // 原曲线首尾之外按默认值采样，不能从旧端点向新区间跨过整段休止做插值。
        void Append(int x, int y)
        {
            if (result.xs.Count > 0)
            {
                int last = result.xs[^1];
                if (last == x)
                {
                    result.ys[^1] = y;
                    return;
                }
                if (before is { xs.Count: > 0 } && (long)x - last > 1)
                {
                    if (last == before.xs[^1] && result.ys[^1] != baseline && !WithinEdit(last))
                    {
                        result.xs.Add(last + 1);
                        result.ys.Add(baseline);
                    }
                    else if (x == before.xs[0] && y != baseline && !WithinEdit(x))
                    {
                        result.xs.Add(x - 1);
                        result.ys.Add(baseline);
                    }
                }
            }
            result.xs.Add(x);
            result.ys.Add(y);
        }

        bool WithinEdit(int tick) => shapes.Any(shape => shape.Start <= tick && tick < shape.End);
    }

    internal static bool Same(UCurve? left, UCurve? right) => left == null || right == null
        ? left == right
        : left.xs.SequenceEqual(right.xs) && left.ys.SequenceEqual(right.ys);
}

/// <summary>复用移动版的表情命令通知和渲染失效机制，保留真实曲线缓存；首次创建也能完全撤销。</summary>
internal sealed class ReplaceTuningCurveCommand : ExpCommand
{
    private readonly UCurve? _before;
    private readonly UCurve _after;

    internal ReplaceTuningCurveCommand(UVoicePart part, UCurve after) : base(part)
    {
        Key = after.abbr;
        _before = part.curves.Find(curve => curve.abbr == Key)?.Clone();
        _after = after;
    }

    public override ValidateOptions ValidateOptions => new()
    {
        Part = Part,
        SkipTiming = true,
        SkipPhonemizer = true,
        SkipPhoneme = true
    };

    public override string ToString() => $"Set expression curve {Key}";
    public override void Execute() => Replace(_after);
    public override void Unexecute() => Replace(_before);

    private void Replace(UCurve? source)
    {
        UCurve? target = Part.curves.Find(curve => curve.abbr == Key);
        if (source == null)
        {
            if (target != null && target.realXs.Count == 0) Part.curves.Remove(target);
            else if (target != null)
            {
                target.xs.Clear();
                target.ys.Clear();
            }
            return;
        }
        if (target == null)
        {
            Part.curves.Add(source.Clone());
            return;
        }
        target.xs = [.. source.xs];
        target.ys = [.. source.ys];
    }
}
