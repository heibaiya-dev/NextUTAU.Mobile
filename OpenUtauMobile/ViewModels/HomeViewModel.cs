using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using DynamicData.Binding;
using NextUtau.PerformanceUI;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.NextHome;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>首页负责项目入口、模板库和当前设备的恢复状态。</summary>
public class HomeViewModel : NavigateViewModelBase
{
    private static readonly TimeSpan backPressInterval = TimeSpan.FromMilliseconds(2000);
    private DateTime? _lastBackPressedTime;
    private bool showingStartup;

    public ReactiveCommand<Unit, Unit> NewCommand { get; set; }
    public ReactiveCommand<Unit, Unit> OpenCommand { get; set; }
    public ReactiveCommand<Unit, Unit> SingersCommand { get; set; }
    public ReactiveCommand<Unit, Unit> OptionsCommand { get; set; }
    public ReactiveCommand<Unit, Unit> ShowAppUpdateCommand { get; }
    public ReactiveCommand<string, Unit> OpenRecentCommand { get; set; }
    public ReactiveCommand<string, Unit> RemoveRecentCommand { get; set; }
    public ReactiveCommand<Unit, Unit> OpenRecoveryCommand { get; set; }
    public ReactiveCommand<Unit, Unit> DismissRecoveryCommand { get; set; }
    public ReactiveCommand<StarterProject, Unit> CreateStarterCommand { get; }
    public ReactiveCommand<string, Unit> OpenTemplateCommand { get; }
    public ReactiveCommand<Unit, Unit> ManageTemplatesCommand { get; }

    /// <summary>当前语言下的模板标题和轨道名。</summary>
    [Reactive] public HomeLabels Labels { get; private set; } = HomeLabels.Current;

    /// <summary>内置曲谱只在点选时转换为可编辑的工程。</summary>
    [Reactive] public StarterProject[] Starters { get; private set; }

    /// <summary>侧栏和底栏共用一个页面状态，旋转设备时不改变选择。</summary>
    [Reactive] public bool ShowingTemplates { get; set; }

    /// <summary>
    /// 最近打开的项目。只移除历史记录，不删除用户文件。
    /// </summary>
    public ObservableCollectionExtended<RecentProject> RecentProjects { get; } = [];

    public ObservableCollectionExtended<string> Templates { get; } = [];

    /// <summary>
    /// 是否有异常退出且恢复文件
    /// </summary>
    [Reactive]
    public bool HasRecovery { get; set; }

    /// <summary>
    /// 恢复文件路径
    /// </summary>
    [Reactive]
    public string RecoveryPath { get; set; } = string.Empty;

    public HomeViewModel(MainViewModel navigator) : base(navigator)
    {
        Starters = StarterProject.CreateLibrary(Labels);
        NewCommand = ReactiveCommand.CreateFromTask(NewAsync);
        OpenCommand = ReactiveCommand.CreateFromTask(OpenAsync);
        SingersCommand = ReactiveCommand.Create(Singers);
        OptionsCommand = ReactiveCommand.Create(Options);
        ShowAppUpdateCommand = ReactiveCommand.Create(() => Navigator.Navigate(new AboutViewModel(Navigator)));
        OpenRecentCommand = ReactiveCommand.CreateFromTask<string>(OpenRecent);
        RemoveRecentCommand = ReactiveCommand.Create<string>(RemoveRecent);
        OpenRecoveryCommand = ReactiveCommand.CreateFromTask(OpenRecoveryAsync);
        DismissRecoveryCommand = ReactiveCommand.Create(DismissRecovery);
        CreateStarterCommand = ReactiveCommand.CreateFromTask<StarterProject>(CreateStarterAsync);
        OpenTemplateCommand = ReactiveCommand.CreateFromTask<string>(OpenTemplateAsync);
        ManageTemplatesCommand = ReactiveCommand.CreateFromTask(OpenTemplatesAsync);
    }

    public override void OnNavigatedTo()
    {
        HomeLabels current = HomeLabels.Current;
        if (Labels != current)
        {
            Labels = current;
            Starters = StarterProject.CreateLibrary(current);
        }
        _ = Initialize();
    }

    private async Task OpenRecent(string path)
    {
        if (!string.IsNullOrEmpty(path))
            await Navigator.OpenProjectAsync(this, new(path));
    }

