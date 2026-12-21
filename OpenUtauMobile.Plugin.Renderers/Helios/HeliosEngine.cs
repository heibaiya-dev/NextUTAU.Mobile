using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Render;
using static OpenUtau.Classic.Helios.HeliosSource;

namespace OpenUtau.Classic.Helios;

/// <summary>每次渲染独享乐句状态，合并神经合成声和原音清辅音。</summary>

internal sealed class HeliosEngine {
    public const int OutputHop = 512, Context = 6;
    public const double FrameMs = OutputHop * 1000.0 / Rate;
    const double SamplesPerMs = Rate / 1000.0;
    readonly HeliosControls[] controls;
    readonly HeliosSpectrum spectrum;
    readonly float[] gain, dry;
    readonly CancellationToken token;

    public static int FrameCount(int samples) => (samples + OutputHop - 1) / OutputHop;

    public HeliosEngine(int samples, HeliosControls[] controls, CancellationToken token = default) {
        if (FrameCount(samples) != controls.Length) throw new ArgumentException("Wrong Helios frame count.");
        this.controls = controls;
        this.token = token;
        spectrum = new HeliosSpectrum(controls);
        gain = new float[samples];
        dry = new float[samples];
    }

    /// <summary>逐音素填入同一时间轴，最后统一运行声码器。</summary>
    public float[] Render(IReadOnlyList<HeliosUnit> units, Func<string, HeliosSource> load,
            Func<float[][], double[], float[]> synthesize) {
        for (int p = 0; p < units.Count; p++) {
            token.ThrowIfCancellationRequested();
            var unit = units[p];
            if (unit.End <= unit.Begin) continue;
            if (unit.Direct) {
                AddDirect(unit);
                continue;
            }
            var source = load(unit.Path);
            var map = new HeliosTiming(source, unit);
            AddFeatures(unit, source, map, p);
            AddEnvelope(unit, source, map);
        }
        token.ThrowIfCancellationRequested();
        if (gain.Any(v => v > 0)) {
            var (mel, f0) = spectrum.Finish();
            var padded = new float[mel.Length + 2 * Context][];
            var pitches = new double[padded.Length];
            for (int i = 0; i < padded.Length; i++) {
                int j = Math.Clamp(i - Context, 0, mel.Length - 1);
                padded[i] = mel[j];
                pitches[i] = f0[j];
            }
            token.ThrowIfCancellationRequested();
            int maxFrames = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 384 : 1536;
            var voice = VocoderBlocks(padded, pitches, synthesize, maxFrames, token);
            token.ThrowIfCancellationRequested();
            int head = Context * OutputHop;
            if (voice.Length < head + dry.Length) {
                throw new InvalidDataException("Helios: vocoder returned a truncated phrase.");
            }
            if (controls.Any(c => c.Growl > 0)) {
                float[] growl = [.. controls.Select(c => (float)Math.Clamp(c.Growl * 0.01, 0, 1))];
                voice = HeliosMobile.Growl(voice, Rate, 80,
                    s => Sample(growl, (s - head) / (double)OutputHop - 0.5));
            }
            for (int i = 0; i < dry.Length; i++) dry[i] += voice[head + i] * gain[i];
        }
        float peak = 0;
        foreach (float x in dry) {
            if (!float.IsFinite(x)) throw new InvalidDataException("Helios: invalid waveform.");
            peak = Math.Max(peak, Math.Abs(x));
        }
        if (peak > 0.98f) {
            float trim = 0.98f / peak;
            for (int i = 0; i < dry.Length; i++) dry[i] *= trim;
        }
        return dry;
    }

    /// <summary>超长乐句在低能量区切块，重叠处校正相位，不改变总长度。</summary>
    internal static float[] VocoderBlocks(float[][] mel, double[] pitches,
            Func<float[][], double[], float[]> synthesize, int maximum, CancellationToken token) {
        if (mel.Length <= maximum) return synthesize(mel, pitches);
        const int margin = 12, half = OutputHop * 2;
        var output = new float[checked(mel.Length * OutputHop)];
        int start = 0;
        while (start < mel.Length) {
            token.ThrowIfCancellationRequested();
            int end = mel.Length;
            if (end - start > maximum) {
                double best = double.PositiveInfinity;
                for (int j = start + maximum * 3 / 4; j <= start + maximum; j++) {
                    double energy = 0;
                    foreach (float log in mel[j]) energy += Math.Exp(2 * log);
                    if (energy <= best) {
                        best = energy;
                        end = j;
                    }
                }
            }
            int left = Math.Max(0, start - margin), right = Math.Min(mel.Length, end + margin);
            var part = synthesize(mel[left..right], pitches[left..right]);
            if (part.Length < (right - left) * OutputHop) {
                throw new InvalidDataException("Helios: incomplete vocoder block.");
            }
            int join = start * OutputHop, offset = left * OutputHop;
            int first = start == 0 ? 0 : join - half;
            int last = Math.Min(output.Length, end * OutputHop + half);
            int lag = start == 0 ? 0 : BestLag(output, part, join, offset, pitches[start]);
            for (int i = first; i < last; i++) {
                double w = start == 0 ? 1 : Math.Min(1, (i - first) / (2.0 * half));
                double shift = lag * Math.Clamp(1 - (i - join - half) / (4.0 * half), 0, 1);
                float next = Sample(part, i - offset + shift);
                output[i] += (float)((next - output[i]) * w);
            }
            start = end;
        }
        return output;
    }

