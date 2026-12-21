using System.Numerics;
using FftFlat;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using OpenUtauMobile.Plugin.Renderers.HifiSampler;

namespace OpenUtau.Classic.Helios;

/// <summary>移动端仅依赖公开 API。复用同一组 Slaney 频带与本地模型目录。</summary>
internal static class HeliosMobile {
    public static float[][] MelFilters() {
        var filters = HifiSamplerDsp.GetMelFilterbank();
        float[][] result = new float[filters.GetLength(0)][];
        for (int i = 0; i < result.Length; i++) {
            var row = result[i] = new float[filters.GetLength(1)];
            for (int k = 0; k < row.Length; k++) row[k] = filters[i, k];
        }
        return result;
    }

    public static double[] HannWindow(int length) =>
        [.. Enumerable.Range(0, length).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / length))];

    public static int ReflectIndex(int index, int length) {
        if (length <= 1) return 0;
        int period = 2 * (length - 1);
        int j = Math.Abs(index % period);
        return j >= length ? period - j : j;
    }

    public static double HzToMel(double hertz) =>
        hertz < 1000 ? hertz * 0.015 : 15 + Math.Log(hertz / 1000) * 27 / Math.Log(6.4);

    public static double[] MelFrequencies(int n, double min, double max) {
        double lo = HzToMel(min), step = (HzToMel(max) - lo) / (n - 1);
        double[] result = new double[n];
        for (int i = 0; i < n; i++) {
            double mel = lo + step * i;
            result[i] = mel < 15 ? mel / 0.015 : 1000 * Math.Exp((mel - 15) * Math.Log(6.4) / 27);
        }
        return result;
    }

    public static double NoiseGain(double breath) =>
        1 + Math.Clamp(breath, -100, 100) * (breath > 0 ? 0.02 : 0.01);

    /// <summary>沿乐句的 GRWC 曲线控制怒音混合，保留清辅音的干声通路。</summary>
    public static float[] Growl(float[] input, int rate, double hz, Func<int, double> amount) {
        var modulated = HifiSamplerDsp.ApplyGrowl(input, 1f, (float)hz);
        for (int i = 0; i < input.Length; i++) {
            modulated[i] = input[i] + (float)amount(i) * (modulated[i] - input[i]);
        }
        return modulated;
    }
}

/// <summary>工作区按原音分配，避免每帧创建临时数组。</summary>
internal sealed class HeliosFft(int length) {
    readonly RealFourierTransform fft = new(length);
    readonly double[] buffer = new double[length + 2];
    public void Forward(ReadOnlySpan<double> samples, Span<Complex> output) {
        samples.CopyTo(buffer);
        fft.Forward(buffer).Slice(0, output.Length).CopyTo(output);
    }
}

/// <summary>移动端声码器会话，按已安装的模型包创建，失败后允许重新加载。</summary>
internal sealed class HeliosVocoder {
    public const string PackageId = "pc_nsf_hifigan_44.1k_hop512_128bin_2025.02";
    static readonly object gate = new();
    static HeliosVocoder? instance;
    readonly InferenceSession session;
    public readonly DsVocoderConfig Config;

    public static HeliosVocoder Instance {
        get {
            lock (gate) return instance ??= new HeliosVocoder();
        }
    }

    HeliosVocoder() {
        string folder = PackageManager.Inst.GetInstalledPath(PackageId)
            ?? throw new MissingPackageException(PackageId);
        Config = Yaml.DefaultDeserializer.Deserialize<DsVocoderConfig>(
            File.ReadAllText(Path.Combine(folder, "vocoder.yaml")));
        session = Onnx.getInferenceSession(Path.Combine(folder, Config.model));
    }

    /// <summary>形状为 [1, 时间, 128] 的对数 Mel 以及同一时间轴的连续基频。</summary>
    public float[] Synthesize(float[][] mel, double[] f0) {
        int n = mel.Length;
        var spectra = new DenseTensor<float>(new[] { 1, n, HeliosSource.Bins });
        var pitch = new DenseTensor<float>(new[] { 1, n });
        for (int i = 0; i < n; i++) {
            mel[i].AsSpan().CopyTo(spectra.Buffer.Span.Slice(i * HeliosSource.Bins, HeliosSource.Bins));
            pitch.Buffer.Span[i] = (float)f0[i];
        }
        NamedOnnxValue[] inputs = [
            NamedOnnxValue.CreateFromTensor("mel", spectra),
            NamedOnnxValue.CreateFromTensor("f0", pitch)
        ];
        lock (gate) {
            using var scope = Onnx.EnterDmlScope();
            using var result = session.Run(inputs);
            return [.. result.First().AsTensor<float>()];
        }
    }
}
