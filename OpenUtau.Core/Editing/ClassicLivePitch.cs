using System;
using System.Collections.Generic;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>只保存片段的实时音高参数，随乐句快照重算，不写入 PITD 或版本列表。</summary>
    public static class ClassicLivePitch {
        internal const string Key = "nextutau.live-pitch.v1";
        // 旧版只看 Key 是否存在。关闭后另存自定义参数，避免旧版错误开启 Live。
        private const string InactiveKey = Key + ".off";
        // 不使用每次打开都变化的随机数，也不依赖片段在工程中的顺序。
        internal const int Seed = 42;

        /// <summary>只处理可接收音高偏移的 UTAU 声库，缺失声库的正弦试听不参与。</summary>
        public static bool IsSupported(UProject project, UTrack track) =>
            track.Singer is { SingerType: USingerType.Classic, Found: true, Loaded: true } &&
            track.RendererSettings?.Renderer is { SingerType: USingerType.Classic } and not SineRenderer &&
            PitchCapabilities.For(project, track).ClassicPreview;

        /// <summary>读取片段自己的开关，不影响其它轨道或 DiffSinger 的实时设置。</summary>
        public static bool IsEnabled(UVoicePart part) => part.maskedCurves.Exists(c => c.abbr == Key);

        /// <summary>片段拆分时完整复制这组参数，不当作随时间变化的采样点裁剪。</summary>
        public static bool IsControl(UMaskedCurve curve) => curve.abbr is Key or InactiveKey;

        /// <summary>旧版的单点开关使用自然预设。实时模式固定种子，不继承一次性版本的覆盖选项。</summary>
        public static SmartPitchSettings GetSettings(UVoicePart part) {
            var data = part.maskedCurves.Find(IsControl)?.runs;
            if (data is not [{ ys: [1, var strength, var depth, var boost, var speed, var correction, var start, var period] }]
                    || strength is not (>= 0 and <= 100) || depth is not (>= -100 and <= 100)
                    || boost is not (>= -100 and <= 100) || speed is not (>= -100 and <= 100)
                    || correction is not (0 or 1) || start is not (>= 0 and <= 100) || period is not (>= 100 and <= 240))
                return SmartPitchSettings.Natural;
            return new SmartPitchSettings((int)strength, (int)depth, (int)boost, (int)speed, PitchCorrection: correction == 1) {
                VibratoStart = (int)start, VibratoPeriod = (int)period,
            };
        }

        /// <summary>切换开关时保留该片段上次使用的唱法。</summary>
        public static UCommand SetEnabled(UVoicePart part, bool enabled) => new Change(part, enabled, GetSettings(part));

        /// <summary>调节参数和开启实时音高共用一个撤销步骤。</summary>
        public static UCommand SetSettings(UVoicePart part, SmartPitchSettings settings) {
            settings.Validate();
            return new Change(part, true, settings with { Seed = null, ReplaceExisting = false });
        }

        private sealed class Change : ExpCommand {
            private readonly UMaskedCurve? before, after;
            private readonly int index;

            internal Change(UVoicePart part, bool enabled, SmartPitchSettings options) : base(part) {
                Key = Expr.PITD;
                before = part.maskedCurves.Find(IsControl);
                index = before == null ? part.maskedCurves.Count : part.maskedCurves.IndexOf(before);
                bool natural = options == SmartPitchSettings.Natural;
                if (!enabled && natural) return;
                float[] values = natural ? [1] : [1, options.Expression, options.Vibrato1, options.Vibrato2,
                    options.Transition, options.PitchCorrection ? 1 : 0, options.VibratoStart, options.VibratoPeriod];
                after = new UMaskedCurve(enabled ? ClassicLivePitch.Key : InactiveKey) {
                    runs = [new UMaskedRun { x = 0, ys = values }],
                };
            }

            public override ValidateOptions ValidateOptions => new() {
                Part = Part, SkipTiming = true, SkipPhoneme = true, SkipPhonemizer = true,
            };
            public override string ToString() => after?.abbr != ClassicLivePitch.Key ? "关闭 UTAU 实时音高线"
                : before?.abbr == ClassicLivePitch.Key ? "自动音高设置" : "开启 UTAU 实时音高线";
            public override void Execute() => Apply(before, after);
            public override void Unexecute() => Apply(after, before);
            private void Apply(UMaskedCurve? old, UMaskedCurve? current) {
                if (old != null) Part.maskedCurves.Remove(old);
                if (current != null) Part.maskedCurves.Insert(Math.Min(index, Part.maskedCurves.Count), current);
            }
        }

        /// <summary>预览和实时渲染跳过同一批有指定版本的音符。手绘偏移仍由渲染器最后叠加。</summary>
        private static List<int> Eligible(UVoicePart part, out PitchEditSnapshot.Note[] notes) {
            var runs = PitchTakes.Active(part)?.runs;
            var ordered = ToolContext.OrderedNotes(part);
            notes = new PitchEditSnapshot.Note[ordered.Length];
            List<int> indices = new(ordered.Length);
            int previousEnd = int.MinValue, run = 0;
            for (int i = 0; i < ordered.Length; i++) {
                var note = ordered[i];
                bool overlaps = previousEnd > note.position || i + 1 < ordered.Length && ordered[i + 1].position < note.End;
                previousEnd = Math.Max(previousEnd, note.End);
                if (runs != null) {
                    while (run < runs.Count && (runs[run].ys.Length == 0 || runs[run].End < note.position)) run++;
                }
                // 版本覆盖的字仍参与乐句分组，避免只保存一个音时旁边的重音、延音被重新计算。
                bool live = runs == null || run == runs.Count || runs[run].x >= note.End;
                notes[i] = PitchEditSnapshot.Note.Capture(note, live, overlaps);
                if (!overlaps && note.position >= 0 && note.End <= part.Duration && note.duration >= ToolContext.MinNoteDuration)
                    indices.Add(i);
            }
            return indices;
        }

        /// <summary>为设置窗口准备固定种子的只读预览。长片段只取可预览的前段，不限制实际 Live。</summary>
        public static SmartPitch.Job? PreparePreview(UProject project, UVoicePart part) {
            var indices = Eligible(part, out var notes);
            List<UNote> selection = [];
            int remaining = PitchEditSnapshot.MaxTicks;
            foreach (int i in indices) {
                var note = notes[i];
                if (!note.Selected) continue;
                if (selection.Count == SmartPitch.MaxNotes || note.End - note.Start > remaining) break;
                selection.Add(note.Source);
                remaining -= note.End - note.Start;
            }
            return selection.Count == 0 ? null : SmartPitch.Prepare(project, part, selection,
                SmartPitch.DefaultsFor(part) with { ReplaceExisting = true });
        }

        /// <summary>只在片段快照构建时读取参数，后台采样不访问活动工程。</summary>
        internal static Plan? Capture(UProject project, UTrack track, UVoicePart part) {
            if (!IsEnabled(part) || !IsSupported(project, track) || part.notes.Count == 0) return null;
            var options = GetSettings(part);
            if (options.Expression == 0) return null;
            var graph = ExpressionGraphProgram.ForTrack(project, track);
            if (graph?.DrivesPitch == true && !graph.PitchReadsCurve(Expr.PITD)) return null;
            if (!track.TryGetExpDescriptor(project, Expr.PITD, out var descriptor)) return null;
            int baseline = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, Expr.PITD);
            if (!(descriptor.min <= baseline && baseline <= descriptor.max)) return null;
            var indices = Eligible(part, out var notes);
            if (indices.Count == 0) return null;
            var axis = project.timeAxis.Clone();
            var score = new SmartPitch.Score(notes, axis, part.position, graph?.DrivesPitch != true || graph.PitchReadsBend,
                PitchEditSnapshot.CaptureArticulations(part));
            var targets = score.Plan(indices);
            int count = 0;
            foreach (var target in targets) if (notes[target.Index].Selected) count++;
            if (count == 0) return null;
            var shapes = new SmartPitch.Score.Envelope[count];
            int index = 0;
            foreach (var target in targets) {
                if (notes[target.Index].Selected) shapes[index++] = score.Shape(target, options, Seed);
            }
            int phase = PitchTakes.Active(part)?.runs.Find(r => r.ys.Length > 0)?.x % UCurve.interval ?? 0;
            return new Plan(shapes, axis, part.position, descriptor.min - baseline, descriptor.max - baseline, phase);
        }

        /// <summary>后台只读数值包络，不持有工程、音符或声库。按乐句范围采样，不展开整首歌的网格。</summary>
        internal sealed class Plan(SmartPitch.Score.Envelope[] shapes, TimeAxis axis, int position, float min, float max, int phase) {
            private int FirstAt(int tick) {
                int lo = 0, hi = shapes.Length;
                while (lo < hi) {
                    int mid = lo + (hi - lo) / 2;
                    if (shapes[mid].End <= tick) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }

            internal bool Intersects(int origin, int count) {
                int first = FirstAt(origin);
                return first < shapes.Length && shapes[first].Start < origin + (long)count * UCurve.interval;
            }

            /// <summary>与弯音、颤音共用实际渲染网格，偏移在演唱控制点和手绘 PITD 之前生效。</summary>
            internal void Apply(float[] pitch, int origin) {
                // 预发声会改变乐句网格的相位。先取片段网格，再按 UMaskedCurve 相同的方式
                // 线性回采；选区边缘没有相邻样本时不跨休止或指定版本补点。
                const int step = UCurve.interval;
                int shift = ((origin % step - phase) + 2 * step) % step;
                int tick = origin - shift;
                int first = FirstAt(tick);
                if (first == shapes.Length) return;
                var samples = new SmartPitch.Score.Sampler(shapes, axis, position, min, max, first);
                if (shift == 0) {
                    for (int i = 0; i < pitch.Length; i++, tick += step)
                        if (samples.Read(tick) is float value) pitch[i] += value;
                    return;
                }
                double fraction = (double)shift / step;
                float? left = samples.Read(tick);
                for (int i = 0; i < pitch.Length; i++) {
                    tick += step;
                    float? right = samples.Read(tick);
                    if (left is float a && right is float b) pitch[i] += (float)(a + fraction * (b - a));
                    left = right;
                }
            }
        }
    }
}
