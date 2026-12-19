using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.Core.Assistant.Extensions {
    public sealed record AgentMcpTestResult(bool Ok, int ToolCount, string Message, IReadOnlyList<string> ToolNames);

    internal sealed class AgentMcpStdio : IAgentMcpWire {
        readonly Process process;
        readonly AgentMcpReadBudget budget;
        readonly StreamReader output;
        public string? ProtocolVersion { private get; set; }
        internal AgentMcpStdio(AgentMcpServer server) {
            var start = new ProcessStartInfo(server.Command) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false) };
            foreach (var arg in server.Arguments) start.ArgumentList.Add(arg);
            foreach (var (key, value) in server.Environment) start.Environment[key] = value;
            process = Process.Start(start) ?? throw new AgentMcpException("无法启动 MCP 程序。");
            // Drain without recording stderr: debug output may contain credentials.
            _ = DrainErrorsAsync(process.StandardError.BaseStream);
            budget = new AgentMcpReadBudget(process.StandardOutput.BaseStream);
            output = new StreamReader(budget, new UTF8Encoding(false, true));
        }
        static async Task DrainErrorsAsync(Stream errors) {
            try { await errors.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch (IOException) { } catch (ObjectDisposedException) { }
        }
        async Task SendAsync(byte[] frame, CancellationToken token) {
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(frame, token).ConfigureAwait(false);
            await input.WriteAsync(new byte[] { 10 }, token).ConfigureAwait(false);
            await input.FlushAsync(token).ConfigureAwait(false);
        }
        public async Task<JsonElement?> ExchangeAsync(byte[] frame, long? requestId, CancellationToken token) {
            await SendAsync(frame, token).ConfigureAwait(false);
            if (!requestId.HasValue) return null;
            budget.Reset();
            while (await output.ReadLineAsync(token).ConfigureAwait(false) is string line) {
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                var result = await AgentMcpProtocol.ReadMessageAsync(doc.RootElement, requestId.Value, SendAsync, token).ConfigureAwait(false);
                if (result.HasValue) return result;
            }
            throw new AgentMcpException("MCP 程序提前关闭了输出。");
        }
        public async ValueTask DisposeAsync() {
            try {
                process.StandardInput.Close();
                using var grace = new CancellationTokenSource(700);
                try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            } catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { output.Dispose(); process.Dispose(); }
        }
    }

    public static class AgentMcpManager {
        internal static IAgentMcpWire Connect(AgentMcpServer server) => server.Transport == AgentMcpTransport.Stdio
            ? new AgentMcpStdio(server) : new AgentMcpHttp(server);
        internal static string SafeError(Exception error) => error switch {
            AgentMcpException => error.Message, OperationCanceledException => "MCP 请求超时。",
            _ => "MCP 连接或协议失败。请检查地址、程序及认证配置。",
        };
        public static async Task<AgentMcpTestResult> TestAsync(AgentMcpServer draft, CancellationToken token) {
            try {
                using var time = CancellationTokenSource.CreateLinkedTokenSource(token); time.CancelAfter(TimeSpan.FromSeconds(12));
                await using var wire = Connect(draft.Validate());
                var tools = await new AgentMcpProtocol(wire).DiscoverAsync(time.Token).ConfigureAwait(false);
                return new(true, tools.Count, $"连接成功，发现 {tools.Count} 个工具；未执行任何工具。", tools.Select(t => t.Name).ToArray());
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { return new(false, 0, SafeError(e), Array.Empty<string>()); }
        }
        public static Task<AgentMcpSession> OpenAsync(AgentExecutionMode mode, CancellationToken token = default,
            AgentMcpStore? store = null) => AgentMcpSession.OpenAsync(mode, store ?? AgentMcpStore.Default, token);
    }

    /// <summary>Routes are scoped to this run. Neither command, target URL nor credentials are chosen by a tool call.</summary>
    public sealed class AgentMcpSession : IAsyncDisposable {
        readonly AgentMcpStore store;
        readonly List<IAgentMcpWire> connections = new();
        readonly Dictionary<string, (AgentMcpServer Server, AgentMcpProtocol Protocol, AgentMcpTool Tool)> routes = new(StringComparer.Ordinal);
        readonly List<AssistantToolSpec> specs = new();
        readonly List<string> errors = new();
        public IReadOnlyList<AssistantToolSpec> Specs => specs;
        public IReadOnlyList<string> Errors => errors;
        public bool Contains(string toolName) => routes.ContainsKey(toolName);
        AgentMcpSession(AgentMcpStore store) => this.store = store;
        internal static async Task<AgentMcpSession> OpenAsync(AgentExecutionMode mode, AgentMcpStore store, CancellationToken token) {
            var session = new AgentMcpSession(store);
            if (mode == AgentExecutionMode.Plan) return session;
            try {
                foreach (var entry in store.List().Where(s => s.Enabled)) {
                    token.ThrowIfCancellationRequested();
                    IAgentMcpWire? wire = null;
                    try {
                        var server = entry.Validate();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(8));
                        wire = AgentMcpManager.Connect(server);
                        var protocol = new AgentMcpProtocol(wire);
                        var found = await protocol.DiscoverAsync(timeout.Token).ConfigureAwait(false);
                        foreach (var tool in found) {
                            string suffix = new string(tool.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_').Take(36).ToArray());
                            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.Id + "\n" + tool.Name)))[..16].ToLowerInvariant();
                            string name = $"mcp_{hash}_{suffix}";
                            if (session.specs.Count >= 96 || !session.routes.TryAdd(name, (server, protocol, tool))) continue;
                            session.specs.Add(new(name, AssistantToolCategory.Project, server.Name + " · " + tool.Name,
                                $"MCP {server.Name} / {tool.Name}：{tool.Description}", tool.Schema));
                        }
                        session.connections.Add(wire); wire = null;
                    } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception e) { session.errors.Add(entry.Name + "：" + AgentMcpManager.SafeError(e)); }
                    finally { if (wire != null) await wire.DisposeAsync().ConfigureAwait(false); }
                }
                return session;
            } catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
        }
        public async Task<AssistantToolResult> InvokeAsync(string name, JsonElement args, CancellationToken token) {
            try {
                if (!routes.TryGetValue(name, out var route) || !store.IsCurrent(route.Server)) return AssistantToolResult.Failure("MCP 工具已停用或配置已变更。");
                using var time = CancellationTokenSource.CreateLinkedTokenSource(token); time.CancelAfter(TimeSpan.FromSeconds(45));
                return await route.Protocol.CallAsync(route.Tool.Name, args, time.Token).ConfigureAwait(false);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { return AssistantToolResult.Failure(AgentMcpManager.SafeError(e)); }
        }
        public async ValueTask DisposeAsync() {
            foreach (var connection in connections) await connection.DisposeAsync().ConfigureAwait(false);
            connections.Clear(); routes.Clear(); specs.Clear();
        }
    }
}
