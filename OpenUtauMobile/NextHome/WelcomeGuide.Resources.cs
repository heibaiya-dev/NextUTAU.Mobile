using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.Core;
using OpenUtauMobile.Helpers;
using Serilog;

namespace OpenUtauMobile.NextHome;

public sealed partial class WelcomeGuide
{
    private readonly List<(CheckBox Box, TextBlock Status, ModelResource[] Items)> rows = [];
    private readonly HashSet<string> ready = [];
    private CancellationTokenSource? download;
    private bool checking, retry, finished, projectModelsAdded;

    private static string Size(long bytes) => bytes >= 1048576
        ? $"{bytes / 1048576d:0.#} MiB" : $"{Math.Ceiling(bytes / 1024d)} KiB";

    /// <summary>仅在后台检查本地文件，打开向导不发起任何网络请求。</summary>
    private async Task CheckResourcesAsync(CancellationToken token)
    {
        checking = true;
        NextButton.IsEnabled = false;
        ResourceStatus.Text = Text("Checking");
        try
        {
            foreach (IGrouping<string, ModelResource> group in ModelCatalog.All.GroupBy(asset => asset.Group))
            {
                ModelResource[] items = [.. group];
                string? suffix = group.Key switch
                {
                    "音频分离" => "Separation",
                    "扒谱与音高识别" => "Transcribe",
                    "备用扒谱算法" => "Alternate",
                    "声库渲染与节奏" => "Render",
                    "多语言发音" => "G2p",
                    "Vogen" => "Vogen",
                    _ => null
                };
                TextBlock title = new()
                {
                    Text = suffix == null ? group.Key : Text(suffix),
                    TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold
                };
                TextBlock status = new() { Classes = { "hint" } };
                StackPanel labels = new() { Spacing = 2, Children = { title, status } };
                CheckBox box = new()
                {
                    IsChecked = true, IsEnabled = false, Content = labels,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                box.IsCheckedChanged += (_, _) => UpdateRows();
                rows.Add((box, status, items));
                ResourceGroups.Children.Add(box);
            }

            List<string> installed = await Task.Run(() =>
            {
                List<string> found = [];
                foreach (ModelResource asset in ModelCatalog.All)
                {
                    token.ThrowIfCancellationRequested();
                    if (ModelAssets.IsReady(asset.Id)) found.Add(asset.Id);
                }
                return found;
            }, token);
            if (!closed) ready.UnionWith(installed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning(error, "引导检查本地资源失败");
            if (!closed) ShowError(Text("CheckFailed"));
        }
        finally
        {
            checking = false;
            if (!closed) UpdateRows();
        }
    }

    private ModelResource[] Selected() => [.. rows.Where(row => row.Box.IsChecked == true)
        .SelectMany(row => row.Items).Where(asset => !ready.Contains(asset.Id))];

    private void UpdateRows()
    {
        if (checking || closed) return;
        foreach ((CheckBox box, TextBlock status, ModelResource[] items) in rows)
        {
            long bytes = items.Where(asset => !ready.Contains(asset.Id)).Sum(asset => asset.Bytes);
            status.Text = bytes == 0 ? Text("Ready") : Size(bytes);
            box.IsEnabled = bytes > 0 && download == null;
        }
        if (download != null) return;
        ModelResource[] selected = Selected();
        bool complete = ready.Count == ModelCatalog.All.Count || (finished && selected.Length == 0);
        NextButton.IsEnabled = selected.Length > 0 || complete;
        NextLabel.Text = complete ? Text("Done") : Text(retry ? "Retry" : "Download");
        SkipButton.IsVisible = !complete;
        Grid.SetColumn(NextButton, complete ? 1 : 2);
        Grid.SetColumnSpan(NextButton, complete ? 2 : 1);
        ResourceStatus.Text = complete ? Text("Installed") : selected.Length == 0 ? Text("Select")
            : $"{Text("Ready")} {ready.Count}/{ModelCatalog.All.Count}  ·  {Size(selected.Sum(item => item.Bytes))}";
    }

    private void CancelDownload()
    {
        NextButton.IsEnabled = false;
        download?.Cancel();
    }

    /// <summary>按所选字节数计算总进度。逐个下载避免并发解包，取消和重试都保留已完成项。</summary>
    private async Task DownloadAsync()
    {
        if (download != null) { CancelDownload(); return; }
        if (checking) return;
        ModelResource[] selected = Selected();
        if (selected.Length == 0) { Finish(); return; }
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        download = cts;
        SkipButton.IsVisible = Problem.IsVisible = false;
        NextLabel.Text = L.S("Common.Cancel");
        Grid.SetColumn(NextButton, 1);
        Grid.SetColumnSpan(NextButton, 2);
        ResourceProgress.Value = 0;
        ResourceProgress.IsVisible = true;
        UpdateRows();
        List<string> failures = [];
        long completed = 0, total = selected.Sum(item => item.Bytes);
        try
        {
            for (int i = 0; i < selected.Length; ++i)
            {
                cts.Token.ThrowIfCancellationRequested();
                int index = i;
                ModelResource asset = selected[i];
                void Report(double value)
                {
                    if (closed || download != cts || cts.IsCancellationRequested || index != i) return;
                    ResourceProgress.Value = (completed + asset.Bytes * value) * 100d / total;
                    ResourceStatus.Text = $"{index + 1}/{selected.Length}  ·  {asset.Name}  ·  {(value >= .97 ? Text("Verify") : $"{value:P0}")}";
                }
                Report(0);
                Progress<double> progress = new(Report);
                try
                {
                    await Task.Run(() => ModelAssets.EnsureAsync(asset.Id, progress, cts.Token), cts.Token);
                    ready.Add(asset.Id);
                    completed += asset.Bytes;
                    projectModelsAdded |= asset.Id is not (ModelCatalog.Separation or "game" or "some" or "rmvpe" or "Analysis/Crepe/tiny.onnx");
                    UpdateRows();
                }
                catch (Exception error) when (!cts.IsCancellationRequested)
                {
                    failures.Add(asset.Name);
                    Log.Warning(error, "下载资源失败：{Id}", asset.Id);
                }
            }
        }
        catch (Exception) when (cts.IsCancellationRequested) { }
        finally
        {
            download = null;
            if (!closed)
            {
                retry = failures.Count > 0;
                finished = !retry && !cts.IsCancellationRequested;
                ResourceProgress.IsVisible = false;
                UpdateRows();
                if (cts.IsCancellationRequested) ResourceStatus.Text = Text("Cancelled");
                else if (retry) ShowError(Text("RetryHint") + " " + string.Join("、", failures));
            }
        }
    }
}
