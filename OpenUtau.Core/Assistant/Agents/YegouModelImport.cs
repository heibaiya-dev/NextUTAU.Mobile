using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    public static partial class YegouApi {
        // 按完整标记过滤。不要用 Contains("nai")，它也会匹配 openai。
        private static readonly Regex NonChat = new(
            @"(?:^|[^a-z0-9])(?:abliterated|uncensored|jailbreak|nai|diffusion|stable[\s_-]*diffusion|dall[\s_-]*e|flux|midjourney|imagen|image(?:s|gen)?|gpt[\s_-]*image|text[\s_-]*to[\s_-]*image|embeddings?|rerank|tts|whisper)(?=$|[^a-z])|破甲|无审核|生图|绘图|文生图",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>在型号别名解析之前排除破甲、图像生成及其他非对话服务。</summary>
        public static bool IsChatModel(string? id) =>
            !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl) && !NonChat.IsMatch(id);

        /// <summary>只过滤野狗 API 渠道，其他供应商保留自己的模型规则。</summary>
        public static bool IsService(string? endpoint) => !string.IsNullOrWhiteSpace(endpoint) &&
            AgentModelConfiguration.BaseEndpoint(endpoint).Equals(Endpoint, StringComparison.OrdinalIgnoreCase);

        /// <summary>同一型号沿用原渠道，否则优先 Auto，然后按已知倍率、目录顺序匹配。</summary>
        internal static IEnumerable<YegouGroup> OrderedGroups(IEnumerable<YegouGroup> groups) =>
            groups.OrderByDescending(g => g.Id.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    || g.DisplayName.Equals("auto", StringComparison.OrdinalIgnoreCase))
                .ThenBy(g => g.Ratio ?? decimal.MaxValue);
    }

    public static partial class AgentModelCatalog {
        /// <summary>只导入当前账号允许的对话型号。每个型号保留真实计费组，全部新增项只写一次偏好。</summary>
        public static IReadOnlyDictionary<string, YegouGroup> ImportAuthorizedModels(
                IReadOnlyList<YegouGroup> groups) {
            Dictionary<string, YegouGroup> routes = new(StringComparer.Ordinal);
            if (groups.Count == 0) return routes;
            string account = groups[0].Account;
            if (!YegouApi.CanUseAccount(account) || groups.Any(g => g.Account != account))
                throw new InvalidOperationException("野狗 API 账号已切换，请刷新模型。");

            MigrateLegacyIfNeeded();
            List<AgentModelChannel> channels = [.. Channels];
            List<AgentModelConfiguration> models = [.. StoredModels];
            var byGroup = channels.Where(c => c.YegouAccount == account && c.YegouGroupId != null)
                .DistinctBy(c => c.YegouGroupId).ToDictionary(c => c.YegouGroupId!, StringComparer.Ordinal);
            var managed = byGroup.Values.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var saved = models.Where(m => managed.ContainsKey(m.ChannelId))
                .OrderByDescending(m => m.Id == Preferences.Default.AssistantSelectedModelId)
                .ToLookup(m => m.Model, StringComparer.Ordinal);
            var ordered = YegouApi.OrderedGroups(groups).Where(group =>
                !byGroup.TryGetValue(group.Id, out var channel) ||
                (channel.Enabled && YegouApi.IsConnectedChannel(channel) && !channel.HasKey && !channel.AllowAnonymous));
            foreach (var group in ordered) {
                foreach (string id in group.Models) routes.TryAdd(id, group);
            }

            // 已停用的条目不通过别的组重新启用。保留原模型 ID、手动参数和会话关联。
            var available = groups.SelectMany(group => group.Models.Select(id => (Key: (group.Id, id), Group: group)))
                .DistinctBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Group);
            foreach (var entry in saved) {
                if (!routes.ContainsKey(entry.Key)) continue;
                var previous = entry.FirstOrDefault(m => m.Enabled && managed[m.ChannelId].Enabled &&
                    available.ContainsKey((managed[m.ChannelId].YegouGroupId!, m.Model)));
                if (previous != null) {
                    var channel = managed[previous.ChannelId];
                    var group = available[(channel.YegouGroupId!, previous.Model)];
                    if (YegouApi.IsConnectedChannel(channel) && !channel.HasKey && !channel.AllowAnonymous &&
                            channel.Resolve(previous).IsValid) routes[entry.Key] = group;
                    else routes.Remove(entry.Key);
                } else if (!entry.Any(m => m.Enabled && managed[m.ChannelId].Enabled)) {
                    routes.Remove(entry.Key);
                }
            }

            bool changed = false;
            foreach (var id in new List<string>(routes.Keys)) {
                var group = routes[id];
                if (byGroup.TryGetValue(group.Id, out var channel)) {
                    if (saved[id].Any(m => m.ChannelId == channel.Id)) continue;
                } else {
                    channel = new AgentModelChannel(NewChannelId(), "野狗 API · " + group.DisplayName, YegouApi.Endpoint) {
                        YegouAccount = account, YegouGroupId = group.Id,
                    };
                }
                var draft = channel.CreateModelDraft(id) with { ChannelId = channel.Id };
                if (!channel.Resolve(draft).IsValid) {
                    routes.Remove(id);
                    continue;
                }
                if (byGroup.TryAdd(group.Id, channel)) channels.Add(channel);
                models.Add(draft);
                changed = true;
            }
            if (changed) {
                Preferences.Default.AssistantModelChannels = JsonSerializer.Serialize(channels);
                SaveModels(models, Preferences.Default.AssistantSelectedModelId);
            }
            return routes;
        }
    }
}
