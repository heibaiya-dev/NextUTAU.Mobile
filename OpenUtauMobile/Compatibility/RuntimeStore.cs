using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;

namespace OpenUtauMobile.Compatibility;

/// <summary>管理用户选择安装的 Boxedwine 及 Wine 文件系统。宿主负责串行化安装、运行与卸载。</summary>
public static class RuntimeStore
{
    private sealed record Asset(string Entry, string Name, int Size, string Sha256);
    private sealed record Package(string Url, Asset Archive, Asset[] Files);

    private static readonly Package Engine = new(
        "https://registry.npmjs.org/@ai-ecoverse/wasm-boxedwine/-/wasm-boxedwine-26.1.0-2.tgz",
        new("", "wasm-boxedwine-26.1.0-2.tgz", 17221715, "15F61145B4BAA5E295A52237E5DE185709FDA5F615E79742EFD70A09C67E7FA6"),
        [
            new("package/engine/boxedwine.js", "boxedwine.js", 329314, "60345495C8D5BB078CF95AAC8BBF19426A96EA28735A18B5AE47EB7E43F570EA"),
            new("package/engine/boxedwine.wasm", "boxedwine.wasm", 4432046, "33A650252AA86E5CF97F225C6BDD078411011B4E9FEF30BCD228C69F460ED435"),
            new("package/LICENSE", "Boxedwine-LICENSE.txt", 17992, "32B1062F7DA84967E7019D01AB805935CAA7AB7321A7CED0E30EBE75E5DF1670"),
            new("package/THIRD-PARTY-NOTICES.md", "THIRD-PARTY-NOTICES.md", 64446, "82F580559ECAE23B51F0CDC91F5F6C2F10D405897A333A946D105DD4878A4B59"),
        ]);

    private static readonly Package Filesystem = new(
        "https://registry.npmjs.org/@ai-ecoverse/boxedwine-fs/-/boxedwine-fs-48.0.0-1.tgz",
        new("", "boxedwine-fs-48.0.0-1.tgz", 94997160, "326BBA2CBD8D89401BB0EEC66C1F853CA155D8DC2E4446BB9F74648ABB8A0319"),
        [
            new("package/fs/TinyCore15Wine11.0-web.zip", "wine.zip", 96629131, "BE55B078D6937D4AD5D0FB45D152307121B193A6E51C43D7CAB3AE26E001D64E"),
            new("package/LICENSE", "Wine-LICENSE.txt", 49550, "29F28896A466CE2ADB32E12A9C6D4E0F22D83FC9C45D8543F5E569428F57942F"),
            new("package/SOURCES.md", "SOURCES.md", 3255, "B1D563CC19207DF486EDB35BBB8292EE5758CCF002CD18AB9BE5BC7691E344FE"),
        ]);

    private static readonly byte[] Origin = Encoding.UTF8.GetBytes(
        $"Boxedwine (GPL-2.0-or-later)\n{Engine.Url}\nSHA-256 {Engine.Archive.Sha256}\n" +
        $"Corresponding source and build instructions: {Engine.Archive.Name} (package/source, package/patches)\n\n" +
        $"TinyCore 15 + Wine 11.0 (i386)\n{Filesystem.Url}\nSHA-256 {Filesystem.Archive.Sha256}\n" +
        "Sources: SOURCES.md. Build profiles and patches: package/patches in the filesystem archive.\n");
    private static readonly Asset OriginFile = new("", "ORIGIN.txt", Origin.Length, Convert.ToHexString(SHA256.HashData(Origin)));
    private static readonly Asset[] InstalledFiles = [.. Engine.Files, .. Filesystem.Files, Engine.Archive, OriginFile];
    private static string SlotA => Path.Combine(PathManager.Inst.DataPath, "NextUTAU-Boxedwine-A");
    private static string SlotB => Path.Combine(PathManager.Inst.DataPath, "NextUTAU-Boxedwine-B");
    private static string Marker => Path.Combine(PathManager.Inst.DataPath, ".nextutau-boxedwine-b");

    /// <summary>当前生效的运行库目录。重新安装后请重新读取。</summary>
    public static string Root => File.Exists(Marker) ? SlotB : SlotA;

    /// <summary>仅快速检查文件存在且大小正确。运行新安装的程序前可执行完整校验。</summary>
    public static bool Installed
    {
        get
        {
            string root = Root;
            return InstalledFiles.All(asset =>
            {
                var file = new FileInfo(Path.Combine(root, asset.Name));
                return file.Exists && file.Length == asset.Size;
            });
        }
    }

