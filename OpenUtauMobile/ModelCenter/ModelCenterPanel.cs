using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.Core;
using OpenUtauMobile.AgentModels;
using Serilog;

namespace OpenUtauMobile.ModelCenter;

/// <summary>按用途列出内核支持的本地资源，复用内核的下载、校验与安装流程。</summary>
internal sealed class ModelCenterPanel : StudioPanel
{
    private readonly CancellationTokenSource lifetime = new();

    private ModelCenterPanel() : base("本地模型资源")
    {
        Add(Text("按需下载，关闭面板会取消未完成的下载。", 13));
    }

    /// <summary>先显示面板，后台检查文件完整性，避免在界面线程读取大模型。</summary>
    public static async Task ShowAsync()
    {
        ModelCenterPanel panel = new();
        Task scan = panel.LoadAsync(panel.lifetime.Token);
        try
        {
            await panel.Open();
        }
        finally
        {
            panel.lifetime.Cancel();
            await scan;
            panel.lifetime.Dispose();
        }
    }

    private async Task LoadAsync(CancellationToken token)
    {
        Info("正在检查本地资源…");
        try
        {
            HashSet<string> ready = await Task.Run(() =>
            {
                HashSet<string> installed = [];
                foreach (ModelResource item in ModelCatalog.All)
                {
                    token.ThrowIfCancellationRequested();
                    if (ModelAssets.IsReady(item.Id)) installed.Add(item.Id);
                }
                return installed;
            }, token);
            if (token.IsCancellationRequested) return;
            foreach (IGrouping<string, ModelResource> group in ModelCatalog.All.GroupBy(asset => asset.Group))
            {
                Add(Text(group.Key, 16, true));
                foreach (ModelResource asset in group)
                {
                    Add(Text(asset.Name, 14, true));
                    Add(ready.Contains(asset.Id) ? Text("已就绪", 13) : DownloadButton(asset, token));
                }
            }
            Info("");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning(error, "检查本地模型失败");
            Info("无法检查本地模型，请检查可用空间和存储权限。");
        }
    }

    private Button DownloadButton(ModelResource asset, CancellationToken token)
    {
        string size = asset.Bytes >= 1048576 ? $"{asset.Bytes / 1048576d:0.#} MiB" : $"{Math.Ceiling(asset.Bytes / 1024d)} KiB";
        Button? button = null;
        button = ButtonFor($"下载 · {size}", DownloadAsync);
        return button;

        async Task DownloadAsync()
        {
            if (button == null || token.IsCancellationRequested) return;
            Progress<double> progress = new(value =>
            {
                if (!token.IsCancellationRequested && button.IsEnabled) Info($"{asset.Name} · {value:P0}");
            });
            Info($"正在下载 {asset.Name}…");
            await Task.Run(() => ModelAssets.EnsureAsync(asset.Id, progress, token), token);
            if (token.IsCancellationRequested) return;
            button.IsEnabled = false;
            button.Content = "已就绪";
            Info($"已安装 {asset.Name}");
        }
    }
}
