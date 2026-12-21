using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>渠道用于提交模型请求的 API 类型。</summary>
    public enum AgentRequestType {
        Auto,
        ChatCompletions,
        Responses,
    }

    public sealed record AgentModelChannel(string Id, string Name, string Endpoint, bool Enabled = true,
        bool AllowAnonymous = false, string ProtectedKey = "", string KeyEnvironment = "") {
        /// <summary>自动识别兼容未设置请求类型的旧渠道。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public AgentRequestType RequestType { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? YegouGroupId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? YegouAccount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DefaultModelContextWindow { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DefaultModelMaxOutputTokens { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? DefaultModelReasoningEfforts { get; init; }

        public AgentModelConfiguration CreateModelDraft(string model = "") => AgentModelProfile.Fill(new("", model, "", true) {
            Id = AgentModelCatalog.NewModelId(),
            ContextWindow = DefaultModelContextWindow,
            ReasoningEfforts = DefaultModelReasoningEfforts ?? Array.Empty<string>(),
            ExtraBodyJson = DefaultModelMaxOutputTokens > 0 ? JsonSerializer.Serialize(new { max_tokens = DefaultModelMaxOutputTokens }) : null,
        });

        [JsonIgnore] public bool HasKey => ProtectedKey.Length > 0 || KeyEnvironment.Length > 0;
        public string ResolveKey() {
            if (AllowAnonymous || YegouGroupId != null) return "";
            if (KeyEnvironment.Length != 0) return Environment.GetEnvironmentVariable(KeyEnvironment)?.Trim() ?? "";
            if (ProtectedKey.Length == 0 || !AgentSecretProtection.Available) return "";
            try { return AgentSecretProtection.Unprotect(ProtectedKey); }
            catch (Exception e) when (e is FormatException or CryptographicException) { return ""; }
        }
        public AgentModelConfiguration Resolve(AgentModelConfiguration model) => Resolve(model, ResolveKey());
        internal AgentModelConfiguration Resolve(AgentModelConfiguration model, string key) {
            return AgentModelProfile.FillLegacy(model) with {
                Endpoint = Endpoint, Provider = Name, ApiKey = key, ChannelId = Id,
                RequestType = RequestType,
                YegouGroupId = YegouGroupId, YegouAccount = YegouAccount,
                Enabled = model.Enabled && Enabled, AllowAnonymous = AllowAnonymous,
            };
        }
        public AgentModelChannel WithNewKey(string key) => this with {
            ProtectedKey = AgentSecretProtection.Protect(key), KeyEnvironment = "", AllowAnonymous = false,
        };
    }

    public sealed record AgentSubAgentModelChoice(string ModelId, string Description);

    public static partial class AgentModelCatalog {
        public static IReadOnlyList<AgentModelChannel> Channels => ReadList<AgentModelChannel>(Preferences.Default.AssistantModelChannels)
            .Where(ch => !string.IsNullOrEmpty(ch.Id)).DistinctBy(ch => ch.Id).ToArray();
        public static IReadOnlyList<AgentSubAgentModelChoice> SubAgentChoices => ReadList<AgentSubAgentModelChoice>(Preferences.Default.AssistantSubAgentModels);
        public static string SummaryModelId => Preferences.Default.AssistantSummaryModelId;
        public static AgentModelConfiguration? SummaryModel => Find(SummaryModelId) is { IsValid: true } model ? model : null;
        static readonly string[] SupportedEndpointSchemes = { Uri.UriSchemeHttps };

        static IReadOnlyList<T> ReadList<T>(string json) where T : class {
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<T>();
            try { return JsonSerializer.Deserialize<List<T>>(json)?.OfType<T>().ToArray() ?? Array.Empty<T>(); }
            catch (JsonException) { return Array.Empty<T>(); }
        }

        internal static AgentModelConfiguration ForStorage(AgentModelConfiguration model) => string.IsNullOrEmpty(model.ChannelId) ? model with { ApiKey = "" } : model with {
            Endpoint = "", ApiKey = "", Provider = "", AllowAnonymous = false,
        };

        public static bool IsChannelEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && SupportedEndpointSchemes.Contains(uri.Scheme) && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

        public static void SaveChannel(AgentModelChannel channel, IEnumerable<AgentModelConfiguration> models) {
            if (YegouApi.IsManaged(channel) && (channel.Endpoint != YegouApi.Endpoint || channel.HasKey ||
                    channel.AllowAnonymous || string.IsNullOrWhiteSpace(channel.YegouGroupId) ||
                    string.IsNullOrWhiteSpace(channel.YegouAccount)))
                throw new ArgumentException("野狗 API 授权渠道须使用原站点和账号分组。");
            if (string.IsNullOrWhiteSpace(channel.Name) || !IsChannelEndpoint(channel.Endpoint))
                throw new ArgumentException("请填写渠道名称和有效的 HTTP(S) Base URL（不含用户名、查询参数或片段）。");
            var list = Channels.ToList();
            int index = list.FindIndex(ch => ch.Id == channel.Id);
            if (index < 0) list.Add(channel); else list[index] = channel;
            var allModels = StoredModels.Where(model => model.ChannelId != channel.Id).ToList();
            var legacyIds = allModels.Where(model => string.IsNullOrEmpty(model.ChannelId)).Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
            var assigned = models.Select(model => string.IsNullOrEmpty(model.Id) ? model with { Id = NewModelId() } : model).ToArray();
            if (assigned.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != assigned.Length
                    || assigned.Any(model => string.IsNullOrWhiteSpace(model.Model) || !model.HasValidExtraBody || model.ContextWindow < 0
                        || model.MaxOutputTokens < 0 || model.ContextWindow > 0 && model.MaxOutputTokens > model.ContextWindow))
                throw new ArgumentException("渠道内存在无效或重复的模型条目。");
            if (assigned.Any(model => allModels.Any(existing => existing.Id == model.Id) && !legacyIds.Contains(model.Id)))
                throw new ArgumentException("模型已属于另一个渠道。");
            allModels.RemoveAll(existing => legacyIds.Contains(existing.Id) && assigned.Any(model => model.Id == existing.Id));
            allModels.AddRange(assigned.Select(model => ForStorage(model with { ChannelId = channel.Id })));
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(list);
            PruneSlots(allModels);
            SaveModels(allModels, Preferences.Default.AssistantSelectedModelId);
        }

        public static void RemoveChannel(string id) {
            var models = StoredModels.Where(model => model.ChannelId != id).ToArray();
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(Channels.Where(ch => ch.Id != id));
            PruneSlots(models);
            SaveModels(models, Preferences.Default.AssistantSelectedModelId);
        }

        public static void MoveChannel(string id, int offset) {
            var channels = Channels.ToList();
            int from = channels.FindIndex(ch => ch.Id == id), to = from + offset;
            if (from < 0 || to < 0 || to >= channels.Count) return;
            (channels[from], channels[to]) = (channels[to], channels[from]);
            Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(channels);
            Preferences.Save();
        }

        public static void SetModelSlots(string defaultId, string summaryId, IEnumerable<AgentSubAgentModelChoice> candidates) {
            var ids = StoredModels.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            Preferences.Default.AssistantSelectedModelId = ids.Contains(defaultId) ? defaultId : "";
            Preferences.Default.AssistantSummaryModelId = ids.Contains(summaryId) ? summaryId : "";
            Preferences.Default.AssistantSubAgentModels = JsonSerializer.Serialize(candidates
                .Where(candidate => ids.Contains(candidate.ModelId)).DistinctBy(candidate => candidate.ModelId));
            Preferences.Save();
        }

        static void PruneSlots(IEnumerable<AgentModelConfiguration> models) {
            var ids = models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            if (!ids.Contains(SummaryModelId)) Preferences.Default.AssistantSummaryModelId = "";
            Preferences.Default.AssistantSubAgentModels = JsonSerializer.Serialize(SubAgentChoices.Where(c => ids.Contains(c.ModelId)));
        }

        // The UI can explicitly adopt a legacy entry even when the platform cannot protect its old key.
        public static void MigrateChannelsIfPossible() {
            MigrateLegacyIfNeeded();
            var old = StoredModels.Where(model => string.IsNullOrEmpty(model.ChannelId) && IsChannelEndpoint(model.Endpoint)
                && !string.IsNullOrEmpty(model.Id) && !string.IsNullOrWhiteSpace(model.Model) && model.ContextWindow >= 0 && model.HasValidExtraBody)
                .DistinctBy(model => model.Id);
            foreach (var group in old.GroupBy(model => (model.Provider, model.Endpoint, model.ApiKey))) {
                var channel = new AgentModelChannel(NewChannelId(), string.IsNullOrWhiteSpace(group.Key.Provider) ? "已迁移的渠道" : group.Key.Provider,
                    group.Key.Endpoint);
                if (!string.IsNullOrWhiteSpace(group.Key.ApiKey)) {
                    if (!AgentSecretProtection.Available) continue;
                    try { channel = channel.WithNewKey(group.Key.ApiKey); }
                    catch (CryptographicException) { continue; }
                }
                SaveChannel(channel, group);
            }
        }

        public static IReadOnlyList<AgentModelConfiguration> ChannelModels(string id) =>
            [.. StoredModels.Where(model => model.ChannelId == id).Select(AgentModelProfile.FillLegacy)];

        public static string NewChannelId() => "channel-" + Guid.NewGuid().ToString("N");
        public static string NewModelId() => NewId();
    }
}
