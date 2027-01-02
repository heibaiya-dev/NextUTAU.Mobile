using System;
using System.Diagnostics;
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
        HttpRequestException or OperationCanceledException or TimeoutException or CryptographicException or JsonException;

    internal SignedCatalog Verify(byte[] bytes, int index = 0) => HotfixCatalog.Verify(bytes, publicKey, index);

    // 只在当前进程记住顺序；并发补丁各自使用一份只读快照。
    private volatile int[]? bundleSources;

    /// <summary>先比较有效签名的修订号，同一修订才按清单实际传输耗时排序。</summary>
    internal async Task<SignedCatalog> LatestAsync(CancellationToken token)
    {
        TimeSpan[] elapsed = new TimeSpan[Roots.Length];
        async Task<SignedCatalog?> FetchAsync(int index)
        {
            try
            {
                long start = Stopwatch.GetTimestamp();
                byte[] bytes = await ReadAsync(Roots[index] + "manifest.json", HotfixCatalog.MaxBytes, 8, token).ConfigureAwait(false);
                elapsed[index] = Stopwatch.GetElapsedTime(start);
                SignedCatalog signed = Verify(bytes, index);
                if (signed.Catalog.IsCurrent(DateTimeOffset.UtcNow)) return signed;
            }
            catch (Exception error) when (Recoverable(error)) { token.ThrowIfCancellationRequested(); }
            return null;
        }
        SignedCatalog?[] results = await Task.WhenAll(Enumerable.Range(0, Roots.Length).Select(FetchAsync)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        SignedCatalog[] ranked = [.. results.OfType<SignedCatalog>()
            .OrderByDescending(item => item.Catalog.Revision).ThenBy(item => elapsed[item.Source])];
        SignedCatalog latest = ranked.FirstOrDefault() ?? throw new IOException("没有可用的已验证清单。");
        if (ranked.Any(item => item.Catalog.Revision == latest.Catalog.Revision && item.Digest != latest.Digest))
            throw new InvalidDataException("同一修订包含冲突的清单。");
        bundleSources = [.. ranked.Select(item => item.Source).Union(Enumerable.Range(0, Roots.Length))];
        return latest;
    }

    /// <summary>小补丁先走优选源，慢时再开第二路；只有通过摘要和动作校验的结果才能胜出。</summary>
    internal async Task<(byte[] Bytes, HotfixAction Action)> BundleAsync(HotfixEntry entry, int preferred, CancellationToken token)
    {
        int[] order = bundleSources ?? [.. Enumerable.Range(0, Roots.Length).OrderByDescending(i => i == preferred)];
        using CancellationTokenSource race = CancellationTokenSource.CreateLinkedTokenSource(token);
        int cursor = -1;
        async Task<(byte[] Bytes, HotfixAction Action)?> FetchAsync()
        {
            while (!race.IsCancellationRequested)
            {
                int slot = Interlocked.Increment(ref cursor);
                if (slot >= order.Length) break;
                int index = order[slot];
                try
                {
                    string url = Roots[index] + $"{entry.Id}/{entry.Id}.nuhtfx";
                    // 部分网络实现不会立即中止读取，不让落败的请求阻塞已校验的结果。
                    byte[] bytes = await ReadAsync(url, entry.Bundle.Size, 8, race.Token).WaitAsync(race.Token).ConfigureAwait(false);
                    HotfixAction action = HotfixCatalog.ReadAction(entry, bytes);
                    race.Cancel();
                    if (slot != 0) bundleSources = [index, .. order.Where(i => i != index)];
                    return (bytes, action);
                }
                catch (Exception error) when (Recoverable(error)) { token.ThrowIfCancellationRequested(); }
            }
            return null;
        }

        Task<(byte[] Bytes, HotfixAction Action)?> first = FetchAsync();
        if (!first.IsCompleted) await Task.WhenAny(first, Task.Delay(350, race.Token)).ConfigureAwait(false);
        (byte[] Bytes, HotfixAction Action)?[] copies = await Task.WhenAll(first, FetchAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return copies[0] ?? copies[1] ?? throw new IOException("补丁内容不可用。");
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
