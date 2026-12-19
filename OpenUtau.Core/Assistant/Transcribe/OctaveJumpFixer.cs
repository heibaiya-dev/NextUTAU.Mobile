using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>八度纠错的统计，用于日志、<c>Detail</c> 与回归对比。</summary>
    public sealed record OctaveFixStats(
        int Notes,
        int Corrected,
        int JumpsBefore,
        int OctaveJumpsBefore,
        int JumpsAfter,
        int OctaveJumpsAfter) {
        public override string ToString() =>
            $"音符 {Notes} 个，修正 {Corrected} 个；"
            + $"≥{OctaveJumpFixer.JumpSemitones} 半音跳变 {JumpsBefore}→{JumpsAfter}，"
            + $"八度级跳变 {OctaveJumpsBefore}→{OctaveJumpsAfter}";
    }

    /// <summary>
    /// 相邻音符之间的八度误判修正（只在音符之间动手，音符内部一个 tick 都不改）。
    /// <para>
    /// RMVPE 在带伴奏的混音上会锁到泛音层（真实 f0 = f/2，模型报 f），表现为相邻两音正好差一个八度。
    /// 判据分两步，两条都满足才改：
    /// </para>
    /// <list type="number">
    /// <item><b>音程</b>：相邻两音（用各自帧的中值 f0 算）相差 12 ± 0.75 半音，
    /// 于是候选只有一个——把后一个音挪回前一个音所在的八度；</item>
    /// <item><b>谐波（多数帧支持）</b>：在音符内均匀取最多 5 个窗，分别算「原音高」与「候选音高」的
    /// 1/2/3 次谐波加权幅度和；候选用<b>严格多数</b>的窗胜出、且平均也有裕度时才算通过。
    /// 两个候选都不通过就保持原样——真正的八度大跳（旋律本来就有的）因此不会被改掉。</item>
    /// </list>
    /// <para>
    /// 谐波幅度用汉宁窗的单频点 DFT（旋转因子递推）算，单窗 O(N)，不依赖 FFT 库，也不新增依赖。
    /// 一次 4 分钟歌的纠错在几十毫秒级（只有八度候选才做频谱分析）。
    /// </para>
    /// </summary>
    public static class OctaveJumpFixer {
        /// <summary>触发纠错的最小音高跳变（半音）。</summary>
        public const int JumpSemitones = 7;

        /// <summary>统计口径里的「八度级跳变」（半音）。</summary>
        public const int OctaveJumpSemitones = 11;

        /// <summary>八度容差：12 ± 0.75 半音。</summary>
        public const double OctaveTolerance = 0.75;

        /// <summary>单个谐波分析窗的样本上限（4096 / 16 kHz = 256 ms）。</summary>
        const int MaxWindowSamples = 4096;

        /// <summary>窗短于这个就没法判断谐波，放弃该音符。</summary>
        const int MinWindowSamples = 512;

        /// <summary>每个音符最多取几个分析窗。</summary>
        const int MaxWindows = 5;

        /// <summary>候选窗胜出的倍数门槛，压住噪声导致的来回翻。</summary>
        const double WinningMargin = 1.15;

        /// <summary>1 次 / 2 次 / 3 次谐波的权重。</summary>
        static readonly double[] harmonicWeights = { 1.0, 0.5, 0.33 };

        /// <summary>
        /// 返回修正后的音段副本（音高可能变，起止帧不变），统计写入 <paramref name="stats"/>。
        /// <paramref name="f0Hz"/> 是逐帧基频（0 或非有限值表示该帧无观测），用于算每个音段的中值音高。
        /// </summary>
        public static List<F0Segment> Fix(IReadOnlyList<F0Segment> segments, float[] mono, int sampleRate,
                float[] f0Hz, double frameSeconds, out OctaveFixStats stats) {
            var result = new List<F0Segment>(segments?.Count ?? 0);
            if (segments == null) {
                stats = new OctaveFixStats(0, 0, 0, 0, 0, 0);
                return result;
            }
            for (int i = 0; i < segments.Count; i++) {
                result.Add(segments[i]);
            }
            var tones = new int[result.Count];
            var frequencies = new double[result.Count];
            for (int i = 0; i < result.Count; i++) {
                tones[i] = result[i].Tone;
                frequencies[i] = MedianFrequency(result[i], f0Hz);
            }
            int jumpsBefore = CountJumps(tones, JumpSemitones);
            int octaveBefore = CountJumps(tones, OctaveJumpSemitones);
            int corrected = 0;

            bool canAnalyze = mono != null && mono.Length >= MinWindowSamples && sampleRate > 0
                && f0Hz != null && frameSeconds > 0 && double.IsFinite(frameSeconds);
            if (canAnalyze && result.Count > 1) {
                int hopSamples = Math.Max(1, (int)Math.Round(frameSeconds * sampleRate));
                int windowLength = Math.Min(MaxWindowSamples, mono.Length);
                var hann = BuildHann(windowLength);
                for (int i = 1; i < result.Count; i++) {
                    double previous = frequencies[i - 1];
                    double current = frequencies[i];
                    if (!(previous > 0) || !(current > 0)) {
                        continue;
                    }
                    double interval = 12.0 * Math.Log2(current / previous);
                    if (Math.Abs(Math.Abs(interval) - 12.0) > OctaveTolerance) {
                        continue;
                    }
                    // 只有「朝前一个音挪一个八度」这一个候选，因此不用在两个方向里挑。
                    int direction = interval > 0 ? 1 : -1;
                    int targetTone = result[i].Tone - 12 * direction;
                    if (targetTone < 0 || targetTone > 127) {
                        continue;
                    }
                    double candidate = current / Math.Pow(2, direction);
                    if (!MajoritySupports(mono, sampleRate, result[i], current, candidate,
                            hann, hopSamples)) {
                        continue;
                    }
                    result[i] = result[i] with { Tone = targetTone };
                    tones[i] = targetTone;
                    // 改过之后，下一个音要跟修正后的值比，这样整串八度错位会被一次拉平。
                    frequencies[i] = candidate;
                    corrected++;
                }
            }

            stats = new OctaveFixStats(
                result.Count,
                corrected,
                jumpsBefore,
                octaveBefore,
                CountJumps(tones, JumpSemitones),
                CountJumps(tones, OctaveJumpSemitones));
            return result;
        }

        /// <summary>相邻音高差达到阈值的次数（用于前后对比）。</summary>
        public static int CountJumps(IReadOnlyList<int> tones, int threshold) {
            if (tones == null) {
                return 0;
            }
            int count = 0;
            for (int i = 1; i < tones.Count; i++) {
                if (Math.Abs(tones[i] - tones[i - 1]) >= threshold) {
                    count++;
                }
            }
            return count;
        }

        /// <summary>同一个音段内、逐帧浊音 f0 的中值；没有观测返回 0。</summary>
        static double MedianFrequency(F0Segment segment, float[] f0Hz) {
            if (f0Hz == null || f0Hz.Length == 0) {
                return 0;
            }
            int from = Math.Max(0, segment.StartFrame);
            int to = Math.Min(f0Hz.Length, segment.EndFrame);
            var values = new List<double>(Math.Max(0, to - from));
            for (int frame = from; frame < to; frame++) {
                float hz = f0Hz[frame];
                if (float.IsFinite(hz) && hz > 0) {
                    values.Add(hz);
                }
            }
            if (values.Count == 0) {
                return 0;
            }
            values.Sort();
            return values[values.Count / 2];
        }

        /// <summary>
        /// 在音段内均匀取窗做谐波比较。候选用严格多数的窗胜出才算「多数帧支持」。
        /// </summary>
        static bool MajoritySupports(float[] mono, int sampleRate, F0Segment segment,
                double reportedHz, double candidateHz, double[] hann, int hopSamples) {
            int from = Math.Max(0, segment.StartFrame * hopSamples);
            int to = Math.Min(mono.Length, segment.EndFrame * hopSamples);
            int span = to - from;
            if (span < MinWindowSamples) {
                return false;
            }
            int length = Math.Min(hann.Length, span);
            if (length < MinWindowSamples) {
                return false;
            }
            int slack = span - length;
            int windows = Math.Clamp(slack / Math.Max(1, length / 2) + 1, 1, MaxWindows);
            int wins = 0;
            for (int w = 0; w < windows; w++) {
                int start = windows == 1
                    ? from + slack / 2
                    : from + (int)((long)slack * w / (windows - 1));
                double reported = Salience(mono, sampleRate, start, length, reportedHz, hann);
                double candidate = Salience(mono, sampleRate, start, length, candidateHz, hann);
                if (candidate > reported * WinningMargin) {
                    wins++;
                }
            }
            return wins * 2 > windows;
        }

        /// <summary>1/2/3 次谐波的加权幅度和，作为该候选基频的「谐波序列匹配度」。</summary>
        static double Salience(float[] mono, int sampleRate, int start, int length, double f0Hz,
                double[] hann) {
            double total = 0;
            double nyquist = sampleRate * 0.45;
            for (int h = 0; h < harmonicWeights.Length; h++) {
                double frequency = f0Hz * (h + 1);
                if (frequency >= nyquist) {
                    break;
                }
                total += harmonicWeights[h] * Magnitude(mono, start, length, frequency, sampleRate, hann);
            }
            return total;
        }

        /// <summary>汉宁窗下的单频点 DFT 幅度（旋转因子递推，避免逐点三角函数）。</summary>
        static double Magnitude(float[] mono, int start, int length, double frequency, int sampleRate,
                double[] hann) {
            double omega = 2.0 * Math.PI * frequency / sampleRate;
            double stepCos = Math.Cos(omega);
            double stepSin = Math.Sin(omega);
            double cos = 1.0;
            double sin = 0.0;
            double re = 0;
            double im = 0;
            for (int i = 0; i < length; i++) {
                double sample = mono[start + i] * hann[i];
                re += sample * cos;
                im -= sample * sin;
                double nextCos = cos * stepCos - sin * stepSin;
                sin = cos * stepSin + sin * stepCos;
                cos = nextCos;
            }
            // 汉宁窗相干增益约 0.5，除回去让幅度可比（同一窗长下比值才是关键）。
            return Math.Sqrt(re * re + im * im) / (length * 0.5);
        }

        static double[] BuildHann(int length) {
            var window = new double[Math.Max(1, length)];
            if (window.Length == 1) {
                window[0] = 1;
                return window;
            }
            double scale = 2.0 * Math.PI / (window.Length - 1);
            for (int i = 0; i < window.Length; i++) {
                window[i] = 0.5 - 0.5 * Math.Cos(scale * i);
            }
            return window;
        }
    }
}
