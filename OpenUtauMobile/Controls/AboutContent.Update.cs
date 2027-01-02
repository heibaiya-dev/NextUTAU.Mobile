using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Controls;

public partial class AboutContent
{
    private CancellationTokenSource? updateTransfer;
    private AndroidOffer? displayedOffer;
    private bool confirmingUpdate;

    /// <summary>扫描只产生候选项，完整 APK 不随静默补丁自动下载。</summary>
    private void RefreshAppUpdate(HotfixService service)
    {
        bool running = updateTransfer != null;
        if (running && (!service.CanScan || !service.Busy && service.Update != displayedOffer)) updateTransfer?.Cancel();
        if (!running && service.Update != displayedOffer)
        {
            displayedOffer = service.Update;
            AppUpdateStatus.Text = null;
        }
        AppUpdatePanel.IsVisible = displayedOffer != null;
        if (displayedOffer is not { } offer) return;
        AndroidPackage package = offer.Package;
        AppUpdateTitle.Text = offer.Title;
        AppUpdateVersion.Text = $"{package.VersionName} · #{package.VersionCode} · {package.Full.Size / 1048576.0:F1} MiB";
        AppUpdateProgress.IsVisible = running;
        AppUpdateStatus.IsVisible = !string.IsNullOrWhiteSpace(AppUpdateStatus.Text);
        AppUpdateButton.Content = running ? L.S("Common.Cancel") : AppUpdateText.Current.Install;
        AppUpdateButton.IsEnabled = running || (!confirmingUpdate && service.CanScan && !service.Busy);
    }

    private static bool SafeToUpdate() => App.ActivityMainView?.DataContext is MainViewModel
        { RequiresCloseConfirmation: false, ActiveEditor: null };

    /// <summary>用户离开设置、切到后台、撤回授权或新清单替代候选项时不再启动安装。</summary>
    private async void OnAppUpdateClick(object? sender, RoutedEventArgs args)
    {
        if (updateTransfer != null)
        {
            updateTransfer.Cancel();
            return;
        }
        HotfixService service = HotfixService.Current;
        if (confirmingUpdate || !service.CanScan || service.Busy || displayedOffer is not { } offer ||
            service.Update != offer || MobileUpdatePlatform.Installer is not { } platform) return;
        AppUpdateText labels = AppUpdateText.Current;
        confirmingUpdate = true;
        RefreshAppUpdate(service);
        try
        {
            if (!SafeToUpdate())
            {
                ToastService.Enqueue(labels.Save);
                return;
            }
            bool permission = platform.CanRequestInstalls;
            string action = permission ? labels.Install : labels.Settings;
            string? choice = await OptionConfirmPopupService.ShowAsync(offer.Title,
                $"{AppUpdateVersion.Text}\n\n{(permission ? labels.Prompt : labels.Permission)}",
                [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                 new OptionConfirmOption(action, "accept", isPrimary: true)]);
            if (choice != "accept" || !IsLoaded || service.Update != offer || !service.CanScan || service.Busy) return;
            if (!permission)
            {
                platform.OpenInstallSettings();
                return;
            }

            using CancellationTokenSource transfer = new();
            updateTransfer = transfer;
            CancellationToken token = transfer.Token;
            string? source = null;
            AppUpdateProgress.Value = 0;
            AppUpdateStatus.Text = labels.SelectingSource;
            RefreshAppUpdate(service);
            Progress<string?> selectedHost = new(host =>
            {
                if (updateTransfer != transfer || token.IsCancellationRequested) return;
                source = host;
                AppUpdateStatus.Text = host ?? labels.SelectingSource;
            });
            // 不足 1% 时展示本次实际写入量，切源后不累加已丢弃的数据。
            Progress<long> receivedBytes = new(bytes =>
            {
                if (updateTransfer != transfer || token.IsCancellationRequested || source == null || AppUpdateProgress.Value != 0) return;
                AppUpdateStatus.Text = $"{bytes / 1024.0:N1} KiB · {source}";
            });
            Progress<int> progress = new(percent =>
            {
                if (updateTransfer != transfer || token.IsCancellationRequested) return;
                AppUpdateProgress.Value = percent;
                if (percent == 100) AppUpdateStatus.Text = labels.Verify;
                else if (source != null) AppUpdateStatus.Text = $"{percent}% · {source}";
            });
            string folder = platform.DownloadDirectory;
            string path = await Task.Run(() => AndroidPackageDownload.Shared.PrepareAsync(
                offer, folder, progress, token, selectedHost, receivedBytes), token);
            token.ThrowIfCancellationRequested();
            await platform.VerifyAsync(path, offer.Package.VersionCode, offer.Package.VersionName, token);
            if (!await service.ConfirmUpdateAsync(offer, token))
            {
                ToastService.Enqueue(labels.Stale);
                AppUpdateStatus.Text = labels.Stale;
                return;
            }
            token.ThrowIfCancellationRequested();
            if (!IsLoaded || !SafeToUpdate() || PopupService.IsOpen)
            {
                AppUpdateStatus.Text = labels.Save;
                return;
            }
            if (!platform.CanRequestInstalls)
            {
                AppUpdateStatus.Text = labels.Permission;
                return;
            }
            platform.RequestInstall(path);
            AppUpdateStatus.Text = labels.Requested;
        }
        catch (OperationCanceledException) when (updateTransfer?.IsCancellationRequested == true)
        {
            AppUpdateStatus.Text = labels.Canceled;
        }
        catch (Exception error)
        {
            Log.Warning("Android 安装包更新未完成：{Category}", error.GetType().Name);
            AppUpdateStatus.Text = labels.Failure;
        }
        finally
        {
            confirmingUpdate = false;
            updateTransfer = null;
            if (IsLoaded) RefreshAppUpdate(service);
        }
    }
}
