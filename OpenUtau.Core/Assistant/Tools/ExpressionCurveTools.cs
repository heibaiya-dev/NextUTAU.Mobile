using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.DiffSinger;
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

        /// <summary>Replace independent curve intervals with authored shapes while preserving everything outside.</summary>
        public static UCurve OverlayShapes(UExpressionDescriptor desc, UCurve? before,
                IReadOnlyList<ExpressionCurveShape> shapes, int defaultValue) {
            AssistantPartActivityCapture.Current?.CurveShapes(shapes);
            var points = new SortedDictionary<int, int>();
            var authored = new HashSet<int>();
            if (before != null) for (int i = 0; i < before.xs.Count; i++) points[before.xs[i]] = before.ys[i];
            foreach (var shape in shapes) {
                int start = shape.Start, end = shape.End;
                if (end <= start || shape.Points.Count == 0) continue;
                int left = start - 1;
                foreach (int x in points.Keys.Where(x => x >= start && x < end).ToArray()) points.Remove(x);
                // Do not let the next adjacent shape's left anchor erase the previous note's release.
                if (!authored.Contains(left)) points[left] = before?.Sample(left, defaultValue) ?? defaultValue;
                foreach (var (x, y) in shape.Points) {
                    if (x >= start && x < end) {
                        points[x] = y;
                        authored.Add(x);
                    }
                }
                points[end] = before?.Sample(end, defaultValue) ?? defaultValue;
                if (before != null) {
                    PreserveDefaultGap(left, left - 1, isLeft: true);
                    if (end < int.MaxValue) PreserveDefaultGap(end, end + 1, isLeft: false);
                }
            }
            return new UCurve(desc) { xs = [.. points.Keys], ys = [.. points.Values] };

            void PreserveDefaultGap(int boundary, int marker, bool isLeft) {
                // A new boundary point must not bridge an erased gap or interpolate beyond
                // the previous first/last point (those ticks used to use the track default).
                int index = before!.xs.BinarySearch(boundary);
                if (index >= 0) return;
                index = ~index;
                int count = before.xs.Count;
                if ((isLeft ? index == 0 : index == count) || points.ContainsKey(marker)
                        || shapes.Any(shape => shape.Start <= marker && marker < shape.End)) return;
                if (index == 0 || index == count) points.TryAdd(marker, defaultValue);
            }
        }

        sealed class ReplaceExpressionCurveCommand : ExpCommand {
            readonly UCurve? before;
            readonly UCurve after;
            public int? EditStartTick { get; }
            public ReplaceExpressionCurveCommand(UVoicePart part, UCurve? before, UCurve after, int? startTick) : base(part) {
                this.before = before;
                this.after = after;
                Key = after.abbr;
                EditStartTick = startTick;
            }
            public override ValidateOptions ValidateOptions => new() { Part = Part, SkipTiming = true, SkipPhonemizer = true, SkipPhoneme = true };
            public override string ToString() => "Set expression curve " + Key;
            public override void Execute() => Replace(after);
            public override void Unexecute() => Replace(before);
            void Replace(UCurve? next) {
                var index = Part.curves.FindIndex(c => c.abbr == after.abbr);
                if (index >= 0) {
                    if (next != null) Part.curves[index] = next;
                    else Part.curves.RemoveAt(index);
                } else if (next != null) Part.curves.Add(next);
            }
        }
    }
}
