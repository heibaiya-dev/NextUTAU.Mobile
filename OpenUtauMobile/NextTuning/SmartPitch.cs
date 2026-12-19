using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtauMobile.NextTuning;

/// <summary>沿用 NEXTUTAU 桌面版的范围、默认表现力、双颤音和音头衔接参数。</summary>
internal sealed record SmartPitchSettings(int Seed, int Expression = 24, int Vibrato1 = 36, int Vibrato2 = 48,
    int Transition = -2, bool PitchCorrection = true, bool ReplaceExisting = false);

/// <summary>从桌面版 Editing/SmartPitch 移植的离线算法。后台只读取快照，结果由界面线程提交。</summary>
internal sealed class SmartPitch
{
    private readonly record struct Note(int Start, int End, double Tone, bool Vibrato, bool Selected);

    private readonly SmartPitchSettings _settings;
    private readonly TimeAxis _timeAxis;
    private readonly Note[] _notes;
    private readonly UExpressionDescriptor _descriptor;
    private readonly UCurve? _snapshot;
    private readonly int _position, _duration, _min, _max, _baseline;

    internal static int NewSeed() => (int)Random.Shared.NextInt64((long)int.MaxValue + 1);

    /// <summary>只在 UI 线程取得快照，保留未选音符上下文以判断连音和重叠。</summary>
    internal SmartPitch(UProject project, UVoicePart part, IReadOnlyCollection<UNote> targets,
        UExpressionDescriptor descriptor, SmartPitchSettings settings)
    {
        if (settings.Expression is < 0 or > 100 || settings.Vibrato1 is < -100 or > 100 ||
            settings.Vibrato2 is < -100 or > 100 || settings.Transition is < -100 or > 100 || settings.Seed < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings));
        }
        _settings = settings;
        _position = part.position;
        _duration = part.Duration;
        _timeAxis = project.timeAxis.Clone();
        _descriptor = descriptor.Clone();
        _min = (int)Math.Ceiling(descriptor.min);
        _max = (int)Math.Floor(descriptor.max);
        _baseline = (int)descriptor.defaultValue;
        _snapshot = part.curves.Find(curve => curve.abbr == descriptor.abbr)?.Clone();
        if (_snapshot != null) _snapshot.descriptor = _descriptor;
        HashSet<UNote> selected = [.. targets];
        _notes = [.. part.notes.Select(n => new Note(n.position, n.End, n.AdjustedTone,
            n.vibrato is { length: > 0 }, selected.Contains(n)))];
    }

    /// <summary>后台生成 PITD，跳过过短、越界、重叠与用户选择保留的已有曲线。</summary>
    internal (UCurve? Curve, int Count) Generate(CancellationToken token, IProgress<int>? progress = null)
    {
        List<CurveShape> shapes = [];
        int previousEnd = -1, reported = -1;
        for (int i = 0; i < _notes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Note note = _notes[i];
            Note? previous = i > 0 ? _notes[i - 1] : null;
            Note? next = i + 1 < _notes.Length ? _notes[i + 1] : null;
            bool overlaps = previousEnd > note.Start || next?.Start < note.End;
            previousEnd = Math.Max(previousEnd, note.End);
            if (!note.Selected) continue;
            int percent = (int)(95L * i / _notes.Length);
            if (percent > reported) progress?.Report(reported = percent);
            int start = note.Start, end = note.End;
            if (overlaps || start < 0 || end > _duration || (long)end - start < 5) continue;
            bool authored = _snapshot != null && !_snapshot.IsEmptyBetween(start, end - 1, _baseline);
            if (authored && !_settings.ReplaceExisting) continue;
            IReadOnlyList<(int X, int Y)> points = DrawNote(note, previous, next, token);
            if (authored || points.Any(point => point.Y != _baseline))
            {
                shapes.Add(new CurveShape(start, end, points));
            }
        }
        token.ThrowIfCancellationRequested();
        UCurve? curve = shapes.Count == 0 ? null : TuningCurves.Overlay(_descriptor, _snapshot, shapes);
        token.ThrowIfCancellationRequested();
        progress?.Report(100);
        return (curve, shapes.Count);
    }

    /// <summary>按时间轴计算起收音、微漂移和双频尾颤；已有颤音的音符不重复叠加尾颤。</summary>
    private IReadOnlyList<(int X, int Y)> DrawNote(Note note, Note? previous, Note? next, CancellationToken token)
    {
        uint noteSeed = Mix((uint)_settings.Seed, note.Start, note.End, note.Tone);
        double startMs = _timeAxis.TickPosToMsPos(_position + note.Start);
        double endMs = _timeAxis.TickPosToMsPos(_position + note.End);
        double length = Math.Max(1, endMs - startMs);
        double strength = _settings.Expression / 100d;
        double legato = (_settings.Transition + 100) / 200d;
        double lastTone = previous is { } p && p.End <= note.Start && _timeAxis.MsBetweenTickPos(_position + p.End, _position + note.Start) <= 120
            ? p.Tone - note.Tone : (noteSeed % 2 == 0 ? -1.2 : .7);
        double nextTone = next is { } n && n.Start >= note.End && _timeAxis.MsBetweenTickPos(_position + note.End, _position + n.Start) <= 100
            ? n.Tone - note.Tone : 0;
        double onset = Math.Clamp(lastTone * (6 + 16 * legato), -70, 70) * strength;
        double exit = Math.Clamp(nextTone * 6, -25, 25) * strength * legato;
        double phase = (noteSeed & 0xff) / 255d * Math.Tau;
        double wobble = ((noteSeed >> 8 & 0xff) / 255d - .5) * 30 * strength;
        double attackMs = Math.Min(length * .48, 52 + 70 * legato);
        double releaseMs = Math.Min(length * .28, 64);
        double tailStart = Math.Max(170, length * .45);
        double vib1 = !note.Vibrato && length >= 280 ? (_settings.Vibrato1 + 100) / 200d * 38 * strength : 0;
        double vib2 = !note.Vibrato && length >= 470 ? (_settings.Vibrato2 + 100) / 200d * 24 * strength : 0;
        double control = _settings.PitchCorrection ? .35 : 1;
        List<(int X, int Y)> sampled = [];
        for (int tick = note.Start; ; tick = (int)Math.Min((long)tick + 4, note.End - 1))
        {
            if ((sampled.Count & 255) == 0) token.ThrowIfCancellationRequested();
            double elapsed = Math.Clamp(_timeAxis.TickPosToMsPos(_position + tick) - startMs, 0, length);
            double t = elapsed / length;
            double attack = onset * Pulse(elapsed / attackMs);
            double tail = exit * Pulse((length - elapsed) / releaseMs);
            double drift = wobble * Math.Sin(Math.PI * t) * Math.Sin(2 * Math.PI * t + phase) * control;
            double fade = Smooth((elapsed - tailStart) / 160) * Smooth((length - elapsed) / 85);
            double vibrato = fade * (vib1 * Math.Sin(elapsed * Math.Tau / 173 + phase)
                + vib2 * Math.Sin(elapsed * Math.Tau / 228 + phase * .65));
            double value = tick == note.Start || tick == note.End - 1 ? _baseline : _baseline + attack + tail + drift + vibrato;
            sampled.Add((tick, (int)Math.Clamp(Math.Round(value), _min, _max)));
            if (tick == note.End - 1) break;
        }

        // 保留可编辑锚点，省略距离线段不超过 1.5 音分的中间点。
        List<(int X, int Y)> simplified = [sampled[0]];
        for (int i = 1; i < sampled.Count - 1; i++)
        {
            (int X, int Y) left = simplified[^1], at = sampled[i], right = sampled[i + 1];
            double ratio = (at.X - left.X) / (double)(right.X - left.X);
            if (at.X - left.X >= 18 || Math.Abs(at.Y - (left.Y + (right.Y - left.Y) * ratio)) > 1.5)
            {
                simplified.Add(at);
            }
        }
        simplified.Add(sampled[^1]);
        return simplified;
    }

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static double Pulse(double t) => t is <= 0 or >= 1 ? 0 : Math.Pow(Math.Sin(Math.PI * t), 2);

    private static uint Mix(uint seed, int start, int end, double tone)
    {
        uint h = unchecked((seed ^ (uint)start) * 16777619 ^ (uint)end);
        h = unchecked((h ^ (uint)(tone * 100)) * 16777619);
        return h ^ (h >> 16);
    }
}
