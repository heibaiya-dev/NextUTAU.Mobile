using System;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    internal static class PartPosition {
        public static int Read(UProject project, JsonElement arguments) {
            int? tick = ToolContext.ReadIndex(arguments, "position");
            int? bar = ToolContext.ReadIndex(arguments, "bar");
            int? beat = ToolContext.ReadIndex(arguments, "beat");
            if (tick.HasValue && (bar.HasValue || beat.HasValue) || beat.HasValue && !bar.HasValue)
                throw new AssistantToolException("请使用 position（工程 tick），或使用 bar/beat，不要混用。");
            if (tick.HasValue) return ToolArgs.RequireIntRange(tick.Value, 0, 100000000, "工程位置");
            if (!bar.HasValue) throw new AssistantToolException("请指定工程位置 position 或小节 bar（从 1 起算）。");
            int barIndex = ToolArgs.RequireIntRange(bar.Value, 1, 10000, "小节") - 1;
            int beatIndex = ToolArgs.RequireIntRange(beat ?? 1, 1, 32, "拍") - 1;
            return project.timeAxis.BarBeatToTickPos(barIndex, beatIndex);
        }
    }

    internal sealed class CreateVoicePartTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("create_voice_part", AssistantToolCategory.Track, "新建声乐片段",
            "像在时间轴创建空片段：指定 0 基轨道索引、工程 tick 或小节与拍。随后用 add_notes 在片段中画音符。",
            """{"type":"object","properties":{"track":{"type":"integer","minimum":0},"name":{"type":"string","maxLength":120},"position":{"type":"integer","minimum":0},"bar":{"type":"integer","minimum":1},"beat":{"type":"integer","minimum":1},"duration":{"type":"integer","minimum":10,"description":"片段长度（tick），默认一个 4/4 小节的长度"}},"required":["track"],"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            int track = ToolContext.ReadIndex(arguments, "track") ?? throw new AssistantToolException("请指定轨道索引。");
            if ((uint)track >= (uint)project.tracks.Count) throw new AssistantToolException("轨道索引超出范围。");
            int position = PartPosition.Read(project, arguments);
            int duration = ToolArgs.RequireIntRange(ToolContext.ReadIndex(arguments, "duration") ?? project.resolution * 4, 10, 10000000, "片段长度");
            string name = ToolArgs.GetStringOrNull(arguments, "name") ?? "Part";
            if (name.Length > 120 || System.Linq.Enumerable.Any(name, char.IsControl)) throw new AssistantToolException("声乐片段名称太长或无效。");
            var part = new UVoicePart { trackNo = track, position = position, Duration = duration, name = name.Length == 0 ? "Part" : name };
            return ToolContext.Run(() => new ToolBuild($"已在第 {track + 1} 轨新建「{part.name}」，片段索引 part={project.parts.Count}。",
                new AddPartCommand(project, part)));
        }
    }

    internal sealed class MoveVoicePartTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("move_voice_part", AssistantToolCategory.Track, "移动声乐片段",
            "移动指定声乐片段到工程 tick 或小节/拍，可用 to_track 指定目标轨。保持片段内音符和曲线相对位置。",
            """{"type":"object","properties":{"position":{"type":"integer","minimum":0},"bar":{"type":"integer","minimum":1},"beat":{"type":"integer","minimum":1},"to_track":{"type":"integer","minimum":0},"expected_position":{"type":"integer","minimum":0,"description":"对齐分析返回的原始片段位置；位置已变或会和同轨片段重叠时拒绝移动"}},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, true);
            var part = scope.Part!;
            int? expected = ToolContext.ReadIndex(arguments, "expected_position");
            if (expected is int oldPosition && oldPosition != part.position)
                throw new AssistantToolException("分析后片段位置已改变；请重新对齐分析。");
            int position = ToolArgs.Has(arguments, "position") || ToolArgs.Has(arguments, "bar") || ToolArgs.Has(arguments, "beat")
                ? PartPosition.Read(scope.Project, arguments) : part.position;
            int track = ToolContext.ReadIndex(arguments, "to_track") ?? part.trackNo;
            if ((uint)track >= (uint)scope.Project.tracks.Count) throw new AssistantToolException("目标轨道索引超出范围。");
            if (position == part.position && track == part.trackNo) return AssistantToolResult.Success("片段已在指定位置，未修改。");
            if (expected.HasValue && scope.Project.parts.Exists(other => other != part && other.trackNo == track
                    && other.position < (long)position + part.Duration && other.End > position))
                throw new AssistantToolException("对齐后会与同轨的其他片段重叠，未修改。");
            return ToolContext.Run(() => new ToolBuild($"已将「{part.name}」移动到第 {track + 1} 轨、工程 tick {position}。",
                new MovePartCommand(scope.Project, part, position, track)));
        }
    }
}
