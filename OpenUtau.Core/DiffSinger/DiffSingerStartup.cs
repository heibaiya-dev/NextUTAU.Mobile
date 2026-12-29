using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>在首句内重叠独立模型的准备，不预渲染假乐句，不改动模型、步数或缓存键。</summary>
    internal static class DiffSingerStartup {
        /// <summary>调用方已持有乐句生命周期锁。只有后台线程强制使用 CPU，且不访问歌手会话。</summary>
        internal static VarianceResult? Prepare(DiffSingerSinger singer, RenderPhrase phrase, int varianceSteps, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            PerformanceProfile.SessionBudget budget = singer.BeginPhrase();
            if (budget.Level < 2 || Environment.ProcessorCount < 3 || !Onnx.IsCpuRunner()) return null;
            var memory = GC.GetGCMemoryInfo();
            if (memory.TotalAvailableMemoryBytes is > 0 and < 1_500_000_000 ||
                memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes) return null;

            lock (singer.SessionLock) {
                if (singer.acousticSession != null) return null;
                var config = singer.dsConfig;
                string path = Path.Combine(singer.Location, config.acoustic);
                var load = Task.Run(() => {
                    token.ThrowIfCancellationRequested();
                    var session = DiffSingerInference.Load(path, out ulong hash, cpuOnly: true, budget: budget);
                    return (session, hash);
                });
                try {
                    singer.getVocoder();
                    token.ThrowIfCancellationRequested();
                    if (varianceSteps > 0 && singer.HasVariancePredictor) {
                        return singer.GetVariancePredictorLocked()!.Process(phrase, varianceSteps, token);
                    }
                    return null;
                } finally {
                    // 取消或预测失败也必须接管已构造的原生会话，不允许任务越过 FreeMemory。
                    var (session, hash) = load.GetAwaiter().GetResult();
                    singer.acousticHash = hash;
                    singer.acousticSession = session;
                }
            }
        }
    }
}
