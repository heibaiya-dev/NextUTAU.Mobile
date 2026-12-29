using System.Linq;
using System;
using System.Reactive;
using System.Reflection;
using System.Threading.Tasks;
using OpenUtauMobile.Plugin.Abstractions;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using ReactiveUI;

namespace OpenUtauMobile.ViewModels;

public class AboutViewModel : NavigateViewModelBase
{
    /// <summary>项目主页显示的地址，也是项目相关链接的统一来源。</summary>
    public const string ProjectAddress = "github.com/heibaiya-dev/NextUTAU.Mobile";
    private const string ProjectUrl = "https://" + ProjectAddress;

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenHomepageCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenLicenseCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenCreditsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenFeedbackCommand { get; }

    /// <summary>打开上游内核源码目录。</summary>
    public ReactiveCommand<Unit, Unit> OpenCoreSourceCommand { get; }

    /// <summary>打开插件契约文档。</summary>
    public ReactiveCommand<Unit, Unit> OpenPluginContractCommand { get; }

    public string Version { get; }
    public string CoreVersion { get; }
    public string? CoreCommit { get; }
    public string BuildNumber { get; }
    public int PluginContractVersion { get; } = SingerPluginContract.Version;
    public int MinimumPluginContractVersion { get; } = SingerPluginContract.MinimumCompatibleVersion;
    public string BuildTimestamp { get; }
    public string BuildMachine { get; }
    public string SourceCommit { get; }
    public string ActionRunId { get; }

    public AboutViewModel(MainViewModel navigator) : base(navigator)
    {
        BackCommand = ReactiveCommand.Create(OnBack);
        OpenHomepageCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync(ProjectUrl));
        OpenLicenseCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync($"{ProjectUrl}/blob/main/LICENSE"));
        OpenCreditsCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync($"{ProjectUrl}/graphs/contributors?all=1"));
        OpenFeedbackCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync($"{ProjectUrl}/issues"));
        OpenCoreSourceCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/openutau/OpenUtau/tree/master/OpenUtau.Core"));
        OpenPluginContractCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync($"{ProjectUrl}/blob/main/OpenUtauMobile.Plugin.Abstractions/README.md"));

        // 使用 typeof(...).Assembly 替代 GetEntryAssembly()，
        // 因为在 Android 等平台上 GetEntryAssembly() 可能无法正确识别入口程序集
        Assembly assembly = typeof(AboutViewModel).Assembly;

        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? L.S("Common.Unknown");

        AssemblyMetadataAttribute[] metadata = [.. assembly.GetCustomAttributes<AssemblyMetadataAttribute>()];
        // 上游同步以“版本-短提交哈希”记录内核，版本自身可以包含连字符。
        string coreBuild = GetMetadata(metadata, "CoreVersion");
        int commitSeparator = coreBuild.LastIndexOf('-');
        CoreVersion = commitSeparator < 0 ? coreBuild : coreBuild[..commitSeparator];
        CoreCommit = commitSeparator < 0 ? null : coreBuild[(commitSeparator + 1)..];
        BuildNumber = GetMetadata(metadata, "BuildNumber");
        BuildTimestamp = GetMetadata(metadata, "BuildTimestamp");
        BuildMachine = GetMetadata(metadata, "BuildMachine");
        SourceCommit = GetMetadata(metadata, "SourceCommit");
        ActionRunId = GetMetadata(metadata, "ActionRunId");
    }

    private static string GetMetadata(AssemblyMetadataAttribute[] metadata, string key)
    {
        string? value = metadata.FirstOrDefault(attribute => attribute.Key == key)?.Value;
        return string.IsNullOrWhiteSpace(value) || value == "Unknown" ? L.S("Common.Unknown") : value;
    }

    private void OnBack()
    {
        Navigator.NavigateBack(this);
    }

    private static async Task OpenUrlAsync(string url)
    {
        ExternalUrlLaunchResult result = await ExternalUrlService.OpenAsync(url);
        if (!result.Succeeded)
        {
            ToastService.Enqueue(L.S("About.Toast.OpenLinkFailed"));
        }
    }
}
