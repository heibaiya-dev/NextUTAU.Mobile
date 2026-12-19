using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 解析 OpenAI 兼容服务的 <c>/models</c> 响应，并把供应商返回的模型与渠道中已有模型对起来。
    /// 只做数据整理，不访问网络，界面与测试共用。
    /// </summary>
    public static class AgentModelDiscovery {
        /// <summary>
        /// 读取模型 ID。兼容 <c>{"data":[...]}</c>、<c>{"models":[...]}</c>、根数组，
        /// 以及数组元素是字符串或带 <c>id</c>/<c>name</c>/<c>model</c> 的对象。
        /// 无法识别时返回空列表；JSON 本身非法时抛出 <see cref="JsonException"/>。
        /// </summary>
        public static IReadOnlyList<string> Parse(string json) {
            json = json.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            using var document = JsonDocument.Parse(json);
            if (!TryItems(document.RootElement, out var items)) return Array.Empty<string>();
            var ids = new List<string>();
            foreach (var item in items.EnumerateArray()) {
                string? id = item.ValueKind switch {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object => ReadString(item, "id") ?? ReadString(item, "name") ?? ReadString(item, "model"),
                    _ => null,
                };
                id = id?.Trim();
                if (!string.IsNullOrEmpty(id) && !ids.Contains(id, StringComparer.Ordinal)) {
                    ids.Add(id);
                }
            }
            return ids;
        }

        /// <summary>按供应商顺序标记每个模型是否已存在于渠道中。</summary>
        public static IReadOnlyList<AgentModelDiscoveryEntry> MarkAdded(IEnumerable<string> discovered, IEnumerable<string> existing) {
            var have = existing.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
            return discovered.Select(id => new AgentModelDiscoveryEntry(id, have.Contains(id))).ToArray();
        }

        static bool TryItems(JsonElement root, out JsonElement items) {
            if (root.ValueKind == JsonValueKind.Array) {
                items = root;
                return true;
            }
            if (root.ValueKind == JsonValueKind.Object) {
                if (root.TryGetProperty("data", out items) && items.ValueKind == JsonValueKind.Array) return true;
                if (root.TryGetProperty("models", out items) && items.ValueKind == JsonValueKind.Array) return true;
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("models", out items) && items.ValueKind == JsonValueKind.Array) return true;
            }
            items = default;
            return false;
        }

        static string? ReadString(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public sealed record AgentModelDiscoveryEntry(string Id, bool Added);
}
