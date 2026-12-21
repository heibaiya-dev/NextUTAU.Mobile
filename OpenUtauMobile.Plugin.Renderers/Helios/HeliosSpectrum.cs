using System;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Analysis;
using static OpenUtau.Classic.Helios.HeliosSource;

namespace OpenUtau.Classic.Helios;

/// <summary>拼接各音素的功率谱，仅在连续有声区进行协同发音。</summary>

internal sealed class HeliosSpectrum {
    static readonly double[] centers = HeliosMobile.MelFrequencies(Bins + 2, 40, 16000);
    static readonly double minMel = HeliosMobile.HzToMel(40);
    static readonly double melScale = (Bins + 1) / (HeliosMobile.HzToMel(16000) - minMel);
    readonly HeliosControls[] controls;
    readonly double[] weights, voiced, micro, strongest;
    readonly int[] owners;
    readonly bool[] pitchLocked;
    readonly float[][] power;

    public HeliosSpectrum(HeliosControls[] controls) {
        this.controls = controls;
        int n = controls.Length;
        weights = new double[n];
        voiced = new double[n];
        micro = new double[n];
        strongest = new double[n];
        owners = new int[n];
        pitchLocked = new bool[n];
        power = new float[n][];
        for (int i = 0; i < n; i++) power[i] = new float[Bins];
    }

    /// <summary>写入一帧功率谱和周期性权重，表情在输出时间轴上采样。</summary>
    public void Add(int j, int owner, HeliosSource src, double sourceMs, double weight, bool modPlus) {
        if (weight <= 0) return;
        double x = Math.Clamp(sourceMs / StepMs - 0.5, 0, src.LogMel.Length - 1);
        int i = (int)x, next = Math.Min(i + 1, src.LogMel.Length - 1);
        double t = x - i;
        double v = Sample(src.Voiced, x);
        var c = controls[j];
        if (weight > strongest[j]) {
            strongest[j] = weight;
            owners[j] = owner;
        }
        weights[j] += weight;
        pitchLocked[j] |= modPlus;
        voiced[j] += v * weight;
        if (!modPlus) micro[j] += Sample(src.MicroCents, x) * weight;

        double f0 = ToHz(c.Pitch);
        double tension = Math.Clamp(c.Tension, -100, 100) * v;
        double rd = Sample(src.Rd, x);
        double[]? gains = Math.Abs(tension) < 0.01 ? null :
            GlottalRd.Gains(rd, GlottalRd.TenseRd(rd, tension), f0, (int)(16000 / f0) + 1);
        double harmonic = Math.Clamp(c.Voicing * 0.01, 0, 1);
        double noise = 1 + (HeliosMobile.NoiseGain(c.Breath) - 1) * v;
        double warp = Math.Pow(2, Math.Clamp(c.Gender * 0.01, -1, 1) * v);
        double open = Math.Clamp((c.Opening - 50) / 50, -1, 1) * v;
        var row = power[j];
        for (int b = 0; b < Bins; b++) {
            double hz = centers[b + 1];
            double bin = warp == 1 ? b :
                Math.Clamp((HeliosMobile.HzToMel(hz * warp) - minMel) * melScale - 1, 0, Bins - 1);
            double log = Interpolate(src.LogMel, i, next, bin, t);
            double share = Interpolate(src.HarmonicFraction, i, next, bin, t);
            double gain = gains == null ? 1 : Math.Clamp(GlottalRd.GainAt(gains, f0, hz), 0.30, 3.2);
            double periodic = harmonic * gain;
            if (open != 0) periodic *= Math.Exp(open * 0.40 * Math.Tanh(Math.Log(hz / 1000)));
            double level = Math.Exp(2 * log);
            row[b] += (float)(weight * level *
                (share * periodic * periodic + (1 - share) * noise * noise));
        }
    }

    static double Interpolate(float[][] data, int i, int next, double bin, double t) {
        double a = Sample(data[i], bin);
        return a + (Sample(data[next], bin) - a) * t;
    }

    static double ToHz(double cents) => 440 * Math.Pow(2, (Math.Clamp(cents, 0, 12700) - 6900) / 1200);

    public (float[][] mel, double[] f0) Finish() {
        int n = controls.Length;
        var f0 = new double[n];
        for (int i = 0; i < n; i++) {
            double inv = weights[i] > 0 ? 1 / weights[i] : 0;
            voiced[i] *= inv;
            double amount = Math.Clamp(controls[i].Natural * 0.01, 0, 1);
            f0[i] = ToHz(controls[i].Pitch + amount * micro[i] * inv);
            for (int b = 0; b < Bins; b++) {
                power[i][b] = (float)(0.5 * Math.Log(Math.Max(1e-18, power[i][b] * inv)));
            }
        }
        var joined = Coarticulate(power, owners, voiced, controls);
        HeliosNeural.Refine(joined, f0, owners, voiced, controls, pitchLocked);
        return (joined, f0);
    }

    internal static float[][] Coarticulate(float[][] mel, int[] owner, double[] voice, HeliosControls[] c) {
        var result = (float[][])mel.Clone();
        for (int i = 0; i < mel.Length; i++) {
            double strength = Math.Clamp(c[i].Legato * 0.01, 0, 1);
            if (strength == 0 || voice[i] < 0.35) continue;
            int radius = 1 + (int)Math.Round(3 * strength);
            double sum = 0;
            float[]? changes = null;
            for (int dir = -1; dir <= 1; dir += 2) {
                for (int d = 1; d <= radius; d++) {
                    int k = i + dir * d;
                    if (k < 0 || k >= mel.Length || voice[k] < 0.35) break;
                    if (owner[k] == owner[i]) continue;
                    double w = (radius + 1 - d) * Math.Min(voice[i], voice[k]);
                    changes ??= new float[mel[i].Length];
                    for (int b = 0; b < changes.Length; b++) {
                        changes[b] += (float)(w * Math.Clamp(mel[k][b] - mel[i][b], -2.4, 2.4));
                    }
                    sum += w;
                }
            }
            if (changes == null) continue;
            double step = 0.46 * strength / Math.Max(sum, radius * (radius + 1) * 0.5);
            for (int b = 0; b < changes.Length; b++) changes[b] = mel[i][b] + (float)step * changes[b];
            result[i] = changes;
        }
        return result;
    }
}
