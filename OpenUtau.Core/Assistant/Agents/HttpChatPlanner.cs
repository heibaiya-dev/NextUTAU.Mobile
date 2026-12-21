using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 可选的在线规划器：把一句中文指令转成工具调用（OpenAI 兼容的
    /// 按渠道配置选择 Responses 或 Chat Completions）。不做任何歌词生成，也不捆绑模型；
    /// 没配端点时整条链路自动跳过，配置失败一律静默降级到本地 RecipePlanner。
    ///
    /// 环境变量：
    /// <list type="bullet">
    /// <item><c>NEXTUTAU_LLM_ENDPOINT</c> 例如 https://api.example.com/v1</item>
    /// <item><c>NEXTUTAU_LLM_MODEL</c> 默认 gpt-4o-mini</item>
    /// <item><c>NEXTUTAU_LLM_KEY</c> Bearer token</item>
    /// </list>
    /// </summary>
    public sealed class HttpChatPlanner : IAssistantPlanner {
        const string EndpointVariable = "NEXTUTAU_LLM_ENDPOINT";
        const string ModelVariable = "NEXTUTAU_LLM_MODEL";
        const string KeyVariable = "NEXTUTAU_LLM_KEY";
        const string DefaultModel = "gpt-4o-mini";
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

        static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout };

        readonly IAgentToolPort? tools;
        readonly string? endpoint;
        readonly string model;
        readonly string? apiKey;
        readonly string? reasoningEffort;
        readonly HttpClient http;
        AgentModelConfiguration? managed;
        AgentModelConfiguration? responses;
        AgentModelConfiguration? outputSettings;

        HttpChatPlanner(IAgentToolPort? tools, string? endpoint, string model, string? apiKey,
                string? reasoningEffort, HttpClient? http) {
            this.tools = tools;
            this.endpoint = endpoint;
            this.model = model;
            this.apiKey = apiKey;
            this.reasoningEffort = reasoningEffort;
            this.http = http ?? Http;
        }

        /// <summary>优先读取应用设置；未配置时再读进程环境变量，兼容脚本/CI。</summary>
        public static HttpChatPlanner FromEnvironment(IAgentToolPort? tools = null) {
            return FromConfiguration(AgentModelConfiguration.Current, tools);
        }

        /// <summary>Construct a planner with an explicit model configuration and optional HTTP transport.</summary>
        public static HttpChatPlanner FromConfiguration(AgentModelConfiguration configuration,
                IAgentToolPort? tools = null, HttpClient? http = null) {
            string? endpoint = configuration.Enabled && configuration.HasValidReasoningEffort
                ? configuration.Endpoint : null;
            string model = configuration.Model;
            string? key = configuration.ApiKey;
            if (string.IsNullOrWhiteSpace(model)) {
                model = DefaultModel;
            }
            if (string.IsNullOrWhiteSpace(endpoint)) {
                return new HttpChatPlanner(tools, null, model, key, configuration.ReasoningEffort, http);
            }
            if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out _)) {
                // Endpoint strings may contain user information or query credentials.
                Log.Warning("Ignoring invalid model endpoint configuration.");
                return new HttpChatPlanner(tools, null, model, key, configuration.ReasoningEffort, http);
            }
            configuration = configuration with { Model = model };
            return new HttpChatPlanner(tools, endpoint!.Trim(), model, key, configuration.ReasoningEffort, http) {
                managed = configuration.YegouGroupId == null ? null : configuration,
                responses = configuration.UsesResponses ? configuration : null,
                outputSettings = configuration.MaxOutputTokens > 0 ? configuration : null,
            };
        }

        public string Id => "http";

        public string Name => "在线模型";

        public bool IsConfigured => endpoint != null && (managed?.IsValid ?? !string.IsNullOrWhiteSpace(apiKey));

        public string Model => model;

        public string Endpoint => endpoint ?? string.Empty;

        /// <summary>设置页「测试连接」：必须真的向兼容端点请求一次模型工具调用。</summary>
        public async Task<string> TestConnectionAsync(CancellationToken cancellationToken) {
            if (!IsConfigured) {
                return "请填写 API 地址并启用大模型。";
            }
            var plan = await PlanAsync("返回工程概况", AssistantContext.Empty, cancellationToken);
            return plan.Steps.Count > 0 || !string.IsNullOrWhiteSpace(plan.Summary)
                ? $"连接成功：{model}"
                : "连接已返回，但没有识别到有效回复。";
        }

        public static void ResetRuntimeConfiguration() {
            // 规划器每次运行重新构造，设置保存后无需重启。
        }

        public bool CanHandle(string instruction, AssistantContext context) =>
            IsConfigured && !string.IsNullOrWhiteSpace(instruction);

        public async Task<AssistantPlan> PlanAsync(
                string instruction,
                AssistantContext context,
                CancellationToken cancellationToken) {
            if (!CanHandle(instruction, context)) {
                return AssistantPlan.Empty(string.Empty);
            }
            try {
                if (responses != null) {
                    using var client = new AgentModelClient(responses, http);
                    var turn = await client.CompleteAsync([
                        AgentMessage.System("你是 NEXTUTAU 的编辑助手。把用户的中文指令翻译成工具调用，只调用给定的工具，不要编造工具名，不要生成歌词。"),
                        AgentMessage.User(instruction + "\n\n工程上下文：\n" + DescribeContext(context)),
                    ], tools?.Specs ?? [], cancellationToken).ConfigureAwait(false);
                    if (turn.ToolCalls.Count == 0) return AssistantPlan.Empty(turn.Text);
                    List<AssistantStep> steps = [.. turn.ToolCalls.Select(call => new AssistantStep(call.Name,
                        AssistantJson.Parse(call.ArgumentsJson), call.Name))];
                    return new AssistantPlan($"在线模型给出 {steps.Count} 个操作", steps);
                }
                string body = BuildRequest(instruction, context);
                using var request = new HttpRequestMessage(
                    HttpMethod.Post, ComposeUrl(endpoint!)) {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(apiKey)) {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                }
                using var response = managed != null
                    ? await YegouApi.SendChatAsync(managed, body, false, cancellationToken).ConfigureAwait(false)
                    : await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string payload = await response.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) {
                    // A service may echo credentials in its error body; never log that body.
                    Log.Warning("LLM planner request failed with HTTP {Status}", (int)response.StatusCode);
                    return AssistantPlan.Empty(string.Empty);
                }
                return ParseResponse(payload);
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                // 任何网络/解析问题都静默降级，让链路继续问下一个规划器。
                Log.Warning("LLM planner failed ({ErrorType}); trying the next planner.", e.GetType().Name);
                return AssistantPlan.Empty(string.Empty);
            }
        }

        static string ComposeUrl(string endpoint) {
            return AgentModelConfiguration.BaseEndpoint(endpoint) + "/chat/completions";
        }

        string BuildRequest(string instruction, AssistantContext context) {
            var specs = tools?.Specs ?? Array.Empty<AssistantToolSpec>();
            var functions = specs.Select(spec => new {
                type = "function",
                function = new {
                    name = spec.Name,
                    description = spec.Description,
                    parameters = SafeSchema(spec.ParametersSchemaJson),
                },
            }).ToArray();

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer)) {
                writer.WriteStartObject();
                writer.WriteString("model", model);
                outputSettings?.WriteOutputLimit(writer, AgentContextHistory.EstimateText(instruction)
                    + AgentContextHistory.EstimateText(DescribeContext(context))
                    + functions.Sum(f => AgentContextHistory.EstimateText(f.function.parameters.GetRawText())
                        + AgentContextHistory.EstimateText(f.function.description) + AgentContextHistory.EstimateText(f.function.name)) + 100);
                if (!string.IsNullOrWhiteSpace(reasoningEffort)) {
                    writer.WriteString("reasoning_effort", reasoningEffort);
                }
                writer.WriteBoolean("stream", false);
                writer.WriteNumber("temperature", 0);
                writer.WriteStartArray("messages");
                writer.WriteStartObject();
                writer.WriteString("role", "system");
                writer.WriteString("content",
                    "你是 NEXTUTAU 的编辑助手。把用户的中文指令翻译成工具调用；"
                    + "只调用给定的工具，不要编造工具名，不要生成歌词。");
                writer.WriteEndObject();
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WriteString("content", instruction + "\n\n工程上下文：\n" + DescribeContext(context));
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WritePropertyName("tools");
                JsonSerializer.Serialize(writer, functions);
                writer.WriteString("tool_choice", "auto");
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        static JsonElement SafeSchema(string schema) {
            try {
                using var doc = JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(schema) ? "{\"type\":\"object\"}" : schema);
                return doc.RootElement.Clone();
            } catch (JsonException) {
                using var doc = JsonDocument.Parse("{\"type\":\"object\"}");
                return doc.RootElement.Clone();
            }
        }

        static string DescribeContext(AssistantContext context) {
            if (context.Project == null) {
                return "（没有打开工程）";
            }
            int tracks = context.Project.tracks.Count;
            int notes = context.Part?.notes.Count ?? 0;
            int selected = context.SelectedNotes.Count;
            return $"工程「{context.Project.name}」，{tracks} 条轨道，当前片段 {notes} 个音符，已选中 {selected} 个。";
        }

        AssistantPlan ParseResponse(string payload) {
            try {
                using var document = JsonDocument.Parse(payload);
                if (!document.RootElement.TryGetProperty("choices", out var choices)
                        || choices.GetArrayLength() == 0) {
                    return AssistantPlan.Empty(string.Empty);
                }
                var message = choices[0].GetProperty("message");
                if (!message.TryGetProperty("tool_calls", out var calls)
                        || calls.ValueKind != JsonValueKind.Array
                        || calls.GetArrayLength() == 0) {
                    string text = message.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String
                        ? content.GetString() ?? string.Empty
                        : string.Empty;
                    return AssistantPlan.Empty(text);
                }
                var steps = new List<AssistantStep>();
                foreach (var call in calls.EnumerateArray()) {
                    if (!call.TryGetProperty("function", out var function)) {
                        continue;
                    }
                    string name = function.TryGetProperty("name", out var nameElement)
                        ? nameElement.GetString() ?? string.Empty
                        : string.Empty;
                    string arguments = function.TryGetProperty("arguments", out var argsElement)
                        ? argsElement.GetString() ?? "{}"
                        : "{}";
                    if (string.IsNullOrWhiteSpace(name)) {
                        continue;
                    }
                    JsonElement argumentsElement;
                    try {
                        argumentsElement = AssistantJson.Parse(arguments);
                    } catch (JsonException) {
                        argumentsElement = AssistantJson.Parse("{}");
                    }
                    steps.Add(new AssistantStep(name, argumentsElement, name));
                }
                if (steps.Count == 0) {
                    return AssistantPlan.Empty(string.Empty);
                }
                return new AssistantPlan($"在线模型给出 {steps.Count} 个操作", steps);
            } catch (Exception e) {
                Log.Warning(e, "Failed to parse LLM tool calls.");
                return AssistantPlan.Empty(string.Empty);
            }
        }
    }
}
