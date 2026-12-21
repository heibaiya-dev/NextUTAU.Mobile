using System;
using System.Text.Json;
using OpenUtau.Core.Editing;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>由当前 Agent 直接决定重录参数，不在工具内部再次请求模型。</summary>
    internal sealed class RetakePerformanceTool : PitchToolBase {
        public override AssistantToolSpec Spec { get; } = new("retake_performance", AssistantToolCategory.Tuning,
            "AI 重录", "按演唱意图给选区、note_indices 或整段重录。不改歌词或谱面时值。dimension=all 仅表示四种维度，整段需另传 all=true。按维度提供参数。默认保护手绘曲线和音素调整，只有明确授权才覆盖。复用预览的参数和 seed 可写入同一版。",
            """
            {"type":"object","required":["dimension"],"properties":{
              "dimension":{"type":"string","enum":["pitch","timbre","timing","pronunciation","all"]},
              "strength":{"type":"integer","minimum":1,"maximum":100,"default":70},
              "seed":{"type":"integer","minimum":0,"maximum":2147483647},
              "expression":{"type":"integer","minimum":15,"maximum":100,"description":"音高表现力"},
              "transition":{"type":"integer","minimum":-100,"maximum":100,"description":"换音速度"},
              "tension":{"type":"integer","minimum":-45,"maximum":45,"description":"音色的张力偏移"},
              "breath":{"type":"integer","minimum":-35,"maximum":35,"description":"音色的气声偏移"},
              "timing_ms":{"type":"integer","minimum":-30,"maximum":30,"description":"音素入点偏移，负值提前"},
              "articulation":{"type":"integer","minimum":-35,"maximum":35,"description":"咬字速度偏移，正值更利落"},
              "accents":{"type":"array","maxItems":256,"description":"逐音细调，note 从所选音符按时间排序的第 0 个开始。",
                "items":{"type":"object","properties":{"note":{"type":"integer","minimum":0},"timing_ms":{"type":"integer","minimum":-30,"maximum":30},"articulation":{"type":"integer","minimum":-35,"maximum":35},"breath":{"type":"integer","minimum":-35,"maximum":35}},"required":["note"],"additionalProperties":false}},
              "aliases":{"type":"array","maxItems":256,"description":"发音修正，只接受当前声库可用的别名。note 为按时间排序的选区内序号，从 0 开始，phone 为该音符的音素索引。",
                "items":{"type":"object","properties":{"note":{"type":"integer","minimum":0},"phone":{"type":"integer","minimum":0},"alias":{"type":"string","minLength":1,"maxLength":128}},"required":["note","phone","alias"],"additionalProperties":false}},
              "replace_existing":{"type":"boolean","default":false},
              "dry_run":{"type":"boolean","default":false}
            },"additionalProperties":false}
            """);

        protected override EditorCalculation PrepareCore(JsonElement arguments) {
            var mode = ToolArgs.GetStringOrNull(arguments, "dimension") switch {
                "pitch" => RetakeDimension.Pitch, "timbre" => RetakeDimension.Timbre,
                "timing" => RetakeDimension.Timing, "pronunciation" => RetakeDimension.Pronunciation,
                "all" => RetakeDimension.All,
                _ => throw new AssistantToolException("请指定重录维度。"),
            };
            int Read(string name, int fallback) {
                if (!arguments.TryGetProperty(name, out var value)) return fallback;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)) return n;
                throw new AssistantToolException($"{name} 必须是整数。");
            }
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var part = ToolContext.RequirePart(scope);
            var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
            return PerformanceRetake.Prepare(scope.Project, part, notes, mode,
                PerformanceRetake.Read(arguments, mode, false), Read("strength", 70), Read("seed", SmartPitch.NewSeed()),
                ToolArgs.GetBool(arguments, "replace_existing", false), ToolArgs.GetBool(arguments, "dry_run", false));
        }
    }
}
