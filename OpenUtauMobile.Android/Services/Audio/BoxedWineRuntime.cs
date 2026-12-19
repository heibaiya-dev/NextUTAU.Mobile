using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Webkit;
using Avalonia.Threading;
using OpenUtauMobile.Compatibility;
using OpenUtauMobile.WindowsPrograms;
using WebView = Android.Webkit.WebView;

namespace OpenUtauMobile.Android.Services.Audio;

/// <summary>只允许本地资源的 Android WebView。页面没有 Java 对象、文件权限或对外网络接口。</summary>
internal sealed class BoxedWineRuntime : IWindowsRuntime
{
    private const string Origin = "https://nextutau.invalid/";
    private WebView? view;
    private LocalFiles? client;
    private string? activeId;
    private int revision;

    /// <summary>主线程只负责 WebView 生命周期和短调用，等待与音频处理在后台完成。</summary>
    public async Task<byte[]> RenderAsync(WindowsProgram program, byte[] input, string[] args, CancellationToken ct)
    {
        int operation = Interlocked.Increment(ref revision);
        try
        {
            bool cold = activeId != program.Id || view == null;
            if (cold)
            {
                await Dispatcher.UIThread.InvokeAsync(DisposeView);
                await Task.Run(() => RuntimeStore.VerifyAsync(ct), ct).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() => CreateView(program.Id));
            }
            LocalFiles files = client ?? throw new IOException("Android 已关闭转译环境。");
            if (cold) await WaitForStateAsync("ready", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string[] names = files.Begin(program, input, cold);
            string call = $"submit({JsonSerializer.Serialize(Path.GetFileName(program.Executable))},{JsonSerializer.Serialize(names)},{JsonSerializer.Serialize(args)})";
            if (await EvalAsync(call, ct).ConfigureAwait(false) != "true") throw new IOException("转译器尚未就绪，请重试。");
            string status = await WaitForStateAsync("wav:", ct).ConfigureAwait(false);
            files.End();
            if (!int.TryParse(status.AsSpan(4), out int length) || length < 44 || length > 64 * 1024 * 1024)
                throw new InvalidDataException("重采样器输出大小不合法。");
            byte[] result = new byte[length];
            for (int index = 0; index < length;)
            {
                string chunk = JsonSerializer.Deserialize<string>(await EvalAsync($"readChunk({index})", ct).ConfigureAwait(false)) ?? "";
                if (!Convert.TryFromBase64String(chunk, result.AsSpan(index), out int count) || count != Math.Min(49152, length - index))
                    throw new IOException("音频输出传输中断。");
                index += count;
            }
            // 复用同一程序的热启动，长时间空闲后主动归还转译器占用的大块内存。
            _ = ReleaseAfterIdleAsync(operation);
            return result;
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReleaseAfterIdleAsync(int operation)
    {
        await Task.Delay(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (operation == Volatile.Read(ref revision)) DisposeView();
        });
    }

    private void CreateView(string programId)
    {
        MainActivity activity = MainActivity.CurrentActivity ?? throw new InvalidOperationException("请返回应用后重新测试。");
        view = new WebView(activity);
        WebSettings settings = view.Settings;
        settings.AllowFileAccess = false;
        settings.AllowContentAccess = false;
        settings.DomStorageEnabled = false;
        settings.CacheMode = CacheModes.NoCache;
        settings.JavaScriptEnabled = true;
        settings.JavaScriptCanOpenWindowsAutomatically = false;
        settings.BlockNetworkLoads = true;
        settings.SetGeolocationEnabled(false);
        client = new LocalFiles(RuntimeStore.Root);
        view.SetWebViewClient(client);
        activeId = programId;
        view.LoadUrl(Origin + "index.html");
    }

    public async Task StopAsync()
    {
        Interlocked.Increment(ref revision);
        await Dispatcher.UIThread.InvokeAsync(DisposeView);
    }

    private void DisposeView()
    {
        activeId = null;
        client?.End();
        client = null;
        WebView? old = view;
        view = null;
        if (old == null) return;
        old.Destroy();
        old.Dispose();
    }

    private async Task<string> WaitForStateAsync(string expected, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            string status = JsonSerializer.Deserialize<string>(await EvalAsync("window.readState ? readState() : 'loading'", ct).ConfigureAwait(false)) ?? "loading";
            if (status.StartsWith(expected, StringComparison.Ordinal)) return status;
            if (status.StartsWith("error:", StringComparison.Ordinal)) throw new InvalidOperationException(status[6..]);
            if (i >= 120 && status == "loading") throw new IOException("无法加载本机转译页面，请升级 Android System WebView 后重试。");
            await Task.Delay(expected == "ready" ? 220 : 45, ct).ConfigureAwait(false);
        }
    }

