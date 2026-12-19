using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Extensions {
    public enum AgentWebSearchMode { Api, Html }

    public enum AgentWebSearchProvider { Keenable, Brave, Tavily, Deepseek, Custom }

    public enum AgentSearchApiProtocol { Brave, Tavily, Deepseek }

    /// <summary>当前生效的网页搜索设置。Key 已按提供商解密好，供后端调用。</summary>
    public sealed record AgentWebSearchConfig(
        bool Enabled,
        AgentWebSearchMode Mode,
        AgentWebSearchProvider Provider,
        string ApiKey,
        string CustomUrl,
        AgentSearchApiProtocol CustomProtocol,
        string HtmlEndpoint);

    /// <summary>
    /// 搜索设置的读写与迁移。模式与提供商以字符串存盘，未知值回落到默认，避免旧配置解析失败。
    /// Key 按提供商分槽保存，DPAPI 加密；切换提供商不会覆盖另一家的 Key。
    /// </summary>
    public static class AgentWebSearchSettings {
        public static AgentWebSearchConfig Load(Preferences.SerializablePreferences preferences) {
            var provider = ParseProvider(preferences.AssistantWebSearchProvider);
            return new AgentWebSearchConfig(
                preferences.AssistantWebSearchEnabled,
                ParseMode(preferences.AssistantWebSearchMode),
                provider,
                ReadKey(preferences, provider),
                preferences.AssistantWebSearchCustomUrl?.Trim() ?? string.Empty,
                ParseProtocol(preferences.AssistantWebSearchCustomProtocol),
                NormalizeEndpoint(preferences.AssistantWebSearchEndpoint));
        }

        public static void Save(Preferences.SerializablePreferences preferences, bool enabled, AgentWebSearchMode mode,
                AgentWebSearchProvider provider, string keyDraft, bool clearKey,
                string customUrl, AgentSearchApiProtocol customProtocol, string htmlEndpoint) {
            keyDraft = keyDraft?.Trim() ?? string.Empty;
            if (mode == AgentWebSearchMode.Api && provider == AgentWebSearchProvider.Custom) {
                customUrl = ValidateCustomUrl(customUrl);
            }
            var slots = ReadSlots(preferences.AssistantWebSearchKeySlots);
            string slot = SlotName(provider);
            if (clearKey) {
                slots.Remove(slot);
            } else if (keyDraft.Length > 0) {
                slots[slot] = AgentSecretProtection.Protect(keyDraft);
            }
            preferences.AssistantWebSearchEnabled = enabled;
            preferences.AssistantWebSearchMode = Name(mode);
            preferences.AssistantWebSearchProvider = Name(provider);
            preferences.AssistantWebSearchCustomUrl = customUrl?.Trim() ?? string.Empty;
            preferences.AssistantWebSearchCustomProtocol = Name(customProtocol);
            preferences.AssistantWebSearchEndpoint = NormalizeEndpoint(htmlEndpoint);
            preferences.AssistantWebSearchKeySlots = slots.Count == 0 ? string.Empty : JsonSerializer.Serialize(slots);
        }

        public static bool HasKey(Preferences.SerializablePreferences preferences, AgentWebSearchProvider provider) =>
            ReadKey(preferences, provider).Length > 0;

        public static string KeyPlaceholder(Preferences.SerializablePreferences preferences, AgentWebSearchProvider provider) {
            bool hasKey = HasKey(preferences, provider);
            return provider switch {
                AgentWebSearchProvider.Keenable => hasKey ? "已保存密钥，留空保留" : "留空走免 Key 公开接口",
                AgentWebSearchProvider.Tavily => hasKey ? "已保存密钥，留空保留" : "留空走官方免 Key 额度",
                AgentWebSearchProvider.Custom => hasKey ? "已保存密钥，留空保留" : "可留空（自建服务无需 Key）",
                _ => hasKey ? "已保存密钥，留空保留" : "输入 API Key",
            };
        }

        public static string KeyHint(AgentWebSearchProvider provider) => provider switch {
            AgentWebSearchProvider.Keenable => "不填 Key 走官方公开接口，按 IP 限速；有私有 Key 可填写。",
            AgentWebSearchProvider.Tavily => "不填 Key 走官方免 Key 额度；有私有 Key 可填写。",
            AgentWebSearchProvider.Brave => "Brave 需要 API Key。",
            AgentWebSearchProvider.Deepseek => "DeepSeek 搜索需要 API Key。",
            AgentWebSearchProvider.Custom => "可留空；只把 Key 发给你填写的地址。",
            _ => string.Empty,
        };

        public static string ValidateCustomUrl(string? raw) {
            string value = raw?.Trim() ?? string.Empty;
            if (value.Length == 0) throw new ArgumentException("请填写自定义搜索接口地址。");
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    || string.IsNullOrEmpty(uri.Host)) {
                throw new ArgumentException("自定义搜索地址必须是有效的 HTTP(S) 地址。");
            }
            if (uri.UserInfo.Length != 0) throw new ArgumentException("自定义搜索地址不能内嵌用户名或密码。");
            return value;
        }

        static string ReadKey(Preferences.SerializablePreferences preferences, AgentWebSearchProvider provider) {
            var slots = ReadSlots(preferences.AssistantWebSearchKeySlots);
            if (!slots.TryGetValue(SlotName(provider), out string? protectedKey) || string.IsNullOrEmpty(protectedKey)) return string.Empty;
            try { return AgentSecretProtection.Unprotect(protectedKey); }
            catch (Exception) { return string.Empty; }
        }

        static Dictionary<string, string> ReadSlots(string? json) {
            if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>(StringComparer.Ordinal);
            try {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
            } catch (JsonException) {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }

        static string SlotName(AgentWebSearchProvider provider) => Name(provider);

        static AgentWebSearchMode ParseMode(string? value) =>
            Enum.TryParse(value, true, out AgentWebSearchMode mode) ? mode : AgentWebSearchMode.Api;

        static AgentWebSearchProvider ParseProvider(string? value) =>
            Enum.TryParse(value, true, out AgentWebSearchProvider provider) ? provider : AgentWebSearchProvider.Keenable;

        static AgentSearchApiProtocol ParseProtocol(string? value) =>
            Enum.TryParse(value, true, out AgentSearchApiProtocol protocol) ? protocol : AgentSearchApiProtocol.Brave;

        static string NormalizeEndpoint(string? value) =>
            string.Equals(value?.Trim(), "www", StringComparison.OrdinalIgnoreCase) ? "www" : "cn";

        static string Name<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
    }
}
