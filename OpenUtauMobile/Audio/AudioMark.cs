using System;
using NAudio.Wave;

namespace NextUTAU.Watermarks;

/// <summary>每台设备共用只读扩频表；不同播放、分轨、导出各自维持同步相位和包络。</summary>
internal sealed class AudioMark(string code, string? screenTarget)
{
    private readonly float[] wave = AudioMarkFormat.Encode(code, screenTarget);

    internal Stream CreateStream(int sampleRate, int channels) => new(wave, sampleRate, channels);

    internal ISampleProvider Wrap(ISampleProvider source) => new MarkedProvider(source,
        CreateStream(source.WaveFormat.SampleRate, source.WaveFormat.Channels));

    private sealed class MarkedProvider(ISampleProvider source, Stream stream) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        /// <summary>只处理本次有效的交错采样，不改动偏移以外的内容或读取进度。</summary>
        public int Read(float[] buffer, int offset, int count)
        {
            int read = source.Read(buffer, offset, count);
            stream.Process(buffer.AsSpan(offset, read));
            return read;
        }
    }

    /// <summary>零前瞻、零额外帧，按实际声道推进；音频回调内无分配、锁或 I/O。</summary>
    internal sealed class Stream(float[] wave, int sampleRate, int channels)
    {
        private struct Envelope
        {
            internal float Level, Previous, Slope, Detail;
        }

        private readonly Envelope[] levels = new Envelope[channels];
        private readonly float smoothing = 1 - MathF.Exp(-95f / sampleRate);
        private readonly float scale = (sampleRate / 44100f) * (sampleRate / 44100f);
        private int index, phase, channel;

        /// <summary>弱信号同步衰减，过零附近适度增强以抵抗硬削波。两声道同相，混为单声道时不抵消。</summary>
        internal void Process(Span<float> samples)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float value = samples[i];
                float magnitude = MathF.Abs(value);
                ref Envelope state = ref levels[channel];
                float x = float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0;
                float slope = x - state.Previous;
                state.Detail += smoothing * (MathF.Abs(slope - state.Slope) - state.Detail);
                state.Level += smoothing * (MathF.Abs(x) - state.Level);
                state.Previous = x;
                state.Slope = slope;
                if (magnitude > 0 && magnitude < 1 && state.Level > 1e-6f)
                {
                    float t = (float)phase / sampleRate;
                    t *= t * (3 - 2 * t);
                    float chip = wave[index] + t * (wave[index + 1] - wave[index]);
                    // 二阶差分估计局部高频含量。纯音缺少掩蔽，避免以密集混音的强度叠加底噪。
                    float strength = 0.009f + MathF.Min(0.023f, 0.8f * scale * state.Detail / state.Level);
                    float envelope = MathF.Min(1.25f * state.Level, 72f * magnitude);
                    float gain = strength * envelope * envelope / (0.19f * envelope + magnitude);
                    samples[i] = Math.Clamp(value + gain * chip, -1f, 1f);
                }
                if (++channel != channels) continue;
                channel = 0;
                phase += AudioMarkFormat.ChipRate;
                while (phase >= sampleRate)
                {
                    phase -= sampleRate;
                    index = (index + 1) & (AudioMarkFormat.Period - 1);
                }
            }
        }
    }
}
