using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using OpenUtauMobile.WindowsPrograms;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.Compatibility;

/// <summary>从设置或编辑器打开的 Windows 命令行重采样器管理面板。</summary>
public partial class WindowsPanel : PopupDialogControl
{
    private static bool showing;
    protected override PopupDialogWidthPreset WidthPreset => PopupDialogWidthPreset.Wide;

    /// <summary>横屏使用并排面板；窄屏合成一列，共享滚动视口。</summary>
    public WindowsPanel()
    {
        InitializeComponent();
        Workspace.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 480;
            Grid.SetColumnSpan(RuntimeSection, wide ? 1 : 2);
            Grid.SetColumnSpan(ProgramSection, wide ? 1 : 2);
            Grid.SetRow(ProgramSection, wide ? 0 : 1);
            Grid.SetColumn(ProgramSection, wide ? 1 : 0);
        };
    }

    /// <summary>仅检查本地安装状态。下载、运行和删除均需用户主动操作。</summary>
    public static async Task ShowAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(ShowAsync);
            return;
        }
        if (showing) return;
        showing = true;
        try
        {
            WindowsPanelModel model = new();
            await model.RefreshAsync();
            await PopupService.Show<object>(new WindowsPanel(), model);
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法打开 Windows 兼容层面板");
            ToastService.Enqueue(WindowsPanelModel.T("无法读取兼容层状态，请稍后重试。", "Could not read the runtime status. Try again later."));
        }
        finally
        {
            showing = false;
        }
    }
}

/// <summary>安装与程序列表均从桥接服务读取。工作期间拦截重复操作和父弹窗的返回请求。</summary>
internal sealed class WindowsPanelModel : PopupViewModelBase
{
    private const string Packages = "@ai-ecoverse/wasm-boxedwine 26.1.0-2\n@ai-ecoverse/boxedwine-fs 48.0.0-1";

    /// <summary>保持与移动端其他工具一致的首选语言和英文回退。</summary>
    internal static string T(string zh, string en) =>
        LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans" ? zh : en;

    public string Title => T("Windows 兼容层", "Windows runtime");
    public string Support => T("转译 x86 32 位 UTAU 命令行重采样器。不支持 64 位 EXE 或 Windows 图形界面。",
        "Runs 32-bit x86 UTAU command-line resamplers. 64-bit EXEs and Windows GUI apps are unsupported.");
    public string Performance => T("首次启动可能需要几分钟。建议预留至少 1.5 GiB 可用内存，使用 Android System WebView 137 或更新版本。",
        "The first run can take several minutes. Allow 1.5 GiB of free RAM and use Android System WebView 137 or newer.");
    public string Space => T("下载约 107 MiB，建议预留 400 MiB 存储空间。", "107 MiB download. Allow 400 MiB of free storage.");
    public string Download => T("下载安装", "Download");
    public string Offline => T("离线安装", "Install offline");
    public string Sources => T("来源与许可", "Licenses");
    public string ProgramsTitle => T("重采样器", "Resamplers");
    public string Import => T("导入 EXE 或 ZIP", "Import EXE or ZIP");
    public string Trust => T("仅导入可信程序。安装兼容层后，可逐个测试重采样器。", "Import trusted files only. Install the runtime to test individual resamplers.");
    public string Usage => T("安装后无需重启。在轨道渲染设置中选择 CLASSIC → 重采样器 → Win32/程序名。",
        "No restart needed. In track rendering settings, select CLASSIC → Resampler → Win32/program name.");
    private string Details => T("从 npm 获取以下两个原始 .tgz 包，安装前校验 SHA-256。", "Both original .tgz packages come from npm. SHA-256 is verified before installation.")
        + "\n\n" + Packages + "\n\nBoxedwine · GPL-2.0-or-later\nWine 11 · LGPL-2.1-or-later\n"
        + T("TinyCore Linux 15 及其他组件按各自许可分发，详见原包的许可与源码说明。",
            "TinyCore Linux 15 and other components have their own licenses. See the original packages for notices and sources.");

