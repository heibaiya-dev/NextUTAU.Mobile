using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Classic {
    public class ToolsManager : SingletonBase<ToolsManager> {
        static object _locker = new object();

        private readonly List<IResampler> resamplers = new List<IResampler>();
        private readonly List<IWavtool> wavtools = new List<IWavtool>();
        private readonly Dictionary<string, IResampler> resamplersMap
            = new Dictionary<string, IResampler>();
        private readonly Dictionary<string, IWavtool> wavtoolsMap
            = new Dictionary<string, IWavtool>();
        private readonly HashSet<IResampler> platformResamplers = new();
        private readonly HashSet<IWavtool> platformWavtools = [];

        /// <summary>替换宿主提供的拼接器，保留内置工具和磁盘工具的优先级。</summary>
        public void SetPlatformWavtools(IEnumerable<IWavtool> tools) {
            lock (_locker) {
                foreach (var old in platformWavtools) {
                    wavtools.Remove(old);
                    wavtoolsMap.Remove(old.ToString());
                }
                platformWavtools.Clear();
                foreach (var tool in tools) {
                    if (!wavtoolsMap.TryAdd(tool.ToString(), tool)) continue;
                    wavtools.Add(tool);
                    platformWavtools.Add(tool);
                }
            }
        }

        internal bool IsPlatformWavtool(IWavtool tool) {
            lock (_locker) return platformWavtools.Contains(tool);
        }

        /// <summary>原子替换移动宿主提供的重采样器，内置工具和磁盘工具仍优先。</summary>
        public void SetPlatformResamplers(IEnumerable<IResampler> tools) {
            lock (_locker) {
                foreach (var old in platformResamplers) {
                    resamplers.Remove(old);
                    resamplersMap.Remove(old.ToString());
                }
                platformResamplers.Clear();
                foreach (var tool in tools) {
                    if (!resamplersMap.TryAdd(tool.ToString(), tool)) continue;
                    resamplers.Add(tool);
                    platformResamplers.Add(tool);
                }
            }
        }

        public List<IResampler> Resamplers {
            get {
                lock (_locker) {
                    return resamplers.ToList();
                }
            }
        }

        public List<IWavtool> Wavtools {
            get {
                lock (_locker) {
                    return wavtools.ToList();
                }
            }
        }

        IResampler LoadResampler(string filePath, string basePath) {
            if (!File.Exists(filePath)) {
                return null;
            }
            string ext = Path.GetExtension(filePath).ToLower();
            if ((OS.IsWindows() || !string.IsNullOrEmpty(Preferences.Default.WinePath)) && (ext == ".exe" || ext == ".bat")) {
                return new ExeResampler(filePath, basePath);
            } 
            if (!OS.IsWindows() && (ext == ".sh" || string.IsNullOrEmpty(ext))) {
                return new ExeResampler(filePath, basePath);
            }
            return null;
        }

        IWavtool LoadWavtool(string filePath, string basePath) {
            if (!File.Exists(filePath)) {
                return null;
            }
            string ext = Path.GetExtension(filePath).ToLower();
            if ((OS.IsWindows() || !string.IsNullOrEmpty(Preferences.Default.WinePath)) && (ext == ".exe" || ext == ".bat")) {
                return new ExeWavtool(filePath, basePath);
            } 
            if (!OS.IsWindows() && (ext == ".sh" || string.IsNullOrEmpty(ext))) {
                return new UnixWavtool(filePath, basePath);
            }
            return null;
        }

        public void Initialize() {
            lock (_locker) {
                SearchResamplers();
                SearchWavtools();
            }
        }

        public void SearchResamplers() {
            resamplers.Clear();
            resamplersMap.Clear();
            resamplers.Add(new WorldlineResampler());
            resamplers.Add(new HifisamplerResampler());
            var builtInNames = resamplers.Select(r => r.ToString()).ToHashSet();
            string basePath = PathManager.Inst.ResamplersPath;
            try {
                Directory.CreateDirectory(basePath);
                foreach (var file in Directory.EnumerateFiles(basePath, "*", new EnumerationOptions() {
                    RecurseSubdirectories = true
                })) {
                    var driver = LoadResampler(file, basePath);
                    if (driver == null) {
                        continue;
                    }
                    // A file named like a built-in resampler would replace it in resamplersMap.
                    if (builtInNames.Contains(driver.ToString())) {
                        Log.Warning($"Skipped resampler {file}: name conflict.");
                        continue;
                    }
                    resamplers.Add(driver);
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to search resamplers.");
                resamplers.Clear();
            }
            foreach (var resampler in resamplers) {
                resamplersMap[resampler.ToString()] = resampler;
            }
            foreach (var tool in platformResamplers) {
                if (resamplersMap.TryAdd(tool.ToString(), tool)) resamplers.Add(tool);
            }
        }

        public void SearchWavtools() {
            wavtools.Clear();
            wavtoolsMap.Clear();
            wavtools.Add(new SharpWavtool(true));
            wavtools.Add(new SharpWavtool(false));
            string basePath = PathManager.Inst.WavtoolsPath;
            try {
                Directory.CreateDirectory(basePath);
                foreach (var file in Directory.EnumerateFiles(basePath, "*", new EnumerationOptions() {
                    RecurseSubdirectories = true
                })) {
                    var driver = LoadWavtool(file, basePath);
                    if (driver != null) {
                        wavtools.Add(driver);
                    }
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to search resamplers.");
                wavtools.Clear();
            }
            foreach (var wavtool in wavtools) {
                wavtoolsMap[wavtool.ToString()] = wavtool;
            }
            foreach (var tool in platformWavtools) {
                if (wavtoolsMap.TryAdd(tool.ToString(), tool)) wavtools.Add(tool);
            }
        }

        public IResampler GetResampler(string name) {
            lock (_locker) {
                if (name != null && resamplersMap.TryGetValue(name, out var resampler)) {
                    return resampler;
                } else {
                    return resamplersMap[WorldlineResampler.name];
                }
            }
        }

        public IWavtool GetWavtool(string name) {
            lock (_locker) {
                if (name != null && wavtoolsMap.TryGetValue(name, out var wavtool)) {
                    return wavtool;
                } else {
                    return wavtoolsMap[SharpWavtool.nameConvergence];
                }
            }
        }
    }
}
