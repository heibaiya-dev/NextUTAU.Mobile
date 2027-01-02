using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Hotfixes;
using Serilog;

namespace OpenUtauMobile.Controls;

/// <summary>只能退出或将文件导出到系统选择的位置；导出和取消都不改变使用权。</summary>
public partial class AccessDeniedView : UserControl
{
    private CancellationTokenSource? export;

    public AccessDeniedView() => InitializeComponent();

    internal void ShowReason(string reason)
    {
        AccessText text = AccessText.Current;
        Heading.Text = text.Heading;
        Reason.Text = text.Reason + reason;
        ExitText.Text = text.Exit;
        if (export == null) ExportText.Text = text.Export;
        if (IsVisible) return;
        Status.IsVisible = false;
        IsVisible = true;
        ExitButton.Focus();
    }

    private void ExitClick(object? sender, RoutedEventArgs args)
    {
        if (export == null) AppService.ExitApplication();
    }

    private async void ExportClick(object? sender, RoutedEventArgs args)
    {
        if (export != null)
        {
            ExportButton.IsEnabled = false;
            export.Cancel();
            return;
        }
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        using CancellationTokenSource operation = new();
        export = operation;
        AccessText text = AccessText.Current;
        ExitButton.IsEnabled = false;
        ExportText.Text = text.Cancel;
        Status.IsVisible = false;
        ExportProgress.IsVisible = ExportProgress.IsIndeterminate = true;
        try
        {
            int? count = await AccessBackup.ExportAsync(owner, operation.Token);
            Status.Text = count switch { null => null, 0 => text.Empty, _ => text.Saved };
        }
        catch (OperationCanceledException) { Status.Text = null; }
        catch (Exception error)
        {
            Log.Warning("工程与歌姬导出未完成：{Category}", error.GetType().Name);
            Status.Text = text.Failed;
        }
        finally
        {
            export = null;
            ExportProgress.IsVisible = ExportProgress.IsIndeterminate = false;
            ExitButton.IsEnabled = ExportButton.IsEnabled = true;
            ExportText.Text = text.Export;
            Status.IsVisible = !string.IsNullOrEmpty(Status.Text);
        }
    }
}
