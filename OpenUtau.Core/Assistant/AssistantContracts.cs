using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant {
    /// <summary>
    /// Capability groups shown as filter chips in the NEXTUTAU assistant sidebar.
    /// </summary>
    public enum AssistantToolCategory {
        Edit,
        Tuning,
        Mix,
        Track,
        Project,
        Transcribe,
    }

    /// <summary>
    /// One operation the sidebar (or a sub agent) can call against the live editor.
    /// </summary>
    public sealed record AssistantToolSpec(
        string Name,
        AssistantToolCategory Category,
        string Title,
        string Description,
        string ParametersSchemaJson);

    public sealed record AssistantToolResult(bool Ok, string Summary, string? Detail = null) {
        public static AssistantToolResult Success(string summary, string? detail = null) =>
            new(true, summary, detail);

        public static AssistantToolResult Failure(string summary, string? detail = null) =>
            new(false, summary, detail);
    }

    /// <summary>
    /// A single callable operation.  Invoke must run on the UI thread because it
    /// issues <see cref="UCommand"/>s through <see cref="DocManager.Inst"/>.
    /// </summary>
    public interface IAssistantTool {
        AssistantToolSpec Spec { get; }

        AssistantToolResult Invoke(JsonElement arguments);
    }

    /// <summary>
    /// Snapshot of what the user is looking at.  The view layer refreshes this
    /// before every assistant turn so tools always act on the live selection.
    /// </summary>
    public sealed class AssistantContext {
        public UProject? Project { get; init; }
        public UVoicePart? Part { get; init; }
        public IReadOnlyList<UNote> SelectedNotes { get; init; } = Array.Empty<UNote>();

        public static AssistantContext Empty { get; } = new AssistantContext();

        public UTrack? SelectedTrack { get; init; }
        public UTrack? Track => Project != null && Part != null
            ? Project.tracks.ElementAtOrDefault(Part.trackNo)
            : SelectedTrack;

        /// <summary>Notes this turn should act on: the selection, or the whole part.</summary>
        public IReadOnlyList<UNote> TargetNotes =>
            SelectedNotes.Count > 0 ? SelectedNotes : Part?.notes.ToArray() ?? Array.Empty<UNote>();

        public bool HasProject => Project != null;
        public bool HasPart => Part != null;
    }

    /// <summary>One validated tool call produced by a planner or a scripted recipe.</summary>
    public sealed record AssistantStep(string ToolName, JsonElement Arguments, string? Label = null);

    /// <summary>An ordered set of tool calls that together satisfy one instruction.</summary>
    public sealed record AssistantPlan(string Summary, IReadOnlyList<AssistantStep> Steps) {
        public static AssistantPlan Empty(string summary) => new(summary, Array.Empty<AssistantStep>());
    }

    /// <summary>
    /// Turns a natural-language instruction into tool calls.  Several planners may
    /// exist (deterministic recipe matching, an optional OpenAI-compatible endpoint,
    /// or a future local model); the sidebar tries them in order.
    /// </summary>
    public interface IAssistantPlanner {
        /// <summary>Stable id used by preferences and logging.</summary>
        string Id { get; }

        /// <summary>Localized display name.</summary>
        string Name { get; }

        /// <summary>
        /// Cheap pre-check so the sidebar can skip a planner that obviously applies
        /// no recipe.  Returning true does not guarantee <see cref="PlanAsync"/> yields
        /// steps; returning false means the planner is definitely skipped.
        /// </summary>
        bool CanHandle(string instruction, AssistantContext context);

        System.Threading.Tasks.Task<AssistantPlan> PlanAsync(
            string instruction,
            AssistantContext context,
            System.Threading.CancellationToken cancellationToken);
    }

    /// <summary>
    /// Thrown when a tool is called with arguments that cannot be applied.  The
    /// sidebar surfaces the message verbatim, so it must be user-readable.
    /// </summary>
    public sealed class AssistantToolException : Exception {
        public AssistantToolException(string message) : base(message) { }
    }

    internal static class AssistantJson {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        public static JsonElement Parse(string json) {
            if (string.IsNullOrWhiteSpace(json)) {
                using var doc = JsonDocument.Parse("{}");
                return doc.RootElement.Clone();
            }
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return parsed.RootElement.Clone();
        }
    }
}