    /// <summary>逐文件校验已安装的引擎、虚拟盘、许可和引擎源码包。</summary>
    public static async Task VerifyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = Root;
        foreach (var asset in InstalledFiles)
        {
            await using var stream = File.OpenRead(Path.Combine(root, asset.Name));
            await CopyCheckedAsync(stream, Stream.Null, asset, null, token).ConfigureAwait(false);
        }
    }

    /// <summary>通过固定 HTTPS 地址下载两个版本锁定的发行包，禁止跟随任何重定向。</summary>
    public static async Task InstallAsync(IProgress<double> progress, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        await InstallCoreAsync(client, null, null, progress, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>按引擎、文件系统的顺序读取原始 tgz。支持不可寻址流，调用方保留流的所有权。</summary>
    public static Task InstallAsync(Stream engine, Stream filesystem, IProgress<double> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(filesystem);
        return InstallCoreAsync(null, engine, filesystem, progress, token);
    }

    private static async Task InstallCoreAsync(HttpClient? client, Stream? engine, Stream? filesystem,
        IProgress<double> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string current = Root;
        string next = current == SlotA ? SlotB : SlotA;
        ClearSlot(next);
        Directory.CreateDirectory(next);
        try
        {
            long total = InstalledFiles.Sum(file => file.Size) + Filesystem.Archive.Size;
            long completed = 0;
            int lastPercent = 0;
            progress.Report(0);
            void Advance(int count)
            {
                completed += count;
                int percent = (int)(completed * 99 / total);
                if (percent > lastPercent)
                {
                    lastPercent = percent;
                    progress.Report(percent);
                }
            }

            await UnpackAsync(Engine, engine, client, next, Advance, token).ConfigureAwait(false);
            await UnpackAsync(Filesystem, filesystem, client, next, Advance, token).ConfigureAwait(false);
            // 保留引擎原包，其中包含 GPL 对应源码、两个补丁、固定版本和构建脚本。
            File.Delete(Path.Combine(next, Filesystem.Archive.Name));
            await File.WriteAllBytesAsync(Path.Combine(next, OriginFile.Name), Origin, token).ConfigureAwait(false);
            Advance(Origin.Length);
            token.ThrowIfCancellationRequested();
            // 对同一文件系统中的标记做一次原子创建或删除；提交前始终使用旧目录。
            if (next == SlotB)
            {
                using var marker = new FileStream(Marker, FileMode.CreateNew, FileAccess.Write);
            }
            else
            {
                File.Delete(Marker);
            }
        }
        catch
        {
            ClearSlot(next);
            throw;
        }
        // 提交后若旧文件仍被占用，下一次安装或移除会再次清理。
        try { ClearSlot(current); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        progress.Report(100);
    }

    private static async Task UnpackAsync(Package package, Stream? input, HttpClient? client,
        string folder, Action<int> advance, CancellationToken token)
    {
        var archive = package.Archive;
        await using var file = new FileStream(Path.Combine(folder, archive.Name), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input == null)
        {
            using var response = await client!.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is long size && size != archive.Size)
            {
                throw new InvalidDataException($"下载不完整：{archive.Name}");
            }
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await CopyCheckedAsync(body, file, archive, advance, token).ConfigureAwait(false);
        }
        else
        {
            await CopyCheckedAsync(input, file, archive, advance, token).ConfigureAwait(false);
        }

        // 完整校验压缩包后才交给解压器；输出路径全部取自内置清单，忽略所有其他成员。
        file.Position = 0;
        await using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip);
        var pending = package.Files.ToDictionary(asset => asset.Entry, StringComparer.Ordinal);
        while (pending.Count > 0 && await tar.GetNextEntryAsync(cancellationToken: token).ConfigureAwait(false) is { } entry)
        {
            if (!pending.Remove(entry.Name, out var asset))
            {
                continue;
            }
            if (entry.EntryType != TarEntryType.RegularFile || entry.Length != asset.Size || entry.DataStream == null)
            {
                throw new InvalidDataException($"安装包成员无效：{asset.Name}");
            }
            await using var output = new FileStream(Path.Combine(folder, asset.Name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            await CopyCheckedAsync(entry.DataStream, output, asset, advance, token).ConfigureAwait(false);
        }
        if (pending.Count > 0)
        {
            throw new InvalidDataException($"安装包缺少必要文件：{archive.Name}");
        }
    }

    /// <summary>最多读取期望字节数加一，防止未知长度的网络响应或离线流超量写入。</summary>
    private static async Task CopyCheckedAsync(Stream source, Stream target, Asset asset,
        Action<int>? advance, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int remaining = asset.Size;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), token)
                .ConfigureAwait(false);
            if (read == 0 || read > remaining)
            {
                if (read != 0 || remaining != 0 || Convert.ToHexString(hash.GetHashAndReset()) != asset.Sha256)
                {
                    throw new InvalidDataException($"文件大小或 SHA-256 校验失败：{asset.Name}");
                }
                return;
            }
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            remaining -= read;
            advance?.Invoke(read);
        }
    }

    /// <summary>只移除运行库及安装中断留下的备用目录，保留用户导入的重采样器。</summary>
    public static void Remove()
    {
        ClearSlot(SlotA);
        ClearSlot(SlotB);
        File.Delete(Marker);
    }

    private static void ClearSlot(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("运行库目录不能是符号链接。");
        }
        foreach (var asset in InstalledFiles.Append(Filesystem.Archive))
        {
            File.Delete(Path.Combine(directory, asset.Name));
        }
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
        }
    }
}
