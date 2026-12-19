using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    public sealed record SmartPitchSettings(int Expression = 24, int Vibrato1 = 36, int Vibrato2 = 48,
        int Transition = -2, int? Seed = null, bool PitchCorrection = true, bool ReplaceExisting = false);

    /// <summary>Shared offline generator for the piano roll and assistant. Only Apply writes to the document.</summary>
    public static class SmartPitch {
        internal readonly record struct NoteState(UNote Source, int Start, int End, double Tone, bool Vibrato, bool Selected) {
            public bool IsCurrent() => Source.position == Start && Source.End == End && Source.AdjustedTone == Tone
                && (Source.vibrato is { length: > 0 }) == Vibrato;
        }
        public const int MaxNotes = 1024;
        private const long MaxTicks = 500_000;

        public static int NewSeed() => (int)Random.Shared.NextInt64((long)int.MaxValue + 1);

        public static Job Prepare(UProject project, UVoicePart part, IReadOnlyCollection<UNote> selection, SmartPitchSettings settings) {
            if (!project.parts.Contains(part) || (uint)part.trackNo >= (uint)project.tracks.Count)
                throw new ArgumentException("目标声乐片段不在当前工程中。");
            if (selection.Count is < 1 or > MaxNotes)
                throw new ArgumentException($"每次请选择 1–{MaxNotes} 个音符；较长的片段可分批生成。");
            if (settings.Expression is < 0 or > 100 || settings.Vibrato1 is < -100 or > 100 || settings.Vibrato2 is < -100 or > 100
                || settings.Transition is < -100 or > 100 || settings.Seed < 0)
                throw new ArgumentException("表现力须为 0–100；颤音和衔接须为 −100–100；随机种子须为 0–2147483647 的整数。");
            var track = project.tracks[part.trackNo];
            if (!track.TryGetExpDescriptor(project, Expr.PITD, out var descriptor) || descriptor.type != UExpressionType.Curve
                || track.Singer is { Found: true } && (track.RendererSettings?.Renderer is not { } renderer || !renderer.SupportsExpression(descriptor))
                || !DiffSingerUtils.IsExpressionAvailable(track.Singer, Expr.PITD))
                throw new ArgumentException("当前音源或渲染器不支持 PITD 音高偏移曲线。");
            if (!float.IsFinite(descriptor.min) || !float.IsFinite(descriptor.max) || Math.Ceiling(descriptor.min) > Math.Floor(descriptor.max)
                || descriptor.min < -100_000 || descriptor.max > 100_000)
                throw new ArgumentException("PITD 参数范围无效。");
            var selected = selection.ToHashSet();
            var notes = ToolContext.OrderedNotes(part).Select(note => new NoteState(note, note.position, note.End,
                note.AdjustedTone, note.vibrato is { length: > 0 }, selected.Contains(note))).ToArray();
            if (notes.Count(note => note.Selected) != selected.Count) throw new ArgumentException("选区包含不在目标片段中的音符。");
            if (notes.Where(note => note.Selected).Sum(note => Math.Max(0L, (long)note.End - note.Start)) > MaxTicks)
                throw new ArgumentException("音符总时长过长，请分批生成。");
            return new Job(project, part, track, descriptor, notes, settings);
        }

        public sealed class Job {
            private readonly UProject project;
            private readonly UVoicePart part;
            private readonly UTrack track;
            private readonly UExpressionDescriptor descriptor;
            private readonly NoteState[] notes;
            private readonly SmartPitchSettings settings;
            private readonly int seed;
            private readonly UCurve? snapshot;
            private readonly TimeAxis timeAxis;
            private readonly (int position, double bpm)[] tempos;
            private readonly (int bar, int beats, int unit)[] signatures;
            private readonly int position, duration, baseline, trackNo, min, max;
            private readonly OpenUtau.Core.Render.IRenderer? renderer;
            private readonly USinger? singer;

            internal Job(UProject project, UVoicePart part, UTrack track, UExpressionDescriptor descriptor, NoteState[] notes, SmartPitchSettings settings) {
                this.project = project; this.part = part; this.track = track; this.descriptor = descriptor; this.notes = notes; this.settings = settings;
                seed = settings.Seed ?? NewSeed();
                snapshot = part.curves.FirstOrDefault(curve => curve.abbr == Expr.PITD)?.Clone();
                timeAxis = project.timeAxis.Clone();
                tempos = project.tempos.Select(t => (t.position, t.bpm)).ToArray();
                signatures = project.timeSignatures.Select(t => (t.barPosition, t.beatPerBar, t.beatUnit)).ToArray();
                min = (int)Math.Ceiling(descriptor.min); max = (int)Math.Floor(descriptor.max);
                position = part.position; duration = part.Duration; trackNo = part.trackNo;
                renderer = track.RendererSettings.Renderer;
                singer = track.Singer;
                baseline = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, Expr.PITD);
            }

            public Result Generate(CancellationToken cancellationToken = default, IProgress<int>? progress = null) {
                var shapes = new List<ExpressionCurveShape>();
                int total = notes.Count(note => note.Selected), processed = 0, skipped = 0, previousEnd = -1;
                for (int i = 0; i < notes.Length; i++) {
                    var note = notes[i];
                    var prev = i > 0 ? notes[i - 1] : (NoteState?)null;
                    var next = i + 1 < notes.Length ? notes[i + 1] : (NoteState?)null;
                    bool overlaps = previousEnd > note.Start || next?.Start < note.End;
                    previousEnd = Math.Max(previousEnd, note.End);
                    if (!note.Selected) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    int start = note.Start, end = note.End;
                    if (overlaps || start < 0 || end > duration || end - start < 5
                            || !settings.ReplaceExisting && HasAuthoredPitch(start, end)) {
                        skipped++;
                    } else {
                        var points = DrawNote(note, prev, next, Mix((uint)seed, start, end, note.Tone), cancellationToken);
                        if (points.Any(point => point.Y != baseline) || settings.ReplaceExisting && HasAuthoredPitch(start, end))
                            shapes.Add(new ExpressionCurveShape(start, end, points));
                        else skipped++;
                    }
                    progress?.Report(++processed * 92 / total);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var curve = shapes.Count == 0 ? null : ExpressionCurveEdit.OverlayShapes(descriptor, snapshot, shapes, baseline);
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100);
                return new Result(this, curve, shapes.Count, skipped, seed);
            }

            private bool HasAuthoredPitch(int start, int end) => snapshot != null && (snapshot.Sample(start, baseline) != baseline
                || snapshot.Sample(end - 1, baseline) != baseline
                || HasNonDefaultAnchor(snapshot, start, end));

            private bool HasNonDefaultAnchor(UCurve curve, int start, int end) {
                int i = curve.xs.BinarySearch(start);
                if (i < 0) i = ~i;
                for (; i < curve.xs.Count && curve.xs[i] < end; i++) if (curve.ys[i] != baseline) return true;
                return false;
            }

            private IReadOnlyList<(int X, int Y)> DrawNote(NoteState note, NoteState? prev, NoteState? next, uint noteSeed, CancellationToken ct) {
                double startMs = timeAxis.TickPosToMsPos(position + note.Start);
                double endMs = timeAxis.TickPosToMsPos(position + note.End);
                double length = Math.Max(1, endMs - startMs);
                double strength = settings.Expression / 100d;
                double legato = (settings.Transition + 100) / 200d;
                double lastTone = prev is { } p && p.End <= note.Start && timeAxis.MsBetweenTickPos(position + p.End, position + note.Start) <= 120
                    ? p.Tone - note.Tone : (noteSeed % 2 == 0 ? -1.2 : .7);
                double nextTone = next is { } n && n.Start >= note.End && timeAxis.MsBetweenTickPos(position + note.End, position + n.Start) <= 100
                    ? n.Tone - note.Tone : 0;
                double onset = Math.Clamp(lastTone * (6 + 16 * legato), -70, 70) * strength;
                double exit = Math.Clamp(nextTone * 6, -25, 25) * strength * legato;
                double phase = (noteSeed & 0xff) / 255d * Math.Tau;
                double wobble = ((noteSeed >> 8 & 0xff) / 255d - .5) * 30 * strength;
                double attackMs = Math.Min(length * .48, 52 + 70 * legato);
                double releaseMs = Math.Min(length * .28, 64);
                double tailStart = Math.Max(170, length * .45);
                double vib1 = !note.Vibrato && length >= 280 ? (settings.Vibrato1 + 100) / 200d * 38 * strength : 0;
                double vib2 = !note.Vibrato && length >= 470 ? (settings.Vibrato2 + 100) / 200d * 24 * strength : 0;
                var sampled = new List<(int X, int Y)>();
                for (int tick = note.Start; ; tick = (int)Math.Min((long)tick + 4, note.End - 1)) {
                    if ((sampled.Count & 255) == 0) ct.ThrowIfCancellationRequested();
                    double elapsed = Math.Clamp(timeAxis.TickPosToMsPos(position + tick) - startMs, 0, length);
                    double t = elapsed / length;
                    double control = settings.PitchCorrection ? .35 : 1;
                    double attack = onset * Pulse(elapsed / attackMs);
                    double tail = exit * Pulse((length - elapsed) / releaseMs);
                    double drift = wobble * Math.Sin(Math.PI * t) * Math.Sin(2 * Math.PI * t + phase) * control;
                    double fade = Smooth((elapsed - tailStart) / 160) * Smooth((length - elapsed) / 85);
                    double vibrato = fade * (vib1 * Math.Sin(elapsed * Math.Tau / 173 + phase)
                        + vib2 * Math.Sin(elapsed * Math.Tau / 228 + phase * .65));
                    double value = tick == note.Start || tick == note.End - 1 ? baseline : baseline + attack + tail + drift + vibrato;
                    sampled.Add((tick, (int)Math.Clamp(Math.Round(value), min, max)));
                    if (tick == note.End - 1) break;
                }
                // Keep editable anchors while dropping points that are within 1.5 cents of a line.
                var simplified = new List<(int X, int Y)> { sampled[0] };
                for (int i = 1; i < sampled.Count - 1; i++) {
                    var left = simplified[^1]; var at = sampled[i]; var right = sampled[i + 1];
                    double ratio = (at.X - left.X) / (double)(right.X - left.X);
                    if (at.X - left.X >= 18 || Math.Abs(at.Y - (left.Y + (right.Y - left.Y) * ratio)) > 1.5) simplified.Add(at);
                }
                simplified.Add(sampled[^1]);
                return simplified;
            }

            internal AssistantToolResult Apply(Result result) {
                if (result.Curve == null) return AssistantToolResult.Success("没有需要修改的音符；已有曲线或重叠音符已跳过。");
                if (!ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(part) || part.Duration != duration
                    || part.position != position || part.trackNo != trackNo || (uint)trackNo >= (uint)project.tracks.Count
                    || !ReferenceEquals(project.tracks[trackNo], track) || !ReferenceEquals(track.RendererSettings.Renderer, renderer)
                    || !ReferenceEquals(track.Singer, singer) || !track.TryGetExpDescriptor(project, Expr.PITD, out var currentDescriptor)
                    || !ReferenceEquals(descriptor, currentDescriptor)
                    || min != Math.Ceiling(descriptor.min) || max != Math.Floor(descriptor.max)
                    || baseline != ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, Expr.PITD)
                    || !tempos.SequenceEqual(project.tempos.Select(t => (t.position, t.bpm)))
                    || !signatures.SequenceEqual(project.timeSignatures.Select(t => (t.barPosition, t.beatPerBar, t.beatUnit)))
                    || !notes.Select(note => note.Source).SequenceEqual(ToolContext.OrderedNotes(part)) || notes.Any(note => !note.IsCurrent())
                    || !SameCurve(part.curves.FirstOrDefault(curve => curve.abbr == Expr.PITD), snapshot))
                    return AssistantToolResult.Failure("生成期间目标片段、节奏或曲线发生变化，请重新生成。未修改工程。");
                return ToolContext.Run(() => new ToolBuild($"已生成 {result.GeneratedNotes} 个音符的音高线，跳过 {result.SkippedNotes} 个。",
                    ExpressionCurveEdit.Replace(part, part.curves.FirstOrDefault(curve => curve.abbr == Expr.PITD), result.Curve)));
            }
        }

        public sealed class Result {
            private readonly Job job;
            internal UCurve? Curve { get; }
            public int GeneratedNotes { get; }
            public int SkippedNotes { get; }
            public int Seed { get; }
            public int PointCount => Curve?.xs.Count ?? 0;
            public int SampleDeviation(int tick) => Curve?.Sample(tick) ?? 0;
            internal Result(Job job, UCurve? curve, int generatedNotes, int skippedNotes, int seed) {
                this.job = job; Curve = curve; GeneratedNotes = generatedNotes; SkippedNotes = skippedNotes; Seed = seed;
            }
            public AssistantToolResult Apply() => job.Apply(this);
        }

        private static bool SameCurve(UCurve? left, UCurve? right) => left == null || right == null ? left == right
            : left.xs.SequenceEqual(right.xs) && left.ys.SequenceEqual(right.ys);
        private static double Smooth(double t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
        private static double Pulse(double t) => t is <= 0 or >= 1 ? 0 : Math.Pow(Math.Sin(Math.PI * t), 2);
        private static uint Mix(uint seed, int start, int end, double tone) {
            uint h = unchecked((seed ^ (uint)start) * 16777619 ^ (uint)end);
            h = unchecked((h ^ (uint)(tone * 100)) * 16777619);
            h ^= h >> 16;
            return h;
        }
    }
}
