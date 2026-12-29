using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>保留用户的表情图和覆盖音高，只提示可能影响试听的路由。</summary>
    public enum PitchPlaybackHint { None, Disconnected, Override }

    /// <summary>只在界面线程抓取和提交。绘制与公式计算只读不可变的音符数据、时间轴和原曲线副本。</summary>
    internal sealed class PitchEditSnapshot {
        internal readonly record struct Note(UNote Source, int Start, int End, double Tone, bool Vibrato,
                bool Selected, bool Overlaps, bool Extender, bool StandardBend, float BendEndMs) {
            /// <summary>冻结音高生成所需的数值，实时和手动生成共用同一套弯音与延音判定。</summary>
            internal static Note Capture(UNote note, bool selected, bool overlaps) => new(note,
                note.position, note.End, note.AdjustedTone, note.vibrato is { length: > 0 }, selected, overlaps,
                note.lyric?.StartsWith('+') == true, IsStandardBend(note), BendEnd(note));

            // 只调整原生的对称 80 ms 滑音。自由滑音、自定时长、多点和其他形状保留原来的走向。
            internal static bool IsStandardBend(UNote note) => note.pitch is {
                snapFirst: true, data: [{ X: -40, shape: PitchPointShape.io }, { X: 40, Y: 0 }]
            };

            /// <summary>只记录最后一次偏离谱面后回稳的时刻，防止自动尾颤覆盖用户画出的持音或收尾。</summary>
            internal static float BendEnd(UNote note)
            {
                if (IsStandardBend(note) || note.pitch?.data is not { Count: > 0 } points) return 0;
                if (points[^1].Y != 0) return float.PositiveInfinity;
                for (int i = points.Count - 2; i >= 0; i--)
                {
                    if (points[i].Y != 0) return Math.Max(0, points[i + 1].X);
                }
                return 0;
            }

            internal bool IsCurrent(UNote live) => ReferenceEquals(live, Source) && live.position == Start
                && live.End == End && live.AdjustedTone == Tone && (live.vibrato is { length: > 0 }) == Vibrato
                && (live.lyric?.StartsWith('+') == true) == Extender && IsStandardBend(live) == StandardBend
                && BendEnd(live) == BendEndMs;
        }

        internal const int MaxTicks = 500_000;
        readonly UProject project;
        readonly UVoicePart part;
        readonly UTrack track;
        readonly int trackNo;
        readonly IRenderer? renderer;
        readonly USinger? singer;
        readonly (int position, double bpm)[] tempos;
        readonly (int bar, int beats, int unit)[] signatures;

        internal readonly int Position, Duration, Min, Max, Baseline, PartIndex;
        internal readonly UExpressionDescriptor Descriptor;
        internal readonly UCurve? Original;
        private readonly UMaskedCurve? activeVersion;
        private readonly UMaskedCurve? liveControl;
        internal bool LiveEnabled => liveControl?.abbr == ClassicLivePitch.Key;
        private readonly UMaskedCurve[]? singingControls;
        internal readonly UMaskedCurve? VersionBasis;
        internal UVoicePart Part => part;
        internal readonly TimeAxis Axis;
        internal readonly Note[] Notes;
        internal readonly Dictionary<int, Articulation>? Articulations;

        /// <summary>音节的实际发声位置和交叉淡化后的辅音时长。只使用已验证的音素，不解析语言或别名。</summary>
        internal readonly record struct Articulation(int OffsetTicks, double LeadMs);

        internal static Dictionary<int, Articulation> CaptureArticulations(UVoicePart part) {
            Dictionary<int, Articulation> result = [];
            if (!part.PhonemesUpToDate) return result;
            foreach (var phone in part.phonemes) {
                if (phone is not { Error: false, Parent: { } note, Duration: > 0 }) continue;
                int offset = phone.position - note.position;
                // VC 可能提前到上一拍。取离谱面起点最近的本字音素，排除远端收尾音。
                if (Math.Abs((long)offset) > note.duration * .45 ||
                        result.TryGetValue(note.position, out var old) && Math.Abs(old.OffsetTicks) <= Math.Abs(offset)) continue;
                double lead = phone.preutter - phone.overlap;
                if (double.IsFinite(lead)) result[note.position] = new(offset, Math.Clamp(lead, 0, 140));
            }
            return result;
        }

        readonly string key;
        internal readonly bool DrivenByGraph;
        internal readonly bool UsesBend;
        internal readonly PitchPlaybackHint PlaybackHint;
        internal string PlaybackNotice => PlaybackHint switch {
            PitchPlaybackHint.Disconnected => " 当前表情图的音高输出未接入 PITD，播放不会使用这条线。",
            PitchPlaybackHint.Override => " 目标范围含 PITO，表情图可能优先使用覆盖音高。",
            _ => string.Empty,
        };

        internal PitchEditSnapshot(UProject project, UVoicePart part, IReadOnlyCollection<UNote>? selection,
                bool readOnly = false, (int Start, int End)? range = null, string key = Expr.PITD,
                bool captureVersion = false, bool captureArticulations = false) {
            if (captureArticulations) Articulations = CaptureArticulations(part);
            this.project = project;
            this.part = part;
            this.key = key;
            PartIndex = project.parts.IndexOf(part);
            trackNo = part.trackNo;
            if (PartIndex < 0 || (uint)trackNo >= (uint)project.tracks.Count)
                throw new ArgumentException("目标声乐片段不在当前工程中。");
            track = project.tracks[trackNo];
            renderer = track.RendererSettings?.Renderer;
            singer = track.Singer;
            if (!readOnly && key == Expr.TENC && PitchCapabilities.UsesExternalResampler(track))
                throw new ArgumentException(PitchCapabilities.ExternalHint);
            if (!track.TryGetExpDescriptor(project, key, out var descriptor) || descriptor.type != UExpressionType.Curve
                    || !readOnly && !SupportsCurve(descriptor))
                throw new ArgumentException(key == Expr.TENC ? "当前音源或渲染器不支持 TENC 张力曲线。"
                    : "当前音源或渲染器不支持 PITD 音高偏移曲线。");
            Descriptor = descriptor;
            if (!float.IsFinite(descriptor.min) || !float.IsFinite(descriptor.max)
                    || Math.Ceiling(descriptor.min) > Math.Floor(descriptor.max)
                    || descriptor.min < -100_000 || descriptor.max > 100_000)
                throw new ArgumentException($"{key.ToUpperInvariant()} 参数范围无效。");
            Min = (int)Math.Ceiling(descriptor.min);
            Max = (int)Math.Floor(descriptor.max);
            Baseline = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, key);
            if (Baseline < Min || Baseline > Max) throw new ArgumentException($"{key.ToUpperInvariant()} 默认值超出参数范围。");
            Position = part.position;
            Duration = part.Duration;
            if (selection != null && selection.Count is < 1 or > SmartPitch.MaxNotes)
                throw new ArgumentException($"每次请选择 1–{SmartPitch.MaxNotes} 个音符，较长的片段可分批处理。");

            var selected = selection?.ToHashSet();
            var ordered = ToolContext.OrderedNotes(part);
            Notes = new Note[ordered.Length];
            int previousEnd = int.MinValue, count = 0;
            long ticks = 0;
            for (int i = 0; i < Notes.Length; i++) {
                var note = ordered[i];
                bool chosen = selected?.Contains(note) == true;
                bool overlaps = previousEnd > note.position || i + 1 < Notes.Length && ordered[i + 1].position < note.End;
                Notes[i] = Note.Capture(note, chosen, overlaps);
                previousEnd = Math.Max(previousEnd, note.End);
                if (!chosen) continue;
                count++;
                ticks += Math.Max(0L, (long)note.End - note.position);
            }
            if (selected != null && count != selected.Count) throw new ArgumentException("选区包含不在目标片段中的音符。");
            if (ticks > MaxTicks) throw new ArgumentException("音符总时长过长，请分批处理。");
            Original = part.curves.Find(curve => curve.abbr == key)?.Clone();
            if (key == Expr.PITD) {
                activeVersion = PitchTakes.Active(part);
                liveControl = part.maskedCurves.Find(ClassicLivePitch.IsControl);
                if (SingingStore.HasControls(part)) singingControls = SingingStore.Snapshot(part);
                if ((!readOnly || captureVersion) && selection != null) VersionBasis = activeVersion?.Clone();
            }
            Axis = project.timeAxis.Clone();
            tempos = [.. project.tempos.Select(t => (t.position, t.bpm))];
            signatures = [.. project.timeSignatures.Select(t => (t.barPosition, t.beatPerBar, t.beatUnit))];
            var graph = ExpressionGraphProgram.ForTrack(project, track);
            UsesBend = graph?.DrivesPitch != true || graph.PitchReadsBend;
            DrivenByGraph = graph?.DrivesCurve(key) == true;
            PlaybackHint = key == Expr.PITD ? CheckPlayback(graph, range) : PitchPlaybackHint.None;
        }

        PitchPlaybackHint CheckPlayback(ExpressionGraphProgram? graph, (int Start, int End)? range) {
            if (graph?.DrivesPitch != true) return PitchPlaybackHint.None;
            if (!graph.PitchReadsCurve(Expr.PITD)) return PitchPlaybackHint.Disconnected;
            if (!graph.PitchReadsCurve(Expr.PITO)) return PitchPlaybackHint.None;
            var runs = part.maskedCurves?.Find(c => c.abbr == Expr.PITO)?.runs;
            if (runs == null || runs.Count == 0) return PitchPlaybackHint.None;
            int i = 0;
            bool Covered(int start, int end) {
                while (i < runs.Count && (runs[i].ys.Length == 0 || runs[i].End < start)) i++;
                return i < runs.Count && runs[i].x < end;
            }
            bool covered = range is { } span ? Covered(span.Start, span.End)
                : Notes.Any(n => n.Selected && Covered(n.Start, n.End));
            return covered ? PitchPlaybackHint.Override : PitchPlaybackHint.None;
        }

        bool SupportsCurve(UExpressionDescriptor descriptor) =>
            (key == Expr.PITD && singer is not { Found: true } || renderer?.SupportsExpression(descriptor) == true)
            && (key != Expr.TENC || !PitchCapabilities.UsesExternalResampler(track))
            && DiffSingerUtils.IsExpressionAvailable(singer, key);

        internal int Sample(int tick) => Original?.Sample(tick, Baseline) ?? Baseline;
        internal PitchCurveReader ReadFrom(int start) => new(CollectionsMarshal.AsSpan(Original?.xs),
            CollectionsMarshal.AsSpan(Original?.ys), default, Baseline, start);
        internal double AtMs(int tick) => Axis.TickPosToMsPos((double)Position + tick);

        /// <summary>本地会话只保留首个区间的缩略图。每小段按时间取最高和最低点，不漏掉窄峰。</summary>
        internal SmartPitchPreview? ToolPreview(UCurve? curve, int start, int end, int index, bool dryRun, int? seed = null) {
            if (end - start < 2) return null;
            int count = Math.Min(4096, end - start);
            int stride = (count + 39) / 40;
            List<PitchPreviewPoint> points = new(82);
            int Offset(int x) => (curve?.Sample(x, Baseline) ?? Baseline) - Baseline;
            void Append(int x) {
                if (points.Count == 0 || points[^1].Tick != x) points.Add(new PitchPreviewPoint(x, Offset(x)));
            }
            Append(start);
            for (int i = 0; i < count; i += stride) {
                int low = start + i, high = low;
                int min = Offset(low), max = min;
                for (int j = i + 1; j < Math.Min(i + stride, count); j++) {
                    int y = Offset(start + j);
                    if (y < min) { min = y; low = start + j; }
                    if (y > max) { max = y; high = start + j; }
                }
                Append(Math.Min(low, high));
                Append(Math.Max(low, high));
            }
            Append(start + count - 1);
            return new SmartPitchPreview(index, points.Max(p => Math.Abs(p.Cents)), end - start > count, points, dryRun, seed);
        }

        /// <summary>检查两端的插值和区间内的所有锚点，包括窄到不足一个采样步长的手绘峰值。</summary>
        internal bool HasCurve(int start, int end) {
            if (Original == null) return false;
            if (Sample(start) != Baseline || Sample(end - 1) != Baseline) return true;
            int i = Original.xs.BinarySearch(start);
            if (i < 0) i = ~i;
            for (; i < Original.xs.Count && Original.xs[i] < end; i++)
                if (Original.ys[i] != Baseline) return true;
            return false;
        }

        internal bool SameCurve(UCurve? other) => Original == null || other == null ? Original == other
            : Original.xs.SequenceEqual(other.xs) && Original.ys.SequenceEqual(other.ys);

        /// <summary>对比后台任务启动时的目标、节奏和曲线。只读结果也不能来自已经切走的工程。</summary>
        internal bool IsCurrent(bool writable) {
            var before = part.curves.Find(c => c.abbr == key);
            if (key == Expr.PITD && (!ReferenceEquals(activeVersion, PitchTakes.Active(part)) ||
                    !ReferenceEquals(liveControl, part.maskedCurves.Find(ClassicLivePitch.IsControl)))) return false;
            if (key == Expr.PITD && (singingControls != null
                    ? !singingControls.SequenceEqual(part.maskedCurves.Where(SingingStore.Owns))
                    : SingingStore.HasControls(part))) return false;
            if (!ReferenceEquals(project, DocManager.Inst.Project) || project.parts.IndexOf(part) != PartIndex
                    || part.Duration != Duration || part.position != Position || part.trackNo != trackNo
                    || (uint)trackNo >= (uint)project.tracks.Count || !ReferenceEquals(project.tracks[trackNo], track)
                    || !ReferenceEquals(track.RendererSettings?.Renderer, renderer) || !ReferenceEquals(track.Singer, singer)
                    || !track.TryGetExpDescriptor(project, key, out var current) || !ReferenceEquals(Descriptor, current)
                    || current.type != UExpressionType.Curve || writable && !SupportsCurve(current)
                    || Min != Math.Ceiling(current.min) || Max != Math.Floor(current.max)
                    || Baseline != ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, key)
                    || !tempos.SequenceEqual(project.tempos.Select(t => (t.position, t.bpm)))
                    || !signatures.SequenceEqual(project.timeSignatures.Select(t => (t.barPosition, t.beatPerBar, t.beatUnit)))
                    || Notes.Length != part.notes.Count || !SameCurve(before)) return false;
            var graph = ExpressionGraphProgram.ForTrack(project, track);
            if (key == Expr.PITD && UsesBend != (graph?.DrivesPitch != true || graph.PitchReadsBend)) return false;
            if (DrivenByGraph != (graph?.DrivesCurve(key) == true)) return false;
            if (Articulations != null && !Articulations.SequenceEqual(CaptureArticulations(part))) return false;
            var live = ToolContext.OrderedNotes(part);
            for (int i = 0; i < Notes.Length; i++) if (!Notes[i].IsCurrent(live[i])) return false;
            return true;
        }

        internal static AssistantToolResult Stale() =>
            AssistantToolResult.Failure("计算期间工程、音符、节奏或曲线发生变化，请重新读取后再试。未修改工程。");

        /// <summary>只在原目标、节奏、音符和曲线仍然一致时，作为一个可撤销命令提交。</summary>
        internal AssistantToolResult Commit(UCurve curve, IReadOnlyList<ExpressionCurveShape> shapes, string summary) {
            if (!IsCurrent(writable: true)) return Stale();
            var before = part.curves.Find(c => c.abbr == key);
            AssistantPartActivityCapture.Current?.CurveShapes(shapes);
            return ToolContext.Run(() => new ToolBuild(summary + PlaybackNotice,
                ExpressionCurveEdit.Replace(part, before, curve, shapes[0].Start)));
        }
    }
}
