using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Compressors.Deflate;
using SharpCompress.Readers;
using static OpenUtau.Classic.VoicebankLoader;

namespace OpenUtau.Classic
{
    /// <summary>快装预览和解包共用的条目校验。写入位置始终由已检查的目录表决定。</summary>
    internal static class VoicebankArchive
    {
        /// <summary>按实际文件系统处理重名，拒绝路径穿越、链接、加密和无效的控制字符。</summary>
        internal static string EntryPath(IEntry entry)
        {
            if (entry.IsEncrypted) throw new InvalidDataException("压缩包含有加密文件，请先解密后重新打包。");
            string key = (entry.Key ?? "").Replace('\\', '/');
            if (key.StartsWith('/') || key.Contains(':') || key.Any(char.IsControl) ||
                !string.IsNullOrEmpty(entry.LinkTarget) || ((entry.Attrib ?? 0) >> 16 & 0xf000) == 0xa000)
            {
                throw new InvalidDataException($"不安全的压缩包路径 {key}");
            }
            string[] parts = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => p == ".." || (p != "." && p.TrimEnd(' ', '.').Length == 0)) || parts.Length > 128)
                throw new InvalidDataException($"不安全的压缩包路径 {key}");
            key = string.Join('/', parts.Where(p => p != "."));
            if (entry.IsDirectory || key.Length == 0 || key.StartsWith("__MACOSX/", StringComparison.Ordinal) ||
                key.Equals("install.txt", StringComparison.OrdinalIgnoreCase)) return "";
            string name = Path.GetFileName(key).ToLowerInvariant();
            return name is kCharTxt or kCharYaml or kOtoIni or kDsconfigYaml or kEnuconfigYaml or "prefix.map"
                ? key[..^name.Length] + name : key;
        }

        /// <summary>完整校验后才允许创建暂存文件。目录路径不能同时用作文件。</summary>
        internal static void CheckPaths(string[] paths)
        {
            HashSet<string> unique = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string key in paths)
            {
                if (key.Length == 0) continue;
                if (key.Contains('\uFFFD') || !unique.Add(key))
                    throw new InvalidDataException($"文件名无法解码或重复，请切换压缩包编码。{key}");
            }
            foreach (string key in unique)
            {
                for (int i = key.IndexOf('/'); i >= 0; i = key.IndexOf('/', i + 1))
                {
                    if (unique.Contains(key[..i])) throw new InvalidDataException($"文件和文件夹重名。{key}");
                }
            }
        }

        /// <summary>
        /// 正常包按目录直接取所需文件。部分 ZIP 的目录偏移有误，随机访问会在
        /// GetLocalHeader 失败，此时只顺序扫描一次并与目录逐项核对，不接受残缺包。
        /// </summary>
        internal static void Read(string path, ReaderOptions options, IArchive archive, IArchiveEntry[] entries,
            string[] paths, bool metadataOnly, Action<int, Stream> consume, CancellationToken token)
        {
            bool Wanted(int i) => paths[i].Length > 0 && (!metadataOnly ||
                Path.GetFileName(paths[i]) is kCharTxt or kCharYaml or kOtoIni or "prefix.map");
            int index = 0;
            try
            {
                // 固实压缩的 7z 或 RAR 共有解码字典，逐个随机访问会反复解压前面的音频。
                bool solid = archive.Type != ArchiveType.Zip && archive.IsSolid;
                for (; !solid && index < entries.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Wanted(index)) continue;
                    Stream input;
                    try
                    {
                        input = entries[index].OpenEntryStream();
                    }
                    catch (Exception error) when (archive.Type == ArchiveType.Zip &&
                        error is ArchiveOperationException or EndOfStreamException or InvalidDataException)
                    {
                        // 尚未创建当前条目的输出，已成功写出的文件无需重复覆盖。
                        break;
                    }
                    using (input) consume(index, input);
                }
                if (index == entries.Length) return;
                Dictionary<string, int> pending = new(StringComparer.Ordinal);
                for (int i = index; i < entries.Length; i++)
                {
                    if (Wanted(i) && !pending.TryAdd(paths[i], i))
                        throw new InvalidDataException($"无法区分重名文件。{paths[i]}");
                }
                using FileStream? file = solid ? null : File.OpenRead(path);
                using IReader reader = solid ? archive.ExtractAllEntries() : ReaderFactory.OpenReader(file!, options);
                if (!solid && reader.ArchiveType != ArchiveType.Zip) throw new InvalidDataException("无法按 ZIP 格式读取声库。");
                while (pending.Count != 0 && reader.MoveToNextEntry())
                {
                    token.ThrowIfCancellationRequested();
                    string key = EntryPath(reader.Entry);
                    if (key.Length == 0 || !pending.Remove(key, out int match)) continue;
                    index = match;
                    using Stream input = reader.OpenEntryStream();
                    consume(match, input);
                }
                if (pending.Count != 0)
                    throw new InvalidDataException($"压缩包缺少完整的文件头或数据，请检查分卷或重新下载。{pending.Keys.First()}");
            }
            catch (Exception error) when (error is SharpCompressException or EndOfStreamException)
            {
                string name = index < paths.Length ? paths[index] : Path.GetFileName(path);
                throw new InvalidDataException($"声库解压失败，请检查压缩包和分卷是否完整。{name}", error);
            }
        }

        /// <summary>复制过程中支持取消，严格检查解压后长度和 ZIP 目录中的 CRC32。</summary>
        internal static void Copy(Stream input, Stream output, IArchiveEntry entry, string key,
            byte[] block, CancellationToken token)
        {
            CRC32? checksum = entry.Archive.Type == ArchiveType.Zip ? new CRC32() : null;
            long written = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int length = input.Read(block, 0, block.Length);
                if (length == 0) break;
                written += length;
                if (written > entry.Size) throw new InvalidDataException($"解压长度超过目录记录。{key}");
                checksum?.SlurpBlock(block, 0, length);
                output.Write(block, 0, length);
            }
            if (written != entry.Size || (checksum != null && unchecked((uint)checksum.Crc32Result) != unchecked((uint)entry.Crc)))
                throw new InvalidDataException($"文件不完整或校验失败，请重新下载压缩包。{key}");
        }
    }
}
