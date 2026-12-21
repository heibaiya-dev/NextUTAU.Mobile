using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    /// <summary>
    /// The per-phrase PCM registry and slot publisher for the transport.
    ///
    /// Two lifetimes:
    ///  <b>Cache</b> — document-lifetime, keyed by (part, phraseHash). Feeds the
    ///  waveform canvas / DAW extraction and seeds new sessions, so a pre-rendered
    ///  phrase plays back instantly. phraseHash is <c>RenderPhrase.Hash(true)</c> —
    ///  a content hash — so an edited phrase never hits a stale entry (moving a
    ///  part keeps the same hash, which is correct: rendered pcm does not depend on
    ///  the part's absolute position).
    ///  <b>Session</b> — one playback at a time. <see cref="BeginSession"/> builds
    ///  Pending slots (or Ready, when the cache already holds the pcm); the render
    ///  pass flips slots Ready as it finishes phrases; <see cref="MarkFailed"/> /
    ///  <see cref="EvictPart"/> handle failures and "clear phrase cache".
    ///
    /// Thread model: every mutating method takes a short lock (callers are the
    /// render-setup thread, the render loop, and the UI scheduler). The audio
    /// callback never takes the lock — it reads a single published slot index.
    /// PCM crosses into the planner only as a frozen/owned array.
    /// </summary>
    public sealed class MixPlanner {
        // ==================== cache ====================

        /// <summary>与 GetTrimmedSamples 的采样取整保持一致；变速和移动都可能改变实际帧数。</summary>
        internal sealed record WaveKey(float[] Source, int Rate, int Channels,
            int SkipFrames, int TrimFrames, int FadeInFrames, int FadeOutFrames);

        /// <summary>冻结后的样本及其最新位置。只有伴奏缓存需要保存裁剪参数。</summary>
        internal sealed record CachedPcm(Frozen<float> pcm, double posMs, double durMs, int channels,
            WaveKey? Wave = null);

        private readonly Dictionary<UPart, Dictionary<ulong, CachedPcm>> cache =
            new Dictionary<UPart, Dictionary<ulong, CachedPcm>>();

        // ==================== session ====================

        /// <summary>
        /// One PCM placement in the session. The spec list order within a track is
        /// the mix order (part order, then phrase order). Wave parts use PhraseHash 0.
        /// </summary>
        public readonly struct SlotSpec {
            public readonly UPart Part;
            public readonly int TrackNo;
            public readonly ulong PhraseHash;
            public readonly double OffsetMs;
            public readonly double EstimatedLengthMs;
            public readonly int Channels;
            internal readonly CachedPcm? PreparedWave;

            public SlotSpec(UPart part, int trackNo, ulong phraseHash,
                    double offsetMs, double estimatedLengthMs, int channels) {
                Part = part;
                TrackNo = trackNo;
                PhraseHash = phraseHash;
                OffsetMs = offsetMs;
                EstimatedLengthMs = estimatedLengthMs;
                Channels = channels;
                PreparedWave = null;
            }

            internal SlotSpec(UWavePart part, CachedPcm wave)
                : this(part, part.trackNo, 0, wave.posMs, wave.durMs, wave.channels)
            {
                PreparedWave = wave;
            }
        }

        private sealed class PartSession {
            public readonly TrackState track;
            public PartSession(TrackState track) => this.track = track;
            // 相同内容可以出现在多个位置。按插入顺序反向链接，常见的唯一键不单独分配列表。
            public int TrackOffset;
            public readonly Dictionary<ulong, int> LastSlot = [];
            public readonly List<(int previous, double offsetMs, double estimatedLengthMs, int channels)> specs = [];
            public readonly List<SampleSlot> samples = new List<SampleSlot>();
        }

        private sealed class TrackState {
            public readonly List<PartSession> Parts = [];
            public int SlotCount;
            public readonly SlotMixSource Source = new SlotMixSource();
        }

        private readonly object lockObj = new object();
        private readonly Dictionary<UPart, PartSession> sessionParts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, TrackState> tracks = new Dictionary<int, TrackState>();
        // Parts whose last render pass finished every phrase, with the phrase hashes
        // that completion covered. Content-keyed: edited phrases are no longer in the
        // set, so the part reads as unrendered again.
        private readonly Dictionary<UPart, HashSet<ulong>> completeParts = new Dictionary<UPart, HashSet<ulong>>();

        // ==================== session setup ====================

        /// <summary>
        /// 重播时复用已裁剪的只读伴奏。源数组替换、裁剪或淡化变化才重新复制，
        /// 位置和时长始终取本次工程值。大数组复制在计划锁外进行，与槽位一起发布。
        /// </summary>
        internal SlotSpec PrepareWave(UWavePart part, UProject project)
        {
            TimeAxis axis = project.timeAxis;
            WaveKey Capture()
            {
                int rate = part.sampleRate;
                int Frames(double ms) => (int)(ms * rate / 1000);
                return new WaveKey(part.Samples, rate, part.channels,
                    Frames(part.GetSkipMs(project)), Frames(part.GetTrimMs(project)),
                    Frames(axis.MsBetweenTickPos(part.position, part.position + part.fadein)),
                    Frames(axis.MsBetweenTickPos(part.End - part.fadeout, part.End)));
            }
            WaveKey key = Capture();
            Frozen<float>? samples = null;
            lock (lockObj)
            {
                if (TryGetCache(part, 0, out CachedPcm previous) && previous.Wave == key)
                {
                    samples = previous.pcm;
                }
            }
            if (samples == null)
            {
                var trimmed = part.GetTrimmedSamples(project);
                // 长音频复制期间若源文件或裁剪设置发生变化，本次结果不参与下次复用。
                bool stable = key == Capture() && ReferenceEquals(axis, project.timeAxis);
                return new SlotSpec(part, new CachedPcm(trimmed.pcm.Freeze(), trimmed.offsetMs,
                    trimmed.estimatedLengthMs, trimmed.channels, stable ? key : null));
            }
            double offset = axis.TickPosToMsPos(part.position);
            return new SlotSpec(part, new CachedPcm(samples, offset,
                axis.TickPosToMsPos(part.End) - offset, key.Channels, key));
        }

        /// <summary>
        /// Starts a playback session. Every spec becomes a slot: Ready with cached
        /// pcm when the cache holds the (part, hash) entry, Pending otherwise.
        /// </summary>
        public void BeginSession(IReadOnlyList<SlotSpec> specs) {
            lock (lockObj) {
                tracks.Clear();
                sessionParts.Clear();
                foreach (var spec in specs) {
                    if (!tracks.TryGetValue(spec.TrackNo, out var track)) {
                        track = new TrackState();
                        tracks[spec.TrackNo] = track;
                    }
                    if (!sessionParts.TryGetValue(spec.Part, out var part)) {
                        part = new PartSession(track);
                        sessionParts[spec.Part] = part;
                        track.Parts.Add(part);
                    }
                    part.track.SlotCount++;
                    int previous = part.LastSlot.TryGetValue(spec.PhraseHash, out int last) ? last : -1;
                    part.LastSlot[spec.PhraseHash] = part.specs.Count;
                    part.specs.Add((previous, spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels));
                    if (spec.PreparedWave != null) Store(spec.Part, 0, spec.PreparedWave);
                    SampleSlot slot;
                    if (TryGetCache(spec.Part, spec.PhraseHash, out var cached)) {
                        slot = new SampleSlot(spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels,
                            cached.pcm, SlotState.Ready);
                    } else {
                        slot = new SampleSlot(spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels);
                    }
                    part.samples.Add(slot);
                }
                foreach (var track in tracks.Values) PublishTrackSlots(track);
            }
        }

        /// <summary>
        /// The track's slot source. Tracks with no specs (empty tracks) get an
        /// empty slot array — IsReady true, Mix 0.
        /// </summary>
        public SlotMixSource GetTrackSource(int trackNo) {
            lock (lockObj) {
                if (!tracks.TryGetValue(trackNo, out var track)) {
                    track = new TrackState();
                    tracks[trackNo] = track;
                    track.Source.SetSlots(Array.Empty<SampleSlot>());
                }
                return track.Source;
            }
        }

        // ==================== pcm publication ====================

        /// <summary>
        /// Publishes one rendered phrase. Takes ownership of <paramref name="pcm"/>.
        /// Updates the cache and, when the part is in the active session, flips the
        /// matching slot Ready.
        /// </summary>
        public void RegisterPcm(UPart part, ulong phraseHash,
                double posMs, double durMs, int channels, float[] pcm) {
            Frozen<float> frozen = pcm.Freeze();
            lock (lockObj) {
                Store(part, phraseHash, new CachedPcm(frozen, posMs, durMs, channels));
                UpdateSlots(part, phraseHash, frozen, SlotState.Ready);
            }
        }

        /// <summary>由持有计划锁的调用方发布缓存。</summary>
        private void Store(UPart part, ulong hash, CachedPcm placement)
        {
            if (!cache.TryGetValue(part, out var partCache))
            {
                partCache = [];
                cache.Add(part, partCache);
            }
            partCache[hash] = placement;
        }

        /// <summary>Publishes a wave part's trimmed pcm (hash 0).</summary>
        public void RegisterWavePcm(UPart part, double posMs, double durMs, int channels, float[] pcm) {
            RegisterPcm(part, 0, posMs, durMs, channels, pcm);
        }

        // ==================== invalidation ====================

        /// <summary>
        /// Marks a phrase failed: drops its cached pcm and flips the session slot to
        /// Failed. A Failed slot never blocks playback; it contributes silence.
        /// </summary>
        public void MarkFailed(UPart part, ulong phraseHash) {
            lock (lockObj) {
                if (cache.TryGetValue(part, out var partCache)) {
                    partCache.Remove(phraseHash);
                }
                UpdateSlots(part, phraseHash, null, SlotState.Failed);
            }
        }

        /// <summary>
        /// "Clear phrase cache" for one part: drops every cached pcm and puts all
        /// session slots back to Pending. The part stays in the session so the next
        /// render pass can re-register.
        /// </summary>
        public void EvictPart(UPart part) {
            lock (lockObj) {
                cache.Remove(part);
                completeParts.Remove(part);
                UpdateSlots(part, null, null, SlotState.Pending);
            }
        }

        /// <summary>Drops the cache and the session (project load).</summary>
        public void Clear() {
            lock (lockObj) {
                cache.Clear();
                completeParts.Clear();
                sessionParts.Clear();
                tracks.Clear();
            }
        }

        // ==================== completeness ====================

        /// <summary>
        /// Called by the render pass at the moment every phrase of a part has samples.
        /// </summary>
        public void MarkPartComplete(UPart part, IEnumerable<ulong> phraseHashes) {
            lock (lockObj) {
                completeParts[part] = new HashSet<ulong>(phraseHashes);
            }
        }

        /// <summary>
        /// Whether the part can serve a full, correct extraction (DAW gate). When the
        /// active session covers the part, every session slot must be Ready. Otherwise
        /// a completion mark must exist and cover every one of the part's current
        /// <paramref name="currentHashes"/> (content hashes, so an edited part is
        /// incomplete until re-rendered).
        /// </summary>
        public bool IsPartReady(UPart part, IEnumerable<ulong> currentHashes = null) {
            lock (lockObj) {
                if (sessionParts.TryGetValue(part, out var ps)) {
                    foreach (var slot in ps.samples) {
                        if (slot.State != SlotState.Ready) return false;
                    }
                    return true;
                }
                if (currentHashes == null) {
                    return false;
                }
                var hashes = currentHashes as ICollection<ulong> ?? currentHashes.ToList();
                if (hashes.Count == 0) {
                    return false;
                }
                if (!completeParts.TryGetValue(part, out var done)) {
                    return false;
                }
                foreach (var h in hashes) {
                    if (!done.Contains(h)) {
                        return false;
                    }
                }
                return true;
            }
        }

        // ==================== readers (UI / DAW) ====================

        /// <summary>一次读取整个片段的渲染状态，避免逐乐句加锁，也不在锁内调用渲染器。</summary>
        internal PhraseView[] CapturePhrases(UVoicePart part, out bool ready)
        {
            var phrases = part.renderPhrases;
            var views = new PhraseView[phrases.Count];
            ready = views.Length != 0;
            lock (lockObj)
            {
                cache.TryGetValue(part, out var partCache);
                for (int i = 0; i < views.Length; i++)
                {
                    var phrase = phrases[i];
                    bool rendered = partCache?.ContainsKey(phrase.hash) == true;
                    ready &= rendered;
                    views[i] = new PhraseView(phrase.hash, phrase.Layout, rendered);
                }
            }
            return views;
        }

        /// <summary>
        /// Content lookup: the rendered pcm for one (part, phrase) pair, or the
        /// wave part's whole placement under hash 0. The store is
        /// content-addressed; callers decide which entries are current by asking
        /// about their own phrases — stale entries are simply never asked about.
        /// </summary>
        public bool TryGetPhrasePcm(UPart part, ulong phraseHash,
                out (double posMs, double durMs, int channels, Frozen<float> pcm) placement) {
            lock (lockObj) {
                if (cache.TryGetValue(part, out var partCache) &&
                    partCache.TryGetValue(phraseHash, out var c)) {
                    placement = (c.posMs, c.durMs, c.channels, c.pcm);
                    return true;
                }
                placement = default;
                return false;
            }
        }

        /// <summary>
        /// One placement per phrase the caller currently has, when its pcm has
        /// rendered. Geometry comes from the caller's live phrase ranges, never
        /// from the store, and the playback session is not involved: display and
        /// extraction follow the document, not the playback that happens to run.
        /// </summary>
        public static bool TryGetPartPlacements(MixPlanner planner, UPart part,
                IEnumerable<(ulong hash, double startMs, double endMs)> phrases,
                out List<(double posMs, double durMs, int channels, Frozen<float> pcm)> pcmList) {
            pcmList = new List<(double, double, int, Frozen<float>)>();
            if (part is UWavePart) {
                if (planner.TryGetPhrasePcm(part, 0, out var wave)) {
                    pcmList.Add(wave);
                }
                return pcmList.Count > 0;
            }
            foreach (var (hash, startMs, endMs) in phrases) {
                if (planner.TryGetPhrasePcm(part, hash, out var c)) {
                    pcmList.Add((startMs, endMs - startMs, c.channels, c.pcm));
                }
            }
            return pcmList.Count > 0;
        }

        // ==================== internals ====================

        private bool TryGetCache(UPart part, ulong phraseHash, out CachedPcm pcm) {
            pcm = null;
            return cache.TryGetValue(part, out var partCache) && partCache.TryGetValue(phraseHash, out pcm);
        }

        /// <summary>仅发布命中的轨道。同一音频可以放在多个位置，必须更新所有同键槽位。</summary>
        private void UpdateSlots(UPart part, ulong? hash, Frozen<float>? data, SlotState state) {
            if (!sessionParts.TryGetValue(part, out var session)) return;
            int last = session.specs.Count - 1;
            if (hash.HasValue && !session.LastSlot.TryGetValue(hash.Value, out last)) return;
            int first = last;
            for (int i = last; i >= 0; i = hash.HasValue ? session.specs[i].previous : i - 1)
            {
                first = i;
                var spec = session.specs[i];
                session.samples[i] = new SampleSlot(spec.offsetMs, spec.estimatedLengthMs, spec.channels, data, state);
            }
            // 同键槽位一次发布。索引会在返回前复制引用，不保留会话列表的可写视图。
            session.track.Source.ReplaceSlots(session.TrackOffset + first,
                CollectionsMarshal.AsSpan(session.samples).Slice(first, last - first + 1));
        }

        /// <summary>仅在会话开始时按原分片和乐句顺序建立完整索引，记录各分片的起点。</summary>
        private static void PublishTrackSlots(TrackState track) {
            var slots = new SampleSlot[track.SlotCount];
            int offset = 0;
            foreach (var part in track.Parts) {
                part.TrackOffset = offset;
                part.samples.CopyTo(slots, offset);
                offset += part.samples.Count;
            }
            track.Source.SetSlots(slots);
        }
    }
}
