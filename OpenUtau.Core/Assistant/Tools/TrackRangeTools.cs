using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Tools {
    internal static class TrackRange {
        const int MaxPosition = 100000000;
        internal const string RangeProperties = """
            "track":{"type":"integer","minimum":0,"description":"目标轨道索引，从 0 起"},
            "start_tick":{"type":"integer","minimum":0},"end_tick":{"type":"integer","minimum":0},
            "start_seconds":{"type":"number","minimum":0},"end_seconds":{"type":"number","minimum":0},
            "start_bar":{"type":"integer","minimum":1},"end_bar":{"type":"integer","minimum":1},
            "start_beat":{"type":"integer","minimum":1},"end_beat":{"type":"integer","minimum":1}
            """;
        internal const string DestinationProperties = """
            "track":{"type":"integer","minimum":0,"description":"粘贴到的轨道索引，从 0 起"},
            "tick":{"type":"integer","minimum":0},"seconds":{"type":"number","minimum":0},
            "bar":{"type":"integer","minimum":1},"beat":{"type":"integer","minimum":1}
            """;
        internal sealed record Clipboard(int Origin, IReadOnlyList<UPart> Clips);
        internal sealed class ClipboardSlot { public Clipboard? Value; }
        static readonly ConditionalWeakTable<UProject, ClipboardSlot> Clipboards = new();
        public static ClipboardSlot GetClipboard(UProject project) => Clipboards.GetOrCreateValue(project);

        public static int ReadTrack(UProject project, JsonElement args) {
            int track = ToolContext.ReadIndex(args, "track") ?? throw new AssistantToolException("请指定目标轨道索引（从 0 起）。");
            if ((uint)track >= (uint)project.tracks.Count) throw new AssistantToolException("轨道索引超出范围。");
            return track;
        }
        public static int ReadTime(UProject project, JsonElement args, string prefix, bool playheadDefault = false) {
            var tick = ToolContext.ReadIndex(args, prefix + "tick");
            var seconds = ToolArgs.GetDoubleOrNull(args, prefix + "seconds");
            var bar = ToolContext.ReadIndex(args, prefix + "bar");
            var beat = ToolContext.ReadIndex(args, prefix + "beat");
            int fields = (tick != null ? 1 : 0) + (seconds != null ? 1 : 0) + (bar != null ? 1 : 0);
            if (fields == 0 && beat == null && playheadDefault) return Math.Max(0, DocManager.Inst.playPosTick);
            if (fields != 1 || beat != null && bar == null) throw new AssistantToolException($"请为 {(prefix.Length == 0 ? "目标位置" : prefix.TrimEnd('_'))} 指定 tick、秒数或小节/拍之一。");
            if (seconds is double sec && (!double.IsFinite(sec) || sec < 0 || sec > 86400)) throw new AssistantToolException("时间秒数无效。");
            int position = tick ?? (seconds is double s ? project.timeAxis.MsPosToTickPos(s * 1000) : project.timeAxis.BarBeatToTickPos(
                ToolArgs.RequireIntRange(bar!.Value, 1, 10000, "小节") - 1, ToolArgs.RequireIntRange(beat ?? 1, 1, 32, "拍") - 1));
            return ToolArgs.RequireIntRange(position, 0, MaxPosition, "工程位置");
        }
        public static (int Track,int From,int To,UPart[] Clips) Resolve(UProject project, JsonElement args) {
            int track = ReadTrack(project, args), from = ReadTime(project, args, "start_"), to = ReadTime(project, args, "end_");
            if (to <= from) throw new AssistantToolException("结束时间必须晚于开始时间。");
            var clips = project.parts.Where(part => part.trackNo == track && part.position < to && part.End > from).ToArray();
            if (clips.Length == 0) throw new AssistantToolException("这段时间内没有可编辑的片段。");
            if (clips.Length > 256) throw new AssistantToolException("范围内片段过多，请分批操作。");
            return (track, from, to, clips);
        }

        public static UPart Slice(UProject project, UPart part, int from, int to, int destination, int track, bool preserveId = false) {
            UPart slice = part switch {
                UVoicePart voice => SliceVoice(project, voice, from, to, destination, track),
                UWavePart wave => wave.SliceAt(project, from, to, destination, track),
                _ => throw new AssistantToolException("不支持此类片段的时间范围编辑。"),
            };
            if (slice.Duration <= 0) throw new AssistantToolException("切出的片段太短，无法保留。");
            if (preserveId) slice.Id = part.Id;
            return slice;
        }

        static UVoicePart SliceVoice(UProject project, UVoicePart voice, int from, int to, int destination, int track) {
            var result = new UVoicePart { trackNo = track, position = destination, Duration = to - from, name = voice.name, comment = voice.comment };
            int start = from - voice.position, end = to - voice.position;
            foreach (var note in voice.notes.Where(n => n.position < end && n.End > start)) {
                int clippedStart = Math.Max(start, note.position), clippedEnd = Math.Min(end, note.End);
                if (clippedEnd - clippedStart < ToolContext.MinNoteDuration)
                    throw new AssistantToolException($"边界会留下短于 {ToolContext.MinNoteDuration} tick 的音符。请稍微调整起止位置；未作修改。");
                var clone = note.Clone();
                clone.position = clippedStart - start;
                clone.duration = clippedEnd - clippedStart;
                if (clippedStart > note.position) {
                    double ms = project.timeAxis.MsBetweenTickPos(voice.position + note.position, voice.position + clippedStart);
                    foreach (var point in clone.pitch.data) point.X -= (float)ms;
                    clone.pitch.snapFirst = false;
                }
                result.notes.Add(clone);
            }
            foreach (var curve in voice.curves.Where(c => c.xs.Count > 0)) {
                int defaultValue = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, project.tracks[voice.trackNo], curve.abbr);
                var points = new SortedDictionary<int,int> {
                    [0] = curve.Sample(start, defaultValue),
                    [end - start - 1] = curve.Sample(end - 1, defaultValue),
                };
                for (int i = 0; i < curve.xs.Count; i++) {
                    int tick = curve.xs[i];
                    if (tick > start && tick < end) points[tick - start] = curve.ys[i];
                }
                var copy = curve.Clone();
                copy.xs = points.Keys.ToList(); copy.ys = points.Values.ToList();
                result.curves.Add(copy);
            }
            foreach (var curve in voice.maskedCurves) {
                var clipped = new UMaskedCurve(curve.abbr);
                var points = new SortedDictionary<int, float>();
                // Keep an excerpt on the new part's five-tick sampling grid.
                foreach (var run in curve.runs.Where(r => r.End >= start && r.x < end)) {
                    int left = Math.Max(0, run.x - start), right = Math.Min(end - start - 1, run.End - start);
                    for (int tick = (left + UMaskedCurve.interval - 1) / UMaskedCurve.interval * UMaskedCurve.interval; tick <= right; tick += UMaskedCurve.interval)
                        if (curve.TrySample(start + tick, out float value)) points[tick] = value;
                }
                clipped.SetSteps(points);
                if (!clipped.IsEmpty) result.maskedCurves.Add(clipped);
            }
            return result;
        }
    }

    internal sealed class DeleteTrackRangeTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("delete_track_range", AssistantToolCategory.Track, "删除轨道时间段",
            "非波纹删除：仅删除指定轨道 [开始,结束) 内的声乐及音频内容，跨边界片段会截开；保留范围外内容、轨道及后续位置。不要用 remove_track 代替。",
            "{\"type\":\"object\",\"properties\":{" + TrackRange.RangeProperties + "},\"required\":[\"track\"],\"additionalProperties\":false}");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            var (track, from, to, hits) = TrackRange.Resolve(project, arguments);
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                foreach (var part in hits) {
                    bool left = part.position < from, right = part.End > to;
                    if (!left && !right) { commands.Add(new RemovePartCommand(project, part)); continue; }
                    int start = left ? part.position : to;
                    commands.Add(new ReplacePartCommand(project, part, TrackRange.Slice(project, part, start, left ? from : part.End, start, track, preserveId: true)));
                    if (left && right) commands.Add(new AddPartCommand(project, TrackRange.Slice(project, part, to, part.End, to, track)));
                }
                return new ToolBuild($"已清空第 {track + 1} 轨 tick {from}–{to} 的内容；范围外位置不变。", commands);
            });
        }
    }

    internal sealed class CopyTrackRangeTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("copy_track_range", AssistantToolCategory.Track, "复制轨道时间段",
            "把指定轨道 [开始,结束) 的片段内容复制到本工程剪贴板，保留相对时间与空白，不修改原轨；继续用 paste_track_range。",
            "{\"type\":\"object\",\"properties\":{" + TrackRange.RangeProperties + "},\"required\":[\"track\"],\"additionalProperties\":false}");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            var (track, from, to, hits) = TrackRange.Resolve(project, arguments);
            var clips = hits.Select(part => {
                int start = Math.Max(from, part.position);
                return TrackRange.Slice(project, part, start, Math.Min(to, part.End), start, track);
            }).ToArray();
            TrackRange.GetClipboard(project).Value = new TrackRange.Clipboard(from, clips);
            AssistantPartActivityCapture.Current?.ReadRange(hits, from, to);
            return AssistantToolResult.Success($"已复制第 {track + 1} 轨的指定时间段（{clips.Length} 个片段），原轨未修改。使用 paste_track_range 粘贴。");
        }
    }

    internal sealed class PasteTrackRangeTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("paste_track_range", AssistantToolCategory.Track, "粘贴轨道时间段",
            "把 copy_track_range 的内容粘贴到指定轨道与工程时间。不覆盖目标轨现有内容，也不移动后续片段。",
            "{\"type\":\"object\",\"properties\":{" + TrackRange.DestinationProperties + "},\"required\":[\"track\"],\"additionalProperties\":false}");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            var copied = TrackRange.GetClipboard(project).Value ?? throw new AssistantToolException("本工程还没有复制的时间段。");
            int track = TrackRange.ReadTrack(project, arguments), at = TrackRange.ReadTime(project, arguments, "");
            return ToolContext.Run(() => {
                var clips = copied.Clips.Select(part => TrackRange.Slice(project, part, part.position, part.End, at + part.position - copied.Origin, track)).ToArray();
                int overlaps = clips.Count(clip => project.parts.Any(existing => existing.trackNo == track && existing.position < clip.End && existing.End > clip.position));
                return new ToolBuild($"已在第 {track + 1} 轨粘贴 {clips.Length} 个片段。" + (overlaps > 0 ? $"其中 {overlaps} 个与原片段重叠，未覆盖原内容。" : ""),
                    clips.Select(clip => (UCommand)new AddPartCommand(project, clip)).ToList());
            });
        }
    }

    internal sealed class CopyNotesTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("copy_notes", AssistantToolCategory.Edit, "复制音符", "复制指定音符及音符级参数到钢琴卷帘剪贴板，可用 Ctrl+V 或 paste_notes 粘贴。",
            """{"type":"object","properties":{},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var (_, part, notes) = WorkflowSelection.Read(arguments, requireNotes: true);
            DocManager.Inst.NotesClipboard = notes.Select(n => n.Clone()).ToList();
            AssistantPartActivityCapture.Current?.Read(part, notes);
            return AssistantToolResult.Success($"已复制 {notes.Count} 个音符。");
        }
    }

    internal sealed class PasteNotesTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("paste_notes", AssistantToolCategory.Edit, "粘贴音符", "把钢琴卷帘剪贴板粘贴到指定声乐片段。位置可填工程 tick、秒数、小节/拍，省略用播放头。",
            """{"type":"object","properties":{"tick":{"type":"integer","minimum":0},"seconds":{"type":"number","minimum":0},"bar":{"type":"integer","minimum":1},"beat":{"type":"integer","minimum":1}},"additionalProperties":false}""");
        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            var clip = DocManager.Inst.NotesClipboard;
            if (clip == null || clip.Count == 0) throw new AssistantToolException("音符剪贴板为空。");
            if (clip.Count > ToolContext.MaxNotesPerCall) throw new AssistantToolException("剪贴板音符过多，请分批粘贴。");
            var part = scope.Part!;
            int start = TrackRange.ReadTime(scope.Project, arguments, "", playheadDefault: true) - part.position;
            if (start < 0) throw new AssistantToolException("粘贴位置早于目标声乐片段。");
            int first = clip.Min(note => note.position);
            var notes = clip.Select(note => { var copy = note.Clone(); copy.position = note.position - first + start; return copy; }).OrderBy(note => note.End).ToList();
            return ToolContext.Run(() => new ToolBuild($"已向「{part.name}」粘贴 {notes.Count} 个音符。", new AddNoteCommand(part, notes)));
        }
    }
}
