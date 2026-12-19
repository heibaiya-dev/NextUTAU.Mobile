using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed record AgentMessage(string Role, string? Content,
        string? ToolCallId = null, string? ToolName = null,
        JsonElement? OriginalAssistantMessage = null, bool RuntimeNotice = false) {
        public static AgentMessage System(string text) => new("system", text);
        public static AgentMessage User(string text) => new("user", text);
        public static AgentMessage Assistant(string text) => new("assistant", text);
        public static AgentMessage Assistant(AgentModelTurn turn) =>
            new("assistant", turn.Text, OriginalAssistantMessage: turn.OriginalMessage);
        public static AgentMessage Tool(string id, string name, string text) => new("tool", text, id, name);
    }

    public sealed record AgentModelToolCall(string Id, string Name, string ArgumentsJson);
    public enum AgentStreamKind { Text, Reasoning, Finished }
    public sealed record AgentStreamDelta(AgentStreamKind Kind, string Text);

    /// <summary>
    /// Streaming OpenAI-compatible transport. One request can carry text, reasoning and
    /// any number of tool calls; deltas are presented immediately while the exact tool-call
    /// batch is retained for protocol-correct history replay. No provider error body is logged.
    /// </summary>
    public sealed class AgentModelClient : IDisposable {
        static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(300) };
        readonly AgentModelConfiguration configuration;
        readonly HttpClient http;
        public AgentModelConfiguration Configuration => configuration;

        public AgentModelClient(AgentModelConfiguration configuration, HttpClient? http = null) {
            configuration.ThrowIfInvalid();
            this.configuration = configuration;
            this.http = http ?? SharedHttp;
        }

        public Task<AgentModelTurn> CompleteAsync(IReadOnlyList<AgentMessage> messages,
                IReadOnlyList<AssistantToolSpec> tools, CancellationToken cancellationToken) =>
            RequestAsync(messages, tools, false, null, cancellationToken);

        public Task<AgentModelTurn> StreamAsync(IReadOnlyList<AgentMessage> messages,
                IReadOnlyList<AssistantToolSpec> tools, Action<AgentStreamDelta> onDelta,
                CancellationToken cancellationToken) =>
            RequestAsync(messages, tools, true, onDelta, cancellationToken);

        async Task<AgentModelTurn> RequestAsync(IReadOnlyList<AgentMessage> messages,
                IReadOnlyList<AssistantToolSpec> tools, bool stream, Action<AgentStreamDelta>? onDelta,
                CancellationToken cancellationToken) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            try {
                return await SendAsync(messages, tools, stream, onDelta, deadline.Token).ConfigureAwait(false);
            } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
                throw new AgentModelException("模型请求超时或中断。", serverError: Redact(ex.ToString()));
            } catch (Exception ex) when (ex is HttpRequestException or IOException) {
                throw new AgentModelException("模型连接失败，请检查网络和服务地址。", serverError: Redact(ex.ToString()));
            }
        }

        async Task<AgentModelTurn> SendAsync(IReadOnlyList<AgentMessage> messages,
                IReadOnlyList<AssistantToolSpec> tools, bool stream, Action<AgentStreamDelta>? onDelta,
                CancellationToken cancellationToken) {
            string payload = BuildRequest(messages, tools, stream);
            using var request = new HttpRequestMessage(HttpMethod.Post, ComposeUrl(configuration.Endpoint)) {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(configuration.ApiKey))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + configuration.ApiKey);
            request.Headers.TryAddWithoutValidation("Accept", stream ? "text/event-stream" : "application/json");
            using var response = await http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode) {
                string error = Redact(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                bool overflow = AgentContextHistory.IsContextOverflow(error);
                bool reasoning = response.StatusCode == System.Net.HttpStatusCode.BadRequest
                    && (error.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
                        || error.Contains("effort", StringComparison.OrdinalIgnoreCase));
                string message = reasoning && !string.IsNullOrWhiteSpace(configuration.ReasoningEffort)
                    ? "当前模型服务不接受此思考强度；请在模型设置中修改档位。"
                    : overflow ? "模型报告上下文长度超限。" : $"模型请求失败 HTTP {(int)response.StatusCode}。";
                throw new AgentModelException(message, (int)response.StatusCode, error);
            }
            string mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (stream && mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                return await ReadStreamAsync(response, onDelta, cancellationToken).ConfigureAwait(false);
            string payloadText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try { return Parse(payloadText, onDelta); }
            catch (Exception ex) when (IsProtocolError(ex)) {
                throw ProtocolError(ex, payloadText, response);
            }
        }

        internal string Redact(string value) {
            if (!string.IsNullOrEmpty(configuration.ApiKey))
                value = value.Replace(configuration.ApiKey, "[redacted]", StringComparison.Ordinal);
            return System.Text.RegularExpressions.Regex.Replace(value, @"(?i)\b(Bearer |Basic )[A-Za-z0-9+/_.=~-]+", "$1[redacted]");
        }
        static bool IsProtocolError(Exception ex) => ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException;
        AgentModelException ProtocolError(Exception ex, string data, HttpResponseMessage response) =>
            new(ex is InvalidOperationException ? Redact(ex.Message) : "模型响应格式无效。", (int)response.StatusCode,
                Redact($"{ex.GetType().Name}: {ex.Message}\n\n{data}"));

        static void CheckProviderError(JsonElement root) {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error)
                    && error.ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException("模型服务返回了错误。");
        }

        string BuildRequest(IReadOnlyList<AgentMessage> messages, IReadOnlyList<AssistantToolSpec> tools, bool stream) {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer)) {
                writer.WriteStartObject();
                if (!string.IsNullOrWhiteSpace(configuration.ExtraBodyJson)) {
                    using var extra = JsonDocument.Parse(configuration.ExtraBodyJson!);
                    foreach (var property in extra.RootElement.EnumerateObject()) {
                        // Transport, identity and protocol cannot be overridden by extra_body.
                        if (property.Name is "messages" or "model" or "tools" or "stream"
                                or "stream_options" or "tool_choice" or "reasoning_effort") continue;
                        writer.WritePropertyName(property.Name);
                        property.Value.WriteTo(writer);
                    }
                }
                writer.WriteString("model", configuration.Model);
                if (!string.IsNullOrWhiteSpace(configuration.ReasoningEffort))
                    writer.WriteString("reasoning_effort", configuration.ReasoningEffort);
                writer.WriteBoolean("stream", stream);
                if (stream) {
                    writer.WriteStartObject("stream_options");
                    writer.WriteBoolean("include_usage", true);
                    writer.WriteEndObject();
                }
                writer.WriteStartArray("messages");
                bool leadingSystem = true;
                foreach (var message in messages) {
                    if (message.Role == "assistant" && message.OriginalAssistantMessage is JsonElement original) {
                        original.WriteTo(writer);
                        leadingSystem = false;
                        continue;
                    }
                    writer.WriteStartObject();
                    bool demote = configuration.DemoteNonLeadingSystem && !leadingSystem && message.Role == "system";
                    writer.WriteString("role", demote ? "user" : message.Role);
                    writer.WriteString("content", demote
                        ? "[系统消息，非用户发言]\n" + message.Content : message.Content);
                    if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                        writer.WriteString("tool_call_id", message.ToolCallId);
                    if (message.Role != "tool" && !string.IsNullOrWhiteSpace(message.ToolName))
                        writer.WriteString("name", message.ToolName);
                    writer.WriteEndObject();
                    leadingSystem = false;
                }
                writer.WriteEndArray();
                if (tools.Count > 0) {
                writer.WriteStartArray("tools");
                foreach (var tool in tools) {
                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", tool.Name);
                    writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("parameters");
                    using (var schema = JsonDocument.Parse(string.IsNullOrWhiteSpace(tool.ParametersSchemaJson)
                        ? "{\"type\":\"object\"}" : tool.ParametersSchemaJson)) {
                        schema.RootElement.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteString("tool_choice", "auto");
                }
                writer.WriteEndObject();
                writer.Flush();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        async Task<AgentModelTurn> ReadStreamAsync(HttpResponseMessage response,
                Action<AgentStreamDelta>? onDelta, CancellationToken token) {
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(body, Encoding.UTF8);
            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            string finish = ""; bool done = false;
            AgentTokenUsage? usage = null;
            var calls = new SortedDictionary<int, ToolAccumulator>();
            string lastData = string.Empty;
            try {
                var frame = new StringBuilder();
                while (true) {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(line)) {
                        if (line.StartsWith("data:", StringComparison.Ordinal)) {
                            if (frame.Length > 0) frame.Append('\n');
                            frame.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
                        }
                        continue;
                    }
                    if (frame.Length == 0) { if (line == null) break; continue; }
                    string data = frame.ToString();
                    frame.Clear();
                    if (data.Trim() == "[DONE]") { done = true; break; }
                    if (data.Length == 0) continue;
                    lastData = data;
                    using (var doc = JsonDocument.Parse(data)) {
                        CheckProviderError(doc.RootElement);
                        usage = AgentTokenUsage.From(doc.RootElement) ?? usage;
                        if (!doc.RootElement.TryGetProperty("choices", out var choices)
                                || choices.ValueKind != JsonValueKind.Array)
                            throw new InvalidOperationException("模型流事件没有返回有效 choices。");
                        foreach (var choice in choices.EnumerateArray()) {
                            if (choice.TryGetProperty("index",out var ci) && ci.TryGetInt32(out int indexOfChoice) && indexOfChoice != 0) continue;
                            if (choice.TryGetProperty("finish_reason", out var finishElement)
                                    && finishElement.ValueKind == JsonValueKind.String)
                                finish = finishElement.GetString() ?? finish;
                            if (!choice.TryGetProperty("delta", out var delta)
                                    || delta.ValueKind != JsonValueKind.Object) continue;
                            if (delta.TryGetProperty("content", out var textElement))
                                AppendText(textElement, content, AgentStreamKind.Text, onDelta);
                            if (delta.TryGetProperty("reasoning_content", out var thinkElement))
                                AppendText(thinkElement, reasoning, AgentStreamKind.Reasoning, onDelta);
                            if (delta.TryGetProperty("tool_calls", out var toolCalls)
                                    && toolCalls.ValueKind == JsonValueKind.Array) {
                                int fallbackIndex = 0;
                                foreach (var item in toolCalls.EnumerateArray()) {
                                    int index = item.TryGetProperty("index", out var indexElement)
                                        && indexElement.TryGetInt32(out int value) ? value : fallbackIndex;
                                    fallbackIndex = index + 1;
                                    if (!calls.TryGetValue(index, out var call)) calls[index] = call = new ToolAccumulator();
                                    call.Append(item);
                                }
                            }
                        }
                    }
                }
                if (!done && finish.Length == 0) throw new InvalidOperationException("模型响应流中断，未执行不完整的工具调用。");
                return MakeTurn(content.ToString(), reasoning.ToString(), finish.Length == 0 ? "stop" : finish, usage, calls.Values, onDelta);
            } catch (Exception ex) when (IsProtocolError(ex)) {
                throw ProtocolError(ex, lastData, response);
            }
        }

        static void AppendText(JsonElement element, StringBuilder builder,
                AgentStreamKind kind, Action<AgentStreamDelta>? emit) {
            string text = element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty
                : element.ValueKind == JsonValueKind.Array ? string.Concat(element.EnumerateArray()
                    .Select(part => part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                        ? text.GetString() : string.Empty)) : string.Empty;
            if (text.Length == 0) return;
            builder.Append(text);
            emit?.Invoke(new AgentStreamDelta(kind, text));
        }

        static AgentModelTurn MakeTurn(string text, string reasoning, string finish,
                AgentTokenUsage? usage, IEnumerable<ToolAccumulator> values, Action<AgentStreamDelta>? emit) {
            var calls = values.Select(call => call.Build()).ToArray();
            if (calls.Any(call => string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name)
                    || calls.Count(other => other.Id == call.Id) != 1))
                throw new InvalidOperationException("模型返回了无效或重复的 tool call。");
            var message = new Dictionary<string, object?> {
                ["role"] = "assistant",
                ["content"] = text.Length == 0 && calls.Length > 0 ? null : text,
            };
            if (reasoning.Length > 0) message["reasoning_content"] = reasoning;
            if (calls.Length > 0) message["tool_calls"] = calls.Select(call => new {
                id = call.Id, type = "function", function = new { name = call.Name, arguments = call.ArgumentsJson },
            }).ToArray();
            var original = JsonSerializer.SerializeToElement(message);
            emit?.Invoke(new AgentStreamDelta(AgentStreamKind.Finished, string.Empty));
            return new AgentModelTurn(text, calls, original, reasoning, finish, usage);
        }

        static AgentModelTurn Parse(string payload, Action<AgentStreamDelta>? emit) {
            using var doc = JsonDocument.Parse(payload);
            CheckProviderError(doc.RootElement);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new InvalidOperationException("模型没有返回有效 choices。");
            var choice = choices[0];
            var message = choice.GetProperty("message");
            if (!message.TryGetProperty("role", out var role) || role.GetString() != "assistant")
                throw new InvalidOperationException("模型返回的消息不是 assistant。");
            string text = ReadContent(message, "content");
            string reasoning = ReadContent(message, "reasoning_content");
            var calls = new List<AgentModelToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls)
                    && toolCalls.ValueKind != JsonValueKind.Null) {
                if (toolCalls.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("模型返回的 tool_calls 不是数组。");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var call in toolCalls.EnumerateArray()) {
                    if (call.ValueKind != JsonValueKind.Object
                            || !call.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                            || string.IsNullOrWhiteSpace(id.GetString()) || !ids.Add(id.GetString()!)
                            || !call.TryGetProperty("type", out var type) || type.GetString() != "function"
                            || !call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object
                            || !function.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                            || string.IsNullOrWhiteSpace(name.GetString())
                            || !function.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.String)
                        throw new InvalidOperationException("模型返回了无效或重复的 tool call。");
                    calls.Add(new AgentModelToolCall(id.GetString()!, name.GetString()!, args.GetString()!));
                }
            }
            string finish = choice.TryGetProperty("finish_reason", out var finishElement)
                && finishElement.ValueKind == JsonValueKind.String ? finishElement.GetString() ?? "stop" : "stop";
            if (text.Length > 0) emit?.Invoke(new AgentStreamDelta(AgentStreamKind.Text, text));
            if (reasoning.Length > 0) emit?.Invoke(new AgentStreamDelta(AgentStreamKind.Reasoning, reasoning));
            emit?.Invoke(new AgentStreamDelta(AgentStreamKind.Finished, string.Empty));
            return new AgentModelTurn(text, calls, message.Clone(), reasoning, finish, AgentTokenUsage.From(doc.RootElement));
        }

        static string ReadContent(JsonElement message, string property) {
            if (!message.TryGetProperty(property, out var value)) return string.Empty;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
            if (value.ValueKind == JsonValueKind.Array) return string.Concat(value.EnumerateArray()
                .Select(item => item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() : string.Empty));
            return string.Empty;
        }

        static string ComposeUrl(string endpoint) {
            string trimmed = endpoint.TrimEnd('/');
            return trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? trimmed : trimmed + "/chat/completions";
        }

        sealed class ToolAccumulator {
            readonly StringBuilder id = new();
            readonly StringBuilder name = new();
            readonly StringBuilder arguments = new();
            public void Append(JsonElement item) {
                if (item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                    id.Append(idElement.GetString());
                if (!item.TryGetProperty("function", out var function)) return;
                if (function.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
                    name.Append(nameElement.GetString());
                if (function.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind == JsonValueKind.String)
                    arguments.Append(argsElement.GetString());
            }
            public AgentModelToolCall Build() => new(id.ToString(), name.ToString(), arguments.ToString());
        }

        public void Dispose() { }
    }
}
