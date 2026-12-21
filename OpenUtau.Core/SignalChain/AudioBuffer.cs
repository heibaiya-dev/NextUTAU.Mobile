using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace OpenUtau.Core.SignalChain
{
    /// <summary>回调中的连续样本运算。不要求缓冲区对齐，尾部不足一向量时沿用逐样本计算。</summary>
    internal static class AudioBuffer
    {
        /// <summary>把一个音源加到等长的输出区间，不改变不同音源之间的累加顺序。</summary>
        internal static void Add(ReadOnlySpan<float> input, Span<float> output)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated && input.Length >= Vector<float>.Count)
            {
                ReadOnlySpan<Vector<float>> src = MemoryMarshal.Cast<float, Vector<float>>(input);
                Span<Vector<float>> dst = MemoryMarshal.Cast<float, Vector<float>>(output);
                for (int v = 0; v < src.Length; v++) dst[v] += src[v];
                i = src.Length * Vector<float>.Count;
            }
            for (; i < input.Length; i++) output[i] += input[i];
        }

        /// <summary>稳态立体声推子。先乘增益，再乘声像，与渐变分支的浮点运算顺序一致。</summary>
        internal static void MixStereo(ReadOnlySpan<float> input, Span<float> output,
            float gain, float left, float right)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated && input.Length >= Vector<float>.Count)
            {
                ReadOnlySpan<Vector<float>> src = MemoryMarshal.Cast<float, Vector<float>>(input);
                Span<Vector<float>> dst = MemoryMarshal.Cast<float, Vector<float>>(output);
                Vector<float> pan = PanVector(left, right);
                Vector<float> scale = new(gain);
                for (int v = 0; v < src.Length; v++)
                {
                    Vector<float> samples = (src[v] * scale) * pan;
                    dst[v] += samples;
                }
                i = src.Length * Vector<float>.Count;
            }
            for (; i < input.Length; i++)
            {
                float sample = input[i] * gain * ((i & 1) == 0 ? left : right);
                output[i] += sample;
            }
        }

        /// <summary>每个向量从左声道开始，居中时直接广播。</summary>
        private static Vector<float> PanVector(float left, float right)
        {
            if (left == right) return new Vector<float>(left);
            Span<float> values = stackalloc float[Vector<float>.Count];
            for (int i = 0; i < values.Length; i += 2)
            {
                values[i] = left;
                values[i + 1] = right;
            }
            return new Vector<float>(values);
        }
    }
}
