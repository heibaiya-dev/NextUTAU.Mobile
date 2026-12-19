using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>Imports only text documents. No files from a ZIP or Git tree are extracted or run.</summary>
    public sealed class AgentSkillImporter(AgentSkillRegistry registry) {
        const int MaxDocumentBytes = 64 * 1024, MaxSkills = 128, MaxEntries = 4096;
        const int MaxZipBytes = 64 * 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new(false, true);
        sealed record Document(string Name, string Description, string Body);
        public sealed record Result(IReadOnlyList<string> Imported, IReadOnlyList<string> Skipped);

        public Result ImportFile(string path, CancellationToken token = default) {
            using var file = File.OpenRead(path);
            return ImportDocument(file, path, token);
        }

        /// <summary>读取系统文档选择器或网络返回的流；不依赖 Android 文档具有本地路径或可定位能力。</summary>
        public async Task<Result> ImportStreamAsync(Stream input, string fileName, CancellationToken token = default) {
            string name = Path.GetFileName(fileName);
            if (Path.GetExtension(name).Equals(".md", StringComparison.OrdinalIgnoreCase)) {
                string text = Utf8.GetString(await ReadLimited(input, MaxDocumentBytes, token).ConfigureAwait(false));
                return Save([Parse(text, Path.GetFileNameWithoutExtension(name), null)], token);
            }
            if (!Path.GetExtension(name).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 Markdown 技能文件（.md）或 ZIP 压缩包。");
            // 对不可定位的 ZIP 逐块限量落盘，避免 ZipArchive 将整个压缩包缓存在内存中。
            using var temp = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0) {
                if (temp.Position + read > MaxZipBytes) throw new InvalidDataException("技能 ZIP 不能超过 64 MiB。");
                await temp.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            temp.Position = 0;
            return ImportDocument(temp, name, token);
        }

        Result ImportDocument(Stream file, string path, CancellationToken token) {
            var documents = new List<Document>();
            switch (Path.GetExtension(path).ToLowerInvariant()) {
                case ".md": documents.Add(Parse(ReadText(file, MaxDocumentBytes, token), Path.GetFileNameWithoutExtension(path), Path.GetFileName(Path.GetDirectoryName(path)))); break;
                case ".zip":
                    if (file.Length > MaxZipBytes) throw new InvalidDataException("技能 ZIP 不能超过 64 MiB。");
                    using (var zip = new ZipArchive(file)) {
                        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("ZIP 内的文件太多。");
                        foreach (var entry in zip.Entries.Where(entry => IsSkillPath(entry.FullName))) {
                            token.ThrowIfCancellationRequested();
                            if (documents.Count >= MaxSkills) throw new InvalidDataException("一个压缩包最多包含 128 个 SKILL.md。");
                            if (entry.Length > MaxDocumentBytes || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
                                throw new InvalidDataException("不接受过大的技能正文或符号链接。");
                            using var content = entry.Open();
                            documents.Add(Parse(ReadText(content, MaxDocumentBytes, token), "SKILL", Parent(entry.FullName)));
                        }
                    }
                    break;
                default: throw new ArgumentException("请选择 Markdown 技能文件（.md）或 ZIP 压缩包。");
            }
            return Save(documents, token);
        }

        /// <summary>仅接受公开仓库根地址，由应用构造 HTTPS 归档地址，不执行 Git 或下载的脚本。</summary>
        public static Uri RepositoryArchive(string url) {
            if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
                || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Host is not ("github.com" or "gitlab.com"))
                throw new ArgumentException("请填写公开 GitHub 或 GitLab 仓库的 HTTPS 地址，不要包含密钥。");
            string path = uri.AbsolutePath.Trim('/');
            if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
            string[] parts = path.Split('/');
            if (parts.Length < 2 || (uri.Host == "github.com" && parts.Length != 2) || parts.Any(p => p.Length is 0 or > 128
                    || p is "." or ".." || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
                throw new ArgumentException("请填写仓库根地址，例如 https://github.com/owner/repo。");
            return uri.Host == "github.com" ? new Uri($"https://codeload.github.com/{path}/zip/HEAD")
                : new Uri($"https://gitlab.com/{path}/-/archive/HEAD/{parts[^1]}-HEAD.zip");
        }

        /// <summary>调用方须在用户明确同意后启动；不跟随重定向，不发送认证信息。</summary>
        public async Task<Result> ImportGitAsync(string url, CancellationToken cancellationToken = default) {
            var archive = RepositoryArchive(url);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            try {
                using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
                using var response = await client.GetAsync(archive, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"无法下载仓库（HTTP {(int)response.StatusCode}），可改用本地 ZIP 导入。");
                if (response.Content.Headers.ContentLength > MaxZipBytes) throw new InvalidDataException("技能 ZIP 不能超过 64 MiB。");
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                return await ImportStreamAsync(stream, "repository.zip", token).ConfigureAwait(false);
            } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                throw new InvalidOperationException("下载仓库超时，请检查网络后重试。");
            }
        }

        static async Task<byte[]> ReadLimited(Stream input, int max, CancellationToken token) {
            var buffer = new byte[8192];
            using var output = new MemoryStream();
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0) {
                if (output.Length + read > max) throw new InvalidDataException("技能来源内容超出大小限制。");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        static string ReadText(Stream stream, int max, CancellationToken token) => Utf8.GetString(ReadLimited(stream, max, token).GetAwaiter().GetResult());
        static string? Parent(string name) => name.Split('/').Reverse().Skip(1).FirstOrDefault();
        static bool IsSkillPath(string path) {
            var parts = path.Split('/');
            return !path.Contains('\\') && parts.All(part => part.Length > 0 && part is not ("." or ".."))
                && parts[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
        }
        static Document Parse(string text, string fallback, string? parent) {
            using var input = new StringReader(text.TrimStart('\uFEFF'));
            string title = fallback.Equals("SKILL", StringComparison.OrdinalIgnoreCase) ? parent ?? "imported-skill" : fallback;
            string? first = input.ReadLine(), description = null, explicitName = null;
            string body = text.TrimStart('\uFEFF');
            if (first == "---") {
                var header = new StringBuilder();
                string? line;
                while ((line = input.ReadLine()) != null && line != "---") header.AppendLine(line);
                if (line != "---" || header.Length > 8192) throw new InvalidDataException("技能的 YAML 文件头不完整或太长。");
                var yaml = new YamlStream();
                try { yaml.Load(new StringReader(header.ToString())); }
                catch (YamlDotNet.Core.YamlException) { throw new InvalidDataException("技能的 YAML 文件头格式无效。"); }
                if (yaml.Documents.FirstOrDefault()?.RootNode is YamlMappingNode map) {
                    string? Scalar(string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar ? scalar.Value : null;
                    explicitName = Scalar("name"); description = Scalar("description");
                }
                body = input.ReadToEnd();
            }
            if (string.IsNullOrWhiteSpace(body) || body.Contains('\0')) throw new InvalidDataException("技能正文为空或无效。");
            if (explicitName != null && !AgentSkillRegistry.IsValidName(explicitName.Trim())) throw new InvalidDataException("技能 name 必须是合法的小写英文标识。");
            string id = explicitName?.Trim() ?? string.Concat(title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');
            if (explicitName == null && id.Length > 48) id = id[..48].TrimEnd('-');
            if (!AgentSkillRegistry.IsValidName(id)) id = "imported-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Utf8.GetBytes(body)))[..10].ToLowerInvariant();
            string summary = string.Join(' ', (description ?? "从外部导入的技能").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (summary.Length > 256) summary = summary[..256];
            return new(id, summary.Length > 0 ? summary : "从外部导入的技能", body);
        }
        Result Save(List<Document> documents, CancellationToken token) {
            if (documents.Count == 0) throw new InvalidDataException("未找到 SKILL.md。");
            var existing = registry.GetSkills().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var added = new List<string>(); var skipped = new List<string>();
            foreach (var document in documents) {
                token.ThrowIfCancellationRequested();
                if (!existing.Add(document.Name)) { skipped.Add(document.Name); continue; }
                registry.Save(document.Name, document.Description, document.Body, enabled: false, overwrite: false);
                added.Add(document.Name);
            }
            return new(added, skipped);
        }
    }
}
