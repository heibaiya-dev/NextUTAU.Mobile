using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NextUTAU.Watermarks;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using static OpenUtauMobile.NextAudio.MdxSpectrum;

namespace OpenUtauMobile.NextAudio;

/// <summary>本地 MDX-Net 推理，直接读取分片已加载的只读 PCM，不复制整首曲目或上传音频。</summary>
internal static class VocalSeparationService
{
    private const int SampleRate = 44100;
    private const int Useful = BlockSize - 2 * Margin;
    private const float InstrumentalGain = 1.022f;

    /// <summary>沿用桌面版时长上限。加载新轨时 Core 还会为完整波形分配列表与采样数组。</summary>
    internal static void ValidateSource(float[]? source, int channels, int sampleRate)
    {
        if (channels is not (1 or 2)) throw new InvalidDataException("仅支持单声道或双声道音频。");
        if (sampleRate != SampleRate || source is not { Length: > 0 } || source.Length % channels != 0)
            throw new InvalidDataException("无法读取音频，请重新导入源文件。");
        int frames = source.Length / channels;
        if (frames > 12 * 60 * SampleRate) throw new InvalidDataException("请导入 12 分钟以内的音频文件再分离。");

        long limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long loadBytes = 3L * frames * 2 * sizeof(float);
        if (limit > 0 && limit - GC.GetTotalMemory(false) < loadBytes)
            throw new InvalidOperationException("当前可用内存不足，请关闭其他工程或改用较短的音频文件。");
    }

    /// <summary>仅在后台线程调用。输入为 Core 提供的 44.1 kHz 交错采样，输出为立体声浮点 WAV。</summary>
    internal static void Separate(string model, float[] source, int channels, bool vocalsOnly, Stream destination,
        IProgress<double> progress, CancellationToken token)
    {
        int frames = source.Length / channels;
        int Read(float[] wave, int start)
        {
            if (start >= frames) return 0;
            ReadWindow(source, channels, start, wave);
            return Math.Min(frames - start, Useful);
        }
        SeparateWindows(model, Read, frames, vocalsOnly, destination, progress, token);
    }

