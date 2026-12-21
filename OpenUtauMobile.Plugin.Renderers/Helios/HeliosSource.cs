using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Classic.Helios;

/// <summary>原音的只读频谱、清浊置信度、噪声和微音高。</summary>

internal sealed class HeliosSource {
    public const int Rate = 44100, Hop = 128, Fft = 2048, Bins = 128;
    public const double StepMs = Hop * 1000.0 / Rate;
    public const float Silence = -20.723267f;
    public readonly float[] Waveform, Noise;
    public readonly float[][] LogMel, HarmonicFraction;
    public readonly float[] Voiced, NoiseShare, MicroCents, Level, Rd;
    public double DurationMs => Waveform.Length * 1000.0 / Rate;
    public long Bytes => 8L * Waveform.Length + (8L * Bins + 96) * LogMel.Length;

    static readonly double[] window = HeliosMobile.HannWindow(Fft);
    static readonly float[][] basis = HeliosMobile.MelFilters();
    static readonly (int lo, int hi)[] bands = [.. basis.Select(row =>
        (Array.FindIndex(row, v => v > 0), 1 + Array.FindLastIndex(row, v => v > 0)))];

    /// <summary>以声码器的采样率读取单声道原音。</summary>
    public static float[] ReadWave(string path) {
        using var input = Wave.OpenFile(path) ?? throw new InvalidDataException($"Helios: cannot open {path}");
        var data = Wave.GetMonoSamples(input);
        if (data.Length == 0 || Array.Exists(data, sample => !float.IsFinite(sample))) {
            throw new InvalidDataException($"Helios: invalid or empty recording {path}");
        }
        return data;
    }

    public static HeliosSource Load(string path, CancellationToken token) {
        var samples = ReadWave(path);
        token.ThrowIfCancellationRequested();
        var harmonic = HeliosSeparation.Get(path, samples, token);
        token.ThrowIfCancellationRequested();
        var cfg = Worldline.InitAnalysisConfig(Rate, 256, Fft);
        double[] f0;
        try {
            f0 = samples.Length < Fft ? [] : Worldline.SourceF0(path, samples, cfg) ?? [];
        } catch (Exception e) when (e is IOException or InvalidDataException or IndexOutOfRangeException) {
            Log.Warning(e, "Helios: unable to use source pitch for {Path}, estimating from audio", path);
            f0 = Worldline.F0(samples, Rate, cfg.frame_ms, 2) ?? [];
        }
        return new HeliosSource(samples, harmonic, f0, cfg.frame_ms, token);
    }