    [Reactive] public bool Busy { get; private set; }
    [Reactive] public bool Installed { get; private set; }
    [Reactive] public string Status { get; private set; } = string.Empty;
    [Reactive] public WindowsProgramRow[] Programs { get; private set; } = [];

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> DownloadCommand { get; }
    public ReactiveCommand<Unit, Unit> OfflineCommand { get; }
    public ReactiveCommand<Unit, Unit> UninstallCommand { get; }
    public ReactiveCommand<Unit, Unit> SourcesCommand { get; }
    public ReactiveCommand<Unit, Unit> ImportCommand { get; }
    public ReactiveCommand<WindowsProgram, Unit> TestCommand { get; }
    public ReactiveCommand<WindowsProgram, Unit> RemoveCommand { get; }

    /// <summary>命令统一经过互斥和错误提示，文件选择和信任确认交给现有服务。</summary>
    public WindowsPanelModel()
    {
        CloseCommand = ReactiveCommand.Create(RequestBack);
        DownloadCommand = ReactiveCommand.CreateFromTask(() => RunAsync(() => InstallAsync(offline: false)));
        OfflineCommand = ReactiveCommand.CreateFromTask(() => RunAsync(() => InstallAsync(offline: true)));
        SourcesCommand = ReactiveCommand.CreateFromTask(() => RunAsync(() => InformAsync(Sources, Details)));
        UninstallCommand = ReactiveCommand.CreateFromTask(() => RunAsync(UninstallAsync));
        ImportCommand = ReactiveCommand.CreateFromTask(() => RunAsync(ImportAsync));
        TestCommand = ReactiveCommand.CreateFromTask<WindowsProgram>(item => RunAsync(() => TestAsync(item)));
        RemoveCommand = ReactiveCommand.CreateFromTask<WindowsProgram>(item => RunAsync(() => RemoveAsync(item)));
    }

    /// <summary>枚举本机文件放到后台，返回一个一致的界面快照。</summary>
    internal async Task RefreshAsync()
    {
        (bool installed, WindowsProgramRow[] rows) = await Task.Run(() =>
        {
            bool ready = WindowsBridge.Installed;
            WindowsProgramRow[] list = [.. WindowsBridge.Programs.Select(item => new WindowsProgramRow(item, ready))];
            return (ready, list);
        });
        Installed = installed;
        Status = installed ? T("已安装 · 离线运行", "Installed · Offline") : T("未安装 · 默认离线", "Not installed · Offline by default");
        Programs = rows;
    }

