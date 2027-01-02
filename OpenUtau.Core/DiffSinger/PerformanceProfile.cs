using System;
using System.Globalization;
using System.IO;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>应用级调度偏好独立于工程、声库和音质设置。只在用户提交时发布新档位。</summary>
    public static class PerformanceProfile {
        private sealed record Selection(int Level, bool NeedsSetup);
        private static readonly object saveLock = new();
        private static volatile Selection current = Read();
        private static volatile int boostLimit = OperatingSystem.IsAndroid() ? 1 : 4;
        private static string FileName => Path.Combine(PathManager.Inst.DataPath, "performance-v53.txt");

        /// <summary>系统强制降至零档还需关闭内存池，与用户主动选择的节能档不同。</summary>
        internal readonly record struct SessionBudget(int Level, bool TrimMemory);

        /// <summary>每次进入模型工作边界读取一次；档位通知本身不访问任何原生会话。</summary>
        internal static SessionBudget CurrentBudget
        {
            get
            {
                int selected = Level;
                int level = selected == 4 ? boostLimit : selected;
                return new(level, selected == 4 && level == 0);
            }
        }

        /// <summary>Android 前台采样器发布临时上限；不在主线程重建或销毁推理会话。</summary>
        public static void SetBoostLimit(int limit) => boostLimit = Math.Clamp(limit, 0, 4);

        /// <summary>节能、普通、性能、狂暴和 AstraBoost 分别为 0 到 4。</summary>
        public static int Level => current.Level;

        /// <summary>取暖模式只放宽预渲染调度，不提升设备监测器给出的上限，也不申请 Root。</summary>
        internal static bool FullProjectBoost => Level == 4 && (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            && Util.Preferences.Default.FullProjectBoost;
        public static bool NeedsSetup => current.NeedsSetup;
        public static event Action<int>? Changed;
        public static event Action? BoostRequested;

        private static Selection Read() {
            try {
                if (File.Exists(FileName) && int.TryParse(File.ReadAllText(FileName), out int level) && level is >= 0 and <= 4) {
                    return new(level, false);
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Log.Warning(e, "Could not read performance profile");
            }
            return new(1, true);
        }

        /// <summary>原子写入档位。失败时返回 false，仍在本次运行中应用。</summary>
        public static bool Apply(int level) {
            if (level is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(level));
            bool changed, saved = false;
            lock (saveLock) {
                string temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try {
                    Directory.CreateDirectory(PathManager.Inst.DataPath);
                    File.WriteAllText(temp, level.ToString(CultureInfo.InvariantCulture));
                    File.Move(temp, FileName, true);
                    saved = true;
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    Log.Warning(e, "Could not persist performance profile");
                    try { File.Delete(temp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                }
                changed = level != current.Level;
                current = new(level, false);
            }
            if (changed) Changed?.Invoke(level);
            return saved;
        }

        /// <summary>跳过本次引导，不改变当前档位。</summary>
        public static void Dismiss() => Apply(Level);

        /// <summary>只有本次对话框中的主动勾选才会触发系统授权。不会记住或重放授权请求。</summary>
        public static void RequestRootBoost() {
            if (Level == 4) BoostRequested?.Invoke();
        }

        /// <summary>小型编码器单线程；扩散及声码器按可用核心逐级提高预算，为界面保留调度空间。</summary>
        internal static int Threads(DiffSingerInference.Workload workload, int level) {
            int cores = Environment.ProcessorCount;
            int requested = workload switch {
                DiffSingerInference.Workload.Linguistic => 1,
                DiffSingerInference.Workload.Predictor => level switch {
                    0 => 1,
                    1 => Math.Clamp(cores / 4, 1, 3),
                    2 => 3,
                    3 => 4,
                    _ => Math.Min(cores - 1, 8),
                },
                _ => level switch {
                    0 => 2,
                    1 => Math.Clamp(cores / 2, 1, 6),
                    2 => Math.Clamp(cores * 2 / 3, 2, 7),
                    3 => Math.Clamp(cores - 2, 2, 8),
                    _ => Math.Min(cores - 1, 12),
                },
            };
            return Math.Clamp(requested, 1, Math.Max(1, cores - 1));
        }
    }
}
