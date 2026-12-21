using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Util
{
    /// <summary>
    /// 界面线程共享的分片音符索引。音符起点有序，终点未必有序，使用前缀最大终点
    /// 定位左边界，保留从视口外延伸进来的长音和重叠音。弱键不延长工程的生命周期。
    /// </summary>
    public sealed class NoteRangeIndex
    {
        private static readonly ConditionalWeakTable<UVoicePart, NoteRangeIndex> cache = new();
        private SortedSet<UNote>? source;
        private UNote[] ordered = [];
        private int[] maxEnds = [];
        private int count;

        /// <summary>分片内最低的 MIDI 音高。</summary>
        public int MinTone { get; private set; }

        /// <summary>分片内最高的 MIDI 音高。</summary>
        public int MaxTone { get; private set; }

        private NoteRangeIndex() { }

        /// <summary>仅在分片内容变化后首次绘制或命中测试时重建，连续编辑复用数组。</summary>
        public static NoteRangeIndex For(UVoicePart part)
        {
            NoteRangeIndex index = cache.GetValue(part, static _ => new NoteRangeIndex());
            if (!ReferenceEquals(index.source, part.notes) || index.count != part.notes.Count)
            {
                index.Rebuild(part.notes);
            }
            return index;
        }

        /// <summary>命令执行和撤销后、界面订阅者收到通知前，使受影响的分片失效。</summary>
        internal static void Invalidate(UCommand command)
        {
            if (command is LoadProjectNotification or ValidateProjectNotification)
            {
                cache.Clear();
                return;
            }
            UVoicePart? part = command switch
            {
                AddNoteCommand or RemoveNoteCommand or MoveNoteCommand or ResizeNoteCommand =>
                    ((NoteCommand)command).Part,
                ResizeVoicePartCommand resize => resize.part as UVoicePart,
                _ => null,
            };
            if (part != null && cache.TryGetValue(part, out NoteRangeIndex? index)) index.source = null;
        }

        private void Rebuild(SortedSet<UNote> notes)
        {
            int size = notes.Count;
            if (size > ordered.Length || size < ordered.Length / 4)
            {
                int capacity = size > ordered.Length ? Math.Max(size, ordered.Length * 2) : size;
                ordered = new UNote[capacity];
                maxEnds = new int[capacity];
            }
            else if (size < count)
            {
                Array.Clear(ordered, size, count - size);
            }
            int i = 0, end = int.MinValue;
            int low = int.MaxValue, high = int.MinValue;
            foreach (UNote note in notes)
            {
                ordered[i] = note;
                // 发布命令后才会校验最短时长，校验前的候选区间必须保守地覆盖这次修正。
                end = Math.Max(end, note.position + Math.Max(10, note.duration));
                maxEnds[i++] = end;
                low = Math.Min(low, note.tone);
                high = Math.Max(high, note.tone);
            }
            MinTone = low;
            MaxTone = high;
            count = size;
            source = notes;
        }

        /// <summary>包含两端的候选区间。调用方继续按各自的边界及重叠规则精确过滤。</summary>
        public ReadOnlySpan<UNote> Candidates(double left, double right)
        {
            int first = FirstPossibleEnd(left);
            int lo = first, hi = count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (ordered[mid].position <= right) lo = mid + 1;
                else hi = mid;
            }
            return ordered.AsSpan(first, lo - first);
        }

        /// <summary>音高取样优先使用终点不早于指定位置的第一个音符，越过片尾时取末音。</summary>
        public UNote? PitchNote(double tick)
        {
            for (int i = FirstPossibleEnd(tick); i < count; i++)
            {
                if (ordered[i].End >= tick) return ordered[i];
            }
            return count == 0 ? null : ordered[count - 1];
        }

        /// <summary>二分查找首个可能覆盖查询起点的音符。</summary>
        private int FirstPossibleEnd(double tick)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (maxEnds[mid] < tick) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }
}
