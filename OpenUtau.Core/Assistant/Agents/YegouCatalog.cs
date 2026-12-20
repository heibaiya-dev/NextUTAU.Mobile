using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>分组与模型 ID 来自当前账号的目录，保留所有计价路径。</summary>
    public sealed class YegouGroup {
        public string Id { get; }
        public string DisplayName { get; }
        public decimal? Ratio { get; }
        public IReadOnlyList<string> Models { get; }
        readonly JsonElement pricing;
        internal string Account { get; }

        internal YegouGroup(JsonElement group, JsonElement pricing, string account) {
            Account = account;
            this.pricing = pricing;
            Id = group.GetProperty("id").GetString()!;
            if (string.IsNullOrWhiteSpace(Id) || Id.Any(char.IsControl)) throw new JsonException();
            DisplayName = group.TryGetProperty("display_name", out var name) && !string.IsNullOrWhiteSpace(name.GetString())
                ? name.GetString()! : Id;
            if (group.TryGetProperty("ratio", out var ratio) && ratio.ValueKind == JsonValueKind.Number)
                Ratio = ratio.GetDecimal();
            Models = [.. group.GetProperty("models").EnumerateArray().Select(m => m.GetString())
                .OfType<string>().Where(m => !string.IsNullOrWhiteSpace(m) && !m.Any(char.IsControl)).Distinct()];
        }

        public override string ToString() => Ratio.HasValue ? $"{DisplayName}  ×{Ratio:0.#######}" : DisplayName;

        /// <summary>仅展示可明确计算的美元价格。多条规则或表达式由服务端实际结算。</summary>
        public string Price(string model) {
            if (pricing.ValueKind != JsonValueKind.Object || !pricing.TryGetProperty(model, out var paths)
                    || paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() == 0) return "价格暂缺";
            if (paths.GetArrayLength() != 1) return "动态计价";
            var rule = paths[0];
            if (rule.ValueKind != JsonValueKind.Object || !rule.TryGetProperty("billing_mode", out var mode)
                    || mode.GetString() == "unavailable") return "价格暂缺";
            if (Ratio is not decimal multiplier) return "按实际分组计费";
            static bool Value(JsonElement obj, string name, out decimal value) {
                value = 0;
                return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out value);
            }
            if (mode.GetString() == "request" && Value(rule, "usd_per_request", out var fee))
                return $"{fee * multiplier:0.##########} USD / 次";
            if (mode.GetString() == "token" && rule.TryGetProperty("usd_per_million", out var prices)
                    && Value(prices, "input", out var input) && Value(prices, "output", out var output))
                return $"每百万 Token 输入 {input * multiplier:0.##########} USD，输出 {output * multiplier:0.##########} USD";
            return "动态计价";
        }
    }

    public static partial class YegouApi {
        static readonly HttpClient ModelHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
            Timeout = TimeSpan.FromMinutes(5)
        };

        /// <summary>个人密钥模式使用兼容接口；授权模式始终使用分组目录。</summary>
        public static async Task<IReadOnlyList<string>> GetModelsAsync(string apiKey, CancellationToken ct) {
            using var req = new HttpRequestMessage(HttpMethod.Get, Endpoint + "/models");
            req.Headers.Authorization = new("Bearer", apiKey);
            using var response = await Http.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            return [.. json.GetProperty("data").EnumerateArray().Select(m => Required(m, "id")).Distinct().Order()];
        }

        static async Task<IReadOnlyList<YegouGroup>> CatalogAsync(ECDsa key, Device saved, CancellationToken ct) {
            var json = await OpenAsync(key, "/open/v1/catalog", null, ct).ConfigureAwait(false);
            if (Required(json, "base_url").TrimEnd('/') != Endpoint)
                throw new InvalidOperationException("野狗 API 模型地址与配置不符，已停止连接。");
            JsonElement pricing = default;
            if (!json.TryGetProperty("currency", out var currency) || currency.GetString() == "USD")
                json.TryGetProperty("pricing", out pricing);
            string account = Sha256Url(saved.Subject);
            catalog = [.. json.GetProperty("groups").EnumerateArray()
                .Select(g => new YegouGroup(g, pricing, account)).Where(g => g.Models.Count > 0)];
            catalogExpiry = DateTimeOffset.UtcNow.AddMinutes(5);
            return catalog;
        }

        /// <summary>用户打开或刷新目录时主动同步，模型调用时按需更新。</summary>
        public static async Task<IReadOnlyList<YegouGroup>> GetGroupsAsync(CancellationToken ct, bool refresh = true) {
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                using var fileLock = await LockSessionAsync(ct).ConfigureAwait(false);
                var saved = ReadSession();
                if (!refresh && catalog != null && DateTimeOffset.UtcNow < catalogExpiry) return catalog;
                using var key = OpenKey(saved);
                return await CatalogAsync(key, saved, ct).ConfigureAwait(false);
            } finally { Gate.Release(); }
        }

        /// <summary>按授权标记区分托管分组和同一地址上的手动密钥渠道。</summary>
        public static bool IsManaged(AgentModelChannel channel) => channel.YegouGroupId != null;

        /// <summary>登录账号与配置模型属于同一账号时才允许选用。</summary>
        public static bool IsConnectedChannel(AgentModelChannel channel) =>
            IsManaged(channel) && channel.Endpoint == Endpoint && CanUseAccount(channel.YegouAccount);

        /// <summary>优先恢复同账号已有的选择。首次使用时，只在可识别的对话模型属于同一分组时自动选组。</summary>
        public static (YegouGroup? Group, string? Model) ChooseModel(IReadOnlyList<YegouGroup> groups,
                string? previousGroup, string? previousModel) {
            if (previousGroup != null) {
                var restored = groups.FirstOrDefault(g => g.Id == previousGroup);
                return (restored, restored != null && restored.Models.Contains(previousModel ?? "") ? previousModel : null);
            }
            var selected = AgentModelCatalog.Selected;
            if (selected?.YegouGroupId is string groupId && groups.Any(g => g.Account == selected.YegouAccount)) {
                var saved = groups.FirstOrDefault(g => g.Id == groupId);
                return (saved, saved != null && saved.Models.Contains(selected.Model) ? selected.Model : null);
            }
            YegouGroup[] candidates = [.. groups.Where(g => AgentModelProfile.Suggest(g.Models) != null).Take(2)];
            var group = groups.Count == 1 ? groups[0] : candidates.Length == 1 ? candidates[0] : null;
            return (group, group == null ? null : AgentModelProfile.Suggest(group.Models));
        }

        /// <summary>仅自动启用已识别且未被用户主动停用的模型。其他情况保留手动确认。</summary>
        public static bool CanAutoUse(YegouGroup? group, string? model) {
            if (group == null || model == null || !group.Models.Contains(model) || AgentModelProfile.Find(model) == null)
                return false;
            var channel = AgentModelCatalog.Channels.FirstOrDefault(c =>
                c.YegouGroupId == group.Id && c.YegouAccount == group.Account);
            return channel == null || channel.Enabled &&
                !AgentModelCatalog.ChannelModels(channel.Id).Any(m => m.Model == model && !m.Enabled);
        }

        /// <summary>首次配置同一渠道时把已识别的对话模型一起加入切换列表。保留已编辑、停用或移除的条目。</summary>
        public static void SaveChannelModels(AgentModelChannel channel, AgentModelConfiguration chosen,
                IReadOnlyList<string> available) {
            var existing = AgentModelCatalog.ChannelModels(channel.Id);
            List<AgentModelConfiguration> models = [.. existing.Select(m => m.Id == chosen.Id ? chosen : m)];
            if (!existing.Any(m => m.Id == chosen.Id)) models.Add(chosen);
            if (existing.Count == 0) {
                var seen = new HashSet<string>(StringComparer.Ordinal) { chosen.Model };
                foreach (string id in available) {
                    if (seen.Add(id) && AgentModelProfile.Find(id) != null) models.Add(channel.CreateModelDraft(id));
                }
            }
            AgentModelCatalog.SaveChannel(channel, models);
        }

        static AgentModelChannel GetChannel(YegouGroup group) {
            var channel = AgentModelCatalog.Channels.FirstOrDefault(c =>
                c.YegouGroupId == group.Id && c.YegouAccount == group.Account);
            return (channel ?? new AgentModelChannel(AgentModelCatalog.NewChannelId(), "", Endpoint)) with {
                Name = channel?.Name ?? "野狗 API · " + group.DisplayName, Endpoint = Endpoint, Enabled = true,
                YegouGroupId = group.Id, YegouAccount = group.Account,
                ProtectedKey = "", KeyEnvironment = "", AllowAnonymous = false,
            };
        }

        static AgentModelConfiguration Draft(AgentModelChannel channel, YegouGroup group, string model) {
            if (!group.Models.Contains(model)) throw new ArgumentException(Reselect);
            var previous = AgentModelCatalog.ChannelModels(channel.Id).FirstOrDefault(m => m.Model == model);
            return channel.Resolve(previous == null ? channel.CreateModelDraft(model) : previous with { Enabled = true });
        }

        /// <summary>预览和测试不改写偏好设置。</summary>
        public static AgentModelConfiguration CreateDraft(YegouGroup group, string model) =>
            Draft(GetChannel(group), group, model);

        /// <summary>复用同账号同组已有条目和模型分配，首次使用时自动配置分组内的对话模型。</summary>
        public static AgentModelConfiguration SaveModel(YegouGroup group, string model,
                AgentModelConfiguration? settings = null) {
            AgentModelCatalog.MigrateLegacyIfNeeded();
            var channel = GetChannel(group);
            var draft = Draft(channel, group, model);
            if (settings != null && settings.Model == model) {
                draft = draft with {
                    DisplayName = settings.DisplayName, ContextWindow = settings.ContextWindow,
                    MaxOutputTokens = settings.MaxOutputTokens, ReasoningEfforts = settings.ReasoningEfforts,
                    ReasoningEffort = settings.ReasoningEffort, ProfileConfigured = true, AutomaticFields = settings.AutomaticFields,
                };
            }
            if (!draft.IsValid) throw new ArgumentException(Reconnect);
            SaveChannelModels(channel, draft, group.Models);
            return draft;
        }

        static async Task<Access> GroupKeyAsync(AgentModelConfiguration model, Access? expired, CancellationToken ct) {
            if (model.Endpoint != Endpoint || string.IsNullOrWhiteSpace(model.YegouGroupId))
                throw new InvalidOperationException("授权渠道只能访问野狗 API。");
            string group = model.YegouGroupId;
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                using var fileLock = await LockSessionAsync(ct).ConfigureAwait(false);
                var saved = ReadSession();
                if (Sha256Url(saved.Subject) != model.YegouAccount)
                    throw new InvalidOperationException("该模型属于另一个野狗 API 账号，请重新选择。");
                using var key = OpenKey(saved);
                if (catalog == null || catalogExpiry <= DateTimeOffset.UtcNow)
                    await CatalogAsync(key, saved, ct).ConfigureAwait(false);
                if (!catalog!.Any(g => g.Id == group && g.Models.Contains(model.Model)))
                    throw new InvalidOperationException(Reselect);
                var now = DateTimeOffset.UtcNow;
                if (groupKeys.TryGetValue(group, out var existing) && existing != expired
                        && existing.Expiry > now.AddSeconds(30)) return existing;
                var json = await OpenAsync(key, "/open/v1/group-keys",
                    () => JsonContent.Create(new { group_id = group }), ct).ConfigureAwait(false);
                if (Required(json, "group_id") != group) throw new InvalidOperationException(Reselect);
                return groupKeys[group] = Credential(json, "api_key", now);
            } finally { Gate.Release(); }
        }

        /// <summary>固定同源直连。只在明确收到分组密钥过期时重发一次，流中断和超时不重放。</summary>
        internal static async Task<HttpResponseMessage> SendChatAsync(AgentModelConfiguration model,
                string payload, bool stream, CancellationToken ct) {
            Access? expired = null;
            for (;;) {
                Access credential;
                try { credential = await GroupKeyAsync(model, expired, ct).ConfigureAwait(false); }
                catch (InvalidOperationException error) { throw new AgentModelException(error.Message); }
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint + model.InferencePath) {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new("Bearer", credential.Value);
                request.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
                var response = await ModelHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                using (response) {
                    string? code = await ErrorCodeAsync(response, ct).ConfigureAwait(false);
                    if (expired == null && response.StatusCode == HttpStatusCode.Unauthorized && code == "group_key_expired") {
                        expired = credential;
                        continue;
                    }
                    if (code is "group_unavailable" or "model_not_found" or "model_unavailable") {
                        await Gate.WaitAsync(ct).ConfigureAwait(false);
                        try { catalog = null; groupKeys.Remove(model.YegouGroupId!); }
                        finally { Gate.Release(); }
                        throw new AgentModelException(Reselect, (int)response.StatusCode);
                    }
                    string detail = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))
                        .Replace(credential.Value, "[redacted]", StringComparison.Ordinal);
                    string message = code is "insufficient_quota" or "insufficient_user_quota"
                        ? "野狗 API 额度不足，请前往站点检查余额或套餐。"
                        : $"野狗 API 模型请求失败（HTTP {(int)response.StatusCode}）。";
                    throw new AgentModelException(message, (int)response.StatusCode, detail);
                }
            }
        }
    }
}
