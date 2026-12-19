using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>
    /// 扒谱的应用层：跑引擎，然后把结果作为一条完整的 undo 记录写进工程。
    /// <para>
    /// <b>线程</b>：<see cref="RunAndApplyAsync"/> 必须在 UI 线程调用（也就是 UI 的
    /// <c>SynchronizationContext</c> 上 await）。原因有两个：
    /// 解码与 ONNX 推理虽然都在线程池上跑，但最终要下发 <see cref="UCommand"/>，
    /// 而 <see cref="DocManager.ExecuteCmd"/> 要求主线程（否则命令会被 Post 回 UI 线程执行）；
    /// 并且 undo 组只对“开组的那个线程”有效，在后台线程开组会让所有命令在 UI 线程上
    /// 找不到活动 undo 组而被丢弃。工具层（<c>AssistantToolRegistry</c>）的 Invoke 本身
    /// 就是 UI 线程回调，直接调用即可。
    /// </para>
    /// </summary>
    public sealed class AssistantTranscribeService {
        /// <summary>给工具层 / UI 共用的门面。</summary>
        public static AssistantTranscribeService Shared { get; } = new AssistantTranscribeService();

        const string DefaultLyricFallback = "a";

        /// <summary>只跑引擎，不动工程（可用来预览音符数量）。</summary>
        public async Task<AssistantTranscribeResult> TranscribeAsync(AssistantTranscribeRequest request,
                UProject project, IProgress<double>? progress, CancellationToken cancellationToken) {
            var (result, _) = await TranscribeCoreAsync(request, project, progress, cancellationToken);
            return result;
        }

        /// <summary>
        /// 跑引擎并写入工程：一个 undo 组里完成“新建轨（或片段）+ 批量加音”，
        /// 任何一步抛异常都会整体回滚，不留下半条轨道。
        /// </summary>
        public async Task<AssistantTranscribeResult> RunAndApplyAsync(AssistantTranscribeRequest request,
                UProject project, UVoicePart? selectedPart, IProgress<double>? progress,
                CancellationToken cancellationToken) {
            var (result, run) = await TranscribeCoreAsync(request, project, progress, cancellationToken);
            if (!result.Ok || result.Notes.Count == 0) {
                return result;
            }
            return Apply(request, run, result, project, selectedPart);
        }

        /// <summary>把已经算好的音符写进工程（UI 线程）。没有帧轨迹时跳过音高曲线。</summary>
        public AssistantTranscribeResult Apply(AssistantTranscribeRequest request,
                AssistantTranscribeResult transcribed, UProject project, UVoicePart? selectedPart) {
            return Apply(request, null, transcribed, project, selectedPart);
        }

        /// <summary>
        /// 写入工程。<paramref name="run"/> 用来画音高曲线（可空）。
        /// 结果里的 <see cref="AssistantTranscribedNote.Position"/> 是“相对目标片段起点”的 tick。
        /// </summary>
        public AssistantTranscribeResult Apply(AssistantTranscribeRequest request, RmvpeRunResult? run,
                AssistantTranscribeResult transcribed, UProject project, UVoicePart? selectedPart) {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(transcribed);
            ArgumentNullException.ThrowIfNull(project);
            if (!transcribed.Ok || transcribed.Notes.Count == 0) {
                return transcribed;
            }
            var doc = DocManager.Inst;
            if (!ReferenceEquals(project, doc.Project)) {
                return new AssistantTranscribeResult(
                    false, "要写入的工程不是当前打开的工程，已取消写入。", transcribed.Notes);
            }

            string lyric = string.IsNullOrWhiteSpace(request.DefaultLyric)
                ? DefaultLyricFallback
                : request.DefaultLyric;
            var notes = transcribed.Notes;
            int endTick = 0;
            foreach (var note in notes) {
                endTick = Math.Max(endTick, note.Position + note.Duration);
            }

            // 目标位置：按 request.Target 决定新建轨道 / 新片段 / 追加到选中片段。
            UTrack? newTrack = null;
            UVoicePart targetPart;
            bool addPart;
            string placement;
            bool fallbackToNewTrack = request.Target != TranscribeTarget.NewTrack && selectedPart == null;
            switch (request.Target) {
                case TranscribeTarget.SelectedTrack when selectedPart != null: {
                    targetPart = selectedPart;
                    addPart = false;
                    if (targetPart.position != 0) {
                        // 追加的音符位置相对片段起点，向前推到非负，保持单调不重叠。
                        notes = ShiftNotes(notes, targetPart.position);
                    }
                    // 追加到已有片段时不做避让（避让会改变用户已经排好的语义），
                    // 但必须在 Summary 里如实报出重叠数量，让用户自己决定要不要挪。
                    int overlaps = CountOverlaps(targetPart, notes);
                    placement = overlaps > 0
                        ? $"已追加 {notes.Count} 个音符到片段“{selectedPart.name}”，其中 {overlaps} 个与原有音符时间重叠"
                        : $"已追加 {notes.Count} 个音符到片段“{selectedPart.name}”";
                    break;
                }
                case TranscribeTarget.NewPartOnSelectedTrack when selectedPart != null:
                    targetPart = new UVoicePart {
                        position = 0,
                        trackNo = selectedPart.trackNo,
                        Duration = Math.Max(1, endTick),
                    };
                    addPart = true;
                    placement = "已在选中轨道新建片段";
                    break;
                default:
                    newTrack = new UTrack(project) {
                        TrackNo = project.tracks.Count,
                        TrackName = TrackNameOf(request.AudioPath),
                    };
                    targetPart = new UVoicePart {
                        position = 0,
                        trackNo = newTrack.TrackNo,
                        Duration = Math.Max(1, endTick),
                    };
                    addPart = true;
                    placement = $"已新建轨道“{newTrack.TrackName}”";
                    break;
            }

            var createdNotes = new List<UNote>(notes.Count);
            // NameKey 走 ThemeManager 的“未命中直接返回 key”回退，因此这里直接写中文。
            doc.StartUndoGroup("转录音频", deferValidate: true);
            try {
                if (newTrack != null) {
                    doc.ExecuteCmd(new AddTrackCommand(project, newTrack));
                }
                if (addPart) {
                    doc.ExecuteCmd(new AddPartCommand(project, targetPart));
                }
                foreach (var note in notes) {
                    var created = project.CreateNote(
                        Math.Clamp(note.Tone, 0, 127),
                        Math.Max(0, note.Position),
                        Math.Max(1, note.Duration));
                    created.lyric = lyric;
                    createdNotes.Add(created);
                }
                doc.ExecuteCmd(new AddNoteCommand(targetPart, createdNotes));
                if (request.PitchCurveAmount > 0 && (run?.Track ?? transcribed.PitchTrack) is { } pitch) {
                    ApplyPitchCurve(request, pitch, project, targetPart, createdNotes);
                }
                doc.EndUndoGroup();
            } catch (Exception e) {
                Log.Error(e, "转录结果写入工程失败，回滚 undo 组");
                doc.RollBackUndoGroup();
                doc.EndUndoGroup();
                return new AssistantTranscribeResult(
                    false, $"写入工程失败，已回滚：{e.Message}", transcribed.Notes, e.ToString());
            }
            string summary = fallbackToNewTrack
                ? $"{transcribed.Summary}，没有选中片段，{placement}"
                : $"{transcribed.Summary}，{placement}";
            Log.Information("转录写入完成：{Notes} 个音符，{Placement}", createdNotes.Count, placement);
            return new AssistantTranscribeResult(true, summary, transcribed.Notes, transcribed.Detail);
        }

        async Task<(AssistantTranscribeResult Result, RmvpeRunResult? Run)> TranscribeCoreAsync(
                AssistantTranscribeRequest request, UProject project, IProgress<double>? progress,
                CancellationToken cancellationToken) {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(project);
            var empty = Array.Empty<AssistantTranscribedNote>();
            var engine = new RmvpeTranscribeEngine();
            if (!engine.IsAvailable) {
                return (new AssistantTranscribeResult(
                    false, $"RMVPE 模型缺失：{engine.ModelPath}", empty), null);
            }
            // 用工程真实的速度轴换算 tick；引擎自己不会猜 BPM。
            engine.UseProject(project);
            RmvpeRunResult run;
            try {
                run = await engine.RunDetailedAsync(request, progress, cancellationToken);
            } catch (OperationCanceledException) {
                throw;
            } catch (TranscribeAudioException e) {
                Log.Warning(e, "音频解码失败：{Path}", request.AudioPath);
                return (new AssistantTranscribeResult(false, e.Message, empty), null);
            } catch (Exception e) {
                Log.Error(e, "RMVPE 扒谱失败：{Path}", request.AudioPath);
                return (new AssistantTranscribeResult(false, $"RMVPE 推理失败：{e.Message}", empty), null);
            }
            return (engine.BuildResult(run, request) with { PitchTrack = request.PitchCurveAmount > 0 ? run.Track : null }, run);
        }

        /// <summary>
        /// 统计新音符里有多少个与片段已有音符在时间上重叠（用于 Summary 如实回报）。
        /// 已有音符来自 <see cref="UVoicePart.notes"/>（SortedSet，按 position 有序），
        /// 新音符也是升序，所以用一个游标线性扫过去即可。
        /// </summary>
        static int CountOverlaps(UVoicePart part, IReadOnlyList<AssistantTranscribedNote> notes) {
            if (part.notes.Count == 0 || notes.Count == 0) {
                return 0;
            }
            var existing = new List<UNote>(part.notes);
            int overlaps = 0;
            int cursor = 0;
            foreach (var note in notes) {
                int end = note.Position + note.Duration;
                while (cursor < existing.Count && existing[cursor].End <= note.Position) {
                    cursor++;
                }
                for (int i = cursor; i < existing.Count && existing[i].position < end; i++) {
                    if (existing[i].End > note.Position) {
                        overlaps++;
                        break;
                    }
                }
            }
            return overlaps;
        }

        /// <summary>把音符整体左移 <paramref name="shiftTick"/>，并重新保证非负、单调。</summary>
        static IReadOnlyList<AssistantTranscribedNote> ShiftNotes(
                IReadOnlyList<AssistantTranscribedNote> notes, int shiftTick) {
            var shifted = new List<TickSegment>(notes.Count);
            foreach (var note in notes) {
                shifted.Add(new TickSegment(
                    Math.Max(0, note.Position - shiftTick), note.Duration, note.Tone, note.Confidence));
            }
            var normalized = F0NoteSegmenter.Normalize(shifted);
            var result = new List<AssistantTranscribedNote>(normalized.Count);
            foreach (var tick in normalized) {
                result.Add(new AssistantTranscribedNote(
                    tick.Position, tick.Duration, tick.Tone, tick.Confidence));
            }
            return result;
        }

        static string TrackNameOf(string audioPath) {
            if (string.IsNullOrWhiteSpace(audioPath)) {
                return "Transcribed";
            }
            string name;
            try {
                name = Path.GetFileNameWithoutExtension(audioPath);
            } catch (ArgumentException) {
                name = string.Empty;
            }
            return string.IsNullOrWhiteSpace(name) ? "Transcribed" : name;
        }

        /// <summary>
        /// 把检出 f0 描到 pitd 曲线上（<see cref="AssistantTranscribeRequest.PitchCurveAmount"/> &gt; 0 时）。
        /// 数值是“相对音符基线的音分偏差”，与 Rmvpe.cs 的 ApplyToPart 同一套语义；
        /// 音符两端钉回 0，避免曲线跨休止处被插值拉过去。
        /// </summary>
        static void ApplyPitchCurve(AssistantTranscribeRequest request, RmvpeFrameTrack track,
                UProject project, UVoicePart part, IReadOnlyList<UNote> notes) {
            if (!project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) return;
            double amount = Math.Clamp(request.PitchCurveAmount, 0, 1);
            double offsetMs = request.OffsetSeconds * 1000;
            var existing = part.curves.FirstOrDefault(curve => curve.abbr == Format.Ustx.PITD);
            var curve = existing?.Clone() ?? new UCurve(descriptor);
            int written = 0;
            int baseline = OpenUtau.Core.Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, project.tracks[part.trackNo], descriptor.abbr);
            foreach (var note in notes) {
                // Do not overwrite pitch on existing notes if the user appends overlapping notes.
                if (part.notes.Any(other => !ReferenceEquals(other, note) && other.position < note.End && other.End > note.position)) continue;
                int from = (note.position + UCurve.interval - 1) / UCurve.interval * UCurve.interval;
                int to = (note.End - 1) / UCurve.interval * UCurve.interval;
                var traced = new List<(int Tick, int Value)>();
                for (int tick = from; tick <= to; tick += UCurve.interval) {
                    double ms = project.timeAxis.TickPosToMsPos(part.position + tick) - offsetMs;
                    double delta = StablePitchDeviation(track, ms, note.AdjustedTone);
                    if (double.IsFinite(delta)) traced.Add((tick, (int)Math.Round(Math.Clamp(delta * amount, descriptor.min, descriptor.max))));
                }
                if (traced.Count == 0) continue;
                int previousX = from - UCurve.interval, previousY = baseline;
                // An unvoiced gap must not draw a slope between two voiced frames.
                var traces = traced.ToDictionary(point => point.Tick, point => point.Value);
                for (int tick = from; tick <= to; tick += UCurve.interval) {
                    int y = traces.GetValueOrDefault(tick, baseline);
                    curve.Set(tick, y, previousX, previousY);
                    previousX = tick; previousY = y;
                }
                curve.Set(to + UCurve.interval, existing?.Sample(to + UCurve.interval, baseline) ?? baseline, to, previousY);
                written += traced.Count;
            }
            if (written == 0) return;
            DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(project, part, descriptor.abbr,
                existing?.xs.ToArray()!, existing?.ys.ToArray()!, curve.xs.ToArray(), curve.ys.ToArray()));
        }

        internal static double StablePitchDeviation(RmvpeFrameTrack track, double audioMs, double noteTone) {
            if (!double.IsFinite(audioMs) || audioMs < 0 || track.FrameSeconds <= 0) return double.NaN;
            double position = audioMs / (1000 * track.FrameSeconds);
            if (position >= track.FrameCount) return double.NaN;
            int center = (int)Math.Round(position);
            double Read(int i) => i >= 0 && i < track.FrameCount && i < track.VoicedFrames.Length && track.VoicedFrames[i]
                ? (track.MidiPitch[i] - noteTone) * 100d : double.NaN;
            double middle = Read(center);
            if (!double.IsFinite(middle) || Math.Abs(middle) > 350) return double.NaN;
            double left = Read(center - 1), right = Read(center + 1);
            if (!double.IsFinite(left) || !double.IsFinite(right) || Math.Abs(left) > 350 || Math.Abs(right) > 350) return middle;
            return Math.Max(Math.Min(left, middle), Math.Min(Math.Max(left, middle), right));
        }
    }
}
