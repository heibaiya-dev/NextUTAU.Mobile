using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>先在 UI 线程取快照，再在后台算出一次提交动作。预览不会写入。</summary>
    internal abstract class PitchToolBase : AssistantToolBase {
        protected abstract EditorCalculation PrepareCore(JsonElement arguments);

        internal EditorCalculation Prepare(JsonElement arguments) {
            if (arguments.ValueKind != JsonValueKind.Object) throw new AssistantToolException("请传入一个 JSON 参数对象。");
            // 严格拒绝拼错的选区、叠加模式或 dry_run，不能把模型的笔误变成实写。
            var properties = Spec.Parameters.GetProperty("properties");
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (var field in arguments.EnumerateObject()) {
                if (field.Name is not ("part" or "track" or "all" or "note_indices")
                        && !properties.TryGetProperty(field.Name, out _))
                    throw new AssistantToolException($"{Spec.Name} 不支持参数 {field.Name}，请按工具声明重试。");
                if (field.Value.ValueKind == JsonValueKind.Null || !seen.Add(field.Name))
                    throw new AssistantToolException($"参数 {field.Name} 不能为 null 或重复出现。");
            }
            return PrepareCore(arguments);
        }

        protected sealed override AssistantToolResult InvokeCore(JsonElement arguments) {
            try { return Prepare(arguments)(default)(); }
            catch (ArgumentException error) { return AssistantToolResult.Failure(error.Message); }
        }
    }

    /// <summary>按音符分别绘制，或明确给出一个片段内时间区间。两者互斥。</summary>
    internal sealed class PitchRange {
        internal readonly PitchEditSnapshot Snapshot;
        internal readonly record struct Interval(int Start, int End, int? NoteIndex = null);
        internal readonly Interval[] Intervals;
        internal readonly UVoicePart Part;

        internal PitchRange(JsonElement args, bool readOnly = false, (int Start, int End)? absolute = null) {
            var scope = ToolContext.Resolve(args, requirePart: true);
            Part = ToolContext.RequirePart(scope);
            int? start = ToolContext.ReadIndex(args, "start_tick"), end = ToolContext.ReadIndex(args, "end_tick");
            if (absolute != null && (start != null || end != null))
                throw new AssistantToolException("绝对 tick 点已定义区间，不能再给 start_tick 和 end_tick。");
            if (absolute is { } span) (start, end) = span;
            if (start != null || end != null) {
                if (ToolArgs.GetBool(args, "all", false) || ToolArgs.Has(args, "note_indices"))
                    throw new AssistantToolException("时间区间不能与 all 或 note_indices 同用。");
                if (start is not int from || end is not int to || to <= from || to > Part.Duration)
                    throw new AssistantToolException($"片段内范围须为 0 ≤ start_tick < end_tick ≤ {Part.Duration}。");
                if (to - from > PitchEditSnapshot.MaxTicks)
                    throw new AssistantToolException($"单次最多处理 {PitchEditSnapshot.MaxTicks} tick，请分段。");
                Intervals = [new Interval(from, to)];
                Snapshot = new PitchEditSnapshot(scope.Project, Part, null, readOnly, (from, to));
            } else {
                var notes = ToolContext.Targets(scope, args, allByDefault: false);
                Snapshot = new PitchEditSnapshot(scope.Project, Part, notes, readOnly);
                List<Interval> intervals = [];
                for (int i = 0; i < Snapshot.Notes.Length; i++) {
                    var note = Snapshot.Notes[i];
                    if (!note.Selected) continue;
                    if (note.Start < 0 || note.End <= note.Start || note.End > Snapshot.Duration)
                        throw new AssistantToolException("目标音符超出片段，请改用明确的 tick 区间。");
                    if (note.Overlaps && !readOnly)
                        throw new AssistantToolException("目标音符重叠，共用同一条 PITD。请明确指定 start_tick 和 end_tick。");
                    intervals.Add(new Interval(note.Start, note.End, i));
                }
                Intervals = [.. intervals];
            }
        }
    }

    internal sealed class DrawPitchCurveTool : PitchToolBase {
        public const string Name = "draw_pitch_curve";
        public override AssistantToolSpec Spec { get; } = new(Name, AssistantToolCategory.Tuning,
            "绘制音高线", "直接画可编辑的 PITD 音分线。用递增的 {t,cents} 点（从 0 到 1）逐音符套用到选区、note_indices 或 all，或在指定 tick 区间画一次。"
            + "也可仅用 {tick,cents} 绝对点，从首点画到末点（含），不再传范围。保留范围外曲线。mode=add 在原线上叠加。",
            """
            {"type":"object","properties":{
              "points":{"type":"array","minItems":2,"maxItems":256,"items":{"type":"object","properties":{
                "t":{"type":"number","minimum":0,"maximum":1},"tick":{"type":"integer","minimum":0},"cents":{"type":"number"}
              },"required":["cents"],"additionalProperties":false}},
              "interpolation":{"type":"string","enum":["linear","smooth"],"default":"linear"},
              "mode":{"type":"string","enum":["replace","add"],"default":"replace"},
              "start_tick":{"type":"integer","minimum":0,"description":"片段内起点（含），与 end_tick 配对"},
              "end_tick":{"type":"integer","minimum":1,"description":"片段内终点（不含）"},
              "dry_run":{"type":"boolean","default":false}
            },"required":["points"],"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
            var points = ToolArgs.GetRequiredArray(arguments, "points", "控制点");
            if (points.GetArrayLength() is < 2 or > 256) throw new AssistantToolException("请提供 2–256 个控制点。");
            bool absolute = ToolArgs.Has(points[0], "tick");
            var knots = new PitchKnot[points.GetArrayLength()];
            int i = 0;
            foreach (var point in points.EnumerateArray()) {
                if (point.ValueKind != JsonValueKind.Object || point.EnumerateObject().Count() != 2
                        || !ToolArgs.Has(point, absolute ? "tick" : "t"))
                    throw new AssistantToolException($"points[{i}] 需要 {(absolute ? "tick" : "t")} 和 cents，不能混用坐标。");
                double x = absolute ? ToolContext.ReadIndex(point, "tick")!.Value
                    : ToolArgs.RequireRange(ToolArgs.GetRequiredDouble(point, "t", "位置"), 0, 1, "t");
                if (i > 0 && x <= knots[i - 1].X) throw new AssistantToolException("控制点位置须严格递增。");
                double cents = ToolArgs.RequireFinite(ToolArgs.GetRequiredDouble(point, "cents", "音分"), "cents");
                knots[i++] = new PitchKnot(x, cents);
            }
            if (!absolute && (knots[0].X != 0 || knots[^1].X != 1))
                throw new AssistantToolException("相对位置 t 必须从 0 开始、到 1 结束。");
            if (absolute && knots[^1].X >= int.MaxValue) throw new AssistantToolException("最后一个控制点超出片段。");
            var range = new PitchRange(arguments, absolute: absolute ? ((int)knots[0].X, (int)knots[^1].X + 1) : null);
            bool smooth = ToolArgs.GetStringOrNull(arguments, "interpolation") switch {
                null or "linear" => false, "smooth" => true,
                _ => throw new AssistantToolException("interpolation 须为 linear 或 smooth。"),
            };
            var edit = new PitchStroke(range, arguments, knots, absolute, smooth);
            return edit.Calculate;
        }
    }

    internal sealed class ApplyPitchFormulaTool : PitchToolBase {
        public const string Name = "apply_pitch_formula";
        public override AssistantToolSpec Spec { get; } = new(Name, AssistantToolCategory.Tuning,
            "公式调音", "用数学公式生成或修改 PITD（音分）。选区、note_indices、all 按每个音符重置 t，或用片段内 [start_tick,end_tick) 连续计算。"
            + "默认返回新的音分值，例 p*1.4 放大原线，p+32*sin(tau*5.5*s)*smoothstep(0.45,0.75,t) 加尾颤。mode=add 仅返回增量。错误不会部分写入。",
            """
            {"type":"object","properties":{
              "formula":{"type":"string","minLength":1,"maxLength":512,"description":"t=进度0..1，s/ms=已过秒/毫秒，duration=区间秒数，tick=片段内位置，p=原PITD，base=默认值。i=本次区间序号(0起)，n=区间数，tone=含微调的MIDI音高(限音符)。支持 pi tau e、+ - * / % ^、sin cos abs sqrt exp log round floor ceil min max pow clamp(x,lo,hi) lerp(a,b,t) smoothstep(a,b,x)"},
              "mode":{"type":"string","enum":["replace","add"],"default":"replace"},
              "start_tick":{"type":"integer","minimum":0},"end_tick":{"type":"integer","minimum":1},
              "dry_run":{"type":"boolean","default":false}
            },"required":["formula"],"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
            var formula = new PitchFormula(ToolArgs.GetRequiredString(arguments, "formula", "音高公式"));
            var edit = new PitchStroke(new PitchRange(arguments), arguments, formula: formula);
            return edit.Calculate;
        }
    }

    internal readonly record struct PitchKnot(double X, double Cents);

    /// <summary>逐区间计算，所有控制点和公式结果都通过范围校验后，才构造一个替换命令。</summary>
    internal sealed class PitchStroke {
        readonly PitchRange target;
        readonly bool preview, add, absolute, smooth;
        readonly PitchKnot[]? knots;
        readonly PitchFormula? formula;

        internal PitchStroke(PitchRange target, JsonElement args, PitchKnot[]? knots = null,
                bool absolute = false, bool smooth = false, PitchFormula? formula = null) {
            this.target = target;
            this.knots = knots;
            this.absolute = absolute;
            this.smooth = smooth;
            this.formula = formula;
            preview = ToolArgs.GetBool(args, "dry_run", false);
            add = ToolArgs.GetStringOrNull(args, "mode") switch {
                null or "replace" => false, "add" => true,
                _ => throw new AssistantToolException("mode 须为 replace 或 add。"),
            };
        }

        internal Func<AssistantToolResult> Calculate(CancellationToken token) {
            var data = target.Snapshot;
            List<ExpressionCurveShape> shapes = [];
            int min = int.MaxValue, max = int.MinValue, pointCount = 0;
            for (int i = 0; i < target.Intervals.Length; i++) {
                token.ThrowIfCancellationRequested();
                var (start, end, noteIndex) = target.Intervals[i];
                double? tone = noteIndex.HasValue ? data.Notes[noteIndex.Value].Tone : null;
                var points = Draw(start, end, i, tone, token, ref min, ref max);
                if (points == null) continue;
                pointCount += points.Count;
                shapes.Add(new ExpressionCurveShape(start, end, points));
            }
            token.ThrowIfCancellationRequested();
            var curve = shapes.Count == 0 ? null
                : ExpressionCurveEdit.OverlayShapes(data.Descriptor, data.Original, shapes, data.Baseline);
            token.ThrowIfCancellationRequested();
            SmartPitchPreview? plot = null;
            if (curve != null) {
                var first = shapes[0];
                int? index = Array.Find(target.Intervals, span => span.Start == first.Start).NoteIndex;
                plot = data.ToolPreview(curve, first.Start, first.End, index ?? -1, preview);
            }
            string summary = shapes.Count == 0 ? "目标音高线与原曲线一致，未写入。"
                : $"{(preview ? "预览（未写入）" : "已绘制")} {shapes.Count} 个区间，PITD 为 {min} 至 {max} 音分，共 {pointCount} 个控制点。";
            string detail = JsonSerializer.Serialize(new {
                part = data.PartIndex, dry_run = preview, written = !preview && curve != null, playback_hint = data.PlaybackHint.ToString(),
                intervals = target.Intervals.Length, changed_intervals = shapes.Count, points = pointCount,
                start_tick = target.Intervals[0].Start, end_tick = target.Intervals[^1].End,
                min_cents = min, max_cents = max, mode = add ? "add" : "replace",
            }, ProjectToolSupport.JsonOptions);
            return () => {
                if ((preview || curve == null) && !data.IsCurrent(writable: false)) return PitchEditSnapshot.Stale();
                var result = preview || curve == null ? AssistantToolResult.Success(summary + data.PlaybackNotice) : data.Commit(curve, shapes, summary);
                return result.Ok ? result with { Detail = detail, PitchPreview = plot } : result;
            };
        }

        IReadOnlyList<(int X, int Y)>? Draw(int start, int end, int index, double? tone, CancellationToken token,
                ref int min, ref int max) {
            var data = target.Snapshot;
            int last = end - 1;
            double startMs = data.AtMs(start), duration = (data.AtMs(end) - startMs) / 1000;
            int[]? ticks = null;
            if (knots != null) {
                ticks = new int[knots.Length];
                for (int i = 0; i < ticks.Length; ++i) {
                    ticks[i] = absolute ? (int)knots[i].X
                        : start + (int)Math.Round(knots[i].X * (last - start), MidpointRounding.AwayFromZero);
                    if (i > 0 && ticks[i] <= ticks[i - 1])
                        throw new AssistantToolException($"区间 [{start},{end}) 太短，控制点在 tick {ticks[i]} 重合，请减少点数。");
                }
            }

            // 线性替换直接保留用户给出的锚点。其余方式检查每个 tick，包括短峰、断点和公式奇点。
            bool linear = knots != null && !smooth && !add;
            var line = new PitchLineBuilder(.49);
            var reader = data.ReadFrom(start);
            bool changed = false;
            int segment = 0;
            for (int tick = start; tick < end; tick++) {
                if ((tick & 255) == 0) token.ThrowIfCancellationRequested();
                int previous = reader.Sample(tick);
                double value;
                bool anchor = false;
                if (formula != null) {
                    double t = last == start ? 0 : (tick - start) / (double)(last - start);
                    value = formula.Evaluate(new PitchSample(t, (data.AtMs(tick) - startMs) / 1000,
                        duration, tick, previous, data.Baseline, index, target.Intervals.Length, tone));
                } else {
                    if (tick > ticks![segment + 1]) segment++;
                    int x0 = ticks[segment], x1 = ticks[segment + 1];
                    anchor = tick == x0 || tick == x1;
                    double ratio = (tick - x0) / (double)(x1 - x0);
                    if (smooth) ratio = ratio * ratio * (3 - 2 * ratio);
                    double y0 = knots![segment].Cents, y1 = knots[segment + 1].Cents;
                    if (linear) {
                        y0 = Round(y0, x0);
                        y1 = Round(y1, x1);
                    }
                    value = linear ? MusicMath.Linear(x0, x1, y0, y1, tick) :
                        tick == x0 ? y0 : tick == x1 ? y1 : y0 + (y1 - y0) * ratio;
                }
                if (add) value += previous;
                int cents = linear ? (int)Math.Round(value) : Round(value, tick);
                changed |= cents != previous;
                min = Math.Min(min, cents);
                max = Math.Max(max, cents);
                if (!linear || anchor) line.Add(tick, cents, anchor);
            }
            return changed ? line.Finish() : null;

            int Round(double value, int tick) {
                if (!double.IsFinite(value) || value < data.Min || value > data.Max)
                    throw new AssistantToolException($"tick {tick} 的 PITD 超出 {data.Min} 至 {data.Max} 音分，请减小幅度或用 clamp 限幅。未写入。");
                return (int)Math.Round(value, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>只读抽查选区、音符或指定 tick 段。最多返回 12 段的样本，避免整条曲线进入对话。</summary>
    internal sealed class InspectPitchCurveTool : PitchToolBase {
        public const string Name = "inspect_pitch_curve";
        public override AssistantToolSpec Spec { get; } = new(Name, AssistantToolCategory.Tuning,
            "查看音高线", "只读检查 PITD 偏移（音分，不含音符滑音和颤音）。按选区、note_indices、all 或片段内 [start_tick,end_tick) 查询。"
            + "返回全范围极值、已有曲线区间数、前 12 个区间的 [tick,音分] 样本，供画线前检查及写入后复核。",
            """
            {"type":"object","properties":{
              "start_tick":{"type":"integer","minimum":0},"end_tick":{"type":"integer","minimum":1},
              "samples":{"type":"integer","minimum":2,"maximum":32,"default":9}
            },"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
            var range = new PitchRange(arguments, readOnly: true);
            var data = range.Snapshot;
            int count = ToolArgs.RequireIntRange(ToolContext.ReadIndex(arguments, "samples") ?? 9, 2, 32, "samples");
            return token => {
                int min = int.MaxValue, max = int.MinValue, authored = 0;
                List<object> examples = [];
                foreach (var (start, end, noteIndex) in range.Intervals) {
                    token.ThrowIfCancellationRequested();
                    int lo = int.MaxValue, hi = int.MinValue;
                    var reader = data.ReadFrom(start);
                    for (int tick = start; tick < end; tick++) {
                        if ((tick & 255) == 0) token.ThrowIfCancellationRequested();
                        int cents = reader.Sample(tick);
                        lo = Math.Min(lo, cents);
                        hi = Math.Max(hi, cents);
                    }
                    min = Math.Min(min, lo);
                    max = Math.Max(max, hi);
                    if (lo != data.Baseline || hi != data.Baseline) authored++;
                    if (examples.Count >= 12) continue;
                    int n = Math.Min(count, end - start);
                    List<int[]> samples = [];
                    for (int i = 0; i < n; i++) {
                        int tick = start + i * (end - start - 1) / Math.Max(1, n - 1);
                        samples.Add([tick, data.Sample(tick)]);
                    }
                    PitchEditSnapshot.Note? note = noteIndex.HasValue ? data.Notes[noteIndex.Value] : null;
                    examples.Add(new { note_index = noteIndex, tone = note?.Tone, vibrato = note?.Vibrato,
                        start_tick = start, end_tick = end, duration_ms = Math.Round(data.AtMs(end) - data.AtMs(start), 2),
                        min_cents = lo, max_cents = hi, samples });
                }
                var first = range.Intervals[0];
                var plot = data.ToolPreview(data.Original, first.Start, first.End, first.NoteIndex ?? -1, false);
                var result = AssistantToolResult.Success(
                    $"检查了 {range.Intervals.Length} 个区间，{authored} 个有音高偏移，PITD 为 {min} 至 {max} 音分。" + data.PlaybackNotice,
                    JsonSerializer.Serialize(new {
                        part = data.PartIndex, intervals = range.Intervals.Length, non_default_intervals = authored, playback_hint = data.PlaybackHint.ToString(),
                        baseline_cents = data.Baseline, min_cents = min, max_cents = max,
                        allowed_cents = new[] { data.Min, data.Max }, examples, omitted_intervals = range.Intervals.Length - examples.Count,
                    }, ProjectToolSupport.JsonOptions)) with { PitchPreview = plot };
                return () => {
                    if (!data.IsCurrent(writable: false)) return PitchEditSnapshot.Stale();
                    var notes = range.Intervals[0].NoteIndex.HasValue
                        ? data.Notes.Where(n => n.Selected).Select(n => n.Source)
                        : data.Notes.Where(n => n.Start < range.Intervals[0].End && n.End > range.Intervals[0].Start).Select(n => n.Source);
                    AssistantPartActivityCapture.Current?.Read(range.Part, notes, range.Intervals[0].Start);
                    return result;
                };
            };
        }
    }
}
