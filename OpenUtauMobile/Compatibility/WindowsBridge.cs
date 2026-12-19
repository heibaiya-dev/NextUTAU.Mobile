using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NAudio.Wave;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using OpenUtauMobile.Storage;
using OpenUtauMobile.WindowsPrograms;
using Serilog;

namespace OpenUtauMobile.Compatibility;

/// <summary>由 Android 提供隔离的本机转译环境。接口只接收一个已有重采样器和一个音频片段。</summary>
public interface IWindowsRuntime
{
    Task<byte[]> RenderAsync(WindowsProgram program, byte[] input, string[] args, CancellationToken ct);
    Task StopAsync();
}

/// <summary>串行调度 CPU 转译、下载及卸载，避免多音轨抢占同一虚拟盘，避免同时创建多个大堆。</summary>
public static class WindowsBridge
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static IWindowsRuntime? Runtime { get; set; }
    public static bool Installed => RuntimeStore.Installed;
    public static IReadOnlyList<WindowsProgram> Programs => ProgramStore.List();

    internal static void Refresh()
    {
        if (Runtime == null) return;
        // 即使运行库被卸载，也保留已有工程中的程序标识，避免静默回退为其他引擎。
        ToolsManager.Inst.SetPlatformResamplers(Programs.Select(p => new WindowsResampler(p)));
    }

    public static async Task<bool> ImportAsync()
    {
        if (await ProgramStore.ImportAsync() == null) return false;
        Refresh();
        return true;
    }

    /// <summary>独占操作不能和正在渲染的音符交错。手动操作时若正忙，立即返回可见提示。</summary>
    private static async Task ChangeAsync(Func<Task> change, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct)) throw new InvalidOperationException("兼容层正在使用，请停止播放并等待渲染结束。");
        try
        {
            if (Runtime != null) await Runtime.StopAsync();
            await Task.Run(change, ct);
        }
        finally { Gate.Release(); }
    }

    public static Task DownloadAsync(IProgress<double> progress, CancellationToken ct) =>
        ChangeAsync(() => RuntimeStore.InstallAsync(progress, ct), ct);

    public static async Task<bool> InstallOfflineAsync(IProgress<double> progress, CancellationToken ct)
    {
        IStorageProvider storage = StorageProviderFactory.GetStorageProvider() ?? throw new IOException("系统文件选择器不可用。");
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "同时选择转译器和 Wine 文件系统的两个原版 tgz 文件", AllowMultiple = true
        });
        try
        {
            if (files.Count == 0) return false;
            if (files.Count != 2) throw new IOException("请长按第一个文件，再点选第二个，需同时选中两个 tgz 包。");
            int index = files[1].Name.Contains("wasm-boxedwine", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            await using Stream engine = await files[index].OpenReadAsync();
            await using Stream disk = await files[1-index].OpenReadAsync();
            await ChangeAsync(() => RuntimeStore.InstallAsync(engine, disk, progress, ct), ct);
            return true;
        }
        finally { foreach (var file in files) file.Dispose(); }
    }

    public static async Task RemoveAsync(WindowsProgram item)
    {
        if (DocManager.Inst.Project?.tracks.Any(t => t.RendererSettings.resampler == "Win32/" + item.Id) == true)
            throw new InvalidOperationException("当前工程仍在使用该程序，请先在轨道渲染设置中切换重采样器。");
        await ChangeAsync(() => { ProgramStore.Remove(item); return Task.CompletedTask; }, default);
        Refresh();
    }

    public static Task RemoveRuntimeAsync() => ChangeAsync(() => { RuntimeStore.Remove(); return Task.CompletedTask; }, default);

    /// <summary>使用内置五元音中的 a 进行真实转译，不读当前工程或用户声库。</summary>
    public static async Task<string> TestAsync(WindowsProgram item, CancellationToken ct)
    {
        using var data = new MemoryStream();
        using Stream source = AssetLoader.Open(new Uri("avares://OpenUtauMobile/Assets/AuroraVowels/a.wav"));
        await source.CopyToAsync(data, ct);
        byte[] result = await RunAsync(item, data.ToArray(), ["C4", "100", "", "8", "1800", "90", "110", "100", "0", "!120", "AA"], ct);
        using var wav = new WaveFileReader(new MemoryStream(result));
        float[] samples = OpenUtau.Core.Format.Wave.GetSamples(wav.ToSampleProvider());
        if (!samples.Any(sample => Math.Abs(sample) > 0.00001f) || !samples.All(float.IsFinite))
            throw new InvalidDataException("重采样器输出静音或非有限数值，请确认该程序支持 UTAU 参数和 PCM 音源。");
        return $"试唱成功 · {wav.TotalTime.TotalSeconds:0.000} 秒 · {wav.WaveFormat.SampleRate} Hz · {wav.WaveFormat.BitsPerSample} bit · {result.Length:N0} 字节";
    }

    internal static async Task<byte[]> RunAsync(WindowsProgram item, byte[] input, string[] args, CancellationToken ct)
    {
        var runtime = Runtime ?? throw new PlatformNotSupportedException("当前平台无法使用 Windows 兼容层。");
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!RuntimeStore.Installed) throw new InvalidOperationException("请先在「Windows 兼容层」下载安装转译器。");
            if (item.Is64Bit || !File.Exists(item.Executable)) throw new IOException("重采样器不存在或不兼容，请重新导入 32 位版本。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // 首次 JIT 编译在低功耗手机和模拟器上可能持续几分钟，仍可随时取消。
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            byte[] output;
            try { output = await runtime.RenderAsync(item, input, args, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("转译超过 8 分钟，已释放运行环境。请检查程序依赖和可用内存。");
            }
            using var wave = new WaveFileReader(new MemoryStream(output));
            WaveFormat fmt = wave.WaveFormat;
            if (wave.Length < fmt.BlockAlign || fmt.Channels is not (1 or 2) || fmt.SampleRate != 44100 ||
                !(fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample is 16 or 24 or 32 ||
                  fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32))
                throw new InvalidDataException("重采样器必须生成有效的 44.1 kHz PCM 或 Float WAV。");
            return output;
        }
        finally { Gate.Release(); }
    }
}

