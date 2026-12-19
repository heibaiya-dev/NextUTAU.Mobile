using System;
using System.Text.Json;
using OpenUtau.Core.Editing;

namespace OpenUtau.Core.Assistant.Tools {
    internal sealed class SmartPitchTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("generate_smart_pitch", AssistantToolCategory.Tuning,
            "智能音高线", "根据音符生成可编辑的 PITD 曲线（不是从音频提取）。与钢琴卷帘里的智能音高线使用同一算法。"
            + "默认保留已有 PITD；仅在用户明确允许时传 replace_existing。可选指定音符索引、选区或明确指定 all=true，不必打开钢琴卷帘。一次撤销。",
            """
            {"type":"object","properties":{
              "expression":{"type":"integer","minimum":0,"maximum":100,"default":24},
              "vibrato_1":{"type":"integer","minimum":-100,"maximum":100,"default":36},
              "vibrato_2":{"type":"integer","minimum":-100,"maximum":100,"default":48},
              "transition":{"type":"integer","minimum":-100,"maximum":100,"default":-2},
              "seed":{"type":"integer","minimum":0,"maximum":2147483647,"description":"省略则随机生成，结果会返回实际种子；相同音符、设置和种子生成相同曲线"},
              "pitch_correction":{"type":"boolean","default":true,"description":"减小长音中段的自由漂移"},
              "replace_existing":{"type":"boolean","default":false},
              "dry_run":{"type":"boolean","default":false,"description":"只计算和报告，不写入"}
            },"additionalProperties":false}
            """);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            int Read(string key, int fallback, int min, int max) {
                double? input = ToolArgs.GetDoubleOrNull(arguments, key);
                if (!input.HasValue) return fallback;
                double value = ToolArgs.RequireRange(input.Value, min, max, key);
                if (Math.Truncate(value) != value) throw new AssistantToolException($"{key} 必须是整数。");
                return (int)value;
            }
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var part = ToolContext.RequirePart(scope);
            int? seed = null;
            if (arguments.TryGetProperty("seed", out var seedValue)) {
                if (seedValue.ValueKind != JsonValueKind.Number || !seedValue.TryGetInt32(out int parsedSeed) || parsedSeed < 0)
                    throw new AssistantToolException("seed 必须是 0–2147483647 的整数。");
                seed = parsedSeed;
            }
            var settings = new SmartPitchSettings(Read("expression", 24, 0, 100), Read("vibrato_1", 36, -100, 100),
                Read("vibrato_2", 48, -100, 100), Read("transition", -2, -100, 100), seed,
                ToolArgs.GetBool(arguments, "pitch_correction", true), ToolArgs.GetBool(arguments, "replace_existing", false));
            var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
            bool preview = ToolArgs.GetBool(arguments, "dry_run", false);
            SmartPitch.Result pitch;
            try { pitch = SmartPitch.Prepare(scope.Project, part, notes, settings).Generate(); }
            catch (ArgumentException error) { throw new AssistantToolException(error.Message); }
            var result = preview ? AssistantToolResult.Success($"预览（未写入）：{pitch.GeneratedNotes} 个音符可生成，跳过 {pitch.SkippedNotes} 个。") : pitch.Apply();
            return result.Ok ? result with { Detail = JsonSerializer.Serialize(new {
                part = scope.Project.parts.IndexOf(part), generated_notes = pitch.GeneratedNotes,
                skipped_notes = pitch.SkippedNotes, total_curve_points = pitch.PointCount, seed = pitch.Seed, dry_run = preview,
            }, ProjectToolSupport.JsonOptions) } : result;
        }
    }
}
