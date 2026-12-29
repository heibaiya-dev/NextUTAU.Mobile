using System;
using System.Collections.Generic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>相对音符起点的 tick 与相对谱面音高的音分。音符移调后仍保留同一演唱意图。</summary>
    public readonly record struct SingingAnchor(int Tick, int Cents);

    /// <summary>横轴为音准收束程度，纵轴为演唱力度。零点在任意声库上都不改变原有输入。</summary>
    internal readonly record struct SingingStyle(int Precision, int Energy, bool LinkTone) {
        internal static readonly SingingStyle Neutral = new(0, 0, true);
        internal bool IsNeutral => Precision == 0 && Energy == 0;
        internal int Tension => LinkTone ? (int)Math.Round(Energy * .16 + Precision * .035) : 0;
        internal int Breath => LinkTone ? (int)Math.Round(-Energy * .11 - Precision * .06) : 0;
    }

    /// <summary>一个音符的冻结控制数据。渲染线程与编辑器预览使用同一算法，输入不含手绘 PITD。</summary>
    internal sealed record SingingShape(int Start, int Duration, float Center, double LengthMs,
            bool HasVibrato, SingingStyle Style, SingingAnchor[] Anchors) {
        internal const int Step = UCurve.interval;
        internal const int MinSpacing = 2 * Step;
        internal int End => Start + Duration;
        internal bool IsEmpty => Style.IsNeutral && Anchors.Length == 0;
        internal bool ConnectedIn { get; init; }
        internal bool ConnectedOut { get; init; }
        internal bool Extender { get; init; }
        internal float InStep { get; init; }
        internal float OutStep { get; init; }
        private static double Smooth(double value) {
            double t = Math.Clamp(value, 0, 1);
            return t * t * (3 - 2 * t);
        }
        private static double Arch(double u, double peak) => u is <= 0 or >= 1 ? 0 :
            u <= peak ? Smooth(u / peak) : Smooth((1 - u) / (1 - peak));

        /// <summary>让气声和张力在音符两端回到原曲线，短音不引入台阶。</summary>
        internal float ToneWeight(int tick) {
            double edge = Math.Max(1, Duration * Math.Min(.28, 58 / Math.Max(1, LengthMs)));
            return (float)Smooth(Math.Min(tick - Start, End - tick) / edge);
        }

        /// <summary>沿时间轴单次扫描。校准只影响生成偏移，手调弯音、颤音及 MOD+ 保留。</summary>
        internal void Apply(Span<float> pitch, ReadOnlySpan<float> basis, int origin) {
            if (pitch.Length == 0 || IsEmpty) return;
            int first = Math.Max(0, (int)Math.Ceiling((Start - (double)origin) / Step));
            int last = Math.Min(pitch.Length - 1, (int)Math.Floor((End - 1d - origin) / Step));
            if (last < first) return;
            if (!Style.IsNeutral) {
                double x = Style.Precision / 100d, y = Style.Energy / 100d;
                double ms = Math.Max(1, LengthMs);
                double shape = Smooth((ms - 42) / 160);
                double gain = Math.Clamp(1 - (x >= 0 ? .78 : .23) * x + .19 * y, .08, 1.42);
                double freedom = Math.Max(0, -x);
                double precision = Math.Max(0, x);
                double attack = (-freedom * 19 - 13 * y) * shape * (Extender ? 0 : ConnectedIn ? .28 : 1);
                double drift = (freedom * 10 + y * (6 - 4 * precision)) * shape;
                double release = (-freedom * 10 + y * 6) * shape * (ConnectedOut ? .26 : 1);
                // 相邻异音只调整默认滑音的收束速度，左右两半在分界处回零。连音不再重复咬字。
                double slide = (.058 * x + .025 * y) * Smooth((ms - 36) / 97);
                double slideWidth = Math.Min(.42, 40 / ms);
                double width = Math.Min(.46, (98 - x * 32 + y * 10) / ms);
                double tailWidth = Math.Min(.36, (120 - x * 24) / ms);
                // 保留手动颤音，版本已有尾部变化时不再额外起颤。
                double depth = !HasVibrato && y > 0
                    ? 12 * y * (1 - .7 * Math.Max(x, 0)) * Smooth((ms - 760) / 320) : 0;
                double sustain = Math.Min(680, ms * .43);
                double tailStart = ms - 82 - sustain;
                if (depth > 0) {
                    for (int i = first; i <= last; i++) {
                        if (origin + i * Step - Start >= Duration * tailStart / ms && pitch[i] != basis[i]) {
                            depth = 0;
                            break;
                        }
                    }
                }
                for (int i = first; i <= last; i++) {
                    double u = (origin + (long)i * Step - Start) / (double)Duration;
                    double envelope = Smooth(Math.Min(u, 1 - u) * 10);
                    double delta = (pitch[i] - basis[i]) * (gain - 1) * envelope
                        + attack * Arch(u / width, .36)
                        + drift * Arch(u, .47 - .08 * x)
                        + release * Arch((1 - u) / tailWidth, .35)
                        + slide * (InStep * Arch(u / slideWidth, .42)
                            - OutStep * Arch((1 - u) / slideWidth, .42));
                    if (depth > 0) {
                        double t = (u * ms - tailStart) / sustain;
                        if (t is > 0 and < 1)
                            delta += depth * Smooth(t / .38) * Smooth((1 - t) / .23)
                                * Math.Sin(Math.Tau * t * sustain / (185 - 12 * y));
                    }
                    pitch[i] += (float)delta;
                }
            }
            if (Anchors.Length > 0) Constrain(pitch, origin, first, last);
        }

        /// <summary>
        /// 对已生成曲线的残差做平滑插值，保留锚点之间的细节。非网格锚点的两侧加相同残差，
        /// 因而线性回采仍精确经过目标；边缘只使用本音符内的样本，绝不改写相邻音符。
        /// </summary>
        private void Constrain(Span<float> pitch, int origin, int first, int last) {
            int support = Math.Max(2, (int)Math.Ceiling(Duration / (double)Step *
                Math.Min(.5, 185 / Math.Max(1, LengthMs))));
            int previous = -1;
            float prior = 0;
            foreach (var point in Anchors) {
                double index = (Start + (double)point.Tick - origin) / Step;
                if (index <= first - 1 || index >= last + 1) continue;
                index = Math.Clamp(index, first, last);
                int lo = (int)Math.Floor(index), hi = (int)Math.Ceiling(index);
                if (lo <= previous) continue;
                float predicted = pitch[lo] + (pitch[hi] - pitch[lo]) * (float)(index - lo);
                float residual = Center + point.Cents - predicted;
                if (!float.IsFinite(residual)) continue;
                int from = previous < 0 ? Math.Max(first, lo - support) : previous;
                for (int i = from + 1; i < lo; i++) {
                    double amount = Smooth((i - from) / (double)(lo - from));
                    pitch[i] += (float)(prior + (residual - prior) * amount);
                }
                pitch[lo] += residual;
                if (hi != lo) pitch[hi] += residual;
                previous = hi;
                prior = residual;
            }
            if (previous < 0) return;
            int until = Math.Min(last, previous + support);
            for (int i = previous + 1; i < until; i++)
                pitch[i] += (float)(prior * Smooth((until - i) / (double)(until - previous)));
        }
    }

    /// <summary>按片段冻结有演唱控制的音符，乐句仅遍历自身覆盖的部分。空工程不分配控制数组。</summary>
    internal sealed class SingingPlan {
        private readonly SingingShape[] shapes;
        private readonly ClassicLivePitch.Plan? live;
        internal readonly bool TensionEnabled;
        internal readonly bool BreathEnabled;

        private SingingPlan(SingingShape[] shapes, bool tension, bool breath, ClassicLivePitch.Plan? live) {
            this.shapes = shapes;
            this.live = live;
            TensionEnabled = tension;
            BreathEnabled = breath;
        }

        internal static (bool tension, bool breath) ToneSupport(UProject project, UTrack track) {
            if (PitchCapabilities.UsesExternalResampler(track)) return (false, false);
            bool Available(string key) => track.TryGetExpDescriptor(project, key, out var d) &&
                d.type == UExpressionType.Curve && track.RendererSettings?.Renderer?.SupportsExpression(d) == true &&
                DiffSingerUtils.IsExpressionAvailable(track.Singer, key);
            return (Available(Expr.TENC), Available(Expr.BREC));
        }

        internal static SingingPlan? Capture(UProject project, UTrack track, UVoicePart part) {
            var live = ClassicLivePitch.Capture(project, track, part);
            if (!SingingStore.HasControls(part)) return live == null ? null : new([], false, false, live);
            var bank = new SingingStore(part);
            List<SingingShape> selected = [];
            int priorEnd = int.MinValue;
            foreach (var note in part.notes) {
                bool invalid = note.position < priorEnd || note.duration <= 0 ||
                    note.Next != null && note.End > note.Next.position;
                priorEnd = Math.Max(priorEnd, note.End);
                if (invalid || !bank.HasData(note.position, note.End)) continue;
                var shape = bank.Read(project, part, note);
                if (!shape.IsEmpty) selected.Add(shape);
            }
            if (selected.Count == 0) return live == null ? null : new([], false, false, live);
            var (tension, breath) = ToneSupport(project, track);
            return new([.. selected], tension, breath, live);
        }

        private int FirstAt(int tick) {
            int lo = 0, hi = shapes.Length;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                if (shapes[mid].End <= tick) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        internal bool Intersects(int origin, int length) {
            if (live?.Intersects(origin, length) == true) return true;
            int i = FirstAt(origin);
            return i < shapes.Length && shapes[i].Start < origin + (long)length * UCurve.interval;
        }

        internal void ApplyPitch(float[] pitch, float[] basis, int origin) {
            // 实时层已跳过指定版本；之后再解控制点约束，手绘 PITD 仍由渲染器最后叠加。
            live?.Apply(pitch, origin);
            long limit = origin + (long)pitch.Length * UCurve.interval;
            int i = FirstAt(origin);
            for (; i < shapes.Length && shapes[i].Start < limit; i++)
                shapes[i].Apply(pitch, basis, origin);
        }

        private bool Enabled(string key) => key == Expr.TENC ? TensionEnabled : key == Expr.BREC && BreathEnabled;

        /// <summary>表情图使用相同的音色增量，后续是否采用该输入仍由图决定。</summary>
        internal float ToneOffset(string key, int tick) {
            if (!Enabled(key)) return 0;
            int i = FirstAt(tick);
            if (i == shapes.Length || tick < shapes[i].Start) return 0;
            var note = shapes[i];
            return (key == Expr.TENC ? note.Style.Tension : note.Style.Breath) * note.ToneWeight(tick);
        }

        internal void ApplyTone(UExpressionDescriptor descriptor, float[] curve, int origin) {
            if (!Enabled(descriptor.abbr)) return;
            for (int n = FirstAt(origin); n < shapes.Length; n++) {
                var note = shapes[n];
                int first = Math.Max(0, (int)Math.Ceiling((note.Start - (double)origin) / UCurve.interval));
                if (first >= curve.Length) break;
                int amount = descriptor.abbr == Expr.TENC ? note.Style.Tension : note.Style.Breath;
                if (amount == 0) continue;
                for (int i = first; i < curve.Length; i++) {
                    int tick = origin + i * UCurve.interval;
                    if (tick >= note.End) break;
                    curve[i] = Math.Clamp(curve[i] + note.ToneWeight(tick) * amount, descriptor.min, descriptor.max);
                }
            }
        }
    }
}
