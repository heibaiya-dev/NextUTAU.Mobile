using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.NextRenderers;

/// <summary>限量复制系统流；压缩包不按条目路径解压，只暂存唯一的 DLL 或 SO。</summary>
internal static class RendererPackage
{
    private const int MaxBytes = 32 * 1024 * 1024;
    private const string LimitMessage = "渲染器文件或压缩包不能超过 32 MiB。请使用不含声库、模型或运行库的单文件版本。";
    private const string InvalidArchive = "请使用仅含一个渲染器 DLL 或 .so 工具的 ZIP，可附带说明文档，不支持多文件依赖包。";

    /// <summary>兼容不可定位的 Android 文档流；不会将外部 URI 转换成本机路径。</summary>
    internal static async Task<string> StageAsync(Stream input, string name, string folder, CancellationToken token)
    {
        ValidateName(name);
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is ".dll" or ".so") return await CopyAssemblyAsync(input, name, folder, token);
        if (extension != ".zip") throw new InvalidDataException(RendererInspection.WrongFormat);

        string archive = Path.Combine(folder, "source.zip");
        await CopyLimitedAsync(input, archive, token);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count is 0 or > 64) throw new InvalidDataException(InvalidArchive);
        ZipArchiveEntry? assembly = null;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            if (path.Length > 512 || path.Contains('\\') || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("压缩包包含不安全的路径或链接。");
            bool directory = path.EndsWith('/');
            foreach (string part in (directory ? path[..^1] : path).Split('/')) ValidateName(part);
            if (directory) continue;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe") throw new InvalidDataException(RendererInspection.WrongFormat);
            if (ext is ".md" or ".txt" or ".pdf" or ".rst" || Path.GetFileName(path).ToUpperInvariant() is "LICENSE" or "README") continue;
            if (ext is not (".dll" or ".so") || assembly != null) throw new InvalidDataException(InvalidArchive);
            if (entry.Length > MaxBytes) throw new InvalidDataException(LimitMessage);
            assembly = entry;
        }
        if (assembly == null) throw new InvalidDataException(InvalidArchive);
        await using Stream dll = assembly.Open();
        return await CopyAssemblyAsync(dll, Path.GetFileName(assembly.FullName), folder, token);
    }

    private static void ValidateName(string name)
    {
        // 纯后台校验，不从未授权的文件名构造路径，也不访问 UI 资源字典。
        string stem = name.Split('.')[0].ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name != name.Trim() || name.EndsWith('.') ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])))
            throw new InvalidDataException("文件名或压缩包路径无效，请检查后重新选择。");
    }

    private static async Task<string> CopyAssemblyAsync(Stream input, string name, string folder, CancellationToken token)
    {
        // Android 启动扫描的 *.dll 匹配区分大小写。
        string path = Path.Combine(folder, name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? name : Path.ChangeExtension(name, ".dll"));
        await CopyLimitedAsync(input, path, token);
        return path;
    }

    private static async Task CopyLimitedAsync(Stream input, string path, CancellationToken token)
    {
        await using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        byte[] buffer = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            if (file.Position + read > MaxBytes) throw new InvalidDataException(LimitMessage);
            await file.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (file.Position == 0) throw new InvalidDataException("选中的渲染器文件为空。");
    }
}
