using System;
using System.Numerics;
using System.Threading;
using FftFlat;

namespace OpenUtauMobile.NextAudio;

/// <summary>沿用桌面 UVR-MDX 的居中 Hann 窗、镜像边界及左右声道实虚部排列。</summary>
internal sealed class MdxSpectrum
{
    internal const int Hop = 1024;
    internal const int Bins = 3072;
    internal const int Frames = 256;
    internal const int BlockSize = Hop * (Frames - 1);
    private const int FftSize = 6144;
    internal const int Margin = FftSize / 2;
    private readonly ArbitraryFft fft = new(FftSize);
    private readonly Complex[] values = new Complex[FftSize];
    private readonly double[] window = new double[FftSize];
    private readonly double[] norm = new double[BlockSize];

    internal MdxSpectrum()
    {
        // 固定块长下，各窗相加的归一化系数与音频内容无关，只算一次。
        for (int i = 0; i < FftSize; i++) window[i] = .5 - .5 * Math.Cos(Math.Tau * i / FftSize);
        for (int t = 0; t < Frames; t++)
        {
            int offset = t * Hop - Margin;
            for (int i = Math.Max(0, -offset); i < Math.Min(FftSize, BlockSize - offset); i++)
                norm[offset + i] += window[i] * window[i];
        }
    }

    /// <summary>在模型要求的 [1,4,3072,256] 布局中定位频谱元素。</summary>
    private static int Index(int component, int bin, int frame) => (component * Bins + bin) * Frames + frame;

    /// <summary>将交错立体声转换为四个频谱平面，按模型要求清除最低三个频点。</summary>
    internal void Analyze(ReadOnlySpan<float> samples, Span<float> spectrum, CancellationToken token)
    {
        for (int channel = 0; channel < 2; channel++)
        for (int t = 0; t < Frames; t++)
        {
            token.ThrowIfCancellationRequested();
            int offset = t * Hop - Margin;
            for (int i = 0; i < FftSize; i++)
            {
                int at = offset + i;
                at = at < 0 ? -at : at >= BlockSize ? 2 * BlockSize - 2 - at : at;
                values[i] = samples[2 * at + channel] * window[i];
            }
            fft.Transform(values, inverse: false);
            for (int f = 0; f < Bins; f++)
            {
                spectrum[Index(2 * channel, f, t)] = f < 3 ? 0 : (float)values[f].Real;
                spectrum[Index(2 * channel + 1, f, t)] = f < 3 ? 0 : (float)values[f].Imaginary;
            }
        }
    }

    /// <summary>补齐负频率，逆变换后以重叠相加法还原整块伴奏。</summary>
    internal void Synthesize(ReadOnlySpan<float> spectrum, Span<float> output, CancellationToken token)
    {
        output.Clear();
        for (int channel = 0; channel < 2; channel++)
        for (int t = 0; t < Frames; t++)
        {
            token.ThrowIfCancellationRequested();
            values[0] = spectrum[Index(2 * channel, 0, t)];
            values[Bins] = Complex.Zero;
            for (int f = 1; f < Bins; f++)
            {
                Complex value = new(spectrum[Index(2 * channel, f, t)], spectrum[Index(2 * channel + 1, f, t)]);
                values[f] = value;
                values[FftSize - f] = Complex.Conjugate(value);
            }
            fft.Transform(values, inverse: true);
            int offset = t * Hop - Margin;
            for (int i = Math.Max(0, -offset); i < Math.Min(FftSize, BlockSize - offset); i++)
                output[(offset + i) * 2 + channel] += (float)(values[i].Real * window[i]);
        }
        for (int i = 0; i < BlockSize; i++)
        {
            output[2 * i] /= (float)norm[i];
            output[2 * i + 1] /= (float)norm[i];
        }
    }

    /// <summary>桌面版 Bluestein 变换，用二次幂卷积处理 6144 点的非二次幂 FFT。</summary>
    internal sealed class ArbitraryFft
    {
        private readonly FastFourierTransform fft;
        private readonly Complex[] chirp;
        private readonly Complex[] kernel;
        private readonly Complex[] scratch;

        internal ArbitraryFft(int size)
        {
            int length = 1;
            while (length < 2 * size - 1) length *= 2;
            chirp = new Complex[size];
            kernel = new Complex[length];
            scratch = new Complex[length];
            fft = new(length);
            for (int i = 0; i < size; i++)
            {
                chirp[i] = Complex.FromPolarCoordinates(1, -Math.PI * ((long)i * i % (2L * size)) / size);
                kernel[i] = Complex.Conjugate(chirp[i]);
                if (i > 0) kernel[length - i] = kernel[i];
            }
            fft.Forward(kernel);
        }

        /// <summary>复用预计算卷积核和工作缓冲区，原位完成正向或逆向变换。</summary>
        internal void Transform(Complex[] data, bool inverse)
        {
            Array.Clear(scratch);
            for (int i = 0; i < chirp.Length; i++)
                scratch[i] = (inverse ? Complex.Conjugate(data[i]) : data[i]) * chirp[i];
            fft.Forward(scratch);
            for (int i = 0; i < scratch.Length; i++) scratch[i] *= kernel[i];
            fft.Inverse(scratch);
            for (int i = 0; i < chirp.Length; i++)
            {
                Complex value = scratch[i] * chirp[i];
                data[i] = inverse ? Complex.Conjugate(value) / chirp.Length : value;
            }
        }
    }
}
