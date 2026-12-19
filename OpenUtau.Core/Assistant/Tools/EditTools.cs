using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>
    /// 音符编辑类工具：增删移改、歌词、复制。
    /// 所有工具都必须在 UI 线程调用（内部通过 DocManager 提交命令）。
    /// </summary>
    internal static class EditToolSupport {
        public const string DefaultLyric = "a";

        /// <summary>把「拍」换算成 tick。这里的一拍指四分音符（= project.resolution，4/4 下 480）。</summary>
        public static int BeatsToTicks(UProject project, double beats) {
            return (int)Math.Round(beats * project.resolution, MidpointRounding.AwayFromZero);
        }

        public static int? ReadDeltaTicks(UProject project, JsonElement arguments) {
            var beats = ToolArgs.GetDoubleOrNull(arguments, "delta_beats");
            if (beats != null) {
                ToolArgs.RequireFinite(beats.Value, "delta_beats");
                return BeatsToTicks(project, beats.Value);
            }
            return ToolArgs.GetIntOrNull(arguments, "delta_ticks");
        }
    }

    /// <summary>批量写入音符。轨道上没有声乐片段时会先建一个片段。</summary>
    internal sealed class AddNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": {
      "type": "integer",
      "minimum": 0,
      "description": "轨道索引，0 起算；省略时用当前轨道"
    },
    "notes": {
      "type": "array",
      "minItems": 1,
      "maxItems": 256,
      "items": {
        "type": "object",
        "properties": {
          "position": {
            "type": "integer",
            "minimum": 0,
            "description": "相对片段起点的 tick；与 bar/beat 二选一"
          },
          "bar": {
            "type": "integer",
            "minimum": 1,
            "description": "小节号，1 起算"
          },
          "beat": {
            "type": "integer",
            "minimum": 1,
            "description": "小节内第几拍，1 起算，默认 1"
          },
          "duration": {
            "type": "integer",
            "minimum": 10,
            "description": "音符时长（tick），4/4 下一拍 480"
          },
          "tone": {
            "type": "integer",
            "minimum": 0,
            "maximum": 127,
            "description": "音高，60 = C4"
          },
          "lyric": {
            "type": "string",
            "description": "歌词，默认 a"
          }
        },
        "required": ["duration", "tone"],
        "additionalProperties": false
      }
    }
  },
  "required": ["notes"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "add_notes",
            AssistantToolCategory.Edit,
            "批量写音符",
            "在指定轨道（默认当前片段所在轨道）批量写入音符。位置可用 tick，也可用小节号+拍号（都是 1 起算）。"
            + "轨道上还没有声乐片段时会自动新建一个，因此可以直接往空轨道写旋律。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var array = ToolArgs.GetRequiredArray(arguments, "notes", "音符列表");
            if (array.GetArrayLength() == 0) {
                throw new AssistantToolException("notes 不能为空");
            }
            if (array.GetArrayLength() > ToolContext.MaxNotesPerCall) {
                throw new AssistantToolException(
                    $"一次最多写入 {ToolContext.MaxNotesPerCall} 个音符（收到 {array.GetArrayLength()} 个）");
            }

            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                var part = scope.Part;
                bool createdPart = false;
                int trackIndex = scope.TrackIndex;
                if (part == null) {
                    if (trackIndex < 0) {
                        throw new AssistantToolException("当前没有可用轨道，请先新建轨道");
                    }
                    if (project.parts.OfType<UVoicePart>().Any(candidate => candidate.trackNo == trackIndex))
                        throw new AssistantToolException("该轨有多个声乐片段，请指定 part，或先用 create_voice_part 新建片段再写入。");
                    part = new UVoicePart {
                        name = "Part",
                        trackNo = trackIndex,
                        position = 0,
                        Duration = project.resolution * 4,
                    };
                    commands.Add(new AddPartCommand(project, part));
                    createdPart = true;
                }

                var notes = new List<UNote>();
                foreach (var item in array.EnumerateArray()) {
                    if (item.ValueKind != JsonValueKind.Object) {
                        throw new AssistantToolException("notes 里每一项都必须是对象");
                    }
                    int tone = ToolArgs.RequireIntRange(
                        ToolArgs.GetRequiredInt(item, "tone", "音高，60 = C4"),
                        ToolContext.MinTone, ToolContext.MaxTone, "音高 tone");
                    int duration = ToolArgs.GetRequiredInt(item, "duration", "音符时长（tick）");
                    if (duration < ToolContext.MinNoteDuration) {
                        throw new AssistantToolException(
                            $"音符时长至少 {ToolContext.MinNoteDuration} tick（收到 {duration}）");
                    }
                    int position = ReadPosition(project, part, item);
                    if ((long)position + duration + part.position > 100000000) throw new AssistantToolException("音符结束位置超出工程范围。");
                    string lyric = ToolArgs.GetStringOrNull(item, "lyric") ?? EditToolSupport.DefaultLyric;
                    var note = project.CreateNote(tone, position, duration);
                    note.lyric = lyric;
                    notes.Add(note);
                }

                // AddNoteCommand 用列表里最后一个音符的 End 去撑开片段长度，
                // 所以按结束位置排序，保证最靠后的音符在末尾。
                notes.Sort((left, right) => left.End.CompareTo(right.End));
                commands.Add(new AddNoteCommand(part, notes));
                string summary = $"已在轨道 {trackIndex + 1} 写入 {notes.Count} 个音符"
                    + (createdPart ? "（新建了片段）" : string.Empty);
                return new ToolBuild(summary, commands);
            });
        }

        static int ReadPosition(UProject project, UVoicePart part, JsonElement item) {
            var bar = ToolArgs.GetIntOrNull(item, "bar");
            if (bar != null) {
                int beat = ToolArgs.GetIntOrNull(item, "beat") ?? 1;
                if (bar.Value < 1) {
                    throw new AssistantToolException($"小节号从 1 开始（收到 {bar.Value}）");
                }
                if (beat < 1) {
                    throw new AssistantToolException($"拍号从 1 开始（收到 {beat}）");
                }
                int absolute = project.timeAxis.BarBeatToTickPos(bar.Value - 1, beat - 1);
                int position = absolute - part.position;
                if (position < 0) {
                    throw new AssistantToolException(
                        $"第 {bar.Value} 小节第 {beat} 拍早于片段起点，无法写入音符");
                }
                return position;
            }
            int ticks = ToolArgs.GetRequiredInt(item, "position", "相对片段起点的 tick，或改用 bar/beat");
            if (ticks < 0) {
                throw new AssistantToolException($"音符位置不能为负（收到 {ticks}）");
            }
            return ticks;
        }
    }

    /// <summary>删除音符。默认只删选中的，需要整段删除必须显式 all=true。</summary>
    internal sealed class DeleteNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "all": {
      "type": "boolean",
      "description": "true 时删除整个片段的音符；省略时只删除选中的音符"
    }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "delete_notes",
            AssistantToolCategory.Edit,
            "删除音符",
            "删除当前选中的音符。没有选中音符时会失败并提示；要清空整段请显式传 all: true。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
                var commands = new List<UCommand> {
                    new RemoveNoteCommand(part, notes),
                };
                return new ToolBuild($"已删除 {notes.Count} 个音符", commands);
            });
        }
    }

    /// <summary>平移音符（时间 + 音高）。</summary>
    internal sealed class MoveNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "delta_ticks": { "type": "integer", "description": "时间位移（tick），负数为提前" },
    "delta_beats": { "type": "number", "description": "时间位移（拍，四分音符）" },
    "delta_semitones": { "type": "integer", "description": "音高位移（半音）" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "move_notes",
            AssistantToolCategory.Edit,
            "移动音符",
            "按时间位移或音高位移移动选中的音符。至少给出一个非零位移。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var project = scope.Project;
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
                int deltaPos = EditToolSupport.ReadDeltaTicks(project, arguments) ?? 0;
                int deltaTone = ToolArgs.GetIntOrNull(arguments, "delta_semitones") ?? 0;
                if (deltaPos == 0 && deltaTone == 0) {
                    throw new AssistantToolException("移动量为 0，请给出 delta_ticks/delta_beats 或 delta_semitones");
                }
                if (deltaPos < 0 && notes.Min(note => note.position) + deltaPos < 0) {
                    throw new AssistantToolException("移动后会有音符落到时间轴 0 之前");
                }
                CheckToneRange(notes, deltaTone);
                var commands = new List<UCommand> {
                    new MoveNoteCommand(part, notes, deltaPos, deltaTone),
                };
                return new ToolBuild(
                    $"已移动 {notes.Count} 个音符（时间 {deltaPos} tick，音高 {deltaTone} 半音）",
                    commands);
            });
        }

        internal static void CheckToneRange(IEnumerable<UNote> notes, int deltaTone) {
            if (deltaTone == 0) {
                return;
            }
            int min = notes.Min(note => note.tone) + deltaTone;
            int max = notes.Max(note => note.tone) + deltaTone;
            if (min < ToolContext.MinTone || max > ToolContext.MaxTone) {
                throw new AssistantToolException(
                    $"音高会超出 {ToolContext.MinTone}..{ToolContext.MaxTone} 的范围（结果 {min}..{max}）");
            }
        }
    }

    /// <summary>改变音符时长：相对位移或绝对时长。</summary>
    internal sealed class ResizeNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "delta_ticks": { "type": "integer", "description": "时长增量（tick）" },
    "delta_beats": { "type": "number", "description": "时长增量（拍）" },
    "duration_ticks": { "type": "integer", "minimum": 10, "description": "把每个音符设为该绝对时长（tick）" },
    "duration_beats": { "type": "number", "description": "把每个音符设为该绝对时长（拍）" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "resize_notes",
            AssistantToolCategory.Edit,
            "改变音符时长",
            "拉长或缩短选中的音符。可以给相对增量（delta_ticks/delta_beats），也可以直接给绝对时长"
            + "（duration_ticks/duration_beats）。最短 10 tick。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            return ToolContext.Run(() => {
                var project = scope.Project;
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
                var commands = new List<UCommand>();
                int? target = ReadTargetDuration(project, arguments);
                if (target != null) {
                    int duration = target.Value;
                    if (duration < ToolContext.MinNoteDuration) {
                        throw new AssistantToolException(
                            $"音符时长至少 {ToolContext.MinNoteDuration} tick（收到 {duration}）");
                    }
                    foreach (var note in notes.Where(note => note.duration != duration)) {
                        commands.Add(new ResizeNoteCommand(part, note, duration - note.duration));
                    }
                } else {
                    int delta = EditToolSupport.ReadDeltaTicks(project, arguments) ?? 0;
                    if (delta == 0) {
                        throw new AssistantToolException(
                            "没有给出时长变化，请指定 delta_ticks/delta_beats 或 duration_ticks/duration_beats");
                    }
                    if (notes.Min(note => note.duration) + delta < ToolContext.MinNoteDuration) {
                        throw new AssistantToolException(
                            $"缩短后会有音符短于 {ToolContext.MinNoteDuration} tick");
                    }
                    commands.Add(new ResizeNoteCommand(part, notes, delta));
                }
                if (commands.Count == 0) {
                    throw new AssistantToolException("这些音符的时长已经是目标值");
                }
                string summary = target != null
                    ? $"已把 {commands.Count} 个音符的时长设为 {target.Value} tick"
                    : $"已调整 {notes.Count} 个音符的时长";
                return new ToolBuild(summary, commands);
            });
        }

        static int? ReadTargetDuration(UProject project, JsonElement arguments) {
            var ticks = ToolArgs.GetIntOrNull(arguments, "duration_ticks");
            if (ticks != null) {
                return ticks;
            }
            var beats = ToolArgs.GetDoubleOrNull(arguments, "duration_beats");
            if (beats != null) {
                ToolArgs.RequireFinite(beats.Value, "duration_beats");
                return EditToolSupport.BeatsToTicks(project, beats.Value);
            }
            return null;
        }
    }

    /// <summary>整体升降调。</summary>
    internal sealed class TransposeNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "semitones": { "type": "integer", "description": "半音数，正数升调" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段（默认无选中时也作用于整个片段）" }
  },
  "required": ["semitones"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "transpose_notes",
            AssistantToolCategory.Edit,
            "整体升降调",
            "把选中的音符整体升高/降低若干半音。没有选中音符时默认作用于整个片段，"
            + "适合「整体升高半音」这类指令。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            int semitones = ToolArgs.GetRequiredInt(arguments, "semitones", "半音数");
            if (semitones == 0) {
                throw new AssistantToolException("半音数为 0，没有可执行的变化");
            }
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                MoveNotesTool.CheckToneRange(notes, semitones);
                var commands = new List<UCommand> {
                    new MoveNoteCommand(part, notes, 0, semitones),
                };
                string direction = semitones > 0 ? "升高" : "降低";
                return new ToolBuild(
                    $"已把 {notes.Count} 个音符{direction} {Math.Abs(semitones)} 个半音", commands);
            });
        }
    }

    /// <summary>改写歌词。</summary>
    internal sealed class SetLyricsTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "lyric": { "type": "string", "description": "把目标音符的歌词都改成这个值" },
    "lyrics": {
      "type": "array",
      "items": { "type": "string" },
      "description": "按音符顺序逐个指定歌词，数量必须与目标音符一致"
    },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_lyrics",
            AssistantToolCategory.Edit,
            "改写歌词",
            "修改目标音符的歌词。lyric 会把同一个值刷到所有目标音符；lyrics 则按顺序逐个写入。"
            + "没有选中音符时默认作用于整个片段。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            string? single = ToolArgs.GetStringOrNull(arguments, "lyric");
            var listElement = ToolArgs.GetArrayOrNull(arguments, "lyrics");
            if (string.IsNullOrWhiteSpace(single) && listElement == null) {
                throw new AssistantToolException("请给出 lyric（统一歌词）或 lyrics（逐个歌词）");
            }
            return ToolContext.Run(() => {
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: true);
                string[] lyrics;
                if (listElement != null) {
                    lyrics = new string[listElement.Value.GetArrayLength()];
                    int i = 0;
                    foreach (var item in listElement.Value.EnumerateArray()) {
                        if (item.ValueKind != JsonValueKind.String) {
                            throw new AssistantToolException("lyrics 里每一项都必须是字符串");
                        }
                        lyrics[i++] = item.GetString()?.Trim() ?? string.Empty;
                    }
                    if (lyrics.Length != notes.Count) {
                        throw new AssistantToolException(
                            $"lyrics 数量（{lyrics.Length}）与目标音符数量（{notes.Count}）不一致");
                    }
                } else {
                    lyrics = notes.Select(_ => single!).ToArray();
                }
                for (int i = 0; i < lyrics.Length; i++) {
                    if (string.IsNullOrWhiteSpace(lyrics[i])) {
                        throw new AssistantToolException($"第 {i + 1} 个歌词为空，音符歌词不能为空");
                    }
                }
                var commands = new List<UCommand> {
                    new ChangeNoteLyricCommand(part, notes.ToArray(), lyrics),
                };
                return new ToolBuild($"已改写 {notes.Count} 个音符的歌词", commands);
            });
        }
    }

    /// <summary>复制音符（可带时间偏移与重复次数）。</summary>
    internal sealed class DuplicateNotesTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "offset_ticks": { "type": "integer", "description": "副本相对原音符的时间偏移（tick），一拍 480" },
    "offset_beats": { "type": "number", "description": "副本相对原音符的时间偏移（拍）" },
    "count": { "type": "integer", "minimum": 1, "maximum": 64, "description": "生成几份副本，默认 1" },
    "all": { "type": "boolean", "description": "true 时作用于整个片段" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "duplicate_notes",
            AssistantToolCategory.Edit,
            "复制音符",
            "复制选中的音符并在时间上偏移。默认复制一份；count 可以生成多份等差排列的副本。"
            + "「复制音后移一拍」等价于 offset_ticks: 480。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: true);
            int count = ToolArgs.GetIntOrNull(arguments, "count") ?? 1;
            ToolArgs.RequireIntRange(count, 1, 64, "副本数量 count");
            return ToolContext.Run(() => {
                var project = scope.Project;
                var part = ToolContext.RequirePart(scope);
                var notes = ToolContext.Targets(scope, arguments, allByDefault: false);
                int offset = EditToolSupport.ReadDeltaTicks(project, arguments) ?? 0;
                if (offset == 0) {
                    throw new AssistantToolException("没有给出偏移量，请指定 offset_ticks 或 offset_beats");
                }
                if (offset < 0 && notes.Min(note => note.position) + offset < 0) {
                    throw new AssistantToolException("复制后会有音符落到时间轴 0 之前");
                }
                if (notes.Count * count > ToolContext.MaxNotesPerCall) {
                    throw new AssistantToolException(
                        $"一次最多生成 {ToolContext.MaxNotesPerCall} 个音符（当前 {notes.Count} × {count}）");
                }
                var copies = new List<UNote>();
                for (int round = 1; round <= count; round++) {
                    foreach (var note in notes) {
                        var copy = note.Clone();
                        copy.position = note.position + offset * round;
                        copies.Add(copy);
                    }
                }
                // 同上：按结束位置排序，保证片段长度按最靠后的副本撑开。
                copies.Sort((left, right) => left.End.CompareTo(right.End));
                var commands = new List<UCommand> {
                    new AddNoteCommand(part, copies),
                };
                return new ToolBuild(
                    $"已复制 {notes.Count} 个音符 × {count} 份（偏移 {offset} tick）", commands);
            });
        }
    }
}
