using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using static OpenUtau.Classic.VoicebankLoader;

namespace OpenUtau.Classic {
    /// <summary>快装预检结果。每个歌手保留自己的类型、说明文件编码和 OTO 编码。</summary>
    public sealed class VoicebankAnalysis {
        internal record Bank(string Directory, string SingerType, Encoding TextEncoding, Encoding CharacterEncoding);
        internal readonly List<Bank> Banks = new();
        internal readonly List<string> Examples = new();
        internal readonly List<string> Problems = new();
        internal readonly List<string> AudioExamples = new();
        internal readonly FileInfo Source;
        internal readonly bool ForceArchiveEncoding;

        internal VoicebankAnalysis(FileInfo source, Encoding archiveEncoding, bool forceArchiveEncoding) {
            Source = source;
            ArchiveEncoding = archiveEncoding;
            ForceArchiveEncoding = forceArchiveEncoding;
        }

        public Encoding ArchiveEncoding { get; }
        public Encoding TextEncoding => Banks[0].TextEncoding;
        public Encoding CharacterEncoding => Banks[0].CharacterEncoding;
        public string SingerType => Banks[0].SingerType;
        public int BankCount => Banks.Count;
        public int OtoFiles { get; internal set; }
        public int ValidOtos { get; internal set; }
        public int InvalidOtos { get; internal set; }
        public int ReferencedAudio { get; internal set; }
        public int FoundAudio { get; internal set; }
        public bool NeedsOto => Banks.Any(b => b.SingerType == "utau");
        public bool CanInstall { get; internal set; } = true;
        public IReadOnlyList<string> Preview => Examples;
        public IReadOnlyList<string> Issues => Problems;
        public IReadOnlyList<string> AudioPaths => AudioExamples;
    }

    public partial class VoicebankInstaller {
        static VoicebankInstaller() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        public static Encoding[] SupportedEncodings => [.. new[] { 65001, 932, 936, 950, 949, 54936, 1252, 10000 }
            .Select(Encoding.GetEncoding)];

        /// <summary>只对旧式文件名或错误标为 UTF-8 的字节使用候选编码。保留同包中正确的 Unicode 文件名。</summary>
        private static ReaderOptions Options(Encoding encoding, bool force) {
            var decoder = Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback,
                new DecoderReplacementFallback("\uFFFD"));
            if (force) return new ReaderOptions { ArchiveEncoding = new ArchiveEncoding { Forced = decoder } };
            if (encoding.CodePage == 65001) return new ReaderOptions { ArchiveEncoding = new ArchiveEncoding { Default = decoder } };
            return new ReaderOptions {
                ArchiveEncoding = new ArchiveEncoding {
                    CustomDecoder = (bytes, start, count, type) =>
                        type == EncodingType.UTF8 && Utf8.IsValid(bytes.AsSpan(start, count))
                            ? Encoding.UTF8.GetString(bytes, start, count) : decoder.GetString(bytes, start, count),
                },
            };
        }

        // Read metadata once, never decompress the audio to guess its file name. Entry order is
        // stable when the archive is reopened with another legacy filename encoding.
        private record Metadata(int Index, byte[] Bytes, Encoding? Declared);
        private record TextFile(string Path, byte[] Bytes, Encoding? Declared);

