using System;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.SignalChain {
    public enum SlotState {
        /// <summary>No PCM yet. In hold mode, playback waits for this slot.</summary>
        Pending = 0,
        /// <summary>PCM present.</summary>
        Ready = 1,
        /// <summary>Render failed or was cancelled. Never blocks playback; contributes silence.</summary>
        Failed = 2,
    }

    /// <summary>
    /// One immutable PCM placement (a phrase or a wave part) within a track.
    ///
    /// Offsets are in source-sample units; <c>copies = 2 / channels</c> places
    /// a mono source into the interleaved stereo transport domain by duplicating
    /// each sample into both channels inside the mix loop.
    ///
    /// A slot never mutates after construction: each plan version is a fresh array
    /// of slot objects referencing the same <see cref="Frozen{T}"/> buffers.
    /// </summary>
    public sealed class SampleSlot {
        public readonly int Offset;          // source-sample units
        public readonly int EstimatedLength; // source-sample units (layout estimate, not data length)
        public readonly int Channels;        // 1 (mono, duplicated to stereo) or 2
        public readonly double EndMs;        // offsetMs + estimatedLengthMs (window filtering only)

        /// <summary>null unless <see cref="State"/> is Ready.</summary>
        public readonly Frozen<float> Data;
        public readonly SlotState State;

        // 预先换算到交错立体声坐标。等待区间使用估计长度，混音结束点以真实 PCM 为准。
        internal readonly int StereoStart;
        internal readonly int EstimatedEnd;
        internal readonly int MixEnd;

        public SampleSlot(double offsetMs, double estimatedLengthMs, int channels)
            : this(offsetMs, estimatedLengthMs, 0, channels, null, SlotState.Pending) { }

        public SampleSlot(
                double offsetMs, double estimatedLengthMs, int channels,
                Frozen<float> data, SlotState state)
            : this(offsetMs, estimatedLengthMs, 0, channels, data, state) { }

        public SampleSlot(
                double offsetMs, double estimatedLengthMs, double skipOverMs, int channels,
                Frozen<float> data, SlotState state) {
            Offset = (int)((offsetMs - skipOverMs) * 44100 / 1000) * channels;
            EstimatedLength = (int)(estimatedLengthMs * 44100 / 1000) * channels;
            Channels = channels;
            EndMs = offsetMs + estimatedLengthMs;
            Data = data;
            State = state;
            int copies = 2 / channels;
            StereoStart = Offset * copies;
            EstimatedEnd = StereoStart + EstimatedLength * copies;
            MixEnd = data == null ? EstimatedEnd : StereoStart + data.Length * copies;
        }

        public bool HasSamples => Data != null;

        // Readiness: outside the slot's window the transport does not depend on the
        // slot at all. Inside the window, only Pending blocks — Failed must never
        // hold playback forever; it contributes silence.
        public bool IsReady(int position, int count) {
            return State != SlotState.Pending || position + count <= StereoStart || EstimatedEnd <= position;
        }

        // Mix over the frozen buffer. A null-data slot (Pending/Failed) reads as
        // silence through its estimated end in every mode — hold mode never mixes
        // a Pending slot inside its window (the IsReady gate runs first), and
        // passthrough (loop) mode needs the silence so a pending phrase does not
        // truncate the stream. Past the estimated end it must report position so
        // MasterExhausted can fire.
        public int Mix(int position, float[] buffer, int index, int count) {
            if (Data == null) {
                if (position + count <= StereoStart) {
                    return position + count;
                }
                if (EstimatedEnd <= position) {
                    return position;
                }
                return Math.Min(position + count, EstimatedEnd);
            }
            int start = Math.Max(position, StereoStart);
            int end = Math.Min(position + count, MixEnd);
            if (start >= end) return end;
            int copies = 2 / Channels;
            int dst = index + start - position;
            var source = Data.Buffer;
            // 单声道按立体声帧累加，只读取一次源样本。非对齐读和负位置沿用原来的整数除法。
            if (copies == 2 && start >= 0) {
                if ((start & 1) != 0) buffer[dst++] += source[start++ / 2 - Offset];
                int src = start / 2 - Offset;
                for (; start < end - 1; start += 2) {
                    float sample = source[src++];
                    buffer[dst++] += sample;
                    buffer[dst++] += sample;
                }
                if (start < end) buffer[dst] += source[src];
            } else if (copies == 1) {
                int src = start - Offset;
                AudioBuffer.Add(source.AsSpan(src, end - start), buffer.AsSpan(dst, end - start));
            } else {
                for (int i = start; i < end; ++i) buffer[dst++] += source[i / copies - Offset];
            }
            return end;
        }
    }

    /// <summary>
    /// 混音计划一次发布一个不可变快照。回调只读取一次根节点，不会混合两个版本的样本。
    /// </summary>
    public class SlotMixSource : ISignalSource
    {
        private volatile SlotIndex slots = SlotIndex.Empty;

        /// <summary>仅在外部读取整轨时展开快照，播放和逐句发布不生成整轨数组。</summary>
        public SampleSlot[] CurrentSlots => slots.GetSlots();

        /// <summary>按原混音顺序建立区间索引。</summary>
        public void SetSlots(SampleSlot[] newSlots) => slots = SlotIndex.Create(newSlots);

        /// <summary>在计划写锁内调用，只复制受影响的分块和到根节点的路径。</summary>
        internal void ReplaceSlots(int offset, ReadOnlySpan<SampleSlot> changes)
        {
            slots = slots.Replace(offset, changes);
        }

        public bool IsReady(int position, int count)
        {
            SlotIndex snapshot = slots;
            return snapshot.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int index, int count)
        {
            bool clear = false;
            return slots.Mix(position, buffer, index, count, ref clear);
        }

        /// <summary>仅供独占缓冲区的推子使用；没有 PCM 相交时不触碰缓冲区。</summary>
        internal int MixToScratch(int position, float[] buffer, int count, out bool silent)
        {
            silent = true;
            return slots.Mix(position, buffer, 0, count, ref silent);
        }
    }
}
