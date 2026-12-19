using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    internal sealed class InspectPhonemeErrorsTool : AssistantToolBase {
        internal const string Name = "inspect_phoneme_errors";
        public override AssistantToolSpec Spec { get; } = new(Name, AssistantToolCategory.Tuning,
            "检查错误音素", "只读：查找钢琴卷帘里标为错误（红色）的音素，包括找不到 OTO 别名、音素时长错误和音素器报错。"
            + "默认扫全工程；可指定 track 或 part，无需打开钢琴卷帘、选中音符或渲染音频。返回原始错误消息和位置；音素更新中不计作已检查。",
            """
            {"type":"object","properties":{
              "track":{"type":"integer","minimum":0,"description":"工程轨道索引，从 0 开始"},
              "part":{"type":"integer","minimum":0,"description":"工程声乐片段索引，从 0 开始，与 get_project_info 一致"},
              "offset":{"type":"integer","minimum":0,"description":"错误列表的分页偏移；继续读取时传 next_offset"},
              "limit":{"type":"integer","minimum":1,"maximum":64,"default":16}
            },"additionalProperties":false}
            """);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) => Inspect(ProjectToolSupport.RequireProject(), arguments);

        internal static AssistantToolResult Inspect(UProject project, JsonElement arguments) {
            int? trackIndex = ToolContext.ReadIndex(arguments, "track");
            int? partIndex = ToolContext.ReadIndex(arguments, "part");
            int offset = ToolContext.ReadIndex(arguments, "offset") ?? 0;
            int limit = ToolArgs.RequireIntRange(ToolContext.ReadIndex(arguments, "limit") ?? 16, 1, 64, "分页长度");
            if (trackIndex is int track && track >= project.tracks.Count)
                throw new AssistantToolException("track 必须是工程中的有效轨道索引（从 0 开始）。");
            if (partIndex is int part && (part >= project.parts.Count || project.parts[part] is not UVoicePart))
                throw new AssistantToolException("part 必须是工程中的有效声乐片段索引（从 0 开始）。");
            if (partIndex is int p && trackIndex is int t && project.parts[p].trackNo != t)
                throw new AssistantToolException("指定的声乐片段不在该轨道上。");

            var errors = new List<PhonemeError>();
            // A project or track scan has no specific piano roll to follow.
            var capture = partIndex.HasValue ? AssistantPartActivityCapture.Current : null;
            var errorNotes = capture == null ? null : new List<UNote>();
            int total = 0, checkedParts = 0, pendingParts = 0, noPhonemeParts = 0;
            for (int i = 0; i < project.parts.Count; i++) {
                if ((partIndex.HasValue && i != partIndex) || project.parts[i] is not UVoicePart voice
                    || (trackIndex.HasValue && voice.trackNo != trackIndex) || voice.notes.Count == 0) continue;
                if (!voice.PhonemesUpToDate) {
                    pendingParts++;
                    continue;
                }
                if (voice.phonemes.Count == 0) {
                    noPhonemeParts++;
                    continue;
                }
                checkedParts++;
                var voiceTrack = (uint)voice.trackNo < (uint)project.tracks.Count ? project.tracks[voice.trackNo] : null;
                Dictionary<UNote, int>? noteIndices = null;
                foreach (var phoneme in voice.phonemes) {
                    if (!phoneme.Error) continue;
                    int errorIndex = total++;
                    if (errorIndex < offset || errors.Count >= limit) continue;
                    if (phoneme.Parent != null) errorNotes?.Add(phoneme.Parent);
                    noteIndices ??= ToolContext.OrderedNotes(voice).Select((note, index) => (note, index))
                        .ToDictionary(item => item.note, item => item.index);
                    int? noteIndex = phoneme.Parent != null && noteIndices.TryGetValue(phoneme.Parent, out int index) ? index : null;
                    int tick = voice.position + phoneme.position;
                    int? bar = null, beat = null, beatOffset = null;
                    if (tick >= 0) {
                        project.timeAxis.TickPosToBarBeat(tick, out int b, out int bt, out int remainder);
                        (bar, beat, beatOffset) = (b + 1, bt + 1, remainder);
                    }
                    var error = phoneme.ErrorException;
                    string message = error?.Message ?? (phoneme.Parent?.OverlapError == true ? "所属音符与前一个音符重叠。"
                        : voiceTrack?.Singer is not { Found: true, Loaded: true } ? "音源未加载。"
                        : "编辑器已标记错误，但未提供详细原因。");
                    var cause = error?.GetBaseException();
                    errors.Add(new(i, voice.name, voice.trackNo, voiceTrack?.TrackName, noteIndex, phoneme.Parent?.lyric,
                        phoneme.index, phoneme.phoneme, phoneme.rawPhoneme, phoneme.position, tick, bar, beat, beatOffset,
                        error?.GetType().Name, message, cause != error ? cause?.Message : null));
                }
            }
            if (partIndex is int target) capture?.Read((UVoicePart)project.parts[target], errorNotes!, errors.FirstOrDefault()?.part_tick);
            string summary = checkedParts == 0 ? "没有可检查的已生成音素。"
                : $"已检查 {checkedParts} 个声乐片段，发现 {total} 个错误音素，本页 {errors.Count} 个。";
            if (pendingParts > 0) summary += $" {pendingParts} 个片段仍在更新音素，请稍后复查。";
            if (noPhonemeParts > 0) summary += $" {noPhonemeParts} 个含音符的片段没有生成音素。";
            return AssistantToolResult.Success(summary, JsonSerializer.Serialize(new {
                total_errors = total, checked_parts = checkedParts, pending_parts = pendingParts, parts_without_phonemes = noPhonemeParts,
                next_offset = (long)offset + errors.Count < total ? offset + errors.Count : (int?)null, errors,
            }, ProjectToolSupport.JsonOptions));
        }

        private sealed record PhonemeError(int part, string part_name, int track, string? track_name, int? note_index,
            string? lyric, int phoneme_index, string alias, string raw_alias, int part_tick, int project_tick,
            int? bar, int? beat, int? tick_in_beat, string? exception_type, string message, string? cause);
    }
}