    private void RemoveRecent(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Preferences.Default.RecentFiles.Remove(path);
        Preferences.Save();
        RecentProject? item = RecentProjects.FirstOrDefault(file => file.Path == path);
        if (item != null) RecentProjects.Remove(item);
    }

    /// <summary>后台检查默认模板，页面已离开时不再触发导航。</summary>
    private async Task NewAsync()
    {
        string defaultTemplate = Path.Combine(PathManager.Inst.TemplatesPath, "default.ustx");
        bool exists = await Task.Run(() => File.Exists(defaultTemplate));
        if (Navigator.CurrentViewModel != this) return;
        await Navigator.OpenProjectAsync(this, exists
            ? new(defaultTemplate, ProjectOpenKind.Template)
            : new());
    }

    /// <summary>生成临时模板后交给统一的打开流程。即使页面已离开，也由导航器回收临时文件。</summary>
    private async Task CreateStarterAsync(StarterProject starter)
    {
        try
        {
            ProjectOpenOptions options = await Task.Run(starter.Prepare);
            await Navigator.OpenProjectAsync(this, options);
        }
        catch (Exception exception)
        {
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
        }
    }

    /// <summary>按模板语义载入独立副本，保存时不会写回原模板。</summary>
    private async Task OpenTemplateAsync(string path)
    {
        if (!string.IsNullOrEmpty(path)) await Navigator.OpenProjectAsync(this, new(path, ProjectOpenKind.Template));
    }

    /// <summary>复用本地模板管理器。首次启动没有本地模板时，长按新建直接展示内置曲谱。</summary>
    public async Task OpenTemplatesAsync()
    {
        if (Templates.Count == 0)
        {
            ShowingTemplates = true;
            return;
        }
        try
        {
            string? path = await PopupService.Show<string>(new ProjectTemplatesPopup(), new ProjectTemplatesViewModel());
            if (Navigator.CurrentViewModel != this) return;
            await RefreshTemplatesAsync();
            if (!string.IsNullOrEmpty(path)) await OpenTemplateAsync(path);
        }
        catch (Exception exception)
        {
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
        }
    }

