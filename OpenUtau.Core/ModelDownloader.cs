using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core {
    internal sealed class ModelDownloader(HttpClient http) {
        const int BufferSize = 128 * 1024;
        const int RaceThreshold = 1024 * 1024;
        readonly ConcurrentDictionary<string, string> preferredHosts = new();

        // Only public, pinned catalog URLs are sent to a proxy. Keep the original
        // host in the rotation even when a mirror won the previous download.
        static IEnumerable<Uri> Sources(ModelResource asset, Uri origin) {
            if (origin.Scheme != "https" || origin.Host is not ("github.com" or "raw.githubusercontent.com")
                    || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0) {
                yield return origin;
                yield break;
            }
            const string mdx = "/notabilia/uvr5-models/resolve/d2940fdfa8d6347ca9b864b0ebae69aa3db906d7/" + ModelCatalog.MdxFile;
            yield return new Uri("https://fastgit.cc/" + asset.Url);
            if (asset.Id == ModelCatalog.Separation) yield return new Uri("https://hf-mirror.com" + mdx);
            yield return origin;
            yield return new Uri("https://gh-proxy.com/" + asset.Url);
            if (asset.Id == ModelCatalog.Separation) yield return new Uri("https://huggingface.co" + mdx);
            yield return new Uri("https://ghproxy.net/" + asset.Url);
        }

        public async Task FetchAsync(ModelResource asset, string temp, IProgress<double>? progress, CancellationToken token) {
            var origin = new Uri(asset.Url);
            string group = asset.Id == ModelCatalog.Separation ? asset.Id : origin.Host;
            preferredHosts.TryGetValue(group, out string? preferred);
            var sources = new Queue<Uri>(Sources(asset, origin).OrderByDescending(url => url.Host == preferred));
            var slow = new Queue<Uri>();
            Exception? failure = null;
            int highWater = -1;
            void Report(int percent) {
                if (percent <= highWater) return;
                highWater = percent;
                progress?.Report(percent / 100d);
            }

            while (sources.Count > 0 || slow.Count > 0) {
                token.ThrowIfCancellationRequested();
                // If every route is slow, give timed-out sources one more chance
                // with a smaller minimum transfer and a longer deadline.
                bool relaxed = sources.Count == 0;
                var queue = relaxed ? slow : sources;
                int width = !relaxed && asset.Bytes >= RaceThreshold ? 2 : 1;
                using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
                Uri? winner = null;
                async Task<Exception?> Attempt(Uri url) {
                    try {
                        using var transfer = await OpenAsync(asset, url, relaxed, race.Token).ConfigureAwait(false);
                        if (Interlocked.CompareExchange(ref winner, url, null) != null) return null;
                        race.Cancel();
                        await SaveAsync(asset, transfer, temp, relaxed, Report, token).ConfigureAwait(false);
                        return null;
                    } catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or OperationCanceledException) {
                        token.ThrowIfCancellationRequested();
                        if (ex is OperationCanceledException && race.IsCancellationRequested && winner != url) return null;
                        return ex;
                    }
                }

                var batch = queue.Take(width).ToArray();
                var errors = await Task.WhenAll(batch.Select(Attempt)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (var error in errors) {
                    var url = queue.Dequeue();
                    if (error == null) {
                        if (url == winner) {
                            preferredHosts[group] = url.Host;
                            Report(97);
                            return;
                        }
                        // A cancelled contender remains eligible if the winner failed.
                        queue.Enqueue(url);
                    } else {
                        failure = error;
                        if (!relaxed && error is OperationCanceledException) slow.Enqueue(url);
                        Log.Warning(error, "Failed to download {Model} from {Host}", asset.Id, url.Host);
                    }
                }
            }
            throw new IOException($"{asset.Name} 下载失败，请检查网络和磁盘空间后重试。", failure);
        }

        sealed record Transfer(HttpResponseMessage Response, Stream Stream, byte[] Prefix) : IDisposable {
            public void Dispose() => Response.Dispose();
        }

        // Race actual bytes, not just response headers. Continue the winning stream
        // in place, including on servers which do not support HTTP Range.
        async Task<Transfer> OpenAsync(ModelResource asset, Uri url, bool relaxed, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(relaxed ? 30 : 8));
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            try {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long size && size != asset.Bytes)
                    throw new InvalidDataException("模型大小不符。");
                var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                byte[] prefix = new byte[Math.Min(asset.Bytes, relaxed ? 32 * 1024 : BufferSize)];
                await stream.ReadExactlyAsync(prefix, deadline.Token).ConfigureAwait(false);
                return new Transfer(response, stream, prefix);
            } catch {
                response.Dispose();
                throw;
            }
        }

        static async Task SaveAsync(ModelResource asset, Transfer transfer, string temp, bool relaxed,
                Action<int> report, CancellationToken token) {
            // Restart in a private file so a broken or corrupt source can never
            // contribute a prefix to the next attempt.
            byte[] buffer = transfer.Prefix;
            await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var window = TimeSpan.FromSeconds(relaxed ? 30 : 8);
            int minimum = relaxed ? 32 * 1024 : 512 * 1024;
            long total = 0, checkpoint = 0;
            deadline.CancelAfter(window);
            int count = buffer.Length;
            while (count > 0) {
                total += count;
                if (total > asset.Bytes) throw new InvalidDataException("模型大小超出预期。");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                report((int)(total * 96 / asset.Bytes));
                // A trickle of tiny reads must not keep resetting the timeout.
                if (total - checkpoint >= minimum) {
                    checkpoint = total;
                    deadline.CancelAfter(window);
                }
                count = await transfer.Stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            }
            if (total != asset.Bytes || !asset.Sha256.Equals(Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模型完整性校验失败。");
        }
    }
}
