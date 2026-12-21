using System;
using System.Threading;

namespace OpenUtau.Core.SignalChain
{
    /// <summary>
    /// 按混音顺序分块的不可变区间树。每个节点记录整个子树的时间包围区间，
    /// 因此片段乱序、长伴奏覆盖多个乐句时也无需按时间重排或改变浮点累加顺序。
    /// </summary>
    internal sealed class SlotIndex
    {
        private const int BlockSize = 16;
        internal static readonly SlotIndex Empty = new(Array.Empty<SampleSlot>());

        private readonly SlotIndex? left, right;
        private readonly SampleSlot[]? block;
        private readonly int count;
        private readonly int firstStart = int.MaxValue, lastEnd = int.MinValue;
        private readonly int pendingStart = int.MaxValue, pendingEnd = int.MinValue;
        private readonly bool hasSilence;
        private SampleSlot[]? flatView;

        private SlotIndex(SampleSlot[] block)
        {
            this.block = block;
            count = block.Length;
            foreach (SampleSlot slot in block)
            {
                firstStart = Math.Min(firstStart, slot.StereoStart);
                lastEnd = Math.Max(lastEnd, slot.MixEnd);
                if (slot.Data == null)
                {
                    hasSilence = true;
                    lastEnd = Math.Max(lastEnd, slot.StereoStart);
                }
                if (slot.State == SlotState.Pending)
                {
                    pendingStart = Math.Min(pendingStart, slot.StereoStart);
                    pendingEnd = Math.Max(pendingEnd, slot.EstimatedEnd);
                }
            }
        }

        private SlotIndex(SlotIndex left, SlotIndex right)
        {
            this.left = left;
            this.right = right;
            count = left.count + right.count;
            firstStart = Math.Min(left.firstStart, right.firstStart);
            lastEnd = Math.Max(left.lastEnd, right.lastEnd);
            pendingStart = Math.Min(left.pendingStart, right.pendingStart);
            pendingEnd = Math.Max(left.pendingEnd, right.pendingEnd);
            hasSilence = left.hasSilence || right.hasSilence;
        }

        internal static SlotIndex Create(SampleSlot[] slots)
        {
            if (slots.Length == 0) return Empty;
            if (slots.Length <= BlockSize) return new SlotIndex(slots);
            return Build(slots);
        }

        private static SlotIndex Build(ReadOnlySpan<SampleSlot> slots)
        {
            if (slots.Length <= BlockSize) return new SlotIndex([.. slots]);
            int mid = slots.Length / 2;
            return new SlotIndex(Build(slots[..mid]), Build(slots[mid..]));
        }

        /// <summary>发布前复制变化的区间。旧节点仍可供上一轮音频回调使用。</summary>
        internal SlotIndex Replace(int offset, ReadOnlySpan<SampleSlot> changes)
        {
            if (block != null)
            {
                SampleSlot[] next = (SampleSlot[])block.Clone();
                changes.CopyTo(next.AsSpan(offset));
                return new SlotIndex(next);
            }
            int split = left!.count - offset;
            if (split <= 0) return new SlotIndex(left, right!.Replace(-split, changes));
            if (split >= changes.Length) return new SlotIndex(left.Replace(offset, changes), right!);
            return new SlotIndex(left.Replace(offset, changes[..split]), right!.Replace(0, changes[split..]));
        }

        /// <summary>外部需要平面数组时按快照缓存，音频线程不走此路径。</summary>
        internal SampleSlot[] GetSlots()
        {
            if (block != null) return block;
            SampleSlot[]? view = Volatile.Read(ref flatView);
            if (view != null) return view;
            view = new SampleSlot[count];
            CopyTo(view);
            return Interlocked.CompareExchange(ref flatView, view, null) ?? view;
        }

        private void CopyTo(Span<SampleSlot> destination)
        {
            if (block != null)
            {
                block.AsSpan().CopyTo(destination);
                return;
            }
            left!.CopyTo(destination);
            right!.CopyTo(destination[left.count..]);
        }

        /// <summary>无等待槽位的子树直接通过。只检查可能与本次读取相交的等待窗口。</summary>
        internal bool IsReady(int position, int length)
        {
            if (position >= pendingEnd || position + length <= pendingStart) return true;
            if (block == null)
            {
                return left!.IsReady(position, length) && right!.IsReady(position, length);
            }
            foreach (SampleSlot slot in block)
            {
                if (!slot.IsReady(position, length)) return false;
            }
            return true;
        }

        /// <summary>跳过窗口外的整棵子树，返回值仍等于逐槽 Mix 结束位置的最大值。</summary>
        internal int Mix(int position, float[] buffer, int index, int length, ref bool clear)
        {
            if (count == 0) return 0;
            if (position + length <= firstStart) return position + length;
            // 已结束的 PCM 返回实际尾点，已结束的等待或失败槽位返回当前位置。
            if (position >= lastEnd) return hasSilence ? position : lastEnd;
            if (block == null)
            {
                int a = left!.Mix(position, buffer, index, length, ref clear);
                int b = right!.Mix(position, buffer, index, length, ref clear);
                return Math.Max(a, b);
            }
            int end = int.MinValue;
            foreach (SampleSlot slot in block)
            {
                if (clear && slot.Data != null && position < slot.MixEnd && position + length > slot.StereoStart)
                {
                    buffer.AsSpan(index, length).Clear();
                    clear = false;
                }
                end = Math.Max(end, slot.Mix(position, buffer, index, length));
            }
            return end;
        }
    }
}
