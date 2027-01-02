using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenUtau.Classic;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.NextRenderers;

/// <summary>从系统选择器导入工具。原生库按用途登记，托管渲染器仍由宿主在下次启动时加载。</summary>
public static class RendererImport
{
    private static bool importing;

    /// <summary>用户授权、安装并持久化成功后返回 true。返回键、取消或检查失败不会安装。</summary>
    public static async Task<bool> RunAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess()) return await Dispatcher.UIThread.InvokeAsync(RunAsync);
        if (importing) return false;
        importing = true;
        DirectoryInfo? staging = null;
        try
        {
            if (OperatingSystem.IsIOS() || OperatingSystem.IsBrowser())
                throw new PlatformNotSupportedException("此平台不支持安装外部托管渲染器。");
            IStorageProvider? provider = AppService.GetTopLevel()?.StorageProvider;
            if (provider is not { CanOpen: true }) throw new IOException("系统文件选择器不可用。");
            // Android 文档提供者不一定为 DLL 提供正确的 MIME 类型，选择后以内容为准。
            IReadOnlyList<IStorageFile> files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入渲染器、重采样器或拼接器（.so / .dll / .zip）",
                AllowMultiple = false,
            });
            if (files.Count == 0) return false;
            using IStorageFile selected = files[0];
            string name = selected.Name;
            staging = Directory.CreateTempSubdirectory("nextutau-renderer-");
            string folder = staging.FullName;
            string path = string.Empty;
            string details = string.Empty;
            bool native = false;
            byte[] fingerprint = [];
            await LoadingPopupService.RunAsync("正在检查渲染器…", async (_, token) =>
            {
                await using Stream input = await selected.OpenReadAsync();
                await Task.Run(async () =>
                {
                    path = await RendererPackage.StageAsync(input, name, folder, token);
                    native = path.EndsWith(".so", StringComparison.OrdinalIgnoreCase);
                    if (native)
                    {
                        if (!OperatingSystem.IsAndroid()) throw new PlatformNotSupportedException("仅 Android 可安装 .so 工具。");
                        NativeTool.Validate(path);
                    }
                    else
                    {
                        details = RendererInspection.Validate(path, token);
                        PluginManagementService.ValidateForInstall(path);
                    }
                    await using FileStream source = File.OpenRead(path);
                    fingerprint = await SHA256.HashDataAsync(source, token);
                }, token);
                token.ThrowIfCancellationRequested();
            });

            string? role = native ? await NativeToolStore.ChooseRoleAsync(path) : null;
            if (native)
            {
                if (role is null or "cancel") return false;
                details = $"{NativeToolStore.Label(role)} · 原生代码将以应用权限运行，可能访问工程文件或导致崩溃。只安装来源可信的工具。";
            }
            string? answer = await OptionConfirmPopupService.ShowAsync(L.S("PluginManager.TrustTitle"),
                string.Format(L.S("PluginManager.TrustQuestion"), Path.GetFileName(path)) + "\n" + details +
                "\n\n" + L.S("PluginManager.TrustMessage"),
                [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                 new OptionConfirmOption(L.S("PluginManager.Continue"), "continue", isDestructive: true)]);
            if (answer != "continue") return false;

            if (native)
            {
                await LoadingPopupService.RunAsync(L.S("PluginManager.Checking"), _ => Task.Run(() =>
                {
                    NativeToolStore.Install(path, role!, fingerprint);
                    Compatibility.WindowsBridge.Refresh();
                }));
                await OptionConfirmPopupService.ShowAsync("原生工具已安装",
                    $"{Path.GetFileName(path)} · {NativeToolStore.Label(role!)}\n可在轨道渲染设置中选择。重采样器和拼接器位于 CLASSIC 下。",
                    [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isPrimary: true, isDefault: true)]);
                return true;
            }

            await LoadingPopupService.RunAsync(L.S("PluginManager.Checking"), 0, async loading =>
            {
                await Task.Run(async () =>
                {
                    // 确认期间只保留应用私有副本；安装前再次核对摘要和渲染器 ID。
                    await using FileStream source = File.OpenRead(path);
                    if (!fingerprint.AsSpan().SequenceEqual(SHA256.HashData(source)))
                        throw new IOException("渲染器文件已改变，请重新选择。");
                    RendererInspection.Validate(path, default);
                    await PluginManagementService.InstallAsync(path, loading);
                });
                await ServiceHub.FlushFileSystemAsync();
                loading.UpdateProgress(100, L.S("PluginManager.Completed"));
            });
            await OptionConfirmPopupService.ShowAsync("渲染器已安装",
                $"{details}\n\n请保存工程，手动完全退出应用后重新启动，再到兼容声库轨道的渲染设置中选择。可在插件管理中禁用或卸载。",
                [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isPrimary: true, isDefault: true)]);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            Log.Warning(ex, "Renderer import failed");
            string message = ex is DllNotFoundException ? $"无法加载 Android 原生库，请核对架构、系统版本和依赖。\n{ex.Message}" : ex.Message;
            await OptionConfirmPopupService.ShowAsync("无法导入渲染器", message,
                [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isPrimary: true, isDefault: true)]);
            return false;
        }
        finally
        {
            importing = false;
            try { staging?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not remove temporary renderer files");
            }
        }
    }
}
