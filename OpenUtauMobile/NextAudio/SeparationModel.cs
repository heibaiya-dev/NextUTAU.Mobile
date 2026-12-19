using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.NextAudio;

/// <summary>与桌面版 ModelCatalog 固定到同一份 UVR 模型；本地检查不会发起网络请求。</summary>
internal static class SeparationModel
{
    internal const string FileName = "UVR-MDX-NET-Inst_HQ_3.onnx";
    private const string Url = "https://github.com/TRvlvr/model_repo/releases/download/all_public_uvr_models/" + FileName;
    private const long Bytes = 66_759_214;
    private const string Sha256 = "317554b07fe1ea5279a77f2b1520a41ea4b93432560c4ffd08792c30fddf9adc";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>每次推理前按长度及完整 SHA-256 校验本地文件，不信任同名文件。</summary>
    internal static async Task<bool> VerifyAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return false;
        await using FileStream file = File.OpenRead(path);
        return file.Length == Bytes && IsExpected(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
    }

    /// <summary>仅在用户明确同意后调用。限量流式写入，校验通过后才替换本机模型。</summary>
    internal static async Task DownloadAsync(string destination, IProgress<double> progress, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        CancellationToken request = timeout.Token;
        string folder = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        string temporary = Path.Combine(folder, $".download-{Guid.NewGuid():N}");
        try
        {
            using HttpResponseMessage response = await Client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, request)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != Bytes)
                throw new InvalidDataException("下载的模型大小不符，请检查网络后重试。");

            await using Stream source = await response.Content.ReadAsStreamAsync(request).ConfigureAwait(false);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                long total = 0;
                long reported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, request).ConfigureAwait(false)) != 0)
                {
                    total += read;
                    if (total > Bytes) throw new InvalidDataException("下载的模型超出预期大小。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), request).ConfigureAwait(false);
                    long percent = total * 100 / Bytes;
                    if (percent > reported && percent < 100) progress.Report(reported = percent);
                }
                if (total != Bytes || !IsExpected(hash.GetHashAndReset()))
                    throw new InvalidDataException("模型未通过 SHA-256 校验，请检查网络后重试。");
            }
            request.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            progress.Report(100);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("下载分离模型超时，请检查网络后重试。", ex);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool IsExpected(byte[] hash) => Convert.ToHexString(hash).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
}
