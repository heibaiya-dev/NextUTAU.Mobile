using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    internal static class WorkflowSelection {
        public static (UProject Project, UVoicePart Part, List<UNote> Notes) Read(JsonElement arguments, bool requireNotes) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var notes = ToolContext.Targets(scope, arguments, allByDefault: false, allowEmpty: !requireNotes);
            if (requireNotes && notes.Count > ToolContext.MaxNotesPerCall)
                throw new AssistantToolException($"请分批操作，每次最多 {ToolContext.MaxNotesPerCall} 个音符。");
            return (scope.Project, scope.Part!, notes);
        }
    }

    internal sealed class InspectSelectionTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("inspect_selection", AssistantToolCategory.Edit,
            "查看片段音符", "只读：列出片段中的 0 基音符索引、位置、时长、音高和歌词，不需要选中音符。offset 是音符索引分页起点。",
            """{"type":"object","properties":{"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":128}},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var part = scope.Part!;
            var notes = ToolContext.OrderedNotes(part);
            var selected = ReferenceEquals(ToolContext.Current.Part, part) ? ToolContext.Current.SelectedNotes.ToHashSet() : new HashSet<UNote>();
            int offset = ToolContext.ReadIndex(arguments, "offset") ?? 0;
            int limit = ToolArgs.RequireIntRange(ToolContext.ReadIndex(arguments, "limit") ?? 64, 1, 128, "分页长度");
            var pageNotes = notes.Skip(offset).Take(limit);
            AssistantPartActivityCapture.Current?.Read(part, pageNotes);
            var page = pageNotes.Select((note, index) => new {
                index = index + offset, note.position, note.duration, note.tone, note.lyric, selected = selected.Contains(note),
            }).ToArray();
            return AssistantToolResult.Success($"{part.name} · 共 {notes.Length} 个音符，本页 {page.Length} 个。",
                JsonSerializer.Serialize(new { part = scope.Project.parts.IndexOf(part), total = notes.Length,
                    next_offset = (long)offset + page.Length < notes.Length ? offset + page.Length : (int?)null, notes = page }, ProjectToolSupport.JsonOptions));
        }
    }

    internal sealed class QuantizeSelectionTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("quantize_selection", AssistantToolCategory.Edit,
            "量化音符起点", "将选中音符吸附到片段内最近的网格（如 denominator=16 为十六分音符），保留时长。发生碰撞则整批不改。",
            """{"type":"object","properties":{"denominator":{"type":"integer","enum":[4,8,16,32],"default":16}},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var (project, part, notes) = WorkflowSelection.Read(arguments, true);
            int divisor = ToolArgs.GetIntOrNull(arguments, "denominator") ?? 16;
            if (divisor is not (4 or 8 or 16 or 32)) throw new AssistantToolException("网格只能是 1/4、1/8、1/16 或 1/32。");
            int grid = Math.Max(1, project.resolution * 4 / divisor);
            var moves = notes.ToDictionary(n => n, n => ((long)n.position + grid / 2) / grid * grid);
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                long end = long.MinValue, movedEnd = long.MinValue;
                foreach (var item in part.notes.Select(n => (Note: n, Position: moves.GetValueOrDefault(n, n.position)))
                        .OrderBy(n => n.Position)) {
                    bool moved = item.Note.position != item.Position;
                    long newEnd = item.Position + item.Note.duration;
                    if ((moved && (item.Position < end || item.Position < 0 || newEnd > int.MaxValue)) || item.Position < movedEnd)
                        throw new AssistantToolException("量化会与其他音符重叠或越界，未修改。请改用更细的网格。");
                    end = Math.Max(end, newEnd);
                    if (!moved) continue;
                    movedEnd = Math.Max(movedEnd, newEnd);
                    commands.Add(new MoveNoteCommand(part, item.Note, (int)(item.Position - item.Note.position), 0));
                }
                return new ToolBuild($"已将 {commands.Count} 个音符的起点对齐到 1/{divisor} 网格。", commands);
            });
        }
    }

    internal sealed class LegatoSelectionTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("legato_selection", AssistantToolCategory.Edit,
            "填平音符间隙", "延长选中音符到后一个音符的起点；仅填补不超过 max_gap_ticks 的空隙。不会改选区外的音符或缩短音符。",
            """{"type":"object","properties":{"max_gap_ticks":{"type":"integer","minimum":1,"maximum":7680}},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var (project, part, notes) = WorkflowSelection.Read(arguments, true);
            int maxGap = ToolArgs.RequireIntRange(ToolArgs.GetIntOrNull(arguments, "max_gap_ticks") ?? project.resolution,
                1, 7680, "最大间隙 max_gap_ticks");
            var selected = notes.ToHashSet();
            var ordered = part.notes.OrderBy(n => n.position).ToArray();
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                long occupiedUntil = long.MinValue;
                for (int i = 0; i + 1 < ordered.Length; i++) {
                    var current = ordered[i];
                    long gap = (long)ordered[i + 1].position - current.End;
                    if (current.position >= occupiedUntil && selected.Contains(current) && gap > 0 && gap <= maxGap) {
                        commands.Add(new ResizeNoteCommand(part, current, (int)gap));
                        occupiedUntil = ordered[i + 1].position;
                    } else {
                        occupiedUntil = Math.Max(occupiedUntil, current.End);
                    }
                }
                return new ToolBuild($"已填平 {commands.Count} 处音符间隙。", commands);
            });
        }
    }

    internal sealed class RenameVoicePartTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("rename_voice_part", AssistantToolCategory.Track,
            "重命名声乐片段", "重命名指定的声乐片段，不会编辑其他片段。",
            """{"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":120}},"required":["name"],"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var (project, part, _) = WorkflowSelection.Read(arguments, false);
            string name = ToolArgs.GetRequiredString(arguments, "name", "片段名称").Trim();
            if (name.Length is 0 or > 120 || name.Any(char.IsControl)) throw new AssistantToolException("请输入 1–120 个字符的片段名称。");
            if (name == part.name) return AssistantToolResult.Success("片段名称未改变。");
            return ToolContext.Run(() => new ToolBuild($"片段已重命名为「{name}」。", new RenamePartCommand(project, part, name)));
        }
    }
}
