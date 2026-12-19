using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Extensions {
    internal interface IAgentMcpWire : IAsyncDisposable {
        string? ProtocolVersion { set; }
        Task<JsonElement?> ExchangeAsync(byte[] frame, long? requestId, CancellationToken token);
    }

    internal sealed record AgentMcpTool(string Name, string Description, string Schema);

    internal sealed class AgentMcpProtocol {
        const string LatestVersion = "2025-11-25";
        const int MaxTools = 256, MaxToolPages = 32, MaxOutputChars = 16000;
        static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        readonly IAgentMcpWire wire;
        long serial;
        internal AgentMcpProtocol(IAgentMcpWire wire) { this.wire = wire; }

        async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken token) {
            long id = ++serial;
            var frame = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = parameters }, json);
            return await wire.ExchangeAsync(frame, id, token).ConfigureAwait(false) ?? throw InvalidResponse();
        }

        internal async Task<IReadOnlyList<AgentMcpTool>> DiscoverAsync(CancellationToken token) {
            var init = await RequestAsync("initialize", new {
                protocolVersion = LatestVersion, capabilities = new { }, clientInfo = new { name = "NEXTUTAU", version = "1" },
            }, token).ConfigureAwait(false);
            string? version = String(init, "protocolVersion");
            if (version is not (LatestVersion or "2025-06-18" or "2025-03-26" or "2024-11-05"))
                throw new AgentMcpException("MCP 服务返回了不支持的协议版本。");
            if (!init.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object)
                throw InvalidResponse();
            wire.ProtocolVersion = version;
            var initialized = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method = "notifications/initialized" });
            await wire.ExchangeAsync(initialized, null, token).ConfigureAwait(false);
            if (!caps.TryGetProperty("tools", out _)) return Array.Empty<AgentMcpTool>();

            var tools = new Dictionary<string, AgentMcpTool>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (int page = 0; page < MaxToolPages; page++) {
                var list = await RequestAsync("tools/list", cursor == null ? null : new { cursor }, token).ConfigureAwait(false);
                if (!list.TryGetProperty("tools", out var entries) || entries.ValueKind != JsonValueKind.Array)
                    throw InvalidResponse();
                foreach (var entry in entries.EnumerateArray()) {
                    if (entry.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    string? name = String(entry, "name");
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl)) continue;
                    if (!entry.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object) continue;
                    string schemaText = schema.GetRawText();
                    if (schemaText.Length > 16384) continue;
                    tools.TryAdd(name, new(name, Limit(String(entry, "description") ?? string.Empty, 1500), schemaText));
                    if (tools.Count > MaxTools) throw new AgentMcpException("MCP 服务的工具列表超出数量限制。");
                }
                cursor = String(list, "nextCursor");
                if (string.IsNullOrEmpty(cursor)) return tools.Values.ToArray();
                if (cursor.Length > 8192 || !cursors.Add(cursor)) break;
            }
            throw new AgentMcpException("MCP 工具列表分页重复或超过上限。");
        }

        internal async Task<AssistantToolResult> CallAsync(string name, JsonElement arguments, CancellationToken token) {
            if (arguments.ValueKind != JsonValueKind.Object || arguments.GetRawText().Length > 65536)
                return AssistantToolResult.Failure("MCP 工具参数必须是大小合规的 JSON 对象。");
            var result = await RequestAsync("tools/call", new { name, arguments }, token).ConfigureAwait(false);
            var text = new StringBuilder();
            if (result.TryGetProperty("content", out var content)) {
                if (content.ValueKind != JsonValueKind.Array) throw InvalidResponse();
                foreach (var part in content.EnumerateArray()) {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    string? line = String(part, "type") switch {
                        "text" => String(part, "text"),
                        "resource" when part.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object
                            => String(resource, "text") ?? "[资源]",
                        "resource_link" => String(part, "uri"),
                        "image" => "[图像]",
                        "audio" => "[音频]",
                        _ => null,
                    };
                    if (!string.IsNullOrEmpty(line)) {
                        if (text.Length > 0) text.Append('\n');
                        text.Append(Limit(line, MaxOutputChars - text.Length));
                    }
                    if (text.Length >= MaxOutputChars) break;
                }
            }
            if (result.TryGetProperty("structuredContent", out var structured) && text.Length < MaxOutputChars) {
                if (text.Length > 0) text.Append('\n');
                text.Append(Limit(structured.GetRawText(), MaxOutputChars - text.Length));
            }
            bool failed = result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
            if (text.Length == 0) text.Append(failed ? "MCP 工具报告执行失败。" : "MCP 工具执行完毕，没有文本结果。");
            return new(!failed, text.ToString());
        }

        internal static AgentMcpException InvalidResponse() => new("MCP 服务返回的协议消息无效。");
        static string? String(JsonElement obj, string key) => obj.TryGetProperty(key, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        static string Limit(string text, int length) => length <= 0 ? string.Empty
            : text.Length <= length ? text : text[..(length - 1)] + "…";

        // The client advertises no sampling, filesystem roots or elicitation capabilities. Handle only protocol ping.
        internal static async Task<JsonElement?> ReadMessageAsync(JsonElement message, long expectedId,
                Func<byte[], CancellationToken, Task> reply, CancellationToken token) {
            if (message.ValueKind != JsonValueKind.Object || String(message, "jsonrpc") != "2.0") throw InvalidResponse();
            bool hasId = message.TryGetProperty("id", out var id);
            if (message.TryGetProperty("method", out var method)) {
                if (method.ValueKind != JsonValueKind.String) throw InvalidResponse();
                if (hasId && id.ValueKind is JsonValueKind.Number or JsonValueKind.String) {
                    var bytes = method.GetString() == "ping"
                        ? JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result = new { } })
                        : JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not supported" } });
                    await reply(bytes, token).ConfigureAwait(false);
                }
                return null;
            }
            if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var value) || value != expectedId)
                return null;
            if (message.TryGetProperty("error", out var error)) {
                if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("code", out var code)
                        || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var number)) throw InvalidResponse();
                // Server exception messages/data can echo tokens, headers, URLs and local paths.
                throw new AgentMcpRpcException(number);
            }
            if (!message.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw InvalidResponse();
            return result.Clone();
        }
    }

    internal sealed class AgentMcpRpcException : AgentMcpException {
        internal AgentMcpRpcException(int code) : base($"MCP 服务返回 JSON-RPC 错误（{code}）。") { }
    }

    /// <summary>Bounds both a single unterminated line and a stream of tiny notifications/heartbeats.</summary>
    internal sealed class AgentMcpReadBudget : Stream {
        internal const int MaxBytes = 1024 * 1024;
        readonly Stream source;
        int remaining = MaxBytes;
        internal AgentMcpReadBudget(Stream source) { this.source = source; }
        internal void Reset() => remaining = MaxBytes;
        int Account(int count) {
            remaining -= count;
            if (remaining < 0) throw new AgentMcpException("MCP 响应超过 1 MiB 上限。");
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) =>
            Account(source.Read(buffer, offset, Math.Min(count, remaining + 1)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Account(await source.ReadAsync(buffer[..Math.Min(buffer.Length, remaining + 1)], token).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
