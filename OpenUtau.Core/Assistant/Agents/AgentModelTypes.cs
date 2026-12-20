using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>What actually entered the most recent request, not fabricated telemetry.</summary>
    public sealed record AgentTokenUsage(int PromptTokens, int CompletionTokens, int TotalTokens) {
        public static AgentTokenUsage? From(JsonElement root) {
            if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
            if ((!TryInt(usage, "prompt_tokens", out int prompt) && !TryInt(usage, "input_tokens", out prompt))
                    || (!TryInt(usage, "completion_tokens", out int completion) && !TryInt(usage, "output_tokens", out completion)))
                return null;
            if (!TryInt(usage, "total_tokens", out int total)) total = prompt + completion;
            return new AgentTokenUsage(prompt, completion, total);
        }
        static bool TryInt(JsonElement value, string name, out int result) {
            result = 0;
            return value.TryGetProperty(name, out var item)
                && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out result);
        }
    }

    public sealed record AgentModelTurn(
        string Text,
        IReadOnlyList<AgentModelToolCall> ToolCalls,
        JsonElement? OriginalMessage = null,
        string Reasoning = "",
        string FinishReason = "stop",
        AgentTokenUsage? Usage = null,
        IReadOnlyList<AgentStreamDelta>? Deltas = null) {
        [JsonIgnore] internal ResponseReplay? Replay { get; init; }
    }

    /// <summary>A request-phase exception; the provider response body is never included.</summary>
    public sealed class AgentModelException : Exception {
        public AgentModelException(string message, int? status = null, string? serverError = null) : base(message) {
            Status = status;
            ServerError = serverError ?? string.Empty;
        }
        public int? Status { get; }
        public string ServerError { get; }
        // Display only: provider responses can echo prompts. Never replay or persist this detail.
        public string DisplayDiagnostic => (Status is int code ? $"HTTP {code}\n" : "") + ServerError;
        public bool IsContextOverflow => Status == 413 || (Status >= 400 && AgentContextHistory.IsContextOverflow(ServerError))
            || AgentContextHistory.IsContextOverflow(Message);
        public bool IsUnsupportedReasoning => Status == 400
            && (ServerError.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
                || ServerError.Contains("effort", StringComparison.OrdinalIgnoreCase));
    }
}
