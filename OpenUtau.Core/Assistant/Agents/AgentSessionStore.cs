using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    public enum AgentExecutionMode { Plan, Agent, Auto }

    public sealed record AgentTranscriptItem(string Id, string Role, string Text, DateTime Time, string? CallId = null, bool Success = true) {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Editing.SmartPitchPreview? PitchPreview { get; init; }
        public static AgentTranscriptItem Create(string role, string text) =>
            new(Guid.NewGuid().ToString("N"), role, text, DateTime.Now);
    }

    public sealed class AgentSessionRecord {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "新会话";
        public string ModelId { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public List<AgentTranscriptItem> Transcript { get; set; } = new();
        public List<AgentMessage> History { get; set; } = new();
        public string PlanJson { get; set; } = string.Empty;
        public Dictionary<string,string> EffortOverrides { get; set; } = new();
        public List<AgentMessage> Archived { get; set; } = new();
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int ContextTokens { get; set; }
        public bool ContextEstimated { get; set; } = true;
        public int Compactions { get; set; }
    }

    public sealed record AgentSessionSummary(string Id, string Title, DateTime UpdatedAt, string Preview);

    /// <summary>Small, local JSON journal. Writes are atomic and contain no API key.</summary>
    public sealed class AgentSessionStore {
        readonly string directory;
        readonly SemaphoreSlim gate = new(1, 1);
        public AgentSessionStore(string? directory = null) {
            this.directory = directory ?? Path.Combine(PathManager.Inst.DataPath, "Agents", "Conversations");
            Directory.CreateDirectory(this.directory);
        }
        string PathFor(string id) {
            if (id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException("会话 ID 无效。");
            return Path.Combine(directory, id + ".json");
        }
        public async Task<AgentSessionRecord> LoadAsync(string id, CancellationToken token = default) {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try {
                string path = PathFor(id);
                if (!File.Exists(path)) return new AgentSessionRecord { Id = id };
                using var stream = File.OpenRead(path);
                return await JsonSerializer.DeserializeAsync<AgentSessionRecord>(stream, cancellationToken: token).ConfigureAwait(false)
                    ?? new AgentSessionRecord { Id = id };
            } catch (JsonException) {
                throw new InvalidOperationException("会话文件损坏，未覆盖原始文件。请从历史记录恢复或新建会话。");
            } finally { gate.Release(); }
        }
        public async Task SaveAsync(AgentSessionRecord record, CancellationToken token = default) {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try {
                record.UpdatedAt = DateTime.Now;
                string path = PathFor(record.Id);
                string temp = path + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    await JsonSerializer.SerializeAsync(stream, record, cancellationToken: token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                }
                File.Move(temp, path, true);
            } finally { gate.Release(); }
        }
        public IReadOnlyList<AgentSessionSummary> List() {
            var result = new List<AgentSessionSummary>();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json")) {
                try {
                    using var stream = File.OpenRead(file);
                    var record = JsonSerializer.Deserialize<AgentSessionRecord>(stream);
                    if (record == null) continue;
                    string preview = record.Transcript.LastOrDefault(item => item.Role == "user")?.Text ?? "暂无消息";
                    result.Add(new AgentSessionSummary(record.Id, record.Title, record.UpdatedAt, Limit(preview, 60)));
                } catch { /* One broken session must not hide all the others. */ }
            }
            return result.OrderByDescending(item => item.UpdatedAt).ToArray();
        }
        public void Delete(string id) => File.Delete(PathFor(id));
        public async Task<AgentSessionRecord> ForkAsync(AgentSessionRecord source, CancellationToken token = default) {
            var json = JsonSerializer.Serialize(source);
            var fork = JsonSerializer.Deserialize<AgentSessionRecord>(json)!;
            fork.Id = Guid.NewGuid().ToString("N");
            fork.Title = Limit(source.Title + " · 分叉", 60);
            fork.CreatedAt = fork.UpdatedAt = DateTime.Now;
            await SaveAsync(fork, token).ConfigureAwait(false);
            return fork;
        }
        static string Limit(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>Explicit local notes only: user-authored instructions and opt-in memory.</summary>
    public sealed class AgentMemoryStore {
        readonly string path;
        public AgentMemoryStore(string? path = null) {
            this.path = path ?? Path.Combine(PathManager.Inst.DataPath, "Agents", "memory.json");
            Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        }
        public IReadOnlyList<string> List() {
            if (!File.Exists(path)) return Array.Empty<string>();
            try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? new(); }
            catch { return Array.Empty<string>(); }
        }
        public string Add(string text) {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("记忆不能为空。");
            var list = List().ToList();
            if (!list.Contains(text, StringComparer.Ordinal)) list.Add(text.Trim());
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(list));
            File.Move(path + ".tmp", path, true);
            return "已记住。这条内容将在新会话中注入。";
        }
        public void Forget(string text) {
            var list = List().Where(item => item != text).ToArray();
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(list));
            File.Move(path + ".tmp", path, true);
        }
    }
}
