using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>
    /// RMVPE 的逐帧结果。音高是 MIDI 音高号（69 = A4 = 440 Hz），
    /// <see cref="VoicedFrames"/> 是模型原始的浊音判定（未做短间隙插值）。
    /// </summary>
    public sealed record RmvpeFrameTrack(float[] MidiPitch, bool[] VoicedFrames, double FrameSeconds) {
        public int FrameCount => MidiPitch.Length;

        public double DurationSeconds => MidiPitch.Length * FrameSeconds;

        /// <summary>取某个音频时间点（毫秒）的音高，线性插值；没有观测时返回 NaN。</summary>
        public float MidiAt(double milliseconds) {
            double frame = milliseconds / 1000.0 / FrameSeconds;
            if (!double.IsFinite(frame) || frame < 0 || frame >= MidiPitch.Length || MidiPitch.Length == 0) {
                return float.NaN;
            }
            int left = (int)frame;
            int right = Math.Min(left + 1, MidiPitch.Length - 1);
            float value = MidiPitch[left];
            if (!float.IsFinite(value)) {
                return float.NaN;
            }
            double fraction = frame - left;
            if (fraction <= 1e-7 || left == right) {
                return value;
            }
            float next = MidiPitch[right];
            if (!float.IsFinite(next)) {
                return value;
            }
            return (float)(value + (next - value) * fraction);
        }
    }

    /// <summary>引擎的完整产物：帧轨迹 + 已切分好的音段 + 统计信息。</summary>
    public sealed record RmvpeRunResult(
        RmvpeFrameTrack Track,
        IReadOnlyList<F0Segment> Segments,
        double AudioDurationSeconds,
        double ElapsedSeconds,
        OctaveFixStats? OctaveFix = null);

    /// <summary>
    /// RMVPE 扒谱引擎：解码 → 分块跑 RMVPE 拿逐帧 f0/浊音 → <see cref="F0NoteSegmenter"/> 切音符。
    /// <para>
    /// 推理复用 <see cref="RmvpeTranscriber"/> 现成的分块管道
    /// （<c>RmvpeTranscriber.InferInChunks</c>：5 秒一块、两侧各 0.5 秒共享上下文、只保留块中心），
    /// 因此长音频不会整段塞进一次 ONNX 推理，内存和激活都是常数级；
    /// 相邻块之间的重叠区由该管道在拼接后统一处理，不会在块边界产生音高台阶。
    /// 本类不重复实现模型 IO，唯一需要的私有入口是单块推理 <c>InferChunk</c>（见
    /// <see cref="CreateChunkInference"/>，附原因说明）。
    /// </para>
    /// </summary>
    public sealed class RmvpeTranscribeEngine : IAssistantTranscriber {
        /// <summary>RMVPE 的帧移：HopLength(160) / SampleRate(16000) = 10 ms，与 Rmvpe.cs 一致。</summary>
        public const double FrameSeconds = 0.01;

        /// <summary>没有工程速度信息时的等价换算：120 BPM × 480 tick/beat = 960 tick/秒。</summary>
        const double DefaultTicksPerSecond = 960.0;

        /// <summary><c>UProject.resolution</c> 固定为 480。</summary>
        const int DefaultResolution = 480;

        /// <summary>分块进度占总进度的权重（剩下留给切分与收尾）。</summary>
        const double InferenceProgressWeight = 0.9;

        static readonly Lazy<bool> sessionProbe = new(ProbeSession, LazyThreadSafetyMode.ExecutionAndPublication);

        int resolution = DefaultResolution;
        Func<double, int> secondsToTick = DefaultSecondsToTick;

        public string Algorithm => "RMVPE";

        /// <summary>当前解析到的模型路径，用于错误提示。</summary>
        public string ModelPath {
            get {
                try {
                    return RmvpeTranscriber.GetModelPath();
                } catch (Exception) {
                    return "(无法解析 RMVPE 模型路径)";
                }
            }
        }

        /// <summary>模型文件存在，且能成功创建 ONNX session。</summary>
        public bool IsAvailable {
            get {
                try {
                    if (!RmvpeTranscriber.IsInstalled()) {
                        // 文件缺失不缓存：用户中途把模型装好后应立即变可用。
                        return false;
                    }
                    return sessionProbe.Value;
                } catch (Exception e) {
                    Log.Warning(e, "RMVPE 可用性检查失败");
                    return false;
                }
            }
        }

        /// <summary>
        /// 注入工程速度轴，让秒 → tick 用真实的 BPM / 拍号换算。
        /// <see cref="AssistantTranscribeService"/> 在调用前一定会注入；
        /// 只有脱离工程的预览（直接 new 出来调 <see cref="RunAsync"/>）才用 120 BPM 的等价换算。
        /// </summary>
        public void UseProject(UProject project) {
            ArgumentNullException.ThrowIfNull(project);
            resolution = project.resolution;
            var axis = project.timeAxis;
            secondsToTick = seconds => axis.MsPosToTickPos(seconds * 1000.0);
        }

        public async Task<AssistantTranscribeResult> RunAsync(AssistantTranscribeRequest request,
                IProgress<double>? progress, CancellationToken cancellationToken) {
            ArgumentNullException.ThrowIfNull(request);
            if (!IsAvailable) {
                return new AssistantTranscribeResult(
                    false, $"RMVPE 模型缺失：{ModelPath}", Array.Empty<AssistantTranscribedNote>());
            }
            RmvpeRunResult run;
            try {
                run = await RunDetailedAsync(request, progress, cancellationToken).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                throw;
            } catch (TranscribeAudioException e) {
                Log.Warning(e, "音频解码失败：{Path}", request.AudioPath);
                return new AssistantTranscribeResult(false, e.Message, Array.Empty<AssistantTranscribedNote>());
            } catch (Exception e) {
                Log.Error(e, "RMVPE 扒谱失败：{Path}", request.AudioPath);
                return new AssistantTranscribeResult(
                    false, $"RMVPE 推理失败：{e.Message}", Array.Empty<AssistantTranscribedNote>());
            }
            return BuildResult(run, request);
        }

        /// <summary>完整跑一遍并保留帧轨迹（写入音高曲线、调试都需要原始 f0）。</summary>
        public Task<RmvpeRunResult> RunDetailedAsync(AssistantTranscribeRequest request,
                IProgress<double>? progress, CancellationToken cancellationToken) {
            ArgumentNullException.ThrowIfNull(request);
            return Task.Factory.StartNew(
                () => RunCore(request, progress, cancellationToken),
                cancellationToken,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
        }

        /// <summary>音段 → 音符（含 OffsetSeconds 与网格量化）。Service 复用同一套换算。</summary>
        public static IReadOnlyList<AssistantTranscribedNote> MapSegmentsToNotes(
                IReadOnlyList<F0Segment> segments, double frameSeconds, AssistantTranscribeRequest request,
                Func<double, int> secondsToTick, int resolution) {
            var ticks = F0NoteSegmenter.ToTicks(segments, frameSeconds, request.OffsetSeconds, secondsToTick);
            ticks = request.Quantize
                ? F0NoteSegmenter.Quantize(ticks, GridTicks(resolution, request.QuantizeDivisor))
                : F0NoteSegmenter.Normalize(ticks);
            var notes = new List<AssistantTranscribedNote>(ticks.Count);
            foreach (var tick in ticks) {
                notes.Add(new AssistantTranscribedNote(
                    tick.Position,
                    tick.Duration,
                    Math.Clamp(tick.Tone, 0, 127),
                    Math.Round(Math.Clamp(tick.Confidence, 0, 1), 3)));
            }
            return notes;
        }

        /// <summary>1/16 → 480 * 4 / 16 = 120 tick。</summary>
        public static int GridTicks(int resolution, int quantizeDivisor) {
            if (resolution <= 0) {
                resolution = DefaultResolution;
            }
            if (quantizeDivisor <= 0) {
                quantizeDivisor = 4;
            }
            return Math.Max(1, (int)Math.Round(resolution * 4.0 / quantizeDivisor));
        }

        /// <summary>
        /// 逐帧置信度。RMVPE 的 <c>uv</c> 输出是布尔量，没有连续置信度，
        /// 所以这里用“该帧与 5 帧邻域中值音高的偏差”折算：
        /// 稳定在 0.6 半音以内 → 接近 1；八度跳变/毛刺 → 迅速跌到阈值以下。
        /// </summary>
        public static float[] BuildConfidence(float[] midiPitch, bool[] voicedFrames) {
            int frames = Math.Min(midiPitch.Length, voicedFrames.Length);
            var confidence = new float[frames];
            const int Radius = 2;               // 5 帧 ≈ 50 ms
            const double DeviationScale = 0.6;  // 0.6 半音偏差 → 0.5
            var buffer = new double[Radius * 2 + 1];
            for (int i = 0; i < frames; i++) {
                if (!voicedFrames[i] || !float.IsFinite(midiPitch[i])) {
                    continue;
                }
                int from = Math.Max(0, i - Radius);
                int to = Math.Min(frames, i + Radius + 1);
                int count = 0;
                for (int j = from; j < to; j++) {
                    if (voicedFrames[j] && float.IsFinite(midiPitch[j])) {
                        buffer[count++] = midiPitch[j];
                    }
                }
                if (count == 0) {
                    continue;
                }
                Array.Sort(buffer, 0, count);
                double median = buffer[(count - 1) / 2];
                double deviation = Math.Abs(midiPitch[i] - median);
                confidence[i] = (float)Math.Clamp(1.0 / (1.0 + deviation / DeviationScale), 0, 1);
            }
            return confidence;
        }

        /// <summary>把一次运行的结果整理成契约结果（含 OffsetSeconds 与量化）。</summary>
        public AssistantTranscribeResult BuildResult(RmvpeRunResult run, AssistantTranscribeRequest request) {
            var notes = MapSegmentsToNotes(run.Segments, run.Track.FrameSeconds, request, secondsToTick, resolution);
            string detail =
                $"模型：{ModelPath}\n" +
                $"音频：{run.AudioDurationSeconds:F2} 秒 / {run.Track.FrameCount} 帧（帧移 {run.Track.FrameSeconds * 1000:F0} ms）\n" +
                $"切分：{run.Segments.Count} 段 → {notes.Count} 个音符\n" +
                (run.OctaveFix != null ? $"八度纠错：{run.OctaveFix}\n" : string.Empty) +
                $"耗时：{run.ElapsedSeconds:F1} 秒";
            if (notes.Count == 0) {
                return new AssistantTranscribeResult(
                    false,
                    $"RMVPE 未检测到稳定音高（音频 {run.AudioDurationSeconds:F1} 秒）。"
                    + "音频可能是静音、纯噪声，或置信度阈值过高。",
                    notes,
                    detail);
            }
            return new AssistantTranscribeResult(
                true,
                $"RMVPE 识别出 {notes.Count} 个音符（{run.AudioDurationSeconds:F1} 秒音频）",
                notes,
                detail);
        }

        RmvpeRunResult RunCore(AssistantTranscribeRequest request, IProgress<double>? progress,
                CancellationToken cancellationToken) {
            var stopwatch = Stopwatch.StartNew();
            progress?.Report(0);
            var audio = AudioSamples.Load(request.AudioPath, cancellationToken);
            progress?.Report(0.03);
            cancellationToken.ThrowIfCancellationRequested();

            using var transcriber = new RmvpeTranscriber(cancellationToken);
            // 中断令牌触发时直接 Terminate ONNX 的 RunOptions，单块推理也能立刻退出。
            using var registration = cancellationToken.Register(transcriber.Interrupt);
            var inferChunk = CreateChunkInference(transcriber);

            bool[]? voicedFrames = null;
            float[] midiPitch;
            try {
                midiPitch = RmvpeTranscriber.InferInChunks(
                    audio.Mono,
                    1,
                    audio.SampleRate,
                    0,
                    audio.Mono.Length,
                    inferChunk,
                    cancellationToken,
                    (done, total) => progress?.Report(
                        total > 0 ? 0.03 + InferenceProgressWeight * done / total : 0.03),
                    frames => voicedFrames = frames);
            } catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested) {
                throw new OperationCanceledException(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (midiPitch.Length == 0) {
                throw new TranscribeAudioException("RMVPE 没有返回任何帧，音频可能太短或全部是静音。");
            }
            if (voicedFrames == null) {
                // 上游没回传浊音掩码时退化处理：有有限音高的帧算浊音。
                // （短缺口已被 InferInChunks 插值过，所以这种退化只会略微高估浊音占比。）
                Log.Warning("RMVPE 未回传浊音帧掩码，退化为按有限音高判定");
                voicedFrames = new bool[midiPitch.Length];
                for (int i = 0; i < midiPitch.Length; i++) {
                    voicedFrames[i] = float.IsFinite(midiPitch[i]);
                }
            }

            var confidence = BuildConfidence(midiPitch, voicedFrames);
            var f0 = new float[midiPitch.Length];
            for (int i = 0; i < f0.Length; i++) {
                if (!voicedFrames[i] || !float.IsFinite(midiPitch[i])) {
                    f0[i] = 0;
                    continue;
                }
                f0[i] = (float)(440.0 * Math.Pow(2.0, (midiPitch[i] - 69.0) / 12.0));
            }

            var options = new NoteSegmenterOptions {
                MinNoteMs = request.MinNoteMs,
                MinGapMs = request.MinGapMs,
                SplitSemitones = request.SplitSemitones,
            };
            var segments = F0NoteSegmenter.Segment(f0, confidence, FrameSeconds, options);
            // 相邻音符之间的八度误判修正：不改音符起止，只把明显锁错泛音层的音符挪回八度。
            OctaveFixStats? octaveFix = null;
            if (request.FixOctaveJumps && segments.Count > 1) {
                segments = OctaveJumpFixer.Fix(
                    segments, audio.Mono, audio.SampleRate, f0, FrameSeconds, out var fixStats);
                octaveFix = fixStats;
                Log.Information("RMVPE 八度纠错：{Stats}", fixStats);
            }
            progress?.Report(1);
            stopwatch.Stop();
            Log.Information(
                "RMVPE 扒谱完成：{Frames} 帧 / {Segments} 段，音频 {Duration:F2}s，耗时 {Elapsed:F2}s",
                midiPitch.Length, segments.Count, audio.DurationSeconds, stopwatch.Elapsed.TotalSeconds);
            return new RmvpeRunResult(
                new RmvpeFrameTrack(midiPitch, voicedFrames, FrameSeconds),
                segments,
                audio.DurationSeconds,
                stopwatch.Elapsed.TotalSeconds,
                octaveFix);
        }

        /// <summary>
        /// 单块推理入口。Rmvpe.cs 把 <c>InferChunk</c>（波形 → 逐帧 MIDI）留成 private，
        /// 而分块调度 <c>InferInChunks</c> 是 internal、只接受一个委托，
        /// 所以这里只借一个 private 方法引用，模型 IO / 输入输出名解析 / 数值截断
        /// 全部仍由 Rmvpe.cs 那一份实现负责，不另写一份 RMVPE 推理。
        /// 若上游把它改成可访问成员，把这里换成直接调用即可（Service 与切分算法不受影响）。
        /// </summary>
        static Func<float[], float[]> CreateChunkInference(RmvpeTranscriber transcriber) {
            var method = typeof(RmvpeTranscriber).GetMethod(
                "InferChunk",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(float[]) },
                null);
            if (method == null) {
                throw new InvalidOperationException(
                    "无法访问 RmvpeTranscriber.InferChunk：RMVPE 实现可能已变更。"
                    + "需要 Rmvpe.cs 提供一个 public 的逐块推理入口（输入 16 kHz 单声道 float[]，输出逐帧 MIDI）。");
            }
            return samples => {
                object? result;
                try {
                    result = method.Invoke(transcriber, new object[] { samples });
                } catch (TargetInvocationException e) when (e.InnerException != null) {
                    ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                    throw;
                }
                return (float[])result!;
            };
        }

        static int DefaultSecondsToTick(double seconds) =>
            (int)Math.Round(seconds * DefaultTicksPerSecond);

        static bool ProbeSession() {
            try {
                using var probe = new RmvpeTranscriber();
                return true;
            } catch (Exception e) {
                Log.Warning(e, "RMVPE 模型无法加载：{Path}", RmvpeTranscriber.GetModelPath());
                return false;
            }
        }
    }
}
