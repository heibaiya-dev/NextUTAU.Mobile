using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>
    /// 切分参数。默认值与 <c>AssistantTranscribeRequest</c> 的默认值一致，
    /// 但保留成独立对象，方便单测和以后从 UI 调。
    /// </summary>
    public sealed class NoteSegmenterOptions {
        /// <summary>判浊音的置信度下限，低于它的帧直接当清音。</summary>
        public double ConfidenceThreshold { get; init; } = 0.3;
        /// <summary>短于该时长的音段并入相邻段，避免碎片。</summary>
        public double MinNoteMs { get; init; } = 80;
        /// <summary>清音间隔达到该时长才把两个音段断开。</summary>
        public double MinGapMs { get; init; } = 40;
        /// <summary>半音变化达到该值（且新音高持续）才断开新音符。</summary>
        public double SplitSemitones { get; init; } = 0.7;
        /// <summary>中值滤波窗口（帧），偶数会向上取奇数。</summary>
        public int MedianWindow { get; init; } = 5;
        /// <summary>音高阶梯化的滑动众数窗口（帧），偶数会向上取奇数。</summary>
        public int ModeWindow { get; init; } = 7;
        /// <summary>新音高至少连续多少帧才算真的换音（压 1 帧抖动）。</summary>
        public int MinSteadyFrames { get; init; } = 2;
        /// <summary>有效基频下限（约 C1）。越界视为误检，当清音。</summary>
        public double MinFrequency { get; init; } = 32.0;
        /// <summary>有效基频上限（约 C#7）。越界视为误检，当清音。</summary>
        public double MaxFrequency { get; init; } = 2217.0;
        /// <summary>音高下限（MIDI 音高号）。</summary>
        public int MinTone { get; init; } = 0;
        /// <summary>音高上限（MIDI 音高号）。</summary>
        public int MaxTone { get; init; } = 127;
    }

    /// <summary>一个候选音符段。时间以帧为单位，乘以帧移才是秒。</summary>
    public readonly record struct F0Segment(int StartFrame, int FrameCount, int Tone, double Confidence) {
        public int EndFrame => StartFrame + FrameCount;
        public double StartSeconds(double frameSeconds) => StartFrame * frameSeconds;
        public double DurationSeconds(double frameSeconds) => FrameCount * frameSeconds;
    }

    /// <summary>换算到 tick 之后、可以直接落成 UNote 的音符段（尚未考虑量化以外的工程状态）。</summary>
    public readonly record struct TickSegment(int Position, int Duration, int Tone, double Confidence) {
        public int End => Position + Duration;
    }

    /// <summary>
    /// 把 RMVPE 的逐帧 f0 + 置信度切成音符。这里是本功能唯一自研的算法部分：
    /// <list type="number">
    /// <item>f0(Hz) → MIDI 音高：<c>69 + 12 * log2(f / 440)</c>，按置信度判浊音；</item>
    /// <item>浊音段内做中值滤波（默认 5 帧）去跳变；</item>
    /// <item>逐帧取最近半音做阶梯化，再用滑动众数（默认 7 帧）压住 1 帧抖动；</item>
    /// <item>浊音段内半音变化 ≥ SplitSemitones 且新音高持续 ≥ 2 帧 → 断开；
    ///       清音间隔 ≥ MinGapMs → 断开；段长 &lt; MinNoteMs → 并入相邻段；</item>
    /// <item>每段输出起始帧、帧数、音高众数、平均置信度。</item>
    /// </list>
    /// 本类不碰 BPM：tick 换算由调用方用 <c>UProject.timeAxis</c> 提供，
    /// 见 <see cref="ToTicks"/>；量化只在 tick 空间做算术。
    /// </summary>
    public static class F0NoteSegmenter {
        /// <summary>
        /// 逐帧 f0(Hz) + confidence → 音符段。两个数组长度不一致时按较短的算。
        /// 时间基准是音频自身的 0 秒，不含 <c>OffsetSeconds</c>。
        /// </summary>
        public static List<F0Segment> Segment(float[] f0Hz, float[] confidence, double frameSeconds,
                NoteSegmenterOptions? options = null) {
            options ??= new NoteSegmenterOptions();
            var segments = new List<F0Segment>();
            if (f0Hz == null || confidence == null || frameSeconds <= 0 || !double.IsFinite(frameSeconds)) {
                return segments;
            }
            int frames = Math.Min(f0Hz.Length, confidence.Length);
            if (frames == 0) {
                return segments;
            }
            double threshold = options.ConfidenceThreshold;
            var midi = new double[frames];
            var voiced = new bool[frames];
            for (int i = 0; i < frames; i++) {
                double hz = f0Hz[i];
                double value = confidence[i];
                bool ok = double.IsFinite(hz) && hz >= options.MinFrequency && hz <= options.MaxFrequency
                    && double.IsFinite(value) && value >= threshold;
                if (ok) {
                    midi[i] = 69.0 + 12.0 * Math.Log2(hz / 440.0);
                    voiced[i] = true;
                } else {
                    midi[i] = double.NaN;
                }
            }

            // 1) 中值滤波：只在同一段浊音内取样，避免清音/换音把相邻音符拉过去。
            var smoothed = MedianFilter(midi, voiced, OddWindow(options.MedianWindow, 5));

            // 2) 阶梯化 + 滑动众数。
            var stepped = new int[frames];
            for (int i = 0; i < frames; i++) {
                stepped[i] = voiced[i]
                    ? Math.Clamp((int)Math.Round(smoothed[i]), options.MinTone, options.MaxTone)
                    : -1;
            }
            var stable = ModeFilter(stepped, voiced, OddWindow(options.ModeWindow, 7));

            // 3) 先按清音间隔切出浊音段。
            int gapFrames = Math.Max(1, (int)Math.Round(options.MinGapMs / 1000.0 / frameSeconds));
            int minSegmentFrames = Math.Max(1, (int)Math.Round(options.MinNoteMs / 1000.0 / frameSeconds));
            int steadyFrames = Math.Max(1, options.MinSteadyFrames);
            var runs = new List<(int Start, int End)>();
            for (int i = 0; i < frames;) {
                if (!voiced[i]) {
                    i++;
                    continue;
                }
                int start = i;
                int lastVoiced = i;
                int silent = 0;
                while (i < frames) {
                    if (voiced[i]) {
                        lastVoiced = i;
                        silent = 0;
                    } else {
                        silent++;
                        if (silent >= gapFrames) {
                            break;
                        }
                    }
                    i++;
                }
                runs.Add((start, lastVoiced + 1));
            }

            // 4) 段内按音高变化断开。
            var raw = new List<F0Segment>();
            foreach (var (start, end) in runs) {
                int segmentStart = start;
                int currentTone = stable[start];
                for (int i = start + 1; i < end; i++) {
                    if (!voiced[i]) {
                        continue;
                    }
                    int tone = stable[i];
                    if (tone == currentTone) {
                        continue;
                    }
                    if (Math.Abs(tone - currentTone) < options.SplitSemitones) {
                        continue;
                    }
                    if (!Sustained(i, end, tone, steadyFrames, voiced, stable)) {
                        continue;
                    }
                    raw.Add(BuildSegment(segmentStart, i, voiced, stable, smoothed, confidence));
                    segmentStart = i;
                    currentTone = tone;
                }
                raw.Add(BuildSegment(segmentStart, end, voiced, stable, smoothed, confidence));
            }

            // 5) 过短的段并入相邻段（不再丢弃，避免碎片化）。
            int pendingStart = -1;
            foreach (var segment in raw) {
                if (segment.FrameCount < minSegmentFrames) {
                    if (segments.Count > 0) {
                        var previous = segments[^1];
                        segments[^1] = previous with {
                            FrameCount = segment.EndFrame - previous.StartFrame,
                        };
                    } else if (pendingStart < 0) {
                        pendingStart = segment.StartFrame;
                    }
                    continue;
                }
                var value = segment;
                if (pendingStart >= 0) {
                    value = value with {
                        StartFrame = pendingStart,
                        FrameCount = value.EndFrame - pendingStart,
                    };
                    pendingStart = -1;
                }
                segments.Add(value);
            }
            return segments;
        }

        /// <summary>
        /// 音段 → tick。tick 换算完全交给调用方（<c>UProject.timeAxis.MsPosToTickPos</c> 或等价函数），
        /// 这里只负责把 <paramref name="offsetSeconds"/> 加到每个位置上，并保证起点严格递增。
        /// </summary>
        public static List<TickSegment> ToTicks(IReadOnlyList<F0Segment> segments, double frameSeconds,
                double offsetSeconds, Func<double, int> secondsToTick) {
            if (segments == null || secondsToTick == null) {
                return new List<TickSegment>();
            }
            if (!double.IsFinite(offsetSeconds)) {
                offsetSeconds = 0;
            }
            var result = new List<TickSegment>(segments.Count);
            int previousEnd = 0;
            foreach (var segment in segments) {
                double startSeconds = segment.StartSeconds(frameSeconds) + offsetSeconds;
                double endSeconds = startSeconds + segment.DurationSeconds(frameSeconds);
                int start = Math.Max(0, secondsToTick(startSeconds));
                int end = secondsToTick(endSeconds);
                if (start < previousEnd) {
                    // 换速度点处换算可能轻微回退，只向前推，不产生重叠。
                    start = previousEnd;
                }
                if (end <= start) {
                    end = start + 1;
                }
                result.Add(new TickSegment(start, end - start, segment.Tone, segment.Confidence));
                previousEnd = end;
            }
            return result;
        }

        /// <summary>
        /// 网格量化：起点向前吸附到最近的网格，时值吸附到最近的网格，最短保留一个网格。
        /// 量化过程保证音符不倒序、不重叠（后一个音符的起点被推到前一个的结束）。
        /// </summary>
        public static List<TickSegment> Quantize(IReadOnlyList<TickSegment> segments, int gridTicks) {
            if (gridTicks < 1) {
                gridTicks = 1;
            }
            var result = new List<TickSegment>(segments?.Count ?? 0);
            if (segments == null) {
                return result;
            }
            int previousEnd = 0;
            foreach (var segment in segments) {
                int start = (int)Math.Floor((double)segment.Position / gridTicks) * gridTicks;
                if (start < previousEnd) {
                    start = previousEnd;
                }
                int duration = (int)Math.Round((double)segment.Duration / gridTicks) * gridTicks;
                if (duration < gridTicks) {
                    duration = gridTicks;
                }
                result.Add(new TickSegment(start, duration, segment.Tone, segment.Confidence));
                previousEnd = start + duration;
            }
            return result;
        }

        /// <summary>不吸附网格，只保证起点单调且每个音符至少 1 tick。</summary>
        public static List<TickSegment> Normalize(IReadOnlyList<TickSegment> segments) {
            var result = new List<TickSegment>(segments?.Count ?? 0);
            if (segments == null) {
                return result;
            }
            int previousEnd = 0;
            foreach (var segment in segments) {
                int start = Math.Max(0, segment.Position);
                if (start < previousEnd) {
                    start = previousEnd;
                }
                int duration = Math.Max(1, segment.Duration);
                result.Add(new TickSegment(start, duration, segment.Tone, segment.Confidence));
                previousEnd = start + duration;
            }
            return result;
        }

        static int OddWindow(int value, int fallback) {
            if (value < 3) {
                value = fallback;
            }
            if (value % 2 == 0) {
                value++;
            }
            return value;
        }

        static double[] MedianFilter(double[] midi, bool[] voiced, int window) {
            int frames = midi.Length;
            var smoothed = new double[frames];
            Array.Fill(smoothed, double.NaN);
            int radius = window / 2;
            var buffer = new double[window];
            for (int start = 0; start < frames;) {
                if (!voiced[start]) {
                    start++;
                    continue;
                }
                int end = start + 1;
                while (end < frames && voiced[end]) {
                    end++;
                }
                for (int i = start; i < end; i++) {
                    int from = Math.Max(start, i - radius);
                    int to = Math.Min(end, i + radius + 1);
                    int count = to - from;
                    Array.Copy(midi, from, buffer, 0, count);
                    Array.Sort(buffer, 0, count);
                    smoothed[i] = buffer[(count - 1) / 2];
                }
                start = end;
            }
            return smoothed;
        }

        static int[] ModeFilter(int[] stepped, bool[] voiced, int window) {
            int frames = stepped.Length;
            var stable = new int[frames];
            Array.Fill(stable, -1);
            int radius = window / 2;
            for (int start = 0; start < frames;) {
                if (!voiced[start]) {
                    start++;
                    continue;
                }
                int end = start + 1;
                while (end < frames && voiced[end]) {
                    end++;
                }
                for (int i = start; i < end; i++) {
                    int from = Math.Max(start, i - radius);
                    int to = Math.Min(end, i + radius + 1);
                    int own = stepped[i];
                    int bestValue = own;
                    int bestCount = -1;
                    for (int a = from; a < to; a++) {
                        int candidate = stepped[a];
                        if (candidate < 0) {
                            continue;
                        }
                        int count = 0;
                        for (int b = from; b < to; b++) {
                            if (stepped[b] == candidate) {
                                count++;
                            }
                        }
                        int distance = Math.Abs(candidate - own);
                        int bestDistance = Math.Abs(bestValue - own);
                        if (count > bestCount
                                || (count == bestCount && distance < bestDistance)
                                || (count == bestCount && distance == bestDistance && candidate < bestValue)) {
                            bestValue = candidate;
                            bestCount = count;
                        }
                    }
                    stable[i] = bestValue;
                }
                start = end;
            }
            return stable;
        }

        /// <summary>新音高要在接下来几帧里连续成立，才算真的换音；压住 1 帧抖动。</summary>
        static bool Sustained(int index, int end, int tone, int steadyFrames, bool[] voiced, int[] stable) {
            int limit = Math.Min(end, index + steadyFrames);
            for (int i = index; i < limit; i++) {
                if (!voiced[i] || stable[i] != tone) {
                    return false;
                }
            }
            return true;
        }

        static F0Segment BuildSegment(int start, int end, bool[] voiced, int[] stable, double[] midi,
                float[] confidence) {
            int frameCount = Math.Max(1, end - start);
            double confidenceSum = 0;
            int confidenceCount = 0;
            double midiSum = 0;
            int midiCount = 0;
            for (int i = start; i < end; i++) {
                if (!voiced[i]) {
                    continue;
                }
                confidenceSum += confidence[i];
                confidenceCount++;
                midiSum += midi[i];
                midiCount++;
            }
            double meanMidi = midiCount > 0 ? midiSum / midiCount : 60;
            int tone = ModeTone(start, end, voiced, stable, meanMidi);
            // 段的置信度 = 段内浊音帧的平均置信度；整段没有浊音帧时为 0（随后会被并入相邻段）。
            double average = confidenceCount > 0 ? confidenceSum / confidenceCount : 0;
            return new F0Segment(start, frameCount, tone, Math.Clamp(average, 0, 1));
        }

        static int ModeTone(int start, int end, bool[] voiced, int[] stable, double meanMidi) {
            int bestValue = -1;
            int bestCount = -1;
            double bestDistance = double.MaxValue;
            for (int i = start; i < end; i++) {
                if (!voiced[i] || stable[i] < 0) {
                    continue;
                }
                int candidate = stable[i];
                int count = 0;
                for (int j = start; j < end; j++) {
                    if (voiced[j] && stable[j] == candidate) {
                        count++;
                    }
                }
                double distance = Math.Abs(candidate - meanMidi);
                if (count > bestCount || (count == bestCount && distance < bestDistance)) {
                    bestValue = candidate;
                    bestCount = count;
                    bestDistance = distance;
                }
            }
            return bestValue >= 0 ? bestValue : (int)Math.Round(meanMidi);
        }
    }
}