    static int BestLag(float[] output, float[] part, int center, int offset, double hz) {
        int range = (int)Math.Clamp(Rate / (2 * Math.Max(hz, 45)), 8, OutputHop / 2);
        double score = 0.25;
        int lag = 0;
        for (int d = -range; d <= range; d++) {
            double aa = 0, bb = 0, ab = 0;
            for (int i = center - OutputHop; i < center + OutputHop; i += 2) {
                double a = output[i], b = part[i - offset + d];
                aa += a * a;
                bb += b * b;
                ab += a * b;
            }
            double quality = ab / Math.Sqrt(aa * bb + 1e-12) - 0.04 * Math.Abs(d) / range;
            if (quality > score) {
                score = quality;
                lag = d;
            }
        }
        return lag;
    }

    void AddFeatures(HeliosUnit unit, HeliosSource src, HeliosTiming map, int owner) {
        double start = unit.Begin + Math.Max(0, -unit.Skip);
        double end = Math.Min(unit.End, unit.Begin + map.ActiveMs - unit.Skip);
        int from = Math.Max(0, (int)Math.Floor(start / FrameMs));
        int to = Math.Min(controls.Length, (int)Math.Ceiling(end / FrameMs));
        for (int j = from; j < to; j++) {
            if ((j & 127) == 0) token.ThrowIfCancellationRequested();
            double left = Math.Max(j * FrameMs, start);
            double right = Math.Min((j + 1) * FrameMs, end);
            if (right <= left) continue;
            double t = (left + right) * 0.5;
            double weight = unit.Gain(t) * (right - left) / FrameMs;
            double sourceMs = map.SourceMs(t - unit.Begin + unit.Skip);
            spectrum.Add(j, owner, src, sourceMs, weight, unit.HasModPlus);
        }
    }

    /// <summary>清辅音采用原速噪声短帧，混回时同步衰减声码器输出。</summary>
    void AddEnvelope(HeliosUnit unit, HeliosSource src, HeliosTiming map) {
        int first = Math.Max(0, (int)Math.Ceiling(unit.Begin * SamplesPerMs));
        int stop = Math.Min(dry.Length, (int)Math.Ceiling(unit.End * SamplesPerMs));
        bool cutShort = map.ActiveMs < unit.Required - 0.01;
        const int grain = 256;
        double Anchor(int i) => map.SourceMs(i / SamplesPerMs - unit.Begin + unit.Skip) * SamplesPerMs;
        for (int s = first; s < stop; s += grain) {
            if ((s - first) % (grain * 32) == 0) token.ThrowIfCancellationRequested();
            double a = Anchor(s), b = Anchor(s + grain);
            for (int i = s; i < Math.Min(s + grain, stop); i++) {
                double t = i / SamplesPerMs;
                double local = t - unit.Begin + unit.Skip;
                if (local < 0 || local >= map.ActiveMs) continue;
                double env = unit.Gain(t);
                if (cutShort) env *= Math.Min(1, (map.ActiveMs - local) / 4);
                double x = map.SourceMs(local) / StepMs - 0.5;
                double noise = Sample(src.NoiseShare, x);
                double mask = Math.Clamp((noise - 0.50) / 0.45, 0, 1);
                mask = mask * mask * (3 - 2 * mask);
                if (mask > 0) {
                    double f = Math.Clamp((double)i / OutputHop - 0.5, 0, controls.Length - 1);
                    int j = (int)f;
                    double art = controls[j].Articulation;
                    if (j + 1 < controls.Length) art += (controls[j + 1].Articulation - art) * (f - j);
                    mask *= Math.Clamp(art * 0.01, 0, 1);
                }
                if (mask > 0) {
                    int delta = i - s;
                    double mix = 0.5 - 0.5 * Math.Cos(Math.PI * delta / grain);
                    double At(double pos) => pos < map.Start * SamplesPerMs || pos >= map.End * SamplesPerMs
                        ? 0 : Sample(src.Noise, pos);
                    double n = (1 - mix) * At(a + delta) + mix * At(b + delta - grain);
                    dry[i] += (float)(env * Math.Sqrt(mask) * n);
                }
                gain[i] += (float)(env * Math.Sqrt(1 - mask));
            }
        }
    }

    void AddDirect(HeliosUnit unit) {
        float[] wave = ReadWave(unit.Path);
        double end = unit.Cutoff < 0 ? unit.Offset - unit.Cutoff : wave.Length / SamplesPerMs - unit.Cutoff;
        int first = (int)Math.Round(unit.Begin * SamplesPerMs);
        int stop = Math.Min(dry.Length, (int)Math.Ceiling(unit.End * SamplesPerMs));
        int offset = (int)Math.Round(unit.Offset * SamplesPerMs);
        for (int i = Math.Max(first, 0); i < stop; i++) {
            int j = offset + i - first;
            if (j >= wave.Length || j >= end * SamplesPerMs) break;
            if (j >= 0) dry[i] += (float)(unit.Gain(i / SamplesPerMs) * wave[j]);
        }
    }
}
