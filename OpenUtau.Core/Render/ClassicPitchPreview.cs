using System;
using System.Runtime.InteropServices;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    /// <summary>一次绘制只读取当前片段的可见音高。复用乐句的颤音、弯音和 MOD+，不执行预测或回写。</summary>
    public readonly struct ClassicPitchPreview {
        private readonly UCurve? manual;
        private readonly UMaskedCurve? version;
        private readonly int baseline;
        private readonly int partPosition;
        private readonly bool live;

        /// <summary>在界面线程、同一帧内使用。表达式图驱动的乐句仍以渲染快照为准。</summary>
        public ClassicPitchPreview(UProject project, UVoicePart part) {
            if ((uint)part.trackNo >= (uint)project.tracks.Count) return;
            var track = project.tracks[part.trackNo];
            if (track.RendererSettings?.Renderer?.SingerType != USingerType.Classic) return;
            live = true;
            partPosition = part.position;
            version = PitchTakes.Active(part);
            var curve = part.curves.Find(c => c.abbr == Format.Ustx.PITD);
            if (curve is { IsEmpty: false }) {
                manual = curve;
                baseline = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, Format.Ustx.PITD);
            }
        }

        /// <summary>使用原乐句索引寻址。下一次读取可复用同一缓冲区。</summary>
        public readonly struct Samples(float[] values, int first = 0) {
            public float this[int index] => values[index - first];
        }

        /// <summary>范围为 [from, to)。无叠加时直接引用只读快照，绘制中不复制整个乐句。</summary>
        public Samples Read(RenderPhrase phrase, int from, int to, ref float[] scratch) {
            if (!live || phrase.graphPitch || phrase.renderer?.SingerType != USingerType.Classic)
                return new(phrase.pitches);
            if (phrase.hasSingingControls && manual == null) return new(phrase.pitchesBeforeDeviation);
            if (version == null && manual == null) return new(phrase.pitchWithoutVersion);
            int count = to - from;
            if (scratch.Length < count) scratch = new float[Math.Max(256, count)];
            int tick = phrase.position - phrase.leading - partPosition + from * UCurve.interval;
            var reader = new PitchCurveReader(CollectionsMarshal.AsSpan(manual?.xs), CollectionsMarshal.AsSpan(manual?.ys),
                default, baseline, tick);
            for (int i = 0; i < count; i++, tick += UCurve.interval) {
                float pitch = phrase.hasSingingControls ? phrase.pitchesBeforeDeviation[from + i] : phrase.pitchWithoutVersion[from + i];
                if (!phrase.hasSingingControls && version != null && version.TrySample(tick, out float delta) &&
                        float.IsFinite(delta)) pitch += delta;
                scratch[i] = pitch + reader.Sample(tick);
            }
            return new(scratch, from);
        }
    }
}
