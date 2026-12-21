using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using K4os.Hash.xxHash;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Classic.Helios;

/// <summary>在应用缓存内复用谐波，按块处理长录音。</summary>

internal static class HeliosSeparation {
    const int Magic = 0x484E5331;
    static readonly SemaphoreSlim slots = new(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 1 : 2);

    public static float[] Get(string source, float[] samples, CancellationToken token) {
        var metadata = new FileInfo(source);
        string model = PackageManager.Inst.GetInstalledPath(Hnsep.PackageId)
            ?? throw new MissingPackageException(Hnsep.PackageId);
        string key = $"{source}|{metadata.LastWriteTimeUtc.Ticks}|{metadata.Length}|" +
            $"{File.GetLastWriteTimeUtc(Path.Combine(model, "model.onnx")).Ticks}";
        ulong hash = XXH64.DigestOf(System.Text.Encoding.UTF8.GetBytes(key));
        string path = Path.Combine(PathManager.Inst.CachePath, $"hel-hn1-{hash:x16}.bin");
        var hit = Read(path, samples.Length);
        if (hit != null) return hit;
        slots.Wait(token);
        float[] harmonic;
        try {
            var separator = Hnsep.Instance;
            if (separator.SampleRate != HeliosSource.Rate) {
                throw new InvalidDataException("Helios: expected a 44100 Hz HNSEP model.");
            }
            int chunk = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 128 : 512;
            harmonic = Split(samples, separator.Harmonic, chunk * 512, token);
        } finally {
            slots.Release();
        }
        token.ThrowIfCancellationRequested();
        Write(path, harmonic);
        return harmonic;
    }

    internal static float[] Split(float[] x, Func<float[], float[]> separate, int size, CancellationToken token) {
        const int context = 32 * 512, fade = 8 * 512;
        if (x.Length <= size + context) return separate(x);
        var result = new float[x.Length];
        for (int s = 0; s < x.Length; s += size) {
            token.ThrowIfCancellationRequested();
            int left = Math.Max(0, s - context);
            int right = Math.Min(x.Length, s + size + context);
            var piece = separate(x[left..right]);
            int begin = Math.Max(0, s - fade / 2);
            int end = Math.Min(x.Length, s + size + fade / 2);
            for (int i = begin; i < end; i++) {
                float a = s == 0 ? 1 : Math.Min(1, (i - begin) / (float)fade);
                result[i] = result[i] * (1 - a) + piece[i - left] * a;
            }
        }
        return result;
    }

    static float[]? Read(string path, int n) {
        if (!File.Exists(path)) return null;
        try {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.BaseStream.Length != 12L + 4L * n || reader.ReadInt32() != Magic) return null;
            ulong checksum = reader.ReadUInt64();
            var samples = new float[n];
            Span<byte> bytes = MemoryMarshal.AsBytes(samples.AsSpan());
            reader.BaseStream.ReadExactly(bytes);
            return checksum == XXH64.DigestOf(bytes) ? samples : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warning(e, "Helios: cannot read separation cache");
            return null;
        }
    }

    static void Write(string path, float[] harmonic) {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var writer = new BinaryWriter(File.Create(temp))) {
                Span<byte> data = MemoryMarshal.AsBytes(harmonic.AsSpan());
                writer.Write(Magic);
                writer.Write(XXH64.DigestOf(data));
                writer.Write(data);
            }
            File.Move(temp, path, true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warning(e, "Helios: cannot store separation cache");
        } finally {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