    /// <summary>在子弹窗退出后再显示结果。取消不报告失败，也不替换当前列表。</summary>
    private async Task RunAsync(Func<Task> operation)
    {
        if (Busy) return;
        Busy = true;
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            ToastService.Enqueue(T("操作已取消", "Cancelled"));
        }
        catch (Exception error)
        {
            Log.Warning(error, "Windows 兼容层操作未完成");
            string message = error switch
            {
                HttpRequestException => T("下载失败。请检查网络，或选择离线安装。", "Download failed. Check your connection or install offline."),
                UnauthorizedAccessException => T("无法访问文件，请检查存储权限。", "Check file access permissions and try again."),
                TimeoutException => T("操作超时。请释放内存并重试。", "Timed out. Free up memory and try again."),
                _ when !string.IsNullOrWhiteSpace(error.Message) => error.Message,
                _ => T("请检查文件和剩余空间后重试。", "Check your files and available storage, then try again."),
            };
            await InformAsync(T("操作未完成", "Operation failed"), message);
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>显示体积、来源和许可后再开始下载；离线流程只读取用户选择的两个原包。</summary>
    private async Task InstallAsync(bool offline)
    {
        string prompt = offline
            ? T("请选择 npm 发布的以下两个原始 .tgz 包，无需解压。安装前校验 SHA-256。",
                "Select both original .tgz packages from npm without unpacking. SHA-256 is verified before installation.")
                + "\n\nwasm-boxedwine-26.1.0-2.tgz\nboxedwine-fs-48.0.0-1.tgz"
            : Space + "\n\n" + Details;
        if (!await ConfirmAsync(offline ? Offline : Download, prompt, offline ? T("选择文件", "Choose files") : Download)) return;
        bool completed = false;
        string message = offline ? T("正在安装离线包…", "Installing offline packages…") : T("正在下载并校验兼容层…", "Downloading and verifying runtime…");
        await LoadingPopupService.RunAsync(message, 0d, async (loading, cancellation) =>
        {
            if (offline)
                completed = await WindowsBridge.InstallOfflineAsync(loading, cancellation);
            else
            {
                await WindowsBridge.DownloadAsync(loading, cancellation);
                completed = true;
            }
        });
        if (!completed) return;
        await RefreshAsync();
        if (!Installed) throw new InvalidDataException(T("未找到完整的兼容层，请重新安装。", "The runtime is incomplete. Please reinstall it."));
        ToastService.Enqueue(T("兼容层已安装，无需重启。", "Runtime installed. No restart needed."));
    }

    private async Task ImportAsync()
    {
        if (!await WindowsBridge.ImportAsync()) return;
        await RefreshAsync();
        ToastService.Enqueue(Installed ? T("已导入，可立即测试。", "Imported. Ready to test.")
            : T("已导入。安装兼容层后即可测试。", "Imported. Install the runtime to test."));
    }

    /// <summary>显示后端实测结果；不把格式检查或进程成功启动视作测试通过。</summary>
    private async Task TestAsync(WindowsProgram item)
    {
        string result = string.Empty;
        await LoadingPopupService.RunAsync(T("正在测试重采样器，首次启动可能较慢…", "Testing resampler. The first run may take longer…"),
            async (_, cancellation) =>
            {
                result = await WindowsBridge.TestAsync(item, cancellation);
            });
        await InformAsync(T("测试结果", "Test result"), $"Win32/{item.Id}\n\n{result}");
    }

    private async Task RemoveAsync(WindowsProgram item)
    {
        if (!await ConfirmAsync(T("移除重采样器？", "Remove resampler?"),
            $"{Path.GetFileName(item.Executable)}\nWin32/{item.Id}\n\n" + T("将删除导入的程序及其附带文件。使用它的轨道需改选其他重采样器。",
                "Removes this imported program and its files. Choose another resampler for affected tracks."), T("移除", "Remove"), destructive: true)) return;
        await WindowsBridge.RemoveAsync(item);
        await RefreshAsync();
        ToastService.Enqueue(T("重采样器已移除", "Resampler removed"));
    }

    private async Task UninstallAsync()
    {
        if (!await ConfirmAsync(T("卸载兼容层？", "Uninstall runtime?"),
            T("将移除 Boxedwine 和 Wine 11。已导入的程序会保留，重新安装兼容层后才能测试或渲染。",
                "Boxedwine and Wine 11 will be removed. Imported programs remain installed but require the runtime to test or render."),
            L.S("Common.Uninstall"), destructive: true)) return;
        await WindowsBridge.RemoveRuntimeAsync();
        await RefreshAsync();
        ToastService.Enqueue(T("兼容层已卸载", "Runtime uninstalled"));
    }

    private static Task InformAsync(string title, string message) => OptionConfirmPopupService.ShowAsync(title, message,
        [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isPrimary: true, isDefault: true)]);

    private static async Task<bool> ConfirmAsync(string title, string message, string action, bool destructive = false) =>
        await OptionConfirmPopupService.ShowAsync(title, message,
            [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
             new OptionConfirmOption(action, "proceed", isPrimary: !destructive, isDestructive: destructive)]) == "proceed";

    /// <summary>等待当前子操作完成，由其独立处理取消与返回。</summary>
    public override void RequestBack()
    {
        if (!Busy) base.RequestBack();
    }
}

/// <summary>同时显示程序原始文件名与轨道设置中的唯一可选项。</summary>
internal sealed record WindowsProgramRow(WindowsProgram Item, bool CanTest)
{
    public string Name => Path.GetFileName(Item.Executable);
    public string Choice => $"Win32/{Item.Id}";
    public string Test => WindowsPanelModel.T("测试", "Test");
    public string Remove => WindowsPanelModel.T("移除", "Remove");
}
