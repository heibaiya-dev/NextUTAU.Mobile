using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Classic;

/// <summary>仅接受当前进程架构的 ELF 共享库；Android 不从可写目录启动外部程序。</summary>
internal static class NativeTool
{
    internal static void Validate(string path)
    {
        using FileStream stream = File.OpenRead(path);
        if (NativeLibraryEntry.IsElfExecutable(stream, RuntimeInformation.ProcessArchitecture))
            throw new InvalidDataException("这是可执行文件，手机端需要 Android NDK 编译的 .so 共享库。");
    }

    /// <summary>在用户确认信任后检查依赖和入口。只授权选定的工具用途。</summary>
    internal static void CheckEntry(string path, string role)
    {
        string[] symbols = NativeLibraryEntry.Symbols(role);
        IntPtr handle = NativeLibrary.Load(path);
        try
        {
            foreach (string symbol in symbols)
                if (NativeLibrary.TryGetExport(handle, symbol, out _)) return;
            throw new EntryPointNotFoundException($"未找到 {string.Join(" / ", symbols)}。请检查工具类型和接口。");
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    internal static void Run(string path, string role, string[] args, CancellationToken token) =>
        NativeLibraryEntry.Invoke(path, NativeLibraryEntry.Symbols(role), args, token);

    internal static void CheckOutput(string path)
    {
        using WaveFileReader reader = new(path);
        if (reader.WaveFormat.SampleRate != 44100 || reader.WaveFormat.Channels != 1 || reader.SampleCount == 0)
            throw new InvalidDataException("原生工具必须输出非空的 44.1 kHz 单声道 WAV。");
    }
}

/// <summary>按缓存约定原子发布单音素 WAV，失败或取消时不会留下半截文件。</summary>
internal sealed class NativeResampler(string path) : ICancellableResampler
{
    public string FilePath => path;
    public bool NoWrapperScript => true;
    public ResamplerManifest Manifest { get; } = new();
    public bool SupportsFlag(string abbr) => true;
    public override string ToString() => Path.GetFileName(path);
    public void CheckPermissions() { }
    public string DoResamplerReturnsFile(ResamplerItem args, ILogger logger) => RenderFile(args, default);

    public float[] DoResampler(ResamplerItem args, ILogger logger)
    {
        using WaveStream wave = Wave.OpenFile(RenderFile(args, default));
        return Wave.GetMonoSamples(wave);
    }

    /// <summary>单独暂存每次请求，保留空标志和 UTF-8 路径。</summary>
    public string RenderFile(ResamplerItem item, CancellationToken cancellation)
    {
        string[] args = NativeArguments.Resample(item);
        string output = args[1] = $"{item.outputFile}.{Guid.NewGuid():N}.wav";
        try
        {
            NativeTool.Run(path, "resampler", args, cancellation);
            NativeTool.CheckOutput(output);
            cancellation.ThrowIfCancellationRequested();
            File.Move(output, item.outputFile, true);
            return item.outputFile;
        }
        finally
        {
            File.Delete(output);
        }
    }
}

/// <summary>按音素顺序拼接。直通音素使用原始暂存音，不经过重采样器。</summary>
internal sealed class NativeWavtool(string path) : IWavtool
{
    public override string ToString() => Path.GetFileName(path);
    public void CheckPermissions() { }

    /// <summary>兼容直接输出 WAV 以及分离的 WHD/DAT 输出。</summary>
    public float[] Concatenate(List<ResamplerItem> items, string tempPath, CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        string output = $"{tempPath}.{Guid.NewGuid():N}.wav";
        string header = output + ".whd";
        string data = output + ".dat";
        try
        {
            foreach (ResamplerItem item in items)
            {
                token.ThrowIfCancellationRequested();
                if (!item.phone.direct)
                {
                    lock (Renderers.GetCacheLock(item.outputFile))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!File.Exists(item.outputFile))
                        {
                            if (item.resampler is ICancellableResampler tool) tool.RenderFile(item, token);
                            else item.resampler.DoResamplerReturnsFile(item, Log.Logger);
                        }
                    }
                }
                NativeTool.Run(path, "wavtool", NativeArguments.Append(item, output), token);
            }
            if (File.Exists(header) && File.Exists(data))
            {
                using FileStream wave = File.Create(output);
                using FileStream whd = File.OpenRead(header);
                using FileStream dat = File.OpenRead(data);
                whd.CopyTo(wave);
                dat.CopyTo(wave);
            }
            NativeTool.CheckOutput(output);
            float[] samples;
            using (WaveStream reader = Wave.OpenFile(output)) samples = Wave.GetMonoSamples(reader);
            token.ThrowIfCancellationRequested();
            File.Move(output, tempPath, true);
            return samples;
        }
        finally
        {
            File.Delete(output);
            File.Delete(header);
            File.Delete(data);
        }
    }
}
