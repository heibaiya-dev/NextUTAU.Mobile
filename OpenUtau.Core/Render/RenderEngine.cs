using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Classic;
using Serilog;

namespace OpenUtau.Core.Render {
    public class Progress {
        readonly int total;
        int completed = 0;

        // Coalesced dispatch: at most one UI post is in flight; pings that
        // arrive while it is running only update the pending values.
        Task pending = null;
        double pendingProgress;
        string pendingInfo = string.Empty;

        internal bool DispatchInFlight => pending != null && !pending.IsCompleted;

        public Progress(int total) {
            this.total = total;
        }

        public void Complete(int n, string info) {
            Interlocked.Add(ref completed, n);
            Notify(total <= 0 ? 0 : completed * 100.0 / total, info);
        }

        public void Clear() {
            Notify(0, string.Empty);
        }

        private void Notify(double progress, string info) {
            lock (this) {
                pendingProgress = progress;
                pendingInfo = info;
                if (pending == null || pending.IsCompleted) {
                    StartPending();
                }
            }
        }

        // Under lock.
        private void StartPending() {
            pending = new Task(Dispatch);
            // MainScheduler is null only in test hosts without a UI thread.
            pending.Start(DocManager.Inst.MainScheduler ?? TaskScheduler.Default);
        }

        private void Dispatch() {
            double progress;
            string info;
            lock (this) {
                progress = pendingProgress;
                info = pendingInfo;
            }
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(progress, info));
            lock (this) {
                // A newer update piled up while dispatching: this task's work is
                // done, hand the slot to a follow-up. The restart decision lives
                // here — inside the task — so no update can be lost in the
                // window between task completion and the next notify.
                if (progress != pendingProgress || info != pendingInfo) {
                    StartPending();
                }
            }
        }
    }

    class RenderPartRequest {
        public UVoicePart part;
        public long timestamp;
        public int trackNo;
        public RenderPhrase[] phrases;
        /// <summary>复用乐句快照的布局，保留原来按整个分片起止范围筛选的规则。</summary>
        public bool Intersects(double startMs, double endMs) {
            bool afterStart = false, beforeEnd = double.IsPositiveInfinity(endMs);
            foreach (var phrase in phrases) {
                afterStart |= phrase.Layout.EndMs > startMs;
                beforeEnd |= phrase.Layout.StartMs < endMs;
                if (afterStart && beforeEnd) return true;
            }
            return false;
        }
        // Phrases finished in the current render pass. The request is freshly created
        // per pass, so plain per-pass state is safe.
        public int completedPhrases = 0;
    }

    class RenderEngine {
        readonly UProject project;
        readonly int startTick;
        readonly int endTick;
        readonly int trackNo;
        readonly UVoicePart focusPart;
        readonly int focusTick;

        static readonly CrossSynthCache XsyBlendCache = new(32L * 1024 * 1024);
        static readonly AsyncLocal<bool> editorRender = new();

        /// <summary>播放和取暖补渲染按乐句轮流使用原生资源，不叠加两组满额线程。导出走独立路径。</summary>
        private readonly struct PhraseLease : IDisposable {
            private static readonly SemaphoreSlim lane = new(1, 1);
            private readonly bool acquired;

            private PhraseLease(bool acquired) => this.acquired = acquired;

            internal static async ValueTask<PhraseLease> EnterAsync(CancellationToken token) {
                if (!editorRender.Value) return default;
                await lane.WaitAsync(token).ConfigureAwait(false);
                return new(true);
            }

            public void Dispose() {
                if (acquired) lane.Release();
            }
        }

        /// <summary>跟踪播放快照的写入任务，供整工程补渲染在同一通道上接续。</summary>
        internal Task Rendering { get; private set; } = Task.CompletedTask;

        /// <summary>只给编辑器的播放和预渲染临时提速。与 DiffSinger 共用温控上限，不覆盖用户的导出线程数。</summary>
        internal static int RenderThreads => editorRender.Value && DiffSinger.PerformanceProfile.FullProjectBoost
            ? DiffSinger.PerformanceProfile.CurrentBudget.Level == 4 ? Math.Max(1, Environment.ProcessorCount - 1) : 1
            : Math.Max(1, Preferences.Default.NumRenderThreads);

        public RenderEngine(
            UProject project,
            int startTick = 0,
            int endTick = -1,
            int trackNo = -1,
            UVoicePart focusPart = null,
            int focusTick = -1) {
            this.project = project;
            this.startTick = startTick;
            this.endTick = endTick;
            this.trackNo = trackNo;
            this.focusPart = focusPart;
            this.focusTick = focusTick;
        }

        /// <summary>切换渲染任务并请求旧任务取消，取消源由仍在运行的渲染器持有。</summary>
        internal static CancellationTokenSource ReplaceRenderCancellation(ref CancellationTokenSource cancellation) {
            var next = new CancellationTokenSource();
            // 旧任务及其渲染器仍可能读取 Token，等它们释放引用后由 GC 回收取消源。
            Interlocked.Exchange(ref cancellation, next)?.Cancel();
            return next;
        }

        // for playback or export
        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait = false, bool applyMixFx = true, PlaybackMeters meters = null, PlaybackMixer mixer = null, bool applyMaster = true, MixPlanner planner = null) {
            return RenderMixdown(uiScheduler, ReplaceRenderCancellation(ref cancellation), wait, applyMixFx, meters, mixer, applyMaster, planner);
        }

        // for playback or export -- explicit MixFx control (export dialog passes false to keep dry stems)
        /// <summary>播放在投递后台任务前取得渲染通道，迟到的准备任务不能取消后来打开的工程。</summary>
        internal Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, CancellationTokenSource newCancellation, bool wait, bool applyMixFx, PlaybackMeters meters, PlaybackMixer mixer, bool applyMaster, MixPlanner planner) {
            newCancellation.Token.ThrowIfCancellationRequested();
            planner ??= new MixPlanner();
            mixer ??= new PlaybackMixer(project, applyMixFx);
            double startMs = project.timeAxis.TickPosToMsPos(startTick);
            double endMs = endTick == -1 ? double.PositiveInfinity : project.timeAxis.TickPosToMsPos(endTick);
            var requests = PrepareRequests(planner, includeMuted: !wait, token: newCancellation.Token)
                .Where(request => request.Intersects(startMs, endMs))
                .ToArray();
            // Session: specs for every voice phrase plus every loaded wave part.
            var specs = new List<MixPlanner.SlotSpec>();
            foreach (var request in requests) {
                for (int i = 0; i < request.phrases.Length; ++i) {
                    specs.Add(new MixPlanner.SlotSpec(
                        request.part, request.trackNo, request.phrases[i].hash,
                        request.phrases[i].Layout.StartMs, request.phrases[i].Layout.EstimatedMs, 1));
                }
            }
            foreach (var part in project.parts.OfType<UWavePart>()) {
                if (trackNo != -1 && part.trackNo != trackNo) {
                    continue;
                }
                if (part.Samples == null) {
                    continue;
                }
                specs.Add(planner.PrepareWave(part, project));
            }
            planner.BeginSession(specs, newCancellation.Token);
            var mix = BuildSessionMix(planner, mixer, meters);
            var task = Rendering = Task.Run(() => {
                editorRender.Value = !wait;
                return RenderRequestsAsync(requests, newCancellation, playing: !wait, planner);
            }, newCancellation.Token);
            task.ContinueWith(task => {
                if (task.IsFaulted && !wait && !newCancellation.IsCancellationRequested) {
                    Log.Error(task.Exception.Flatten(), "Failed to render.");
                    PlaybackManager.Inst.StopPlayback();
                    var flatEx = task.Exception.Flatten();
                    var innerEx = flatEx.InnerExceptions.ToList();
                    if (innerEx.Count == 1 && innerEx[0] is MessageCustomizableException mce) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(mce));
                    } else if (innerEx.Any(e => e is DllNotFoundException)) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>: <translate:errors.install.cpp>", flatEx)));
                    } else if (innerEx.Any(e => e is ResamplerFailedException)) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.resampler.failed.message>", flatEx)));
                    } else {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", flatEx)));
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, uiScheduler);
            if (wait) {
                task.Wait();
            }
            return mix;
        }

        /// <summary>循环只共享冻结的槽索引。混音器、效果器和读指针归新设备线程独占。</summary>
        internal Tuple<WaveMix, List<Fader>> BuildSessionMix(MixPlanner planner, PlaybackMixer mixer, PlaybackMeters meters) {
            List<Fader> faders = [];
            // 保留可实时更新的轨道节点，效果器旁路时直接使用干声。
            List<ISignalSource> trackOutputs = [];
            bool hasSolo = project.SoloTrackExist;
            for (int i = 0; i < project.tracks.Count; ++i) {
                if (trackNo != -1 && trackNo != i) {
                    continue;
                }
                var track = project.tracks[i];
                var channel = mixer.WrapTrack(planner.GetTrackSource(i), track, hasSolo);
                faders.Add(channel.Fader);
                ISignalSource trackOut = channel;
                // 电平采样必须位于轨道效果器之后、总线累加之前。
                if (meters != null) trackOut = new MeteredSource(trackOut, meters, meters.Tracks[track]);
                trackOutputs.Add(trackOut);
            }
            // 保留 applyMaster 参数兼容调用方。当前总线固定为单位增益、无效果，直接使用轨道和。
            var resultMix = new WaveMix(trackOutputs);
            return Tuple.Create(resultMix, faders);
        }

        // for export
        public List<SlotMixSource> RenderTracks(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, MixPlanner planner) {
            var newCancellation = ReplaceRenderCancellation(ref cancellation);
            var trackMixes = new List<SlotMixSource>();
            var requests = PrepareRequests(planner);
            if (requests.Length == 0) {
                return trackMixes;
            }
            var specs = new List<MixPlanner.SlotSpec>();
            foreach (var request in requests) {
                for (int i = 0; i < request.phrases.Length; ++i) {
                    specs.Add(new MixPlanner.SlotSpec(
                        request.part, request.trackNo, request.phrases[i].hash,
                        request.phrases[i].Layout.StartMs, request.phrases[i].Layout.EstimatedMs, 1));
                }
            }
            planner.BeginSession(specs);
            // 分轨导出只按轨号分组一次。保留空轨占位和各轨内原有的请求顺序。
            var byTrack = requests.ToLookup(request => request.trackNo);
            int lastTrack = requests.Max(request => request.trackNo);
            for (int number = 0; number <= lastTrack; number++)
            {
                if (!byTrack.Contains(number))
                {
                    trackMixes.Add(null);
                    continue;
                }
                RenderRequestsAsync([.. byTrack[number]], newCancellation, false, planner).GetAwaiter().GetResult();
                trackMixes.Add(planner.GetTrackSource(number));
            }
            return trackMixes;
        }

        /// <summary>取暖模式不等防抖或其他轨的分句；迟到的分片由构建器通知补齐。</summary>
        internal Task PreRenderProject(ref CancellationTokenSource cancellation, MixPlanner planner, bool boost,
                bool missingOnly, Task? playback) {
            var newCancellation = ReplaceRenderCancellation(ref cancellation);
            return Task.Run(async () => {
                try {
                    editorRender.Value = true;
                    if (!boost) await Task.Delay(200, newCancellation.Token).ConfigureAwait(false);
                    var requests = PrepareRequests(planner, includeMuted: boost, readyOnly: boost, token: newCancellation.Token);
                    // 有播放任务负责的完整分片不用排两次。音符修改后的新哈希不在旧快照中，立即进入补渲染。
                    if (playback is { IsCompleted: false }) {
                        requests = [.. requests.Where(r => !planner.PlaybackCovers(r.part, r.phrases))];
                    }
                    // 只在异步分句的补扫中略过已完成的分片。正式编辑仍须按当前音质检查 DiffSinger 的干声缓存。
                    if (missingOnly) {
                        requests = [.. requests.Where(r => !planner.IsPartReady(r.part, r.phrases.Select(p => p.hash)))];
                    }
                    await RenderRequestsAsync(requests, newCancellation, false, planner).ConfigureAwait(false);
                } catch (OperationCanceledException) when (newCancellation.IsCancellationRequested) {
                    // 连续编辑只处理最后一次请求，不让等待中的任务阻塞线程池。
                } catch (Exception e) {
                    if (!newCancellation.IsCancellationRequested) {
                        Log.Error(e, "Failed to pre-render.");
                        // 补渲染不是播放槽的唯一写入者，选区外的错误不应打断播放。
                        DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "Failed to pre-render.", "errors.failed.prerender", e));
                    }
                }
            });
        }

        private RenderPartRequest[] PrepareRequests(MixPlanner planner, bool includeMuted = false,
                bool readyOnly = false, CancellationToken token = default) {
            token.ThrowIfCancellationRequested();
            UVoicePart[] parts;
            lock (project) {
                parts = project.parts
                    .Where(part => part is UVoicePart && (trackNo == -1 || part.trackNo == trackNo))
                    .Where(part => includeMuted || !Preferences.Default.SkipRenderingMutedTracks || !project.tracks[part.trackNo].Muted)
                    .Select(part => part as UVoicePart)
                    .ToArray();
            }
            // Wait for each part's latest phrase build, outside the project
            // lock, so the pass renders the newest phrases.
            if (!readyOnly) {
                foreach (var part in parts) {
                    token.ThrowIfCancellationRequested();
                    part.WaitPhraseSource(TimeSpan.FromSeconds(10));
                }
            }
            token.ThrowIfCancellationRequested();
            RenderPartRequest[] requests;
            lock (project) {
                requests = parts
                    .Where(part => !readyOnly || part.PhonemesUpToDate && part.WaitPhraseSource(TimeSpan.Zero))
                    .Select(part => part.GetRenderRequest())
                    .Where(request => request != null)
                    .ToArray();
            }
            foreach (var request in requests) {
                // 没有后台构建器的宿主同步生成乐句，在选区裁剪前同步完整布局。
                if (Pipeline.PhraseSourceBuilder.Current == null && request.part.PhonemesUpToDate) {
                    planner.SetCurrentPhrases(request.part, request.phrases.Select(p => p.hash));
                }
                if (endTick != -1) {
                    request.phrases = request.phrases
                        .Where(phrase => phrase.end > startTick && (endTick == -1 || phrase.position < endTick))
                        .ToArray();
                }
            }
            return requests;
        }

        /// <summary>按优先级逐句发布，在等待设备和渲染器时释放线程池线程。</summary>
        private async Task RenderRequestsAsync(
            RenderPartRequest[] requests,
            CancellationTokenSource cancellation,
            bool playing,
            MixPlanner planner) {
            if (requests.Length == 0 || cancellation.IsCancellationRequested) {
                return;
            }
            var tupleArray = new (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[requests.Sum(r => r.phrases.Length)];
            int next = 0;
            foreach (var req in requests) {
                // Account for first load, which has no RenderPhrases.
                if (req.phrases.Length > 0) {
                    DocManager.Inst.PostOnUIThread(() => DocManager.Inst.ExecuteCmd(new RebuildPhraseBlocksNotification(req.part)));
                }
                for (int i = 0; i < req.phrases.Length; ++i) {
                    var phrase = req.phrases[i];
                    tupleArray[next++] = (phrase, phrase.Layout.StartMs, phrase.Layout.EstimatedMs, req);
                }
            }
            if (tupleArray.Length == 0) {
                return;
            }
            if (playing) {
                tupleArray = OrderForPlayback(tupleArray);
            } else if (focusPart != null || focusTick >= 0) {
                tupleArray = OrderForPreRender(tupleArray);
            }
            var progress = new Progress(tupleArray.Sum(t => t.phrase.phones.Length));
            // Only full-project passes (pre-render / export) maintain the real-curve coverage
            // invariant. Partial playback passes must not trim curves outside their tick window.
            bool maintainCoverage = startTick == 0 && endTick == -1;
            var coverageRanges = maintainCoverage
                ? new Dictionary<UVoicePart, List<(int start, int end)>>()
                : null;
            foreach (var tuple in tupleArray) {
                if (cancellation.IsCancellationRequested) {
                    break;
                }
                using var lease = await PhraseLease.EnterAsync(cancellation.Token).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested) break;
                var phrase = tuple.phrase;
                var request = tuple.request;
                // 回放会话已经从同一分片的 PCM 缓存装入就绪槽。只复用完全由乐句键决定的内置渲染结果。
                // 其他渲染器还可能依赖推理步数、声库文件、外部服务或实时曲线，保留各自的校验路径。
                bool useXsy = phrase.xsy != null && phrase.xsy.Any(x => x > 0);
                if (playing && !useXsy && !phrase.renderer.SupportsRealCurve &&
                        phrase.renderer is SineRenderer or WorldlineRenderer or Vogen.VogenRenderer &&
                        planner.TryGetPhrasePcm(request.part, phrase.hash, out var cached) &&
                        cached.channels == 1 && cached.pcm.Length > 0) {
                    progress.Complete(phrase.phones.Length, string.Empty);
                    DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(request.part, phrase, true));
                    if (++request.completedPhrases == request.phrases.Length &&
                            planner.TryCompleteRender(request.part, request.phrases.Select(p => p.hash), cancellation.Token)) {
                        DocManager.Inst.ExecuteCmd(new PartRenderedNotification(request.part));
                    }
                    continue;
                }
                RealCurveUpdate[]? publishedUpdates = null;
                var renderEvents = phrase.renderer.SupportsRealCurve
                    ? new RenderPhraseEvents(realCurves => {
                        publishedUpdates = PublishRealCurveUpdates(request.part, phrase, realCurves);
                    })
                    : null;

                float[] samples;
                if (!useXsy) {
                    var result = await phrase.renderer.Render(phrase, progress, request.trackNo, cancellation, true, renderEvents).ConfigureAwait(false);
                    if (cancellation.IsCancellationRequested) break;
                    samples = result.samples;
                } else {
                    string xsyKey = $"{phrase.hash:x16}|" +
                        string.Join(",", phrase.phones.Select(p => $"{p.oto2?.Set}:{p.oto2?.Alias}"));
                    if (!XsyBlendCache.TryGetValue(xsyKey, out var blended)) {
                        var resultA = await phrase.renderer.Render(phrase, progress, request.trackNo, cancellation, true, renderEvents).ConfigureAwait(false);
                        if (cancellation.IsCancellationRequested) break;
                        float[] samplesA = resultA.samples;
                        // The secondary render runs on a separate phrase with oto2
                        // substituted, so the live phrase is never mutated.
                        var variant = RenderPhrase.BuildXsyVariant(phrase);
                        var resultB = await phrase.renderer.Render(variant, progress, request.trackNo, cancellation, true).ConfigureAwait(false);
                        if (cancellation.IsCancellationRequested) break;
                        float[] samplesB = resultB.samples;

                        const int fftSize = 2048;
                        const int hopSize = 512;
                        int totalSamples = Math.Max(samplesA.Length, samplesB.Length);
                        int frameCount = Math.Max(1, (totalSamples - fftSize) / hopSize + 1);
                        float[] frameRatios = new float[frameCount];
                        int pitchStart = phrase.position - phrase.leading;
                        for (int f = 0; f < frameCount; f++) {
                            double timeMs = phrase.positionMs - phrase.leadingMs
                                + (double)(f * hopSize) / 44100.0 * 1000.0;
                            double tick = project.timeAxis.MsPosToTickPos(timeMs);
                            int curveIndex = (int)Math.Max(0, (tick - pitchStart) / 5);
                            if (phrase.xsy.Length > 0) {
                                frameRatios[f] = curveIndex < phrase.xsy.Length
                                    ? Math.Clamp(phrase.xsy[curveIndex] / 100f, 0f, 1f)
                                    : Math.Clamp(phrase.xsy.Last() / 100f, 0f, 1f);
                            }
                        }
                        try {
                            blended = CrossSynthDSP.Blend(samplesA, samplesB, frameRatios, cancellation.Token);
                        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                            break;
                        }
                        if (cancellation.IsCancellationRequested) break;
                        XsyBlendCache.Put(xsyKey, blended);
                    }
                    samples = blended;
                }
                planner.PublishRenderedPcm(request.part, phrase.hash, tuple.offsetMs, tuple.estimatedLengthMs, 1, samples, cancellation.Token);
                // Progressive waveform: coalesced to a ~10 Hz repaint rate.
                WaveformRefresh.Request();
                if (publishedUpdates == null) {
                    publishedUpdates = PublishRealCurveUpdates(request.part, phrase);
                }
                if (coverageRanges != null && publishedUpdates != null) {
                    AccumulateCoverage(coverageRanges, request.part, publishedUpdates);
                }
                DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(request.part, phrase, true));
                if (++request.completedPhrases == request.phrases.Length &&
                        planner.TryCompleteRender(request.part, request.phrases.Select(p => p.hash), cancellation.Token)) {
                    if (coverageRanges != null &&
                        phrase.renderer.SupportsRealCurve &&
                        coverageRanges.TryGetValue(request.part, out var ranges) &&
                        ranges.Count > 0) {
                        DocManager.Inst.ExecuteCmd(new RealCurveCoverageNotification(request.part, ranges));
                    }
                    DocManager.Inst.ExecuteCmd(new PartRenderedNotification(request.part));
                }
            }
            progress.Clear();
            // Immediate final refresh once the pass is done.
            DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
        }

        private RealCurveUpdate[]? PublishRealCurveUpdates(UVoicePart part, RenderPhrase phrase) {
            if (!phrase.renderer.SupportsRealCurve) {
                return null;
            }
            try {
                var updates = RealCurveUpdater.LoadPhraseUpdates(part, phrase);
                if (updates.Length > 0) {
                    DocManager.Inst.ExecuteCmd(new RealCurvesUpdatedNotification(part, updates));
                    return updates;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to refresh rendered real curves.");
            }
            return null;
        }

        private RealCurveUpdate[]? PublishRealCurveUpdates(
            UVoicePart part,
            RenderPhrase phrase,
            IReadOnlyList<RenderRealCurveResult> realCurves) {
            if (realCurves.Count == 0) {
                return null;
            }
            try {
                var updates = RealCurveUpdater.BuildUpdates(part, phrase, realCurves);
                if (updates.Length > 0) {
                    DocManager.Inst.ExecuteCmd(new RealCurvesUpdatedNotification(part, updates));
                    return updates;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to publish rendered real curves.");
            }
            return null;
        }

        private static void AccumulateCoverage(
            Dictionary<UVoicePart, List<(int start, int end)>> coverage,
            UVoicePart part,
            RealCurveUpdate[] updates) {
            if (!coverage.TryGetValue(part, out var ranges)) {
                ranges = new List<(int start, int end)>();
                coverage[part] = ranges;
            }
            foreach (var update in updates) {
                if (update.IsValid) {
                    ranges.Add((update.startTick, update.endTick));
                }
            }
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPlayback(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            double playbackStartMs = project.timeAxis.TickPosToMsPos(startTick);
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => RenderPriority.PlaybackBucket(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => RenderPriority.PlaybackDistance(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPreRender(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => PreRenderAttentionBucket(item.tuple))
                .ThenBy(item => PreRenderAttentionDistance(item.tuple.phrase))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private int PreRenderAttentionBucket(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request) tuple) {
            bool isPriorityPart = focusPart != null && ReferenceEquals(tuple.request.part, focusPart);
            bool overlapsPriority = focusTick >= 0 &&
                tuple.phrase.position <= focusTick &&
                tuple.phrase.end > focusTick;
            bool isAfterPriorityStart = focusTick < 0 || tuple.phrase.end > focusTick;
            return RenderPriority.PreRenderBucket(
                isPriorityPart,
                overlapsPriority,
                isAfterPriorityStart);
        }

        private int PreRenderAttentionDistance(RenderPhrase phrase) {
            return focusTick >= 0
                ? RenderPriority.PreRenderDistance(phrase.position, phrase.end, focusTick)
                : 0;
        }

        public static void ReleaseSourceTemp() {
            VoicebankFiles.Inst.ReleaseSourceTemp();
        }
    }
}
