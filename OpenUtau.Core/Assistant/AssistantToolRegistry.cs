using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using OpenUtau.Core.Assistant.Tools;
using Serilog;

namespace OpenUtau.Core.Assistant {
    /// <summary>
    /// 侧边栏与子代理共用的软件操作工具注册表。
    /// 工具名全部小写 + 下划线；调用一律走 <see cref="DocManager"/>，
    /// 因此 <see cref="Invoke"/> 必须在 UI 线程被调用（每次调用构成一个 undo 组）。
    /// </summary>
    public static class AssistantToolRegistry {
        static readonly Dictionary<string, IAssistantTool> tools;
        static readonly IReadOnlyList<AssistantToolSpec> specs;

        static AssistantToolRegistry() {
            var list = new List<IAssistantTool> {
                // Edit：音符增删移改
                new AddNotesTool(),
                new DeleteNotesTool(),
                new MoveNotesTool(),
                new ResizeNotesTool(),
                new TransposeNotesTool(),
                new SetLyricsTool(),
                new DuplicateNotesTool(),
                new InspectSelectionTool(),
                new QuantizeSelectionTool(),
                new LegatoSelectionTool(),
                // Tuning：颤音、表情、音高曲线、音素时间
                new SetVibratoTool(),
                new ClearVibratoTool(),
                new ApplyWhisperTuningTool(),
                new SetExpressionCurveTool(),
                new SetNoteExpressionTool(),
                new SetPhraseExpressionTool(),
                new SetPitchCurveTool(),
                new SmartPitchTool(),
                new SmartTensionTool(),
                new RetakePerformanceTool(),
                new InspectPitchCurveTool(),
                new DrawPitchCurveTool(),
                new ApplyPitchFormulaTool(),
                new ResetPitchTool(),
                new InspectPhonemeErrorsTool(),
                new SetPhonemeTimingTool(),
                new ClearPhonemeTimingTool(),
                // Mix：音量、声像、静音、独奏、混音 FX
                new SetTrackVolumeTool(),
                new SetTrackPanTool(),
                new SetTrackMuteTool(),
                new SetTrackSoloTool(),
                new SetMixFxTool(),
                new ApplyMixPresetTool(),
                // Track：轨道管理
                new AddTrackTool(),
                new DeleteTrackRangeTool(),
                new CopyTrackRangeTool(),
                new PasteTrackRangeTool(),
                new CopyNotesTool(),
                new PasteNotesTool(),
                new RemoveTrackTool(),
                new RenameTrackTool(),
                new RenameVoicePartTool(),
                new CreateVoicePartTool(),
                new MoveVoicePartTool(),
                new SetTrackSingerTool(),
                new SetTrackRendererTool(),
                new SetTrackColorTool(),
                new SetTrackPhonemizerTool(),
                // Project：工程参数与概况
                new SetBpmTool(),
                new SetTimeSignatureTool(),
                new GetProjectInfoTool(),
            };

            tools = new Dictionary<string, IAssistantTool>(StringComparer.Ordinal);
            foreach (var tool in list) {
                string key = tool.Spec.Name.ToLowerInvariant();
                if (tools.ContainsKey(key)) {
                    Log.Error("Assistant tool name duplicated: {Name}", tool.Spec.Name);
                    continue;
                }
                tools.Add(key, tool);
            }
            specs = tools.Values
                .Select(tool => AddPartAndNoteSelectors(tool.Spec))
                .Append(CompareAudioTool.Spec)
                .OrderBy(spec => spec.Category)
                .ThenBy(spec => spec.Name, StringComparer.Ordinal)
                .ToArray();
            Log.Information("Assistant tool registry ready: {Count} tools", specs.Count);
        }

