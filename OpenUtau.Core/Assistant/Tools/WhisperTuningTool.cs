using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.DiffSinger;
using Expr = OpenUtau.Core.Format.Ustx;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Tools {
    internal sealed class ApplyWhisperTuningTool : AssistantToolBase {
        public override AssistantToolSpec Spec { get; } = new("apply_whisper_tuning", AssistantToolCategory.Tuning, "耳语调音",
            "为选中音符应用柔和气声：保留大部分 VOIC，仅适度降低 NORM、TENC 并增加 BREC；不支持的参数会跳过。"
            + "仅在用户明确需要补音量时传 vol_boost。默认只改所选音符，整段必须显式指定。",
            """{"type":"object","properties":{"all":{"type":"boolean","description":"仅当用户明确要求整段时设为 true"},"vol_boost":{"type":"number","minimum":0,"maximum":100,"description":"给目标音素原有 VOL 加多少点，默认不改，建议小幅增加并试听"}},"additionalProperties":false}""");

        protected override AssistantToolResult InvokeCore(JsonElement arguments) {
            double boost = ToolArgs.GetDoubleOrNull(arguments, "vol_boost") ?? 0;
            if (!double.IsFinite(boost) || boost < 0 || boost > 100) throw new AssistantToolException("VOL 增量须在 0 到 100 之间。");
            var (project, part, notes) = WorkflowSelection.Read(arguments, requireNotes: true);
            if (notes.Count == 0 || notes.Count > ToolContext.MaxNotesPerCall)
                throw new AssistantToolException($"请选中 1–{ToolContext.MaxNotesPerCall} 个音符，必要时分批处理。");
            if ((uint)part.trackNo >= (uint)project.tracks.Count) throw new AssistantToolException("当前片段的音轨无效。");
            var track = project.tracks[part.trackNo];
            if (track.Singer is not { Found: true, Loaded: true } singer || track.RendererSettings?.Renderer is not { } renderer
                    || renderer is SineRenderer)
                throw new AssistantToolException("当前轨道没有就绪的音源和渲染器，请先在音轨设置中配置。");

            return ToolContext.Run(() => {
                var applied = new List<string>();
                var skipped = new List<string>();
                var changes = new List<UCommand>();
                bool TryDescriptor(string abbr, UExpressionType kind, out UExpressionDescriptor descriptor) {
                    if (track.TryGetExpDescriptor(project, abbr, out descriptor) && descriptor.type == kind
                            && (abbr != Expr.TENC || !Editing.PitchCapabilities.UsesExternalResampler(track))
                            && renderer.SupportsExpression(descriptor) && DiffSingerUtils.IsExpressionAvailable(singer, abbr)) return true;
                    skipped.Add(abbr.ToUpperInvariant());
                    return false;
                }
                // Anchor to the track baseline, not the already edited notes: applying this preset
                // again must not progressively mute the voice or keep adding breathiness.
                float Target(UExpressionDescriptor desc, float limit, float amount) {
                    float baseline = ExpressionDefaultResolver.GetEffectiveDefault(project, track, desc.abbr);
                    return baseline + (limit - baseline) * amount;
                }
                var intervals = ExpressionCurveEdit.NoteRanges(notes, part.Duration);
                if (intervals.Count == 0) throw new AssistantToolException("选中的音符没有可用的曲线区间。");
                foreach (string abbr in new[] { Expr.VOIC, Expr.BREC, Expr.TENC }) {
                    if (!TryDescriptor(abbr, UExpressionType.Curve, out var desc)) continue;
                    // Curve values must be representable integers in the descriptor range.
                    int min = (int)Math.Ceiling(desc.min), max = (int)Math.Floor(desc.max);
                    if (min > max) { skipped.Add(abbr.ToUpperInvariant()); continue; }
                    float limit = abbr == Expr.BREC ? desc.max : desc.min;
                    int value = Math.Clamp((int)MathF.Round(Target(desc, limit, abbr == Expr.VOIC ? .25f : .20f)), min, max);
                    changes.Add(ExpressionCurveEdit.Paint(project, track, part, desc, intervals, value));
                    applied.Add($"{abbr.ToUpperInvariant()}={value}");
                }
                if (TryDescriptor(Expr.NORM, UExpressionType.Numerical, out var norm)) {
                    float value = Math.Clamp(MathF.Round(Target(norm, norm.min, .20f)), norm.min, norm.max);
                    changes.Add(new WhisperNoteExpressionCommand(project, track, part, notes, norm, (_, _) => value));
                    applied.Add($"NORM={ToolArgs.Format(value)}");
                }
                if (boost > 0 && TryDescriptor(Expr.VOL, UExpressionType.Numerical, out var vol)) {
                    float fallback = ExpressionDefaultResolver.GetEffectiveDefault(project, track, Expr.VOL);
                    changes.Add(new WhisperNoteExpressionCommand(project, track, part, notes, vol,
                        (note, index) => (float)Math.Clamp((note.phonemeExpressions.FirstOrDefault(exp => exp.abbr == Expr.VOL && exp.index == index)?.value
                            ?? fallback) + boost, vol.min, vol.max)));
                    applied.Add($"VOL +{ToolArgs.Format(boost)}（不超过上限）");
                }
                if (changes.Count == 0) throw new AssistantToolException($"当前渲染器或音源不支持这些耳语参数：{string.Join("、", skipped)}。");
                string summary = $"已对 {notes.Count} 个音符应用柔和耳语调音：{string.Join("、", applied)}。";
                if (skipped.Count != 0) summary += $" 当前渲染器、音源或表情不支持，已跳过：{string.Join("、", skipped)}。";
                if (boost == 0) summary += " VOL 未改；请试听，偏小再补。";
                return new ToolBuild(summary, changes);
            });
        }

        sealed class WhisperNoteExpressionCommand : ExpCommand {
            readonly UProject project;
            readonly UTrack track;
            readonly UNote[] notes;
            readonly UExpression[][] before;
            readonly float?[][] after;
            public WhisperNoteExpressionCommand(UProject project, UTrack track, UVoicePart part,
                    List<UNote> notes, UExpressionDescriptor descriptor, Func<UNote, int, float> value) : base(part) {
                this.project = project; this.track = track; this.notes = notes.ToArray(); Key = descriptor.abbr;
                before = notes.Select(note => note.phonemeExpressions.Where(exp => exp.abbr == Key).Select(exp => exp.Clone()).ToArray()).ToArray();
                after = notes.Select(note => Enumerable.Range(0, note.phonemeIndexes.LastOrDefault() + 1)
                    .Select(index => (float?)value(note, index)).ToArray()).ToArray();
            }
            public override string ToString() => "Whisper expression " + Key;
            public override void Execute() {
                for (int i = 0; i < notes.Length; i++) notes[i].SetExpression(project, track, Key, after[i]);
            }
            public override void Unexecute() {
                for (int i = 0; i < notes.Length; i++) {
                    var expressions = notes[i].phonemeExpressions;
                    expressions.RemoveAll(exp => exp.abbr == Key);
                    expressions.AddRange(before[i].Select(exp => exp.Clone()));
                }
            }
        }
    }
}
