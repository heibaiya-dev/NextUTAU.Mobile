using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>仅在同一模型和渠道内回传无状态推理所需的输出项，不落盘、不跨供应商发送。</summary>
    internal sealed record ResponseReplay(string Endpoint, string Model, string Channel, JsonElement[] Items);

    public sealed partial class AgentModelClient {
        /// <summary>Responses 使用扁平函数声明、独立输入项和嵌套思考参数。</summary>
        string BuildResponsesRequest(IReadOnlyList<AgentMessage> messages, IReadOnlyList<AssistantToolSpec> tools, bool stream) {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer)) {
                writer.WriteStartObject();
                writer.WriteString("model", configuration.Model);
                writer.WriteBoolean("stream", stream);
                writer.WriteBoolean("store", false);
                writer.WriteStartArray("include");
                writer.WriteStringValue("reasoning.encrypted_content");
                writer.WriteEndArray();
                WriteResponseOptions(writer);
                if (configuration.MaxOutputTokens > 0) {
                    int input = messages.Sum(AgentContextHistory.Estimate) + tools.Sum(t =>
                        AgentContextHistory.EstimateText(t.Name) + AgentContextHistory.EstimateText(t.Description)
                        + AgentContextHistory.EstimateText(t.ParametersSchemaJson));
                    configuration.WriteOutputLimit(writer, input);
                }
                writer.WriteStartArray("input");
                bool first = true;
                foreach (var message in messages) {
                    WriteInput(writer, message, first);
                    first = false;
                }
                writer.WriteEndArray();
                if (tools.Count > 0) {
                    writer.WriteStartArray("tools");
                    foreach (var tool in tools) {
                        writer.WriteStartObject();
                        writer.WriteString("type", "function");
                        writer.WriteString("name", tool.Name);
                        writer.WriteString("description", tool.Description);
                        writer.WriteBoolean("strict", false);
                        writer.WritePropertyName("parameters");
                        tool.Parameters.WriteTo(writer);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteString("tool_choice", "auto");
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        void WriteResponseOptions(Utf8JsonWriter writer) {
            using var extra = string.IsNullOrWhiteSpace(configuration.ExtraBodyJson)
                ? null : JsonDocument.Parse(configuration.ExtraBodyJson);
            string? effort = configuration.ReasoningEffort;
            JsonElement reasoning = default;
            if (extra != null) {
                var body = extra.RootElement;
                foreach (var field in body.EnumerateObject()) {
                    if (field.Name is "input" or "messages" or "instructions" or "model" or "tools" or "tool_choice"
                            or "stream" or "stream_options" or "reasoning" or "reasoning_effort" or "thinking"
                            or "store" or "include" or "previous_response_id" or "conversation" or "background"
                            or "max_tokens" or "max_completion_tokens" or "max_output_tokens") continue;
                    field.WriteTo(writer);
                }
                if (body.TryGetProperty("max_output_tokens", out var limit) ||
                        body.TryGetProperty("max_completion_tokens", out limit) || body.TryGetProperty("max_tokens", out limit)) {
                    writer.WritePropertyName("max_output_tokens");
                    limit.WriteTo(writer);
                }
                body.TryGetProperty("reasoning", out reasoning);
                if (string.IsNullOrWhiteSpace(effort))
                    effort = StringField(reasoning, "effort") ?? StringField(body, "reasoning_effort");
            }
            if (!string.IsNullOrWhiteSpace(effort) || reasoning.ValueKind == JsonValueKind.Object) {
                writer.WriteStartObject("reasoning");
                if (reasoning.ValueKind == JsonValueKind.Object)
                    foreach (var field in reasoning.EnumerateObject())
                        if (field.Name != "effort") field.WriteTo(writer);
                if (!string.IsNullOrWhiteSpace(effort)) writer.WriteString("effort", effort);
                writer.WriteEndObject();
            }
        }

        void WriteInput(Utf8JsonWriter writer, AgentMessage message, bool first) {
            if (message.Role == "tool") {
                JsonSerializer.Serialize(writer, new {
                    type = "function_call_output", call_id = message.ToolCallId, output = message.Content ?? "",
                });
                return;
            }
            if (message.Role == "assistant" && message.Replay is { } replay &&
                    replay.Endpoint == configuration.Endpoint && replay.Model == configuration.Model &&
                    replay.Channel == configuration.ChannelId) {
                foreach (var item in replay.Items) item.WriteTo(writer);
                return;
            }
            // 旧会话和切换渠道后的会话使用通用工具记录，保留工具与返回值的配对。
            if (message.Role == "assistant" && message.OriginalAssistantMessage is JsonElement original &&
                    original.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array &&
                    calls.GetArrayLength() > 0) {
                if (!string.IsNullOrEmpty(message.Content))
                    JsonSerializer.Serialize(writer, new { role = "assistant", content = message.Content });
                foreach (var call in calls.EnumerateArray()) {
                    var function = call.GetProperty("function");
                    JsonSerializer.Serialize(writer, new {
                        type = "function_call", call_id = call.GetProperty("id").GetString(),
                        name = function.GetProperty("name").GetString(), arguments = function.GetProperty("arguments").GetString(),
                    });
                }
                return;
            }
            bool demote = configuration.DemoteNonLeadingSystem && !first && message.Role == "system";
            JsonSerializer.Serialize(writer, new {
                role = demote ? "user" : message.Role,
                content = demote ? "[系统消息，非用户发言]\n" + message.Content : message.Content ?? "",
            });
        }

        static string? StringField(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field)
                && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        /// <summary>只接受完整结束的响应。流式增量只用于显示，未完成的函数不得进入执行队列。</summary>
        async Task<AgentModelTurn> ReadResponsesAsync(HttpResponseMessage response, string mediaType,
                Action<AgentStreamDelta>? emit, CancellationToken token) {
            string data = "";
            try {
                if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase)) {
                    data = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(data);
                    return ReadOutput(document.RootElement, [], "", "", emit);
                }
                using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var text = new StringBuilder();
                var summary = new StringBuilder();
                var items = new SortedDictionary<int, JsonElement>();
                var pending = new Dictionary<int, (string CallId, string Name)>();
                var finished = new HashSet<int>();
                await foreach (var frame in SseParser.Create(body).EnumerateAsync(token).ConfigureAwait(false)) {
                    data = frame.Data;
                    if (data.Trim() == "[DONE]") break;
                    if (string.IsNullOrWhiteSpace(data)) continue;
                    using var eventDoc = JsonDocument.Parse(data);
                    var evt = eventDoc.RootElement;
                    string type = StringField(evt, "type") ?? frame.EventType;
                    switch (type) {
                        case "response.output_text.delta":
                        case "response.refusal.delta":
                        case "response.reasoning_summary_text.delta":
                            bool reasoning = type == "response.reasoning_summary_text.delta";
                            string delta = StringField(evt, "delta") ?? "";
                            (reasoning ? summary : text).Append(delta);
                            if (delta.Length != 0) emit?.Invoke(new(reasoning ? AgentStreamKind.Reasoning : AgentStreamKind.Text, delta));
                            break;
                        case "response.output_item.added":
                            var added = evt.GetProperty("item");
                            if (StringField(added, "type") == "function_call" &&
                                    StringField(added, "call_id") is string callId && StringField(added, "name") is string name)
                                pending[evt.GetProperty("output_index").GetInt32()] = (callId, name);
                            break;
                        case "response.function_call_arguments.done":
                            // 部分兼容网关省略 output_item.done，仍须等整轮 completed 后才可使用。
                            int slot = evt.GetProperty("output_index").GetInt32();
                            if (!finished.Contains(slot) && pending.TryGetValue(slot, out var call) &&
                                    StringField(evt, "arguments") is string args) {
                                items[slot] = JsonSerializer.SerializeToElement(new {
                                    type = "function_call", call_id = call.CallId, name = call.Name, arguments = args,
                                });
                            }
                            break;
                        case "response.output_item.done":
                            int index = evt.GetProperty("output_index").GetInt32();
                            if (index < 0 || !finished.Add(index))
                                throw new InvalidOperationException("Responses 输出项索引重复或无效。");
                            items[index] = evt.GetProperty("item").Clone();
                            break;
                        case "response.completed":
                            token.ThrowIfCancellationRequested();
                            var final = evt.GetProperty("response");
                            if ((!final.TryGetProperty("output", out var output) || output.GetArrayLength() == 0) &&
                                    pending.Keys.Any(k => !items.ContainsKey(k)))
                                throw new InvalidOperationException("Responses 工具参数未完成，未执行。");
                            return ReadOutput(final, [.. items.Values], text.ToString(), summary.ToString(), emit);
                        case "error":
                        case "response.failed":
                        case "response.incomplete":
                        case "response.cancelled":
                            throw new InvalidOperationException("Responses 请求失败或被截断，未执行工具。");
                    }
                }
                throw new InvalidOperationException("Responses 响应流中断，未执行不完整的工具调用。");
            } catch (Exception ex) when (IsProtocolError(ex)) {
                throw ProtocolError(ex, data, response);
            }
        }

        AgentModelTurn ReadOutput(JsonElement root, JsonElement[] completed, string shown, string shownSummary,
                Action<AgentStreamDelta>? emit) {
            CheckProviderError(root);
            if (StringField(root, "status") is string status && status != "completed")
                throw new InvalidOperationException("Responses 未正常完成，未执行工具。");
            IEnumerable<JsonElement> items = completed;
            if (root.TryGetProperty("output", out var output)) {
                if (output.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Responses 输出格式无效。");
                if (output.GetArrayLength() > 0) items = output.EnumerateArray();
            }
            var text = new StringBuilder();
            var summary = new StringBuilder();
            var calls = new List<AgentModelToolCall>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var replay = new List<JsonElement>();
            foreach (var item in items) {
                if (StringField(item, "status") is string itemStatus && itemStatus != "completed")
                    throw new InvalidOperationException("Responses 输出项未完成，未执行工具。");
                switch (StringField(item, "type")) {
                    case "reasoning":
                        if (item.TryGetProperty("summary", out var parts) && parts.ValueKind == JsonValueKind.Array)
                            foreach (var part in parts.EnumerateArray()) summary.Append(StringField(part, "text"));
                        if (!string.IsNullOrEmpty(StringField(item, "encrypted_content"))) replay.Add(item.Clone());
                        break;
                    case "message":
                        if (StringField(item, "role") is string role && role != "assistant")
                            throw new InvalidOperationException("Responses 返回了非助手消息。");
                        foreach (var part in item.GetProperty("content").EnumerateArray()) {
                            if (StringField(part, "type") == "output_text") text.Append(StringField(part, "text"));
                            if (StringField(part, "type") == "refusal") text.Append(StringField(part, "refusal"));
                        }
                        replay.Add(item.Clone());
                        break;
                    case "function_call":
                        string? id = StringField(item, "call_id"), name = StringField(item, "name");
                        string? arguments = StringField(item, "arguments");
                        if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(name) ||
                                string.IsNullOrWhiteSpace(arguments))
                            throw new InvalidOperationException("Responses 工具调用无效或重复，未执行。");
                        using (var args = JsonDocument.Parse(arguments)) {
                            if (args.RootElement.ValueKind != JsonValueKind.Object)
                                throw new InvalidOperationException("Responses 工具参数必须是 JSON 对象。");
                        }
                        calls.Add(new(id, name, arguments));
                        replay.Add(item.Clone());
                        break;
                }
            }
            string answer = text.Length > 0 ? text.ToString() : StringField(root, "output_text") ?? shown;
            string reason = summary.Length > 0 ? summary.ToString() : shownSummary;
            if (answer.Length == 0 && calls.Count == 0)
                throw new InvalidOperationException("Responses 没有返回可用的文本或工具调用。");
            var message = new Dictionary<string, object?> {
                ["role"] = "assistant", ["content"] = answer.Length == 0 ? null : answer,
            };
            if (calls.Count > 0) message["tool_calls"] = calls.Select(c => new {
                id = c.Id, type = "function", function = new { name = c.Name, arguments = c.ArgumentsJson },
            });
            if (reason.Length > shownSummary.Length && reason.StartsWith(shownSummary, StringComparison.Ordinal))
                emit?.Invoke(new(AgentStreamKind.Reasoning, reason[shownSummary.Length..]));
            if (answer.Length > shown.Length && answer.StartsWith(shown, StringComparison.Ordinal))
                emit?.Invoke(new(AgentStreamKind.Text, answer[shown.Length..]));
            emit?.Invoke(new(AgentStreamKind.Finished, ""));
            return new AgentModelTurn(answer, calls, JsonSerializer.SerializeToElement(message), reason,
                    calls.Count == 0 ? "stop" : "tool_calls", AgentTokenUsage.From(root)) {
                Replay = calls.Count == 0 ? null : new(configuration.Endpoint, configuration.Model, configuration.ChannelId, [.. replay]),
            };
        }
    }
}
