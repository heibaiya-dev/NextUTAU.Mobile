using System;
using System.Numerics;
using OpenUtau.Core.Render;
using static OpenUtau.Classic.Helios.HeliosSource;

namespace OpenUtau.Classic.Helios;

/// <summary>音素时长和包络。固定区、稳定元音、收尾独立映射。</summary>

internal sealed record HeliosUnit(string Path, double Position, Vector2[] Envelope, double Offset,
        double Fixed, double Cutoff, double Speed, double Skip, bool Direct, bool HasModPlus) {
    public double Begin => Position + Envelope[0].X;
    public double End => Position + Envelope[^1].X;
    public double Required => Math.Max(0, End - Begin + Skip);

    public static HeliosUnit FromPhone(RenderPhone p, double startMs) {
        double stretch = Math.Pow(2, 1 - p.velocity);
        double pull = Math.Clamp(p.leadingMs / stretch - p.oto.Preutter, 0, Math.Max(0, p.oto.Offset));
        double skip = (p.oto.Preutter + pull) * stretch - p.leadingMs;
        return new HeliosUnit(p.oto.File, p.positionMs - startMs, p.envelope,
            p.oto.Offset - pull, p.oto.Consonant + pull,
            p.oto.Cutoff < 0 ? p.oto.Cutoff - pull : p.oto.Cutoff,
            stretch, skip, p.direct, p.drivenExpressions?.GetValueOrDefault("mod+") > 0);
    }

    public double Gain(double ms) {
        double t = ms - Position;
        if (t < Envelope[0].X || t >= Envelope[^1].X) return 0;
        for (int j = 1; j < Envelope.Length; j++) {
            var a = Envelope[j - 1];
            var b = Envelope[j];
            if (t < b.X && b.X > a.X) {
                return Math.Max(0, a.Y + (b.Y - a.Y) * (t - a.X) / (b.X - a.X)) * 0.01;
            }
        }
        return 0;
    }
}

/// <summary>保持时间单调，避免延长辅音或重复收声。</summary>
internal sealed class HeliosTiming {
    public readonly double Start, End, SustainStart, SustainEnd, ActiveMs;
    readonly double fixedEnd, stretch, a, b, fixedMs, afterScale;
    public bool HasSustain => SustainEnd > SustainStart;

    public HeliosTiming(HeliosSource source, HeliosUnit unit) {
        Start = Math.Clamp(unit.Offset, 0, source.DurationMs);
        End = Math.Min(source.DurationMs, unit.Cutoff < 0 ?
            unit.Offset - unit.Cutoff : source.DurationMs - unit.Cutoff);
        if (End <= Start) throw new CutOffBeforeOffsetError();
        fixedEnd = Math.Clamp(unit.Offset + unit.Fixed, Start, End);
        stretch = unit.Speed;
        fixedMs = (fixedEnd - Start) * stretch;
        double desired = Math.Max(0, unit.Required - fixedMs);
        double length = End - fixedEnd;
        (SustainStart, SustainEnd) = FindNucleus(source, fixedEnd, End);
        if (!HasSustain) {
            ActiveMs = Math.Min(unit.Required, fixedMs + length);
            a = b = fixedMs;
            afterScale = 1;
            return;
        }
        ActiveMs = unit.Required;
        double head = SustainStart - fixedEnd;
        double tail = End - SustainEnd;
        afterScale = Math.Min(1, desired * 0.72 / Math.Max(1e-6, head + tail));
        a = fixedMs + head * afterScale;
        b = Math.Max(a, ActiveMs - tail * afterScale);
    }

    /// <summary>从音素局部输出毫秒映射到录音中的绝对毫秒。</summary>
    public double SourceMs(double localMs) {
        double t = Math.Clamp(localMs, 0, ActiveMs);
        if (t <= fixedMs) return Math.Min(End, Start + t / stretch);
        if (!HasSustain) return Math.Min(End, fixedEnd + t - fixedMs);
        if (t < a) return fixedEnd + (t - fixedMs) / afterScale;
        if (t >= b) return End - (ActiveMs - t) / Math.Max(1e-9, afterScale);
        return SustainStart + (SustainEnd - SustainStart) * (t - a) / (b - a);
    }

    static (double, double) FindNucleus(HeliosSource src, double lo, double hi) {
        if (hi - lo < StepMs) return (lo, lo);
        int first = Math.Clamp((int)Math.Ceiling(lo / StepMs - 0.5), 0, src.Level.Length - 1);
        int end = Math.Clamp((int)Math.Ceiling(hi / StepMs - 0.5), first + 1, src.Level.Length);
        float peak = 0;
        for (int i = first; i < end; i++) peak = Math.Max(peak, src.Level[i]);
        if (peak < 1e-5f) return (lo, lo);

        double room = hi - lo;
        double left = lo + Math.Min(24, 0.10 * room);
        double right = hi - Math.Min(55, 0.21 * room);
        double sum = 0, best = 0;
        int run = first, start = first, last = first, voiceStart = -1, voiceEnd = -1;
        for (int i = first; i < end; i++) {
            double t = (i + 0.5) * StepMs;
            bool voiced = src.Voiced[i] > 0.30 && src.Level[i] > peak * 0.09;
            if (voiced) {
                if (voiceStart < 0) voiceStart = i;
                voiceEnd = i;
            }
            if (t < left || t >= right || !voiced) {
                sum = 0;
                run = i + 1;
                continue;
            }
            int prev = Math.Max(first, i - 2);
            double flux = 0;
            for (int k = 0; k < Bins; k++) {
                flux += Math.Abs(Math.Max(-10, src.LogMel[i][k]) - Math.Max(-10, src.LogMel[prev][k]));
            }
            double levelChange = Math.Abs(Math.Log((src.Level[i] + 1e-7) / (src.Level[prev] + 1e-7)));
            sum += src.Voiced[i] - 1.65 * flux / Bins - 1.2 * levelChange;
            if (sum > best) {
                best = sum;
                start = run;
                last = i;
            } else if (sum < 0) {
                sum = 0;
                run = i + 1;
            }
        }
        if (voiceStart < 0) return (lo, lo);
        if (best <= 0 || last - start < 3) {
            int longest = 0, count = 0;
            for (int i = voiceStart; i <= voiceEnd; i++) {
                count = src.Voiced[i] > 0.30 && src.Level[i] > peak * 0.09 ? count + 1 : 0;
                if (count > longest) {
                    longest = count;
                    start = i - count + 1;
                    last = i;
                }
            }
            if (longest < 3) return (lo, lo);
            start += longest / 4;
            last -= longest / 4;
            left = lo;
            right = hi;
        }
        return (Math.Max(left, start * StepMs), Math.Min(right, (last + 1) * StepMs));
    }
}
