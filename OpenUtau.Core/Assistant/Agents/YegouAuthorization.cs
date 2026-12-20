using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace OpenUtau.Core.Assistant.Agents {
    public static partial class YegouApi {
        private const string CallbackPath = "/oauth/callback";

        /// <summary>只信任固定站点公布的同源端点，授权码和设备密钥不随重定向转发。</summary>
        private static async Task CheckDiscoveryAsync(CancellationToken ct) {
            using var doc = JsonDocument.Parse(await Http.GetByteArrayAsync(
                Issuer + "/.well-known/openid-configuration", ct).ConfigureAwait(false));
            bool Matches(string name, string path) => doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString() == Issuer + path;
            if (!Matches("issuer", "") || !Matches("authorization_endpoint", "/oauth2/authorize")
                    || !Matches("token_endpoint", "/oauth2/token") || !Matches("jwks_uri", "/oauth2/jwks")
                    || !Matches("revocation_endpoint", "/oauth2/revoke")) {
                throw new InvalidOperationException("野狗 API 的登录服务地址与预期不符。");
            }
        }

        /// <summary>一次登录独占一个回环端口，仅在本次浏览器授权期间监听。</summary>
        private static async Task<(string Code, string Redirect, string Verifier, string Nonce)> AuthorizeAsync(
                ECDsa key, Func<string, Task<bool>> openBrowser, CancellationToken ct) {
            await CheckDiscoveryAsync(ct); // 在原来的 UI 上下文打开系统浏览器。
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string host = listener.LocalEndpoint.ToString()!;
            string redirect = "http://" + host + CallbackPath;
            string state = RandomValue(), nonce = RandomValue(), verifier = RandomValue();
            var parameters = new Dictionary<string, string> {
                ["response_type"] = "code", ["client_id"] = ClientId, ["redirect_uri"] = redirect,
                ["scope"] = Scope, ["prompt"] = "consent", ["state"] = state, ["nonce"] = nonce,
                ["code_challenge"] = Sha256Url(verifier), ["code_challenge_method"] = "S256",
                ["dpop_jkt"] = Sha256Url(PublicJwk(key).ToJsonString()),
            };
            if (!string.IsNullOrEmpty(Affiliate)) parameters["aff"] = Affiliate;
            string query = string.Join("&", parameters.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            ct.ThrowIfCancellationRequested();
            if (!await openBrowser(Issuer + "/oauth2/authorize?" + query)) {
                throw new InvalidOperationException("无法打开系统浏览器。");
            }
            try {
                while (true) {
                    using var client = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    request.CancelAfter(TimeSpan.FromSeconds(3));
                    try {
                        string? code = await ReadCallbackAsync(client.GetStream(), host, state, request.Token)
                            .ConfigureAwait(false);
                        if (code != null) return (code, redirect, verifier, nonce);
                    } catch (OperationCanceledException) when (!timeout.IsCancellationRequested) {
                        // 忽略浏览器预连接，继续等待真正的回调。
                    } catch (IOException) {
                        // 本机连接提前关闭不应中止登录。
                    }
                }
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new InvalidOperationException("野狗 API 登录超时，请重新连接。");
            }
        }

        /// <summary>只处理一次有界的本机 GET 请求。回调地址和响应参数均不写入日志。</summary>
        private static async Task<string?> ReadCallbackAsync(NetworkStream stream, string host, string state,
                CancellationToken ct) {
            byte[] buffer = new byte[16 * 1024];
            int length = 0;
            while (length < buffer.Length) {
                int count = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                if (count == 0) return null;
                length += count;
                int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
                if (end < 0) continue;
                var values = ParseCallback(Encoding.ASCII.GetString(buffer, 0, end), host, state);
                string status = values == null ? "400 Bad Request" : "200 OK";
                string text = values == null ? "请求无效。" : "请返回 NEXTUTAU 查看授权结果，可以关闭此页面。";
                string response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n"
                    + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n"
                    + $"Content-Length: {Encoding.UTF8.GetByteCount(text)}\r\n\r\n{text}";
                try {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct).ConfigureAwait(false);
                } catch (IOException) {
                    // 已收到有效授权码时，浏览器关闭页面不影响换码。
                }
                if (values == null) return null;
                if (values.TryGetValue("error", out var error)) {
                    throw new InvalidOperationException(error switch {
                        "access_denied" => "已取消野狗 API 授权。",
                        "invalid_scope" => "野狗 API 授权范围不匹配，请检查应用登记的四项权限。",
                        "invalid_client" or "invalid_request" => "请检查野狗 API 的应用标识、回调地址和邀请码。",
                        _ => "野狗 API 授权失败，请检查应用配置。",
                    });
                }
                return values["code"];
            }
            return null;
        }

        private static Dictionary<string, string>? ParseCallback(string headers, string host, string state) {
            string[] lines = headers.Split("\r\n");
            if (lines[0].Split(' ') is not ["GET", var target, "HTTP/1.1" or "HTTP/1.0"]
                    || !target.StartsWith(CallbackPath + "?", StringComparison.Ordinal) || target.Contains('#')) return null;
            var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase));
            if (!hosts.Select(line => line[5..].Trim()).SequenceEqual([host])) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in target[(CallbackPath.Length + 1)..].Split('&')) {
                int index = pair.IndexOf('=');
                if (index < 1 || !fields.TryAdd(WebUtility.UrlDecode(pair[..index]),
                        WebUtility.UrlDecode(pair[(index + 1)..]))) return null;
            }
            if (fields.GetValueOrDefault("state") != state || fields.GetValueOrDefault("iss") != Issuer
                    || fields.ContainsKey("code") == fields.ContainsKey("error")
                    || string.IsNullOrWhiteSpace(fields.GetValueOrDefault("code") ?? fields.GetValueOrDefault("error"))) return null;
            return fields;
        }

        private static string RandomValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        private static string Sha256Url(string value) =>
            Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        /// <summary>按 RFC 7638 的字典序生成设备公钥，指纹与 DPoP 证明使用相同的字段。</summary>
        private static JsonObject PublicJwk(ECDsa key) {
            var point = key.ExportParameters(false).Q;
            return new JsonObject {
                ["crv"] = "P-256", ["kty"] = "EC",
                ["x"] = Base64Url.EncodeToString(point.X!), ["y"] = Base64Url.EncodeToString(point.Y!),
            };
        }

        /// <summary>每次 HTTP 请求独立签名，仅访问开放接口时绑定访问令牌摘要。</summary>
        private static string Proof(ECDsa key, HttpMethod method, string url, string? accessToken = null) {
            var uri = new Uri(url, UriKind.Absolute);
            if (uri.GetLeftPart(UriPartial.Authority) != Issuer) throw new InvalidOperationException("站点地址不匹配。");
            var header = new JsonObject { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = PublicJwk(key) };
            var payload = new JsonObject {
                ["htm"] = method.Method.ToUpperInvariant(), ["htu"] = uri.GetLeftPart(UriPartial.Path),
                ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["jti"] = RandomValue(),
            };
            if (accessToken != null) payload["ath"] = Sha256Url(accessToken);
            static string Encode(JsonObject obj) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(obj.ToJsonString()));
            string input = Encode(header) + "." + Encode(payload);
            byte[] signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return input + "." + Base64Url.EncodeToString(signature);
        }

        /// <summary>只用固定站点的唯一 RS256 签名公钥验证本次登录的身份，不导出令牌内容。</summary>
        private static async Task<string> ValidateIdentityAsync(string idToken, string nonce, CancellationToken ct) {
            var jwks = new JsonWebKeySet(await Http.GetStringAsync(Issuer + "/oauth2/jwks", ct).ConfigureAwait(false));
            var keys = jwks.Keys.Where(k => !string.IsNullOrEmpty(k.Kid) && k.Use == "sig"
                    && k.Kty == "RSA" && k.Alg == SecurityAlgorithms.RsaSha256)
                .GroupBy(k => k.Kid).Where(group => group.Count() == 1).Select(group => group.Single());
            var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters {
                ValidIssuer = Issuer, ValidAudience = ClientId, IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256], IssuerSigningKeys = keys,
                RequireSignedTokens = true, ValidateIssuerSigningKey = true, TryAllIssuerSigningKeys = false,
                ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromSeconds(30), LogValidationExceptions = false, LogTokenId = false,
            }).ConfigureAwait(false);
            if (!result.IsValid || result.SecurityToken is not JsonWebToken token
                    || string.IsNullOrWhiteSpace(token.Subject) || !token.Audiences.SequenceEqual([ClientId])
                    || (token.TryGetPayloadValue<string>("azp", out var azp) && azp != ClientId)
                    || !token.TryGetPayloadValue<string>("nonce", out var actual) || actual != nonce
                    || token.IssuedAt == DateTime.MinValue || token.IssuedAt > DateTime.UtcNow.AddSeconds(60)
                    || token.IssuedAt >= token.ValidTo) {
                throw new InvalidOperationException("无法验证野狗 API 返回的登录身份，请重新连接。");
            }
            return token.Subject;
        }
    }
}