/// <summary>使用 UTAU 位置参数，按独立参数列传递，歌词和工程路径均不进入命令行。</summary>
internal sealed class WindowsResampler(WindowsProgram program) : ICancellableResampler
{
    public string FilePath => program.Executable;
    public bool NoWrapperScript => true;
    public ResamplerManifest Manifest { get; } = new();
    public bool SupportsFlag(string abbr) => true;
    public override string ToString() => "Win32/" + program.Id;
    public void CheckPermissions() { } // 由虚拟机读入数据，不为 EXE 添加宿主执行权限。
    public string DoResamplerReturnsFile(ResamplerItem args, ILogger logger) => RenderFile(args, default);
    public float[] DoResampler(ResamplerItem args, ILogger logger)
    {
        using var wave = new WaveFileReader(RenderFile(args, default));
        return OpenUtau.Core.Format.Wave.GetSamples(wave.ToSampleProvider().ToMono(1, 0));
    }

    public string RenderFile(ResamplerItem args, CancellationToken cancellation)
    {
        if (Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("请在后台线程执行 Windows 重采样。");
        static string Number(double n) => n.ToString(CultureInfo.InvariantCulture);
        string[] values = [MusicMath.GetToneName(args.tone), Number(args.velocity), args.GetFlagsString(),
            Number(args.offset), Number(args.durRequired), Number(args.consonant), Number(args.cutoff),
            Number(args.volume), Number(args.modulation), "!" + Number(args.tempo), Base64.Base64EncodeInt12(args.pitches)];
        if (new FileInfo(args.inputTemp).Length is <= 0 or > 33554432) throw new InvalidDataException("单个音源采样须在 32 MiB 以内。");
        cancellation.ThrowIfCancellationRequested();
        byte[] audio = WindowsBridge.RunAsync(program, File.ReadAllBytes(args.inputTemp), values, cancellation).GetAwaiter().GetResult();
        string staging = $"{args.outputFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(staging, audio);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staging, args.outputFile, true);
            return args.outputFile;
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
