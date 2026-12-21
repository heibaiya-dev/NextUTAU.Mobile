using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed partial record AgentModelProfile {
        static volatile Dictionary<string, AgentModelProfile>? current;
        static readonly HttpClient Metadata = new(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 24 * 1024 * 1024 };
        static readonly string[] Providers = [
            "openai", "anthropic", "google", "deepseek", "zai", "moonshotai", "minimax", "xai",
            "mistral", "alibaba", "stepfun-ai", "openrouter", "vercel",
        ];
        sealed record Snapshot(string? ETag, Dictionary<string, AgentModelProfile> Models);

        /// <summary>仅从公开目录提取文字模型的名称、限制和已声明的强度，不读取或执行渠道模板。</summary>
        internal static Dictionary<string, AgentModelProfile> ParseCatalog(JsonElement root) {
            var result = new Dictionary<string, AgentModelProfile>(StringComparer.OrdinalIgnoreCase);
            foreach (string provider in Providers) {
                if (!root.TryGetProperty(provider, out var source) || !source.TryGetProperty("models", out var models)
                        || models.ValueKind != JsonValueKind.Object) continue;
                foreach (var pair in models.EnumerateObject()) {
                    var item = pair.Value;
                    string id = pair.Name[(pair.Name.LastIndexOf('/') + 1)..];
                    if (id.Length is 0 or > 160 || result.ContainsKey(id) || id.Any(char.IsControl) ||
                            item.ValueKind != JsonValueKind.Object ||
                            !item.TryGetProperty("tool_call", out var tools) || tools.ValueKind != JsonValueKind.True ||
                            !item.TryGetProperty("modalities", out var modalities) || modalities.ValueKind != JsonValueKind.Object ||
                            !modalities.TryGetProperty("output", out var types) || types.ValueKind != JsonValueKind.Array ||
                            !types.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "text") ||
                            !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                            name.GetString() is not { Length: > 0 and <= 160 } label || label.Any(char.IsControl) ||
                            !item.TryGetProperty("limit", out var limit) || limit.ValueKind != JsonValueKind.Object ||
                            !ReadLimit(limit, "context", out int context) || !ReadLimit(limit, "output", out int output)
                            || output > context) continue;
                    string[] efforts = [];
                    if (item.TryGetProperty("reasoning_options", out var options) && options.ValueKind == JsonValueKind.Array) {
                        foreach (var option in options.EnumerateArray()) {
                            if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("type", out var kind)
                                    || kind.ValueKind != JsonValueKind.String || kind.GetString() != "effort"
                                    || !option.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) continue;
                            efforts = [.. values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                                .Select(v => v.GetString()!).Where(AgentModelCatalog.KnownEfforts.Contains).Distinct()];
                            break;
                        }
                    }
                    result.Add(id, new(label, context, output, efforts));
                }
            }
            return result;
        }

        static bool ReadLimit(JsonElement limits, string field, out int value) {
            value = 0;
            return limits.TryGetProperty(field, out var number) && number.ValueKind == JsonValueKind.Number
                && number.TryGetInt32(out value) && value > 0;
        }

        static void Install(Dictionary<string, AgentModelProfile> models) {
            var merged = new Dictionary<string, AgentModelProfile>(profiles.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in models) {
                // 此型号在野狗的本地预设限制低于聚合目录公布的上限。
                if (!pair.Key.Equals("deepseek-v4.1-flash", StringComparison.OrdinalIgnoreCase)) merged[pair.Key] = pair.Value;
            }
            current = merged;
        }

        /// <summary>先加载上次的精简快照，再条件请求公开参数。不会向目录站发送用户的渠道或模型信息。</summary>
        internal static async Task<string> UpdateAsync(string file, CancellationToken ct) {
            Snapshot? previous = null;
            try {
                if (File.Exists(file)) {
                    previous = JsonSerializer.Deserialize<Snapshot>(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
                    if (previous?.Models is { Count: > 0 } models &&
                            models.Values.All(m => m is { Name.Length: > 0, ContextWindow: > 0, MaxOutputTokens: > 0, ReasoningEfforts: not null }))
                        Install(models);
                    else previous = null;
                }
            } catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { previous = null; }
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://models.dev/api.json");
            if (EntityTagHeaderValue.TryParse(previous?.ETag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            using var response = await Metadata.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && previous != null) return "模型参数已是最新";
            response.EnsureSuccessStatusCode();
            using var catalog = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var updated = ParseCatalog(catalog.RootElement);
            if (updated.Count == 0) return "模型参数沿用本地目录";
            var old = current ?? profiles.Value;
            Install(updated);
            int changed = current!.Count(pair => !old.TryGetValue(pair.Key, out var before) ||
                pair.Value.Name != before.Name || pair.Value.ContextWindow != before.ContextWindow ||
                pair.Value.MaxOutputTokens != before.MaxOutputTokens || !pair.Value.ReasoningEfforts.SequenceEqual(before.ReasoningEfforts));
            AgentModelSync.Save(file, new Snapshot(response.Headers.ETag?.ToString(), updated));
            return changed == 0 ? "模型参数已是最新" : $"已更新 {changed} 个模型的参数";
        }
    }

    /// <summary>每个进程启动一次，分开同步公开参数与用户已连接的野狗 API 目录。</summary>
    public static class AgentModelSync {
        static readonly string DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXTUTAU", "ModelCatalog");
        static int started;
        static volatile string metadata = "正在同步模型参数…";
        static volatile string service = "正在同步野狗 API…";
        static int generation;
        static volatile Dictionary<string, IReadOnlyList<string>> personal = new();

        /// <summary>已启用的个人密钥渠道在本次启动获取的可选模型，不将密钥传入界面。</summary>
        public static IReadOnlyList<string> AvailableModels(AgentModelChannel channel) =>
            channel.Endpoint.TrimEnd('/') == YegouApi.Endpoint && personal.TryGetValue(channel.Id, out var ids) ? ids : [];
        public static string Status => string.Join(" · ", new[] { metadata, service }.Where(s => s.Length > 0));
        public static event Action? Updated;

        public static void Start() {
            if (Interlocked.Exchange(ref started, 1) != 0) return;
            _ = Task.Run(async () => {
                await Task.WhenAll(SyncMetadataAsync(), SyncServiceAsync()).ConfigureAwait(false);
            });
        }

        internal static void Save<T>(string path, T data) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, JsonSerializer.Serialize(data));
                File.Move(temp, path, true);
            } finally { File.Delete(temp); }
        }

        static async Task SyncMetadataAsync() {
            try {
                metadata = await AgentModelProfile.UpdateAsync(Path.Combine(DirectoryPath, "profiles.json"), CancellationToken.None)
                    .ConfigureAwait(false);
            } catch (Exception) { metadata = "模型参数沿用本地目录"; }
            Updated?.Invoke();
        }

        static async Task SyncServiceAsync() {
            int initialGeneration = Volatile.Read(ref generation);
            try {
                var channels = AgentModelCatalog.Channels.Where(c => c.Enabled && !YegouApi.IsManaged(c)
                    && c.Endpoint.TrimEnd('/') == YegouApi.Endpoint && c.HasKey).ToList();
                var entries = new HashSet<string>(StringComparer.Ordinal);
                List<string> sources = [];
                var manual = new Dictionary<string, IReadOnlyList<string>>();
                bool failed = false;
                if (YegouApi.IsConnected) {
                    try {
                        var groups = await YegouApi.StartupCatalogAsync().ConfigureAwait(false);
                        sources.Add(groups.FirstOrDefault()?.Account ?? "authorized");
                        foreach (var group in groups)
                            foreach (string id in group.Models) entries.Add(Fingerprint(group.Account, group.Id, id));
                    } catch (Exception) { failed = true; }
                } else if (channels.Count == 0) {
                    // 未连接时只比较站点公开的型号；实际可选分组始终以登录后的目录为准。
                    sources.Add("public");
                    foreach (string id in await YegouApi.PublicModelsAsync().ConfigureAwait(false))
                        entries.Add(Fingerprint("public", "", id));
                }
                var seen = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (var channel in channels) {
                    string key = channel.ResolveKey();
                    if (key.Length == 0) { failed = true; continue; }
                    try {
                        if (!seen.TryGetValue(key, out var models))
                            seen[key] = models = await YegouApi.GetModelsAsync(key, CancellationToken.None).ConfigureAwait(false);
                        manual[channel.Id] = models;
                        sources.Add(channel.Id);
                        foreach (string id in models) entries.Add(Fingerprint(channel.Id, "", id));
                    } catch (Exception) { failed = true; }
                }
                if (initialGeneration != Volatile.Read(ref generation)) return;
                personal = manual;
                if (failed) {
                    service = "野狗 API 同步未完成，保留原配置";
                    return;
                }
                // 只记录本机对比增减所需的指纹，不落盘账号、个人密钥、价格或授权目录原文。
                string path = Path.Combine(DirectoryPath, "availability.json");
                string source = Fingerprint("sources", "", string.Join("|", sources.Order()));
                Availability? last = null;
                try { if (File.Exists(path)) last = JsonSerializer.Deserialize<Availability>(File.ReadAllText(path)); }
                catch (JsonException) { }
                service = last?.Source != source || last.Entries == null ? $"野狗 API 已同步 {entries.Count} 个模型条目" :
                    $"野狗 API 新增 {entries.Except(last.Entries).Count()}，下架 {last.Entries.Except(entries).Count()}";
                Save(path, new Availability(source, entries));
            } catch (Exception) { service = "野狗 API 同步未完成，保留原配置"; }
            finally { Updated?.Invoke(); }
        }

        sealed record Availability(string Source, HashSet<string> Entries);

        static string Fingerprint(string owner, string group, string model) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "\n" + group + "\n" + model)));

        internal static void ClearAccount() {
            Interlocked.Increment(ref generation);
            service = "";
            try { File.Delete(Path.Combine(DirectoryPath, "availability.json")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Updated?.Invoke();
        }
    }

    public static partial class YegouApi {
        internal static async Task<IReadOnlyList<string>> PublicModelsAsync() {
            using var json = JsonDocument.Parse(await Http.GetByteArrayAsync(Issuer + "/api/pricing").ConfigureAwait(false));
            var items = json.RootElement.GetProperty("data");
            return [.. items.EnumerateArray().Select(m => Required(m, "model_name")).Where(IsChatModel).Distinct()];
        }

        /// <summary>冷启动先检查站点是否可达，避免离线时发起一次性刷新。</summary>
        internal static async Task<IReadOnlyList<YegouGroup>> StartupCatalogAsync() {
            await CheckDiscoveryAsync(CancellationToken.None).ConfigureAwait(false);
            return await GetGroupsAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
