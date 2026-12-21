using System;
using System.Linq;
using System.Threading;
using NWaves.Transforms;

namespace OpenUtau.Core.SignalChain {
    public class CrossSynthDSP {

        const int   SAMPLE_RATE = 44100;
        const float EPS         = 1e-8f;
        const bool  NWAVES_INVERSE_NORMALIZES = false;
        private const int fftSize = 2048;
        private const int hopSize = 512;
        private const int half = fftSize / 2 + 1;
        private const int overlap = fftSize / hopSize;
        private static readonly float[] win = MakeHann(fftSize);
        private static readonly float[] phaseStep = MakePhaseStep();
        private static readonly float[][] weights = MakeWeights();

        public static float[] StftBlend(
            float[]? a, float[]? b,
            float[]? frameRatios,
            double[]? anchorA = null,
            double[]? anchorB = null) =>
            Blend(a, b, frameRatios, CancellationToken.None, anchorA, anchorB);

        /// <summary>保留主声部的相位历史，副声部只贡献幅值。按分析帧检查取消。</summary>
        internal static float[] Blend(float[]? a, float[]? b, float[]? frameRatios,
            CancellationToken cancellation, double[]? anchorA = null, double[]? anchorB = null) {
            cancellation.ThrowIfCancellationRequested();

            if (a == null) return b == null ? [] : (float[])b.Clone();
            if (b == null) return (float[])a.Clone();
            int length = Math.Max(a.Length, b.Length);
            if (length == 0) return [];
            if (frameRatios == null || frameRatios.All(r => r < 0.01f)) return CopyPadded(a, length);
            if (frameRatios.All(r => r > 0.99f)) return CopyPadded(b, length);

            float invN = NWAVES_INVERSE_NORMALIZES ? 1f : 1f / fftSize;
            var fft  = new Fft(fftSize);

            float[] phsAccA  = new float[half];
            float[] prevPhsA = new float[half];
            bool firstFrame  = true;
            float prevEnergyA = 0f;
            const float TRANSIENT_THRESHOLD = 4.0f;

            float[] output = new float[length];

            float[] reA = new float[fftSize];
            float[] imA = new float[fftSize];
            float[] reB = new float[fftSize];
            float[] imB = new float[fftSize];

            // 不足一窗时仅在分析缓冲区末尾补零，不改变返回的采样数。
            int totalFrames = Math.Max(1, (length - fftSize) / hopSize + 1);

            for (int f = 0; f < totalFrames; f++) {
                cancellation.ThrowIfCancellationRequested();
                int posA = f * hopSize;
                int count = Math.Min(fftSize, length - posA);
                float ratio = frameRatios[Math.Min(f, frameRatios.Length - 1)];
                const float BYPASS_RATIO = 0.005f;
                bool bypass = ratio < BYPASS_RATIO;

                int posB = posA;
                if (!bypass && anchorA is { Length: >= 2 } && anchorB?.Length == anchorA.Length) {
                    double tA_ms = posA * 1000.0 / SAMPLE_RATE;
                    double tB_ms;
                    if      (tA_ms <= anchorA[0])                  tB_ms = anchorB[0];
                    else if (tA_ms >= anchorA[anchorA.Length - 1]) tB_ms = anchorB[anchorB.Length - 1];
                    else                                           tB_ms = PiecewiseLerp(anchorA, anchorB, tA_ms);
                    posB = (int)Math.Max(0, Math.Min(length - fftSize, tB_ms * SAMPLE_RATE / 1000.0));
                }

                int availableA = Window(a, posA, reA, imA);
                fft.Direct(reA, imA);

                if (!bypass) {
                    Window(b, posB, reB, imB);
                    fft.Direct(reB, imB);
                }

                float energyA = 0f;
                for (int k = 0; k < half; k++) {
                    energyA += reA[k]*reA[k] + imA[k]*imA[k];
                }
                bool silenceToSignalA = !firstFrame && prevEnergyA <= EPS && energyA > EPS;
                bool transientA = !firstFrame && prevEnergyA > EPS && energyA / prevEnergyA > TRANSIENT_THRESHOLD;
                bool resetA = firstFrame || silenceToSignalA || transientA;
                prevEnergyA = energyA;

                for (int k = 0; k < half; k++) {
                    float rawPhsA = MathF.Atan2(imA[k], reA[k]);

                    if (resetA) {
                        phsAccA[k] = rawPhsA;
                    } else {
                        float dpA = WrapPi(rawPhsA - prevPhsA[k] - phaseStep[k]);
                        phsAccA[k] += phaseStep[k] + dpA;
                    }

                    prevPhsA[k] = rawPhsA;

                    if (bypass) continue;
                    float magA = MathF.Sqrt(reA[k]*reA[k] + imA[k]*imA[k]);
                    float magB = MathF.Sqrt(reB[k]*reB[k] + imB[k]*imB[k]);
                    const float SILENCE_GATE_FLOOR = 0.001f;
                    float silenceGateA = MathF.Min(1f, magA / SILENCE_GATE_FLOOR);
                    float linBlend = magA * (1f - ratio) + magB * ratio;
                    float geoBlend = MathF.Exp(
                        MathF.Log(magA + EPS) * (1f - ratio) +
                        MathF.Log(magB + EPS) * ratio);
                    float minMag = MathF.Min(magA, magB);
                    float silenceWeight = MathF.Min(1f, minMag / 0.01f);
                    float magOut = (linBlend + silenceWeight * (geoBlend - linBlend)) * silenceGateA;
                    float phsOut = phsAccA[k];
                    reA[k] = magOut * MathF.Cos(phsOut);
                    imA[k] = (k == 0 || k == half - 1) ? 0f : magOut * MathF.Sin(phsOut);

                    if (k > 0 && k < fftSize - k) {
                        reA[fftSize - k] =  reA[k];
                        imA[fftSize - k] = -imA[k];
                    }
                }

                firstFrame = false;
                if (bypass) {
                    for (int i = 0; i < availableA; i++) {
                        float w = win[i];
                        output[posA + i] += a[posA + i] * w * w;
                    }
                } else {
                    fft.Inverse(reA, imA);
                    for (int i = 0; i < count; i++) {
                        float w = win[i];
                        output[posA + i] += reA[i] * invN * w * w;
                    }
                }

            }
            for (int block = 0; block < totalFrames + overlap - 1; block++) {
                int start = block * hopSize;
                if (start >= length) break;
                int first = Math.Min(overlap - 1, block);
                int last = Math.Max(0, block - totalFrames + 1);
                var weight = weights[first * overlap + last];
                int count = Math.Min(hopSize, length - start);
                for (int i = 0; i < count; i++)
                    output[start + i] = weight[i] > EPS ? output[start + i] / weight[i] : 0f;
            }

            return output;
        }

