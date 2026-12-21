using System.Collections.Generic;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SignalChain {
    /// <summary>播放会话的混音节点；界面提交快照，音频线程独占 DSP 状态。</summary>
    public sealed class PlaybackMixer {
        public UProject Project { get; }
        private readonly Dictionary<UTrack, MixerChannelSource> tracks = new Dictionary<UTrack, MixerChannelSource>();
        private readonly bool applyFx;

        public PlaybackMixer(UProject project, bool applyFx = true) {
            Project = project;
            this.applyFx = applyFx;
        }

        internal MixerChannelSource WrapTrack(ISignalSource source, UTrack track, bool hasSolo) {
            var channel = new MixerChannelSource(source, new MixerChannelSource.Settings(
                track.Volume, track.Pan, !track.Solo && (track.Mute || hasSolo), applyFx ? track.MixFx : null));
            tracks.Add(track, channel);
            return channel;
        }

        /// <summary>只读播放观测；传入 null 停止采样，不改变效果器状态。</summary>
        public void SetSampleObserver(UTrack track, MixFxSampleObserver observer)
        {
            if (track != null && tracks.TryGetValue(track, out MixerChannelSource channel))
            {
                channel.SetSampleObserver(observer);
            }
        }

        public void Refresh() {
            lock (Project) {
                bool hasSolo = Project.SoloTrackExist;
                foreach (var pair in tracks) {
                    UTrack track = pair.Key;
                    // 正常情况下轨号即列表下标；重排或删除过程中仍按对象确认归属。
                    if (((uint)track.TrackNo < (uint)Project.tracks.Count &&
                        ReferenceEquals(Project.tracks[track.TrackNo], track)) || Project.tracks.Contains(track))
                    {
                        pair.Value.Update(track.Volume, track.Pan, !track.Solo && (track.Mute || hasSolo),
                            applyFx ? track.MixFx : null);
                    }
                    else
                    {
                        pair.Value.Update(0, 0, true, null);
                    }
                }
            }
        }
    }

    internal sealed class MixerChannelSource : ISignalSource {
        internal sealed class Settings {
            public readonly double Volume, Pan;
            public readonly float Scale;
            public readonly bool Muted;
            public readonly UMixFx Fx;
            public Settings(double volume, double pan, bool muted, UMixFx fx) {
                Volume = volume; Pan = pan; Muted = muted; Fx = fx?.Clone();
                Scale = PlaybackManager.DecibelToVolume(volume);
            }

            /// <summary>按实际参数比对，不能依赖可能被原地编辑的效果器对象引用。</summary>
            public bool Matches(double volume, double pan, bool muted, UMixFx? fx)
            {
                return Volume == volume && Pan == pan && Muted == muted &&
                    (Fx == null ? fx == null : fx != null && Fx.Enabled == fx.Enabled && MixFxSource.SameParams(Fx, fx));
            }
        }

        public Fader Fader { get; }
        private readonly MixFxSource effects;
        private readonly Fader output;
        private Settings lastPosted;
        private Settings? pending;

        public MixerChannelSource(ISignalSource source, Settings settings) {
            lastPosted = settings;
            Fader = new Fader(source);
            effects = MixFxSource.Create(Fader, settings.Fx);
            // 静音在效果器后作用，混响尾音也被静音；恢复时不需要重建渲染。
            output = new Fader(effects, balance: true);
            Apply(settings);
            Fader.SetScaleToTarget();
            output.SetScaleToTarget();
        }

        public void SetSampleObserver(MixFxSampleObserver observer) =>
            Volatile.Write(ref effects.SampleObserver, observer);

        /// <summary>拖动单轨参数时复用其它轨的不可变快照，保留直接调整推子后的重新同步。</summary>
        public void Update(double volume, double pan, bool muted, UMixFx? fx)
        {
            if (!lastPosted.Matches(volume, pan, muted, fx))
            {
                lastPosted = new Settings(volume, pan, muted, fx);
            }
            Volatile.Write(ref pending, lastPosted);
        }
        public bool IsReady(int position, int count) => output.IsReady(position, count);

        public int Mix(int position, float[] buffer, int index, int count) {
            if (Volatile.Read(ref pending) != null && Interlocked.Exchange(ref pending, null) is { } settings)
            {
                Apply(settings);
            }
            return output.Mix(position, buffer, index, count);
        }

        private void Apply(Settings settings) {
            Fader.Scale = settings.Scale;
            Fader.Pan = (float)settings.Pan;
            output.Scale = settings.Muted ? 0 : 1;
            effects.Configure(settings.Fx);
        }
    }
}
