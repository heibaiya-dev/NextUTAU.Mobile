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
            readonly Target[] eligible;
            readonly int selectedCount;
            readonly Target[] unpainted;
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
                eligible = Plan(indices);
                if (snapshot.Original != null)
                {
                    indices.RemoveAll(i => snapshot.HasCurve(snapshot.Notes[i].Start, snapshot.Notes[i].End));
                }
                unpainted = indices.Count == eligible.Length ? eligible : Plan(indices);
            }

            /// <summary>连续同音共享一个起伏；不同覆盖设置下，受保护音符和选区外音符都切断分组。</summary>
            readonly record struct Target(int Index, int First, int Last, int Accent)
            {
                internal bool Shared => Last - First >= 2;
            }

            /// <summary>整段只扫描一次。用实际时长选择重音，略偏向句中，一字多音不重新咬字。</summary>
            Target[] Plan(List<int> indices)
            {
                PitchEditSnapshot.Note[] notes = snapshot.Notes;
                Target[] targets = new Target[indices.Count];
                for (int p = 0; p < indices.Count;)
                {
                    int first = indices[p], last = first;
                    while (p + 1 < indices.Count && indices[p + 1] == last + 1 &&
                        notes[last].End == notes[last + 1].Start && Math.Abs(notes[last + 1].Tone - notes[first].Tone) < .25)
                    {
                        last++;
                        p++;
                    }
                    int accent = first;
                    if (last - first >= 2)
                    {
                        double start = snapshot.AtMs(notes[first].Start), end = snapshot.AtMs(notes[last].End);
                        double span = Math.Max(1, end - start);
                        double best = 0;
                        for (int i = first; i <= last; i++)
                        {
                            if (notes[i].Extender) continue;
                            double from = snapshot.AtMs(notes[i].Start), to = snapshot.AtMs(notes[i].End);
                            double score = (to - from) * (1 - .35 * Math.Abs((from - start + to - end) / span));
                            if (score <= best) continue;
                            best = score;
                            accent = i;
                        }
                    }
                    for (int i = first; i <= last; i++) targets[p - last + i] = new Target(i, first, last, accent);
                    p++;
                }
                return targets;
            }

            /// <summary>当前覆盖选项下可预览的音符总数，不含重叠和无效音符。</summary>
            public int PreviewCount(bool replaceExisting) => (replaceExisting ? eligible : unpainted).Length;

            /// <summary>复用同一份快照，拖动时只绘制一个音符，无需合并整条曲线。</summary>
            public SmartPitchPreview? Preview(SmartPitchSettings options, int index = 0) {
                options.Validate();
                var candidates = options.ReplaceExisting ? eligible : unpainted;
                if ((uint)index >= (uint)candidates.Length) return null;
                Target target = candidates[index];
                int i = target.Index;
                var points = DrawNote(target, options, options.Seed ?? seed, default, preview: true);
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

            /// <summary>只替换所选音符的版本偏移，已有音符颤音和手绘 PITD 独立保留。</summary>
            public Result Generate(CancellationToken cancellationToken = default, IProgress<int>? progress = null) {
                cancellationToken.ThrowIfCancellationRequested();
                List<ExpressionCurveShape> shapes = [];
                int processed = 0, reported = 0, peak = 0;
                var candidates = settings.ReplaceExisting ? eligible : unpainted;
                int preserved = eligible.Length - candidates.Length;
                foreach (Target target in candidates) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var note = snapshot.Notes[target.Index];
                    // 表现力为零时不写入，即使允许覆盖也不抹掉原有曲线。
                    if (settings.Expression != 0) {
                        var points = DrawNote(target, settings, seed, cancellationToken);
                        int deviation = points.Max(p => Math.Abs(p.Y - snapshot.Baseline));
                        if (deviation > 0 || settings.ReplaceExisting && snapshot.HasCurve(note.Start, note.End)) {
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
                var take = curve == null ? null : PitchTakes.Overlay(snapshot.VersionBasis,
                    shapes.Select(s => (s.Start, s.End)), tick => curve.Sample(tick, snapshot.Baseline) - snapshot.Baseline,
                    cancellationToken);
                if (take == null) {
                    shapes.Clear();
                    curve = null;
                }
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100);
                return new Result(snapshot, curve, take, shapes, selectedCount - shapes.Count, preserved, peak, seed);
            }

            /// <summary>同一交界两边共用一条转音。PITD 只写目标滑音与渲染器已有滑音的差值。</summary>
            readonly record struct Join(bool Connected, bool Repeat, int Start = 0, int Center = 0, int End = 0,
                    double Rate = 1, double Cents = 0) {
                /// <summary>若原滑音跨过整颗短音，在另一端提前淡出，避免相邻两次换音在边界切断。</summary>
                internal double Correction(int tick, int oppositeEdge) {
                    if (Cents == 0 || tick <= Start || tick >= End) return 0;
                    double fade = oppositeEdge > Start && oppositeEdge < End
                        ? Smooth(2d * (tick - oppositeEdge) / (Center - oppositeEdge)) : 1;
                    double faster = Math.Clamp(Center + (tick - Center) * Rate, Start, End);
                    return fade * (MusicMath.SinEasingInOut(Start, End, 0, Cents, faster)
                        - MusicMath.SinEasingInOut(Start, End, 0, Cents, tick));
                }
            }

            /// <summary>按较短一音限制转音时长，大跳和一字多音略放宽。跨休止符不连滑。</summary>
            Join TransitionAt(int rightIndex, SmartPitchSettings options) {
                var notes = snapshot.Notes;
                if (rightIndex <= 0 || rightIndex >= notes.Length) return default;
                var left = notes[rightIndex - 1];
                var right = notes[rightIndex];
                if (left.End != right.Start || left.Overlaps || right.Overlaps) return default;
                double delta = right.Tone - left.Tone;
                bool repeat = Math.Abs(delta) < .25;
                if (repeat || !right.StandardBend || !snapshot.UsesBend)
                    return new Join(true, repeat && !right.Extender && right.StandardBend);

                double centerMs = snapshot.AtMs(right.Start);
                double shorter = Math.Min(centerMs - snapshot.AtMs(left.Start), snapshot.AtMs(right.End) - centerMs);
                double width = 58 + 2.5 * Math.Min(8, Math.Abs(delta)) + (right.Extender ? 6 : 0);
                width = Math.Clamp(Math.Min(width, shorter * .62) * (1 - options.Transition * .0045), 24, 80);
                // 与渲染器使用相同的取整和插值。以分界 tick 为轴收紧两侧，变速点处也不移动音头。
                int start = snapshot.Axis.MsPosToTickPos(centerMs - 40) - snapshot.Position;
                int end = snapshot.Axis.MsPosToTickPos(centerMs + 40) - snapshot.Position;
                double blend = 1 - Math.Pow(1 - options.Expression / 100d, 2);
                // 极短音保留原滑音，不在少量采样点内强行压缩大跳。
                double rate = 80 / width;
                double cents = delta * 100 * blend * Smooth((shorter - 32) / 68);
                // 限制交界处增加的斜率，保留整条差值曲线的形状，避免大跳时直接削平尖峰。
                double slope = Math.Abs(cents) * (rate - 1);
                if (slope > 300) cents *= 300 / slope;
                return new Join(true, false, start, right.Start, end, rate, cents);
            }

            /// <summary>两个深度控制同一相位的尾颤。加强量在后半段渐入，避免两个不同频率互相拍击。</summary>
            readonly record struct Tail(double Start, double Duration, double Period, double Depth, double Extra)
            {
                internal double Sample(double ms)
                {
                    if (ms <= Start || ms >= Start + Duration) return 0;
                    double t = (ms - Start) / Duration;
                    double envelope = Smooth(t / .36) * Smooth((1 - t) / .25);
                    double phase = Math.Tau * (ms - Start) / Period * (.95 + .05 * t);
                    return envelope * (Depth + Extra * Smooth((t - .1) / .55)) * Math.Sin(phase);
                }
            }

            /// <summary>只有稳定持音足够长时才加尾颤。为收尾或换音留出空间，不叠加内置颤音。</summary>
            Tail PlanTail(Target target, SmartPitchSettings options, double length, bool connected, double color)
            {
                int index = target.Index;
                double threshold = connected ? 950 : 650;
                if (length <= threshold || snapshot.Notes[index].Vibrato || index != target.Last ||
                    options.Vibrato1 == -100 && options.Vibrato2 == -100) return default;
                if (connected)
                {
                    var next = snapshot.Notes[index + 1];
                    if (next.Extender || Math.Abs(next.Tone - snapshot.Notes[index].Tone) < .25) return default;
                }
                double end = length - (connected ? 64 : 116);
                double start = Math.Max(280, end - Math.Min(860, length * .48));
                double period = 178 + 14 * color;
                if (end - start < 1.75 * period ||
                    snapshot.UsesBend && snapshot.Notes[index].BendEndMs > start) return default;
                double amount = options.Expression / 100d * Smooth((length - threshold) / 300);
                double primary = (options.Vibrato1 + 100) / 200d;
                double secondary = (options.Vibrato2 + 100) / 200d;
                return new Tail(start, end - start, period,
                    amount * 26 * primary * primary, amount * 10 * secondary * secondary);
            }

            /// <summary>按起句、重音、旋律走向和换气设计音高。只在同音组内部共享连续的偏移。</summary>
            IReadOnlyList<(int X, int Y)> DrawNote(Target target, SmartPitchSettings options, int randomSeed,
                    CancellationToken token, bool preview = false) {
                var notes = snapshot.Notes;
                int index = target.Index;
                var note = notes[index];
                uint hash = Mix((uint)randomSeed, note.Start, note.End, note.Tone);
                double startMs = snapshot.AtMs(note.Start), endMs = snapshot.AtMs(note.End);
                double length = Math.Max(1, endMs - startMs);
                double strength = options.Expression / 100d;
                var incoming = TransitionAt(index, options);
                var outgoing = TransitionAt(index + 1, options);
                double color = ((hash >> 8) & 255) / 255d - .5;
                double weight = .92 + ((hash >> 16) & 255) / 255d * .16;

                // 极短休止保留断开，但不把每一个缝隙都唱成换气。短音不做反复的下探和回弹。
                double articulation = strength * weight * Smooth((length - 32) / 135);
                double breathIn = index == 0 ? 1 : Smooth((startMs - snapshot.AtMs(notes[index - 1].End)) / 110);
                double breathOut = index + 1 == notes.Length ? 1 : Smooth((snapshot.AtMs(notes[index + 1].Start) - endMs) / 130);
                double repeatDepth = target.Shared
                    ? index == target.Accent ? 14 * Smooth((length - 130) / 220) : 0
                    : 30 * Smooth((length - 110) / 290);
                double onset = (incoming.Repeat ? -repeatDepth : -48 * breathIn) * articulation;
                double attackMs = Math.Min(length * .42, (incoming.Repeat ? 82 : 105) * weight);
                double exit = -28 * breathOut * articulation;
                double releaseMs = Math.Min(length * .29, 116);
                Tail tail = PlanTail(target, options, length, outgoing.Connected, color);

                // 音身用一次平滑的重音起伏替代逐音重启的正弦波。相邻同音用同一时轴和同一峰值。
                double bodyStart = startMs, bodyLength = length;
                double rise = incoming.Connected ? note.Tone - notes[index - 1].Tone : 0;
                double fall = outgoing.Connected ? note.Tone - notes[index + 1].Tone : 0;
                double contour = Math.Clamp((rise + fall) / 7, -.75, .75) + .45 * color;
                double apex = .47 + .18 * color;
                if (target.Shared)
                {
                    bodyStart = snapshot.AtMs(notes[target.First].Start);
                    bodyLength = Math.Max(1, snapshot.AtMs(notes[target.Last].End) - bodyStart);
                    var accent = notes[target.Accent];
                    double center = (snapshot.AtMs(accent.Start) + snapshot.AtMs(accent.End)) * .5;
                    apex = Math.Clamp((center - bodyStart) / bodyLength, .3, .7);
                    contour = 1;
                }
                double gain = (options.PitchCorrection ? 7 : 17) * strength * Smooth((bodyLength - 60) / 185) * contour;
                int lastTick = note.End - 1;
                int step = Math.Clamp((note.End - note.Start) / 18, 1, UCurve.interval);
                int previewTicks = 4096 / step * step;
                bool passedPreview = false;
                var line = new PitchLineBuilder(1.2);
                for (int tick = note.Start; ; tick = (int)Math.Min((long)tick + step, lastTick)) {
                    token.ThrowIfCancellationRequested();
                    double ms = Math.Clamp(snapshot.AtMs(tick) - startMs, 0, length);
                    // 同音组内两侧采同一边界值，避免一个 tick 内先回零又跳回原位。
                    double at = tick == note.End - 1 ? endMs : startMs + ms;
                    double offset = gain * Gesture((at - bodyStart) / bodyLength, apex);
                    if (tick != note.Start && tick != note.End - 1)
                    {
                        offset += incoming.Correction(tick, note.End - 1) + outgoing.Correction(tick, note.Start)
                            + onset * Gesture(ms / attackMs, .3) + exit * Gesture((length - ms) / releaseMs, .34)
                            + tail.Sample(ms);
                    }
                    // 长音的截断点也必须是最终曲线上的真实锚点，避免线段压缩改变预览末点。
                    bool cutoff = !passedPreview && (tick - note.Start >= previewTicks || ms >= 2500);
                    line.Add(tick, (int)Math.Clamp(Math.Round(snapshot.Baseline + offset), snapshot.Min, snapshot.Max), cutoff);
                    if (tick == lastTick || preview && cutoff) break;
                    passedPreview |= cutoff;
                }
                return line.Finish();
            }
        }

        public sealed class Result {
            readonly PitchEditSnapshot snapshot;
            readonly IReadOnlyList<ExpressionCurveShape> shapes;
            internal UCurve? Curve { get; }
            private readonly UMaskedCurve? take;
            public int GeneratedNotes => shapes.Count;
            public int SkippedNotes { get; }
            public int PreservedNotes { get; }
            public int PeakCents { get; }
            public int Seed { get; }
            public int PointCount => Curve?.xs.Count ?? snapshot.Original?.xs.Count ?? 0;
            public int SampleDeviation(int tick) => Curve?.Sample(tick, snapshot.Baseline) ?? snapshot.Sample(tick);
            internal bool IsCurrent() => snapshot.IsCurrent(writable: take != null);
            internal UCommand CreateTakeCommand(string source) =>
                PitchTakes.Create(snapshot.Part, take!, Seed, source, shapes[0].Start);

            internal SmartPitchPreview? ToolPreview(bool dryRun) {
                if (Curve == null) return null;
                var first = shapes[0];
                int index = Array.FindIndex(snapshot.Notes, note => note.Start == first.Start);
                return snapshot.ToolPreview(Curve, first.Start, first.End, index, dryRun, Seed);
            }

            internal Result(PitchEditSnapshot snapshot, UCurve? curve, UMaskedCurve? take, IReadOnlyList<ExpressionCurveShape> shapes,
                    int skippedNotes, int preservedNotes, int peakCents, int seed) {
                this.snapshot = snapshot;
                this.shapes = shapes;
                this.take = take;
                Curve = curve;
                SkippedNotes = skippedNotes;
                PreservedNotes = preservedNotes;
                PeakCents = peakCents;
                Seed = seed;
            }

            /// <summary>整批生成一次提交。无变化、过期或已取消的结果不创建撤销记录。</summary>
            public AssistantToolResult Apply() {
                if (!IsCurrent()) return PitchEditSnapshot.Stale();
                if (Curve == null) return AssistantToolResult.Success(PreservedNotes > 0
                    ? $"已跳过 {PreservedNotes} 个含手绘音高的音符。勾选包含这些音符后可叠加新版本。"
                    : "没有可写入的变化，请检查表现力、音符是否重叠或曲线是否已相同。");
                AssistantPartActivityCapture.Current?.CurveShapes(shapes);
                string summary = $"已生成新音高版本，处理 {GeneratedNotes} 个音符，峰值偏移 {PeakCents} 音分，跳过 {SkippedNotes} 个。手绘音高已保留。";
                return ToolContext.Run(() => new ToolBuild(summary + snapshot.PlaybackNotice, CreateTakeCommand("local")));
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
