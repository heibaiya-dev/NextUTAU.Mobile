using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 子代理引擎看到的工具层端口。只暴露三件事：工具清单、单个调用、JSON 文本调用。
    /// 真正的实现是 AssistantToolRegistry（由工具层维护），通过
    /// <see cref="AssistantToolRegistryPort"/> 适配，这样本层不依赖它的内部结构。
    /// </summary>
    public interface IAgentToolPort {
        /// <summary>全部可用工具的声明，用于生成提示词与步骤标题。</summary>
        IReadOnlyList<AssistantToolSpec> Specs { get; }

        /// <summary>在 UI 线程调用一个工具。失败时返回 Ok = false，不抛异常。</summary>
        AssistantToolResult Invoke(string toolName, JsonElement arguments);

        // The caller is supplied by the host, never by model arguments. Other ports can ignore it.
        internal AssistantToolResult Invoke(string toolName, JsonElement arguments, AssistantToolSource source, CancellationToken token) =>
            Invoke(toolName, arguments);

        /// <summary>参数以 JSON 文本给出的调用形式，返回给模型看的文本结果。</summary>
        string InvokeJson(string toolName, string argumentsJson);

        /// <summary>
        /// 在串行执行段内临时锁定工具层使用的编辑器上下文，返回对象释放时恢复原值。
        /// 默认不做事：只有真正持有全局上下文的实现（注册表适配器）才需要覆盖。
        /// </summary>
        IDisposable? PushContext(AssistantContext context) => null;

        // Capture an immutable read on the editor thread; the job itself runs outside the project gate.
        Func<CancellationToken, AssistantToolResult>? PrepareBackground(string name, JsonElement arguments, AssistantContext context) => null;

        /// <summary>需要回到编辑器提交的后台工具。在同一次调度内完成快照和上下文切换。</summary>
        internal EditorCalculation? PrepareEdit(string name, JsonElement arguments, AssistantToolSource source) => null;
    }

    public static class AgentToolPortExtensions {
        /// <summary>主助手和子任务共用调度。只在取快照及提交时占用工程锁，离线配方可在外层持锁。</summary>
        internal static async Task<AssistantToolResult> InvokeOnEditorAsync(this IAgentToolPort port,
                string name, JsonElement arguments, Func<AssistantContext> contextProvider, AssistantToolSource source,
                Func<Action, Task>? dispatch, SemaphoreSlim? gate, CancellationToken token) {
            Func<CancellationToken, AssistantToolResult>? background = null;
            EditorCalculation? calculate = null;
            AssistantToolResult? result = null;

            async Task OnEditor(Action action) {
                if (gate != null) await gate.WaitAsync(token).ConfigureAwait(false);
                try {
                    void Run() {
                        token.ThrowIfCancellationRequested();
                        action();
                    }
                    if (dispatch == null) Run();
                    else await dispatch(Run).ConfigureAwait(false);
                } finally {
                    gate?.Release();
                }
            }

            try {
                await OnEditor(() => {
                    var context = contextProvider();
                    background = port.PrepareBackground(name, arguments, context);
                    if (background != null) return;
                    using var scope = port.PushContext(context);
                    calculate = port.PrepareEdit(name, arguments, source);
                    if (calculate == null) result = port.Invoke(name, arguments, source, token);
                    else if (dispatch == null) {
                        // 无调度器的宿主无法保证线程池计算后回到文档所属线程，保留同步调用语义。
                        var apply = calculate(token);
                        token.ThrowIfCancellationRequested();
                        result = apply();
                        calculate = null;
                    }
                }).ConfigureAwait(false);
                if (background is { } read) return await Task.Run(() => read(token), token).ConfigureAwait(false);
                if (calculate is { } job) {
                    var commit = await Task.Run(() => job(token), token).ConfigureAwait(false);
                    await OnEditor(() => result = commit()).ConfigureAwait(false);
                }
                return result ?? AssistantToolResult.Failure($"编辑器未执行工具 {name}。");
            } catch (AssistantToolException error) {
                return AssistantToolResult.Failure(error.Message);
            } catch (ArgumentException error) {
                return AssistantToolResult.Failure(error.Message);
            }
        }

        /// <summary>按名字找工具声明；找不到返回 null（规划器据此降级）。</summary>
        public static AssistantToolSpec? Find(this IAgentToolPort port, string toolName) {
            if (port == null || string.IsNullOrWhiteSpace(toolName)) {
                return null;
            }
            var specs = port.Specs;
            if (specs == null) {
                return null;
            }
            foreach (var spec in specs) {
                if (string.Equals(spec.Name, toolName, StringComparison.OrdinalIgnoreCase)) {
                    return spec;
                }
            }
            return null;
        }

        public static bool Has(this IAgentToolPort port, string toolName) =>
            port.Find(toolName) != null;

        /// <summary>在候选名字里取第一个真实存在的工具名，都没有则返回 null。</summary>
        public static string? Resolve(
                this IAgentToolPort port, params string?[] candidateNames) {
            foreach (var candidate in candidateNames) {
                if (!string.IsNullOrWhiteSpace(candidate) && port.Has(candidate!)) {
                    return port.Find(candidate!)!.Name;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 委托式端口：把一个 lambda 当工具层用，方便单元测试和 Lead 临时集成。
    /// </summary>
    public sealed class DelegateToolPort : IAgentToolPort {
        readonly Func<string, JsonElement, AssistantToolResult> invoke;
        readonly Func<string, string, string>? invokeJson;

        public DelegateToolPort(
                IReadOnlyList<AssistantToolSpec> specs,
                Func<string, JsonElement, AssistantToolResult> invoke,
                Func<string, string, string>? invokeJson = null) {
            Specs = specs ?? Array.Empty<AssistantToolSpec>();
            this.invoke = invoke ?? throw new ArgumentNullException(nameof(invoke));
            this.invokeJson = invokeJson;
        }

        public IReadOnlyList<AssistantToolSpec> Specs { get; }

        public AssistantToolResult Invoke(string toolName, JsonElement arguments) =>
            invoke(toolName, arguments);

        public string InvokeJson(string toolName, string argumentsJson) {
            if (invokeJson != null) {
                return invokeJson(toolName, argumentsJson);
            }
            JsonElement parsed;
            try {
                parsed = AssistantJson.Parse(argumentsJson ?? "{}");
            } catch (JsonException e) {
                return "参数不是合法 JSON：" + e.Message;
            }
            var result = Invoke(toolName, parsed);
            return result.Ok ? result.Summary : "错误：" + result.Summary;
        }

        /// <summary>把一组名字映射成空声明的端口，只用于「按名字校验」的场景。</summary>
        public static DelegateToolPort Names(params string[] names) =>
            new(names.Select(n => new AssistantToolSpec(
                n, AssistantToolCategory.Edit, n, n, "{}")).ToArray(),
                (_, _) => AssistantToolResult.Success("ok"));
    }
}
