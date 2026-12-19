using System;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Extensions;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>Independent child context using the same engine as the main agent.</summary>
    public sealed class AutonomousAgentExecutor {
        public Func<AssistantStep,CancellationToken,Task<bool>>? ConfirmAction { get; init; }
        public AgentMcpStore? McpStore { get; init; }
        readonly AgentModelClient model;
        readonly IAgentToolPort tools;
        readonly AgentTeamRuntime team;
        readonly Func<Action, Task>? dispatch;
        readonly Action<SubAgentTask>? notify;
        public AutonomousAgentExecutor(AgentModelClient model, IAgentToolPort tools, AgentTeamRuntime team,
                Func<Action, Task>? dispatch,
                Func<SubAgentTask, AgentTeamRuntime, int, Func<Action, Task>?, Task<SubAgentTask>> spawnChild,
                Action<SubAgentTask>? notify = null) {
            this.model = model; this.tools = tools; this.team = team; this.dispatch = dispatch; this.notify = notify;
        }

        public async Task<SubAgentTask> RunAsync(SubAgentTask task, AssistantContext context,
                SemaphoreSlim projectGate, CancellationToken cancellationToken) {
            if (task.Depth != 1 || task.ParentId != "lead") throw new InvalidOperationException("子智能体只能由主智能体创建。");
            team.SetStatus(task.Id, "running");
            task.State = SubAgentState.Running;
            task.Status = "智能体已启动，正在推理…";
            task.AppendLog($"[system] 独立上下文已创建 · 角色 {task.Role} · 模型 {(AgentModelCatalog.Find(task.ModelId)?.Name ?? "当前模型")}");
            var history = new AgentContextHistory();
            var plan = new AgentTaskPlan();
            var configuration = model.Configuration;
            var engine = new AgentConversationEngine {
                IsMain = false,
                ToolSource = AssistantToolSource.Child(task),
                McpStore = McpStore,
                ConfirmAction = ConfirmAction,
                ContextProvider = () => tools is AssistantToolRegistryPort && !ReferenceEquals(context.Project, DocManager.Inst.Project)
                    ? throw new InvalidOperationException("工程已切换，停止处理旧任务。") : context,
                Instructions = $"你是子 Agent「{task.Title}」，负责 {task.Role}。只执行委派给你的独立工作，完成后用 finish 返回自包含的结果。",
                Skills = new AgentSkillRegistry(),
                DrainInbox = () => {
                    var messages = team.Mailbox(task.Id).Drain();
                    foreach (var message in messages) task.AppendLog($"[inbox] {message.From}: {message.Message}");
                    return messages;
                },
                SendToChild = (id, message) => id == "lead" ? team.SendMessage(task.Id, id, message) : "子 Agent 只能向主 Agent 汇报。",
                IsOwnedChild = (id, _) => id == "lead",
                WaitChild = (_, _, _) => Task.FromResult("子 Agent 不能等待或创建其他子 Agent。"),
                Emit = change => {
                    switch (change.Kind) {
                        case AgentLoopEventKind.Status: task.Status = change.Text; task.Turns = change.Number; break;
                        case AgentLoopEventKind.TextDelta:
                        case AgentLoopEventKind.ReasoningDelta: task.AppendLog(change.Text); break;
                        case AgentLoopEventKind.ToolStarted: task.ToolCalls++; task.AppendLog("[tool] " + change.Text); break;
                        case AgentLoopEventKind.ToolResult: task.AppendLog("[observation] " + change.Text, !change.Success); break;
                        case AgentLoopEventKind.CompactionStarted:
                        case AgentLoopEventKind.CompactionFinished: task.AppendLog("[context] " + change.Text); break;
                    }
                    task.Progress = Math.Min(92, 5 + task.Turns * 4);
                    Notify(task);
                },
            };
            try {
                var result = await engine.RunAsync(task.Instruction, history, plan, model, configuration,
                    tools, task.Mode, dispatch, projectGate, cancellationToken).ConfigureAwait(false);
                task.Result = result.Text;
                task.State = SubAgentState.Succeeded;
                task.Status = "已完成";
                task.Progress = 100;
                task.AppendLog("✓ " + task.Result);
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                task.State = SubAgentState.Cancelled; task.Status = "已取消"; task.Result = "任务已取消。";
            } catch (OperationCanceledException) {
                task.State = SubAgentState.Failed; task.Status = "模型请求超时或中断"; task.Result = "模型请求超时或中断。";
            } catch (Exception error) {
                task.Diagnostic = (error as AgentModelException)?.DisplayDiagnostic;
                task.State = SubAgentState.Failed; task.Status = "智能体失败"; task.Result = error.Message;
                task.AppendLog("✗ " + error.Message, true);
            } finally {
                team.SetStatus(task.Id, task.State.ToString().ToLowerInvariant());
                Notify(task);
            }
            return task;
        }
        void Notify(SubAgentTask task) { try { notify?.Invoke(task); } catch { } }
    }
}
