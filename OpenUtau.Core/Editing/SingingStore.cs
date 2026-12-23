using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>
    /// 使用独立的稀疏分段曲线保存控制数据，无需注册新表情。锚点以片段 tick 定位，
    /// 风格和音色开关只在音符起点有值。仅解释本版本的四个键，保留其他图层。
    /// </summary>
    internal sealed class SingingStore {
        private const string Prefix = "nextutau.singing.v1.";
        internal const string AnchorKey = Prefix + "anchor";
        private const string PrecisionKey = Prefix + "precision";
        private const string EnergyKey = Prefix + "energy";
        private const string PitchOnlyKey = Prefix + "pitch-only";

        internal static bool Owns(UMaskedCurve curve) => curve.abbr is AnchorKey or PrecisionKey or EnergyKey or PitchOnlyKey;
        internal static bool HasControls(UVoicePart part) => part.maskedCurves.Exists(Owns);
        internal static UMaskedCurve[] Snapshot(UVoicePart part) => [.. part.maskedCurves.Where(Owns)];

        private readonly SortedList<int, int> anchors = new();
        private readonly Dictionary<int, int> precision = [];
        private readonly Dictionary<int, int> energy = [];
        private readonly HashSet<int> unlinked = [];

        internal SingingStore(UVoicePart part) {
            foreach (var curve in part.maskedCurves) {
                if (!Owns(curve)) continue;
                foreach (var run in curve.runs) {
                    for (int i = 0; i < run.ys.Length; i++) {
                        long at = run.x + (long)i * UMaskedCurve.interval;
                        if (at is < 0 or > int.MaxValue || !float.IsFinite(run.ys[i])) continue;
                        int tick = (int)at;
                        int limit = curve.abbr == AnchorKey ? 1200 : 100;
                        int value = (int)Math.Round(Math.Clamp(run.ys[i], -limit, limit));
                        switch (curve.abbr) {
                            case AnchorKey: anchors[tick] = value; break;
                            case PrecisionKey: precision[tick] = value; break;
                            case EnergyKey: energy[tick] = value; break;
                            case PitchOnlyKey: if (value != 0) unlinked.Add(tick); break;
                        }
                    }
                }
            }
        }

        private int LowerBound(int tick) {
            int lo = 0, hi = anchors.Count;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                if (anchors.Keys[mid] < tick) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        internal bool HasData(int start, int end) {
            if (precision.ContainsKey(start) || energy.ContainsKey(start)) return true;
            int i = LowerBound(start);
            return i < anchors.Count && anchors.Keys[i] < end;
        }

        internal SingingShape Read(UProject project, UVoicePart part, UNote note) {
            var guide = new List<SingingAnchor>();
            int start = note.position;
            for (int i = LowerBound(start); i < anchors.Count && anchors.Keys[i] < note.End; ++i) {
                int tick = anchors.Keys[i] - start;
                if (guide.Count == 0 || tick >= guide[^1].Tick + SingingShape.MinSpacing)
                    guide.Add(new(tick, anchors.Values[i]));
            }
            var style = new SingingStyle(precision.GetValueOrDefault(start), energy.GetValueOrDefault(start),
                !unlinked.Contains(start));
            bool connectedIn = note.Prev?.End == start;
            bool connectedOut = note.Next?.position == note.End;
            static float Interval(UNote left, UNote right) => PitchEditSnapshot.Note.IsStandardBend(right)
                ? Math.Clamp(100 * (right.AdjustedTone - left.AdjustedTone), -500, 500) : 0;
            return new(start, note.duration, note.AdjustedTone * 100,
                project.timeAxis.MsBetweenTickPos(part.position + start, part.position + note.End),
                note.vibrato is { length: > 0 }, style, [.. guide]) {
                ConnectedIn = connectedIn,
                ConnectedOut = connectedOut,
                Extender = note.lyric?.StartsWith('+') == true,
                InStep = connectedIn ? Interval(note.Prev!, note) : 0,
                OutStep = connectedOut ? Interval(note, note.Next!) : 0,
            };
        }

        /// <summary>一次扫描排除选区内的旧数据，加入草稿，未选中的空隙不参与插值。</summary>
        internal static SingingEdit Build(UVoicePart part, IReadOnlyCollection<SingingShape> updated) {
            var before = Snapshot(part);
            var data = new Dictionary<string, SortedDictionary<int, float>>();
            void Write(string key, int tick, float value) {
                if (!data.TryGetValue(key, out var points)) data[key] = points = [];
                points[tick] = value;
            }
            SingingShape[] ordered = [.. updated.OrderBy(n => n.Start)];
            foreach (var curve in before) {
                int k = 0;
                foreach (var run in curve.runs) {
                    for (int i = 0; i < run.ys.Length; i++) {
                        int tick = run.x + i * UMaskedCurve.interval;
                        while (k < ordered.Length && ordered[k].End <= tick) k++;
                        if (k == ordered.Length || tick < ordered[k].Start)
                            Write(curve.abbr, tick, run.ys[i]);
                    }
                }
            }
            foreach (var note in ordered) {
                foreach (var point in note.Anchors)
                    Write(AnchorKey, note.Start + point.Tick, point.Cents);
                if (note.Style.Precision != 0) Write(PrecisionKey, note.Start, note.Style.Precision);
                if (note.Style.Energy != 0) Write(EnergyKey, note.Start, note.Style.Energy);
                if (!note.Style.LinkTone && !note.Style.IsNeutral) Write(PitchOnlyKey, note.Start, 1);
            }
            List<UMaskedCurve> after = [];
            foreach (var (key, values) in data) {
                var curve = new UMaskedCurve(key);
                curve.SetSteps(values);
                after.Add(curve);
            }
            return new SingingEdit(part, before, [.. after], ordered[0].Start);
        }

        /// <summary>随移动、伸缩、删除命令保存控制点的旧位置。与宿主命令共用一次撤销。</summary>
        internal static SingingEdit? Retime(UVoicePart part, UNote[] notes, int move = 0, int resize = 0, bool remove = false) {
            if (notes.Length == 0 || !HasControls(part)) return null;
            var before = Snapshot(part);
            UNote[] sorted = notes.Length == 1 ? notes : [.. notes.OrderBy(n => n.position)];
            List<UMaskedCurve> after = new(before.Length);
            bool changed = false;
            foreach (var curve in before) {
                // 拖动会高频创建命令。跳过完全无关的层，未变化的采样段可直接与撤销快照共用。
                if (resize != 0 && curve.abbr != AnchorKey) { after.Add(curve); continue; }
                int k = 0, lastOwner = -1, lastAnchor = -1;
                List<UMaskedRun>? next = null;
                for (int r = 0; r < curve.runs.Count; r++) {
                    var run = curve.runs[r];
                    while (k < sorted.Length && sorted[k].End <= run.x) k++;
                    if (k == sorted.Length || run.End < sorted[k].position) {
                        next?.Add(run);
                        continue;
                    }
                    next ??= [.. curve.runs.Take(r)];
                    for (int i = 0; i < run.ys.Length; i++) {
                        int tick = run.x + i * UMaskedCurve.interval;
                        while (k < sorted.Length && sorted[k].End <= tick) k++;
                        if (k < sorted.Length && sorted[k].position <= tick) {
                            var note = sorted[k];
                            if (remove) { changed = true; continue; }
                            if (move != 0) { tick += move; changed = true; }
                            if (resize != 0 && curve.abbr == AnchorKey && note.duration > 1) {
                                int offset = tick - note.position;
                                int length = Math.Max(1, note.duration + resize - 1);
                                tick = note.position + (int)Math.Round(offset * (double)length / (note.duration - 1));
                                changed = true;
                                if (lastOwner == k) tick = Math.Max(tick, lastAnchor + SingingShape.MinSpacing);
                                if (tick > note.position + length) continue;
                                lastAnchor = tick;
                                lastOwner = k;
                            }
                        }
                        next.Add(new UMaskedRun { x = tick, ys = run.ys.Length == 1 ? run.ys : [run.ys[i]] });
                    }
                }
                if (next == null) { after.Add(curve); continue; }
                if (next.Count == 0) continue;
                // 时间移动可跨过未选中音符。只在真的改变前后顺序时排序。
                if (move != 0 || resize != 0) {
                    for (int r = 1; r < next.Count; r++) {
                        if (next[r - 1].x <= next[r].x) continue;
                        next.Sort((a, b) => a.x.CompareTo(b.x));
                        break;
                    }
                }
                after.Add(new UMaskedCurve(curve.abbr) { runs = next });
            }
            return changed ? new SingingEdit(part, before, [.. after], sorted[0].position) : null;
        }
    }

    /// <summary>钢琴卷帘中的目标位置。手绘偏移独立叠加，目标点标在约束后的音高上。</summary>
    public readonly record struct SingingTarget(UNote Note, int Tick, int Cents) {
        /// <summary>仅枚举视口内的控制点，重用调用方的列表。Tick 为片段内坐标。</summary>
        public static void Collect(UVoicePart part, double left, double right, List<SingingTarget> visible) {
            visible.Clear();
            var targets = part.maskedCurves.Find(c => c.abbr == SingingStore.AnchorKey);
            if (targets == null || right < left) return;
            int lo = 0, hi = targets.runs.Count;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                if (targets.runs[mid].End < left) lo = mid + 1;
                else hi = mid;
            }
            var notes = NoteRangeIndex.For(part).Candidates(left, right + 1);
            int note = 0;
            for (int i = lo; i < targets.runs.Count; i++) {
                var run = targets.runs[i];
                if (run.x > right) break;
                for (int j = 0; j < run.ys.Length; j++) {
                    int tick = run.x + j * UMaskedCurve.interval;
                    if (tick < left || !float.IsFinite(run.ys[j])) continue;
                    if (tick > right) break;
                    while (note < notes.Length && notes[note].End <= tick) note++;
                    if (note >= notes.Length) return;
                    if (tick < notes[note].position || notes[note].OverlapError) continue;
                    visible.Add(new(notes[note], tick, (int)Math.Round(Math.Clamp(run.ys[j], -1200, 1200))));
                }
            }
        }
    }

    /// <summary>只更换演唱控制层，撤销时保留其它音高版本、手绘曲线和图形覆盖。</summary>
    internal sealed class SingingEdit : ExpCommand {
        private readonly UMaskedCurve[] before, after;
        internal SingingEdit(UVoicePart part, UMaskedCurve[] before, UMaskedCurve[] after, int start) : base(part) {
            Key = Expr.PITD;
            this.before = before;
            this.after = after;
            EditStartTick = start;
        }
        public int? EditStartTick { get; }
        public override Pipeline.ImpactSet Impact => Pipeline.ImpactSet.CurvesOf(Part, Expr.PITD, Expr.TENC, Expr.BREC);
        public override ValidateOptions ValidateOptions => new() {
            Part = Part, SkipTiming = true, SkipPhoneme = true, SkipPhonemizer = true,
        };
        public override string ToString() => "调整演唱与音高约束";
        public override void Execute() => Apply(after);
        public override void Unexecute() => Apply(before);
        private void Apply(UMaskedCurve[] state) {
            Part.maskedCurves.RemoveAll(SingingStore.Owns);
            Part.maskedCurves.AddRange(state);
        }
    }
}
