using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>专用匿名连接；请求的地址全部内置，索引只提供经过校验的补丁标识。</summary>
internal sealed class HotfixSource(HttpClient client, string publicKey = HotfixCatalog.PublicKey)
{
    internal const string Repository = "heibaiya-dev/NEXTUTAU-Hotfix";
    private const string Raw = "https://raw.githubusercontent.com/" + Repository + "/main/";
    private static readonly string[] Roots = [Raw, "https://cdn.jsdelivr.net/gh/" + Repository + "@main/",
        "https://ghfast.top/" + Raw, "https://gh-proxy.com/" + Raw, "https://ghproxy.net/" + Raw];
    private static readonly string[] GeoSources = ["https://api.ip.sb/geoip", "https://ipwho.is/?fields=success,ip,country_code,region_code"];

    internal static HotfixSource Create() => new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }));

    internal static bool Recoverable(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        HttpRequestException or OperationCanceledException or CryptographicException or JsonException;

    internal SignedCatalog Verify(byte[] bytes, int index = 0) => HotfixCatalog.Verify(bytes, publicKey, index);

    /// <summary>综合各源的有效签名，避免较快的旧镜像抢先覆盖新修订。</summary>
    internal async Task<SignedCatalog> LatestAsync(CancellationToken token)
    {
        async Task<SignedCatalog?> FetchAsync(int index)
        {
            try
            {
                byte[] bytes = await ReadAsync(Roots[index] + "manifest.json", HotfixCatalog.MaxBytes, 8, token).ConfigureAwait(false);
                SignedCatalog signed = Verify(bytes, index);
                if (signed.Catalog.IsCurrent(DateTimeOffset.UtcNow)) return signed;
            }
            catch (Exception error) when (Recoverable(error)) { token.ThrowIfCancellationRequested(); }
            return null;
        }
        SignedCatalog?[] results = await Task.WhenAll(Enumerable.Range(0, Roots.Length).Select(FetchAsync)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        SignedCatalog latest = results.OfType<SignedCatalog>().MaxBy(item => item.Catalog.Revision)
            ?? throw new IOException("没有可用的已验证清单。");
        if (results.Any(item => item?.Catalog.Revision == latest.Catalog.Revision && item.Digest != latest.Digest))
            throw new InvalidDataException("同一修订包含冲突的清单。");
        return latest;
    }

    internal async Task<(byte[] Bytes, HotfixAction Action)> BundleAsync(HotfixEntry entry, int preferred, CancellationToken token)
    {
        for (int i = 0; i < Roots.Length; ++i)
        {
            try
            {
                string url = Roots[(i + preferred) % Roots.Length] + $"{entry.Id}/{entry.Id}.nuhtfx";
                byte[] bytes = await ReadAsync(url, entry.Bundle.Size, 8, token).ConfigureAwait(false);
                return (bytes, HotfixCatalog.ReadAction(entry, bytes));
            }
            catch (Exception error) when (Recoverable(error)) { token.ThrowIfCancellationRequested(); }
        }
        throw new IOException("补丁内容不可用。");
    }

    /// <summary>仅在静态门槛已满足时查询本次出口，绝不传入设备码、工程或本机 IP。</summary>
    internal async Task<HotfixExit?> LocateAsync(bool country, bool region, CancellationToken token)
    {
        HotfixExit? best = null;
        foreach (string url in GeoSources)
        {
            try
            {
                byte[] bytes = await ReadAsync(url, 16 * 1024, 4, token).ConfigureAwait(false);
                HotfixExit? exit = HotfixExit.Parse(bytes);
                if (exit == null) continue;
                if (best == null || (best.Country == null && exit.Country != null)) best = exit;
                if ((!country || exit.Country != null) && (!region || exit.Region != null)) return exit;
            }
            catch (Exception error) when (Recoverable(error)) { token.ThrowIfCancellationRequested(); }
        }
        return best;
    }

    private async Task<byte[]> ReadAsync(string url, int limit, int seconds, CancellationToken token)
    {
        Uri uri = new(url);
        if (uri.Scheme != Uri.UriSchemeHttps || client.DefaultRequestHeaders.Authorization != null ||
            client.DefaultRequestHeaders.ProxyAuthorization != null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("只允许匿名 HTTPS 请求。");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit ||
            (response.RequestMessage?.RequestUri is Uri final && final != uri)) throw new InvalidDataException("响应无效。");
        await using Stream stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        byte[] bytes = new byte[limit + 1];
        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token).ConfigureAwait(false);
        if (count == 0 || count > limit) throw new InvalidDataException("响应长度无效。");
        return bytes[..count];
    }
}
