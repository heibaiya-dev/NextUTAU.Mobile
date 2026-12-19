using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.WindowsPrograms;

/// <summary>应用私有目录中已获信任的 Windows 程序。安装目录和主程序均为绝对路径。</summary>
public sealed record WindowsProgram(string Id, string Folder, string Executable, bool Is64Bit);

/// <summary>管理兼容层的独立程序目录。导入和启动枚举时都不会运行任何 Windows 程序。</summary>
public static class ProgramStore
{
    private static bool importing;
    private static string Root => Path.GetFullPath(Path.Combine(PathManager.Inst.DataPath, "WindowsPrograms"));

    /// <summary>仅枚举已完整安装的目录，不读取完整文件；目录不可读或单个安装损坏不阻止启动。</summary>
    public static IReadOnlyList<WindowsProgram> List()
    {
        List<WindowsProgram> programs = [];
        try
        {
            string root = Root;
            if (!Directory.Exists(root) || IsLink(root)) return programs;
            foreach (string folder in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (InspectFolder(folder) is { } item) programs.Add(item);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Ignoring incomplete Windows program {Folder}", folder);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not enumerate installed Windows programs");
        }
        programs.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Id, right.Id));
        return programs;
    }

    /// <summary>从 Android 系统文件流导入 EXE 或 ZIP，检查通过后征求信任，再原子发布到安装目录。</summary>
    public static async Task<WindowsProgram?> ImportAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess()) return await Dispatcher.UIThread.InvokeAsync(ImportAsync);
        if (importing) return null;
        importing = true;
        string? pending = null;
        try
        {
            IStorageProvider? provider = AppService.GetTopLevel()?.StorageProvider;
            if (provider is not { CanOpen: true }) throw new IOException("系统文件选择器不可用。");
            IReadOnlyList<IStorageFile> files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 32 位 Windows 重采样器（.exe 或 .zip）",
                AllowMultiple = false,
            });
            if (files.Count == 0) return null;
            using IStorageFile selected = files[0];
            string name = selected.Name;
            string root = Root;
            Directory.CreateDirectory(root);
            if (IsLink(root)) throw new IOException("安装目录不能是链接。");
            pending = Path.Combine(root, $".import-{Guid.NewGuid():N}");
            Directory.CreateDirectory(pending);
            WindowsProgram? candidate = null;
            await LoadingPopupService.RunAsync("正在检查 Windows 重采样器…", async (_, token) =>
            {
                await using Stream input = await selected.OpenReadAsync();
                candidate = await Task.Run(() => ProgramPackage.StageAsync(input, name, pending, token), token);
                token.ThrowIfCancellationRequested();
            });
            if (candidate == null) return null;
            string destination = Path.Combine(root, candidate.Id);
            if (Directory.Exists(destination)) throw new IOException("此版本已安装，可在 Windows 兼容层中选择。");
            string? answer = await OptionConfirmPopupService.ShowAsync("信任 Windows 重采样器？",
                $"{Path.GetFileName(candidate.Executable)} · x86 32 位\n\n" +
                "渲染时，第三方 Windows 程序会接触音源文件、渲染参数和输出音频。恶意程序可能读取、修改或泄露数据。请仅安装来自可信来源的程序。\n\n" +
                "本次只检查文件格式。请确认它支持 UTAU 命令行重采样参数，实际兼容性需在渲染时确认。",
                [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                 new OptionConfirmOption("信任并安装", "install", isDestructive: true)]);
            if (answer != "install") return null;

            // 同一私有文件系统内移动整个目录，旧版本、同名程序和失败导入互不覆盖。
            Directory.Move(pending, destination);
            pending = null;
            return candidate with
            {
                Folder = destination,
                Executable = Path.Combine(destination, Path.GetFileName(candidate.Executable)),
            };
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Log.Warning(ex, "Windows resampler import failed");
            string message = ex is BadImageFormatException ? ProgramPackage.WrongFormat : ex.Message;
            await OptionConfirmPopupService.ShowAsync("无法导入 Windows 重采样器", message,
                [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isDefault: true, isPrimary: true)]);
            return null;
        }
        finally
        {
            importing = false;
            if (pending != null)
            {
                try { Directory.Delete(pending, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Could not remove temporary Windows import");
                }
            }
        }
    }

    /// <summary>只删除本库当前能识别的准确记录，调用方先确认该重采样器没有正在进行的任务。</summary>
    public static void Remove(WindowsProgram item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string root = Root;
        if (!ValidId(item.Id) || IsLink(root)) throw new IOException("无效的 Windows 程序标识。");
        string folder = Path.Combine(root, item.Id);
        if (InspectFolder(folder) != item) throw new IOException("程序位置已改变，请刷新列表后重试。");
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>只检查本库生成的固定格式目录，跳过暂存目录和所有文件系统链接。</summary>
    private static WindowsProgram? InspectFolder(string folder)
    {
        string id = Path.GetFileName(folder);
        if (!ValidId(id) || IsLink(folder)) return null;
        string? executable = null;
        foreach (string path in Directory.EnumerateFileSystemEntries(folder))
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (executable != null) return null;
            executable = path;
        }
        if (executable == null) return null;
        ProgramPackage.CheckImage(executable, dll: false);
        return new WindowsProgram(id, folder, executable, false);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool ValidId(string id) => id is { Length: >= 14 and <= 37 } && id[^13] == '-' &&
        id[..^13].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && id[^12..].All(char.IsAsciiHexDigit);
}
