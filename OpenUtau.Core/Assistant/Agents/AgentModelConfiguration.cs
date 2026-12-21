using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// Effective model configuration. Channel-backed entries resolve connection fields at read time;
    /// the flat fields remain compatible with pre-channel settings.
    /// </summary>
    public sealed record AgentModelConfiguration(
        string Endpoint,
        string Model,
        string ApiKey,
        bool Enabled,
        string? ReasoningEffort = null) {
        public string Id { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Provider { get; init; } = "自定义供应商";
        public string ChannelId { get; init; } = string.Empty;
        [JsonIgnore] internal AgentRequestType RequestType { get; init; }
        public bool AllowAnonymous { get; init; }
        [JsonIgnore] public string? YegouGroupId { get; init; }
        [JsonIgnore] public string? YegouAccount { get; init; }
        [JsonIgnore] public bool HasYegouSession => YegouGroupId is { Length: > 0 } && Endpoint == YegouApi.Endpoint
            && YegouApi.CanUseAccount(YegouAccount);
        public int ContextWindow { get; init; }
        /// <summary>输出上限按模型独立设置。零表示由服务端决定。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int MaxOutputTokens { get; init; }
        /// <summary>记录用户是否已确认配置，允许特意清空自动推荐值。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ProfileConfigured { get; init; }
        /// <summary>只有仍由目录管理的字段才随启动同步更新。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public ModelProfileFieldsAuto AutomaticFields { get; init; }
        public IReadOnlyList<string> ReasoningEfforts { get; init; } = Array.Empty<string>();
        public string? ExtraBodyJson { get; init; }
        public bool DemoteNonLeadingSystem { get; init; }

        public static AgentModelConfiguration Current {
            get {
                if (string.IsNullOrWhiteSpace(Preferences.Default.AssistantModelRegistry)) return Legacy;
                return AgentModelCatalog.Selected ?? new("", "", "", false);
            }
        }

        static AgentModelConfiguration Legacy => new(
            Preferences.Default.AssistantLlmEndpoint?.Trim() ?? string.Empty,
            Preferences.Default.AssistantLlmModel?.Trim() ?? string.Empty,
            Preferences.Default.AssistantLlmKey?.Trim() ?? string.Empty,
            Preferences.Default.AssistantUseLlm,
            Preferences.Default.AssistantLlmReasoningEffort?.Trim());

        public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Model : DisplayName;

        /// <summary>优先使用渠道指定的类型，自动模式按实际模型 ID 判断。</summary>
        [JsonIgnore] public bool UsesResponses => RequestType switch {
            AgentRequestType.Responses => true,
            AgentRequestType.ChatCompletions => false,
            _ => IsResponsesModel(Model),
        };

        public static bool IsResponsesModel(string model) {
            string id = model.Trim();
            id = id[(id.LastIndexOf('/') + 1)..];
            if (id.StartsWith("openai:", StringComparison.OrdinalIgnoreCase)) id = id[7..];
            const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            return Regex.IsMatch(id, @"^(?:chatgpt(?:\d+o?)?|gpt[-_ ]?\d+(?:\.\d+)?o?|o[134]|codex)(?:$|[-_.: @\[])", flags)
                && !Regex.IsMatch(id, @"(?:^|[-_.])(?:audio|image|realtime|tts|transcribe)(?:$|[-_.])", flags);
        }

        /// <summary>同时接受服务根地址和完整推理路径，列模型和发消息都从同一个基础地址出发。</summary>
        public static string BaseEndpoint(string endpoint) {
            string url = endpoint.Trim().TrimEnd('/');
            const string chat = "/chat/completions", responses = "/responses";
            if (url.EndsWith(chat, StringComparison.OrdinalIgnoreCase)) url = url[..^chat.Length];
            else if (url.EndsWith(responses, StringComparison.OrdinalIgnoreCase)) url = url[..^responses.Length];
            if (url.Equals("https://api.openai.com", StringComparison.OrdinalIgnoreCase) ||
                    url.Equals(YegouApi.Issuer, StringComparison.OrdinalIgnoreCase)) url += "/v1";
            return url;
        }

        internal string InferencePath => UsesResponses ? "/responses" : "/chat/completions";

        /// <summary>旧版渠道的输出限制保存在额外参数中，手写参数优先，避免发送重复字段。</summary>
        [JsonIgnore]
        public bool HasOutputOverride {
            get {
                if (string.IsNullOrWhiteSpace(ExtraBodyJson)) return false;
                try {
                    using var doc = JsonDocument.Parse(ExtraBodyJson);
                    var body = doc.RootElement;
                    return body.ValueKind == JsonValueKind.Object && (body.TryGetProperty("max_tokens", out _)
                        || body.TryGetProperty("max_completion_tokens", out _) || body.TryGetProperty("max_output_tokens", out _));
                } catch (JsonException) { return false; }
            }
        }

        /// <summary>给已占用的上下文留出空间，使用当前协议的输出上限字段。</summary>
        internal void WriteOutputLimit(Utf8JsonWriter writer, int inputTokens) {
            if (MaxOutputTokens <= 0 || HasOutputOverride) return;
            int limit = ContextWindow > 0 ? Math.Min(MaxOutputTokens, Math.Max(1, ContextWindow - inputTokens)) : MaxOutputTokens;
            writer.WriteNumber(UsesResponses ? "max_output_tokens" : "max_tokens", limit);
        }

        public bool HasValidReasoningEffort {
            get {
                if (string.IsNullOrWhiteSpace(ReasoningEffort)) return true;
                return ReasoningEfforts.Contains(ReasoningEffort, StringComparer.Ordinal)
                    // Legacy entries predate the per-model capability declaration.
                    || (Id.Length == 0 && ReasoningEfforts.Count == 0 && ReasoningEffort is "low" or "medium" or "high");
            }
        }

        public bool HasValidExtraBody {
            get {
                if (string.IsNullOrWhiteSpace(ExtraBodyJson)) return true;
                try {
                    using var doc = JsonDocument.Parse(ExtraBodyJson);
                    return doc.RootElement.ValueKind == JsonValueKind.Object;
                } catch (JsonException) {
                    return false;
                }
            }
        }

        public bool IsValid => Enabled
            && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
            && AgentModelCatalog.IsChannelEndpoint(Endpoint)
            && !string.IsNullOrWhiteSpace(Model)
            && (YegouGroupId != null ? HasYegouSession : AllowAnonymous || !string.IsNullOrWhiteSpace(ApiKey))
            && ContextWindow >= 0
            && MaxOutputTokens >= 0 && (ContextWindow == 0 || MaxOutputTokens <= ContextWindow)
            && HasValidReasoningEffort
            && HasValidExtraBody;

        public string ValidationError {
            get {
                if (!Enabled) return "当前模型未启用。请在模型设置中启用一个模型。";
                if (string.IsNullOrWhiteSpace(Endpoint)) return "请填写供应商 API 地址。";
                if (!AgentModelCatalog.IsChannelEndpoint(Endpoint)) return "请使用不含密钥或查询参数的 HTTPS API 地址。";
                if (string.IsNullOrWhiteSpace(Model)) return "请填写 API 模型名称。";
                if (YegouGroupId != null && !HasYegouSession) return "请重新连接野狗 API 或选择当前账号的模型。";
                if (YegouGroupId == null && !AllowAnonymous && string.IsNullOrWhiteSpace(ApiKey)) return "请填写该供应商的 API Key。";
                if (ContextWindow < 0) return "上下文窗口不能为负数。";
                if (MaxOutputTokens < 0 || ContextWindow > 0 && MaxOutputTokens > ContextWindow)
                    return "最大输出长度应为非负整数，且不能超过上下文窗口。";
                if (!HasValidReasoningEffort) return "所选 reasoning_effort 不在此模型声明的档位中。";
                if (!HasValidExtraBody) return "高级请求参数必须是有效的 JSON 对象。";
                return string.Empty;
            }
        }

        public void ThrowIfInvalid() {
            if (!IsValid) throw new InvalidOperationException(ValidationError);
        }

        public AgentModelConfiguration WithIdentity(string id) => this with { Id = id };
    }

    /// <summary>
    /// Persistent model registry and per-model reasoning choice. Only the selected id is
    /// global; effort belongs to a model, not to whichever model happens to be open now.
    /// </summary>
    public static partial class AgentModelCatalog {
        static readonly Regex EffortPattern = new("^[a-z][a-z0-9_\\-]{0,23}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        public static readonly string[] KnownEfforts =
            { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };

        static IReadOnlyList<AgentModelConfiguration> StoredModels => ReadList<AgentModelConfiguration>(Preferences.Default.AssistantModelRegistry);

        public static IReadOnlyList<AgentModelConfiguration> Models {
            get {
                var list = Channels;
                var order = list.Select((ch, index) => (ch.Id, Index: index)).ToDictionary(e => e.Id, e => e.Index, StringComparer.Ordinal);
                var channels = list.ToDictionary(ch => ch.Id, StringComparer.Ordinal);
                var keys = new Dictionary<string, string>(StringComparer.Ordinal);
                // 旧版可能已保存生图或破甲模型。从助手候选列表隐藏，不删除原有配置。
                return StoredModels.Where(model => {
                    channels.TryGetValue(model.ChannelId ?? "", out var source);
                    if (!YegouApi.IsService(source?.Endpoint ?? model.Endpoint)) return true;
                    return YegouApi.IsChatModel(model.Model) &&
                        (source?.YegouGroupId == null || YegouApi.IsChatModel(source.YegouGroupId));
                })
                    .OrderBy(model => order.GetValueOrDefault(model.ChannelId, int.MaxValue)).Select(model => {
                    if (string.IsNullOrEmpty(model.ChannelId)) return model;
                    if (!channels.TryGetValue(model.ChannelId, out var channel)) return model with { Enabled = false };
                    if (!keys.TryGetValue(channel.Id, out string? key)) keys[channel.Id] = key = channel.ResolveKey();
                    return channel.Resolve(model, key);
                }).ToArray();
            }
        }

        public static AgentModelConfiguration? Selected {
            get {
                var models = Models;
                return models.FirstOrDefault(model => model.IsValid && model.Id == Preferences.Default.AssistantSelectedModelId)
                    ?? models.FirstOrDefault(model => model.IsValid)
                    ?? models.FirstOrDefault(model => model.Enabled && model.Id == Preferences.Default.AssistantSelectedModelId)
                    ?? models.FirstOrDefault(model => model.Enabled);
            }
        }

        public static AgentModelConfiguration? Find(string id) =>
            string.IsNullOrEmpty(id) ? null : Models.FirstOrDefault(model => model.Id == id);

        public static string EffortLabel(string? effort) => effort switch {
            null or "" => "默认",
            "none" => "关闭",
            "minimal" => "极低",
            "low" => "低",
            "medium" => "中",
            "high" => "高",
            "xhigh" => "极高",
            "max" => "最高",
            "ultra" => "Ultra",
            _ => effort,
        };

        public static bool IsEffort(string effort) => EffortPattern.IsMatch(effort);

        public static string NormalizeEfforts(string? text) {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var items = text.Split(new[] { '\r', '\n', ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim().ToLowerInvariant())
                .Where(item => item.Length > 0).ToArray();
            if (items.Any(item => !IsEffort(item)))
                throw new ArgumentException("思考档位只能包含小写字母、数字、_ 和 -，每行一个。");
            if (items.Distinct(StringComparer.Ordinal).Count() != items.Length)
                throw new ArgumentException("思考档位不能重复。");
            return string.Join("\n", items);
        }

        public static AgentModelConfiguration Save(AgentModelConfiguration draft) {
            if (string.IsNullOrWhiteSpace(draft.Model)) throw new ArgumentException("请填写 API 模型名称。");
            if (!draft.HasValidExtraBody) throw new ArgumentException("高级请求参数必须是 JSON 对象。");
            var models = StoredModels.ToList();
            string id = string.IsNullOrWhiteSpace(draft.Id) ? NewId() : draft.Id;
            var entry = ForStorage(draft with {
                Id = id,
                Model = draft.Model.Trim(),
                Endpoint = draft.Endpoint.Trim(),
                Provider = string.IsNullOrWhiteSpace(draft.Provider) ? "自定义供应商" : draft.Provider.Trim(),
                DisplayName = draft.DisplayName.Trim(),
                ReasoningEffort = draft.ReasoningEfforts.Contains(draft.ReasoningEffort, StringComparer.Ordinal)
                    ? draft.ReasoningEffort : null,
            });
            int index = models.FindIndex(model => model.Id == id);
            if (index >= 0) models[index] = entry; else models.Add(entry);
            SaveModels(models, Preferences.Default.AssistantSelectedModelId);
            return Find(entry.Id) ?? entry;
        }

        public static void Remove(string id) {
            var models = StoredModels.Where(model => model.Id != id).ToList();
            PruneSlots(models);
            SaveModels(models, Preferences.Default.AssistantSelectedModelId);
        }

        public static AgentModelConfiguration? Select(string id) {
            var selected = Find(id);
            if (selected?.IsValid != true) return null;
            Preferences.Default.AssistantSelectedModelId = id;
            Preferences.Save();
            return selected;
        }

        public static AgentModelConfiguration? SetEffort(string id, string? effort) {
            var models = StoredModels.ToList();
            int index = models.FindIndex(model => model.Id == id);
            if (index < 0) return null;
            var current = AgentModelProfile.FillLegacy(models[index]);
            if (!string.IsNullOrWhiteSpace(effort)
                    && !current.ReasoningEfforts.Contains(effort, StringComparer.Ordinal))
                throw new ArgumentException("当前模型没有声明这个思考强度。");
            models[index] = current with {
                ReasoningEffort = effort,
                AutomaticFields = current.AutomaticFields & ~ModelProfileFieldsAuto.DefaultEffort,
            };
            SaveModels(models, Preferences.Default.AssistantSelectedModelId);
            return models[index];
        }

        /// <summary>Convert exactly once. Explicit registry JSON wins over old flat fields.</summary>
        public static void MigrateLegacyIfNeeded() {
            var prefs = Preferences.Default;
            if (!string.IsNullOrWhiteSpace(prefs.AssistantModelRegistry)) return;
            if (string.IsNullOrWhiteSpace(prefs.AssistantLlmModel)
                    && string.IsNullOrWhiteSpace(prefs.AssistantLlmEndpoint)) return;
            var legacy = AgentModelConfiguration.Current;
            if (legacy.ReasoningEfforts.Count == 0 && !string.IsNullOrWhiteSpace(legacy.ReasoningEffort)) {
                legacy = legacy with { ReasoningEfforts = new[] { legacy.ReasoningEffort! } };
            }
            var entry = legacy with { Id = NewId(), Provider = "已迁移的配置", Enabled = prefs.AssistantUseLlm };
            SaveModels(new List<AgentModelConfiguration> { entry }, entry.Id);
        }

        static void SaveModels(IReadOnlyList<AgentModelConfiguration> models, string selectedId) {
            Preferences.Default.AssistantModelRegistry = JsonSerializer.Serialize(models.Select(ForStorage));
            var enabledChannels = Channels.Where(channel => channel.Enabled).Select(channel => channel.Id).ToHashSet();
            var enabled = models.Where(model => model.Enabled && (string.IsNullOrEmpty(model.ChannelId) || enabledChannels.Contains(model.ChannelId))).ToArray();
            Preferences.Default.AssistantSelectedModelId = enabled.FirstOrDefault(model => model.Id == selectedId)?.Id
                ?? enabled.FirstOrDefault()?.Id ?? string.Empty;
            // Flat fields are a one-time migration source; do not keep stale copies of credentials.
            Preferences.Default.AssistantUseLlm = false;
            Preferences.Default.AssistantLlmEndpoint = Preferences.Default.AssistantLlmModel = Preferences.Default.AssistantLlmKey = Preferences.Default.AssistantLlmReasoningEffort = string.Empty;
            Preferences.Save();
        }

        static string NewId() => "model-" + Guid.NewGuid().ToString("N")[..12];
    }
}
