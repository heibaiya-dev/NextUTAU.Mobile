using System.Reactive;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using ReactiveUI;

namespace OpenUtauMobile.ViewModels;

public class OptionsViewModel : NavigateViewModelBase
{
    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenDependencyManagerCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenModelCenterCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenAgentModelsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPluginManagerCommand { get; }
    public bool SupportsRendererImport => System.OperatingSystem.IsAndroid();
    public ReactiveCommand<Unit, bool> ImportRendererCommand { get; }
    public ReactiveCommand<Unit, Unit> WindowsCommand { get; }
    /// <summary>仅在平台注册了沙箱传输能力时显示文件管理入口。</summary>
    public bool IsSandboxFileManagerAvailable => ServiceHub.SandboxFileTransferService != null;
    public ReactiveCommand<Unit, Unit> OpenSandboxFileManagerCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenHelpCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenWelcomeCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenExportLogsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenAboutCommand { get; }

    public OptionsViewModel(MainViewModel navigator) : base(navigator)
    {
        BackCommand = ReactiveCommand.Create(OnBack);
        OpenSettingsCommand = ReactiveCommand.Create(OnOpenSettings);
        OpenDependencyManagerCommand = ReactiveCommand.Create(OnOpenDependencyManager);
        OpenModelCenterCommand = ReactiveCommand.CreateFromTask(ModelCenter.ModelCenterPanel.ShowAsync);
        OpenAgentModelsCommand = ReactiveCommand.CreateFromTask(AgentModels.ModelPanel.ShowAsync);
        OpenPluginManagerCommand = ReactiveCommand.Create(() => Navigator.Navigate(new PluginManagerViewModel(Navigator)));
        ImportRendererCommand = ReactiveCommand.CreateFromTask(NextRenderers.RendererImport.RunAsync);
        WindowsCommand = ReactiveCommand.CreateFromTask(Compatibility.WindowsPanel.ShowAsync);
        OpenSandboxFileManagerCommand = ReactiveCommand.Create(() => Navigator.Navigate(new SandboxFileManagerViewModel(Navigator)));
        OpenHelpCommand = ReactiveCommand.CreateFromTask(ShowQuickGuideAsync);
        OpenWelcomeCommand = ReactiveCommand.CreateFromTask(NextHome.WelcomeGuide.ShowAsync);
        OpenExportLogsCommand = ReactiveCommand.Create(OnOpenExportLogs);
        OpenAboutCommand = ReactiveCommand.Create(OnOpenAbout);
    }

    private void OnBack()
    {
        Navigator.NavigateBack(this);
    }

    private void OnOpenSettings()
    {
        Navigator.Navigate(new SettingsViewModel(Navigator));
    }

    private void OnOpenDependencyManager()
    {
        Navigator.Navigate(new DependencyManagerViewModel(Navigator));
    }

    private static System.Threading.Tasks.Task ShowQuickGuideAsync()
    {
        bool zh = LocalizationManager.ResolveLanguagePreference(OpenUtau.Core.Util.Preferences.Default.Language) == "zh-Hans";
        string contents = zh
            ? "从首页选择二声部和声或圆舞曲，点击播放。内置 Aurora Vowels 使用合成元音 a、i、u、e、o。\n\n点选声乐片段打开钢琴卷帘，双指缩放。上方可切换编曲、卷帘、分屏和混音。波形按钮打开智能调音，星形按钮打开 Agent。\n\n选项 → 导入渲染器用于 .NET 10 插件。Windows 的 32 位 UTAU 重采样器请用选项 → Windows 兼容层。点选片段后用右上角菜单 → 编辑 → 轨道渲染设置切换。\n\n未授权所有文件时，可在选项 → 沙箱文件管理中导入和导出设备文件。卸载应用前请导出工程、伴奏和声库。"
            : "Open a starter project and tap Play. Aurora Vowels uses the five synthetic vowels a, i, u, e, o.\n\nSelect a part to open the piano roll and pinch to zoom. Use the waveform button for tuning or the sparkle for Agent.\n\nImport .NET 10 renderers from Options. Use Windows compatibility for 32-bit UTAU resamplers. Select a voice part, then More → Edit → Track rendering settings.\n\nUse the workspace file manager to exchange files with the device. Export projects, audio and singers before uninstalling.";
        return OptionConfirmPopupService.ShowAsync("NextUTAU Mobile", contents, [L.S("Common.Close")]);
    }

    private void OnOpenExportLogs()
    {
        Navigator.Navigate(new ExportLogsViewModel(Navigator));
    }

    private void OnOpenAbout()
    {
        Navigator.Navigate(new AboutViewModel(Navigator));
    }
}