    private async Task OpenAsync()
    {
        try
        {
            string path = await SelectProjectFile();
            Debug.WriteLine($"选取了：{path}");
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            await Navigator.OpenProjectAsync(this, new(path));
        }
        catch (Exception e)
        {
            Log.Error(e, "An error occured");
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(e)));
        }
    }

    private void Singers()
    {
        Navigator.Navigate(new SingerManagementViewModel(Navigator));
    }

    private void Options()
    {
        Navigator.Navigate(new OptionsViewModel(Navigator));
    }

    private async Task OpenRecoveryAsync()
    {
        if (string.IsNullOrEmpty(RecoveryPath)) return;
        if (await Navigator.OpenProjectAsync(this, new(RecoveryPath, ProjectOpenKind.Recovery)))
        {
            HasRecovery = false;
        }
    }

    private void DismissRecovery()
    {
        Services.Projects.ProjectSaveCoordinator.Inst.DismissRecovery();
        HasRecovery = false;
        RecoveryPath = string.Empty;
        Preferences.Default.RecoveryPath = string.Empty;
        Preferences.Save();
        _ = ShowStartupAsync();
    }

    private static async Task<string> SelectProjectFile()
    {
        return await Storage.FilePicker.PickSingleFileAsync(L.S("FilePicker.OpenProject"),
            ["*.ustx", "*.vsqx", "*.ust", "*.mid", "*.midi", "*.ufdata", "*.musicxml", "*.svp"]);
    }

    private async Task Initialize()
    {
        string recPath = Preferences.Default.RecoveryPath;
        bool recoveryExists = !string.IsNullOrWhiteSpace(recPath) && await Task.Run(() => File.Exists(recPath));
        if (Navigator.CurrentViewModel != this) return;
        HasRecovery = recoveryExists && Preferences.Default.RecoveryPath == recPath;
        RecoveryPath = HasRecovery ? recPath : string.Empty;

        await RefreshRecentProjectsAsync();
        await RefreshTemplatesAsync();
        await ShowStartupAsync();
    }

    /// <summary>只在首页等待启动错误窗或外部工程处理结束。离开后由下次导航重新检查。</summary>
    private async Task<bool> WaitForStartupSlotAsync()
    {
        while (Navigator.CurrentViewModel == this && !HasRecovery && Navigator.ActiveEditor == null)
        {
            if (Navigator.CanShowWelcome && !PopupService.IsOpen) return true;
            await Task.Delay(200);
        }
        return false;
    }

    /// <summary>串行展示存储、公告和引导。升级用户只打开独立选择器，不在引导后重复提示。</summary>
    private async Task ShowStartupAsync()
    {
        if (showingStartup || Navigator.CurrentViewModel != this || HasRecovery) return;
        showingStartup = true;
        try
        {
            if (!await WaitForStartupSlotAsync()) return;
            await Storage.StorageAccess.OfferOnceAsync();
            if (!await WaitForStartupSlotAsync()) return;
            if (!Preferences.Default.CanaryV5NoticeShown)
            {
                await OptionConfirmPopupService.ShowAsync("NEXTUTAU · CanaryV5 更新提示",
                    "将暂时移除接入野狗 API 的大模型服务，已有充值不影响，余额用完后将无法再次使用，正在与模型提供方协商", ["知道了"]);
                Preferences.Default.CanaryV5NoticeShown = true;
                Preferences.Save();
                if (!await WaitForStartupSlotAsync()) return;
            }
            if (!Preferences.Default.WelcomeGuideCompleted)
                await WelcomeGuide.ShowAsync();
            else
                await PerformanceDialog.ShowAsync(startup: true);
        }
        catch (Exception error)
        {
            Log.Warning(error, "首页启动提示未完成，将在返回首页时重试");
        }
        finally { showingStartup = false; }
    }

    /// <summary>在 UI 线程取列表快照，后台读修改日期，避免移动存储阻塞首次显示。</summary>
    private async Task RefreshRecentProjectsAsync()
    {
        string[] paths = [.. Preferences.Default.RecentFiles.Where(path => !string.IsNullOrWhiteSpace(path))];
        RecentProject[] recent = await Task.Run<RecentProject[]>(() => [.. paths.Select(RecentProject.Read)]);
        if (Navigator.CurrentViewModel != this ||
            !paths.SequenceEqual(Preferences.Default.RecentFiles.Where(path => !string.IsNullOrWhiteSpace(path)))) return;
        if (!RecentProjects.SequenceEqual(recent)) RecentProjects.Load(recent);
    }

    private async Task RefreshTemplatesAsync()
    {
        try
        {
            string[] templates = await Task.Run<string[]>(() => Directory.Exists(PathManager.Inst.TemplatesPath)
                ? [.. Directory.EnumerateFiles(PathManager.Inst.TemplatesPath, "*.ustx").OrderBy(Path.GetFileName)] : []);
            if (Navigator.CurrentViewModel != this) return;
            if (!Templates.SequenceEqual(templates)) Templates.Load(templates);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to refresh project templates");
        }
    }

    public override void OnBackRequested()
    {
        if (Services.ServiceHub.UseDesktopFileWorkflows && Navigator.ActiveEditor != null)
        {
            Navigator.NavigateBack(this);
            return;
        }
        if (ShowingTemplates)
        {
            ShowingTemplates = false;
            return;
        }
        DateTime now = DateTime.UtcNow;
        if (_lastBackPressedTime.HasValue && (now - _lastBackPressedTime.Value) <= backPressInterval)
        {
            // 第二次按下且在有效窗口内，退出应用
            AppService.ExitApplication();
        }
        else
        {
            // 第一次按下（或超时后再按），显示提示并记录时间
            _lastBackPressedTime = now;
            ToastService.Enqueue(L.S("Home.Toast.BackToExit"), backPressInterval.TotalMilliseconds);
        }
    }
}

/// <summary>最近项目的显示快照。移动存储不可用时仍允许用户从列表移除记录。</summary>
public sealed record RecentProject(string Path, string Modified)
{
    /// <summary>仅显示实际存在的修改时间，不用文件访问时间代替。</summary>
    internal static RecentProject Read(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (!file.Exists) return new(path, string.Empty);
            DateTime time = file.LastWriteTime;
            return new(path, time.ToString(time.Year == DateTime.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 外置存储卸载、授权收回等情况不应阻断首页和首次设置向导。
            return new(path, string.Empty);
        }
    }
}
