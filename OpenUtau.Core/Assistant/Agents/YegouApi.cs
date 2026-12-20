using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>野狗 API 的桌面和移动公开客户端。只有用户主动登录时才打开浏览器。</summary>
    public static partial class YegouApi {
        public const string Issuer = "https://yegou.work";
        public const string Endpoint = Issuer + "/v1";
        public const string ClientId = "nextutau-agent";
        public const string Affiliate = "syqW";
        public const string SignUpUrl = Issuer + "/sign-up?aff=" + Affiliate;
        const string Scope = "openid offline_access catalog:read models:invoke";
        const string TokenUrl = Issuer + "/oauth2/token";
        const string Reconnect = "请在模型设置中重新连接野狗 API。";
        const string Reselect = "野狗 API 的分组或模型已不可用，请刷新目录并重新选择。";
        static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
            Timeout = TimeSpan.FromSeconds(35),
        };
        static readonly SemaphoreSlim Gate = new(1, 1);
        static readonly string SessionPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXTUTAU", ClientId + ".session");
        static readonly bool Persistent = OperatingSystem.IsWindows() || OperatingSystem.IsAndroid();
        static string? protectedSession;
        static volatile Device? device;
        static Access? access;
        static readonly Dictionary<string, Access> groupKeys = new(StringComparer.Ordinal);
        static IReadOnlyList<YegouGroup>? catalog;
        static DateTimeOffset catalogExpiry;
        sealed record Device(string Subject, string PrivateKey, string RefreshToken);
        sealed record Access(string Value, DateTimeOffset Expiry);

        /// <summary>支持设备加密时跨重启保留授权，其他平台只保留当前进程会话。</summary>
        public static bool IsConnected => Persistent
            ? File.Exists(SessionPath) || (device != null && File.Exists(SessionPath + ".rotating"))
            : device != null;
        internal static bool CanUseAccount(string? account) => !string.IsNullOrEmpty(account) && IsConnected &&
            (device is not { } current || Sha256Url(current.Subject) == account);

        /// <summary>进程内串行，跨进程以同一凭据文件配套的独占锁同步轮换。</summary>
        static async Task<FileStream?> LockSessionAsync(CancellationToken ct) {
            if (!Persistent) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
            for (int i = 0; ; i++) {
                ct.ThrowIfCancellationRequested();
                try {
                    return File.Open(SessionPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                } catch (IOException) when (i < 500) {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }

        static void ClearMemory() {
            device = null;
            protectedSession = null;
            access = null;
            catalog = null;
            groupKeys.Clear();
        }

        static Device ReadSession() {
            if (Persistent) {
                string? current = File.Exists(SessionPath) ? File.ReadAllText(SessionPath) : null;
                if (protectedSession != current) {
                    ClearMemory();
                    if (current != null) {
                        try {
                            device = JsonSerializer.Deserialize<Device>(AgentSecretProtection.Unprotect(current));
                            protectedSession = current;
                        } catch (Exception e) when (e is CryptographicException or FormatException or JsonException) {
                            File.Delete(SessionPath);
                        }
                    }
                }
            }
            return device ?? throw new InvalidOperationException(Reconnect);
        }

        static void StoreSession(Device newDevice, Access newAccess) {
            if (Persistent) {
                string encrypted = AgentSecretProtection.Protect(JsonSerializer.Serialize(newDevice));
                string temp = SessionPath + ".new";
                try {
                    File.WriteAllText(temp, encrypted);
                    File.Move(temp, SessionPath, true);
                } finally { File.Delete(temp); }
                protectedSession = encrypted;
            }
            device = newDevice;
            access = newAccess;
        }

        static ECDsa OpenKey(Device saved) {
            byte[] bytes = Convert.FromBase64String(saved.PrivateKey);
            var key = ECDsa.Create();
            try {
                key.ImportPkcs8PrivateKey(bytes, out _);
                return key;
            } catch {
                key.Dispose();
                throw;
            } finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        /// <summary>浏览器等待不占用跨进程锁；只在换码、轮换与提交凭据时独占。</summary>
        public static async Task LoginAsync(Func<string, Task<bool>> openBrowser, CancellationToken ct) {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var login = await AuthorizeAsync(key, openBrowser, ct);
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                using var fileLock = await LockSessionAsync(ct).ConfigureAwait(false);
                if (IsConnected) throw new InvalidOperationException("已连接野狗 API，请先断开原账号。");
                if (Persistent) File.Delete(SessionPath + ".rotating");
                var result = await TokensAsync(key, new() {
                    ["grant_type"] = "authorization_code", ["code"] = login.Code,
                    ["redirect_uri"] = login.Redirect, ["code_verifier"] = login.Verifier,
                }, ct).ConfigureAwait(false);
                string subject = await ValidateIdentityAsync(Required(result.Json, "id_token"), login.Nonce, ct).ConfigureAwait(false);
                byte[] privateKey = key.ExportPkcs8PrivateKey();
                try {
                    ClearMemory();
                    StoreSession(new(subject, Convert.ToBase64String(privateKey), result.Refresh), result.Token);
                } finally { CryptographicOperations.ZeroMemory(privateKey); }
            } finally { Gate.Release(); }
        }

        static string Required(JsonElement obj, string name) {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String &&
                    prop.GetString() is { Length: > 0 } value && !value.Any(char.IsControl)) return value;
            throw new InvalidOperationException("野狗 API 返回的数据不完整。");
        }

        static Access Credential(JsonElement obj, string name, DateTimeOffset issued) {
            string value = Required(obj, name);
            int seconds = obj.GetProperty("expires_in").GetInt32();
            if (seconds <= 0 || value.Any(char.IsWhiteSpace)) throw new InvalidOperationException(Reconnect);
            return new(value, issued.AddSeconds(seconds));
        }

        static async Task<(JsonElement Json, Access Token, string Refresh)> TokensAsync(
                ECDsa key, Dictionary<string, string> form, CancellationToken ct) {
            form["client_id"] = ClientId;
            var start = DateTimeOffset.UtcNow;
            using var response = await SendProofAsync(key, HttpMethod.Post, TokenUrl, null,
                () => new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
            var json = await ReadResponseAsync(response, ct).ConfigureAwait(false);
            if (!Required(json, "token_type").Equals("DPoP", StringComparison.OrdinalIgnoreCase)
                    || !Scope.Split(' ').ToHashSet(StringComparer.Ordinal).SetEquals(
                        Required(json, "scope").Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                throw new InvalidOperationException("野狗 API 授权范围不符，请检查应用登记。");
            return (json, Credential(json, "access_token", start), Required(json, "refresh_token"));
        }

        /// <summary>只重试明确未受理的限流响应，每次请求均签发新的证明。</summary>
        static async Task<HttpResponseMessage> SendProofAsync(ECDsa key, HttpMethod method, string url,
                string? bearer, Func<HttpContent>? content, CancellationToken ct) {
            for (int attempt = 0; ; attempt++) {
                using var request = new HttpRequestMessage(method, url) { Content = content?.Invoke() };
                request.Headers.Add("DPoP", Proof(key, method, url, bearer));
                if (bearer != null) request.Headers.Authorization = new("DPoP", bearer);
                var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 1) return response;
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
                if (delay.TotalSeconds > 3) return response;
                response.Dispose();
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        static async Task<JsonElement> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct) {
            if (!response.IsSuccessStatusCode) {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new HttpRequestException("野狗 API 请求频繁，请稍后再试。", null, response.StatusCode);
                string? error = await ErrorCodeAsync(response, ct).ConfigureAwait(false);
                if (error == "group_unavailable") catalog = null;
                throw new InvalidOperationException(error switch {
                    "invalid_grant" or "invalid_token" => Reconnect,
                    "group_unavailable" => Reselect,
                    "invalid_scope" or "invalid_client" or "insufficient_scope" => "请检查野狗 API 的应用登记及授权权限。",
                    "invalid_dpop_proof" => "野狗 API 无法验证设备，请检查系统时间。",
                    _ => $"野狗 API 请求失败（HTTP {(int)response.StatusCode}）。",
                });
            }
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        }

        static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct) {
            try {
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)) {
                    if (error.ValueKind == JsonValueKind.String) return error.GetString();
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
                            && code.ValueKind == JsonValueKind.String) return code.GetString();
                }
            } catch (JsonException) { }
            return null;
        }

        static async Task RefreshAsync(ECDsa key, CancellationToken ct) {
            var saved = device ?? throw new InvalidOperationException(Reconnect);
            ct.ThrowIfCancellationRequested();
            // 轮换后旧令牌不可重复提交。先隔离旧值，进程崩溃或结果未知时也不会重放。
            if (Persistent) File.Move(SessionPath, SessionPath + ".rotating", true);
            try {
                var result = await TokensAsync(key, new() {
                    ["grant_type"] = "refresh_token", ["refresh_token"] = saved.RefreshToken,
                }, ct).ConfigureAwait(false);
                StoreSession(saved with { RefreshToken = result.Refresh }, result.Token);
            } catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests) {
                if (Persistent) File.Move(SessionPath + ".rotating", SessionPath, true);
                throw;
            } catch {
                ClearMemory();
                throw new InvalidOperationException("无法确认野狗 API 登录续期结果，请重新连接并在站内核实已授权应用。");
            } finally { if (Persistent) File.Delete(SessionPath + ".rotating"); }
        }

        static async Task<JsonElement> OpenAsync(ECDsa key, string path, Func<HttpContent>? body, CancellationToken ct) {
            if (access == null || access.Expiry <= DateTimeOffset.UtcNow.AddMinutes(1))
                await RefreshAsync(key, ct).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++) {
                using var response = await SendProofAsync(key, body == null ? HttpMethod.Get : HttpMethod.Post,
                    Issuer + path, access!.Value, body, ct).ConfigureAwait(false);
                if (attempt == 0 && response.StatusCode == HttpStatusCode.Unauthorized &&
                        await ErrorCodeAsync(response, ct).ConfigureAwait(false) == "invalid_token") {
                    await RefreshAsync(key, ct).ConfigureAwait(false);
                    continue;
                }
                return await ReadResponseAsync(response, ct).ConfigureAwait(false);
            }
        }

        /// <summary>撤销当前设备授权。无法确认服务端撤销时仍清理本地凭据并返回 false。</summary>
        public static async Task<bool> DisconnectAsync(CancellationToken ct) {
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                using var fileLock = await LockSessionAsync(ct).ConfigureAwait(false);
                try {
                    var saved = ReadSession();
                    using var key = OpenKey(saved);
                    using var response = await SendProofAsync(key, HttpMethod.Post, Issuer + "/oauth2/revoke",
                        null, () => new FormUrlEncodedContent(new Dictionary<string, string> {
                            ["client_id"] = ClientId, ["token_type_hint"] = "refresh_token", ["token"] = saved.RefreshToken,
                        }), ct).ConfigureAwait(false);
                    return response.StatusCode == HttpStatusCode.OK;
                } catch (Exception e) when (e is HttpRequestException or OperationCanceledException
                        or CryptographicException or InvalidOperationException or FormatException) { return false; }
                finally {
                    ClearMemory();
                    AgentModelSync.ClearAccount();
                    if (Persistent) {
                        File.Delete(SessionPath);
                        File.Delete(SessionPath + ".rotating");
                    }
                }
            } finally { Gate.Release(); }
        }
    }
}