        /// <summary>读取目录及元数据，按相对路径核对 OTO 引用，不解码音频。</summary>
        public static VoicebankAnalysis Analyze(string path, Encoding? archiveEncoding = null,
                Encoding? textEncoding = null, string? singerType = null, CancellationToken cancellationToken = default,
                Encoding? characterEncoding = null) {
            cancellationToken.ThrowIfCancellationRequested();
            var source = new FileInfo(path);
            source.Refresh();
            using var names = new MemoryStream();
            var options = archiveEncoding == null ? new ReaderOptions {
                ArchiveEncoding = new ArchiveEncoding {
                    CustomDecoder = (bytes, start, count, type) => {
                        if (count > 0 && names.Length < 65536 &&
                                bytes.AsSpan(start, count).ContainsAnyExceptInRange((byte)0, (byte)127) &&
                                (type == EncodingType.Default || !Utf8.IsValid(bytes.AsSpan(start, count)))) {
                            names.Write(bytes, start, count);
                            names.WriteByte(10);
                        }
                        return Encoding.UTF8.GetString(bytes, start, count);
                    },
                },
            } : Options(archiveEncoding, true);
            List<Metadata> metadata = [];
            string[] initialPaths;
            using (FileStream stream = File.OpenRead(path))
            using (IArchive archive = ArchiveFactory.OpenArchive(stream, options))
            {
                IArchiveEntry[] entries = [.. archive.Entries];
                initialPaths = [.. entries.Select(VoicebankArchive.EntryPath)];
                long remaining = 128L * 1024 * 1024;
                byte[] block = new byte[32768];
                VoicebankArchive.Read(path, options, archive, entries, initialPaths, true, (i, input) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long size = entries[i].Size;
                    if (size < 0 || size > remaining) throw new InvalidDataException("声库元数据超过 128 MiB。");
                    remaining -= size;
                    byte[] bytes = new byte[(int)size];
                    using MemoryStream buffer = new(bytes, writable: true);
                    VoicebankArchive.Copy(input, buffer, entries[i], initialPaths[i], block, cancellationToken);
                    Encoding? declared = Path.GetFileName(initialPaths[i]) == kOtoIni
                        ? GetOtoDeclaredEncoding(new MemoryStream(bytes)) : null;
                    metadata.Add(new Metadata(i, bytes, declared));
                }, cancellationToken);
            }