    internal HeliosSource(float[] wave, float[] harmonic, double[] f0, double f0StepMs,
            CancellationToken token = default) {
        if (wave.Length == 0 || wave.Length != harmonic.Length || f0StepMs <= 0) {
            throw new ArgumentException("Invalid Helios source dimensions.");
        }
        Waveform = wave;
        Noise = new float[wave.Length];
        for (int i = 0; i < wave.Length; i++) {
            Noise[i] = wave[i] - harmonic[i];
        }
        int count = Math.Max(1, wave.Length / Hop);
        LogMel = new float[count][];
        HarmonicFraction = new float[count][];
        Level = new float[count];
        Voiced = new float[count];
        NoiseShare = new float[count];
        MicroCents = new float[count];
        Rd = new float[count];
        var rdRaw = new double[count];
        var rdValid = new bool[count];
        Span<double> peaks = stackalloc double[80];
        var residual = PitchResidual(f0, f0StepMs);

        var dft = new HeliosFft(Fft);
        var time = new double[Fft];
        var periodic = new double[Fft];
        var spectrum = new Complex[Fft / 2 + 1];
        var h = new Complex[spectrum.Length];
        var mag = new double[spectrum.Length];
        var hmag = new double[spectrum.Length];
        var nmag = new double[spectrum.Length];
        for (int m = 0; m < count; m++) {
            if ((m & 15) == 0) token.ThrowIfCancellationRequested();
            int center = m * Hop + Hop / 2;
            double h2 = 0, n2 = 0, power = 0;
            for (int i = 0; i < Fft; i++) {
                int s = HeliosMobile.ReflectIndex(center + i - Fft / 2, wave.Length);
                time[i] = wave[s] * window[i];
                periodic[i] = harmonic[s] * window[i];
                if (Math.Abs(i - Fft / 2) < Hop * 2) {
                    h2 += harmonic[s] * harmonic[s];
                    n2 += Noise[s] * Noise[s];
                    power += wave[s] * wave[s];
                }
            }
            dft.Forward(time, spectrum);
            dft.Forward(periodic, h);
            for (int k = 0; k < mag.Length; k++) {
                mag[k] = spectrum[k].Magnitude;
                hmag[k] = h[k].Magnitude;
                nmag[k] = (spectrum[k] - h[k]).Magnitude;
            }
            var mel = LogMel[m] = new float[Bins];
            var fraction = HarmonicFraction[m] = new float[Bins];
            for (int b = 0; b < Bins; b++) {
                var (lo, hi) = bands[b];
                var weights = basis[b];
                double a = 0, p = 0, n = 0;
                for (int k = lo; k < hi; k++) {
                    a += mag[k] * weights[k];
                    p += hmag[k] * weights[k];
                    n += nmag[k] * weights[k];
                }
                mel[b] = (float)Math.Log(Math.Max(1e-9, a));
                fraction[b] = (float)(p * p / (p * p + n * n + 1e-18));
            }
            Level[m] = (float)Math.Sqrt(power / (4 * Hop - 1));
            NoiseShare[m] = (float)(n2 / (h2 + n2 + 1e-16));
            double index = (m + 0.5) * StepMs / f0StepMs;
            int j = Math.Min(f0.Length - 1, (int)Math.Round(index));
            bool pitched = j >= 0 && ValidPitch(f0[j]);
            double confidence = h2 / (h2 + n2 + 1e-16);
            Voiced[m] = (float)(Math.Clamp(Level[m] / 0.002, 0, 1) *
                Math.Clamp((confidence - 0.08) / 0.68, 0, 1) * (pitched ? 1 : 0.72));
            if (pitched) MicroCents[m] = (float)(Sample(residual, index) * Voiced[m]);
            if (pitched && Voiced[m] > 0.50 && m % 3 == 0) {
                int harmonics = Math.Min(peaks.Length, (int)(GlottalRd.MaxFitHz / f0[j]));
                double fundamental = f0[j] * Fft / Rate;
                for (int k = 1; k <= harmonics; k++) {
                    int lo = (int)Math.Floor((k - 0.27) * fundamental);
                    int hi = (int)Math.Ceiling((k + 0.27) * fundamental);
                    double peak = 0;
                    for (int b = lo; b <= hi; b++) peak = Math.Max(peak, hmag[b]);
                    peaks[k - 1] = peak;
                }
                if (harmonics > 2 && peaks[0] > 0.005) {
                    rdRaw[m] = GlottalRd.Fit(peaks[..harmonics], f0[j]);
                    rdValid[m] = double.IsFinite(rdRaw[m]);
                }
            }
        }
        // 每隔三帧拟合一次声门形状，限制共振峰对极端估计值的干扰。
        var smoothed = GlottalRd.Smooth(rdRaw, rdValid, 9);
        for (int m = 0; m < count; m++) {
            Rd[m] = (float)Math.Clamp(smoothed[m], 0.55, 2.2);
        }
    }

    static bool ValidPitch(double value) => value is >= 45 and <= 1800;

    internal static float[] PitchResidual(double[] hz, double stepMs) {
        var result = new float[hz.Length];
        int radius = Math.Clamp((int)Math.Round(42 / stepMs), 2, 64);
        for (int i = 1; i < hz.Length - 1; i++) {
            if (!ValidPitch(hz[i]) || !ValidPitch(hz[i - 1]) || !ValidPitch(hz[i + 1])) continue;
            double sum = 0, weight = 0;
            for (int j = Math.Max(0, i - radius); j <= Math.Min(hz.Length - 1, i + radius); j++) {
                if (!ValidPitch(hz[j])) continue;
                double cents = 1200 * Math.Log2(hz[j] / hz[i]);
                if (Math.Abs(cents) > 90) continue;
                int w = radius + 1 - Math.Abs(i - j);
                sum += cents * w;
                weight += w;
            }
            if (weight < (radius + 1) * (radius + 1) * 0.55) continue;
            double left = 1200 * Math.Log2(hz[i - 1] / hz[i]);
            double right = 1200 * Math.Log2(hz[i + 1] / hz[i]);
            if (Math.Abs(left) > 45 || Math.Abs(right) > 45) continue;
            result[i] = (float)Math.Clamp((left + right) * 0.25 - sum / weight, -18, 18);
        }
        return result;
    }

    /// <summary>线性插值。录音边界之外用相邻端点。</summary>
    public static float Sample(float[] values, double index) {
        if (values.Length == 0) return 0;
        index = Math.Clamp(index, 0, values.Length - 1);
        int i = (int)index;
        return i == values.Length - 1 ? values[i] :
            values[i] + (values[i + 1] - values[i]) * (float)(index - i);
    }
}
