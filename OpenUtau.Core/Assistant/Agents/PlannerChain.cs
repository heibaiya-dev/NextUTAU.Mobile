using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 规划器链：按顺序尝试多个 <see cref="IAssistantPlanner"/>，第一个给出可执行步骤的胜出。
    /// 默认顺序是「离线配方 → 在线规划器」，可用环境变量
    /// <c>NEXTUTAU_PLANNER_ORDER=http,recipe</c> 反转。
    /// 单个规划器抛异常只影响它自己，不会让整条链失败。
    /// </summary>
    public sealed class PlannerChain : IAssistantPlanner {
        public const string OrderEnvironmentVariable = "NEXTUTAU_PLANNER_ORDER";

        readonly IAssistantPlanner[] planners;

        public PlannerChain(params IAssistantPlanner[] planners) {
            this.planners = (planners ?? Array.Empty<IAssistantPlanner>())
                .Where(planner => planner != null)
                .ToArray();
        }

        public PlannerChain(IEnumerable<IAssistantPlanner> planners)
            : this((planners ?? Enumerable.Empty<IAssistantPlanner>()).ToArray()) {
        }

        public string Id => "chain";

        public string Name => "规划器链";

        public IReadOnlyList<IAssistantPlanner> Planners => planners;

        /// <summary>
        /// 构造默认链：RecipePlanner（离线可用）+ HttpChatPlanner（配了端点才生效）。
        /// 顺序由 NEXTUTAU_PLANNER_ORDER 决定，缺省「recipe,http」。
        /// </summary>
        public static PlannerChain CreateDefault(IAgentToolPort? tools = null) {
            var recipe = new RecipePlanner(tools);
            var chat = HttpChatPlanner.FromEnvironment(tools);
            var byId = new Dictionary<string, IAssistantPlanner>(StringComparer.OrdinalIgnoreCase) {
                ["recipe"] = recipe,
                ["http"] = chat,
                ["chat"] = chat,
                ["llm"] = chat,
            };
            var ordered = new List<IAssistantPlanner>();
            string? order = Environment.GetEnvironmentVariable(OrderEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(order)) {
                foreach (var token in order!.Split(
                        new[] { ',', ';', ' ', '>', '|' },
                        StringSplitOptions.RemoveEmptyEntries)) {
                    if (byId.TryGetValue(token.Trim(), out var planner) && !ordered.Contains(planner)) {
                        ordered.Add(planner);
                    }
                }
            }
            if (!ordered.Contains(recipe)) {
                ordered.Add(recipe);
            }
            if (!ordered.Contains(chat)) {
                ordered.Add(chat);
            }
            return new PlannerChain(ordered);
        }

        public bool CanHandle(string instruction, AssistantContext context) {
            foreach (var planner in planners) {
                if (SafeCanHandle(planner, instruction, context)) {
                    return true;
                }
            }
            return false;
        }

        public async Task<AssistantPlan> PlanAsync(
                string instruction,
                AssistantContext context,
                CancellationToken cancellationToken) {
            AssistantPlan? fallback = null;
            var failures = new List<string>();
            foreach (var planner in planners) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!SafeCanHandle(planner, instruction, context)) {
                    continue;
                }
                try {
                    var plan = await planner.PlanAsync(instruction, context, cancellationToken)
                        .ConfigureAwait(false);
                    if (plan == null) {
                        continue;
                    }
                    if (plan.Steps != null && plan.Steps.Count > 0) {
                        return plan;
                    }
                    // 记住第一个有文案的空计划（通常是「没听懂 + 建议」），继续往后试。
                    if (fallback == null && !string.IsNullOrWhiteSpace(plan.Summary)) {
                        fallback = plan;
                    }
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception e) {
                    failures.Add($"{planner.Name}：{e.Message}");
                }
            }
            if (fallback != null) {
                return fallback;
            }
            return failures.Count > 0
                ? AssistantPlan.Empty("规划器都失败了：" + string.Join("；", failures))
                : AssistantPlan.Empty("没听懂这条指令，也没有找到可用的规划器。");
        }

        static bool SafeCanHandle(
                IAssistantPlanner planner, string instruction, AssistantContext context) {
            try {
                return planner.CanHandle(instruction, context);
            } catch {
                return false;
            }
        }
    }
}
