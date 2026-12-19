using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 单个子代理的执行器：指令 → 规划器 → 计划 → 逐步调用工具 → 汇总。
    /// 一个 AgentExecutor 实例只跑一次指令（无内部可变状态），可被多个任务同时复用。
    /// 状态机与文案都由这里维护，SubAgentManager 只负责调度与事件。
    /// </summary>
    public sealed class AgentExecutor {
        /// <summary>计划阶段的进度上限；剩余 10% 留给收尾。</summary>
        const int StepProgressBudget = 90;

        readonly IAgentToolPort tools;
        readonly IAssistantPlanner planner;
        readonly Func<Action, Task>? dispatch;
        readonly Action<SubAgentTask>? notify;

        /// <param name="tools">工具层端口。</param>
        /// <param name="planner">规划器（通常是一条 PlannerChain）。</param>
        /// <param name="dispatch">
        /// 把 Action 投递到 UI 线程执行；为空表示当前线程直接执行（测试场景）。
        /// Core 不引用 Avalonia，UI 侧注入 Dispatcher.UIThread 包装。
        /// </param>
        /// <param name="notify">状态/日志变化后的通知回调，由 SubAgentManager 转成事件。</param>
        public AgentExecutor(
                IAgentToolPort tools,
                IAssistantPlanner planner,
                Func<Action, Task>? dispatch = null,
                Action<SubAgentTask>? notify = null) {
            this.tools = tools ?? throw new ArgumentNullException(nameof(tools));
            this.planner = planner ?? throw new ArgumentNullException(nameof(planner));
            this.dispatch = dispatch;
            this.notify = notify;
        }

        /// <summary>
        /// 执行一个任务。返回时任务一定处于终态（Succeeded / Failed / Cancelled）。
        /// <paramref name="projectGate"/> 用于串行化对同一 Project 的工具调用，
        /// 否则多个子代理的 undo 组会互相打断。
        /// </summary>
        public async Task RunAsync(
                SubAgentTask task,
                AssistantContext context,
                SemaphoreSlim projectGate,
                CancellationToken cancellationToken) {
            if (task == null) {
                throw new ArgumentNullException(nameof(task));
            }
            if (projectGate == null) {
                throw new ArgumentNullException(nameof(projectGate));
            }

            task.State = SubAgentState.Running;
            task.Progress = 5;
            task.Status = "正在理解指令…";
            task.AppendLog($"收到指令：{task.Instruction}");
            Notify(task);

            AssistantPlan plan;
            try {
                plan = await planner.PlanAsync(task.Instruction, context, cancellationToken)
                    .ConfigureAwait(false);
            } catch (OperationCanceledException) {
                FinishCancelled(task);
                return;
            } catch (Exception e) {
                task.AppendLog("✗ 规划失败：" + e.Message, isError: true);
                FinishFailed(task, "规划失败：" + e.Message);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (plan is null) {
                FinishFailed(task, "规划器没有返回计划。");
                return;
            }

            var steps = plan.Steps;
            if (steps == null || steps.Count == 0) {
                // 没有可执行步骤（通常是「没听懂」）。不做任何编辑，但把建议抛给用户。
                var reason = string.IsNullOrWhiteSpace(plan.Summary)
                    ? "没听懂这条指令，也没有找到可执行的工具步骤。"
                    : plan.Summary;
                task.AppendLog("· " + reason);
                FinishFailed(task, reason);
                return;
            }

            task.Status = $"计划 {steps.Count} 步，等待执行…";
            task.Progress = 10;
            task.AppendLog($"规划完成：{SafeSummary(plan)}（共 {steps.Count} 步）");
            Notify(task);

            var source = AssistantToolSource.Child(task);
            await projectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                for (int i = 0; i < steps.Count; i++) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var step = steps[i];
                    int index = i + 1;
                    string title = StepTitle(step);
                    task.Status = $"第 {index}/{steps.Count} 步：{title}";
                    task.Progress = StepProgressBudget * index / steps.Count;
                    Notify(task);

                    AssistantToolResult result;
                    try {
                        result = await InvokeStepAsync(step, context, source, cancellationToken).ConfigureAwait(false);
                    } catch (OperationCanceledException) {
                        throw;
                    } catch (AssistantToolException e) {
                        result = AssistantToolResult.Failure(e.Message);
                    } catch (Exception e) {
                        result = AssistantToolResult.Failure(e.Message);
                    }

                    if (!result.Ok) {
                        string reason = string.IsNullOrWhiteSpace(result.Summary)
                            ? "工具没有给出原因" : result.Summary;
                        task.AppendLog($"✗ {title}：{reason}", isError: true);
                        // 失败时保留当前进度，让用户看到卡在哪一步。
                        task.Result = $"第 {index} 步失败（{title}）：{reason}";
                        task.State = SubAgentState.Failed;
                        Notify(task);
                        return;
                    }

                    task.AppendLog($"✓ {Describe(result, title)}");
                    Notify(task);
                }
            } catch (OperationCanceledException) {
                FinishCancelled(task);
                return;
            } finally {
                projectGate.Release();
            }

            task.Progress = 100;
            task.Status = "已完成";
            task.Result = SafeSummary(plan);
            task.State = SubAgentState.Succeeded;
            task.AppendLog($"✓ 全部完成：{task.Result}");
            Notify(task);
        }

        /// <summary>把单步调用投递到 UI 线程；被取消的排队动作直接丢弃。</summary>
        async Task<AssistantToolResult> InvokeStepAsync(
                AssistantStep step, AssistantContext context, AssistantToolSource source, CancellationToken cancellationToken) {
            if (step == null || string.IsNullOrWhiteSpace(step.ToolName)) {
                return AssistantToolResult.Failure("计划里出现了空的工具调用。");
            }

            AssistantToolResult? captured = null;
            bool executed = false;
            void Body() {
                cancellationToken.ThrowIfCancellationRequested();
                executed = true;
                captured = tools.InvokeInContext(step.ToolName, step.Arguments, context, source, cancellationToken);
            }

            if (dispatch == null) {
                Body();
            } else {
                await dispatch(Body).ConfigureAwait(false);
            }

            if (!executed) {
                cancellationToken.ThrowIfCancellationRequested();
                return AssistantToolResult.Failure($"工具 {step.ToolName} 没有被执行。");
            }
            return captured ?? AssistantToolResult.Failure(
                $"工具 {step.ToolName} 没有返回结果。");
        }

        string StepTitle(AssistantStep step) {
            if (!string.IsNullOrWhiteSpace(step.Label)) {
                return step.Label!;
            }
            var spec = tools.Find(step.ToolName);
            return string.IsNullOrWhiteSpace(spec?.Title) ? step.ToolName : spec!.Title;
        }

        static string Describe(AssistantToolResult result, string fallbackTitle) =>
            string.IsNullOrWhiteSpace(result.Summary) ? fallbackTitle : result.Summary;

        static string SafeSummary(AssistantPlan plan) {
            if (!string.IsNullOrWhiteSpace(plan.Summary)) {
                return plan.Summary;
            }
            return plan.Steps.Count == 0
                ? "没有可执行的操作。"
                : $"已执行 {plan.Steps.Count} 步操作。";
        }

        void FinishFailed(SubAgentTask task, string reason) {
            task.Result = reason;
            task.Status = "失败";
            task.State = SubAgentState.Failed;
            Notify(task);
        }

        /// <summary>取消：进度补满、结果补一句话，不覆盖已有的更具体文案。</summary>
        void FinishCancelled(SubAgentTask task) {
            task.Progress = 100;
            task.Result ??= "已取消";
            if (!task.IsFinished || task.State != SubAgentState.Cancelled) {
                task.State = SubAgentState.Cancelled;
            }
            task.Status = "已取消";
            task.AppendLog("✗ 任务已取消", isError: true);
            Notify(task);
        }

        void Notify(SubAgentTask task) {
            try {
                notify?.Invoke(task);
            } catch {
                // 订阅方（UI）出错不能拖垮执行线程。
            }
        }
    }
}
