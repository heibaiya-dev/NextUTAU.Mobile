using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Render {
    /// <summary>交叉合成的乐句缓存，按 PCM 大小和访问顺序淘汰。锁内不做渲染、解码或音频复制。</summary>
    internal sealed class CrossSynthCache(long byteBudget) {
        private readonly LinkedList<(string Key, float[] Audio)> order = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, float[] Audio)>> entries = new(StringComparer.Ordinal);
        private long retainedBytes;

        /// <summary>命中时只移动节点，已交给混音器的数组在淘汰后仍然有效。</summary>
        internal bool TryGetValue(string key, out float[] audio) {
            lock (order) {
                if (!entries.TryGetValue(key, out var node)) {
                    audio = [];
                    return false;
                }
                if (node != order.First) {
                    order.Remove(node);
                    order.AddFirst(node);
                }
                audio = node.Value.Audio;
                return true;
            }
        }

        /// <summary>超大乐句只交给当前调用方，避免一次写入挤掉全部短乐句。</summary>
        internal void Put(string key, float[] audio) {
            long bytes = audio.LongLength * sizeof(float);
            lock (order) {
                if (entries.Remove(key, out var previous)) {
                    order.Remove(previous);
                    retainedBytes -= previous.Value.Audio.LongLength * sizeof(float);
                }
                if (bytes == 0 || bytes > byteBudget) return;
                while (order.Last is { } oldest && (retainedBytes + bytes > byteBudget || order.Count >= 1024)) {
                    order.RemoveLast();
                    entries.Remove(oldest.Value.Key);
                    retainedBytes -= oldest.Value.Audio.LongLength * sizeof(float);
                }
                entries.Add(key, order.AddFirst((key, audio)));
                retainedBytes += bytes;
            }
        }
    }
}
