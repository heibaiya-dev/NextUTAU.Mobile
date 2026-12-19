using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FftFlat;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>Read project geometry on the editor thread; analyze bounded PCM snapshots on a worker.</summary>
    internal static class CompareAudioTool {
        internal const int SampleRate = 44100;
        const int HopMs = 100;
        const int OnsetBlockMs = 10;
        const double GateDb = -45;
        public const string Name = "compare_audio_timing";
        public static readonly AssistantToolSpec Spec = new(Name, AssistantToolCategory.Project, "对比伴奏与渲染人声",
            "在本地读取伴奏与合成人声的真实音频，缺少人声缓存时按需渲染，不用先播放。默认对比起点和频段；"
            + "对齐任务传 align=true，在 ±500ms 内寻找多处对应的带音高起音；也可传用户提供的同一入点在两轨的时间。只读，不直接移动。"
            + "用 get_project_info 找索引；只有 alignment.move_args 非空且用户要求修改时，才可调用 move_voice_part。",
            """
            {"type":"object","properties":{
              "accompaniment_part":{"type":"integer","minimum":0,"description":"伴奏或参考音频的工程片段索引（0 起算，type=audio）"},
              "vocal_part":{"type":"integer","minimum":0,"description":"人声的工程片段索引（0 起算，type=voice）"},
              "start_ms":{"type":"number","minimum":0,"description":"分析窗口起点（工程毫秒）"},
              "duration_ms":{"type":"integer","minimum":500,"maximum":12000,"description":"窗口长度；普通分析默认 4000ms，对齐默认 8000ms"},
              "align":{"type":"boolean","description":"true 时估计人声对齐量"},
              "accompaniment_anchor_ms":{"type":"number","minimum":0,"description":"用户明确给定的伴奏参考入点（工程毫秒）；与 vocal_anchor_ms 同时传，不可把两路首次出声当作对应点"},
              "vocal_anchor_ms":{"type":"number","minimum":0,"description":"同一事件在人声上的入点（工程毫秒）"}
            },"required":["accompaniment_part","vocal_part"],"additionalProperties":false}
            """);

        // These buffers are published by the wave loader and MixPlanner, then never modified.
        internal readonly record struct Source(float[] Samples, int Length, int Channels, double PositionMs,
            int FirstFrame, int FrameCount, int FadeIn = 0, int FadeOut = 0);
        internal readonly record struct EnvelopeFrame(double rms_dbfs, double peak_dbfs, int[]? band_energy_percent);
        internal sealed record SignalSummary(double? first_active_ms, EnvelopeFrame[] frames);

        public static Func<CancellationToken, AssistantToolResult> Prepare(AssistantContext context, JsonElement args) {
            var project = DocManager.Inst.Project;
            if (project == null || !ReferenceEquals(project, context.Project)) throw new AssistantToolException("工程已切换，无法分析旧工程。");
            return Prepare(project, args);
        }

        internal static Func<CancellationToken, AssistantToolResult> Prepare(UProject project, JsonElement args) {
            T Read<T>(string key, string type) where T : UPart {
                if (!args.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var index)
                    || (uint)index >= (uint)project.parts.Count || project.parts[index] is not T part)
                    throw new AssistantToolException($"{key} 必须是在工程概况中对应「{type}」的片段索引（从 0 起）。");
                return part;
            }
            var accompaniment = Read<UWavePart>("accompaniment_part", "伴奏音频");
            var vocal = Read<UVoicePart>("vocal_part", "人声");
            var axis = project.timeAxis.Clone();
            double backingStart = axis.TickPosToMsPos(accompaniment.position);
            var wave = CaptureWave(accompaniment, project, backingStart);
            double backingEnd = BackingEnd(wave);
            int vocalPosition = vocal.position, vocalEnd = vocal.End, vocalTrack = vocal.trackNo;
            var neighbors = project.parts.Where(p => p.trackNo == vocalTrack && p != vocal)
                .Select(p => (p.position, p.End)).ToArray();
            int[] tempoChanges = project.tempos.Skip(1).Select(tempo => tempo.position).ToArray();
            int partIndex = project.parts.IndexOf(vocal);
            double? backingCue = ToolArgs.GetDoubleOrNull(args, "accompaniment_anchor_ms");
            double? vocalCue = ToolArgs.GetDoubleOrNull(args, "vocal_anchor_ms");
            if (backingCue.HasValue != vocalCue.HasValue)
                throw new AssistantToolException("两个入点须同时提供，且对应同一个音乐事件。");
            if (backingCue is double bCue && vocalCue is double vCue) {
                if (!double.IsFinite(bCue) || !double.IsFinite(vCue) || bCue < Math.Max(0, backingStart) || bCue >= backingEnd
                    || vCue < Math.Max(0, axis.TickPosToMsPos(vocalPosition)) || vCue >= axis.TickPosToMsPos(vocalEnd))
                    throw new AssistantToolException("入点须是所在片段内的非负工程时间（毫秒）。");
                var manual = VocalAlignment.Propose(axis, partIndex, vocalPosition, vocalEnd, neighbors, tempoChanges,
                    Round(bCue - vCue), vCue, "user_anchors");
                return token => {
                    token.ThrowIfCancellationRequested();
                    return AssistantToolResult.Success("已按用户指定的两个入点计算对齐位置；未修改工程。", JsonSerializer.Serialize(new {
                        alignment = manual, accompaniment_anchor_ms = bCue, vocal_anchor_ms = vCue,
                    }, ProjectToolSupport.JsonOptions));
                };
            }
            bool align = ToolArgs.GetBool(args, "align", false);
            RenderPhrase[] allPhrases;
            lock (vocal) {
                if (!vocal.PhonemesUpToDate || vocal.phraseAppliedGeneration < vocal.phraseGeneration)
                    throw new AssistantToolException("当前人声音素或短句仍在计算，请稍等后重试，不需要播放。");
                allPhrases = vocal.GetRenderRequest().phrases;
            }
            int duration = ToolArgs.RequireIntRange(ToolArgs.GetIntOrNull(args, "duration_ms") ?? (align ? 8000 : 4000), 500, 12000, "分析时长 duration_ms");
            double? firstOverlap = allPhrases.Where(p => p.Layout.StartMs < backingEnd && p.Layout.EndMs > backingStart)
                .Select(p => (double?)p.Layout.StartMs).Min();
            double start = ToolArgs.GetDoubleOrNull(args, "start_ms") ?? Math.Max(0, Math.Max(backingStart,
                (firstOverlap ?? backingStart) - Math.Min(1000, duration / 3d)));
            if (!double.IsFinite(start) || start < 0 || start > Math.Max(project.timeAxis.TickPosToMsPos(accompaniment.End), project.timeAxis.TickPosToMsPos(vocal.End)))
                throw new AssistantToolException("分析起点须在所选片段的时间范围内（工程毫秒数）。");
            double end = start + duration;
            if (start >= backingEnd || end <= backingStart)
                throw new AssistantToolException("分析窗口没有覆盖伴奏；请调整起点或时长。");
            var phrases = allPhrases.Where(p => p.Layout.StartMs < end && p.Layout.EndMs > start).ToArray();
            if (phrases.Length == 0) throw new AssistantToolException("窗口内没有可分析的人声短句。请选择含有人声的时间段，检查音源与音素是否就绪。");
            var copies = new List<Source>();
            var missing = new List<RenderPhrase>();
            foreach (var phrase in phrases) {
                if (phrase.renderer is SineRenderer) throw new AssistantToolException("该片段使用正弦预览，不是渲染人声。请先为人声轨分配可用音源。");
                if (ReadCached(vocal, phrase) is Source cached) copies.Add(cached);
                else missing.Add(phrase);
            }
            if (missing.Count > 24) throw new AssistantToolException("本次窗口需要渲染的短句过多，请缩短分析时长。");
            return token => {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var renderCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
                var progress = new Render.Progress(Math.Max(1, missing.Sum(phrase => phrase.phones.Length)));
                var sources = new List<Source>(copies);
                int rendered = 0;
                foreach (var phrase in missing) {
                    token.ThrowIfCancellationRequested();
                    if (ReadCached(vocal, phrase) is Source cached) {
                        sources.Add(cached);
                        continue;
                    }
                    try {
                        var result = phrase.renderer.Render(phrase, progress, vocalTrack, renderCancellation, false).GetAwaiter().GetResult();
                        if (result.samples is not { Length: > 0 } samples)
                            return AssistantToolResult.Failure("当前渲染器没有返回人声音频，请检查音源和渲染设置。");
                        sources.Add(new(samples, samples.Length, 1, phrase.Layout.StartMs, 0, samples.Length));
                        rendered++;
                    } catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested) {
                        return AssistantToolResult.Failure("两分钟内未渲染完所选窗口，请缩短分析时长。");
                    } catch (Exception ex) when (ex is not OperationCanceledException) {
                        return AssistantToolResult.Failure("人声渲染失败：" + ex.Message, ex.ToString());
                    }
                }
                var backingSignal = Analyze(new[] { wave }, start, duration, token);
                var voiceSignal = Analyze(sources, start, duration, token);
                double? entryDifference = backingSignal.first_active_ms is double b && voiceSignal.first_active_ms is double v
                    && b > Round(start) && v > Round(start) ? Round(v - b) : null;
                var match = align ? VocalAlignment.Find(wave, sources, start, duration, token) : null;
                var alignment = match is { } m ? VocalAlignment.Propose(axis, partIndex, vocalPosition, vocalEnd, neighbors, tempoChanges,
                    m.ShiftMs, m.VocalAnchorMs, "matched_pitched_attacks", m.Matches) : null;
                string summary = !align ? "已对比伴奏与合成人声。两路首次出声的时间差不是对齐量。"
                    : match == null ? "未找到可靠的对应起音；不会猜测对齐量。"
                    : $"已匹配 {match.Matches} 处起音，建议人声相对移动 {match.ShiftMs:+0;-0;0} 毫秒。未修改工程。";
                return AssistantToolResult.Success(summary,
                    JsonSerializer.Serialize(new {
                        start_ms = start, duration_ms = duration, envelope_step_ms = HopMs, onset_resolution_ms = OnsetBlockMs,
                        threshold_dbfs = GateDb, sustained_ms = 30,
                        freq_bands_hz = new[] { "0–250", "250–1000", "1000–4000", "4000–22050" },
                        measured_entry_difference_ms = entryDifference, rendered_on_demand = rendered,
                        alignment, alignment_status = !align ? "not_requested" : match == null ? "no_reliable_match" : alignment!.status,
                        frame_columns = new[] { "rms_dbfs", "peak_dbfs", "band_energy_percent" },
                        accompaniment = Encode(backingSignal), vocal = Encode(voiceSignal),
                        limitations = "波形与频段数据均在轨道混音 FX 前。首次出声的时间差不能用于对齐。对齐证据不足时，请使用含同一旋律的参考音频，或提供两个对应入点。",
                    }, ProjectToolSupport.JsonOptions));
            };
        }

        static Source? ReadCached(UVoicePart vocal, RenderPhrase phrase) =>
            PlaybackManager.Inst.MixPlanner.TryGetPhrasePcm(vocal, phrase.hash, out var pcm)
                && pcm.channels is 1 or 2 && pcm.pcm.Length > 0
                ? new(pcm.pcm.Buffer, pcm.pcm.Length, pcm.channels, phrase.Layout.StartMs, 0, pcm.pcm.Length / pcm.channels)
                : null;

        static object Encode(SignalSummary summary) => new {
            summary.first_active_ms,
            frames = summary.frames.Select(frame => new object?[] { frame.rms_dbfs, frame.peak_dbfs, frame.band_energy_percent }).ToArray(),
        };

        static double BackingEnd(Source wave) => wave.PositionMs + wave.FrameCount * 1000d / SampleRate;
        static Source CaptureWave(UWavePart wave, UProject project, double start) {
            var samples = wave.Samples;
            if (samples == null || samples.Length == 0 || wave.sampleRate != SampleRate || wave.channels is < 1 or > 2)
                throw new AssistantToolException("伴奏采样未就绪或不是可分析的单/双声道。请等待波形加载并检查音频是否存在。");
            int full = samples.Length / wave.channels;
            int skip = Math.Clamp(ToSamples(wave.GetSkipMs(project)), 0, full);
            int trim = Math.Clamp(ToSamples(wave.GetTrimMs(project)), 0, full - skip);
            return new Source(samples, samples.Length, wave.channels, start, skip, full - skip - trim,
                Math.Max(0, ToSamples(project.timeAxis.MsBetweenTickPos(wave.position, wave.position + wave.fadein))),
                Math.Max(0, ToSamples(project.timeAxis.MsBetweenTickPos(wave.End - wave.fadeout, wave.End))));
        }
        static int ToSamples(double ms) => (int)Math.Clamp(ms * SampleRate / 1000, int.MinValue, int.MaxValue);
        static double Round(double value) => Math.Round(value, 1);
        static double Db(double meanSquare) => Round(10 * Math.Log10(Math.Max(meanSquare, 1e-12)));

        internal static (float[] Left, float[] Right) ReadTimeline(IReadOnlyList<Source> sources, double start, int duration, CancellationToken token) {
            // Keep stereo channels separate so an out-of-phase backing is not mistaken for silence.
            int samples = ToSamples(duration);
            float[] left = new float[samples], right = new float[samples];
            foreach (var source in sources) {
                token.ThrowIfCancellationRequested();
                if (source.PositionMs >= start + duration || source.PositionMs + source.FrameCount * 1000d / SampleRate <= start) continue;
                int offset = ToSamples(source.PositionMs - start);
                int first = Math.Max(0, -offset), last = Math.Min(source.FrameCount, samples - offset);
                for (int i = first; i < last; i++) {
                    if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                    int index = (source.FirstFrame + i) * source.Channels;
                    if (index + source.Channels > source.Length) break;
                    float gain = source.FadeIn > 0 ? Math.Min(1, (float)i / source.FadeIn) : 1;
                    if (source.FadeOut > 0) gain *= Math.Min(1, (float)(source.FrameCount - i - 1) / source.FadeOut);
                    float l = source.Samples[index], r = source.Samples[index + (source.Channels > 1 ? 1 : 0)];
                    if (float.IsFinite(l)) left[offset + i] += gain * l;
                    if (float.IsFinite(r)) right[offset + i] += gain * r;
                }
            }
            return (left, right);
        }

        internal static SignalSummary Analyze(IReadOnlyList<Source> sources, double start, int duration, CancellationToken token) {
            var (left, right) = ReadTimeline(sources, start, duration, token);
            int samples = left.Length;
            int gateSize = ToSamples(OnsetBlockMs), hopSize = ToSamples(HopMs);
            double? onset = null;
            int run = 0, fftSize = 2048;
            var fft = new RealFourierTransform(fftSize);
            var buffer = new double[fftSize + 2];
            var hann = Enumerable.Range(0, fftSize).Select(i => .5 - .5 * Math.Cos(Math.Tau * i / (fftSize - 1))).ToArray();
            var frames = new List<EnvelopeFrame>();
            var channels = new[] { left, right };
            for (int offset = 0; offset < samples; offset += hopSize) {
                token.ThrowIfCancellationRequested();
                double total = 0, peak = 0;
                int count = Math.Min(hopSize, samples - offset);
                for (int j = 0; j < count; j += gateSize) {
                    double power = 0;
                    int length = Math.Min(gateSize, count - j);
                    for (int k = offset + j; k < offset + j + length; k++) {
                        double l = left[k], r = right[k];
                        power += (l * l + r * r) * .5;
                        peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
                    }
                    total += power;
                    run = length == gateSize && power / length >= Math.Pow(10, GateDb / 10) ? run + 1 : 0;
                    if (onset == null && run == 3) onset = Round(start + (offset + j) * 1000d / SampleRate - (run - 1) * OnsetBlockMs);
                }
                var bands = new double[4];
                if (total > 1e-10) {
                    for (int j = 0; j < count; j += fftSize) {
                        foreach (float[] channel in channels) {
                            for (int k = 0; k < fftSize; k++) buffer[k] = j + k < count ? channel[offset + j + k] * hann[k] : 0;
                            var bins = fft.Forward(buffer);
                            for (int k = 1; k < bins.Length; k++) {
                                double hz = (double)k * SampleRate / fftSize;
                                double mag = bins[k].Magnitude;
                                bands[hz < 250 ? 0 : hz < 1000 ? 1 : hz < 4000 ? 2 : 3] += mag * mag;
                            }
                        }
                    }
                }
                double sum = bands.Sum();
                frames.Add(new(Db(total / count), Db(peak * peak), sum > 1e-9 ? bands.Select(b => (int)Math.Round(b * 100 / sum)).ToArray() : null));
            }
            return new(onset, frames.ToArray());
        }
    }
}
