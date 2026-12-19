using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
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
        token.ThrowIfCancellationRequested();
        using SessionOptions options = new()
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 2),
            InterOpNumThreads = 1,
            EnableCpuMemArena = false,
            EnableMemoryPattern = false,
        };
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
        int frames = source.Length / channels;
        for (int start = 0; start < frames; start += Useful)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(frames - start, Useful);
            ReadWindow(source, channels, start, wave);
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
            writer.WriteSamples(instrumental, Margin * 2, count * 2);
            progress.Report(100d * (start + count) / frames);
        }
        token.ThrowIfCancellationRequested();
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
