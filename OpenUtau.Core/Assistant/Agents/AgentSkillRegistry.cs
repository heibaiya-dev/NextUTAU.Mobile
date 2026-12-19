using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed record AgentSkillInfo(string Name, string Description, bool Enabled, bool BuiltIn = false);

    /// <summary>Managed Markdown documents only. No shell, URLs, scripts, or model-supplied file paths.</summary>
    public sealed class AgentSkillRegistry {
        const int MaxSkills = 128, MaxBodyBytes = 64 * 1024;
        public const string WhisperTuningName = "whisper-tuning";
        static readonly Lazy<(AgentSkillInfo Info, string Body)> WhisperTuning = new(() => {
            using var file = typeof(AgentSkillRegistry).Assembly.GetManifestResourceStream("Assistant.Skills.whisper-tuning.SKILL.md")
                ?? throw new InvalidOperationException("内置耳语调音技能未打包。");
            return ReadDocument(WhisperTuningName, file, builtIn: true);
        });
        static readonly object Gate = new();
        static readonly Regex Identifier = new(@"\A[a-z][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);
        static readonly Regex DeviceName = new(@"\A(con|nul|aux|prn|com[1-9]|lpt[1-9])\z", RegexOptions.CultureInvariant);
        readonly string directory;
        public AgentSkillRegistry(string? directory = null) => this.directory = Path.GetFullPath(directory
            ?? Path.Combine(PathManager.Inst.DataPath, "Agents", "Skills"));

        internal static bool IsValidName(string? name) => name != null && Identifier.IsMatch(name) && !DeviceName.IsMatch(name);
        string DocumentPath(string name) {
            if (!IsValidName(name)) throw new ArgumentException("标识须以小写英文字母开头，只含小写字母、数字、连字符，最长 64 字符，且不能是系统保留名称。");
            string folder = Path.Combine(directory, name);
            string path = Path.Combine(folder, "SKILL.md");
            RejectLink(directory); RejectLink(folder); RejectLink(path);
            return path;
        }
        static void RejectLink(string path) {
            try {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("不支持链接或重解析点类型的技能目录和文件。");
            } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
        public IReadOnlyList<AgentSkillInfo> GetSkills() {
            lock (Gate) {
                RejectLink(directory);
                var entries = new List<AgentSkillInfo> { WhisperTuning.Value.Info };
                if (!Directory.Exists(directory)) return entries;
                foreach (string dir in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal)) {
                    string name = Path.GetFileName(dir);
                    if (!IsValidName(name) || name == WhisperTuningName) continue;
                    try { entries.Add(Load(name).Info); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or JsonException) { continue; }
                    if (entries.Count - 1 == MaxSkills) break;
                }
                return entries;
            }
        }
        public string CatalogText() => JsonSerializer.Serialize(GetSkills().Where(s => s.Enabled).Select(s => new { name = s.Name, description = s.Description }));
        public string Read(string name) { lock (Gate) return Load(name).Body; }
        public string ReadEnabled(string name) {
            lock (Gate) {
                var (info, body) = Load(name);
                if (!info.Enabled) throw new InvalidOperationException("此技能已停用。");
                return body;
            }
        }
        (AgentSkillInfo Info, string Body) Load(string name) {
            if (name == WhisperTuningName) return WhisperTuning.Value;
            string path = DocumentPath(name);
            using var file = File.OpenRead(path);
            if (file.Length > MaxBodyBytes + 4096) throw new InvalidDataException("技能文件超过大小限制。");
            return ReadDocument(name, file, builtIn: false);
        }
        static (AgentSkillInfo Info, string Body) ReadDocument(string name, Stream file, bool builtIn) {
            using var reader = new StreamReader(file, Encoding.UTF8);
            string description = string.Empty; bool enabled = true;
            if (reader.ReadLine() != "---") throw new InvalidDataException("缺少技能文件头。");
            string? line;
            while ((line = reader.ReadLine()) != null && line != "---") {
                if (line.StartsWith("description:", StringComparison.Ordinal)) {
                    string scalar = line[12..].Trim();
                    description = scalar.StartsWith('"') ? JsonSerializer.Deserialize<string>(scalar) ?? "" : scalar.Trim('\'');
                } else if (line.StartsWith("enabled:", StringComparison.Ordinal) && bool.TryParse(line[8..].Trim(), out var flag)) enabled = flag;
            }
            if (line != "---") throw new InvalidDataException("技能文件头未闭合。");
            return (new AgentSkillInfo(name, description, enabled, builtIn), reader.ReadToEnd());
        }
        public void Save(string name, string description, string body, bool enabled, bool overwrite) {
            if (name == WhisperTuningName) throw new InvalidOperationException("耳语调音是内置技能，不能覆盖。");
            description = description?.Trim() ?? "";
            if (description.Length is 0 or > 256 || description.Any(char.IsControl)) throw new ArgumentException("用途说明须为一行，长度 1–256 字符。");
            if (string.IsNullOrWhiteSpace(body) || Encoding.UTF8.GetByteCount(body) > MaxBodyBytes || body.Contains('\0')) throw new ArgumentException("技能正文不能为空，且不能超过 64 KiB。");
            lock (Gate) {
                var path = DocumentPath(name);
                bool exists = File.Exists(path);
                if (exists && !overwrite) throw new InvalidOperationException("同名技能已存在，未覆盖。");
                if (!exists && GetSkills().Count(skill => !skill.BuiltIn) >= MaxSkills) throw new InvalidOperationException("技能数量已达 128 个。");
                var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = Path.Combine(parent.FullName, Guid.NewGuid().ToString("N") + ".tmp");
                try {
                    using (var writer = new StreamWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None), new UTF8Encoding(false))) {
                        writer.Write($"---\nname: {name}\ndescription: {JsonSerializer.Serialize(description)}\nenabled: {(enabled ? "true" : "false")}\n---\n");
                        writer.Write(body);
                    }
                    File.Move(temp, path, overwrite);
                } finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        public void SetEnabled(string name, bool enabled) {
            lock (Gate) {
                var (info, body) = Load(name);
                if (info.Enabled != enabled) Save(name, info.Description, body, enabled, overwrite: true);
            }
        }
        public void Remove(string name) {
            if (name == WhisperTuningName) throw new InvalidOperationException("耳语调音是内置技能，不能删除。");
            lock (Gate) {
                string path = DocumentPath(name);
                File.Delete(path);
                var parent = Path.GetDirectoryName(path)!;
                // Preserve any user-owned notes/assets next to the managed Markdown document.
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            }
        }
    }
}
