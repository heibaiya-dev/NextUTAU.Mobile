using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtau.Core {
    public sealed class ModelAssetMissingException(string assetPath) : IOException($"需要下载模型 {ModelCatalog.Get(assetPath).Name}。") {
        public string AssetPath { get; } = assetPath;
    }

    /// <summary>Shared by the welcome guide, interactive commands and synchronous phonemizers.</summary>
    public static class ModelAssets {
        static readonly ModelStore store = new(PathManager.Inst.DependencyPath,
            new HttpClient(new SocketsHttpHandler { UseCookies = false, MaxResponseDrainSize = 0 }) {
                Timeout = Timeout.InfiniteTimeSpan,
            }, AppContext.BaseDirectory);

        public static event Action<string>? Requested;
        public static event Action<string>? Installed;
        public static bool TryGetPath(string path, out string fullPath) => store.TryFind(ModelCatalog.Get(path), out fullPath);
        public static bool IsReady(string id) => TryGetPath(id, out _);
        public static string GetPath(string path) {
            if (TryGetPath(path, out var file)) return file;
            // Never block the UI or phonemizer thread. The desktop coalesces these requests
            // and schedules a fresh phonemization after the download completes.
            Requested?.Invoke(path);
            throw new ModelAssetMissingException(path);
        }

        public static byte[] ReadBytes(string path) => File.ReadAllBytes(GetPath(path));

        public static async Task<string> EnsureAsync(string path, IProgress<double>? progress = null,
                CancellationToken token = default) {
            var asset = ModelCatalog.Get(path);
            var (file, installed) = await store.EnsureAsync(asset, progress, token).ConfigureAwait(false);
            if (installed) Installed?.Invoke(path);
            return file;
        }
    }

    internal sealed class ModelStore(string root, HttpClient http, string? appDirectory = null) {
        readonly ModelDownloader downloader = new(http);
        readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
        readonly ConcurrentDictionary<string, (long Length, DateTime Modified)> verified = new();

        public bool TryFind(ModelResource asset, out string path) {
            path = Path.Combine(root, asset.LocalPath);
            if (asset.IsPackage) {
                if (appDirectory != null && asset.Id == "game" && GameGgmlBackend.IsInstalled()
                    && GameBackendFactory.ResolveChoice() == GameBackendFactory.GgmlValue) {
                    try {
                        GameGgmlBackend.LoadConfig();
                        path = Path.Combine(root, "game-ggml-medium");
                        return true;
                    } catch (Exception) { return false; }
                }
                if (appDirectory != null && asset.Id == "rmvpe") {
                    string modelPath = RmvpeTranscriber.GetModelPath();
                    if (NonEmpty(modelPath)) {
                        path = Path.GetDirectoryName(modelPath)!;
                        return true;
                    }
                }
                return PackageReady(asset.Id, path);
            }
            if (appDirectory != null && asset.Id != ModelCatalog.Separation) {
                // Test hosts can stage the pinned, local source fixtures outside the binaries.
                var fixture = Path.Combine(appDirectory, "ModelFixtures", asset.Id);
                if (File.Exists(fixture) && ValidFile(asset, fixture)) { path = fixture; return true; }
            }
            return ValidFile(asset, path);
        }

        bool ValidFile(ModelResource asset, string path) {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != asset.Bytes) return false;
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (verified.TryGetValue(path, out var previous) && previous == stamp) return true;
            try {
                using var stream = File.OpenRead(path);
                if (!asset.Sha256.Equals(Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase)) return false;
                verified[path] = stamp;
                return true;
            } catch (IOException) { return false; }
        }

        static bool NonEmpty(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

        internal static bool PackageReady(string id, string directory) {
            if (!Directory.Exists(directory)) return false;
            bool Present(string file) => !string.IsNullOrWhiteSpace(file) && NonEmpty(Path.Combine(directory, file));
            T Config<T>(string name) => Yaml.DefaultDeserializer.Deserialize<T>(File.ReadAllText(Path.Combine(directory, name)));
            try {
                switch (id) {
                    case "rmvpe": return Present("rmvpe.onnx");
                    case "game":
                        return GameOnnxBackend.IsInstalled(directory) && Game.LoadConfig(directory).SampleRate > 0 &&
                            new[] { "encoder.onnx", "estimator.onnx", "segmenter.onnx", "bd2dur.onnx" }.All(Present);
                    case "some": return Present("some.yaml") && Present(Config<SomeConfig>("some.yaml").model);
                    case Hnsep.PackageId: return Present("hnsep.yaml") && Present(Config<HnsepConfig>("hnsep.yaml").model);
                    case HifiVocoder.PackageId: return Present("vocoder.yaml") && Present(Config<DsVocoderConfig>("vocoder.yaml").model);
                    case ModelCatalog.Rhythmizer:
                        if (!Present("vocoder.yaml")) return false;
                        var rhythm = Config<DsRhythmizerConfig>("vocoder.yaml");
                        return Present(rhythm.model) && Present(rhythm.phonemes);
                    default: return false;
                }
            } catch (Exception ex) {
                Log.Debug(ex, "Incomplete model package {Id}", id);
                return false;
            }
        }

        public async Task<(string Path, bool Installed)> EnsureAsync(ModelResource asset, IProgress<double>? progress,
                CancellationToken token) {
            var gate = gates.GetOrAdd(asset.Id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try {
                if (TryFind(asset, out var path)) { progress?.Report(1); return (path, false); }
                var destination = Path.Combine(root, asset.LocalPath);
                var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
                string temp = Path.Combine(parent, $".download-{Guid.NewGuid():N}");
                try {
                    await downloader.FetchAsync(asset, temp, progress, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (asset.IsPackage) {
                        await Extract(asset, temp, destination, token).ConfigureAwait(false);
                    } else {
                        File.Move(temp, destination, true);
                        verified[destination] = (asset.Bytes, File.GetLastWriteTimeUtc(destination));
                    }
                    progress?.Report(1);
                    return (destination, true);
                } finally {
                    if (File.Exists(temp)) File.Delete(temp);
                }
            } finally { gate.Release(); }
        }

        // Expand large oudep archives on disk. Existing files are only touched after the
        // complete package has been validated. Keep unrelated user files during repairs.
        static async Task Extract(ModelResource asset, string archivePath, string destination, CancellationToken token) {
            string stage = archivePath + ".install";
            Directory.CreateDirectory(stage);
            try {
                using var archive = ZipFile.OpenRead(archivePath);
                foreach (var entry in archive.Entries) {
                    token.ThrowIfCancellationRequested();
                    if (entry.Name.Length == 0) continue;
                    // All supported pinned model packages contain only top-level data files.
                    if (entry.FullName != entry.Name || entry.Name.Contains('\\') || entry.Name.Contains(':') || entry.Name is "." or "..")
                        throw new InvalidDataException("模型资源包内的路径无效。");
                    using var input = entry.Open();
                    await using var output = new FileStream(Path.Combine(stage, entry.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                }
                if (!PackageReady(asset.Id, stage)) throw new InvalidDataException($"{asset.Name} 缺少必要的模型文件。");
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(destination)) {
                    Directory.Move(stage, destination);
                } else {
                    foreach (var file in Directory.GetFiles(stage)) File.Move(file, Path.Combine(destination, Path.GetFileName(file)), true);
                }
            } finally {
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
        }
    }
}
