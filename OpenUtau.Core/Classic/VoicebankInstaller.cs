using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SharpCompress.Archives;
using SharpCompress.Readers;
using YamlDotNet.RepresentationModel;
using static OpenUtau.Classic.VoicebankLoader;

namespace OpenUtau.Classic {

    public partial class VoicebankInstaller {
        private readonly string basePath;
        private readonly Action<double, string> progress;
        private readonly Encoding archiveEncoding;
        private readonly Encoding textEncoding;

        public VoicebankInstaller(string basePath, Action<double, string> progress, Encoding archiveEncoding, Encoding textEncoding) {
            this.basePath = Path.GetFullPath(basePath);
            this.progress = progress;
            this.archiveEncoding = archiveEncoding;
            this.textEncoding = textEncoding;
        }

        /// <summary>为旧调用保留手动编码入口，复用和预览完全相同的安装规则。</summary>
        public void Install(string path, string singerType) =>
            Install(path, Analyze(path, archiveEncoding, textEncoding, singerType, characterEncoding: textEncoding));

        /// <summary>仅向本次交易的隔离目录解包。完整校验通过后由移动应用发布到歌手目录。</summary>
        public void Install(string path, VoicebankAnalysis analysis, bool allowIncomplete = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!analysis.CanInstall && !allowIncomplete)
                throw new InvalidDataException("没有找到可用的 OTO 音频，请先确认编码和目录。");
            FileInfo source = new(path);
            if (source.FullName != analysis.Source.FullName || source.Length != analysis.Source.Length ||
                source.LastWriteTimeUtc != analysis.Source.LastWriteTimeUtc)
                throw new IOException("预览后压缩包发生变化，请重新选择。");

            using FileStream stream = File.OpenRead(path);
            ReaderOptions options = Options(analysis.ArchiveEncoding, analysis.ForceArchiveEncoding);
            using IArchive archive = ArchiveFactory.OpenArchive(stream, options);
            IArchiveEntry[] entries = [.. archive.Entries];
            string[] paths = [.. entries.Select(VoicebankArchive.EntryPath)];
            VoicebankArchive.CheckPaths(paths);
            string destination = basePath;
            if (paths.Any(key => key.Length != 0 && !key.Contains('/')))
            {
                string name = Path.GetFileNameWithoutExtension(path).Trim();
                if (name is "" or "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
                    throw new InvalidDataException("无效的声库目录名。");
                destination = Path.Combine(basePath, name);
            }
            int total = paths.Count(key => key.Length != 0);
            int completed = 0;
            byte[] block = new byte[81920];
            VoicebankArchive.Read(path, options, archive, entries, paths, false, (i, input) =>
            {
                string key = paths[i];
                string target = Path.Combine(destination, key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (FileStream output = new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    VoicebankArchive.Copy(input, output, entries[i], key, block, cancellationToken);
                }
                progress.Invoke(100.0 * ++completed / total, key);
            }, cancellationToken);

            foreach (VoicebankAnalysis.Bank bank in analysis.Banks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string dir = Path.Combine(destination, bank.Directory);
                string character = Path.Combine(dir, kCharTxt);
                if (!File.Exists(character)) File.WriteAllText(character, "\n");
                SaveSettings(Path.Combine(dir, kCharYaml), bank);
            }
        }

        // Preserve fields supplied by the singer, including extensions unknown to VoicebankConfig.
        private static void SaveSettings(string path, VoicebankAnalysis.Bank bank) {
            var yaml = new YamlStream();
            if (File.Exists(path)) {
                using var reader = File.OpenText(path);
                yaml.Load(reader);
            }
            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode map) {
                var config = new VoicebankConfig
                {
                    SingerType = bank.SingerType,
                    TextFileEncoding = bank.TextEncoding.WebName,
                    CharacterEncoding = bank.CharacterEncoding.WebName,
                };
                using var output = File.Create(path);
                config.Save(output);
                return;
            }
            bool Set(string key, string value) {
                if (map.Children.TryGetValue(key, out var node) && node is YamlScalarNode scalar && scalar.Value == value) return false;
                map.Children[key] = new YamlScalarNode(value);
                return true;
            }
            bool changed = Set("singer_type", bank.SingerType);
            changed |= Set("text_file_encoding", bank.TextEncoding.WebName);
            changed |= Set("character_encoding", bank.CharacterEncoding.WebName);
            if (changed) {
                using var writer = new StreamWriter(path, false, Encoding.UTF8);
                yaml.Save(writer, false);
            }
        }
    }
}