            var preferred = archiveEncoding ?? Detect(names.ToArray()) ?? Encoding.UTF8;
            var candidates = new List<Encoding> { preferred };
            if (archiveEncoding == null && names.Length > 0 && preferred.CodePage != 65001) {
                candidates.AddRange(SupportedEncodings.Where(e => e.CodePage != 65001));
            }
            VoicebankAnalysis? best = null;
            foreach (var encoding in candidates.DistinctBy(e => e.CodePage)) {
                cancellationToken.ThrowIfCancellationRequested();
                var paths = initialPaths;
                if (archiveEncoding == null && encoding.CodePage != 65001) {
                    using var stream = File.OpenRead(path);
                    using var archive = ArchiveFactory.OpenArchive(stream, Options(encoding, false));
                    paths = [.. archive.Entries.Select(VoicebankArchive.EntryPath)];
                }
                if (paths.Length != initialPaths.Length) throw new IOException("预检时压缩包内容发生变化，请重新选择。");
                if (paths.Any(key => key.Contains('\uFFFD')) && archiveEncoding == null) continue;
                var result = new VoicebankAnalysis(source, encoding, archiveEncoding != null);
                AnalyzeBanks(result, paths, metadata, textEncoding, characterEncoding, singerType, cancellationToken);
                if (best == null || result.FoundAudio > best.FoundAudio ||
                    result.FoundAudio == best.FoundAudio && result.InvalidOtos < best.InvalidOtos)
                {
                    VoicebankArchive.CheckPaths(paths);
                    best = result;
                }
                if (result.FoundAudio == result.ReferencedAudio && result.InvalidOtos == 0) break;
            }
            return best ?? throw new InvalidDataException("无法识别文件名，请手动选择压缩包编码。");
        }

        private static Encoding? Detect(byte[] sample) => VoicebankEncoding.Detect(sample);

        private static string Folder(string key) => key[..(key.LastIndexOf('/') + 1)];

        private static bool IsAudio(string key) => Path.GetExtension(key).ToLowerInvariant() is
            ".wav" or ".wave" or ".flac" or ".ogg" or ".opus" or ".mp3" or ".aiff" or ".aif" or ".aifc" or ".m4a" or ".mp4";

        private static void AnalyzeBanks(VoicebankAnalysis result, string[] paths, List<Metadata> metadata,
                Encoding? textEncoding, Encoding? characterEncoding, string? singerType, CancellationToken token) {
            var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var roots = new HashSet<string>(files.Comparer);
            var models = new List<string>();
            foreach (var key in paths) {
                if (key.Length == 0) continue;
                files.Add(key.Normalize());
                var name = Path.GetFileName(key);
                if (name is kCharTxt or kCharYaml) roots.Add(Folder(key));
                if (name is kDsconfigYaml or kEnuconfigYaml) models.Add(Folder(key));
                if (result.AudioExamples.Count < 5 && IsAudio(key)) result.AudioExamples.Add(key);
            }
            // A DiffSinger bank can contain separate pitch, variance and acoustic model configs.
            // Only infer a singer from a model config when no parent already owns it.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string dir in models.OrderBy(r => r.Length)) {
                if (!roots.Any(r => dir.StartsWith(r, comparison))) {
                    roots.Add(dir);
                }
            }
            TextFile[] texts = [.. metadata.Select(m => new TextFile(paths[m.Index], m.Bytes, m.Declared))];
            // Older banks sometimes contain only oto.ini and audio, with no directory entries.
            foreach (var oto in texts.Where(f => Path.GetFileName(f.Path) == kOtoIni)) {
                if (!roots.Any(r => oto.Path.StartsWith(r, comparison))) {
                    roots.Add(oto.Path[..(oto.Path.IndexOf('/') + 1)]);
                }
            }
            if (roots.Count == 0) throw new InvalidDataException("没有找到声库，请选择包含 character.txt、oto.ini 或模型配置的完整压缩包。");
            string[] ordered = [.. roots.OrderByDescending(r => r.Length)];
            var groups = texts.ToLookup(f => ordered.FirstOrDefault(r => f.Path.StartsWith(r, comparison)));
            foreach (var root in roots) {
                token.ThrowIfCancellationRequested();
                TextFile[] parts = [.. groups[root]];
                var yaml = parts.FirstOrDefault(f => f.Path.Equals(root + kCharYaml, comparison));
                var config = yaml == null ? null : VoicebankConfig.Load(new MemoryStream(yaml.Bytes));
                string type = singerType ?? (SingerTypeUtils.SingerTypeFromName.ContainsKey(config?.SingerType ?? "")
                    ? config!.SingerType : files.Contains((root + kEnuconfigYaml).Normalize()) ? "enunu"
                    : files.Contains((root + kDsconfigYaml).Normalize()) ? "diffsinger" : "utau");
                TextFile[] otos = [.. parts.Where(f => Path.GetFileName(f.Path) == kOtoIni)];
                var character = parts.FirstOrDefault(f => f.Path.Equals(root + kCharTxt, comparison));
                var encoding = textEncoding ?? GuessTextEncoding(config, parts, otos, files, result.ArchiveEncoding, token);
                Encoding nameEncoding = characterEncoding ?? VoicebankEncoding.Named(config?.CharacterEncoding)
                    ?? (character != null ? VoicebankEncoding.Detect(character.Bytes, encoding) : null) ?? encoding;
                result.Banks.Add(new(root, type, encoding, nameEncoding));
                if (result.Examples.Count < 24) result.Examples.Add($"{root}{kCharTxt}  ·  {type}  ·  {nameEncoding.WebName}");
                if (character != null && result.Examples.Count < 24) {
                    using var reader = new StreamReader(new MemoryStream(character.Bytes), nameEncoding);
                    for (int i = 0; i < 3 && reader.ReadLine() is string line; i++) result.Examples.Add(Excerpt(line));
                }
                var check = CheckOtos(otos, files, encoding, token, result);
                result.OtoFiles += otos.Length;
                result.FoundAudio += check.found;
                result.ReferencedAudio += check.total;
                if (type == "utau" && check.found == 0) result.CanInstall = false;
            }
        }

        private static Encoding GuessTextEncoding(VoicebankConfig? config, TextFile[] parts, TextFile[] otos,
                HashSet<string> files, Encoding archiveEncoding, CancellationToken token) {
            Encoding? declared = VoicebankEncoding.Named(config?.TextFileEncoding);
            using var sample = new MemoryStream();
            // OTO 可能与 character.txt 来自不同语言环境，先判断未单独声明编码的 OTO。
            foreach (var file in parts.Where(f => f.Declared == null && Path.GetFileName(f.Path) != kCharYaml)
                     .OrderBy(f => Path.GetFileName(f.Path) == kOtoIni ? 0 : 1)) {
                int count = Math.Min(file.Bytes.Length, 65536);
                if (count < file.Bytes.Length) count = Array.LastIndexOf(file.Bytes, (byte)'\n', count - 1) + 1;
                if (Path.GetFileName(file.Path) != kOtoIni &&
                    sample.GetBuffer().AsSpan(0, (int)sample.Length).ContainsAnyExceptInRange((byte)0, (byte)127)) break;
                sample.Write(file.Bytes, 0, count);
                if (sample.Length >= 65536) break;
            }
            var detected = VoicebankEncoding.Detect(sample.ToArray(), declared);
            if (detected == null) return declared ?? otos.FirstOrDefault(f => f.Declared != null)?.Declared ?? Encoding.GetEncoding(932);
            var candidates = new[] { detected, declared, otos.FirstOrDefault(f => f.Declared != null)?.Declared,
                Encoding.GetEncoding(932), archiveEncoding }.OfType<Encoding>().Concat(SupportedEncodings);
            // 声库旧配置有时写死了错误的默认编码，按真正能找到的音频数量校正。
            Encoding? best = null;
            int mostFound = -1;
            foreach (var encoding in candidates.DistinctBy(e => e.CodePage)) {
                var check = CheckOtos(otos, files, encoding, token, null);
                if (check.found > mostFound) (best, mostFound) = (encoding, check.found);
                if (check.found == check.total && check.invalid == 0) break;
            }
            return best!;
        }

        private static string Excerpt(string line) => line.Length > 200 ? line[..200] + "…" : line;

        private static (int found, int total, int invalid) CheckOtos(TextFile[] otos, HashSet<string> files,
                Encoding encoding, CancellationToken token, VoicebankAnalysis? report) {
            var references = new HashSet<string>(files.Comparer);
            int found = 0, invalid = 0;
            foreach (var file in otos) {
                token.ThrowIfCancellationRequested();
                using var reader = new StreamReader(new MemoryStream(file.Bytes), file.Declared ?? encoding);
                var trace = new FileTrace { file = file.Path, lineNumber = -1 };
                while (reader.ReadLine() is string raw) {
                    token.ThrowIfCancellationRequested();
                    trace.line = raw.Trim();
                    trace.lineNumber++;
                    int number = trace.lineNumber + 1;
                    if (trace.line.Length == 0 || trace.line.StartsWith("#Charset:", StringComparison.OrdinalIgnoreCase)) continue;
                    var oto = ParseOto(trace.line, trace);
                    if (!oto.IsValid || string.IsNullOrEmpty(oto.Wav) || trace.line.Contains('\uFFFD')) {
                        invalid++;
                        if (report != null && report.Problems.Count < 10) report.Problems.Add($"{file.Path}:{number}  {Excerpt(trace.line)}");
                        continue;
                    }
                    if (report != null) {
                        report.ValidOtos++;
                        if (report.Examples.Count < 24) report.Examples.Add(Excerpt($"{file.Path}  ·  {oto.Wav}  →  {oto.Alias}"));
                    }
                    var key = AudioPath(file.Path, oto.Wav);
                    if (!references.Add(key)) continue;
                    if (IsAudio(key) && files.Contains(key)) found++;
                    else if (report != null && report.Problems.Count < 10) report.Problems.Add(Excerpt($"{file.Path}:{number}  →  {oto.Wav}"));
                    if (report == null && references.Count >= 256) return (found, references.Count, invalid);
                }
            }
            if (report != null) report.InvalidOtos += invalid;
            return (found, references.Count, invalid);
        }

        private static string AudioPath(string otoPath, string wav) {
            List<string> segments = [.. Folder(otoPath).Split('/', StringSplitOptions.RemoveEmptyEntries)];
            if (Path.IsPathRooted(wav) || wav.Contains(':')) return "\0" + wav;
            foreach (var segment in wav.Replace('\\', '/').Split('/')) {
                if (segment == "." || segment.Length == 0) continue;
                if (segment == "..") {
                    if (segments.Count == 0) return "\0" + wav;
                    segments.RemoveAt(segments.Count - 1);
                } else segments.Add(segment);
            }
            return string.Join('/', segments).Normalize();
        }
    }
}
