using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using K4os.Hash.xxHash;
using NAudio.Wave;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Classic.Helios;

/// <summary>按录音和模型版本复用分析结果，限制并发与内存占用。</summary>

internal static class HeliosCache {
    readonly record struct Key(string FileName, long Bytes, long Modified, long FrqModified) {
        public static Key For(string path) {
            var info = new FileInfo(path);
            return new Key(path, info.Length, info.LastWriteTimeUtc.Ticks,
                File.GetLastWriteTimeUtc(VoicebankFiles.GetFrqFile(path)).Ticks);
        }
    }

    static readonly long Limit = (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 36 : 128) * 1024 * 1024L;
    static readonly Dictionary<Key, LinkedListNode<(Key key, HeliosSource source)>> index = new();
    static readonly LinkedList<(Key key, HeliosSource source)> lru = new();
    static readonly object[] gates = [.. Enumerable.Range(0, 32).Select(_ => new object())];
    static long bytes;

    /// <summary>同文件请求串行计算，其他轨道共享只读分析结果。</summary>
    public static HeliosSource Source(string path, CancellationToken token) {
        var key = Key.For(path);
        lock (gates[key.GetHashCode() & 31]) {
            token.ThrowIfCancellationRequested();
            lock (lru) {
                if (index.TryGetValue(key, out var node)) {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    return node.Value.source;
                }
            }
            var fresh = HeliosSource.Load(path, token);
            if (fresh.Bytes > Limit) return fresh;
            lock (lru) {
                while (bytes + fresh.Bytes > Limit && lru.Last != null) {
                    var entry = lru.Last.Value;
                    lru.RemoveLast();
                    index.Remove(entry.key);
                    bytes -= entry.source.Bytes;
                }
                index[key] = lru.AddFirst((key, fresh));
                bytes += fresh.Bytes;
            }
            return fresh;
        }
    }

    public static string PhrasePath(ulong hash, IReadOnlyList<HeliosUnit> units) {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(hash);
        writer.Write(typeof(HeliosRenderer).Module.ModuleVersionId.ToByteArray());
        foreach (var unit in units) {
            var key = Key.For(unit.Path);
            writer.Write(key.FileName);
            writer.Write(key.Bytes);
            writer.Write(key.Modified);
            writer.Write(key.FrqModified);
            writer.Write(unit.Position);
            writer.Write(unit.Offset);
            writer.Write(unit.Cutoff);
            writer.Write(unit.Fixed);
            writer.Write(unit.Speed);
            writer.Write(unit.Skip);
            writer.Write(unit.HasModPlus);
        }
        foreach (string id in new[] { HeliosVocoder.PackageId, Hnsep.PackageId }) {
            string? dir = PackageManager.Inst.GetInstalledPath(id);
            if (dir == null) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.onnx").OrderBy(s => s, StringComparer.Ordinal)) {
                writer.Write(file);
                writer.Write(File.GetLastWriteTimeUtc(file).Ticks);
            }
        }
        return Path.Combine(PathManager.Inst.CachePath,
            $"helios-{HeliosRenderer.Version}-{XXH64.DigestOf(data.ToArray()):x16}.wav");
    }

    public static float[]? Read(string path, int count) {
        lock (Renderers.GetCacheLock(path)) {
            if (!File.Exists(path)) return null;
            try {
                using var file = new WaveFileReader(path);
                if (file.SampleCount != count || file.WaveFormat.SampleRate != HeliosSource.Rate ||
                        file.WaveFormat.Channels != 1) return null;
                var samples = Wave.GetMonoSamples(file);
                return samples.Length == count && Array.TrueForAll(samples, float.IsFinite) ? samples : null;
            } catch (Exception e) {
                Log.Warning(e, "Helios: rebuilding unreadable cache {Path}", path);
                return null;
            }
        }
    }

    public static void Write(string path, float[] samples, CancellationToken token) {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var writer = new WaveFileWriter(temp, WaveFormat.CreateIeeeFloatWaveFormat(HeliosSource.Rate, 1))) {
                writer.WriteSamples(samples, 0, samples.Length);
            }
            lock (Renderers.GetCacheLock(path)) {
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warning(e, "Helios: failed to cache {Path}", path);
        } finally {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
