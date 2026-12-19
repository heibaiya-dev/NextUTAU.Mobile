using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>No round budget. Stop only when successive tool batches keep returning the same observations.</summary>
    internal sealed class AgentTurnProgressGuard {
        const int StagnantRounds = 3;
        byte[]? previous;
        int identical;

        public void Observe(IReadOnlyList<AgentModelToolCall> calls, IReadOnlyList<string> observations) {
            if (calls.Count == 0 || calls.Count != observations.Count) { previous = null; identical = 0; return; }
            using var bytes = new MemoryStream();
            using (var writer = new Utf8JsonWriter(bytes)) {
                writer.WriteStartArray();
                for (int i = 0; i < calls.Count; i++) {
                    writer.WriteStartArray();
                    writer.WriteStringValue(calls[i].Name);
                    try {
                        using var args = JsonDocument.Parse(calls[i].ArgumentsJson);
                        WriteCanonical(writer, args.RootElement);
                    } catch (JsonException) { writer.WriteStringValue(calls[i].ArgumentsJson.Trim()); }
                    // This string already includes success/failure and the detail. Ignore provider tool-call IDs.
                    writer.WriteStringValue(observations[i]);
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
            }
            var signature = SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            identical = previous != null && signature.AsSpan().SequenceEqual(previous) ? identical + 1 : 1;
            previous = signature;
            if (identical >= StagnantRounds)
                throw new InvalidOperationException("工具调用和结果连续重复，未取得新进展。已停止循环；你可以在同一会话继续。");
        }

        static void WriteCanonical(Utf8JsonWriter writer, JsonElement json) {
            switch (json.ValueKind) {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in json.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)) {
                        writer.WritePropertyName(property.Name);
                        WriteCanonical(writer, property.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in json.EnumerateArray()) WriteCanonical(writer, item);
                    writer.WriteEndArray();
                    break;
                default: json.WriteTo(writer); break;
            }
        }
    }
}
