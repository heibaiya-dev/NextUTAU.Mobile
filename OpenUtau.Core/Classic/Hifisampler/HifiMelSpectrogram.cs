// Ported from hifisampler's util/wav2mel.py (https://github.com/openhachimi/hifisampler),
// licensed under the Apache License 2.0; see LICENSE in this folder.
// Modified for OpenUtau: translated to C#, reading OpenUtau's resampler arguments.
// util/wav2mel.py is itself from openvpi/SingingVocoders (MIT); the mel basis follows
// librosa.filters.mel (ISC).

using System;
using System.Numerics;
using System.Threading.Tasks;

namespace OpenUtau.Classic.Hifisampler {
    /// <summary>
    /// util/wav2mel.py PitchAdjustableMelSpectrogram (openvpi SingingVocoders): a magnitude
    /// mel spectrogram whose FFT and window are scaled by a key shift, resized back to the
    /// unshifted bin count, so the formants move by key_shift semitones.
    /// </summary>
    internal sealed class HifiMelSpectrogram {
        readonly int sampleRate;
        readonly int nfft;
        readonly int winSize;
        readonly int hopLength;
        readonly double fmin;
        readonly double fmax;
        readonly int nMels;

        public HifiMelSpectrogram(int sampleRate, int nfft, int winSize, int hopLength, double fmin, double fmax, int nMels) {
            this.sampleRate = sampleRate;
            this.nfft = nfft;
            this.winSize = winSize;
            this.hopLength = hopLength;
            this.fmin = fmin;
            this.fmax = fmax;
            this.nMels = nMels;
        }

        /// <summary>
        /// The frames <see cref="Compute"/> returns for n samples, whatever the key shift (the
        /// window always equals the FFT length, and the padding is window minus hop).
        /// </summary>
        public static int FrameCount(int n, int hop) => n < hop ? 0 : 1 + (n - hop) / hop;

        /// <summary>The mel magnitudes (before log) of y, [frame][mel]. speed is always 1 in hifisampler.</summary>
        public float[][] Compute(float[] y, double keyShift) {
            double factor = Math.Pow(2, keyShift / 12);
            int nfftNew = (int)Math.Round(nfft * factor, MidpointRounding.ToEven);
            int winSizeNew = (int)Math.Round(winSize * factor, MidpointRounding.ToEven);
            int frames = FrameCount(y.Length + winSizeNew - nfftNew, hopLength);
            return ComputeFrames(y, frames, null, null, keyShift);
        }

        /// <summary>
        /// <see cref="Compute(float[], double)"/> with a key shift per frame (a gender curve):
        /// each frame takes its own FFT size and window, centered where every size centers it.
        /// A constant shift is exactly the single-shift analysis.
        /// </summary>
        public float[][] Compute(float[] y, double[] keyShifts, int[]? sourceFrames = null) {
            int frames = sourceFrames?.Length ?? FrameCount(y.Length, hopLength);
            if (keyShifts.Length != frames) {
                throw new ArgumentException($"{keyShifts.Length} key shifts for {frames} frames.");
            }
            return ComputeFrames(y, frames, sourceFrames, keyShifts, 0);
        }

        /// <summary>只分析插值涉及的原始帧，保留整段音频的镜像边界。每帧算完频谱就投影到梅尔频带。</summary>
        float[][] ComputeFrames(float[] y, int frames, int[]? sourceFrames, double[]? keyShifts, double shift) {
            int size = nfft / 2 + 1;
            var basis = HifiMelBasis.Get(sampleRate, nfft, nMels, fmin, fmax);
            var mel = new float[frames][];

            void Analyze(int index, FrameScratch scratch) {
                int m = sourceFrames?[index] ?? index;
                double keyShift = keyShifts?[index] ?? shift;
                double factor = Math.Pow(2, keyShift / 12);
                int nfftNew = (int)Math.Round(nfft * factor, MidpointRounding.ToEven);
                int winSizeNew = (int)Math.Round(winSize * factor, MidpointRounding.ToEven);
                // Frame m of the reflect-padded signal, in the unpadded signal's samples.
                int start = m * hopLength - (winSizeNew - hopLength) / 2;
                double binScale = keyShift != 0 ? (double)winSize / winSizeNew : 1.0;
                var magnitudes = scratch.Transform(y, start, nfftNew, winSizeNew, binScale);
                var row = new float[nMels];
                for (int b = 0; b < row.Length; b++) {
                    var (first, weights) = basis[b];
                    int count = Math.Min(weights.Length, magnitudes.Length - first);
                    double sum = 0;
                    for (int k = 0; k < count; k++) {
                        sum += weights[k] * magnitudes[first + k];
                    }
                    row[b] = (float)sum;
                }
                mel[index] = row;
            }

            if (frames < 64 || Environment.ProcessorCount == 1) {
                var scratch = new FrameScratch(size);
                for (int i = 0; i < frames; i++) {
                    Analyze(i, scratch);
                }
            } else {
                Parallel.For(0, frames, HifiStft.FrameParallelism, () => new FrameScratch(size), (i, _, scratch) => {
                    Analyze(i, scratch);
                    return scratch;
                }, _ => { });
            }
            return mel;
        }

        /// <summary>每个分析线程仅保留一套工作区，不按曲线中出现的每个 FFT 长度驻留缓冲区。</summary>
        sealed class FrameScratch(int size) {
            readonly double[] magnitudes = new double[size];
            HifiRealDft? dft;
            double[] window = [];
            double[] frame = [];
            Complex[] bins = [];
            int windowSize;

