using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Tools {
    internal sealed class SetExpressionCurveTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("set_expression_curve", AssistantToolCategory.Tuning,
            "设置表情曲线", "直接写入 BREC（气声）、TENC（张力）、VOIC（有声度）等曲线参数。可以用选区、指定音符索引、"
            + "明确指定整段，或给出片段内起止 tick；没有明确范围时不会改整段。不需要打开钢琴卷帘。"
            + "工程曲线只储存整数，小数会四舍五入并回报实际写入值。一次调用可撤销。",
            """
            {"type":"object","properties":{
              "abbr":{"type":"string","description":"曲线缩写，例如 BREC、TENC、VOIC；非曲线请用 set_note_expression"},
              "value":{"type":"number","description":"目标值（不是增量）。小数四舍五入为可储存的整数"},
              "all":{"type":"boolean","description":"仅当用户明确要求整个片段（含音符间隔）时设为 true"},
              "start_tick":{"type":"integer","minimum":0,"description":"片段内起始 tick（含），须与 end_tick 配对，不能与 all 或 note_indices 同用"},
              "end_tick":{"type":"integer","minimum":1,"description":"片段内结束 tick（不含），须与 start_tick 配对"}
            },"required":["abbr","value"],"additionalProperties":false}
            """);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var part = ToolContext.RequirePart(scope);
            var track = ToolContext.RequireTrack(scope);
            var descriptor = TuningToolSupport.RequireDescriptor(scope.Project, track,
                ToolArgs.GetRequiredString(arguments, "abbr", "曲线缩写"));
            string name = descriptor.abbr.ToUpperInvariant();
            if (descriptor.type != UExpressionType.Curve)
                throw new AssistantToolException($"{name} 不是曲线参数，请用 set_note_expression。");
            if (track.RendererSettings?.Renderer is not { } renderer)
                throw new AssistantToolException($"当前音轨还没有就绪的渲染器，无法确认 {name} 曲线是否可用。");
            if (descriptor.abbr == Format.Ustx.TENC && PitchCapabilities.UsesExternalResampler(track))
                throw new AssistantToolException(PitchCapabilities.ExternalHint);
            if (!renderer.SupportsExpression(descriptor) || !DiffSingerUtils.IsExpressionAvailable(track.Singer, descriptor.abbr))
                throw new AssistantToolException($"当前渲染器或音源不支持 {name} 曲线，未修改工程。");

            double requested = ToolArgs.GetRequiredDouble(arguments, "value", "曲线目标值");
            TuningToolSupport.RequireExpressionValue(descriptor, requested);
            double min = Math.Max(int.MinValue, Math.Ceiling(descriptor.min));
            double max = Math.Min(int.MaxValue, Math.Floor(descriptor.max));
            if (min > max) throw new AssistantToolException($"{name} 的范围内没有可储存的整数。");
            int value = (int)Math.Clamp(Math.Round(requested, MidpointRounding.AwayFromZero), min, max);

            bool all = ToolArgs.GetBool(arguments, "all", false);
            bool hasIndices = ToolArgs.Has(arguments, "note_indices");
            int? start = ToolContext.ReadIndex(arguments, "start_tick"), end = ToolContext.ReadIndex(arguments, "end_tick");
            var ranges = new List<(int Start, int End)>();
            if (start.HasValue || end.HasValue) {
                if (all || hasIndices) throw new AssistantToolException("时间范围不能与 all 或 note_indices 同用。");
                if (start is not int from || end is not int to || to <= from || to > part.Duration)
                    throw new AssistantToolException($"请给出有效的片段内范围：0 ≤ start_tick < end_tick ≤ {part.Duration}。");
                ranges.Add((from, to));
            } else if (all) {
                if (hasIndices) throw new AssistantToolException("请在 all 和 note_indices 中选一个。");
                if (part.Duration > 0) ranges.Add((0, part.Duration));
            } else {
                var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
                if (notes.Count > ToolContext.MaxNotesPerCall)
                    throw new AssistantToolException($"单次最多处理 {ToolContext.MaxNotesPerCall} 个指定音符；整段可用 all: true。");
                ranges = ExpressionCurveEdit.NoteRanges(notes, part.Duration);
            }
            if (ranges.Count == 0) throw new AssistantToolException("没有可编辑的曲线区间。");

            string rounding = requested != value ? $"（原请求 {requested.ToString("G", CultureInfo.InvariantCulture)}，曲线按整数写入）" : "";
            return ToolContext.Run(() => new ToolBuild(
                $"已将「{part.name}」的 {name} 曲线设为 {value}{rounding}，共 {ranges.Count} 个区间。",
                new[] { ExpressionCurveEdit.Paint(scope.Project, track, part, descriptor, ranges, value) }));
        }
    }

    internal sealed record ExpressionCurveShape(int Start, int End, IReadOnlyList<(int X, int Y)> Points);

    internal static class ExpressionCurveEdit {
        internal static List<(int Start, int End)> NoteRanges(IEnumerable<UNote> notes, int duration) {
            var ranges = new List<(int Start, int End)>();
            foreach (var note in notes.OrderBy(note => note.position)) {
                int start = Math.Max(0, note.position), end = Math.Min(note.End, duration);
                if (end <= start) continue;
                if (ranges.Count > 0 && ranges[^1].End >= start) ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
                else ranges.Add((start, end));
            }
            return ranges;
        }

        public static UCommand Paint(UProject project, UTrack track, UVoicePart part,
                UExpressionDescriptor desc, IReadOnlyList<(int Start, int End)> ranges, int value) {
            var before = part.curves.FirstOrDefault(curve => curve.abbr == desc.abbr);
            var after = Overlay(desc, before, ranges, value, ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, desc.abbr));
            return Replace(part, before, after, ranges.Count == 0 ? null : ranges.Min(range => range.Start));
        }

        public static UCommand Replace(UVoicePart part, UCurve? before, UCurve after, int? startTick = null) =>
            new ReplaceExpressionCurveCommand(part, before, after, startTick);

        // Keep the original anchors outside each paint interval and sample the two neighboring ticks.
        static UCurve Overlay(UExpressionDescriptor desc, UCurve? before, IReadOnlyList<(int Start, int End)> ranges, int value, int defaultValue) {
            var shapes = ranges.Select(range => new ExpressionCurveShape(range.Start, range.End,
                new[] { (range.Start, value), (range.End - 1, value) })).ToArray();
            return OverlayShapes(desc, before, shapes, defaultValue);
        }

        /// <summary>按时间合并互不重叠的区间。原锚点和新锚点各扫描一次，相邻音符保留各自的首尾。</summary>
        public static UCurve OverlayShapes(UExpressionDescriptor desc, UCurve? before,
                IReadOnlyList<ExpressionCurveShape> shapes, int defaultValue) {
            AssistantPartActivityCapture.Current?.CurveShapes(shapes);
            var result = new UCurve(desc);
            int original = 0;
            for (int i = 0; i < shapes.Count; i++) {
                var shape = shapes[i];
                if (shape.End <= shape.Start || shape.Points.Count == 0 || i > 0 && shapes[i - 1].End > shape.Start)
                    throw new ArgumentException("曲线区间必须按时间排列且不能重叠。");
                CopyUntil(shape.Start);
                if (i == 0 || shapes[i - 1].End < shape.Start) {
                    int left = shape.Start - 1;
                    AppendOutside(left, before?.Sample(left, defaultValue) ?? defaultValue);
                }
                if (before != null) {
                    while (original < before.xs.Count && before.xs[original] < shape.End) original++;
                }
                foreach (var (x, y) in shape.Points) {
                    if (x >= shape.Start && x < shape.End) Append(x, y);
                }
                if (i + 1 == shapes.Count || shapes[i + 1].Start > shape.End) {
                    Append(shape.End, before?.Sample(shape.End, defaultValue) ?? defaultValue);
                }
            }
            CopyUntil(long.MaxValue);
            return result;

            void CopyUntil(long stop) {
                if (before == null) return;
                while (original < before.xs.Count && before.xs[original] < stop) {
                    AppendOutside(before.xs[original], before.ys[original]);
                    original++;
                }
            }

            // 新边界不能把原有首尾之外的空白区连成斜线。
            void AppendOutside(int x, int y) {
                if (before != null && result.xs.Count > 0 && (long)x - result.xs[^1] > 1) {
                    int last = result.xs[^1];
                    if (original == 0 && y != defaultValue) Append(x - 1, defaultValue);
                    else if (original == before.xs.Count && result.ys[^1] != defaultValue) Append(last + 1, defaultValue);
                    else if (original > 0 && original < before.xs.Count
                            && (last != before.xs[original - 1] || x != before.xs[original])) {
                        PreserveRamp(last, x, y);
                    }
                }
                Append(x, y);
            }

            // 截断斜线时，新边界只能存整数。若重新插值会改变区间外的采样，就补回必要的锚点。
            void PreserveRamp(int start, int end, int endValue) {
                int startValue = result.ys[^1];
                if (startValue == endValue) return;
                int x0 = before!.xs[original - 1], x1 = before.xs[original];
                int y0 = before.ys[original - 1], y1 = before.ys[original];
                double Source(int tick) => MusicMath.Linear(x0, x1, y0, y1, tick);
                if (Source(start) == startValue && Source(end) == endValue) return;
                bool changed = false;
                var line = new PitchLineBuilder(.49);
                line.Add(start, startValue);
                bool sparse = (long)end - start > 8 * Math.Abs((long)endValue - startValue);
                for (int tick = start + 1; tick < end; tick++) {
                    int value = (int)Math.Round(Source(tick));
                    Check(tick, value);
                    if (!sparse) continue;
                    // 长缓坡上的取整值单调。每段相同值只需检查首尾，不逐 tick 扫描空白小节。
                    int lo = tick, hi = end;
                    while ((long)hi - lo > 1) {
                        int mid = (int)(lo + ((long)hi - lo) / 2);
                        if (Math.Round(Source(mid)) == value) lo = mid;
                        else hi = mid;
                    }
                    if (lo > tick) Check(lo, value);
                    tick = lo;
                }
                if (!changed) return;
                line.Add(end, endValue);
                foreach (var (x, value) in line.Finish())
                    if (x > start && x < end) Append(x, value);

                void Check(int tick, int value) {
                    changed |= Math.Round(MusicMath.Linear(start, end, startValue, endValue, tick)) != value;
                    line.Add(tick, value);
                }
            }

            void Append(int x, int y) {
                if (result.xs.Count > 0 && result.xs[^1] == x) {
                    result.ys[^1] = y;
                    return;
                }
                result.xs.Add(x);
                result.ys.Add(y);
            }
        }

        internal sealed class ReplaceExpressionCurveCommand : ExpCommand {
            readonly UCurve? before;
            readonly UCurve after;
            public int? EditStartTick { get; }
            public ReplaceExpressionCurveCommand(UVoicePart part, UCurve? before, UCurve after, int? startTick) : base(part) {
                this.before = before?.Clone();
                this.after = after;
                Key = after.abbr;
                EditStartTick = startTick;
            }
            public override ValidateOptions ValidateOptions => new() { Part = Part, SkipTiming = true, SkipPhonemizer = true, SkipPhoneme = true };
            public override string ToString() => "Set expression curve " + Key;
            public override void Execute() => Replace(after);
            public override void Unexecute() => Replace(before);
            void Replace(UCurve? next) {
                // 手机版把渲染缓存放在同一个对象里。只替换可编辑锚点，撤销时也保留实时音高。
                var current = Part.curves.Find(c => c.abbr == after.abbr);
                if (current == null) {
                    if (next != null) Part.curves.Add(next.Clone());
                } else if (next == null && current.realXs.Count == 0) {
                    Part.curves.Remove(current);
                } else {
                    current.xs = next == null ? [] : [.. next.xs];
                    current.ys = next == null ? [] : [.. next.ys];
                }
            }
        }
    }
}
