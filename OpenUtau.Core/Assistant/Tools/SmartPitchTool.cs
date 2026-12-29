using System;
using System.Text.Json;
using OpenUtau.Core.Editing;

namespace OpenUtau.Core.Assistant.Tools {
    internal sealed class SmartPitchTool : PitchToolBase {
        public override AssistantToolSpec Spec { get; } = new("generate_smart_pitch", AssistantToolCategory.Tuning,
            "智能音高线", "按旋律和时长生成独立音高版本，选区外沿用当前版本，手绘 PITD 始终保留。连续同音共享起伏，短音不加颤音，长音已有颤音时不叠加。"
            + "仅在用户明确允许时传 replace_existing。选区、note_indices 或 all=true，预览后复用返回的 seed。精确形状用 draw_pitch_curve，变换原线用 apply_pitch_formula。",
            """
            {"type":"object","properties":{
              "style":{"type":"string","enum":["gentle","natural","strong"],"description":"省略沿用片段 Live 参数；可选轻柔、自然、有力。以下数值可覆盖预设"},
              "expression":{"type":"integer","minimum":0,"maximum":100,"description":"表现力，自然 64，有力 88"},
              "vibrato_1":{"type":"integer","minimum":-100,"maximum":100,"description":"长音尾颤深度，两个颤音参数都设为 -100 可关闭生成的尾颤"},
              "vibrato_2":{"type":"integer","minimum":-100,"maximum":100,"description":"尾颤后半段的同相加强量，-100 关闭加强"},
              "transition":{"type":"integer","minimum":-100,"maximum":100,"description":"换音速度，数值越大，紧邻异音的默认滑音越快。保留手调滑音。"},
              "vibrato_start":{"type":"integer","minimum":0,"maximum":100,"description":"起颤位置百分比，100 关闭自动颤音"},
              "vibrato_period":{"type":"integer","minimum":100,"maximum":240,"description":"颤音周期，毫秒"},
              "seed":{"type":"integer","minimum":0,"maximum":2147483647,"description":"省略沿用 Live 种子；显式换种子可生成另一次演唱"},
              "pitch_correction":{"type":"boolean","description":"减小长音中段的自由漂移"},
              "replace_existing":{"type":"boolean","default":false,"description":"包括已有手绘音高的音符，生成偏移与手绘音高叠加"},
              "dry_run":{"type":"boolean","default":false,"description":"只计算和报告，不写入"}
            },"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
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
            var preset = ToolArgs.GetStringOrNull(arguments, "style") switch {
                null => SmartPitch.DefaultsFor(part),
                "natural" => SmartPitchSettings.Natural,
                "gentle" => SmartPitchSettings.Gentle,
                "strong" => SmartPitchSettings.Strong,
                _ => throw new AssistantToolException("style 须为 gentle、natural 或 strong。"),
            };
            var settings = new SmartPitchSettings(Read("expression", preset.Expression, 0, 100), Read("vibrato_1", preset.Vibrato1, -100, 100),
                Read("vibrato_2", preset.Vibrato2, -100, 100), Read("transition", preset.Transition, -100, 100), seed,
                ToolArgs.GetBool(arguments, "pitch_correction", preset.PitchCorrection), ToolArgs.GetBool(arguments, "replace_existing", false)) {
                VibratoStart = Read("vibrato_start", preset.VibratoStart, 0, 100),
                VibratoPeriod = Read("vibrato_period", preset.VibratoPeriod, 100, 240),
            };
            var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
            bool preview = ToolArgs.GetBool(arguments, "dry_run", false);
            var job = SmartPitch.Prepare(scope.Project, part, notes, settings);
            int partIndex = scope.Project.parts.IndexOf(part);
            return token => {
                var pitch = job.Generate(token);
                var plot = pitch.ToolPreview(preview);
                string detail = JsonSerializer.Serialize(new {
                    part = partIndex, generated_notes = pitch.GeneratedNotes, skipped_notes = pitch.SkippedNotes, playback_hint = job.PlaybackHint.ToString(),
                    preserved_notes = pitch.PreservedNotes, peak_cents = pitch.PeakCents, total_curve_points = pitch.PointCount,
                    seed = pitch.Seed, dry_run = preview, written = !preview && pitch.GeneratedNotes > 0,
                }, ProjectToolSupport.JsonOptions);
                return () => {
                    if (preview && !pitch.IsCurrent()) return PitchEditSnapshot.Stale();
                    var result = preview ? AssistantToolResult.Success($"预览（未写入）：{pitch.GeneratedNotes} 个音符可生成，峰值 {pitch.PeakCents} 音分，跳过 {pitch.SkippedNotes} 个。" + job.PlaybackNotice) : pitch.Apply();
                    return result.Ok ? result with { Detail = detail, PitchPreview = plot } : result;
                };
            };
        }
    }
}
