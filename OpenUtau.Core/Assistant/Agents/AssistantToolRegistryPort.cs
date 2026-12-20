using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 把工具层（<c>AssistantToolRegistry</c>，静态类）适配成子代理引擎的端口。
    /// 整个子代理目录里只有这个文件依赖工具层的具体成员名；工具层改名只改这里。
    /// </summary>
    public sealed class AssistantToolRegistryPort : IAgentToolPort {
        public static readonly AssistantToolRegistryPort Shared = new AssistantToolRegistryPort();

        /// <summary>供 SubAgentManager 默认构造使用；工具层是静态类，永远可用。</summary>
        public static IAgentToolPort? TryCreate() => Shared;

        public IReadOnlyList<AssistantToolSpec> Specs => AssistantToolRegistry.Specs;

        public Func<CancellationToken, AssistantToolResult>? PrepareBackground(string name, JsonElement arguments, AssistantContext context) =>
            name == Tools.CompareAudioTool.Name ? Tools.CompareAudioTool.Prepare(context, arguments) : null;

        public AssistantContext Context => AssistantToolRegistry.Context ?? AssistantContext.Empty;

        EditorCalculation? IAgentToolPort.PrepareEdit(string name, JsonElement arguments, AssistantToolSource source) {
            if (!AssistantToolRegistry.TryGet(name, out var tool) || tool is not Tools.PitchToolBase pitch) return null;
            var calculate = pitch.Prepare(arguments);
            return token => {
                var commit = calculate(token);
                return () => AssistantToolRegistry.InvokeTracked(tool.Spec.Name, commit, source, token);
            };
        }

        public AssistantToolResult Invoke(string toolName, JsonElement arguments) =>
            ((IAgentToolPort)this).Invoke(toolName, arguments, AssistantToolSource.Lead(), default);

        AssistantToolResult IAgentToolPort.Invoke(string toolName, JsonElement arguments, AssistantToolSource source, CancellationToken token) {
            if (string.IsNullOrWhiteSpace(toolName)) {
                return AssistantToolResult.Failure("工具名为空。");
            }
            try {
                return AssistantToolRegistry.Invoke(toolName, arguments, source, token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (AssistantToolException e) {
                return AssistantToolResult.Failure(e.Message);
            } catch (Exception e) {
                return AssistantToolResult.Failure($"工具 {toolName} 执行失败：{e.Message}");
            }
        }

        public string InvokeJson(string toolName, string argumentsJson) {
            AssistantToolResult result;
            try {
                result = AssistantToolRegistry.InvokeJson(toolName, argumentsJson ?? "{}");
            } catch (AssistantToolException e) {
                return "错误：" + e.Message;
            } catch (Exception e) {
                return $"错误：工具 {toolName} 执行失败：{e.Message}";
            }
            return result.Ok ? result.Summary : "错误：" + result.Summary;
        }

        /// <summary>
        /// 只在同步执行工具的 UI 线程上临时切换上下文，结束后立即恢复。
        /// </summary>
        public IDisposable? PushContext(AssistantContext context) {
            if (context == null) {
                return null;
            }
            var previous = AssistantToolRegistry.Context;
            AssistantToolRegistry.Context = context;
            return new ContextScope(previous);
        }

        sealed class ContextScope : IDisposable {
            readonly AssistantContext? previous;
            int disposed;

            public ContextScope(AssistantContext? previous) {
                this.previous = previous;
            }

            public void Dispose() {
                if (Interlocked.Exchange(ref disposed, 1) != 0) {
                    return;
                }
                AssistantToolRegistry.Context = previous;
            }
        }
    }
}
