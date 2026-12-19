using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.WindowsPrograms;

/// <summary>暂存一份 32 位原生 Windows 控制台重采样器及其同目录依赖，绝不执行待检查的程序。</summary>
internal static class ProgramPackage
{
    internal const string WrongFormat = "请选择 Windows x86 32 位原生控制台重采样器 EXE。图形界面程序、安装器、托管程序集和其他架构的程序不能在此使用。";
    private const string WrongArchitecture = "当前 Windows 兼容层仅支持 32 位 x86 控制台重采样器。请改用 x86 版本，不能使用 64 位 PE32+ 或 ARM 程序。";
    private const string BadPackage = "ZIP 需要包含一个 EXE 及同级 DLL、说明或配置文件，可套一层文件夹。请移除多余程序、安装器或子目录。";
    private const string BadPath = "文件名或压缩包路径不安全，请检查后重新选择。";
    private const int MaxBytes = 64 * 1024 * 1024;
    private const string Oversize = "导入文件和解压后的内容均不能超过 64 MiB。";

    /// <summary>以内容摘要区分同名程序和不同依赖版本，避免复用旧版的渲染缓存。</summary>
    internal static async Task<WindowsProgram> StageAsync(Stream input, string name, string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckName(name);
        string executable;
        switch (Path.GetExtension(name).ToLowerInvariant())
        {
            case ".exe":
                executable = Path.Combine(folder, name);
                await CopyAsync(input, executable, MaxBytes, token);
                CheckImage(executable, dll: false);
                break;
            case ".zip":
                executable = await UnpackAsync(input, folder, token);
                break;
            default:
                throw new InvalidDataException(WrongFormat);
        }
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path) + "\0"));
            await using FileStream file = File.OpenRead(path);
            hash.AppendData(await SHA256.HashDataAsync(file, token));
        }
        string slug = string.Concat(Path.GetFileNameWithoutExtension(executable)
            .Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(24)).Trim('-', '_');
        if (slug.Length == 0) slug = "resampler";
        string id = $"{slug}-{Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 6))}";
        return new WindowsProgram(id, folder, executable, false);
    }

    /// <summary>检查 PE 头与子系统，拦截 x64、托管、非控制台程序及伪装的 DLL。</summary>
    internal static void CheckImage(string path, bool dll)
    {
        using FileStream file = File.OpenRead(path);
        using PEReader reader = new(file);
        PEHeaders headers = reader.PEHeaders;
        if (headers.PEHeader is not { } image) throw new InvalidDataException(WrongFormat);
        if (image.Magic == PEMagic.PE32Plus || headers.CoffHeader.Machine != Machine.I386)
            throw new InvalidDataException(WrongArchitecture);
        if (image.Magic != PEMagic.PE32 || headers.IsDll != dll || headers.CorHeader != null ||
            (headers.CoffHeader.Characteristics & Characteristics.ExecutableImage) == 0 ||
            (!dll && (image.Subsystem != Subsystem.WindowsCui || image.AddressOfEntryPoint == 0)) ||
            headers.SectionHeaders.Length == 0 || headers.SectionHeaders.Any(section => section.SizeOfRawData < 0 ||
                (section.SizeOfRawData > 0 && (section.PointerToRawData < 0 || (long)section.PointerToRawData + section.SizeOfRawData > file.Length))))
            throw new InvalidDataException(dll ? "压缩包中存在无效的依赖，请使用同版本的 32 位原生 Windows DLL。" : WrongFormat);
    }

    /// <summary>先校验整个目录表，仅允许同目录平铺文件，落盘时只使用已审核的末级名称。</summary>
    private static async Task<string> UnpackAsync(Stream input, string folder, CancellationToken token)
    {
        string archive = Path.Combine(folder, ".source.zip");
        await CopyAsync(input, archive, MaxBytes, token);
        using FileStream packed = new(archive, FileMode.Open, FileAccess.Read, FileShare.None, 65536, FileOptions.DeleteOnClose);
        using ZipArchive zip = new(packed, ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > 128) throw new InvalidDataException(BadPackage);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        string? prefix = null;
        string? executable = null;
        long remaining = MaxBytes;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            if (path.Length > 320 || path.Contains('\\') || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException(BadPath);
            string[] parts = path.Split('/');
            if (parts.Length > 2) throw new InvalidDataException(BadPackage);
            string parent = parts.Length == 2 ? parts[0] : string.Empty;
            if (parts.Length == 2) CheckName(parent);
            prefix ??= parent;
            if (parent != prefix) throw new InvalidDataException(BadPackage);
            if (path.EndsWith('/')) continue;
            string name = parts[^1];
            CheckName(name);
            if (!names.Add(name)) throw new InvalidDataException("压缩包中存在同名文件。");
            if (entry.Length < 0 || entry.Length > remaining) throw new InvalidDataException(Oversize);
            remaining -= entry.Length;
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension == ".exe" && executable == null) executable = Path.Combine(folder, name);
            else if (extension is not (".dll" or ".ini" or ".json" or ".yaml" or ".yml" or ".txt" or ".md" or ".cfg" or
                ".conf" or ".xml" or ".dat" or ".bin" or ".csv" or ".toml" or ".pdf") && name.ToUpperInvariant() is not ("LICENSE" or "README"))
                throw new InvalidDataException(BadPackage);
        }
        if (executable == null) throw new InvalidDataException(BadPackage);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) continue;
            string target = Path.Combine(folder, Path.GetFileName(entry.FullName));
            await using Stream data = entry.Open();
            await CopyAsync(data, target, entry.Length, token);
            if (new FileInfo(target).Length != entry.Length) throw new InvalidDataException("压缩包内容不完整。");
            if (target == executable) CheckImage(target, dll: false);
            else if (target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) CheckImage(target, dll: true);
        }
        return executable;
    }

    /// <summary>拒绝路径穿越、Windows 保留设备名、控制字符与命令行元字符。</summary>
    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 150 || name != name.Trim() || name.StartsWith('.') || name.EndsWith('.') ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format || "<>:\"/\\|?*&^%!`$;".Contains(c)))
            throw new InvalidDataException(BadPath);
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])))
            throw new InvalidDataException(BadPath);
    }

    private static async Task CopyAsync(Stream input, string path, long limit, CancellationToken token)
    {
        await using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Position + count > limit) throw new InvalidDataException(Oversize);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
}
