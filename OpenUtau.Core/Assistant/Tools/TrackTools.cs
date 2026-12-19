using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>轨道类工具的公共部分：配色名、音源、音素器查找。</summary>
    internal static class TrackToolSupport {
        /// <summary>
        /// 与 UI 侧 ThemeManager.TrackColors 保持一致的配色名。Core 层不能引用 UI 的 ThemeManager，
        /// 所以这里只做名字校验，具体颜色由 UI 按名字解析。
        /// </summary>
        public static readonly string[] ColorNames = {
            "Pink", "Red", "Orange", "Yellow", "Light Green", "Green",
            "Light Blue", "Blue", "Purple",
            "Pink2", "Red2", "Orange2", "Yellow2", "Light Green2", "Green2",
            "Light Blue2", "Blue2", "Purple2",
        };

        static readonly (string Alias, string Name)[] ColorAliases = {
            ("粉", "Pink"),
            ("粉红", "Pink"),
            ("红", "Red"),
            ("橙", "Orange"),
            ("橘", "Orange"),
            ("黄", "Yellow"),
            ("浅绿", "Light Green"),
            ("绿", "Green"),
            ("浅蓝", "Light Blue"),
            ("蓝", "Blue"),
            ("紫", "Purple"),
        };

        public static string RequireColor(string text) {
            string key = text.Trim();
            var byName = ColorNames.FirstOrDefault(
                name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, key.Replace(" ", string.Empty),
                        StringComparison.OrdinalIgnoreCase));
            if (byName != null) {
                return byName;
            }
            var alias = ColorAliases.FirstOrDefault(
                pair => key.Equals(pair.Alias, StringComparison.Ordinal)
                    || key.StartsWith(pair.Alias, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(alias.Name)) {
                return alias.Name;
            }
            throw new AssistantToolException(
                $"未知轨道配色：{text}（可用：{string.Join("/", ColorNames)}）");
        }

        public static USinger RequireSinger(string text) {
            var singers = SingerManager.Inst.Singers.Values.ToList();
            if (singers.Count == 0) {
                throw new AssistantToolException("还没有安装任何音源，请先在音源管理器里安装音源");
            }
            string key = text.Trim();
            var match = singers.FirstOrDefault(
                    singer => string.Equals(singer.Id, key, StringComparison.OrdinalIgnoreCase))
                ?? singers.FirstOrDefault(
                    singer => string.Equals(singer.Name, key, StringComparison.OrdinalIgnoreCase))
                ?? singers.FirstOrDefault(
                    singer => string.Equals(singer.LocalizedName, key,
                        StringComparison.OrdinalIgnoreCase))
                ?? singers.FirstOrDefault(
                    singer => singer.Name.Contains(key, StringComparison.OrdinalIgnoreCase))
                ?? singers.FirstOrDefault(
                    singer => singer.LocalizedName.Contains(key, StringComparison.OrdinalIgnoreCase));
            if (match == null) {
                throw new AssistantToolException(
                    $"没有找到音源：{text}（已安装 {singers.Count} 个，名字需要与音源管理器里一致）");
            }
            return match;
        }

        public static Phonemizer RequirePhonemizer(string text) {
            var factories = PhonemizerFactory.GetAll() ?? Array.Empty<PhonemizerFactory>();
            if (factories.Length == 0) {
                throw new AssistantToolException("还没有加载任何音素器");
            }
            string key = text.Trim();
            var match = factories.FirstOrDefault(
                    factory => string.Equals(factory.tag, key, StringComparison.OrdinalIgnoreCase))
                ?? factories.FirstOrDefault(
                    factory => string.Equals(factory.name, key, StringComparison.OrdinalIgnoreCase))
                ?? factories.FirstOrDefault(
                    factory => string.Equals(factory.type.FullName, key,
                        StringComparison.OrdinalIgnoreCase))
                ?? factories.FirstOrDefault(
                    factory => factory.name.Contains(key, StringComparison.OrdinalIgnoreCase))
                ?? factories.FirstOrDefault(
                    factory => factory.tag.Contains(key, StringComparison.OrdinalIgnoreCase));
            if (match == null) {
                var available = factories
                    .Select(factory => $"{factory.tag}/{factory.name}")
                    .OrderBy(item => item, StringComparer.Ordinal)
                    .ToArray();
                throw new AssistantToolException(
                    $"没有找到音素器：{text}（可用：{string.Join("、", available)}）");
            }
            return match.Create();
        }
    }

    /// <summary>新建轨道。</summary>
    internal sealed class AddTrackTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "name": { "type": "string", "description": "轨道名，省略时自动生成 TrackN" },
    "singer": { "type": "string", "description": "音源名或 Id" },
    "phonemizer": { "type": "string", "description": "音素器 tag 或名称，如 Japanese VCV" },
    "color": { "type": "string", "description": "配色名，如 Blue/Red/Pink" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "add_track",
            AssistantToolCategory.Track,
            "新建轨道",
            "在工程末尾新建一条轨道，可同时指定名字、音源、音素器与配色。返回新轨道的索引。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = ProjectToolSupport.RequireProject();
            var name = ToolArgs.GetStringOrNull(arguments, "name");
            var singerName = ToolArgs.GetStringOrNull(arguments, "singer");
            var phonemizerName = ToolArgs.GetStringOrNull(arguments, "phonemizer");
            var colorName = ToolArgs.GetStringOrNull(arguments, "color");
            // 先做全部校验，任何一项失败都不落盘。
            USinger? singer = string.IsNullOrWhiteSpace(singerName)
                ? null : TrackToolSupport.RequireSinger(singerName!);
            Phonemizer? phonemizer = string.IsNullOrWhiteSpace(phonemizerName)
                ? null : TrackToolSupport.RequirePhonemizer(phonemizerName!);
            string? color = string.IsNullOrWhiteSpace(colorName)
                ? null : TrackToolSupport.RequireColor(colorName!);
            return ToolContext.Run(() => {
                int index = project.tracks.Count;
                var track = new UTrack(project) { TrackNo = index };
                if (!string.IsNullOrWhiteSpace(name)) {
                    track.TrackName = name!.Trim();
                }
                if (singer != null) {
                    track.Singer = singer;
                }
                if (phonemizer != null) {
                    track.Phonemizer = phonemizer;
                }
                if (color != null) {
                    track.TrackColor = color;
                }
                var commands = new List<UCommand> { new AddTrackCommand(project, track) };
                return new ToolBuild(
                    $"已在第 {index + 1} 轨新建轨道「{track.TrackName}」", commands);
            });
        }
    }

    /// <summary>删除轨道。</summary>
    internal sealed class RemoveTrackTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算；省略时用当前轨道" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "remove_track",
            AssistantToolCategory.Track,
            "删除轨道",
            "删除指定轨道及其上的所有片段。不允许删除最后一条轨道。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var track = ToolContext.RequireTrack(scope);
            if (project.tracks.Count <= 1) {
                throw new AssistantToolException("不能删除最后一条轨道");
            }
            int index = project.tracks.IndexOf(track);
            return ToolContext.Run(() => {
                var commands = new List<UCommand> { new RemoveTrackCommand(project, track) };
                return new ToolBuild($"已删除轨道 {index + 1}「{track.TrackName}」", commands);
            });
        }
    }

    /// <summary>重命名轨道。</summary>
    internal sealed class RenameTrackTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "name": { "type": "string", "description": "新的轨道名" }
  },
  "required": ["name"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "rename_track",
            AssistantToolCategory.Track,
            "重命名轨道",
            "修改轨道名，最长 64 个字符。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var track = ToolContext.RequireTrack(scope);
            string name = ToolArgs.GetRequiredString(arguments, "name", "新的轨道名");
            if (name.Length > 64) {
                throw new AssistantToolException($"轨道名最长 64 个字符（收到 {name.Length} 个）");
            }
            return ToolContext.Run(() => {
                var commands = new List<UCommand> {
                    new RenameTrackCommand(project, track, name),
                };
                return new ToolBuild($"已把轨道 {project.tracks.IndexOf(track) + 1} 改名为「{name}」",
                    commands);
            });
        }
    }

    /// <summary>更换轨道音源。</summary>
    internal sealed class SetTrackSingerTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "singer": { "type": "string", "description": "音源名或 Id" }
  },
  "required": ["singer"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_singer",
            AssistantToolCategory.Track,
            "更换音源",
            "把指定轨道换成另一个已安装的音源，按 Id、名字或本地化名字匹配。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var track = ToolContext.RequireTrack(scope);
            var singer = TrackToolSupport.RequireSinger(
                ToolArgs.GetRequiredString(arguments, "singer", "音源名或 Id"));
            return ToolContext.Run(() => {
                var commands = new List<UCommand> {
                    new TrackChangeSingerCommand(project, track, singer),
                };
                return new ToolBuild(
                    $"轨道 {project.tracks.IndexOf(track) + 1} 已换成音源「{singer.Name}」", commands);
            });
        }
    }

    /// <summary>Switch only the renderer of one explicit or selected voice track.</summary>
    internal sealed class SetTrackRendererTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new(
            "set_track_renderer", AssistantToolCategory.Track, "切换音轨渲染器",
            "设置某条音轨的渲染器。先用 get_project_info 查询该音轨的 supported_renderers；default 使用该音源类型的默认值。"
            + "如未提供轨道索引，必须有选中的声乐片段。不会改变全局默认设置。",
            """{"type":"object","properties":{"track":{"type":"integer","minimum":0,"description":"从 0 开始的轨道索引；省略时使用选中的声乐片段所在轨道"},"renderer":{"type":"string","description":"兼容的渲染器 ID，例如 CLASSIC、WORLDLINE-R、WORLDLINE-R1.1，或 default"}},"required":["renderer"],"additionalProperties":false}""");

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var project = DocManager.Inst.Project;
            if (project == null) throw new AssistantToolException("当前没有打开的工程。");
            int index;
            if (ToolArgs.Has(arguments, "track")) {
                var raw = arguments.GetProperty("track");
                if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out index))
                    throw new AssistantToolException("轨道索引必须是 0 起算的整数。");
            } else {
                var context = ToolContext.Current;
                var target = ReferenceEquals(context.Project, project) ? context.Track : null;
                if (target == null && project.tracks.Count == 1) target = project.tracks[0];
                if (target == null) throw new AssistantToolException("请指定要调整的音轨索引，无需打开钢琴卷帘。");
                index = project.tracks.IndexOf(target);
            }
            if ((uint)index >= (uint)project.tracks.Count) throw new AssistantToolException("轨道索引超出范围。");
            var track = project.tracks[index];
            if (track.Singer is not { Found: true } singer)
                throw new AssistantToolException("先为目标音轨分配一个已安装的音源，再切换渲染器。");
            var supported = Renderers.GetSupportedRenderers(singer.SingerType);
            string requested = ToolArgs.GetRequiredString(arguments, "renderer", "渲染器").Trim();
            if (supported.Length == 0) throw new AssistantToolException("此音源没有可选渲染器。");
            string? renderer = requested.Equals("default", StringComparison.OrdinalIgnoreCase) || requested == "默认"
                ? Renderers.GetDefaultRenderer(singer.SingerType)
                : supported.FirstOrDefault(id => id.Equals(requested, StringComparison.OrdinalIgnoreCase));
            if (renderer == null) throw new AssistantToolException($"音源「{singer.Name}」不支持 {requested}。可用：{string.Join("、", supported)}。");
            if (renderer == track.RendererSettings.renderer) return AssistantToolResult.Success($"第 {index + 1} 轨已在使用 {renderer}，未修改。");
            var settings = track.RendererSettings.Clone();
            settings.renderer = renderer;
            return ToolContext.Run(() => new ToolBuild($"第 {index + 1} 轨的渲染器已切换为 {renderer}。",
                new TrackChangeRenderSettingCommand(project, track, settings)));
        }
    }

    /// <summary>设置轨道配色。</summary>
    internal sealed class SetTrackColorTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "color": {
      "type": "string",
      "description": "配色名：Pink/Red/Orange/Yellow/Light Green/Green/Light Blue/Blue/Purple（可加 2 变体）"
    }
  },
  "required": ["color"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_color",
            AssistantToolCategory.Track,
            "设置轨道配色",
            "设置轨道配色名。支持 Pink/Red/Orange/Yellow/Light Green/Green/Light Blue/Blue/Purple"
            + " 及其 2 号变体，也接受「红」「蓝」这类中文简称。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var track = ToolContext.RequireTrack(scope);
            string color = TrackToolSupport.RequireColor(
                ToolArgs.GetRequiredString(arguments, "color", "配色名"));
            return ToolContext.Run(() => {
                var commands = new List<UCommand> {
                    new ChangeTrackColorCommand(project, track, color),
                };
                return new ToolBuild(
                    $"轨道 {project.tracks.IndexOf(track) + 1} 配色已设为 {color}", commands);
            });
        }
    }

    /// <summary>更换轨道音素器。</summary>
    internal sealed class SetTrackPhonemizerTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "phonemizer": { "type": "string", "description": "音素器 tag 或名称，如 Japanese VCV" }
  },
  "required": ["phonemizer"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_phonemizer",
            AssistantToolCategory.Track,
            "更换音素器",
            "把指定轨道换成另一个音素器，按 tag、名称或类型名匹配。换错会让歌词变成无法发声的符号。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var project = scope.Project;
            var track = ToolContext.RequireTrack(scope);
            var phonemizer = TrackToolSupport.RequirePhonemizer(
                ToolArgs.GetRequiredString(arguments, "phonemizer", "音素器 tag 或名称"));
            return ToolContext.Run(() => {
                var commands = new List<UCommand> {
                    new TrackChangePhonemizerCommand(project, track, phonemizer),
                };
                return new ToolBuild(
                    $"轨道 {project.tracks.IndexOf(track) + 1} 已换成音素器「{phonemizer.Name}」",
                    commands);
            });
        }
    }
}
