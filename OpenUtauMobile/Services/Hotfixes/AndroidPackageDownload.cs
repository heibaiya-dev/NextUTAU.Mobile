using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>用户确认后才传输完整 APK。补丁只提供附件名，不能改变仓库、协议或本地文件名。</summary>
internal sealed class AndroidPackageDownload(HttpClient client)
{
    internal static readonly AndroidPackageDownload Shared = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }));

    private const int SampleBytes = 128 * 1024;
    private const int SlowSampleBytes = 32 * 1024;
    private volatile string? preferredHost;

    /// <summary>安装请求返回时系统仍可能读取文件，私有缓存按摘要寻址，复用时重新校验。</summary>
    internal async Task<string> PrepareAsync(AndroidOffer offer, string directory, IProgress<int> progress,
        CancellationToken token, IProgress<string?>? selectedHost = null, IProgress<long>? receivedBytes = null)
    {
        token.ThrowIfCancellationRequested();
        AndroidAsset asset = offer.Package.Full;
        if (!asset.Valid || !HotfixCatalog.ValidId(offer.Id) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("无效的升级附件。");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, asset.Sha256 + ".apk");
        // 只回收下载器自身留下的旧整包和中断文件，给系统安装界面留出读取时间。
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            if (file == target) continue;
            string[] parts = Path.GetFileName(file).Split('.');
            if (!HotfixCatalog.IsHash(parts[0]) || !(parts is [_, "apk"] ||
                    parts is [_, "apk", var id, "part"] && Guid.TryParseExact(id, "N", out _))) continue;
            try
            {
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1)) File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (File.Exists(target))
        {
            await using FileStream input = File.OpenRead(target);
            if (input.Length == asset.Size && Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token)
                    .ConfigureAwait(false)) == asset.Sha256)
            {
                progress.Report(100);
                return target;
            }
        }

        var headers = client.DefaultRequestHeaders;
        if (headers.Authorization != null || headers.ProxyAuthorization != null || headers.Contains("Cookie"))
            throw new InvalidOperationException("安装包仅允许匿名下载。");
        string url = $"https://github.com/{HotfixSource.Repository}/releases/download/{offer.Id}/{asset.FileName}";
        Uri[] sources = [new(url), new("https://ghfast.top/" + url), new("https://gh-proxy.com/" + url), new("https://ghproxy.net/" + url)];
        string? preferred = preferredHost;
        ConcurrentQueue<Uri> pending = new(sources.OrderByDescending(uri => uri.Host == preferred));
        // 首段超时不能证明后续吞吐低，先给这些源放宽连接时限，再重试实测慢源。
        ConcurrentQueue<Uri> delayed = new();
        ConcurrentQueue<Uri> slow = new();
        ConcurrentQueue<Uri> stalled = new();
        ConcurrentQueue<Uri>[] queues = [pending, delayed, slow, stalled];
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        while (queues.FirstOrDefault(q => !q.IsEmpty) is { } queue)
        {
            deadline.Token.ThrowIfCancellationRequested();
            // 切源会重新下载，进度只表示本次写入的字节数。
            int reported = 0;
            long written = 0, nextByteReport = 0;
            selectedHost?.Report(null);
            progress.Report(0);
            using Transfer? transfer = await RaceAsync(asset, queue, queue == pending ? delayed : null, deadline.Token)
                .ConfigureAwait(false);
            if (transfer == null) continue;
            selectedHost?.Report(transfer.Source.Host);
            // 有其他候选时仍检查 8 秒吞吐；只有首段、此后零进展的源不挤掉最后一个持续传输的慢源。
            bool allowSlow = (queue == slow && slow.IsEmpty) || queues.All(q => q.IsEmpty);
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                try
                {
                    await SaveAsync(transfer, asset, temp, allowSlow, total =>
                    {
                        written = total;
                        int percent = Math.Min(99, (int)(total * 100 / asset.Size));
                        if (percent > reported) progress.Report(reported = percent);
                        else if (percent == 0 && receivedBytes != null && Environment.TickCount64 >= nextByteReport)
                        {
                            receivedBytes.Report(total);
                            nextByteReport = Environment.TickCount64 + 500;
                        }
                    }, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpRequestException or InvalidDataException or OperationCanceledException or TimeoutException)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!allowSlow && (queue == pending || queue == delayed) &&
                        error is OperationCanceledException or TimeoutException)
                        (written > transfer.Sample.Length ? slow : stalled).Enqueue(transfer.Source);
                    continue;
                }
                deadline.Token.ThrowIfCancellationRequested();
                File.Move(temp, target, true);
                preferredHost = transfer.Source.Host;
                progress.Report(100);
                return target;
            }
            finally { File.Delete(temp); }
        }
        throw new IOException("没有可验证的安装包。");
    }

    /// <summary>保留胜出的连接和已读首段，不要求镜像支持分段请求。</summary>
    private sealed record Transfer(Uri Source, HttpResponseMessage Response, Stream Input, byte[] Sample) : IDisposable
    {
        public void Dispose() => Response.Dispose();
    }

    /// <summary>同一优先级内两路实读竞速。被取消的候选仍可补位，只有首轮首段超时才转入延迟队列。</summary>
    private async Task<Transfer?> RaceAsync(AndroidAsset asset, ConcurrentQueue<Uri> sources,
        ConcurrentQueue<Uri>? delayed, CancellationToken token)
    {
        using CancellationTokenSource race = CancellationTokenSource.CreateLinkedTokenSource(token);
        Transfer? winner = null;
        async Task ProbeAsync()
        {
            while (!race.IsCancellationRequested && sources.TryDequeue(out Uri? source))
            {
                try
                {
                    Transfer candidate = await OpenAsync(source, asset, delayed == null, race.Token).ConfigureAwait(false);
                    if (Interlocked.CompareExchange(ref winner, candidate, null) == null) race.Cancel();
                    else
                    {
                        candidate.Dispose();
                        sources.Enqueue(source);
                    }
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException or OperationCanceledException or TimeoutException)
                {
                    if (race.IsCancellationRequested) sources.Enqueue(source);
                    else if (error is OperationCanceledException or TimeoutException) delayed?.Enqueue(source);
                }
            }
        }
        try
        {
            await Task.WhenAll(ProbeAsync(), ProbeAsync()).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return winner;
        }
        catch
        {
            winner?.Dispose();
            throw;
        }
    }

    /// <summary>连接、受限重定向和首段共用一次超时，仅返回已读到真实数据的连接。</summary>
    private async Task<Transfer> OpenAsync(Uri source, AndroidAsset asset, bool relaxed, CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(relaxed ? 30 : 8));
        Uri address = source;
        for (int redirect = 0; redirect <= 3; redirect++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, address);
            HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            try
            {
                if (response.RequestMessage?.RequestUri is Uri final && final != address)
                    throw new InvalidDataException("安装包来源不匹配。");
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { IsAbsoluteUri: true } next || next.Scheme != Uri.UriSchemeHttps ||
                        !next.IsDefaultPort || next.UserInfo.Length != 0 || next.Fragment.Length != 0 ||
                        next.IdnHost is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                        throw new InvalidDataException("安装包重定向无效。");
                    address = next;
                    response.Dispose();
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType == "text/html" ||
                    response.Content.Headers.ContentLength is long size && size != asset.Size)
                    throw new InvalidDataException("安装包响应无效。");
                Stream input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                byte[] sample = new byte[(int)Math.Min(asset.Size, relaxed ? SlowSampleBytes : SampleBytes)];
                await input.ReadExactlyAsync(sample, deadline.Token).ConfigureAwait(false);
                return new(source, response, input, sample);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        throw new InvalidDataException("安装包重定向次数过多。");
    }

    /// <summary>首段也参与校验。达到最小进度才重置超时，防止零星字节长期占住下载。</summary>
    private static async Task SaveAsync(Transfer transfer, AndroidAsset asset, string path, bool relaxed,
        Action<long> report, CancellationToken token)
    {
        await using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, SampleBytes, true);
        using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        TimeSpan window = TimeSpan.FromSeconds(relaxed ? 30 : 8);
        int minimum = relaxed ? SlowSampleBytes : 512 * 1024;
        idle.CancelAfter(window);
        byte[] buffer = transfer.Sample;
        long total = 0, checkpoint = 0;
        int count = buffer.Length;
        while (count > 0)
        {
            total += count;
            if (total > asset.Size) throw new InvalidDataException("安装包超过签名大小。");
            digest.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            report(total);
            if (total - checkpoint >= minimum)
            {
                checkpoint = total;
                idle.CancelAfter(window);
            }
            try { count = await transfer.Input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
            catch (IOException error) { throw new HttpRequestException("安装包连接中断。", error); }
        }
        if (total != asset.Size || Convert.ToHexStringLower(digest.GetHashAndReset()) != asset.Sha256)
            throw new InvalidDataException("安装包摘要不匹配。");
    }
}
