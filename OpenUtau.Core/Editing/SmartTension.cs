using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>张力只控制 TENC。底色相对于音轨默认值，其他三项为百分比。</summary>
    public sealed record SmartTensionSettings(int Strength = 65, int Bias = 0, int Attack = 55,
            int Release = 55, bool ReplaceExisting = false) {
        public static SmartTensionSettings Gentle { get; } = new(50, -22, 28, 75);
        public static SmartTensionSettings Natural { get; } = new();
        public static SmartTensionSettings Strong { get; } = new(88, 18, 82, 38);

        internal void Validate() {
            if (Strength is < 0 or > 100 || Bias is < -50 or > 50 || Attack is < 0 or > 100 || Release is < 0 or > 100)
                throw new ArgumentException("基础张力须为 −50 到 50，其他张力参数须为 0 到 100。");
        }
    }

    /// <summary>复用曲线绘图控件，图中为相对默认值的偏移。范围标签显示实际 TENC 数值。</summary>
    public sealed record TensionPreview(int First, int Last, int Low, int High, SmartPitchPreview Plot);

    /// <summary>按连续选区组织乐句，用相邻音符共用的边界值连接张力包络。</summary>
    public sealed class SmartTension {
        readonly PitchEditSnapshot snapshot;
        readonly Run[] all, unpainted;
        public bool DrivenByGraph => snapshot.DrivenByGraph;
        public int PreservedNotes { get; }

        readonly record struct Run(int First, int Last, double CenterTone);

        /// <summary>在界面线程捕获音符、时轴和张力曲线。后续生成不读取活动工程。</summary>
        public SmartTension(UProject project, UVoicePart part, IReadOnlyCollection<UNote> selection) {
            snapshot = new PitchEditSnapshot(project, part, selection, key: Expr.TENC);
            all = Runs(true);
            unpainted = snapshot.Original == null ? all : Runs(false);
            PreservedNotes = all.Sum(r => r.Last - r.First + 1) - unpainted.Sum(r => r.Last - r.First + 1);
        }

        /// <summary>休止、选区空隙、重叠以及受保护的手绘音符都会断开乐句。</summary>
        Run[] Runs(bool replace) {
            var notes = snapshot.Notes;
            List<Run> runs = [];
            int first = -1;
            double sum = 0;
            for (int i = 0; i <= notes.Length; i++) {
                var note = i < notes.Length ? notes[i] : default;
                bool valid = note.Selected && !note.Overlaps && note.Start >= 0 && note.End <= snapshot.Duration
                    && note.End - note.Start >= ToolContext.MinNoteDuration
                    && (replace || !snapshot.HasCurve(note.Start, note.End));
                if (first >= 0 && (!valid || notes[i - 1].End != note.Start)) {
                    runs.Add(new Run(first, i - 1, sum / (i - first)));
                    first = -1;
                    sum = 0;
                }
                if (!valid) continue;
                if (first < 0) first = i;
                sum += note.Tone;
            }
            return [.. runs];
        }

        public int PreviewCount(bool replace) => (replace ? all : unpainted).Length;

        /// <summary>只渲染当前乐句开头，始终用完整乐句的音区、起音和尾音计算。</summary>
        public TensionPreview? Preview(SmartTensionSettings settings, int index = 0) {
            settings.Validate();
            var runs = settings.ReplaceExisting ? all : unpainted;
            if ((uint)index >= (uint)runs.Length) return null;
            var run = runs[index];
            var notes = snapshot.Notes;
            int last = Math.Min(run.Last, run.First + 7);
            while (last > run.First && notes[last].End - notes[run.First].Start > 4096) last--;
            int limit = notes[run.First].Start + Math.Min(4095, notes[last].End - 1 - notes[run.First].Start);
            var points = Draw(run, settings, limit, default);
            int low = points.Min(p => p.Y), high = points.Max(p => p.Y);
            int peak = Math.Max(snapshot.Baseline - low, high - snapshot.Baseline);
            return new TensionPreview(run.First, last, low, high, new SmartPitchPreview(run.First, peak,
                limit < notes[run.Last].End - 1, [.. points.Select(p => new PitchPreviewPoint(p.X, p.Y - snapshot.Baseline))]));
        }

        /// <summary>在工作线程合并各段。强度为零表示不生成，不会用空线清掉已有张力。</summary>
        public Result Generate(SmartTensionSettings settings, CancellationToken token = default, IProgress<int>? progress = null) {
            settings.Validate();
            token.ThrowIfCancellationRequested();
            var runs = settings.ReplaceExisting ? all : unpainted;
            List<ExpressionCurveShape> shapes = [];
            int count = 0;
            for (int i = 0; i < runs.Length && settings.Strength > 0; i++) {
                var run = runs[i];
                int start = snapshot.Notes[run.First].Start, end = snapshot.Notes[run.Last].End;
                var points = Draw(run, settings, end - 1, token);
                if (points.Any(p => p.Y != snapshot.Baseline)) {
                    shapes.Add(new ExpressionCurveShape(start, end, points));
                    count += run.Last - run.First + 1;
                }
                progress?.Report((i + 1) * 90 / runs.Length);
            }
            token.ThrowIfCancellationRequested();
            var curve = shapes.Count == 0 ? null
                : ExpressionCurveEdit.OverlayShapes(snapshot.Descriptor, snapshot.Original, shapes, snapshot.Baseline);
            if (snapshot.SameCurve(curve)) curve = null;
            token.ThrowIfCancellationRequested();
            progress?.Report(100);
            return new Result(snapshot, curve, shapes, curve == null ? 0 : count, settings.ReplaceExisting ? 0 : PreservedNotes);
        }

        static double Ease(double x) {
            x = Math.Clamp(x, 0, 1);
            return x * x * (3 - 2 * x);
        }

        /// <summary>音区和上行音程确定持音力度。短音减轻重音，延音不重复咬字，句末放松并回归基线。</summary>
        IReadOnlyList<(int X, int Y)> Draw(Run run, SmartTensionSettings s, int limit, CancellationToken token) {
            var notes = snapshot.Notes;
            double Level(int i) {
                double tone = notes[i].Tone;
                double rise = i == run.First ? 0 : Math.Clamp(tone - notes[i - 1].Tone, -5, 7);
                return s.Bias + 5 + Math.Clamp((tone - run.CenterTone) * 2 + (tone - 62) * .55, -16, 22)
                    + rise * 1.25;
            }
            var line = new PitchLineBuilder(.7);
            for (int i = run.First; i <= run.Last && notes[i].Start <= limit; i++) {
                var note = notes[i];
                double start = snapshot.AtMs(note.Start);
                double duration = Math.Max(1, snapshot.AtMs(note.End) - start);
                bool first = i == run.First, last = i == run.Last;
                double level = Level(i);
                double left = first ? 0 : (Level(i - 1) + level) / 2;
                double right = last ? 0 : (level + Level(i + 1)) / 2;
                double attack = !first && note.Extender ? 0 : s.Attack * (first ? .46 : .31) * Ease(duration / 140);
                double attackMs = Math.Min(duration * .62, 150);
                double releaseMs = Math.Min(duration * .4, 210);
                int end = Math.Min(note.End - 1, limit);
                int step = Math.Clamp((note.End - note.Start) / 24, 1, UCurve.interval);
                for (int x = note.Start; ; x = (int)Math.Min((long)x + step, end)) {
                    token.ThrowIfCancellationRequested();
                    double ms = snapshot.AtMs(x) - start;
                    double remaining = x == note.End - 1 ? 0 : duration - ms;
                    double envelope = level + (left - level) * (1 - Ease(ms / Math.Min(52, duration * .35)))
                        + (right - level) * (1 - Ease(remaining / Math.Min(65, duration * .35)));
                    double onset = attack * Ease(ms / (attackMs * .3)) * Ease((attackMs - ms) / (attackMs * .7));
                    double relax = s.Release * .16 * Ease((ms - 150) / 420) * Ease(remaining / releaseMs);
                    if (last) relax += s.Release * .38 * Ease((releaseMs - remaining) / (.65 * releaseMs))
                        * Ease(remaining / (.35 * releaseMs));
                    int value = (int)Math.Round(snapshot.Baseline + (envelope + onset - relax) * s.Strength / 100d);
                    line.Add(x, Math.Clamp(value, snapshot.Min, snapshot.Max), x == note.Start || x == end);
                    if (x == end) break;
                }
            }
            return line.Finish();
        }

        /// <summary>所有乐句使用一条可撤销命令，过期结果和无变化结果不写入。</summary>
        public sealed class Result {
            readonly PitchEditSnapshot snapshot;
            readonly IReadOnlyList<ExpressionCurveShape> shapes;
            internal UCurve? Curve { get; }
            public int GeneratedNotes { get; }
            public int PreservedNotes { get; }
            internal bool IsCurrent() => snapshot.IsCurrent(writable: false);
            public int Sample(int tick) => Curve?.Sample(tick, snapshot.Baseline) ?? snapshot.Sample(tick);

            internal Result(PitchEditSnapshot snapshot, UCurve? curve, IReadOnlyList<ExpressionCurveShape> shapes,
                    int count, int preserved) {
                this.snapshot = snapshot;
                this.shapes = shapes;
                Curve = curve;
                GeneratedNotes = count;
                PreservedNotes = preserved;
            }

            public AssistantToolResult Apply() {
                if (Curve == null && !IsCurrent()) return PitchEditSnapshot.Stale();
                if (Curve == null) return AssistantToolResult.Success(PreservedNotes > 0
                    ? $"已保留 {PreservedNotes} 个音符的张力曲线，没有其他变化。" : "没有可写入的张力变化。");
                return snapshot.Commit(Curve, shapes, $"已生成 {GeneratedNotes} 个音符的张力曲线，保留 {PreservedNotes} 个音符的已有张力。");
            }
        }
    }
}
