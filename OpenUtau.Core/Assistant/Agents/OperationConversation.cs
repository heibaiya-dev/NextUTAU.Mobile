using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>A cancellable model/tool conversation. The caller's synchronization context is retained.</summary>
    public sealed class OperationConversation {
        public const int MaxCallsPerTurn = 64;
        readonly Func<IReadOnlyList<AgentMessage>, CancellationToken, Task<AgentModelTurn>> complete;
        readonly Func<AssistantStep, AssistantToolResult> invoke;
        readonly Action<AssistantStep, AssistantToolResult>? onResult;
        readonly Func<AssistantStep, CancellationToken, Task<AssistantToolResult>>? invokeAsync;

        public OperationConversation(
                Func<IReadOnlyList<AgentMessage>, CancellationToken, Task<AgentModelTurn>> complete,
                Func<AssistantStep, AssistantToolResult> invoke,
                Action<AssistantStep, AssistantToolResult>? onResult = null,
                Func<AssistantStep, CancellationToken, Task<AssistantToolResult>>? invokeAsync = null) {
            this.complete = complete;
            this.invoke = invoke;
            this.onResult = onResult;
            this.invokeAsync = invokeAsync;
        }

        public async Task<string> RunAsync(string instruction, AssistantContext context, CancellationToken token) {
            string description = context.Project == null ? "当前没有工程。"
                : $"工程 {context.Project.name}，{context.Project.tracks.Count} 轨，当前片段 {context.Part?.name ?? "无"}，选中 {context.SelectedNotes.Count} 个音符。";
            var history = new List<AgentMessage> {
                AgentMessage.System("你是 NEXTUTAU 的编辑助手。只调用给定的工具，不要生成歌词。根据工具结果继续操作；需要用户确认时停止调用工具并直接询问用户。不要声称未执行的操作已经完成。子代理任务异步执行：如需要其结果，用 wait_agent 等待并检查状态；不得在任务仍在运行或失败时声称任务完成。"),
                AgentMessage.User(instruction + "\n\n工程上下文：\n" + description),
            };
            var progress = new AgentTurnProgressGuard();
            while (true) {
                token.ThrowIfCancellationRequested();
                var response = await complete(history, token);
                token.ThrowIfCancellationRequested();
                if (response.ToolCalls.Count == 0) {
                    if (string.IsNullOrWhiteSpace(response.Text)) {
                        throw new InvalidOperationException("模型返回空内容且没有工具调用。");
                    }
                    return response.Text;
                }
                if (response.OriginalMessage == null || response.ToolCalls.Count > MaxCallsPerTurn) {
                    throw new InvalidOperationException("模型返回的工具调用无效或数量超过上限。");
                }
                history.Add(AgentMessage.Assistant(response));
                var observations = new List<string>(response.ToolCalls.Count);
                foreach (var call in response.ToolCalls) {
                    token.ThrowIfCancellationRequested();
                    AssistantStep step;
                    AssistantToolResult result;
                    try {
                        var arguments = AssistantJson.Parse(call.ArgumentsJson);
                        if (arguments.ValueKind != JsonValueKind.Object) {
                            throw new JsonException("工具参数必须是 JSON 对象。");
                        }
                        step = new AssistantStep(call.Name, arguments, call.Name);
                        result = invokeAsync == null ? invoke(step) : await invokeAsync(step, token);
                    } catch (JsonException) {
                        step = new AssistantStep(call.Name, AssistantJson.Parse("{}"), call.Name);
                        result = AssistantToolResult.Failure("工具参数必须是有效的 JSON 对象，未执行。");
                    }
                    onResult?.Invoke(step, result);
                    string observation = (result.Ok ? "OK: " : "ERROR: ") + result.Summary
                        + (string.IsNullOrWhiteSpace(result.Detail) ? "" : "\n" + result.Detail);
                    history.Add(AgentMessage.Tool(call.Id, call.Name, observation));
                    observations.Add(observation);
                    await Task.Yield();
                }
                progress.Observe(response.ToolCalls, observations);
            }
        }
    }
}
