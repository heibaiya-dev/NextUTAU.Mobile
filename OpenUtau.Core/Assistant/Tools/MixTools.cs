using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.SignalChain.Effects;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>轨道推子（dB）。Core 里没有现成的命令，这里补一个可撤销的实现。</summary>
    internal sealed class SetTrackVolumeCommand : UCommand {
        readonly UTrack track;
        readonly double newValue;
        readonly double oldValue;

        public SetTrackVolumeCommand(UTrack track, double volume) {
            this.track = track;
            newValue = volume;
            oldValue = track.Volume;
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions { SkipTiming = true };
        public override void Execute() => track.Volume = newValue;
        public override void Unexecute() => track.Volume = oldValue;
        public override string ToString() => "Change track volume";
    }

    /// <summary>轨道声像（-1 左 .. +1 右）。</summary>
    internal sealed class SetTrackPanCommand : UCommand {
        readonly UTrack track;
        readonly double newValue;
        readonly double oldValue;

        public SetTrackPanCommand(UTrack track, double pan) {
            this.track = track;
            newValue = pan;
            oldValue = track.Pan;
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions { SkipTiming = true };
        public override void Execute() => track.Pan = newValue;
        public override void Unexecute() => track.Pan = oldValue;
        public override string ToString() => "Change track pan";
    }

    /// <summary>轨道静音。改完会重算全部轨道的有效静音状态（独奏优先）。</summary>
    internal sealed class SetTrackMuteCommand : UCommand {
        readonly UProject project;
        readonly UTrack track;
        readonly bool newValue;
        readonly bool oldValue;
        readonly bool[] oldMuted;

        public SetTrackMuteCommand(UProject project, UTrack track, bool mute) {
            this.project = project;
            this.track = track;
            newValue = mute;
            oldValue = track.Mute;
            oldMuted = project.tracks.Select(item => item.Muted).ToArray();
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions { SkipTiming = true };

        public override void Execute() {
            track.Mute = newValue;
            ToolContext.RefreshMuted(project);
        }

        public override void Unexecute() {
            track.Mute = oldValue;
            for (int i = 0; i < project.tracks.Count && i < oldMuted.Length; i++) {
                project.tracks[i].Muted = oldMuted[i];
            }
        }

        public override string ToString() => "Change track mute";
    }

    /// <summary>轨道独奏。改完会重算全部轨道的有效静音状态。</summary>
    internal sealed class SetTrackSoloCommand : UCommand {
        readonly UProject project;
        readonly UTrack track;
        readonly bool newValue;
        readonly bool oldValue;
        readonly bool[] oldMuted;

        public SetTrackSoloCommand(UProject project, UTrack track, bool solo) {
            this.project = project;
            this.track = track;
            newValue = solo;
            oldValue = track.Solo;
            oldMuted = project.tracks.Select(item => item.Muted).ToArray();
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions { SkipTiming = true };

        public override void Execute() {
            track.Solo = newValue;
            ToolContext.RefreshMuted(project);
        }

        public override void Unexecute() {
            track.Solo = oldValue;
            for (int i = 0; i < project.tracks.Count && i < oldMuted.Length; i++) {
                project.tracks[i].Muted = oldMuted[i];
            }
        }

        public override string ToString() => "Change track solo";
    }

    /// <summary>替换整条轨道的混音 FX 状态（null 表示彻底关闭这条链）。</summary>
    /// <summary>混音类工具的公共部分：目标轨道集合、预设表。</summary>
    internal static class MixToolSupport {
        public const double MinVolumeDb = -24;
        public const double MaxVolumeDb = 24;

        /// <summary>按 all_tracks 决定作用的轨道集合。</summary>
        public static List<UTrack> Tracks(ToolScope scope, JsonElement arguments) {
            if (ToolArgs.GetBool(arguments, "all_tracks", false)) {
                if (scope.Project.tracks.Count == 0) {
                    throw new AssistantToolException("当前工程里没有轨道");
                }
                return scope.Project.tracks.ToList();
            }
            return new List<UTrack> { ToolContext.RequireTrack(scope) };
        }

        public static string Describe(UProject project, IReadOnlyList<UTrack> tracks, string action) {
            if (tracks.Count == 1) {
                int index = project.tracks.IndexOf(tracks[0]);
                return $"{action}（轨道 {index + 1}「{tracks[0].TrackName}」）";
            }
            return $"{action}（共 {tracks.Count} 条轨道）";
        }

        public static void ApplyEqPreset(UMixFx fx, string preset) {
            if (!FxPresets.Eq.TryGetValue(preset, out var eq)) {
                throw new AssistantToolException(
                    $"未知 EQ 预设：{preset}（可用：{string.Join(", ", FxPresets.EqPresetNames)}）");
            }
            fx.EqPreset = preset;
            fx.EqLowDb = eq.LowDb;
            fx.EqMidFreq = eq.MidFreq;
            fx.EqMidDb = eq.MidDb;
            fx.EqHighDb = eq.HighDb;
        }

        public static void ApplyCompPreset(UMixFx fx, string preset) {
            if (!FxPresets.Comp.TryGetValue(preset, out var comp)) {
                throw new AssistantToolException(
                    $"未知压缩预设：{preset}（可用：{string.Join(", ", FxPresets.CompPresetNames)}）");
            }
            fx.CompPreset = preset;
            fx.CompThresholdDb = comp.ThresholdDb;
            fx.CompRatio = comp.Ratio;
            fx.CompMakeupDb = comp.MakeupDb;
        }

        public static void ApplyReverbPreset(UMixFx fx, string preset) {
            if (!FxPresets.Reverb.TryGetValue(preset, out var reverb)) {
                throw new AssistantToolException(
                    $"未知混响预设：{preset}（可用：{string.Join(", ", FxPresets.ReverbPresetNames)}）");
            }
            fx.ReverbPreset = preset;
            fx.ReverbSize = reverb.RoomSize;
            fx.ReverbDamp = reverb.Damp;
            fx.ReverbWet = reverb.Wet;
            fx.ReverbPreDelayMs = reverb.PreDelayMs;
        }

        public static string NormalizePresetKey(string name) => name.Trim().ToLowerInvariant();
    }

    /// <summary>轨道音量。</summary>
    internal sealed class SetTrackVolumeTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "db": { "type": "number", "minimum": -24, "maximum": 24, "description": "推子音量（dB）" },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道" }
  },
  "required": ["db"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_volume",
            AssistantToolCategory.Mix,
            "轨道音量",
            "设置轨道推子音量，单位 dB，范围 -24..+24。all_tracks 为 true 时一次设置所有轨道。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            double db = ToolArgs.RequireRange(
                ToolArgs.GetRequiredDouble(arguments, "db", "推子音量（dB）"),
                MixToolSupport.MinVolumeDb, MixToolSupport.MaxVolumeDb, "轨道音量 db");
            var tracks = MixToolSupport.Tracks(scope, arguments);
            var project = scope.Project;
            return ToolContext.Run(() => {
                var commands = tracks
                    .Select(track => (UCommand)new SetTrackVolumeCommand(track, db))
                    .ToList();
                return new ToolBuild(
                    MixToolSupport.Describe(project, tracks, $"已把音量设为 {ToolArgs.Format(db)} dB"),
                    commands);
            }, after: () => {
                foreach (var track in tracks) {
                    int index = project.tracks.IndexOf(track);
                    if (index >= 0) {
                        DocManager.Inst.ExecuteCmd(
                            new VolumeChangeNotification(index, track.Muted ? -24 : track.Volume));
                    }
                }
            });
        }
    }

    /// <summary>轨道声像。</summary>
    internal sealed class SetTrackPanTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "pan": { "type": "number", "minimum": -1, "maximum": 1, "description": "-1 全左，0 居中，+1 全右" },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道" }
  },
  "required": ["pan"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_pan",
            AssistantToolCategory.Mix,
            "轨道声像",
            "设置轨道声像，-1 全左、0 居中、+1 全右。all_tracks 为 true 时一次设置所有轨道。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            double pan = ToolArgs.RequireRange(
                ToolArgs.GetRequiredDouble(arguments, "pan", "声像，-1..+1"),
                -1, 1, "轨道声像 pan");
            var tracks = MixToolSupport.Tracks(scope, arguments);
            var project = scope.Project;
            return ToolContext.Run(() => {
                var commands = tracks
                    .Select(track => (UCommand)new SetTrackPanCommand(track, pan))
                    .ToList();
                return new ToolBuild(
                    MixToolSupport.Describe(project, tracks, $"已把声像设为 {ToolArgs.Format(pan)}"),
                    commands);
            }, after: () => {
                foreach (var track in tracks) {
                    int index = project.tracks.IndexOf(track);
                    if (index >= 0) {
                        DocManager.Inst.ExecuteCmd(new PanChangeNotification(index, track.Pan));
                    }
                }
            });
        }
    }

    /// <summary>轨道静音。</summary>
    internal sealed class SetTrackMuteTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "mute": { "type": "boolean", "description": "true 静音，false 取消静音" },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道" }
  },
  "required": ["mute"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_mute",
            AssistantToolCategory.Mix,
            "轨道静音",
            "静音或取消静音指定轨道；会自动重算独奏带来的连带静音。all_tracks 为 true 时作用于所有轨道。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            bool mute = ToolArgs.GetRequiredBool(arguments, "mute", "是否静音");
            var tracks = MixToolSupport.Tracks(scope, arguments);
            var project = scope.Project;
            return ToolContext.Run(() => {
                var commands = tracks
                    .Select(track => (UCommand)new SetTrackMuteCommand(project, track, mute))
                    .ToList();
                string action = mute ? "已静音" : "已取消静音";
                return new ToolBuild(MixToolSupport.Describe(project, tracks, action), commands);
            });
        }
    }

    /// <summary>轨道独奏。</summary>
    internal sealed class SetTrackSoloTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "solo": { "type": "boolean", "description": "true 独奏，false 取消独奏" },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道（常用来一键取消独奏）" }
  },
  "required": ["solo"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_track_solo",
            AssistantToolCategory.Mix,
            "轨道独奏",
            "独奏或取消独奏指定轨道；有独奏时其余轨道自动静音。all_tracks 为 true 时作用于所有轨道。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            bool solo = ToolArgs.GetRequiredBool(arguments, "solo", "是否独奏");
            var tracks = MixToolSupport.Tracks(scope, arguments);
            var project = scope.Project;
            return ToolContext.Run(() => {
                var commands = tracks
                    .Select(track => (UCommand)new SetTrackSoloCommand(project, track, solo))
                    .ToList();
                string action = solo ? "已独奏" : "已取消独奏";
                return new ToolBuild(MixToolSupport.Describe(project, tracks, action), commands);
            });
        }
    }

    /// <summary>逐项设置混音 FX：EQ / 压缩 / 混响。</summary>
    internal sealed class SetMixFxTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "enabled": { "type": "boolean", "description": "整条 FX 链的总开关；给了任意 FX 参数且未指定时会自动打开" },
    "eq_enabled": { "type": "boolean" },
    "comp_enabled": { "type": "boolean" },
    "reverb_enabled": { "type": "boolean" },
    "eq_preset": {
      "type": "string",
      "enum": ["off", "vocal_air", "warm", "demud", "telephone"],
      "description": "EQ 预设，会同时写入对应的频段参数"
    },
    "comp_preset": {
      "type": "string",
      "enum": ["off", "gentle", "pop", "limit"],
      "description": "压缩预设，会同时写入阈值/比例/补偿"
    },
    "reverb_preset": {
      "type": "string",
      "enum": ["off", "small_room", "vocal_plate", "hall", "ambient"],
      "description": "混响预设，会同时写入空间/阻尼/湿声/预延迟"
    },
    "eq_low_db": { "type": "number", "minimum": -24, "maximum": 24, "description": "低频增益（dB）" },
    "eq_mid_freq": { "type": "number", "minimum": 20, "maximum": 20000, "description": "中频中心频率（Hz）" },
    "eq_mid_db": { "type": "number", "minimum": -24, "maximum": 24, "description": "中频增益（dB）" },
    "eq_high_db": { "type": "number", "minimum": -24, "maximum": 24, "description": "高频增益（dB）" },
    "comp_threshold_db": {
      "type": "number",
      "minimum": -60,
      "maximum": 0,
      "description": "压缩阈值（dB）"
    },
    "comp_ratio": { "type": "number", "minimum": 1, "maximum": 20, "description": "压缩比" },
    "comp_makeup_db": { "type": "number", "minimum": 0, "maximum": 24, "description": "补偿增益（dB）" },
    "reverb_size": {
      "type": "number",
      "minimum": 0,
      "maximum": 100,
      "description": "空间大小 0..1（也接受 0..100 的百分比）"
    },
    "reverb_damp": {
      "type": "number",
      "minimum": 0,
      "maximum": 100,
      "description": "高频阻尼 0..1（也接受 0..100 的百分比）"
    },
    "reverb_wet": {
      "type": "number",
      "minimum": 0,
      "maximum": 100,
      "description": "湿声比例 0..1（也接受 0..100 的百分比，20 = 0.2）"
    },
    "reverb_predelay_ms": {
      "type": "number",
      "minimum": 0,
      "maximum": 200,
      "description": "混响预延迟（毫秒）"
    },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道" }
  },
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "set_mix_fx",
            AssistantToolCategory.Mix,
            "轨道精修（混音 FX）",
            "逐项设置轨道后处理：EQ（低/中/高频）、压缩（阈值/比例/补偿）、混响（空间/阻尼/湿声/预延迟）。"
            + "也可以用预设名一次性写入某个模块的参数。只改传进来的字段。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            var tracks = MixToolSupport.Tracks(scope, arguments);
            var patch = MixFxPatch.Read(arguments);
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                foreach (var track in tracks) {
                    var fx = track.MixFx?.Clone() ?? new UMixFx();
                    patch.Apply(fx);
                    commands.Add(new ChangeMixFxCommand(scope.Project, track, fx));
                }
                return new ToolBuild(
                    MixToolSupport.Describe(scope.Project, tracks, $"已更新混音 FX：{patch.Describe()}"),
                    commands);
            });
        }
    }

    /// <summary>按组合预设一次性配置混音 FX。</summary>
    internal sealed class ApplyMixPresetTool : AssistantToolBase {
        const string Schema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "properties": {
    "track": { "type": "integer", "minimum": 0, "description": "轨道索引，0 起算" },
    "preset": {
      "type": "string",
      "enum": [
        "vocal_air",
        "clean",
        "warm",
        "broadcast",
        "small_room",
        "vocal_plate",
        "hall",
        "ambient",
        "power",
        "whisper",
        "off"
      ],
      "description": "组合预设：EQ + 压缩 + 混响一起套用"
    },
    "all_tracks": { "type": "boolean", "description": "true 时作用于所有轨道" }
  },
  "required": ["preset"],
  "additionalProperties": false
}
""";

        public override AssistantToolSpec Spec { get; } = new AssistantToolSpec(
            "apply_mix_preset",
            AssistantToolCategory.Mix,
            "套用混音预设",
            "一次性套用 EQ + 压缩 + 混响的组合预设：vocal_air（人声空气感）、clean（干净贴耳）、"
            + "warm（暖）、broadcast（广播感）、small_room / vocal_plate / hall / ambient（混响空间）、"
            + "power（有力）、whisper（气声耳语）、off（全关）。",
            Schema);

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            var scope = ToolContext.Resolve(arguments, requirePart: false);
            string preset = MixToolSupport.NormalizePresetKey(
                ToolArgs.GetRequiredString(arguments, "preset", "组合预设名"));
            var tracks = MixToolSupport.Tracks(scope, arguments);
            return ToolContext.Run(() => {
                var commands = new List<UCommand>();
                foreach (var track in tracks) {
                    var fx = BuildPreset(preset);
                    commands.Add(new ChangeMixFxCommand(scope.Project, track, fx));
                }
                return new ToolBuild(
                    MixToolSupport.Describe(scope.Project, tracks, $"已套用混音预设 {preset}"),
                    commands);
            });
        }

        static UMixFx BuildPreset(string preset) {
            switch (preset) {
                case "off":
                    return new UMixFx {
                        Enabled = false,
                        EqEnabled = false,
                        CompEnabled = false,
                        ReverbEnabled = false,
                    };
                case "vocal_air":
                    return Combine("vocal_air", "gentle", "small_room");
                case "clean":
                    return Combine("demud", "gentle", "off");
                case "warm":
                    return Combine("warm", "gentle", "off");
                case "broadcast":
                    return Combine("vocal_air", "pop", "off");
                case "small_room":
                    return Combine("off", "off", "small_room");
                case "vocal_plate":
                    return Combine("vocal_air", "gentle", "vocal_plate");
                case "hall":
                    return Combine("off", "off", "hall");
                case "ambient":
                    return Combine("off", "off", "ambient");
                case "power":
                    return Combine("warm", "pop", "vocal_plate");
                case "whisper":
                    return Combine("vocal_air", "gentle", "vocal_plate");
                default:
                    throw new AssistantToolException(
                        $"未知组合预设：{preset}（可用 vocal_air/clean/warm/broadcast/small_room/"
                        + "vocal_plate/hall/ambient/power/whisper/off）");
            }
        }

        static UMixFx Combine(string eq, string comp, string reverb) {
            var fx = new UMixFx {
                Enabled = true,
                EqEnabled = eq != FxPresets.Off,
                CompEnabled = comp != FxPresets.Off,
                ReverbEnabled = reverb != FxPresets.Off,
            };
            MixToolSupport.ApplyEqPreset(fx, eq);
            MixToolSupport.ApplyCompPreset(fx, comp);
            MixToolSupport.ApplyReverbPreset(fx, reverb);
            return fx;
        }
    }

    /// <summary>set_mix_fx 的参数补丁：先校验，再套用到 UMixFx。</summary>
    internal sealed class MixFxPatch {
        bool? enabled;
        bool? eqEnabled;
        bool? compEnabled;
        bool? reverbEnabled;
        string? eqPreset;
        string? compPreset;
        string? reverbPreset;
        double? eqLowDb;
        double? eqMidFreq;
        double? eqMidDb;
        double? eqHighDb;
        double? compThresholdDb;
        double? compRatio;
        double? compMakeupDb;
        double? reverbSize;
        double? reverbDamp;
        double? reverbWet;
        double? reverbPreDelayMs;

        public static MixFxPatch Read(JsonElement arguments) {
            var patch = new MixFxPatch {
                enabled = ToolArgs.GetBoolOrNull(arguments, "enabled"),
                eqEnabled = ToolArgs.GetBoolOrNull(arguments, "eq_enabled"),
                compEnabled = ToolArgs.GetBoolOrNull(arguments, "comp_enabled"),
                reverbEnabled = ToolArgs.GetBoolOrNull(arguments, "reverb_enabled"),
                eqPreset = ReadPreset(arguments, "eq_preset"),
                compPreset = ReadPreset(arguments, "comp_preset"),
                reverbPreset = ReadPreset(arguments, "reverb_preset"),
                eqLowDb = ReadRange(arguments, "eq_low_db", -24, 24, "低频增益（dB）"),
                eqMidFreq = ReadRange(arguments, "eq_mid_freq", 20, 20000, "中频中心频率（Hz）"),
                eqMidDb = ReadRange(arguments, "eq_mid_db", -24, 24, "中频增益（dB）"),
                eqHighDb = ReadRange(arguments, "eq_high_db", -24, 24, "高频增益（dB）"),
                compThresholdDb = ReadRange(arguments, "comp_threshold_db", -60, 0, "压缩阈值（dB）"),
                compRatio = ReadRange(arguments, "comp_ratio", 1, 20, "压缩比"),
                compMakeupDb = ReadRange(arguments, "comp_makeup_db", 0, 24, "补偿增益（dB）"),
                reverbSize = ReadRatio(arguments, "reverb_size", "混响空间大小"),
                reverbDamp = ReadRatio(arguments, "reverb_damp", "混响阻尼"),
                reverbWet = ReadRatio(arguments, "reverb_wet", "混响湿声比例"),
                reverbPreDelayMs = ReadRange(arguments, "reverb_predelay_ms", 0, 200,
                    "混响预延迟（毫秒）"),
            };
            if (patch.IsEmpty()) {
                throw new AssistantToolException("没有给出任何混音 FX 参数");
            }
            return patch;
        }

        static string? ReadPreset(JsonElement arguments, string name) {
            var preset = ToolArgs.GetStringOrNull(arguments, name);
            return preset == null ? null : MixToolSupport.NormalizePresetKey(preset);
        }

        static double? ReadRange(JsonElement arguments, string name, double min, double max,
                string display) {
            var value = ToolArgs.GetDoubleOrNull(arguments, name);
            return value == null ? null : ToolArgs.RequireRange(value.Value, min, max, display);
        }

        /// <summary>
        /// 0..1 的比例参数。写入方常把它写成百分比（如 20 表示 20%），
        /// 所以大于 1 且不超过 100 时按百分比换算，避免因为单位不同整条调用失败。
        /// </summary>
        static double? ReadRatio(JsonElement arguments, string name, string display) {
            var value = ToolArgs.GetDoubleOrNull(arguments, name);
            if (value == null) {
                return null;
            }
            double ratio = value.Value;
            ToolArgs.RequireFinite(ratio, display);
            if (ratio > 1 && ratio <= 100) {
                ratio /= 100;
            }
            return ToolArgs.RequireRange(ratio, 0, 1, display);
        }

        bool IsEmpty() {
            return enabled == null && eqEnabled == null && compEnabled == null
                && reverbEnabled == null && eqPreset == null && compPreset == null
                && reverbPreset == null && eqLowDb == null && eqMidFreq == null
                && eqMidDb == null && eqHighDb == null && compThresholdDb == null
                && compRatio == null && compMakeupDb == null && reverbSize == null
                && reverbDamp == null && reverbWet == null && reverbPreDelayMs == null;
        }

        /// <summary>把补丁套到目标 FX 上。总开关：显式优先，否则有任何 FX 参数就自动打开。</summary>
        public void Apply(UMixFx fx) {
            if (eqPreset != null) {
                MixToolSupport.ApplyEqPreset(fx, eqPreset);
            }
            if (compPreset != null) {
                MixToolSupport.ApplyCompPreset(fx, compPreset);
            }
            if (reverbPreset != null) {
                MixToolSupport.ApplyReverbPreset(fx, reverbPreset);
            }
            if (eqLowDb != null) {
                fx.EqLowDb = eqLowDb.Value;
            }
            if (eqMidFreq != null) {
                fx.EqMidFreq = eqMidFreq.Value;
            }
            if (eqMidDb != null) {
                fx.EqMidDb = eqMidDb.Value;
            }
            if (eqHighDb != null) {
                fx.EqHighDb = eqHighDb.Value;
            }
            if (compThresholdDb != null) {
                fx.CompThresholdDb = compThresholdDb.Value;
            }
            if (compRatio != null) {
                fx.CompRatio = compRatio.Value;
            }
            if (compMakeupDb != null) {
                fx.CompMakeupDb = compMakeupDb.Value;
            }
            if (reverbSize != null) {
                fx.ReverbSize = reverbSize.Value;
            }
            if (reverbDamp != null) {
                fx.ReverbDamp = reverbDamp.Value;
            }
            if (reverbWet != null) {
                fx.ReverbWet = reverbWet.Value;
            }
            if (reverbPreDelayMs != null) {
                fx.ReverbPreDelayMs = reverbPreDelayMs.Value;
            }
            if (eqEnabled != null) {
                fx.EqEnabled = eqEnabled.Value;
            }
            if (compEnabled != null) {
                fx.CompEnabled = compEnabled.Value;
            }
            if (reverbEnabled != null) {
                fx.ReverbEnabled = reverbEnabled.Value;
            }
            fx.Enabled = enabled ?? true;
        }

        public string Describe() {
            var parts = new List<string>();
            if (eqPreset != null) {
                parts.Add($"EQ 预设 {eqPreset}");
            }
            if (compPreset != null) {
                parts.Add($"压缩预设 {compPreset}");
            }
            if (reverbPreset != null) {
                parts.Add($"混响预设 {reverbPreset}");
            }
            if (eqLowDb != null || eqMidFreq != null || eqMidDb != null || eqHighDb != null) {
                parts.Add("EQ 参数");
            }
            if (compThresholdDb != null || compRatio != null || compMakeupDb != null) {
                parts.Add("压缩参数");
            }
            if (reverbSize != null || reverbDamp != null || reverbWet != null
                || reverbPreDelayMs != null) {
                parts.Add("混响参数");
            }
            if (enabled != null) {
                parts.Add(enabled.Value ? "打开 FX 链" : "关闭 FX 链");
            }
            return parts.Count == 0 ? "无变化" : string.Join("、", parts);
        }
    }
}
