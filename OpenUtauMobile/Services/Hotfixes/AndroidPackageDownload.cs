using System;
using System.IO;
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

    /// <summary>安装请求返回时系统仍可能读取文件，私有缓存按摘要寻址，复用时重新校验。</summary>
    internal async Task<string> PrepareAsync(AndroidOffer offer, string directory, IProgress<int> progress, CancellationToken token)
    {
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

        string url = $"https://github.com/{HotfixSource.Repository}/releases/download/{offer.Id}/{asset.FileName}";
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        foreach (string origin in new[] { url, "https://ghfast.top/" + url, "https://gh-proxy.com/" + url, "https://ghproxy.net/" + url })
        {
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                progress.Report(0);
                await TransferAsync(new Uri(origin), asset, temp, progress, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                File.Move(temp, target, true);
                return target;
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                deadline.Token.ThrowIfCancellationRequested();
            }
            finally { File.Delete(temp); }
        }
        throw new IOException("没有可验证的安装包。");
    }

    private async Task TransferAsync(Uri address, AndroidAsset asset, string path, IProgress<int> progress, CancellationToken token)
    {
        var headers = client.DefaultRequestHeaders;
        if (headers.Authorization != null || headers.ProxyAuthorization != null || headers.Contains("Cookie"))
            throw new InvalidOperationException("安装包仅允许匿名下载。");
        using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        for (int redirect = 0; redirect <= 3; redirect++)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(18));
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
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
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is long size && size != asset.Size)
                throw new InvalidDataException("安装包响应无效。");
            await using Stream input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            await using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            int last = 0;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                int count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > asset.Size) throw new InvalidDataException("安装包超过签名大小。");
                digest.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                int percent = (int)(total * 100 / asset.Size);
                if (percent > last) progress.Report(last = percent);
            }
            if (total != asset.Size || Convert.ToHexStringLower(digest.GetHashAndReset()) != asset.Sha256)
                throw new InvalidDataException("安装包摘要不匹配。");
            return;
        }
        throw new InvalidDataException("安装包重定向次数过多。");
    }
}
