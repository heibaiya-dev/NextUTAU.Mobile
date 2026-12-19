using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>工程参数类工具：BPM、拍号、工程概况。</summary>
    internal static class ProjectToolSupport {
        public const double MinBpm = 10;
        public const double MaxBpm = 1000;
        public const int MaxPartsInInfo = 64;

        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static UProject RequireProject() {
            var project = DocManager.Inst.Project;
            if (project == null) {
                throw new AssistantToolException("当前没有打开的工程");
            }
            return project;
        }
    }

    /// <summary>设置工程 BPM。</summary>
    internal sealed class SetBpmTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "bpm": { "type": "number", "minimum": 10, "maximum": 1000, "description": "每分钟拍数" }
  },
  "required": ["bpm"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_bpm",
            AssistantToolCategory.Project,
            "设置 BPM",
            "修改工程速度（BPM），范围 10..1000。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            double bpm = ToolArgs.RequireRange(
                ToolArgs.GetRequiredDouble(arguments, "bpm", "每分钟拍数"),
                ProjectToolSupport.MinBpm, ProjectToolSupport.MaxBpm, "BPM");
            if (project.tempos.Count == 0) {
                throw new AssistantToolException("工程缺少速度信息，无法设置 BPM");
            }
            return ToolContext.Run(() => {
                double oldBpm = project.tempos[0].bpm;
                var commands = new List<UCommand> { new BpmCommand(project, bpm) };
                return new ToolBuild(
                    $"已把 BPM 从 {ToolArgs.Format(oldBpm)} 改为 {ToolArgs.Format(bpm)}", commands);
            });
        }
    }

    /// <summary>设置拍号。</summary>
    internal sealed class SetTimeSignatureTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "beat_per_bar": { "type": "integer", "minimum": 1, "maximum": 32, "description": "每小节拍数" },
    "beat_unit": {
      "type": "integer",
      "enum": [1, 2, 4, 8, 16, 32, 64],
      "description": "以几分音符为一拍"
    },
    "bar": {
      "type": "integer",
      "minimum": 1,
      "description": "从第几小节开始生效，1 起算；省略或 1 表示全局拍号"
    }
  },
  "required": ["beat_per_bar", "beat_unit"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_time_signature",
            AssistantToolCategory.Project,
            "设置拍号",
            "设置拍号。bar 省略或为 1 时改全局拍号；bar 大于 1 时在该小节插入一次拍号变更。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            int beatPerBar = ToolArgs.RequireIntRange(
                ToolArgs.GetRequiredInt(arguments, "beat_per_bar", "每小节拍数"),
                1, 32, "每小节拍数 beat_per_bar");
            int beatUnit = ToolArgs.GetRequiredInt(arguments, "beat_unit", "以几分音符为一拍");
            if (beatUnit != 1 && beatUnit != 2 && beatUnit != 4 && beatUnit != 8
                && beatUnit != 16 && beatUnit != 32 && beatUnit != 64) {
                throw new AssistantToolException(
                    $"拍号分母只能是 1/2/4/8/16/32/64（收到 {beatUnit}）");
            }
            int bar = ToolArgs.GetIntOrNull(arguments, "bar") ?? 1;
            if (bar < 1) {
                throw new AssistantToolException($"小节号从 1 开始（收到 {bar}）");
            }
            if (project.timeSignatures.Count == 0) {
                throw new AssistantToolException("工程缺少拍号信息，无法设置拍号");
            }
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                string summary;
                if (bar == 1) {
                    var old = project.timeSignatures[0];
                    commands.Add(new TimeSignatureCommand(project, beatPerBar, beatUnit));
                    summary = $"已把拍号从 {old.beatPerBar}/{old.beatUnit} 改为 "
                        + $"{beatPerBar}/{beatUnit}";
                } else {
                    int barPosition = bar - 1;
                    if (project.timeSignatures.Any(item => item.barPosition == barPosition)) {
                        throw new AssistantToolException($"第 {bar} 小节已经有拍号变更，请换一个小节");
                    }
                    commands.Add(new AddTimeSigCommand(project, barPosition, beatPerBar, beatUnit));
                    summary = $"已从第 {bar} 小节起设置拍号 {beatPerBar}/{beatUnit}";
                }
                return new ToolBuild(summary, commands);
            });
        }
    }

    /// <summary>返回工程结构摘要（JSON）。</summary>
    internal sealed class GetProjectInfoTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {},
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "get_project_info",
            AssistantToolCategory.Project,
            "工程概况",
            "返回当前工程的结构摘要：BPM、拍号、轨道列表（音源/当前及兼容渲染器/音量/声像/静音/独奏/FX 开关）、"
            + "片段列表（轨道/类型/位置/时长/音符数）以及当前选中状态。只读，不改工程。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            var context = ToolContext.Current;
            var voiceParts = project.parts.OfType<UVoicePart>().ToList();
            int noteCount = voiceParts.Sum(part => part.notes.Count);
            int selectedPartIndex = context.Part == null
                ? -1
                : project.parts.IndexOf(context.Part);
            var tempo = project.tempos.Count > 0 ? project.tempos[0].bpm : 0;
            var signature = project.timeSignatures.Count > 0
                ? project.timeSignatures[0]
                : new UTimeSignature(0, 4, 4);

            var info = new {
                name = project.name,
                resolution = project.resolution,
                ticks_per_beat = project.resolution,
                bpm = tempo,
                key = project.key,
                time_signature = $"{signature.beatPerBar}/{signature.beatUnit}",
                time_signatures = project.timeSignatures.Select(item => new {
                    bar = item.barPosition + 1,
                    beat_per_bar = item.beatPerBar,
                    beat_unit = item.beatUnit,
                }).ToArray(),
                tempos = project.tempos.Select(item => new {
                    position = item.position,
                    bpm = item.bpm,
                }).ToArray(),
                track_count = project.tracks.Count,
                tracks = project.tracks.Select((track, index) => new {
                    index,
                    name = track.TrackName,
                    singer = track.Singer?.Name ?? string.Empty,
                    renderer = track.RendererSettings?.renderer ?? string.Empty,
                    supported_renderers = track.Singer is { Found: true } singer ? Renderers.GetSupportedRenderers(singer.SingerType) : Array.Empty<string>(),
                    phonemizer = track.Phonemizer?.Name ?? string.Empty,
                    volume_db = track.Volume,
                    pan = track.Pan,
                    mute = track.Mute,
                    muted = track.Muted,
                    solo = track.Solo,
                    color = track.TrackColor,
                    mix_fx_enabled = track.MixFx?.Enabled ?? false,
                }).ToArray(),
                part_count = project.parts.Count,
                note_count = noteCount,
                parts_truncated = project.parts.Count > ProjectToolSupport.MaxPartsInInfo,
                parts = project.parts
                    .Select((part, index) => new { part, index })
                    .Take(ProjectToolSupport.MaxPartsInInfo)
                    .Select(item => new {
                        index = item.index,
                        track_index = item.part.trackNo,
                        type = item.part is UVoicePart ? "voice" : "audio",
                        name = item.part.name,
                        position = item.part.position,
                        duration = item.part.Duration,
                        start_ms = Math.Round(project.timeAxis.TickPosToMsPos(item.part.position), 1),
                        end_ms = Math.Round(project.timeAxis.TickPosToMsPos(item.part.End), 1),
                        note_count = item.part is UVoicePart voice ? voice.notes.Count : 0,
                    })
                    .ToArray(),
                selected_track_index = context.Track is { } selectedTrack ? project.tracks.IndexOf(selectedTrack) : -1,
                selected_part_index = selectedPartIndex,
                selected_note_count = context.SelectedNotes.Count,
                selected_notes = context.SelectedNotes
                    .OrderBy(note => note.position)
                    .Take(32)
                    .Select(note => new {
                        position = note.position,
                        duration = note.duration,
                        tone = note.tone,
                        lyric = note.lyric,
                    })
                    .ToArray(),
            };
            string detail = JsonSerializer.Serialize(info, ProjectToolSupport.JsonOptions);
            string summary = $"工程「{project.name}」：{project.tracks.Count} 条轨道、"
                + $"{project.parts.Count} 个片段、{noteCount} 个音符、"
                + $"BPM {ToolArgs.Format(tempo)}、拍号 {signature.beatPerBar}/{signature.beatUnit}";
            return AssistantToolResult.Success(summary, detail);
        }
    }
}
