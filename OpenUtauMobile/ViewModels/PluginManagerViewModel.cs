using System;
using System.Collections.Generic;
using System.IO;
using System.Reactive;
using System.Threading.Tasks;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.NextRenderers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Storage;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>按用途区分同名的原生工具，显示时只使用文件名。</summary>
public sealed record NativeToolCard(string Role, string FilePath, string Title);

public class PluginManagerViewModel : NavigateViewModelBase, IDisposable
{
    public ObservableCollectionExtended<PluginCardViewModel> Plugins { get; } = [];
    public ObservableCollectionExtended<NativeToolCard> NativeTools { get; } = [];
    public ReactiveCommand<NativeToolCard, Unit> RemoveNativeCommand { get; }
    private bool disposed;
    [Reactive] public bool IsBusy { get; private set; }
    [Reactive] public bool IsEmpty { get; private set; }
    [Reactive] public bool HasError { get; private set; }
    [Reactive] public string ErrorMessage { get; private set; } = string.Empty;

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
    public ReactiveCommand<Unit, Unit> InstallCommand { get; }
    public bool SupportsRendererImport => OperatingSystem.IsAndroid();
    public ReactiveCommand<Unit, Unit> ImportRendererCommand { get; }
    public ReactiveCommand<PluginCardViewModel, Unit> OpenDetailsCommand { get; }

    public PluginManagerViewModel(MainViewModel navigator) : base(navigator)
    {
        IObservable<bool> canOperate = this.WhenAnyValue(vm => vm.IsBusy, busy => !busy);
        BackCommand = ReactiveCommand.Create(() => Navigator.NavigateBack(this), canOperate);
        RefreshCommand = ReactiveCommand.CreateFromTask(RefreshAsync, canOperate);
        InstallCommand = ReactiveCommand.CreateFromTask(InstallAsync, canOperate);
        ImportRendererCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (IsBusy) return;
            IsBusy = true;
            try
            {
                if (await NextRenderers.RendererImport.RunAsync() && !disposed) await RefreshEntriesAsync();
            }
            finally { IsBusy = false; }
        }, canOperate);
        OpenDetailsCommand = ReactiveCommand.Create<PluginCardViewModel>(
            card => Navigator.Navigate(new PluginDetailsViewModel(Navigator, card.RelativePath)), canOperate);
        RemoveNativeCommand = ReactiveCommand.CreateFromTask<NativeToolCard>(RemoveNativeAsync, canOperate);
    }

    private async Task RemoveNativeAsync(NativeToolCard card)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            string? answer = await OptionConfirmPopupService.ShowAsync(L.S("PluginManager.DeleteTitle"), card.Title,
                [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                 new OptionConfirmOption(L.S("Common.Delete"), "delete", isDestructive: true)]);
            if (answer != "delete") return;
            NativeToolStore.Remove(card.Role, card.FilePath);
            await Task.Run(Compatibility.WindowsBridge.Refresh);
            await RefreshEntriesAsync();
        }
        catch (Exception exception) { ShowError("PluginManager.DeleteFailed", exception); }
        finally { IsBusy = false; }
    }

    public override void OnNavigatedTo() => _ = RefreshAsync();

    public override void OnBackRequested()
    {
        if (!IsBusy) base.OnBackRequested();
    }

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await RefreshEntriesAsync(); }
        finally { IsBusy = false; }
    }

    private async Task RefreshEntriesAsync()
    {
        try
        {
            IReadOnlyList<PluginFileEntry> entries = await Task.Run(PluginManagementService.ListFiles);
            Plugins.Load([.. System.Linq.Enumerable.Select(entries, entry => new PluginCardViewModel(entry))]);
            NativeTools.Load([.. NativeToolStore.ListFiles().ConvertAll(tool => new NativeToolCard(tool.Role, tool.Path,
                $"{NativeToolStore.Label(tool.Role)} · {Path.GetFileName(tool.Path)}"))]);
            IsEmpty = entries.Count == 0 && NativeTools.Count == 0;
            HasError = false;
            ErrorMessage = string.Empty;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to list plugin files");
            IsEmpty = false;
            HasError = true;
            ErrorMessage = string.Format(L.S("PluginManager.RefreshFailed"), exception.Message);
        }
    }

    private async Task InstallAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        bool installed = false;
        try
        {
            try
            {
                string path = await FilePicker.PickSingleFileAsync(L.S("PluginManager.SelectFile"), ["*.dll"]);
                if (string.IsNullOrEmpty(path)) return;
                await LoadingPopupService.RunAsync(L.S("PluginManager.Checking"),
                    _ => Task.Run(() => PluginManagementService.ValidateForInstall(path)));
                string? answer = await OptionConfirmPopupService.ShowAsync(
                    L.S("PluginManager.TrustTitle"),
                    string.Format(L.S("PluginManager.TrustQuestion"), Path.GetFileName(path))
                        + Environment.NewLine + Environment.NewLine + L.S("PluginManager.TrustMessage"),
                    [
                        new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                        new OptionConfirmOption(L.S("PluginManager.Continue"), "continue", isDestructive: true),
                    ]);
                if (answer != "continue") return;
                await LoadingPopupService.RunAsync(L.S("PluginManager.Checking"), 0, async loading =>
                {
                    await Task.Run(() => PluginManagementService.InstallAsync(path, loading));
                    await ServiceHub.FlushFileSystemAsync();
                    loading.UpdateProgress(100, L.S("PluginManager.Completed"));
                });
                installed = true;
            }
            catch (Exception exception)
            {
                ShowError("PluginManager.InstallFailed", exception);
            }
            finally
            {
                await RefreshEntriesAsync();
            }
            if (installed)
            {
                await OptionConfirmPopupService.ShowAsync(
                    L.S("PluginManager.InstallSucceeded"), L.S("PluginManager.RestartToActivate"),
                    [new OptionConfirmOption(L.S("Common.Confirm"), "ok", isPrimary: true, isDefault: true)]);
            }
        }
        finally { IsBusy = false; }
    }

    private static void ShowError(string key, Exception exception)
    {
        Log.Error(exception, "Plugin management operation failed: {Operation}", key);
        ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(L.S(key), exception)));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        BackCommand.Dispose(); RefreshCommand.Dispose(); InstallCommand.Dispose(); ImportRendererCommand.Dispose();
        OpenDetailsCommand.Dispose();
        RemoveNativeCommand.Dispose();
    }
}
