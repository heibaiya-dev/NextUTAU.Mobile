using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Editing {
    /// <summary>钢琴卷帘、触屏面板与助手共用的力度和音色预设。相同种子可复现同一演唱。</summary>
    public sealed record SmartPitchSettings(int Expression = 64, int Vibrato1 = 36, int Vibrato2 = 24,
            int Transition = 18, int? Seed = null, bool PitchCorrection = true, bool ReplaceExisting = false) {
        public static SmartPitchSettings Gentle { get; } = new(32, 4, -36, -24);
        public static SmartPitchSettings Natural { get; } = new();
        public static SmartPitchSettings Strong { get; } = new(88, 58, 42, 48);

        internal void Validate() {
            if (Expression is < 0 or > 100 || Vibrato1 is < -100 or > 100 || Vibrato2 is < -100 or > 100
                    || Transition is < -100 or > 100 || Seed < 0)
                throw new ArgumentException("表现力须为 0–100，颤音和衔接须为 −100–100，随机种子须为 0–2147483647 的整数。");
        }
    }

    /// <summary>预览的片段内位置和相对于默认值的偏移，均可随本地会话保存。</summary>
    public readonly record struct PitchPreviewPoint(int Tick, int Cents);

    /// <summary>一个音符或一个连续区间的真实偏移。很长的区间只预览开头。</summary>
    public sealed record SmartPitchPreview(int NoteIndex, int PeakCents, bool Excerpt,
        IReadOnlyList<PitchPreviewPoint> Points, bool DryRun = false, int? Seed = null);

    /// <summary>本地智能音高线。准备和提交在界面线程执行，生成只访问快照。</summary>
    public static class SmartPitch {
        public const int MaxNotes = 1024;
        public static int NewSeed() => (int)Random.Shared.NextInt64((long)int.MaxValue + 1);

        /// <summary>锁定目标音符及其前后文，不改变工程。</summary>
        public static Job Prepare(UProject project, UVoicePart part, IReadOnlyCollection<UNote> selection,
                SmartPitchSettings settings) {
            settings.Validate();
            return new Job(new PitchEditSnapshot(project, part, selection), settings);
        }

        public sealed class Job {
            readonly PitchEditSnapshot snapshot;
            readonly SmartPitchSettings settings;
            readonly int seed;
            readonly int[] eligible;
            readonly int selectedCount;
            readonly int[] unpainted;
            public PitchPlaybackHint PlaybackHint => snapshot.PlaybackHint;
            internal string PlaybackNotice => snapshot.PlaybackNotice;

            internal Job(PitchEditSnapshot snapshot, SmartPitchSettings settings) {
                this.snapshot = snapshot;
                this.settings = settings;
                seed = settings.Seed ?? NewSeed();
                List<int> indices = [];
                for (int i = 0; i < snapshot.Notes.Length; i++) {
                    var n = snapshot.Notes[i];
                    if (!n.Selected) continue;
                    selectedCount++;
                    if (!n.Overlaps && n.Start >= 0 && n.End <= snapshot.Duration && n.End - n.Start >= ToolContext.MinNoteDuration)
                        indices.Add(i);
                }
                eligible = [.. indices];
                unpainted = snapshot.Original == null ? eligible :
                    [.. eligible.Where(i => !snapshot.HasPitch(snapshot.Notes[i].Start, snapshot.Notes[i].End))];
            }

            /// <summary>当前覆盖选项下可预览的音符总数，不含重叠和无效音符。</summary>
            public int PreviewCount(bool replaceExisting) => (replaceExisting ? eligible : unpainted).Length;

            /// <summary>复用同一份快照，拖动时只绘制一个音符，无需合并整条曲线。</summary>
            public SmartPitchPreview? Preview(SmartPitchSettings options, int index = 0) {
                options.Validate();
                var candidates = options.ReplaceExisting ? eligible : unpainted;
                if ((uint)index >= (uint)candidates.Length) return null;
                int i = candidates[index];
                var points = DrawNote(i, options, options.Seed ?? seed, default, preview: true);
                return new SmartPitchPreview(i, points.Max(p => Math.Abs(p.Y - snapshot.Baseline)),
                    points[^1].X != snapshot.Notes[i].End - 1,
                    [.. points.Select(p => new PitchPreviewPoint(p.X, p.Y - snapshot.Baseline))]);
            }

            /// <summary>复用预览时的工程快照，避免确认期间的其他操作改变实际编辑目标。</summary>
            public Job WithSettings(SmartPitchSettings options) {
                options.Validate();
                return new Job(this, options);
            }

            private Job(Job original, SmartPitchSettings options) {
                snapshot = original.snapshot;
                settings = options;
                seed = options.Seed ?? original.seed;
                eligible = original.eligible;
                selectedCount = original.selectedCount;
                unpainted = original.unpainted;
            }

            /// <summary>按乐句生成可编辑的 PITD 锚点。已有颤音不重复叠加。</summary>
            public Result Generate(CancellationToken cancellationToken = default, IProgress<int>? progress = null) {
                cancellationToken.ThrowIfCancellationRequested();
                List<ExpressionCurveShape> shapes = [];
                int processed = 0, reported = 0, peak = 0;
                var candidates = settings.ReplaceExisting ? eligible : unpainted;
                int preserved = eligible.Length - candidates.Length;
                foreach (int i in candidates) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var note = snapshot.Notes[i];
                    bool authored = settings.ReplaceExisting && snapshot.HasPitch(note.Start, note.End);
                    if (settings.Expression != 0 || authored) {
                        var points = DrawNote(i, settings, seed, cancellationToken);
                        int deviation = points.Max(p => Math.Abs(p.Y - snapshot.Baseline));
                        if (deviation > 0 || authored) {
                            shapes.Add(new ExpressionCurveShape(note.Start, note.End, points));
                            peak = Math.Max(peak, deviation);
                        }
                    }
                    int percent = ++processed * 92 / candidates.Length;
                    if (percent > reported) progress?.Report(reported = percent);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var curve = shapes.Count == 0 ? null
                    : ExpressionCurveEdit.OverlayShapes(snapshot.Descriptor, snapshot.Original, shapes, snapshot.Baseline);
                if (curve != null && snapshot.SameCurve(curve)) {
                    shapes.Clear();
                    curve = null;
                }
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100);
                return new Result(snapshot, curve, shapes, selectedCount - shapes.Count, preserved, peak, seed);
            }

            /// <summary>根据音程和实际间隔分辨换气、同音再起、连音和句尾。音符两端始终回到原基线。</summary>
            IReadOnlyList<(int X, int Y)> DrawNote(int index, SmartPitchSettings options, int randomSeed,
                    CancellationToken token, bool preview = false) {
                var notes = snapshot.Notes;
                var note = notes[index];
                uint hash = Mix((uint)randomSeed, note.Start, note.End, note.Tone);
                double startMs = snapshot.AtMs(note.Start), endMs = snapshot.AtMs(note.End);
                double length = Math.Max(1, endMs - startMs);
                double strength = options.Expression / 100d;
                double legato = (options.Transition + 100) / 200d;
                bool connected = index > 0 && startMs - snapshot.AtMs(notes[index - 1].End) <= 120;
                bool continues = index + 1 < notes.Length && snapshot.AtMs(notes[index + 1].Start) - endMs <= 100;
                double from = connected ? notes[index - 1].Tone - note.Tone : 0;
                double to = continues ? notes[index + 1].Tone - note.Tone : 0;
                double phase = (hash & 255) / 255d * Math.Tau;
                double color = ((hash >> 8) & 255) / 255d - .5;
                double weight = .92 + ((hash >> 16) & 255) / 255d * .16;

                // 起音先靠向前一音再落稳，重复音也有独立咬字。短音缩短动作，不压扁整条曲线。
                double direction = from > .25 ? 1 : -1;
                double depth = !connected ? 52 : Math.Abs(from) < .25 ? 34 : 38 + 7 * Math.Min(6, Math.Abs(from));
                double onset = direction * depth * (.62 + .68 * legato) * weight * strength;
                double attackMs = Math.Min(length * .56, (88 + 84 * legato) * weight);
                double exit = !continues ? -32 * weight : Math.Abs(to) < .25 ? -13
                    : Math.Sign(to) * (16 + 5 * Math.Min(5, Math.Abs(to))) * (.3 + legato);
                double releaseMs = Math.Min(length * .36, continues ? 68 + 48 * legato : 142);
                double drift = (options.PitchCorrection ? 8 : 22) * strength;
                double tailStart = Math.Max(125, length * .40);
                double fadeIn = Math.Clamp(length * .22, 45, 150);
                double fadeOut = Math.Clamp(length * .14, 32, 95);
                double vib1 = note.Vibrato ? 0 : (options.Vibrato1 + 100) / 200d * 52 * strength * Smooth((length - 230) / 180);
                double vib2 = note.Vibrato ? 0 : (options.Vibrato2 + 100) / 200d * 26 * strength * Smooth((length - 390) / 220);
                double period = 175 + 14 * color;
                int lastTick = note.End - 1;
                if (preview) lastTick = (int)Math.Min(lastTick, (long)note.Start + 4096);
                int step = Math.Clamp((note.End - note.Start) / 18, 1, UCurve.interval);
                var line = new PitchLineBuilder(1.2);
                for (int tick = note.Start; ; tick = (int)Math.Min((long)tick + step, lastTick)) {
                    token.ThrowIfCancellationRequested();
                    double ms = Math.Clamp(snapshot.AtMs(tick) - startMs, 0, length);
                    double t = ms / length;
                    double attack = onset * (Gesture(ms / attackMs, .28) - .19 * Gesture((ms / attackMs - .68) / .64, .45));
                    double release = exit * strength * Gesture((length - ms) / releaseMs, .34);
                    double body = drift * Math.Sin(Math.PI * t) * (.65 * Math.Sin(Math.Tau * t + phase) + color);
                    double vibrato = 0;
                    if (ms > tailStart && (vib1 > 0 || vib2 > 0)) {
                        double fade = Smooth((ms - tailStart) / fadeIn) * Smooth((length - ms) / fadeOut);
                        vibrato = fade * (vib1 * Math.Sin(Math.Tau * ms / period + phase)
                            + vib2 * Math.Sin(Math.Tau * ms / 227 + phase * .65));
                    }
                    double offset = tick == note.Start || tick == note.End - 1 ? 0 : attack + release + body + vibrato;
                    line.Add(tick, (int)Math.Clamp(Math.Round(snapshot.Baseline + offset), snapshot.Min, snapshot.Max));
                    if (tick == lastTick || preview && ms >= 2500) break;
                }
                return line.Finish();
            }
        }

        public sealed class Result {
            readonly PitchEditSnapshot snapshot;
            readonly IReadOnlyList<ExpressionCurveShape> shapes;
            internal UCurve? Curve { get; }
            public int GeneratedNotes => shapes.Count;
            public int SkippedNotes { get; }
            public int PreservedNotes { get; }
            public int PeakCents { get; }
            public int Seed { get; }
            public int PointCount => Curve?.xs.Count ?? snapshot.Original?.xs.Count ?? 0;
            public int SampleDeviation(int tick) => Curve?.Sample(tick, snapshot.Baseline) ?? snapshot.Sample(tick);
            internal bool IsCurrent() => snapshot.IsCurrent(writable: false);

            internal SmartPitchPreview? ToolPreview(bool dryRun) {
                if (Curve == null) return null;
                var first = shapes[0];
                int index = Array.FindIndex(snapshot.Notes, note => note.Start == first.Start);
                return snapshot.ToolPreview(Curve, first.Start, first.End, index, dryRun, Seed);
            }

            internal Result(PitchEditSnapshot snapshot, UCurve? curve, IReadOnlyList<ExpressionCurveShape> shapes,
                    int skippedNotes, int preservedNotes, int peakCents, int seed) {
                this.snapshot = snapshot;
                this.shapes = shapes;
                Curve = curve;
                SkippedNotes = skippedNotes;
                PreservedNotes = preservedNotes;
                PeakCents = peakCents;
                Seed = seed;
            }

            /// <summary>整批生成一次提交。无变化、过期或已取消的结果不创建撤销记录。</summary>
            public AssistantToolResult Apply() {
                if (Curve == null && !IsCurrent()) return PitchEditSnapshot.Stale();
                if (Curve == null) return AssistantToolResult.Success(PreservedNotes > 0
                    ? $"保留了 {PreservedNotes} 个音符已有的音高线，未写入。需要重画时请勾选覆盖。"
                    : "没有可写入的变化，请检查表现力、音符是否重叠或曲线是否已相同。");
                return snapshot.Commit(Curve, shapes, $"已生成 {GeneratedNotes} 个音符的音高线，峰值偏移 {PeakCents} 音分，跳过 {SkippedNotes} 个。");
            }
        }

        static double Smooth(double t) {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        static double Gesture(double t, double peak) => t is <= 0 or >= 1 ? 0
            : t < peak ? Smooth(t / peak) : Smooth((1 - t) / (1 - peak));

        private static uint Mix(uint seed, int start, int end, double tone) {
            uint h = unchecked((seed ^ (uint)start) * 16777619 ^ (uint)end);
            h = unchecked((h ^ (uint)(tone * 100)) * 16777619);
            h ^= h >> 16;
            return h;
        }
    }
}
