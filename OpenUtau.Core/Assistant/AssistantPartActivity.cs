using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Assistant {
    /// <summary>One live voice part per successful call. Tick is relative to Part, even for deleted notes.</summary>
    public sealed record AssistantPartActivity(UProject Project, UVoicePart Part, IReadOnlyList<UNote> Notes,
        int? Tick, string ToolName, string AgentId, string AgentName, string? SessionId, bool IsEdit);

    internal readonly record struct AssistantToolSource(string AgentId, string AgentName, string? SessionId) {
        internal static AssistantToolSource Lead(string? sessionId = null) => new("lead", "主智能体", sessionId);
        internal static AssistantToolSource Child(SubAgentTask task) => new(task.Id, task.Title, task.SessionId);
    }

    internal sealed class AssistantPartActivityCapture : ICmdSubscriber {
        // Only synchronous tool code runs inside this scope. Agent identity travels explicitly
        // through the dispatcher, and a nested call cannot contribute commands to its caller.
        [ThreadStatic] static AssistantPartActivityCapture? current;
        internal static AssistantPartActivityCapture? Current => current;

        readonly record struct Target(UVoicePart Part, IEnumerable<UNote> Notes, int? Tick);
        readonly List<UCommand> commands = new();
        readonly List<Target> reads = new();
        (UVoicePart Part, IReadOnlyList<UNote> Notes)? resolvedNotes;
        IReadOnlyList<ExpressionCurveShape>? curveShapes;

        internal static AssistantToolResult Invoke(IAssistantTool tool, JsonElement arguments, AssistantToolSource source,
                CancellationToken token, Action<AssistantPartActivity> report) =>
            Invoke(tool.Spec.Name, () => tool.Invoke(arguments), source, token, report);

        internal static AssistantToolResult Invoke(string name, Func<AssistantToolResult> action, AssistantToolSource source,
                CancellationToken token, Action<AssistantPartActivity> report) {
            var doc = DocManager.Inst;
            var project = doc.Project;
            var previous = current;
            var capture = new AssistantPartActivityCapture();
            AssistantToolResult result;
            doc.AddSubscriber(capture);
            current = capture;
            try {
                result = action();
            } finally {
                current = previous;
                doc.RemoveSubscriber(capture);
            }
            if (!result.Ok || token.IsCancellationRequested || project == null || !ReferenceEquals(project, doc.Project)) return result;
            try {
                var activities = capture.Collect(project, name, source).ToArray();
                foreach (var activity in activities) {
                    if (token.IsCancellationRequested) break;
                    foreach (var handler in Delegate.EnumerateInvocationList(report)) {
                        try { handler(activity); }
                        catch (Exception error) { Log.Warning(error, "Assistant part activity handler failed"); }
                    }
                }
            } catch (Exception error) {
                Log.Warning(error, "Could not resolve assistant part activity");
            }
            return result;
        }

        public void OnNext(UCommand command, bool isUndo) {
            // Lyrics may pin every *other* note in the part. Those are incidental commands.
            if (!ReferenceEquals(current, this) || command is UNotification) return;
            if (isUndo) commands.Remove(command);
            else commands.Add(command);
        }

        internal void Read(UVoicePart part, IEnumerable<UNote> notes, int? tick = null) =>
            reads.Add(new(part, notes, tick));

        internal void ReadRange(IEnumerable<UPart> parts, int from, int to) {
            foreach (var part in parts.OfType<UVoicePart>()) {
                int start = Math.Max(0, from - part.position), end = to - part.position;
                Read(part, part.notes.Where(n => n.position < end && n.End > start), start);
            }
        }

        // Some pitch and expression commands keep their note arrays private. Capture the
        // tool's validated selection without resolving indices again after a mutation.
        internal void ResolvedNotes(UVoicePart part, IReadOnlyList<UNote> notes) => resolvedNotes = (part, notes);

        internal void CurveShapes(IReadOnlyList<ExpressionCurveShape> shapes) => curveShapes = shapes;

        IEnumerable<UNote> ExpressionNotes(UVoicePart part) {
            IEnumerable<UNote>? selected = resolvedNotes is { } scope && ReferenceEquals(scope.Part, part) ? scope.Notes : null;
            if (curveShapes == null) return selected ?? Array.Empty<UNote>();
            // Smart pitch may skip notes with pre-existing pitch or overlaps. Both the
            // generated intervals and the tool's resolved notes are in time order.
            return Overlapping(selected ?? part.notes, curveShapes);
        }

        static IEnumerable<UNote> Overlapping(IEnumerable<UNote> notes, IReadOnlyList<ExpressionCurveShape> shapes) {
            int i = 0;
            foreach (var note in notes) {
                while (i < shapes.Count && shapes[i].End <= note.position) i++;
                if (i == shapes.Count) yield break;
                if (note.End > shapes[i].Start) yield return note;
            }
        }

        IEnumerable<Target> Edits() {
            // A pitch preset issues one command per note. Expand the common selection just once.
            var expanded = new HashSet<UVoicePart>();
            foreach (var command in commands) {
                var target = command is ReplacePartCommand replace ? replace.newPart
                    : command.Impact.Part ?? (command as PartCommand)?.part;
                if (target is not UVoicePart part) continue;
                IEnumerable<UNote> notes = command switch {
                    NoteCommand edit => edit.Notes,
                    SetNotesSameExpressionCommand edit => edit.notes,
                    SetPhonemeExpressionCommand { phoneme.Parent: UNote parent } => new[] { parent },
                    ExpCommand { Note: UNote note } => new[] { note },
                    ExpCommand when expanded.Add(part) => ExpressionNotes(part),
                    AddPartCommand => part.notes,
                    _ => Array.Empty<UNote>(),
                };
                int? tick = command switch {
                    ExpCommand => curveShapes?.FirstOrDefault()?.Start,
                    // Range deletion retains the left or right slice. Locate the cut edge in the new part.
                    ReplacePartCommand edit => edit.part.position == part.position ? part.Duration : 0,
                    _ => null,
                };
                yield return new(part, notes, tick);
            }
        }

        IEnumerable<AssistantPartActivity> Collect(UProject project, string name, AssistantToolSource source) {
            bool isEdit = commands.Count > 0;
            foreach (var group in (isEdit ? Edits() : reads).GroupBy(target => target.Part)) {
                var part = group.Key;
                if (!project.parts.Contains(part)) continue;
                var notes = group.SelectMany(target => target.Notes).Distinct().OrderBy(n => n.position).ThenBy(n => n.tone).ToArray();
                int? tick = group.Min(target => target.Tick) ?? notes.FirstOrDefault()?.position;
                // Keep a deleted note's former position, but never hand the UI a stale note.
                var live = notes.Where(part.notes.Contains).ToArray();
                if (isEdit && notes.Length == 0 && tick is int at) {
                    live = part.notes.Where(note => note.position <= at && at < note.End).ToArray();
                }
                yield return new(project, part, live, tick, name, source.AgentId, source.AgentName, source.SessionId, isEdit);
            }
        }
    }
}
