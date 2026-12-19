using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Extensions {
    /// <summary>Streamable HTTP: one pinned endpoint and session, including server requests on a POST's SSE stream.</summary>
    internal sealed class AgentMcpHttp : IAgentMcpWire {
        static readonly HttpClient shared = new(new SocketsHttpHandler {
            AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }) { Timeout = Timeout.InfiniteTimeSpan };
        readonly HttpClient client;
        readonly AgentMcpServer server;
        string? session;
        public string? ProtocolVersion { private get; set; }

        internal AgentMcpHttp(AgentMcpServer server, HttpClient? client = null) {
            this.server = server;
            this.client = client ?? shared;
        }

        HttpRequestMessage Request(HttpMethod method, byte[]? frame) {
            var request = new HttpRequestMessage(method, server.Url);
            try {
                if (frame != null) {
                    request.Content = new ByteArrayContent(frame);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                if (ProtocolVersion != null) request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
                if (session != null) request.Headers.Add("Mcp-Session-Id", session);
                foreach (var (name, value) in server.Headers) {
                    if (!request.Headers.TryAddWithoutValidation(name, value)) throw new AgentMcpException("HTTP 请求头无效。");
                }
                return request;
            } catch { request.Dispose(); throw; }
        }

        public async Task<JsonElement?> ExchangeAsync(byte[] frame, long? requestId, CancellationToken token) {
            using var request = Request(HttpMethod.Post, frame);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new AgentMcpException($"MCP 服务返回 HTTP {(int)response.StatusCode}。");
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) {
                var values = ids.Take(2).ToArray();
                if (values.Length != 1 || values[0].Length is 0 or > 1024 || values[0].Any(c => c < '!' || c > '~')
                        || (ProtocolVersion != null && values[0] != session)) throw AgentMcpProtocol.InvalidResponse();
                session = values[0];
            }
            if (requestId == null) return null;
            if (response.Content.Headers.ContentLength > AgentMcpReadBudget.MaxBytes)
                throw new AgentMcpException("MCP 响应超过 1 MiB 上限。");
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var bounded = new AgentMcpReadBudget(body);
            string? media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            async Task Reply(byte[] bytes, CancellationToken ct) => await ExchangeAsync(bytes, null, ct).ConfigureAwait(false);
            if (media == "text/event-stream") {
                using var reader = new StreamReader(bounded, new UTF8Encoding(false, true));
                var data = new StringBuilder();
                string eventType = string.Empty;
                while (true) {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line)) {
                        if (data.Length > 0 && eventType is "" or "message") {
                            using var message = JsonDocument.Parse(data.ToString());
                            var result = await AgentMcpProtocol.ReadMessageAsync(message.RootElement, requestId.Value, Reply, token).ConfigureAwait(false);
                            if (result != null) return result;
                        }
                        if (line == null) break;
                        data.Clear();
                        eventType = string.Empty;
                    } else if (line.StartsWith("data:", StringComparison.Ordinal)) {
                        if (data.Length > 0) data.Append('\n');
                        data.Append(line.AsSpan(5).TrimStart(' '));
                    } else if (line.StartsWith("event:", StringComparison.Ordinal)) {
                        eventType = line[6..].Trim();
                    }
                }
            } else if (media == "application/json" || (media != null && media.EndsWith("+json", StringComparison.Ordinal))) {
                using var message = await JsonDocument.ParseAsync(bounded, cancellationToken: token).ConfigureAwait(false);
                var result = await AgentMcpProtocol.ReadMessageAsync(message.RootElement, requestId.Value, Reply, token).ConfigureAwait(false);
                if (result != null) return result;
            } else throw new AgentMcpException("MCP 端点没有返回 JSON 或 SSE，请检查服务地址。");
            throw new AgentMcpException("MCP 响应中没有匹配当前请求 ID 的结果。");
        }

        public async ValueTask DisposeAsync() {
            if (session == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try {
                using var request = Request(HttpMethod.Delete, null);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                // Servers that do not support client termination may return 405; the local session is closed either way.
            } catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { }
            finally { session = null; }
        }
    }
}
