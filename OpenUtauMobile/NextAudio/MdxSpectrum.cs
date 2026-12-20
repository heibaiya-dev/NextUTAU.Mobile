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
    private const int Third = FftSize / 3;
    private readonly FastFourierTransform fft = new(Third);
    private readonly Complex[] twiddle = new Complex[FftSize];
    private readonly Complex[] values = new Complex[FftSize];
    private readonly double[] window = new double[FftSize];
    private readonly double[] norm = new double[BlockSize];

    internal MdxSpectrum()
    {
        // 固定块长下，各窗相加的归一化系数与音频内容无关，只算一次。
        for (int i = 0; i < FftSize; i++)
        {
            twiddle[i] = Complex.FromPolarCoordinates(1, -Math.Tau * i / FftSize);
            window[i] = .5 - .5 * twiddle[i].Real;
        }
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
        for (int t = 0; t < Frames; t++)
        {
            token.ThrowIfCancellationRequested();
            int offset = t * Hop - Margin;
            for (int i = 0; i < FftSize; i++)
            {
                int at = offset + i;
                at = at < 0 ? -at : at >= BlockSize ? 2 * BlockSize - 2 - at : at;
                // 左右声道分别作为实部与虚部，只做一次复数变换。
                values[(i % 3) * Third + i / 3] = new Complex(
                    samples[2 * at] * window[i], samples[2 * at + 1] * window[i]);
            }
            Transform();
            for (int f = 0; f < Bins; f++)
            {
                Complex a = f < 3 ? Complex.Zero : values[f];
                Complex b = f < 3 ? Complex.Zero : values[FftSize - f];
                spectrum[Index(0, f, t)] = (float)((a.Real + b.Real) * .5);
                spectrum[Index(1, f, t)] = (float)((a.Imaginary - b.Imaginary) * .5);
                spectrum[Index(2, f, t)] = (float)((a.Imaginary + b.Imaginary) * .5);
                spectrum[Index(3, f, t)] = (float)((b.Real - a.Real) * .5);
            }
        }
    }

    /// <summary>补齐负频率，逆变换后以重叠相加法还原整块伴奏。</summary>
    internal void Synthesize(ReadOnlySpan<float> spectrum, Span<float> output, CancellationToken token)
    {
        output.Clear();
        for (int t = 0; t < Frames; t++)
        {
            token.ThrowIfCancellationRequested();
            // 逆变换用共轭后的正变换，直流项只保留各自实部，奈奎斯特项恒为零。
            values[0] = new Complex(spectrum[Index(0, 0, t)], -spectrum[Index(2, 0, t)]);
            values[Bins / 3] = Complex.Zero;
            for (int f = 1; f < Bins; f++)
            {
                double lr = spectrum[Index(0, f, t)], li = spectrum[Index(1, f, t)];
                double rr = spectrum[Index(2, f, t)], ri = spectrum[Index(3, f, t)];
                int mirror = FftSize - f;
                values[(f % 3) * Third + f / 3] = new Complex(lr - ri, -li - rr);
                values[(mirror % 3) * Third + mirror / 3] = new Complex(lr + ri, li - rr);
            }
            Transform();
            int offset = t * Hop - Margin;
            for (int i = Math.Max(0, -offset); i < Math.Min(FftSize, BlockSize - offset); i++)
            {
                double factor = window[i] / FftSize;
                output[(offset + i) * 2] += (float)(values[i].Real * factor);
                output[(offset + i) * 2 + 1] -= (float)(values[i].Imaginary * factor);
            }
        }
        for (int i = 0; i < BlockSize; i++)
        {
            output[2 * i] /= (float)norm[i];
            output[2 * i + 1] /= (float)norm[i];
        }
    }

    /// <summary>6144 = 3 × 2048。按下标模三分组后做三个短 FFT，原位合并三个频段。</summary>
    private void Transform()
    {
        for (int i = 0; i < FftSize; i += Third) fft.Forward(values.AsSpan(i, Third));
        for (int k = 0; k < Third; k++)
        {
            Complex a = values[k];
            Complex b = values[k + Third] * twiddle[k];
            Complex c = values[k + 2 * Third] * twiddle[2 * k];
            Complex sum = b + c;
            Complex middle = a - .5 * sum;
            Complex diff = (b - c) * (Math.Sqrt(3) * .5);
            Complex turn = new(diff.Imaginary, -diff.Real);
            values[k] = a + sum;
            values[k + Third] = middle + turn;
            values[k + 2 * Third] = middle - turn;
        }
    }
}
