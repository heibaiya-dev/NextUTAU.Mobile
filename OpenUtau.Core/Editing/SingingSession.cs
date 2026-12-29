using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>一个绘制点，位置相对当前音符，三种读数都是相对谱面的音分。</summary>
    public readonly record struct SingingSample(int Tick, float Original, float Guided, float WithManual);

    /// <summary>缺少可用乐句时展示谱面估算。拖动只更新当前音符，不启动模型或合成。</summary>
    public sealed record SingingPreview(bool Estimated, IReadOnlyList<SingingSample> Points);

    /// <summary>共用的演唱编辑草稿。切换音符保留本次改动，所有修改在确认时合成一条可撤销命令。</summary>
    public sealed class SingingSession {
        private readonly UProject project;
        private readonly UVoicePart part;
        private readonly UNote[] notes;
        private readonly PitchEditSnapshot snapshot;
        private readonly DocRevision revision;
        private readonly SingingShape[] original;
        private readonly SingingShape[] edits;
        private readonly bool[] dirty;
        private readonly bool tension, breath;
        private readonly RenderPhrase[] phrases;
        private readonly bool useRendered;
        private readonly ClassicLivePitch.Plan? live;
        private readonly UMaskedCurve? rendered;
        private readonly bool hasManual;
        private int index;
        private PreviewSource? previewSource;
        private SingingPreview? preview;

        public event Action? Changed;
        public bool Chinese { get; }
        public string[] NoteLabels { get; }
        public string Notice { get; }
        public int ChangedNotes { get; private set; }
        public bool HasChanges => ChangedNotes != 0;
        public int SelectedAnchor { get; private set; } = -1;
        public IReadOnlyList<SingingAnchor> Anchors => Current.Anchors;
        public int Duration => Current.Duration;
        public int Precision => Current.Style.Precision;
        public int Energy => Current.Style.Energy;
        public bool LinkTone => CanLinkTone && Current.Style.LinkTone;
        public bool CanLinkTone => tension || breath;
        public int Tension => tension ? Current.Style.Tension : 0;
        public int Breath => breath ? Current.Style.Breath : 0;
        private SingingShape Current => edits[index];

        /// <summary>当前查看的音符，不改变钢琴卷帘中的选区。</summary>
        public int Index {
            get => index;
            set {
                if ((uint)value >= (uint)edits.Length || value == index) return;
                index = value;
                SelectedAnchor = -1;
                previewSource = null;
                Refresh();
            }
        }

        /// <summary>在界面线程捕获可见乐句、手绘音高、已选版本和目标音符。</summary>
        public SingingSession(UProject project, UVoicePart part, IReadOnlyCollection<UNote> selection, bool chinese = true) {
            this.project = project;
            this.part = part;
            Chinese = chinese;
            notes = PerformanceRetake.Targets(project, part, selection);
            // 只读 PITD，允许尚未绑定声库的谱面先设置约束。
            snapshot = new PitchEditSnapshot(project, part, notes, readOnly: true, captureVersion: true);
            revision = DocManager.Inst.Revision;
            hasManual = snapshot.Original is { IsEmpty: false };
            var track = project.tracks[part.trackNo];
            live = ClassicLivePitch.Capture(project, track, part);
            (tension, breath) = SingingPlan.ToneSupport(project, track);
            var bank = new SingingStore(part);
            original = [.. notes.Select(n => bank.Read(project, part, n))];
            edits = [.. original];
            dirty = new bool[edits.Length];
            NoteLabels = [.. notes.Select((n, i) => $"{i + 1}   ·   {MusicMath.GetToneName(n.tone)}   {n.lyric}")];
            lock (part) phrases = [.. part.renderPhrases.Where(p =>
                p.end >= part.position + notes[0].position && p.position - p.leading < part.position + notes[^1].End)];
            var graph = ExpressionGraphProgram.ForTrack(project, track);
            useRendered = graph?.UsesRenderedPitchBasis == true;
            if (useRendered) rendered = part.maskedCurves.Find(c => c.abbr == Expr.RPIT)?.Clone();
            List<string> hints = [];
            if (track.RendererSettings?.Renderer == null)
                hints.Add(chinese ? "尚未选择渲染器，控制会随工程保存。" : "No renderer selected. Controls will be saved with the project.");
            if (snapshot.PlaybackHint == PitchPlaybackHint.Disconnected)
                hints.Add(chinese ? "表情图未接入 PITD，音高控制不会参与播放。" : "The graph bypasses PITD, so pitch controls are inaudible.");
            else if (snapshot.PlaybackHint == PitchPlaybackHint.Override)
                hints.Add(chinese ? "选区存在 PITO 覆盖，播放时以表情图为准。" : "Pitch overrides in the graph may take priority.");
            else if (graph?.DrivesPitch == true)
                hints.Add(chinese ? "预览显示表情图处理前的音高。" : "Preview shows the pitch before expression graph processing.");
            if (!CanLinkTone)
                hints.Add(chinese ? "当前声库或渲染器只支持音高控制。" : "Only pitch is available for this singer or renderer.");
            else if (!tension || !breath)
                hints.Add(tension ? (chinese ? "音色仅联动张力。" : "Only tension is linked.")
                    : (chinese ? "音色仅联动气声。" : "Only breathiness is linked."));
            if (graph?.DrivesCurve(Expr.TENC) == true || graph?.DrivesCurve(Expr.BREC) == true)
                hints.Add(chinese ? "音色联动受表情图控制。" : "The expression graph controls the final tone.");
            Notice = string.Join(" ", hints);
        }

        /// <summary>只改变焦点，不触发求解。</summary>
        public void SelectAnchor(int selected) {
            int next = (uint)selected < (uint)Anchors.Count ? selected : -1;
            if (SelectedAnchor == next) return;
            SelectedAnchor = next;
            Changed?.Invoke();
        }

        /// <summary>同刻修改，近邻选中。最小间距保障两组插值采样互不干涉。</summary>
        public void AddAnchor(int tick, int cents) {
            tick = Math.Clamp(tick, 0, Duration - 1);
            int at = 0;
            while (at < Anchors.Count && Anchors[at].Tick < tick) ++at;
            int nearest = at == 0 || at < Anchors.Count && Anchors[at].Tick - tick < tick - Anchors[at - 1].Tick
                ? at : at - 1;
            if (nearest < Anchors.Count && Math.Abs(Anchors[nearest].Tick - tick) < SingingShape.MinSpacing) {
                if (Anchors[nearest].Tick != tick) { SelectAnchor(nearest); return; }
                SelectedAnchor = nearest;
                MoveAnchor(tick, cents);
                return;
            }
            var points = new List<SingingAnchor>(Anchors);
            points.Insert(at, new(tick, Math.Clamp(cents, -1200, 1200)));
            SelectedAnchor = at;
            Set(index, Current with { Anchors = [.. points] });
            Refresh();
        }

        /// <summary>拖动选中点，禁止跨越前后锚点或音符边界。</summary>
        public void MoveAnchor(int tick, int cents) {
            int i = SelectedAnchor;
            if ((uint)i >= (uint)Anchors.Count) return;
            int min = i == 0 ? 0 : Anchors[i - 1].Tick + SingingShape.MinSpacing;
            int max = i + 1 == Anchors.Count ? Duration - 1 : Anchors[i + 1].Tick - SingingShape.MinSpacing;
            var point = new SingingAnchor(Math.Clamp(tick, min, max), Math.Clamp(cents, -1200, 1200));
            if (point == Anchors[i]) { Changed?.Invoke(); return; }
            SingingAnchor[] points = [.. Anchors];
            points[i] = point;
            Set(index, Current with { Anchors = points });
            Refresh();
        }

        /// <summary>删除单个锚点并选中相邻点。</summary>
        public void DeleteAnchor() {
            if (SelectedAnchor < 0) return;
            var points = new List<SingingAnchor>(Anchors);
            points.RemoveAt(SelectedAnchor);
            SelectedAnchor = Math.Min(SelectedAnchor, points.Count - 1);
            Set(index, Current with { Anchors = [.. points] });
            Refresh();
        }

        /// <summary>清空本音锚点，保留二维演唱参数。</summary>
        public void ClearAnchors() {
            SelectedAnchor = -1;
            Set(index, Current with { Anchors = [] });
            Refresh();
        }

        /// <summary>两个轴独立连续变化，居中恢复原始演唱。</summary>
        public void SetPad(int precision, int energy) {
            var style = new SingingStyle(Math.Clamp(precision, -100, 100), Math.Clamp(energy, -100, 100),
                Current.Style.LinkTone);
            if (Current.Style == style) return;
            Set(index, Current with { Style = style });
            Refresh();
        }

        /// <summary>取消联动后只改变音高，不擦除张力或气声原曲线。</summary>
        public void SetLinkTone(bool enabled) {
            if (!CanLinkTone || LinkTone == enabled) return;
            Set(index, Current with { Style = Current.Style with { LinkTone = enabled } });
            Refresh();
        }

        /// <summary>只复制本音的风格，不替换选区中其它音符的音高锚点。</summary>
        public void CopyStyleToSelection() {
            var style = Current.Style;
            for (int i = 0; i < edits.Length; i++)
                if (edits[i].Style != style) Set(i, edits[i] with { Style = style });
            Changed?.Invoke();
        }

        /// <summary>恢复本音的无约束状态，现有版本与手绘偏移仍然有效。</summary>
        public void ResetNote() {
            SelectedAnchor = -1;
            Set(index, Current with { Style = SingingStyle.Neutral, Anchors = [] });
            Refresh();
        }

        /// <summary>仅清除选择范围内的两类演唱控制。</summary>
        public void ResetSelection() {
            SelectedAnchor = -1;
            for (int i = 0; i < edits.Length; i++)
                Set(i, edits[i] with { Style = SingingStyle.Neutral, Anchors = [] });
            Refresh();
        }

        private void Set(int i, SingingShape next) {
            var before = original[i];
            bool changed = (before.Style != next.Style && !(before.Style.IsNeutral && next.Style.IsNeutral)) ||
                !before.Anchors.AsSpan().SequenceEqual(next.Anchors);
            edits[i] = next;
            if (dirty[i] == changed) return;
            dirty[i] = changed;
            ChangedNotes += changed ? 1 : -1;
        }

        private void Refresh() {
            preview = null;
            Changed?.Invoke();
        }

        /// <summary>确认时重新核对编辑目标。整个选区只产生一个撤销步骤，取消时不必回滚。</summary>
        public AssistantToolResult Apply() {
            if (!HasChanges) return AssistantToolResult.Success(Chinese ? "演唱设置没有变化。" : "No changes.");
            if (DocManager.Inst.Revision != revision || !snapshot.IsCurrent(writable: false))
                return PitchEditSnapshot.Stale();
            SingingShape[] modified = [.. edits.Where((_, i) => dirty[i])];
            string message = Chinese ? $"已调整 {modified.Length} 个音符的演唱，手绘音高与版本均已保留。"
                : $"Updated {modified.Length} notes. Hand-drawn pitch and takes are preserved.";
            return ToolContext.Run(() => new ToolBuild(message, SingingStore.Build(part, modified)));
        }

        /// <summary>只在切换音符时读取冻结乐句，拖动时复用工作数组。</summary>
        public SingingPreview Preview() {
            if (preview != null) return preview;
            previewSource ??= new PreviewSource(this);
            return preview = previewSource.Draw(Current);
        }

        private sealed class PreviewSource {
            private readonly int origin;
            private readonly float[] musical, initial, guided;
            private readonly int[] manual;
            private readonly bool estimated;
            private const int Step = UCurve.interval;

            internal PreviewSource(SingingSession session) {
                var shape = session.Current;
                var note = session.notes[session.index];
                // 子乐句可能携带邻音上下文，取覆盖当前音符最长的实际发声区间。
                RenderPhrase? chosen = null;
                int best = 0;
                int absolute = session.part.position + shape.Start;
                foreach (var phrase in session.phrases) {
                    int duration = Math.Min(absolute + shape.Duration, phrase.end) - Math.Max(absolute, phrase.position - phrase.leading);
                    if (duration > best && phrase.notes.Any(n => phrase.position + n.position == absolute &&
                            n.duration == shape.Duration && Math.Abs(n.adjustedTone * 100 - shape.Center) < .1f)) {
                        chosen = phrase;
                        best = duration;
                    }
                }
                int start = chosen == null ? shape.Start : chosen.position - chosen.leading - session.part.position;
                int first = (int)Math.Ceiling((shape.Start - (double)start) / Step);
                origin = start + first * Step;
                int count = (shape.End - 1 - origin) / Step + 1;
                musical = new float[count];
                initial = new float[count];
                guided = new float[count];
                manual = new int[count];
                var reader = session.snapshot.ReadFrom(origin);
                for (int i = 0; i < count; i++) {
                    int tick = origin + i * Step;
                    if (session.useRendered) {
                        musical[i] = session.rendered != null && session.rendered.TrySample(tick, out float pitch) &&
                            float.IsFinite(pitch) ? pitch : shape.Center;
                    } else if (chosen != null && (uint)(i + first) < (uint)chosen.pitchWithoutVersion.Length) {
                        musical[i] = chosen.pitchWithoutVersion[i + first];
                    } else {
                        estimated = true;
                        float baseTone = shape.Center;
                        if (shape.HasVibrato && shape.LengthMs > 0)
                            baseTone = 100 * note.vibrato.Evaluate((tick - shape.Start) / (float)shape.Duration,
                                (float)(note.vibrato.period / shape.LengthMs), note).Y;
                        if (note.pitch?.data.Count > 0)
                            baseTone += (float)(note.pitch.Sample(session.project, session.part, note, tick) ?? 0);
                        musical[i] = float.IsFinite(baseTone) ? baseTone : shape.Center;
                    }
                    initial[i] = musical[i];
                    if (session.snapshot.VersionBasis is { } take && take.TrySample(tick, out float offset) &&
                        float.IsFinite(offset)) initial[i] += offset;
                    if (session.hasManual) manual[i] = reader.Sample(tick);
                }
                session.live?.Apply(initial, origin);
            }

            internal SingingPreview Draw(SingingShape shape) {
                initial.CopyTo(guided, 0);
                shape.Apply(guided, musical, origin);
                // 长音只向画布提供有代表性的点。每桶保留两端和约束后、手绘后曲线的极值。
                int bucket = guided.Length <= 1536 ? 1 : (guided.Length + 255) / 256;
                List<SingingSample> points = new(Math.Min(guided.Length + 2, 1540));
                void Append(int i, int tick) => points.Add(new(tick, initial[i] - shape.Center,
                    guided[i] - shape.Center, guided[i] - shape.Center + manual[i]));
                if (origin > shape.Start) Append(0, 0);
                Span<int> picks = stackalloc int[6];
                int anchorIndex = 0;
                for (int i = 0; i < guided.Length; i += bucket) {
                    int tick = origin - shape.Start + i * Step;
                    if (bucket == 1) { Append(i, tick); continue; }
                    int end = Math.Min(guided.Length, i + bucket);
                    picks.Fill(i);
                    picks[5] = end - 1;
                    for (int j = i + 1; j < end; ++j) {
                        if (guided[j] < guided[picks[1]]) picks[1] = j;
                        if (guided[j] > guided[picks[2]]) picks[2] = j;
                        float result = guided[j] + manual[j];
                        if (result < guided[picks[3]] + manual[picks[3]]) picks[3] = j;
                        if (result > guided[picks[4]] + manual[picks[4]]) picks[4] = j;
                    }
                    // 超长音也保留每个锚点两侧的支撑帧，不能让抽稀后的折线偏离目标。
                    picks.Sort();
                    int next = 0;
                    for (int j = i; j < end; j++) {
                        int time = origin - shape.Start + j * Step;
                        while (anchorIndex < shape.Anchors.Length && shape.Anchors[anchorIndex].Tick <= time - Step)
                            anchorIndex++;
                        if (next < picks.Length && picks[next] == j ||
                            anchorIndex < shape.Anchors.Length && shape.Anchors[anchorIndex].Tick < time + Step)
                            Append(j, time);
                        while (next < picks.Length && picks[next] == j) next++;
                    }
                }
                if (points[^1].Tick < shape.Duration - 1) Append(guided.Length - 1, shape.Duration - 1);
                return new(estimated, points);
            }
        }
    }
}
