using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Assistant.Agents {
    public static partial class AgentModelCatalog {
        public static void ImportShippedProviderPreset() {
            string path = Path.Combine(AppContext.BaseDirectory, "assistant-provider-preset.json");
            if (!File.Exists(path)) return;
            try {
                MigrateLegacyIfNeeded();
                if (ApplyShippedProviderPreset(Preferences.Default, File.ReadAllText(path))) Preferences.Save();
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
                Log.Warning("Could not import the packaged assistant provider preset ({ErrorType}).", ex.GetType().Name);
            }
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record ProviderPreset(string Id, string Name, string Endpoint, int ContextWindow,
            int MaxOutputTokens, string[] ReasoningEfforts, string? Model = null, bool AllowAnonymous = false,
            string? BundledApiKey = null);
        private static readonly Uri YegouEndpoint = new(YegouApi.Endpoint);

        internal static bool ApplyShippedProviderPreset(Preferences.SerializablePreferences prefs, string json) {
            var preset = JsonSerializer.Deserialize<ProviderPreset>(json);
            if (preset == null || string.IsNullOrWhiteSpace(preset.Id) || !preset.Id.StartsWith("preset-", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(preset.Name) || !IsChannelEndpoint(preset.Endpoint)
                || new Uri(preset.Endpoint).Scheme != Uri.UriSchemeHttps
                || (preset.AllowAnonymous && (string.IsNullOrWhiteSpace(preset.Model)
                    || IsDirectYegouEndpoint(preset.Endpoint)))
                || (preset.BundledApiKey != null && (!OperatingSystem.IsWindows() || preset.AllowAnonymous
                    || !new Uri(preset.Endpoint.TrimEnd('/')).Equals(YegouEndpoint)
                    || string.IsNullOrWhiteSpace(preset.Model) || string.IsNullOrWhiteSpace(preset.BundledApiKey)
                    || preset.BundledApiKey.Length > 512 || preset.BundledApiKey.Any(char.IsWhiteSpace)
                    || preset.BundledApiKey.Any(char.IsControl)))
                || preset.Model?.Any(char.IsControl) == true
                || preset.ContextWindow <= 0 || preset.MaxOutputTokens <= 0 || preset.MaxOutputTokens > preset.ContextWindow
                || preset.ReasoningEfforts == null || preset.ReasoningEfforts.Any(effort => effort == null || !IsEffort(effort))
                || preset.ReasoningEfforts.Distinct(StringComparer.Ordinal).Count() != preset.ReasoningEfforts.Length) return false;

            var imported = ReadList<string>(prefs.AssistantImportedProviderPresets);
            if (imported.Contains(preset.Id, StringComparer.Ordinal)) return false;
            var channels = ReadList<AgentModelChannel>(prefs.AssistantModelChannels).ToList();
            var target = new Uri(preset.Endpoint.TrimEnd('/'));
            var channel = channels.FirstOrDefault(c => !YegouApi.IsManaged(c) && IsChannelEndpoint(c.Endpoint)
                && target.Equals(new Uri(c.Endpoint.TrimEnd('/'))));
            bool newChannel = channel == null;
            if (channel == null && !channels.Any(c => c.Id == preset.Id)) {
                channel = new AgentModelChannel(preset.Id, preset.Name, preset.Endpoint, AllowAnonymous: preset.AllowAnonymous) {
                    DefaultModelContextWindow = preset.ContextWindow,
                    DefaultModelMaxOutputTokens = preset.MaxOutputTokens,
                    DefaultModelReasoningEfforts = preset.ReasoningEfforts,
                };
            }
            if (channel != null && (newChannel || preset.BundledApiKey != null)) {
                int channelIndex = channels.IndexOf(channel);
                if (preset.BundledApiKey is { } key && !channel.HasKey && !channel.AllowAnonymous) {
                    try { channel = channel.WithNewKey(key); }
                    catch (CryptographicException) { return false; }
                }
                if (newChannel) channels.Add(channel);
                else channels[channelIndex] = channel;
                prefs.AssistantModelChannels = JsonSerializer.Serialize(channels);
                var models = ReadList<AgentModelConfiguration>(prefs.AssistantModelRegistry);
                string? modelName = preset.Model?.Trim();
                if (!string.IsNullOrEmpty(modelName) && !models.Any(m => m.ChannelId == channel.Id && m.Model == modelName)) {
                    var draft = channel with {
                        DefaultModelContextWindow = preset.ContextWindow,
                        DefaultModelMaxOutputTokens = preset.MaxOutputTokens,
                        DefaultModelReasoningEfforts = preset.ReasoningEfforts,
                    };
                    var model = ForStorage(draft.CreateModelDraft(modelName) with { ChannelId = channel.Id });
                    prefs.AssistantModelRegistry = JsonSerializer.Serialize(models.Append(model));
                    if (preset.AllowAnonymous && string.IsNullOrWhiteSpace(prefs.AssistantSelectedModelId)) prefs.AssistantSelectedModelId = model.Id;
                }
            }
            // Remember an imported preset even if the user later deletes the channel.
            prefs.AssistantImportedProviderPresets = JsonSerializer.Serialize(imported.Append(preset.Id));
            return true;
        }

        private static bool IsDirectYegouEndpoint(string endpoint) {
            string host = new Uri(endpoint).IdnHost.TrimEnd('.');
            return host.Equals("yegou.work", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".yegou.work", StringComparison.OrdinalIgnoreCase);
        }
    }
}
