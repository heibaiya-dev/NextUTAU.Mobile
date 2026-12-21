using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core.Assistant.Agents;
using OpenUtauMobile.AgentModels;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Projects;

namespace OpenUtau.App.Views;

public partial class AssistantSidebar
{
    private YegouSetup? quickSetup;
    private bool applyingModel;

    private void PromptSetup() => ShowSetup();

    /// <summary>配置完模型后，原会话可能仍指向一条已失效的配置。</summary>
    private void RefreshAfterSettings()
    {
        var chat = ViewModel.Chat;
        chat.RefreshModelStatus();
        if (!chat.IsModelConfigured && AgentModelCatalog.Selected is { IsValid: true } selected)
            chat.SelectModel(selected.Id);
    }

    private void ConfigureYegou(object? sender, RoutedEventArgs e) => ShowSetup();

    /// <summary>只响应用户的明确选择，不在打开侧栏或发送未配置的消息时调用浏览器。</summary>
    private async void AuthorizeYegou(object? sender, RoutedEventArgs e)
    {
        var panel = ShowSetup();
        if (panel != null && !YegouApi.IsConnected) await panel.AuthorizeAsync();
    }

    private async void RegisterYegou(object? sender, RoutedEventArgs e)
    {
        var panel = ShowSetup();
        if (panel != null && !YegouApi.IsConnected) await panel.OpenRegistrationAsync();
    }

    /// <summary>复用引导的接入控件，授权后自动接入当前会话。</summary>
    private YegouSetup? ShowSetup()
    {
        if (disposed || quickSetup != null || ViewModel.Chat.IsRunning) return null;
        ModelPopup.IsOpen = false;
        ViewModel.Chat.ShowHistory = ViewModel.Chat.ShowTools = false;
        ViewModel.IsTaskCenterOpen = false;
        AgentSetupError.IsVisible = AgentSetupUse.IsVisible = false;
        YegouSetup panel = new();
        quickSetup = panel;
        panel.Changed += UpdateSetup;
        panel.AutoUseRequested += ApplyModel;
        AgentSetupHost.Content = panel;
        AgentMain.IsVisible = false;
        AgentSetupLayer.IsVisible = true;
        AgentSetupScroll.ScrollToHome();
        AgentSetupLater.Focus();
        panel.Prepare(autoConnect: true);
        return panel;
    }

    private void UpdateSetup()
    {
        if (quickSetup == null) return;
        AgentSetupUse.IsVisible = quickSetup.Ready;
        if (!applyingModel) AgentSetupError.IsVisible = false;
        AgentSetupHint.Text = L.S(!YegouApi.IsConnected ? "Guide.SetupQuestion" :
            quickSetup.Busy ? "Guide.AutoSetupHint" : "Guide.UseHint");
    }

    private void UseYegou(object? sender, RoutedEventArgs e) => ApplyModel();

    /// <summary>更新默认模型和当前会话，不自动重发用户输入。</summary>
    private async void ApplyModel()
    {
        if (applyingModel || quickSetup is not { Ready: true } panel) return;
        applyingModel = true;
        try
        {
            var chosen = panel.SaveModel();
            if (AgentModelCatalog.Select(chosen.Id) == null) throw new InvalidOperationException();
            ViewModel.Chat.RefreshModelStatus();
            if (!ViewModel.Chat.SelectModel(chosen.Id)) throw new InvalidOperationException();
            await PreferencesWriter.Inst.FlushAsync();
            if (disposed || quickSetup != panel) return;
            HideSetup();
        }
        catch (Exception error)
        {
            if (quickSetup != panel) return;
            AgentSetupError.Text = error is ArgumentException ? error.Message : L.S("Guide.ServiceError");
            AgentSetupError.IsVisible = true;
            AgentSetupError.BringIntoView();
        }
        finally { applyingModel = false; }
    }

    private void HideSetup(bool restoreFocus = true)
    {
        if (quickSetup is not { } panel) return;
        quickSetup = null;
        panel.Changed -= UpdateSetup;
        panel.AutoUseRequested -= ApplyModel;
        panel.Clear();
        AgentSetupHost.Content = null;
        AgentSetupLayer.IsVisible = false;
        AgentMain.IsVisible = true;
        if (!restoreFocus) return;
        ViewModel.Chat.RefreshModelStatus();
        Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
    }

    private void CloseSetup(object? sender, RoutedEventArgs e) => HideSetup();
    private void OtherServices(object? sender, RoutedEventArgs e)
    {
        HideSetup();
        OpenModelSettings();
    }

    private void OnSetupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        HideSetup();
    }
}