            /// <summary>直接从原始采样取窗，每个频点只求一次幅度，保持原来的单精度截断顺序。</summary>
            public ReadOnlySpan<double> Transform(float[] y, int start, int nfft, int winSize, double binScale) {
                if (dft == null || dft.Length != nfft || windowSize != winSize) {
                    if (dft == null) {
                        dft = new HifiRealDft(nfft);
                    } else if (dft.Length != nfft) {
                        dft.SetLength(nfft);
                    }
                    if (frame.Length < nfft) {
                        int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)nfft);
                        frame = new double[capacity];
                        bins = new Complex[capacity / 2 + 1];
                    }
                    windowSize = winSize;
                    window = HifiStft.HannWindow(winSize);
                    if (winSize != nfft) {
                        // torch centers a shorter window in the frame.
                        var padded = new double[nfft];
                        Array.Copy(window, 0, padded, (nfft - winSize) / 2, winSize);
                        window = padded;
                    }
                }
                for (int i = 0; i < nfft; i++) {
                    int j = start + i;
                    frame[i] = y[(uint)j < (uint)y.Length ? j : HifiArray.ReflectIndex(j, y.Length)] * window[i];
                }
                dft.Forward(frame.AsSpan(0, nfft), bins);
                int count = Math.Min(magnitudes.Length, nfft / 2 + 1);  // missing bins are zero-padded
                for (int k = 0; k < count; k++) {
                    magnitudes[k] = (float)bins[k].Magnitude * binScale;
                }
                return magnitudes.AsSpan(0, count);
            }
        }

        /// <summary>util/audio.py dynamic_range_compression_torch, clip_val 1e-9 (the one resampler.py imports).</summary>
        public static void LogCompress(float[][] mel) {
            foreach (var row in mel) {
                for (int i = 0; i < row.Length; i++) {
                    row[i] = (float)Math.Log(Math.Max(row[i], 1e-9f));
                }
            }
        }
    }

    /// <summary>librosa.filters.mel(htk=False, norm="slaney"), cached per configuration.</summary>
    internal static class HifiMelBasis {
        static readonly object cacheLock = new();
        static (int, int, int, double, double) cacheKey;
        static (int First, float[] Weights)[]? cache;

        /// <summary>仅保留最近一套模型使用的滤波器，频带内按原始频点顺序累加。</summary>
        public static (int First, float[] Weights)[] Get(int sampleRate, int nfft, int nMels, double fmin, double fmax) {
            var key = (sampleRate, nfft, nMels, fmin, fmax);
            lock (cacheLock) {
                if (cache == null || cacheKey != key) {
                    cache = Create(sampleRate, nfft, nMels, fmin, fmax);
                    cacheKey = key;
                }
                return cache;
            }
        }

        /// <summary>只存储各三角滤波器首尾零权重之间的连续区段。</summary>
        static (int First, float[] Weights)[] Create(int sampleRate, int nfft, int nMels, double fmin, double fmax) {
            int bins = nfft / 2 + 1;
            // np.fft.rfftfreq(n_fft, 1 / sr), in its operation order.
            double binHz = 1.0 / (nfft * (1.0 / sampleRate));
            var fftFreqs = new double[bins];
            for (int k = 0; k < bins; k++) {
                fftFreqs[k] = k * binHz;
            }
            var melF = MelFrequencies(nMels + 2, fmin, fmax);
            var weights = new (int First, float[] Weights)[nMels];
            var row = new float[bins];
            for (int i = 0; i < nMels; i++) {
                double fdiffLower = melF[i + 1] - melF[i];
                double fdiffUpper = melF[i + 2] - melF[i + 1];
                double enorm = 2.0 / (melF[i + 2] - melF[i]);
                for (int k = 0; k < bins; k++) {
                    double lower = -(melF[i] - fftFreqs[k]) / fdiffLower;
                    double upper = (melF[i + 2] - fftFreqs[k]) / fdiffUpper;
                    // librosa stores the triangle in float32 before the slaney normalization.
                    float w = (float)Math.Max(0, Math.Min(lower, upper));
                    row[k] = (float)(w * enorm);
                }
                int first = 0;
                int end = bins;
                while (first < end && row[first] == 0) first++;
                while (end > first && row[end - 1] == 0) end--;
                weights[i] = (first, row[first..end]);
            }
            return weights;
        }

        const double FSp = 200.0 / 3;
        const double MinLogHz = 1000.0;
        const double MinLogMel = MinLogHz / FSp;
        static readonly double LogStep = Math.Log(6.4) / 27.0;

        public static double HzToMel(double hz) {
            return hz >= MinLogHz ? MinLogMel + Math.Log(hz / MinLogHz) / LogStep : hz / FSp;
        }

        public static double MelToHz(double mel) {
            return mel >= MinLogMel ? MinLogHz * Math.Exp(LogStep * (mel - MinLogMel)) : FSp * mel;
        }

        /// <summary>librosa.mel_frequencies: n mel-spaced frequencies from fmin to fmax (np.linspace).</summary>
        public static double[] MelFrequencies(int n, double fmin, double fmax) {
            double minMel = HzToMel(fmin);
            double maxMel = HzToMel(fmax);
            var result = new double[n];
            double step = (maxMel - minMel) / (n - 1);
            for (int i = 0; i < n; i++) {
                result[i] = MelToHz(i == n - 1 ? maxMel : minMel + i * step);
            }
            return result;
        }
    }
}