    /// <summary>助手导出和扒谱预处理按窗流式读取。只有直接交给用户的分轨成品才加音频水印。</summary>
    internal static Task SeparateFileAsync(string inputPath, string destination, bool vocalsOnly,
        IProgress<double> progress, CancellationToken token, bool directExport = false) => Task.Run(() =>
    {
        if (string.Equals(Path.GetFullPath(inputPath), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("输出文件不能覆盖源音频。");
        using WaveStream reader = Wave.OpenFile(inputPath);
        if (reader.TotalTime > TimeSpan.FromMinutes(12)) throw new InvalidDataException("请先把音频切成 12 分钟以内的片段再分离。");
        ISampleProvider provider = reader.ToSampleProvider();
        if (provider.WaveFormat.SampleRate != SampleRate) provider = new WdlResamplingSampleProvider(provider, SampleRate);
        if (provider.WaveFormat.Channels == 1) provider = new MonoToStereoSampleProvider(provider);
        if (provider.WaveFormat.Channels != 2) throw new InvalidDataException("仅支持单声道或双声道音频。");
        int carry = 0;
        int Read(float[] wave, int start)
        {
            if (start > 0) Array.Copy(wave, Useful * 2, wave, 0, Margin * 4);
            int end = Margin * 2 + carry;
            while (end < wave.Length)
            {
                token.ThrowIfCancellationRequested();
                int n = provider.Read(wave, end, wave.Length - end);
                if (n == 0) break;
                end += n;
            }
            Array.Clear(wave, end, wave.Length - end);
            int buffered = end - Margin * 2;
            carry = Math.Max(0, buffered - Useful * 2);
            return Math.Min(Useful, buffered / 2);
        }
        string model = ModelAssets.GetPath(ModelCatalog.Separation);
        AudioMark.Stream? mark = directExport ? MobileAudioMark.Current?.CreateStream(SampleRate, 2) : null;
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                SeparateWindows(model, Read, (int)(reader.TotalTime.TotalSeconds * SampleRate), vocalsOnly, file, progress, token, mark);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }, token);

    /// <summary>固定输入形状复用内存布局，限制线程数并关闭空转，避免后台长期占满 CPU。</summary>
    private static void SeparateWindows(string model, Func<float[], int, int> read, int frames, bool vocalsOnly,
        Stream destination, IProgress<double> progress, CancellationToken token, AudioMark.Stream? mark = null)
    {
        token.ThrowIfCancellationRequested();
        using SessionOptions options = new()
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount - 1, 1, 4),
            InterOpNumThreads = 1,
            EnableCpuMemArena = false,
            EnableMemoryPattern = true,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        using InferenceSession session = new(model, options);
        if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1 ||
            session.InputMetadata.Values.Single().Dimensions is not [_, 4, Bins, Frames])
            throw new InvalidDataException("模型不符合 UVR-MDX 的输入输出规格。");
        token.ThrowIfCancellationRequested();

        // 全曲固定两块频谱缓冲区（各 12 MiB），不为每个窗重复申请托管或原生输出。
        float[] spectrum = new float[4 * Bins * Frames];
        float[] estimate = new float[spectrum.Length];
        long[] shape = [1, 4, Bins, Frames];
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(spectrum, shape);
        using OrtValue output = OrtValue.CreateTensorValueFromMemory(estimate, shape);
        OrtValue[] inputs = [input];
        OrtValue[] outputs = [output];
        using RunOptions run = new();
        using CancellationTokenRegistration abort = token.Register(() => run.Terminate = true);
        using WaveFileWriter writer = new(destination, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        MdxSpectrum codec = new();
        float[] wave = new float[BlockSize * 2];
        float[] instrumental = new float[wave.Length];
        for (int start = 0; ; start += Useful)
        {
            token.ThrowIfCancellationRequested();
            int count = read(wave, start);
            if (count == 0)
            {
                if (start == 0) throw new InvalidDataException("音频没有可用内容。");
                break;
            }
            if (start + count > SampleRate * 60 * 12) throw new InvalidDataException("音频超过 12 分钟。");
            if (wave.AsSpan().IndexOfAnyExcept(0f) < 0)
            {
                Array.Clear(instrumental, Margin * 2, count * 2);
            }
            else
            {
                codec.Analyze(wave, spectrum, token);
                try
                {
                    session.Run(run, session.InputNames, inputs, session.OutputNames, outputs);
                }
                catch (OnnxRuntimeException) when (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                codec.Synthesize(estimate, instrumental, token);
                for (int i = Margin * 2; i < (Margin + count) * 2; i++)
                {
                    float sample = instrumental[i] * InstrumentalGain;
                    if (vocalsOnly) sample = wave[i] - sample;
                    instrumental[i] = float.IsFinite(sample) ? sample : 0;
                }
            }
            // 只写入中间有效区，丢弃两端重叠的上下文；最后一块不要补长音频。
            Span<float> valid = instrumental.AsSpan(Margin * 2, count * 2);
            mark?.Process(valid);
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(valid));
            progress.Report(Math.Min(99, 100d * (start + count) / Math.Max(1, frames)));
            if (count < Useful) break;
        }
        token.ThrowIfCancellationRequested();
        progress.Report(100);
    }

    /// <summary>单声道复制到左右声道；前后窗在原始只读采样上重叠，越界部分补零。</summary>
    private static void ReadWindow(ReadOnlySpan<float> samples, int channels, int start, Span<float> wave)
    {
        int first = Math.Max(0, start - Margin);
        int end = Math.Min(samples.Length / channels, start + Useful + Margin);
        int offset = (Margin + first - start) * 2;
        wave.Clear();
        if (channels == 2)
        {
            samples[(first * 2)..(end * 2)].CopyTo(wave[offset..]);
            return;
        }
        for (int i = first; i < end; i++, offset += 2) wave[offset] = wave[offset + 1] = samples[i];
    }
}
