using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>
    /// 调教类工具：颤音、表情参数、音高曲线、音素时间。
    /// 所有工具都必须在 UI 线程调用（内部通过 DocManager 提交命令）。
    /// 没有选中音符时默认作用于整个片段，这是「对乐句整体调参」的自然行为。
    /// </summary>
    internal static class TuningToolSupport {
        public const int MaxPitchCents = 1200;
        public const int MinVibratoPeriod = 60;
        public const int MaxVibratoPeriod = 300;
        public const int MaxVibratoDepth = 120;

        /// <summary>
        /// 解析表情参数缩写，返回轨道/工程上注册的描述符。
        /// 支持工程自带的 vel/vol/atk/dec/bre/norm/clr/eng，也接受工程里自建的参数。
        /// </summary>
        public static UExpressionDescriptor RequireDescriptor(
                UProject project, UTrack track, string abbr) {
            string key = abbr.Trim().ToLowerInvariant();
            if (key.Length == 0) {
                throw new AssistantToolException("表情参数缩写不能为空");
            }
            if (track.TryGetExpDescriptor(project, key, out var descriptor) && descriptor != null) {
                return descriptor;
            }
            var available = project.expressions.Keys
                .Concat(track.TrackExpressions.Select(item => item.abbr))
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct()
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray();
            throw new AssistantToolException(
                $"未知表情参数：{abbr}（可用：{string.Join(", ", available)}）");
        }

        /// <summary>按描述符校验取值：选项型检查索引，数值型检查区间。</summary>
        public static float RequireExpressionValue(UExpressionDescriptor descriptor, double value) {
            ToolArgs.RequireFinite(value, $"表情参数 {descriptor.abbr}");
            if (descriptor.type == UExpressionType.Options) {
                int options = descriptor.options?.Length ?? 0;
                if (options == 0) {
                    throw new AssistantToolException(
                        $"表情参数 {descriptor.abbr} 当前没有可选项（需要先加载音源音色）");
                }
                int index = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                if (index < 0 || index >= options) {
                    throw new AssistantToolException(
                        $"表情参数 {descriptor.abbr} 是选项型，取值范围 0..{options - 1}（收到 {value}）");
                }
                return index;
            }
            if (value < descriptor.min || value > descriptor.max) {
                throw new AssistantToolException(
                    $"表情参数 {descriptor.abbr} 必须在 {ToolArgs.Format(descriptor.min)} 到 "
                    + $"{ToolArgs.Format(descriptor.max)} 之间（收到 {ToolArgs.Format(value)}）");
            }
            return (float)value;
        }

        public static PitchPointShape ParseShape(string? text) {
            if (string.IsNullOrWhiteSpace(text)) {
                return PitchPointShape.io;
            }
            switch (text.Trim().ToLowerInvariant()) {
                case "io": return PitchPointShape.io;
                case "l": return PitchPointShape.l;
                case "i": return PitchPointShape.i;
                case "o": return PitchPointShape.o;
                case "sp": return PitchPointShape.sp;
                default:
                    throw new AssistantToolException(
                        $"未知的曲线形状：{text}（可用 io/l/i/o/sp）");
            }
        }
    }

    /// <summary>设置颤音参数。</summary>
    internal sealed class SetVibratoTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "length": {
      "type": "number",
      "minimum": 0,
      "maximum": 100,
      "description": "颤音长度，占音符时长的百分比（0 表示关闭）"
    },
    "period": { "type": "number", "minimum": 60, "maximum": 300, "description": "周期（毫秒）" },
    "depth": { "type": "number", "minimum": 0, "maximum": 120, "description": "深度（音分，100 = 半音）" },
    "fadein": { "type": "number", "minimum": 0, "maximum": 100, "description": "淡入，占颤音长度的百分比" },
    "fadeout": { "type": "number", "minimum": 0, "maximum": 100, "description": "淡出，占颤音长度的百分比" },
    "shift": { "type": "number", "minimum": 0, "maximum": 100, "description": "相位偏移（周期百分比）" },
    "drift": { "type": "number", "minimum": -100, "maximum": 100, "description": "整体上下偏移" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_vibrato",
            AssistantToolCategory.Tuning,
            "设置颤音",
            "设置目标音符的颤音参数：长度、周期、深度、淡入淡出、相位与漂移。只改传进来的字段，"
            + "其余保持原样。深度 0..120 音分，周期 60..300 毫秒，长度 0..100%（等价于 0..音符时长）。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            double? length = ReadPercent(arguments, "length");
            double? period = ToolArgs.GetDoubleOrNull(arguments, "period");
            double? depth = ToolArgs.GetDoubleOrNull(arguments, "depth");
            double? fadeIn = ReadPercent(arguments, "fadein");
            double? fadeOut = ReadPercent(arguments, "fadeout");
            double? shift = ReadPercent(arguments, "shift");
            double? drift = ToolArgs.GetDoubleOrNull(arguments, "drift");
            if (period != null) {
                ToolArgs.RequireRange(period.Value, TuningToolSupport.MinVibratoPeriod,
                    TuningToolSupport.MaxVibratoPeriod, "颤音周期 period（毫秒）");
            }
            if (depth != null) {
                ToolArgs.RequireRange(depth.Value, 0, TuningToolSupport.MaxVibratoDepth,
                    "颤音深度 depth（音分）");
            }
            if (drift != null) {
                ToolArgs.RequireRange(drift.Value, -100, 100, "颤音漂移 drift");
            }
            if (length == null && period == null && depth == null && fadeIn == null
                && fadeOut == null && shift == null && drift == null) {
                throw new AssistantToolException("没有给出任何颤音参数");
            }

            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = new List<UCommand>();
                UVibrato? sample = null;
                foreach (var note in notes) {
                    var vibrato = note.vibrato?.Clone() ?? new UVibrato();
                    if (length != null) {
                        vibrato.length = (float)length.Value;
                    }
                    if (period != null) {
                        vibrato.period = (float)period.Value;
                    }
                    if (depth != null) {
                        vibrato.depth = (float)depth.Value;
                    }
                    if (fadeIn != null) {
                        vibrato.@in = (float)fadeIn.Value;
                    }
                    if (fadeOut != null) {
                        vibrato.@out = (float)fadeOut.Value;
                    }
                    if (shift != null) {
                        vibrato.shift = (float)shift.Value;
                    }
                    if (drift != null) {
                        vibrato.drift = (float)drift.Value;
                    }
                    sample ??= vibrato;
                    commands.Add(new SetVibratoCommand(part, note, vibrato));
                }
                sample ??= new UVibrato();
                var first = sample;
                string summary = $"已设置 {notes.Count} 个音符的颤音："
                    + $"长度 {ToolArgs.Format(first.length)}%、"
                    + $"周期 {ToolArgs.Format(first.period)}ms、"
                    + $"深度 {ToolArgs.Format(first.depth)} 音分、"
                    + $"淡入 {ToolArgs.Format(first.@in)}%、淡出 {ToolArgs.Format(first.@out)}%";
                return new ToolBuild(summary, commands);
            });
        }

        static double? ReadPercent(JsonElement arguments, string name) {
            var value = ToolArgs.GetDoubleOrNull(arguments, name);
            if (value != null) {
                ToolArgs.RequireRange(value.Value, 0, 100, $"颤音参数 {name}（百分比）");
            }
            return value;
        }
    }

    /// <summary>关闭颤音。</summary>
    internal sealed class ClearVibratoTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "clear_vibrato",
            AssistantToolCategory.Tuning,
            "关闭颤音",
            "把目标音符的颤音长度清零并恢复默认参数，等价于关掉颤音。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = notes
                    .Select(note => (UCommand)new SetVibratoCommand(part, note, new UVibrato()))
                    .ToList();
                return new ToolBuild($"已关闭 {notes.Count} 个音符的颤音", commands);
            });
        }
    }

    /// <summary>设置音符数值和选项表情（vel/vol/norm/...）。</summary>
    internal class SetNoteExpressionTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "abbr": {
      "type": "string",
      "description": "非曲线参数缩写，如 vel/vol/atk/dec/bre/norm/clr/eng"
    },
    "value": { "type": "number", "description": "数值或选项索引，例如 vel/vol 0..200" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "required": ["abbr", "value"],
  "additionalProperties": false
}
""";

        /// <summary>子类切换标题与说明，行为一致。</summary>
        protected virtual string ToolName => "set_note_expression";

        protected virtual string ToolTitle => "设置音符表情";

        protected virtual string ToolDescription =>
            "给目标音符写入一个数值或选项型表情参数。曲线请用 set_expression_curve；vel/vol 0..200（默认 100），"
            + "选项型参数（clr/eng）用选项索引。没有选中音符时作用于整个片段。";

        public override AssistantToolSpec Spec => new AssistantToolSpec(
            ToolName,
            AssistantToolCategory.Tuning,
            ToolTitle,
            ToolDescription,
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            string abbr = ToolArgs.GetRequiredString(arguments, "abbr", "表情参数缩写");
            double value = ToolArgs.GetRequiredDouble(arguments, "value", "表情参数值");
            return ToolContext.Run(() => {
                var project = scope.Project;
                var track = ToolContext.RequireTrack(scope);
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var descriptor = TuningToolSupport.RequireDescriptor(project, track, abbr);
                if (descriptor.type is not (UExpressionType.Numerical or UExpressionType.Options))
                    throw new AssistantToolException($"{descriptor.abbr.ToUpperInvariant()} 是曲线表情，可以用 set_expression_curve 直接修改。");
                float typed = TuningToolSupport.RequireExpressionValue(descriptor, value);
                var commands = new List<UCommand> {
                    new SetNotesSameExpressionCommand(
                        project, track, part, notes, descriptor.abbr, typed),
                };
                return new ToolBuild(
                    $"已把 {notes.Count} 个音符的 {descriptor.abbr} 设为 {ToolArgs.Format(typed)}",
                    commands);
            });
        }
    }

    /// <summary>对乐句内所有音设置同一个表情参数。</summary>
    internal sealed class SetPhraseExpressionTool : SetNoteExpressionTool {
        protected override string ToolName => "set_phrase_expression";

        protected override string ToolTitle => "整句表情";

        protected override string ToolDescription =>
            "把同一个表情参数值刷到整句（当前选中的音符，或没有选中时的整个片段）。"
            + "适合「这一句都轻一点」「整句 breath 加 30」这类指令。";
    }

    /// <summary>设置音高曲线（滑音 / しゃくり / フォール）。</summary>
    internal sealed class SetPitchCurveTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "points": {
      "type": "array",
      "minItems": 2,
      "description": "控制点；x 用 x_ms（毫秒）或 x_ratio（占音符时长比例）",
      "items": {
        "type": "object",
        "properties": {
          "x_ms": { "type": "number", "minimum": 0, "description": "相对音符起点的毫秒数" },
          "x_ratio": { "type": "number", "minimum": 0, "maximum": 1, "description": "占音符时长的比例" },
          "cents": {
            "type": "number",
            "minimum": -1200,
            "maximum": 1200,
            "description": "相对音高（音分，正数更高）"
          },
          "shape": { "type": "string", "enum": ["io", "l", "i", "o", "sp"] }
        },
        "required": ["cents"],
        "additionalProperties": false
      }
    },
    "preset": {
      "type": "string",
      "enum": ["scoop", "fall", "slide", "flat"],
      "description": "预设：scoop=しゃくり(上滑进入)，fall=フォール(收尾下滑)，slide=滑音，flat=拉直"
    },
    "amount_cents": {
      "type": "number",
      "minimum": -1200,
      "maximum": 1200,
      "description": "预设的幅度（音分），默认 100；正负号被忽略，方向由预设决定"
    },
    "span_ratio": {
      "type": "number",
      "minimum": 0.01,
      "maximum": 1,
      "description": "预设占音符长度的比例，默认 0.2"
    },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_pitch_curve",
            AssistantToolCategory.Tuning,
            "设置音符滑音",
            "只改音符自身的滑音控制点，保留 PITD。要么给 points（相对音分 + 毫秒/比例），"
            + "要么给 preset（scoop しゃくり / fall フォール / slide 滑音 / flat 拉直）。"
            + "曲线按给定值精确生效，不再自动吸附前一个音。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var preset = ToolArgs.GetStringOrNull(arguments, "preset")?.ToLowerInvariant();
            var pointsElement = ToolArgs.GetArrayOrNull(arguments, "points");
            if (preset == null && pointsElement == null) {
                throw new AssistantToolException("请给出 points（控制点）或 preset（预设）");
            }
            if (preset != null && pointsElement != null) {
                throw new AssistantToolException("points 与 preset 只能二选一");
            }
            double amount = Math.Abs(ToolArgs.GetDoubleOrNull(arguments, "amount_cents") ?? 100);
            ToolArgs.RequireRange(amount, 0, TuningToolSupport.MaxPitchCents, "幅度 amount_cents");
            double span = ToolArgs.GetDoubleOrNull(arguments, "span_ratio") ?? 0.2;
            ToolArgs.RequireRange(span, 0.01, 1, "占比 span_ratio");
            var parsedPoints = pointsElement == null ? null : ParsePoints(pointsElement.Value);
            if (preset != null && !IsKnownPreset(preset)) {
                throw new AssistantToolException(
                    $"未知预设：{preset}（可用 scoop/fall/slide/flat）");
            }

            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = new List<UCommand>();
                if (parsedPoints != null && parsedPoints.All(point => point.Xms != null)) {
                    // 控制点全是毫秒坐标：所有音符共用一个曲线。
                    var pitch = BuildPitch(parsedPoints.Select(point =>
                        (point.Xms!.Value, point.Cents, point.Shape)));
                    commands.Add(new SetPitchPointsCommand(part, notes, pitch));
                } else {
                    foreach (var note in notes) {
                        var resolved = parsedPoints != null
                            ? parsedPoints.Select(point => (
                                point.Xms ?? point.XRatio!.Value * note.DurationMs,
                                point.Cents,
                                point.Shape))
                            : BuildPreset(preset!, amount, span, note.DurationMs);
                        var pitch = BuildPitch(resolved);
                        commands.Add(new SetPitchPointsCommand(part, note, pitch));
                    }
                }
                string label = preset != null ? $"预设 {preset}" : $"{parsedPoints!.Count} 个控制点";
                return new ToolBuild($"已重画 {notes.Count} 个音符的音高曲线（{label}）", commands);
            });
        }

        static bool IsKnownPreset(string preset) {
            return preset is "scoop" or "fall" or "slide" or "flat";
        }

        static List<(double? Xms, double? XRatio, double Cents, PitchPointShape Shape)>
                ParsePoints(JsonElement array) {
            var list = new List<(double?, double?, double, PitchPointShape)>();
            foreach (var item in array.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    throw new AssistantToolException("points 里每一项都必须是对象");
                }
                double cents = ToolArgs.RequireRange(
                    ToolArgs.GetRequiredDouble(item, "cents", "相对音分（正数更高）"),
                    -TuningToolSupport.MaxPitchCents, TuningToolSupport.MaxPitchCents,
                    "控制点音分 cents");
                var xms = ToolArgs.GetDoubleOrNull(item, "x_ms");
                var ratio = ToolArgs.GetDoubleOrNull(item, "x_ratio");
                if (xms != null && ratio != null) {
                    throw new AssistantToolException("一个控制点不能同时给 x_ms 与 x_ratio");
                }
                if (xms == null && ratio == null) {
                    throw new AssistantToolException("控制点必须给 x_ms 或 x_ratio");
                }
                if (xms != null) {
                    ToolArgs.RequireRange(xms.Value, 0, 1_000_000, "控制点 x_ms（毫秒）");
                }
                if (ratio != null) {
                    ToolArgs.RequireRange(ratio.Value, 0, 1, "控制点 x_ratio（0..1）");
                }
                var shape = TuningToolSupport.ParseShape(ToolArgs.GetStringOrNull(item, "shape"));
                list.Add((xms, ratio, cents, shape));
            }
            if (list.Count < 2) {
                throw new AssistantToolException("至少需要 2 个控制点");
            }
            return list;
        }

        static List<(double X, double Cents, PitchPointShape Shape)> BuildPreset(
                string preset, double amount, double span, double durationMs) {
            double spanMs = Math.Max(1, durationMs * span);
            switch (preset) {
                case "scoop":
                    return new List<(double, double, PitchPointShape)> {
                        (0, -amount, PitchPointShape.io),
                        (spanMs, 0, PitchPointShape.io),
                    };
                case "fall":
                    return new List<(double, double, PitchPointShape)> {
                        (0, 0, PitchPointShape.io),
                        (Math.Max(1, durationMs - spanMs), 0, PitchPointShape.io),
                        (durationMs, -amount, PitchPointShape.io),
                    };
                case "slide":
                    return new List<(double, double, PitchPointShape)> {
                        (0, 0, PitchPointShape.io),
                        (spanMs, 0, PitchPointShape.io),
                    };
                case "flat":
                    return new List<(double, double, PitchPointShape)> {
                        (0, 0, PitchPointShape.l),
                        (Math.Max(1, durationMs), 0, PitchPointShape.l),
                    };
                default:
                    throw new AssistantToolException($"未知预设：{preset}");
            }
        }

        static UPitch BuildPitch(IEnumerable<(double X, double Cents, PitchPointShape Shape)> points) {
            var pitch = new UPitch { snapFirst = false };
            foreach (var point in points.OrderBy(point => point.X)) {
                pitch.AddPoint(new PitchPoint(
                    (float)point.X, (float)(point.Cents / 10.0), point.Shape));
            }
            return pitch;
        }
    }

    /// <summary>还原默认音高曲线。</summary>
    internal sealed class ResetPitchTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "reset_pitch",
            AssistantToolCategory.Tuning,
            "重置音高曲线",
            "把目标音符的音高曲线恢复成工程默认的滑音（清掉所有手工控制点）。"
            + "想要完全拉直，请用 set_pitch_curve 的 flat 预设。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = notes
                    .Select(note => (UCommand)new ResetPitchPointsCommand(part, note))
                    .ToList();
                return new ToolBuild($"已重置 {notes.Count} 个音符的音高曲线", commands);
            });
        }
    }

    /// <summary>调整音素时间（偏移、先行、重叠、起音、收音、别名）。</summary>
    internal sealed class SetPhonemeTimingTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "index": {
      "type": "integer",
      "minimum": -1,
      "description": "音素序号，省略时为 0（第一个音素）；-1 表示该音符的所有音素"
    },
    "offset_ticks": { "type": "integer", "description": "音素位置偏移（tick）" },
    "preutter_ms": { "type": "number", "description": "先行发声增量（毫秒）" },
    "overlap_ms": { "type": "number", "description": "重叠增量（毫秒）" },
    "attack_ms": { "type": "number", "description": "起音淡入增量（毫秒）" },
    "release_ms": { "type": "number", "description": "收音淡出增量（毫秒）" },
    "phoneme_alias": { "type": "string", "description": "改写音素别名（音源里的发音）" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_phoneme_timing",
            AssistantToolCategory.Tuning,
            "调整音素时间",
            "调整目标音符里某个音素的偏移/先行/重叠/起音/收音，或改写音素别名。"
            + "index 省略时作用于第一个音素，-1 表示所有音素。音符必须已经完成音素化。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            int index = ToolArgs.GetIntOrNull(arguments, "index") ?? 0;
            var offset = ToolArgs.GetIntOrNull(arguments, "offset_ticks");
            var preutter = ToolArgs.GetDoubleOrNull(arguments, "preutter_ms");
            var overlap = ToolArgs.GetDoubleOrNull(arguments, "overlap_ms");
            var attack = ToolArgs.GetDoubleOrNull(arguments, "attack_ms");
            var release = ToolArgs.GetDoubleOrNull(arguments, "release_ms");
            string? alias = ToolArgs.GetStringOrNull(arguments, "phoneme_alias");
            if (offset == null && preutter == null && overlap == null && attack == null
                && release == null && string.IsNullOrWhiteSpace(alias)) {
                throw new AssistantToolException("没有给出任何音素时间参数");
            }
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = new List<UCommand>();
                foreach (var note in notes) {
                    foreach (int phonemeIndex in PhonemeIndexes(part, note, index)) {
                        var phoneme = FindPhoneme(part, note, phonemeIndex);
                        if (offset != null) {
                            commands.Add(new PhonemeOffsetCommand(part, note, phonemeIndex, offset.Value));
                        }
                        if (preutter != null) {
                            commands.Add(new PhonemePreutterCommand(
                                part, note, phonemeIndex, phoneme, (float)preutter.Value));
                        }
                        if (overlap != null) {
                            commands.Add(new PhonemeOverlapCommand(
                                part, note, phonemeIndex, phoneme, (float)overlap.Value));
                        }
                        if (attack != null) {
                            commands.Add(new PhonemeAttackTimeCommand(
                                part, note, phonemeIndex, phoneme, (float)attack.Value));
                        }
                        if (release != null) {
                            commands.Add(new PhonemeReleaseTimeCommand(
                                part, note, phonemeIndex, phoneme, (float)release.Value));
                        }
                        if (!string.IsNullOrWhiteSpace(alias)) {
                            commands.Add(new ChangePhonemeAliasCommand(
                                part, note, phonemeIndex, alias));
                        }
                    }
                }
                return new ToolBuild($"已调整 {notes.Count} 个音符的音素时间", commands);
            });
        }

        static IEnumerable<int> PhonemeIndexes(UVoicePart part, UNote note, int index) {
            var phonemes = part.phonemes.Where(item => item.Parent == note).ToList();
            if (phonemes.Count == 0) {
                throw new AssistantToolException(
                    $"音符「{note.lyric}」还没有音素化结果，请稍后重试（或确认该轨道已挂载音源）");
            }
            if (index < 0) {
                return phonemes.Select(item => item.index).Distinct().OrderBy(item => item).ToList();
            }
            if (phonemes.All(item => item.index != index)) {
                throw new AssistantToolException(
                    $"音符「{note.lyric}」没有第 {index} 个音素（共 {phonemes.Count} 个）");
            }
            return new[] { index };
        }

        static UPhoneme FindPhoneme(UVoicePart part, UNote note, int index) {
            var phoneme = part.phonemes.FirstOrDefault(
                item => item.Parent == note && item.index == index);
            if (phoneme == null) {
                throw new AssistantToolException($"音符「{note.lyric}」缺少第 {index} 个音素");
            }
            return phoneme;
        }
    }

    /// <summary>清空音素时间调整。</summary>
    internal sealed class ClearPhonemeTimingTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "clear_phoneme_timing",
            AssistantToolCategory.Tuning,
            "清空音素时间调整",
            "把目标音符的音素偏移/先行/重叠/起音/收音全部恢复为音源默认值。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                var commands = notes
                    .Select(note => (UCommand)new ClearPhonemeTimingCommand(part, note))
                    .ToList();
                return new ToolBuild($"已清空 {notes.Count} 个音符的音素时间调整", commands);
            });
        }
    }
}
