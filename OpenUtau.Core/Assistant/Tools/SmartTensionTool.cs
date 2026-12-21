using System;
using System.Text.Json;
using OpenUtau.Core.Editing;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>与钢琴卷帘共用张力快照、乐句预览和一次撤销。</summary>
    internal sealed class SmartTensionTool : PitchToolBase {
        public override AssistantToolSpec Spec { get; } = new("generate_smart_tension", AssistantToolCategory.Tuning,
            "智能张力曲线", "对选区、note_indices 或 all=true 生成随音区、咬字和收尾变化的 TENC。默认保留已有张力，只有明确允许覆盖时使用 replace_existing。音高、歌词和响度不变。",
            """
            {"type":"object","properties":{
              "style":{"type":"string","enum":["gentle","natural","strong"],"default":"natural"},
              "strength":{"type":"integer","minimum":0,"maximum":100,"description":"整体强度，0 不写入"},
              "bias":{"type":"integer","minimum":-50,"maximum":50,"description":"基础张力，负值更柔和"},
              "attack":{"type":"integer","minimum":0,"maximum":100,"description":"起音力度"},
              "release":{"type":"integer","minimum":0,"maximum":100,"description":"收尾放松程度"},
              "replace_existing":{"type":"boolean","default":false},
              "dry_run":{"type":"boolean","default":false,"description":"只预览，不写入"}
            },"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
            var preset = ToolArgs.GetStringOrNull(arguments, "style") switch {
                "gentle" => SmartTensionSettings.Gentle,
                null or "natural" => SmartTensionSettings.Natural,
                "strong" => SmartTensionSettings.Strong,
                _ => throw new AssistantToolException("style 须为 gentle、natural 或 strong。"),
            };
            int Read(string key, int fallback) {
                if (!arguments.TryGetProperty(key, out var value)) return fallback;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)) return n;
                throw new AssistantToolException($"{key} 须为整数。");
            }
            var options = new SmartTensionSettings(Read("strength", preset.Strength), Read("bias", preset.Bias),
                Read("attack", preset.Attack), Read("release", preset.Release), ToolArgs.GetBool(arguments, "replace_existing", false));
            options.Validate();
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var part = ToolContext.RequirePart(scope);
            var job = new SmartTension(scope.Project, part, ToolContext.Targets(scope, arguments, allByDefault: false));
            int index = scope.Project.parts.IndexOf(part);
            bool dry = ToolArgs.GetBool(arguments, "dry_run", false);
            return token => {
                var result = job.Generate(options, token);
                var preview = job.Preview(options);
                string detail = JsonSerializer.Serialize(new {
                    part = index, curve = "tenc", generated_notes = result.GeneratedNotes, preserved_notes = result.PreservedNotes,
                    dry_run = dry, written = !dry && result.GeneratedNotes > 0, driven_by_graph = job.DrivenByGraph,
                    preview_min = preview?.Low, preview_max = preview?.High,
                }, ProjectToolSupport.JsonOptions);
                return () => {
                    if (dry && !result.IsCurrent()) return PitchEditSnapshot.Stale();
                    var outcome = dry ? AssistantToolResult.Success($"预览张力（未写入），可生成 {result.GeneratedNotes} 个音符，保留 {result.PreservedNotes} 个。") : result.Apply();
                    if (!outcome.Ok) return outcome;
                    string hint = job.DrivenByGraph ? " 表情图控制张力，请确认 TENC 的连接方式。" : "";
                    return outcome with { Detail = detail, Summary = outcome.Summary + hint,
                        PitchPreview = preview == null ? null : preview.Plot with { DryRun = dry } };
                };
            };
        }
    }
}
