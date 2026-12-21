using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.ViewModels;
using ReactiveUI;
using Serilog;

namespace OpenUtauMobile.NextHome;

/// <summary>桌面新手教程的移动端入口。界面重建沿用当前页，弹窗真正关闭时才取消任务。</summary>
public sealed partial class WelcomeGuide : PopupDialogControl
{
    private enum Page { Welcome, Registration, Effort, Pitch, Setup, Resources }

    /// <summary>系统返回键在教程内逐页返回，关闭按钮始终允许离开。</summary>
    private sealed class GuideState(WelcomeGuide guide) : PopupViewModelBase
    {
        public override void RequestBack() => guide.GoBack();
        internal void Finish() => RaiseClose(true);
    }

    private static bool showing;
    private readonly GuideState state;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer animation = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch clock = new();
    private Page page;
    private Page beforeSetup;
    private bool closed;
    private bool authorizing, authorizationFailed;
    private bool HasAuthorizedModel => !authorizationFailed && YegouApi.IsConnected &&
        AgentModelCatalog.Selected is { IsValid: true, HasYegouSession: true };
    protected override PopupDialogWidthPreset WidthPreset => PopupDialogWidthPreset.Wide;

    public WelcomeGuide()
    {
        state = new(this);
        InitializeComponent();
        Shell.CloseCommand = ReactiveCommand.Create(Finish);
        Control[] sections = [Registration, ModelLesson, PitchLesson, Setup, ResourcesPage];
        foreach (Control section in sections)
            FluentMotion.RevealOnToggle(section, section, 0, 8, milliseconds: 200);
        LessonSlider.ValueChanged += (_, _) => UpdateEffortLesson();
        ExpressionSlider.ValueChanged += (_, _) => UpdateExpression();
        ServiceBox.SelectionChanged += (_, _) => { if (!updating) FillModels(); };
        ModelBox.SelectionChanged += (_, _) => { if (!updating) FillEfforts(); };
        EffortBox.SelectionChanged += (_, _) => ResetTest();
        RegisterHint.Text = string.Format(Text("LoginHint"), YegouApi.Affiliate);
        SessionHint.IsVisible = !AgentSecretProtection.Available;
        Yegou.Changed += UpdateYegouActions;
        Yegou.AutoUseRequested += async () =>
        {
            if (!closed && !saving && page == Page.Setup && NewService && Yegou.Ready)
                await SaveServiceAsync();
        };
        animation.Tick += (_, _) =>
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / 1080);
            Score.Progress = t * t * (3 - 2 * t);
            if (t >= 1) animation.Stop();
        };
        Loaded += (_, _) =>
        {
            if (closed || page != Page.Welcome || Score.Progress >= 1) return;
            if (FluentMotion.ReducedMotion) Score.Progress = 1;
            else
            {
                clock.Start();
                animation.Start();
            }
        };
        Unloaded += (_, _) => animation.Stop();
        ShowPage(Page.Welcome);
    }

    /// <summary>自动引导及选项页共用实例保护；只有正常完成或明确关闭才记录已读。</summary>
    public static async Task ShowAsync()
    {
        if (showing) return;
        showing = true;
        try
        {
            WelcomeGuide guide = new();
            bool completed;
            try
            {
                completed = await PopupService.Show<bool>(guide, guide.state);
            }
            finally
            {
                guide.closed = true;
                guide.animation.Stop();
                guide.lifetime.Cancel();
                guide.Yegou.Clear();
                guide.lifetime.Dispose();
            }
            if (completed && !Preferences.Default.WelcomeGuideCompleted)
            {
                Preferences.Default.WelcomeGuideCompleted = true;
                await PreferencesWriter.Inst.SaveAsync();
            }
            if (guide.projectModelsAdded && DocManager.Inst.Project.parts.Count > 0)
            {
                DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                DocManager.Inst.ExecuteCmd(new PreRenderNotification());
            }
        }
        catch (Exception error)
        {
            Log.Error(error, "新手引导启动或保存失败");
            ToastService.Enqueue(Text("GuideError"));
        }
        finally { showing = false; }
    }

    private static string Text(string name) => L.S("Guide." + name);

    /// <summary>切换教程与设置，记住直接跳转前的页面，返回时不丢失草稿。</summary>
    private void ShowPage(Page next)
    {
        if (closed) return;
        bool linked = HasAuthorizedModel;
        if (next == Page.Setup && linked) next = Page.Resources;
        if (next == Page.Setup) beforeSetup = page;
        if (page == Page.Setup && next != Page.Setup) Yegou.Clear();
        page = next;
        animation.Stop();
        NextButton.IsEnabled = true;
        PageScroll.ScrollToHome();
        int total = linked ? 5 : 6;
        int step = page == Page.Resources ? total : (int)page + 1;
        StepBar.Maximum = total;
        StepBar.Value = step;
        StepLabel.Text = $"{step} / {total}";
        Problem.IsVisible = false;
        Intro.IsVisible = IntroText.IsVisible = page == Page.Welcome;
        Headline.IsVisible = page != Page.Welcome;
        Headline.Text = page == Page.Welcome ? "" : Text(page + "Title");
        ScoreFrame.IsVisible = page is Page.Welcome or Page.Pitch;
        Score.Height = page == Page.Welcome ? 155 : 106;
        if (page != Page.Welcome || clock.IsRunning) Score.Progress = 1;
        if (page == Page.Welcome) Score.SetExpression(64);
        Registration.IsVisible = page == Page.Registration;
        ModelLesson.IsVisible = page == Page.Effort;
        PitchLesson.IsVisible = page == Page.Pitch;
        Setup.IsVisible = page == Page.Setup;
        ResourcesPage.IsVisible = ResourceStatus.IsVisible = page == Page.Resources;
        BackButton.IsVisible = page is not (Page.Welcome or Page.Resources);
        SkipButton.IsVisible = page != Page.Pitch;
        Grid.SetColumn(NextButton, SkipButton.IsVisible ? 2 : 1);
        Grid.SetColumnSpan(NextButton, SkipButton.IsVisible ? 1 : 2);
        SkipLabel.Text = page switch
        {
            Page.Setup => Text("SkipAI"),
            Page.Resources => Text("Later"),
            _ => Text("SkipLessons")
        };
        NextLabel.Text = page switch
        {
            Page.Pitch when !linked => Text("StartSetup"),
            Page.Setup => Text("Save"),
            Page.Resources => Text("Download"),
            _ => L.S("Common.Next")
        };
        switch (page)
        {
            case Page.Registration: UpdateAccountActions(); break;
            case Page.Effort: UpdateEffortLesson(); break;
            case Page.Pitch: UpdateExpression(); break;
            case Page.Setup: FillServices(); break;
            case Page.Resources: _ = CheckResourcesAsync(lifetime.Token); break;
        }
    }

    private void UpdateExpression()
    {
        int value = (int)Math.Round(ExpressionSlider.Value);
        ExpressionReadout.Text = value.ToString();
        Score.SetExpression(value);
    }

    private void Finish()
    {
        if (closed) return;
        closed = true;
        state.Finish();
    }

    private void Back(object? sender, RoutedEventArgs args) => GoBack();

    private void GoBack()
    {
        if (closed || saving) return;
        if (authorizing) { Yegou.Cancel(); return; }
        if (testing != null) { testing.Cancel(); return; }
        if (Yegou.Busy) { Yegou.Cancel(); return; }
        if (download != null) { CancelDownload(); return; }
        if (page is Page.Welcome or Page.Resources) Finish();
        else ShowPage(page == Page.Setup ? beforeSetup : page - 1);
    }

    private void Skip(object? sender, RoutedEventArgs args)
    {
        if (closed || authorizing || saving || testing != null || download != null) return;
        if (page == Page.Resources) Finish();
        else if (page == Page.Setup)
        {
            Yegou.Clear();
            ShowPage(Page.Resources);
        }
        else ShowPage(Page.Setup);
    }

    private async void Next(object? sender, RoutedEventArgs args)
    {
        if (closed || authorizing || saving || testing != null) return;
        try
        {
            if (page == Page.Resources) await DownloadAsync();
            else if (page == Page.Setup) await SaveServiceAsync();
            else ShowPage(page + 1);
        }
        catch (Exception error)
        {
            Log.Warning(error, "引导页面操作失败");
            if (!closed) ShowError(Text("GuideError"));
        }
    }

    private void ShowError(string message)
    {
        Problem.Text = message;
        Problem.IsVisible = true;
        Problem.BringIntoView();
    }

    private async void OpenStorage(object? sender, RoutedEventArgs args)
    {
        // 二级弹窗的背景透明，暂时隐去引导，避免两个标题及操作栏叠在一起。
        Shell.Opacity = 0;
        try { await PopupService.Show<object>(new SetupWizardPopup(), new SetupWizardViewModel()); }
        catch (Exception error) { Log.Warning(error, "无法打开存储设置"); ShowError(Text("GuideError")); }
        finally { Shell.Opacity = 1; }
    }

    private async void OpenPlatform(object? sender, RoutedEventArgs args)
    {
        if (closed || authorizing || page != Page.Registration) return;
        await Yegou.OpenRegistrationAsync();
        if (closed || authorizing || page != Page.Registration) return;
        LoginStatus.Text = Yegou.StatusMessage;
        LoginStatus.IsVisible = true;
    }

    /// <summary>注册页不发起后台授权。已有会话缺少模型时，允许主动刷新并启用。</summary>
    private void UpdateAccountActions()
    {
        bool linked = HasAuthorizedModel;
        AccountActions.IsVisible = !linked && !authorizing;
        RegisterHint.IsVisible = ConnectHint.IsVisible = !linked;
        AuthorizeLabel.Text = YegouApi.IsConnected ? L.S("Common.Refresh") : Text("Authorize");
        PlatformLink.IsVisible = !YegouApi.IsConnected;
        Grid.SetColumnSpan(AuthorizeButton, PlatformLink.IsVisible ? 1 : 2);
        CancelLogin.IsVisible = authorizing && !saving;
        Actions.IsEnabled = !authorizing;
        LoginStatus.IsVisible = linked || authorizing;
        LoginStatus.Text = linked ? Text("Connected") : Text(YegouApi.IsConnected ? "Loading" : "Waiting");
    }

    private void CancelAuthorization(object? sender, RoutedEventArgs args) => Yegou.Cancel();

    /// <summary>连通账号后保留两页练习，确认模型保存成功才跳过后面的 AI 服务配置。</summary>
    private async void Authorize(object? sender, RoutedEventArgs args)
    {
        if (closed || authorizing || page != Page.Registration || Yegou.Busy) return;
        authorizing = authorizationFailed = true;
        Problem.IsVisible = false;
        UpdateAccountActions();
        try
        {
            bool ready = await Yegou.AuthorizeFromGuideAsync();
            if (closed || page != Page.Registration) return;
            if (!ready)
            {
                ShowError(Yegou.StatusMessage);
                return;
            }
            saving = true;
            CancelLogin.IsVisible = false;
            AgentModelConfiguration model = Yegou.SaveModel();
            if (AgentModelCatalog.Select(model.Id) is not { IsValid: true, HasYegouSession: true })
                throw new ArgumentException(Text("Unavailable"));
            await PreferencesWriter.Inst.FlushAsync();
            authorizationFailed = false;
        }
        catch (ArgumentException error) { if (!closed) ShowError(error.Message); }
        catch (Exception) { if (!closed) ShowError(Text("ServiceError")); }
        finally
        {
            authorizing = saving = false;
            if (!closed && page == Page.Registration) UpdateAccountActions();
        }
        if (!closed && page == Page.Registration && HasAuthorizedModel) ShowPage(Page.Effort);
    }
}
