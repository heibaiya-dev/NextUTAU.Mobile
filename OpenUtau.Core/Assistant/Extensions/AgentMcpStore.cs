using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenUtau.Core.Assistant.Extensions {
    [JsonConverter(typeof(JsonStringEnumConverter<AgentMcpTransport>))]
    public enum AgentMcpTransport { Http, Stdio }

    /// <summary>A user-owned connection definition. Never serialize it into a model request or transcript.</summary>
    public sealed record AgentMcpServer {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool Enabled { get; init; }
        public AgentMcpTransport Transport { get; init; }
        public string Url { get; init; } = string.Empty;
        public Dictionary<string, string> Headers { get; init; } = new();
        public string Command { get; init; } = string.Empty;
        public string[] Arguments { get; init; } = Array.Empty<string>();
        public Dictionary<string, string> Environment { get; init; } = new();

        public override string ToString() => Name;

        internal AgentMcpServer Validate() {
            if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) {
                if (Transport != AgentMcpTransport.Http || !Uri.TryCreate(Url, UriKind.Absolute, out var mobileUri)
                    || mobileUri.Scheme != Uri.UriSchemeHttps || mobileUri.Query.Length != 0)
                    throw new AgentMcpException("手机端仅支持不含查询参数的 HTTPS MCP 服务，不启动本地程序。");
            }
            string name = Name?.Trim() ?? string.Empty;
            if (name.Length is 0 or > 100 || name.Any(char.IsControl))
                throw new AgentMcpException("请输入 1 到 100 个字符的 MCP 服务名称。");
            if (Transport == AgentMcpTransport.Http) {
                string url = Url?.Trim() ?? string.Empty;
                if (url.Length > 8192 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
                        || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || url.Any(char.IsControl))
                    throw new AgentMcpException("请填写完整的 HTTP(S) 服务地址。身份验证请使用请求头。");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in Headers ?? new()) {
                    if (headers.Count >= 64 || key.Length is 0 or > 256
                            || key.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                            || IsReservedHeader(key) || value == null || value.Length > 8192
                            || value.Any(char.IsControl) || !headers.TryAdd(key, value))
                        throw new AgentMcpException("HTTP 请求头无效、重复或包含由 MCP 管理的字段。");
                }
                return this with { Name = name, Url = url, Headers = headers,
                    Command = string.Empty, Arguments = Array.Empty<string>(), Environment = new() };
            }
            if (Transport != AgentMcpTransport.Stdio) throw new AgentMcpException("未知的 MCP 传输类型。");
            string command = Command?.Trim() ?? string.Empty;
            if (command.Length is 0 or > 4096 || command.Any(char.IsControl))
                throw new AgentMcpException("请填写本地可执行程序，参数请逐项填写。");
            if (OperatingSystem.IsWindows() && (command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    || command.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
                throw new AgentMcpException("请选择可执行程序。Windows 批处理文件需要命令解释器。");
            var args = Arguments ?? Array.Empty<string>();
            if (args.Length > 128 || args.Any(arg => arg == null || arg.Length > 32768 || arg.Contains('\0')))
                throw new AgentMcpException("本地程序参数过长或包含无效字符。");
            var env = new Dictionary<string, string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var (key, value) in Environment ?? new()) {
                if (env.Count >= 64 || key.Length is 0 or > 256 || key.Contains('=') || key.Any(char.IsControl)
                        || value == null || value.Length > 32768 || value.Contains('\0') || !env.TryAdd(key, value))
                    throw new AgentMcpException("本地程序环境变量无效或重复。");
            }
            return this with { Name = name, Command = command, Arguments = args.ToArray(), Environment = env,
                Url = string.Empty, Headers = new() };
        }

        static bool IsReservedHeader(string name) => name.ToLowerInvariant() switch {
            "host" or "accept" or "connection" or "transfer-encoding" or "te" or "trailer" or "upgrade" or "expect" => true,
            _ => name.StartsWith("mcp-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("content-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase),
        };

        internal bool SameConnection(AgentMcpServer other) => Enabled && other.Enabled && Id == other.Id
            && Name == other.Name && Transport == other.Transport && Url == other.Url && Command == other.Command
            && Arguments.SequenceEqual(other.Arguments) && SameMap(Headers, other.Headers) && SameMap(Environment, other.Environment);

        static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b) =>
            a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    /// <summary>One local, atomically replaced settings file. No connection is opened on load or save.</summary>
    public sealed class AgentMcpStore {
        const int MaxFileBytes = 4 * 1024 * 1024;
        static readonly object gate = new();
        static readonly Lazy<AgentMcpStore> defaultStore = new(() =>
            new(Path.Combine(PathManager.Inst.DataPath, "Agents", "mcp-servers.json")));
        readonly string path;
        public static AgentMcpStore Default => defaultStore.Value;
        public AgentMcpStore(string filePath) { path = Path.GetFullPath(filePath); }

        public IReadOnlyList<AgentMcpServer> List() {
            lock (gate) return Read();
        }

        public AgentMcpServer Save(AgentMcpServer draft) {
            var entry = draft.Validate();
            lock (gate) {
                var list = Read();
                if (string.IsNullOrWhiteSpace(entry.Id)) entry = entry with { Id = Guid.NewGuid().ToString("N") };
                if (entry.Id.Length > 128 || entry.Id.Any(char.IsControl)) throw new AgentMcpException("MCP 服务 ID 无效。");
                int index = list.FindIndex(server => server.Id == entry.Id);
                if (index >= 0) list[index] = entry;
                else {
                    if (list.Count >= 32) throw new AgentMcpException("最多可配置 32 个 MCP 服务。");
                    list.Add(entry);
                }
                Write(list);
                return entry;
            }
        }

        public void Remove(string id) {
            lock (gate) {
                var list = Read();
                if (list.RemoveAll(server => server.Id == id) > 0) Write(list);
            }
        }

        // Settings can change while a model is thinking. A route belongs to its discovered configuration only.
        internal bool IsCurrent(AgentMcpServer expected) {
            var matches = List().Where(s => s.Id == expected.Id).Take(2).ToArray();
            return matches.Length == 1 && matches[0].Enabled && expected.SameConnection(matches[0].Validate());
        }

        List<AgentMcpServer> Read() {
            try {
                using var file = File.OpenRead(path);
                if (file.Length > MaxFileBytes) throw new AgentMcpException("MCP 配置文件超出大小限制。");
                var list = JsonSerializer.Deserialize<List<AgentMcpServer>>(file);
                if (list == null || list.Count > 32 || list.Any(s => s == null)) throw new JsonException();
                return list;
            } catch (FileNotFoundException) { return new(); }
            catch (DirectoryNotFoundException) { return new(); }
            catch (JsonException) { throw new AgentMcpException("MCP 配置文件格式无效，已保留原文件。"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                throw new AgentMcpException("无法读取本地 MCP 配置文件。");
            }
        }

        void Write(List<AgentMcpServer> list) {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(list);
            if (bytes.Length > MaxFileBytes) throw new AgentMcpException("MCP 配置文件超出大小限制。");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new FileStream(temp, options)) {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                throw new AgentMcpException("无法保存本地 MCP 配置，请检查目录权限或磁盘空间。");
            } finally {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    // Only exceptions created here may carry text into the UI or model. All other errors are categorized at the boundary.
    internal class AgentMcpException : InvalidOperationException {
        internal AgentMcpException(string message) : base(message) { }
    }
}