        static AssistantToolSpec AddPartAndNoteSelectors(AssistantToolSpec spec) {
            bool targetsNotes = spec.Name is "delete_notes" or "move_notes" or "resize_notes" or "transpose_notes" or "set_lyrics" or "duplicate_notes"
                or "set_vibrato" or "clear_vibrato" or "set_note_expression" or "set_phrase_expression" or "set_pitch_curve" or "generate_smart_pitch" or "reset_pitch"
                or InspectPitchCurveTool.Name or DrawPitchCurveTool.Name or ApplyPitchFormulaTool.Name
                or "generate_smart_tension" or "retake_performance"
                or "set_expression_curve" or "set_phoneme_timing" or "clear_phoneme_timing" or "quantize_selection" or "legato_selection" or "apply_whisper_tuning" or "copy_notes";
            if (!targetsNotes && spec.Name is not ("add_notes" or "inspect_selection" or "rename_voice_part" or "move_voice_part" or "paste_notes")) return spec;
            var schema = JsonNode.Parse(spec.ParametersSchemaJson)!.AsObject();
            var properties = schema["properties"]!.AsObject();
            properties["part"] = JsonNode.Parse("""{"type":"integer","minimum":0,"description":"工程声乐片段的索引，从 0 开始；查 get_project_info。无需打开钢琴卷帘。"}""");
            properties["track"] ??= JsonNode.Parse("""{"type":"integer","minimum":0,"description":"工程音轨索引，从 0 开始。"}""");
            if (targetsNotes) {
                properties["all"] ??= JsonNode.Parse("""{"type":"boolean","description":"true 时编辑指定片段的全部音符。"}""");
                properties["note_indices"] = JsonNode.Parse("""{"type":"array","minItems":1,"maxItems":256,"items":{"type":"integer","minimum":0},"description":"inspect_selection 返回的音符索引，从 0 开始。不要与 all 同用；编辑改变位置后重新读取索引。"}""");
            }
            return spec with { ParametersSchemaJson = schema.ToJsonString() };
        }

        /// <summary>全部工具规格，按（类别、名称）稳定排序。</summary>
        public static IReadOnlyList<AssistantToolSpec> Specs => specs;

        /// <summary>
        /// 当前编辑上下文。UI 侧可以在每一轮对话前写入当前选中的片段/音符；
        /// 为 null 时工具会按「选中的音符 → 第一个声乐片段」自动推断。
        /// </summary>
        public static AssistantContext? Context { get; set; }

        /// <summary>在 UI 线程同步报告一次成功工具调用涉及的每个声乐片段。</summary>
        public static event Action<AssistantPartActivity>? PartActivity;

        /// <summary>按名字调用工具。未知工具返回中文失败，不抛异常。</summary>
        public static AssistantToolResult Invoke(string name, JsonElement arguments) =>
            Invoke(name, arguments, AssistantToolSource.Lead(), default);

        internal static AssistantToolResult Invoke(string name, JsonElement arguments, AssistantToolSource source, CancellationToken token) {
            if (string.IsNullOrWhiteSpace(name)) {
                return AssistantToolResult.Failure("未知工具: (空)");
            }
            string key = name.Trim().ToLowerInvariant();
            if (key == CompareAudioTool.Name) return AssistantToolResult.Failure("请在智能助手会话中异步分析波形与频谱。");
            if (!tools.TryGetValue(key, out var tool)) {
                return AssistantToolResult.Failure($"未知工具: {name}");
            }
            token.ThrowIfCancellationRequested();
            var report = PartActivity;
            return report == null ? tool.Invoke(arguments)
                : AssistantPartActivityCapture.Invoke(tool, arguments, source, token, report);
        }

        /// <summary>同步工具和后台计算的提交阶段共用追踪入口，预览与失败不会触发选区跳转。</summary>
        internal static AssistantToolResult InvokeTracked(string name, Func<AssistantToolResult> action,
                AssistantToolSource source, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var report = PartActivity;
            return report == null ? action() : AssistantPartActivityCapture.Invoke(name, action, source, token, report);
        }

        /// <summary>按名字 + JSON 字符串调用工具。JSON 非法时返回中文失败。</summary>
        public static AssistantToolResult InvokeJson(string name, string json) {
            JsonElement arguments;
            try {
                arguments = AssistantJson.Parse(json);
            } catch (JsonException e) {
                return AssistantToolResult.Failure($"参数不是合法的 JSON：{e.Message}");
            }
            return Invoke(name, arguments);
        }

        /// <summary>按名字取工具，供需要直接调用的调用方使用。</summary>
        public static bool TryGet(string name, out IAssistantTool tool) {
            if (!string.IsNullOrWhiteSpace(name)
                && tools.TryGetValue(name.Trim().ToLowerInvariant(), out var found)) {
                tool = found;
                return true;
            }
            tool = null!;
            return false;
        }
    }
}