    private async Task<string> EvalAsync(string operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WebView window = view ?? throw new InvalidOperationException("转译器已停止。");
            if (client?.Exited == true) throw new IOException("系统回收了 WebView，请释放内存后重试。");
            window.EvaluateJavascript(operation, new ResultCallback(completion));
        });
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    private sealed class ResultCallback(TaskCompletionSource<string> result) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => result.TrySetResult(value?.ToString() ?? "null");
    }

    /// <summary>只有精确匹配的资源和当前任务编号可读，不能将 URL 解读为宿主路径。</summary>
    private sealed class LocalFiles(string root) : WebViewClient
    {
        private sealed record Job(byte[] Input, string[] Files);
        private volatile Job? current;
        public volatile bool Exited;

        public string[] Begin(WindowsProgram program, byte[] input, bool cold)
        {
            string[] files = cold ? Directory.GetFiles(program.Folder) : [];
            if (files.Length > 128 || files.Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) ||
                files.Sum(path => new FileInfo(path).Length) > 64L * 1024 * 1024)
                throw new InvalidDataException("导入程序的目录发生变化，请重新导入。");
            current = new(input, files);
            return [.. files.Select(path => Path.GetFileName(path))];
        }

        public void End() => current = null;
        public override bool OnRenderProcessGone(WebView? view, RenderProcessGoneDetail? detail) { Exited = true; return true; }
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request) => true;

        public override WebResourceResponse ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
        {
            string? url = request?.Url?.ToString();
            if (url == null || !url.StartsWith(Origin, StringComparison.Ordinal) || request?.Method != "GET") return Denied();
            string path = url[Origin.Length..];
            try
            {
                if (path is "index.html" or "host.js" or "worker.js")
                {
                    Stream stream = global::Android.App.Application.Context.Assets!.Open("Compatibility/" + path);
                    return Local(path == "index.html" ? "text/html" : "application/javascript", stream);
                }
                if (path is "boxedwine.js" or "boxedwine.wasm" or "wine.zip")
                    return Local(path == "boxedwine.js" ? "application/javascript" : path == "boxedwine.wasm" ? "application/wasm" : "application/zip",
                        File.OpenRead(Path.Combine(root, path)));
                if (current is { } job && path.StartsWith("job/", StringComparison.Ordinal) &&
                    int.TryParse(path.AsSpan(4), out int index) && index >= 0 && index <= job.Files.Length)
                    return Local("application/octet-stream", index == 0 ? new MemoryStream(job.Input, false) : File.OpenRead(job.Files[index-1]));
            }
            catch (Exception error) { Serilog.Log.Warning(error, "转译器本机资源不可用"); }
            return Denied();
        }

        private static WebResourceResponse Local(string mime, Stream stream) => new(mime,
            mime is "text/html" or "application/javascript" ? "UTF-8" : null, 200, "OK",
            new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["X-Content-Type-Options"] = "nosniff",
                ["Content-Security-Policy"] = "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; worker-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'" }, stream);
        private static WebResourceResponse Denied() => new("text/plain", "UTF-8", 403, "Forbidden", null, new MemoryStream());
    }
}