        private static float[] CopyPadded(float[] source, int length) {
            float[] result = new float[length];
            source.CopyTo(result, 0);
            return result;
        }

        /// <summary>只填当前窗。较短音频用完后清空剩余位置，避免按较长音频复制整段。</summary>
        private static int Window(float[] source, int start, float[] real, float[] imaginary) {
            int available = Math.Clamp(source.Length - start, 0, fftSize);
            for (int i = 0; i < available; i++) real[i] = source[start + i] * win[i];
            real.AsSpan(available).Clear();
            Array.Clear(imaginary);
            return available;
        }

        private static float[] MakePhaseStep() {
            float[] result = new float[half];
            for (int k = 0; k < half; k++) result[k] = 2f * MathF.PI * k / fftSize * hopSize;
            return result;
        }

        /// <summary>固定窗长和步长只会产生十种重叠组合。沿时间顺序累加，保留原浮点舍入。</summary>
        private static float[][] MakeWeights() {
            var result = new float[overlap * overlap][];
            for (int first = 0; first < overlap; first++) {
                for (int last = 0; last <= first; last++) {
                    var row = result[first * overlap + last] = new float[hopSize];
                    for (int j = first; j >= last; j--) {
                        for (int i = 0; i < hopSize; i++) {
                            float w = win[j * hopSize + i];
                            row[i] += w * w;
                        }
                    }
                }
            }
            return result;
        }

        static float WrapPi(float x) {
            x = (x + MathF.PI) % (2f * MathF.PI);
            if (x < 0f) x += 2f * MathF.PI;
            return x - MathF.PI;
        }

        static float[] MakeHann(int size) {
            var w = new float[size];
            for (int i = 0; i < size; i++) {
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / size)));
            }
            return w;
        }

        static double PiecewiseLerp(double[] xs, double[] ys, double x) {
            for (int i = 0; i < xs.Length - 1; i++) {
                double lo = xs[i], hi = xs[i + 1];
                if (x >= lo && x <= hi) {
                    double span = hi - lo;
                    if (span < 1e-9) return ys[i];
                    return ys[i] + (x - lo) / span * (ys[i + 1] - ys[i]);
                }
            }
            return ys[ys.Length - 1];
        }
    }
}
