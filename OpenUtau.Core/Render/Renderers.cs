using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class RendererAttribute : Attribute {
        public RendererAttribute(string name, USingerType singerType) {
            Name = name;
            SingerType = singerType;
        }

        public string Name { get; }
        public USingerType SingerType { get; }
    }

    public static class Renderers {
        public const string CLASSIC = "CLASSIC";
        public const string WORLDLINE_R = "WORLDLINE-R";
        public const string WORLDLINE_R2 = "WORLDLINE-R2";
        public const string WORLDLINE_R11 = "WORLDLINE-R1.1";
        public const string ENUNU = "ENUNU";
        public const string VOGEN = "VOGEN";
        public const string DIFFSINGER = "DIFFSINGER";
        public const string VOICEVOX = "VOICEVOX";
        public const string NEUTRINO = "NEUTRINO";

        static readonly string[] classicRenderers = new[] { WORLDLINE_R, WORLDLINE_R11, WORLDLINE_R2, CLASSIC };
        static readonly string[] enunuRenderers = new[] { ENUNU };
        static readonly string[] vogenRenderers = new[] { VOGEN };
        static readonly string[] diffSingerRenderers = new[] { DIFFSINGER };
        static readonly string[] voicevoxRenderers = new[] { VOICEVOX };
        static readonly string[] neutrinoRenderers = new[] { NEUTRINO };
        static readonly string[] noRenderers = new string[0];
        static readonly HashSet<string> builtinRendererNames = new HashSet<string> {
            CLASSIC,
            WORLDLINE_R,
            WORLDLINE_R2,
            WORLDLINE_R11,
            ENUNU,
            VOGEN,
            DIFFSINGER,
            VOICEVOX,
            NEUTRINO,
        };

        sealed class RendererFactory {
            public Type type;
            public string name;
            public USingerType singerType;

            public IRenderer Create() {
                return Activator.CreateInstance(type) as IRenderer;
            }
        }

        static readonly object externalRenderersLock = new object();
        static readonly Dictionary<string, RendererFactory> externalRendererFactories = new Dictionary<string, RendererFactory>(StringComparer.Ordinal);
        static readonly Dictionary<USingerType, string[]> externalRenderersBySingerType = new Dictionary<USingerType, string[]>();
        static readonly Dictionary<string, IRenderer> platformRenderers = new(StringComparer.Ordinal);
        static readonly HashSet<string> registeredAssemblyKeys = new HashSet<string>(StringComparer.Ordinal);
        static bool initialAssemblyScanCompleted;

        /// <summary>只允许宿主提供的实例参与查找，不从工程中解析库路径，也不覆盖内置或托管渲染器。</summary>
        public static void SetPlatformRenderers(IEnumerable<IRenderer> renderers) {
            EnsureExternalRenderersLoaded();
            lock (externalRenderersLock) {
                platformRenderers.Clear();
                foreach (var renderer in renderers) {
                    string id = renderer.ToString();
                    if (string.IsNullOrWhiteSpace(id) || builtinRendererNames.Contains(id) || externalRendererFactories.ContainsKey(id)) continue;
                    platformRenderers.TryAdd(id, renderer);
                }
                RebuildExternalRendererListsNoLock();
            }
        }

        static Renderers() {
            AppDomain.CurrentDomain.AssemblyLoad += (_, args) => RegisterAssembly(args.LoadedAssembly);
        }

        public static string[] GetSupportedRenderers(USingerType singerType) {
            var builtin = GetBuiltinSupportedRenderers(singerType);
            var external = GetExternalSupportedRenderers(singerType);
            if (external.Length == 0) {
                return builtin;
            }
            return builtin.Concat(external).ToArray();
        }

        static string[] GetBuiltinSupportedRenderers(USingerType singerType) {
            switch (singerType) {
                case USingerType.Classic:
                    return classicRenderers;
                case USingerType.Enunu:
                    return enunuRenderers;
                case USingerType.Vogen:
                    return vogenRenderers;
                case USingerType.DiffSinger:
                    return diffSingerRenderers;
                case USingerType.Voicevox:
                    return voicevoxRenderers;
                case USingerType.Neutrino:
                    return neutrinoRenderers;
                default:
                    return noRenderers;
            }
        }

        public static List<string> getRendererOptions() {
            var options = new List<string> {
                WORLDLINE_R,
                WORLDLINE_R11,
                WORLDLINE_R2,
                CLASSIC
            };
            options.AddRange(GetExternalSupportedRenderers(USingerType.Classic));
            return options;
        }

        public static string GetDefaultRenderer(USingerType singerType) {
            if (singerType == USingerType.Classic && GetSupportedRenderers(singerType).Contains(Preferences.Default.DefaultRenderer)) {
                return Preferences.Default.DefaultRenderer;
            } else {
                return GetSupportedRenderers(singerType)[0];
            }
        }

        /// <summary>
        /// <see cref="IRenderer.ExpressionGraphSlot"/> of a renderer id; an unknown id is its own slot.
        /// </summary>
        public static string GetExpressionGraphSlot(string renderer) =>
            GetOrCreate(renderer)?.ExpressionGraphSlot ?? renderer;

        public static IRenderer CreateRenderer(string renderer) {
            if (IsPlatformId(renderer)) {
                lock (externalRenderersLock) if (platformRenderers.TryGetValue(renderer, out var tool)) return tool;
            }
            if (renderer == CLASSIC) {
                return new ClassicRenderer();
            } else if (renderer == WORLDLINE_R2) {
                return new WorldlineRenderer(version: 20);
            } else if (renderer == WORLDLINE_R11) {
                // Before the prefix match below, which maps any WORLDLINE-* to R1.
                return new WorldlineRenderer(version: 11);
            } else if (renderer?.StartsWith(WORLDLINE_R.Substring(0, 9)) ?? false) {
                return new WorldlineRenderer(version: 10);
            } else if (renderer == ENUNU) {
                return new Enunu.EnunuRenderer();
            } else if (renderer == VOGEN) {
                return new Vogen.VogenRenderer();
            } else if (renderer == DIFFSINGER) {
                return new DiffSinger.DiffSingerRenderer();
            } else if (renderer == VOICEVOX) {
                return new Voicevox.VoicevoxRenderer();
            } else if (renderer == NEUTRINO) {
                return new Neutrino.NeutrinoRenderer();
            }
            return TryCreateExternalRenderer(renderer);
        }

        static string[] GetExternalSupportedRenderers(USingerType singerType) {
            EnsureExternalRenderersLoaded();
            lock (externalRenderersLock) {
                if (externalRenderersBySingerType.TryGetValue(singerType, out var renderers)) {
                    return renderers;
                }
            }
            return noRenderers;
        }

        static IRenderer TryCreateExternalRenderer(string renderer) {
            if (string.IsNullOrEmpty(renderer)) {
                return null;
            }
            EnsureExternalRenderersLoaded();
            lock (externalRenderersLock) {
                if (!externalRendererFactories.TryGetValue(renderer, out var factory)) {
                    return null;
                }
                try {
                    return factory.Create();
                } catch {
                    return null;
                }
            }
        }

        static void EnsureExternalRenderersLoaded() {
            lock (externalRenderersLock) {
                if (initialAssemblyScanCompleted) {
                    return;
                }
                RegisterAssembliesNoLock(AppDomain.CurrentDomain.GetAssemblies());
                initialAssemblyScanCompleted = true;
            }
        }

        static void RegisterAssembly(Assembly assembly) {
            lock (externalRenderersLock) {
                RegisterAssemblyNoLock(assembly);
            }
        }

        static void RegisterAssembliesNoLock(IEnumerable<Assembly> assemblies) {
            foreach (var assembly in assemblies) {
                RegisterAssemblyNoLock(assembly);
            }
        }

        static void RegisterAssemblyNoLock(Assembly assembly) {
            if (assembly == null || assembly == typeof(Renderers).Assembly) {
                return;
            }
            var assemblyKey = GetAssemblyKey(assembly);
            if (string.IsNullOrEmpty(assemblyKey) || !registeredAssemblyKeys.Add(assemblyKey)) {
                return;
            }
            bool changed = false;
            foreach (var type in GetLoadableTypes(assembly)) {
                changed |= TryRegisterExternalRendererNoLock(type);
            }
            if (changed) {
                RebuildExternalRendererListsNoLock();
            }
        }

        static bool TryRegisterExternalRendererNoLock(Type type) {
            if (type.IsAbstract
                || !typeof(IRenderer).IsAssignableFrom(type)
                || type.GetConstructor(Type.EmptyTypes) == null) {
                return false;
            }
            var attr = type.GetCustomAttribute<RendererAttribute>();
            if (attr == null || string.IsNullOrWhiteSpace(attr.Name)) {
                return false;
            }
            if (builtinRendererNames.Contains(attr.Name) || externalRendererFactories.ContainsKey(attr.Name) || platformRenderers.ContainsKey(attr.Name)) {
                return false;
            }
            externalRendererFactories[attr.Name] = new RendererFactory {
                type = type,
                name = attr.Name,
                singerType = attr.SingerType,
            };
            return true;
        }

        static void RebuildExternalRendererListsNoLock() {
            externalRenderersBySingerType.Clear();
            var entries = externalRendererFactories.Values.Select(factory => (factory.singerType, factory.name))
                .Concat(platformRenderers.Select(pair => (pair.Value.SingerType, pair.Key)));
            foreach (var group in entries.GroupBy(entry => entry.Item1)) {
                externalRenderersBySingerType[group.Key] = [.. group.Select(entry => entry.Item2).OrderBy(name => name)];
            }
        }

        static string GetAssemblyKey(Assembly assembly) {
            try {
                string location = string.Empty;
                try {
                    if (!assembly.IsDynamic) {
                        location = assembly.Location ?? string.Empty;
                    }
                } catch {
                }
                return $"{assembly.FullName}|{location}|{assembly.ManifestModule.ModuleVersionId}";
            } catch {
                return assembly.FullName;
            }
        }

        static IEnumerable<Type> GetLoadableTypes(Assembly assembly) {
            try {
                return assembly.GetExportedTypes();
            } catch (ReflectionTypeLoadException e) {
                return e.Types.Where(type => type != null).Cast<Type>();
            } catch {
                return Enumerable.Empty<Type>();
            }
        }

        // One instance per renderer id. Renderers are stateless or globally
        // serialized (the static lockObj fields), so sharing an instance across
        // tracks is behaviourally identical to today while an undo/redo that
        // toggles the renderer no longer re-creates the pipeline object.
        static readonly ConcurrentDictionary<string, IRenderer> rendererCache =
            new ConcurrentDictionary<string, IRenderer>();

        static bool IsPlatformId(string id) => id?.EndsWith(".so", StringComparison.OrdinalIgnoreCase) == true;

        public static IRenderer GetOrCreate(string renderer) {
            // 宿主有自己的实例表；不在托管缓存中保留已卸载实例或安装前的空结果。
            if (IsPlatformId(renderer)) return CreateRenderer(renderer);
            return rendererCache.GetOrAdd(renderer ?? string.Empty, CreateRenderer);
        }

        readonly static ConcurrentDictionary<string, object> cacheLockMap
            = new ConcurrentDictionary<string, object>();

        public static object GetCacheLock(string key) {
            return cacheLockMap.GetOrAdd(key, _ => new object());
        }

        public static void ApplyDynamics(RenderPhrase phrase, RenderResult result) {
            const int interval = 5;
            if (phrase.dynamics == null || result.samples is not { Length: > 0 } samples) {
                return;
            }
            int startTick = phrase.position - phrase.leading;
            double startMs = result.positionMs - result.leadingMs;
            int startSample = 0;
            for (int i = 0; i < phrase.dynamics.Length && startSample < samples.Length; ++i) {
                int endTick = startTick + interval;
                double endMs = phrase.timeAxis.TickPosToMsPos(endTick);
                int endSample = Math.Clamp((int)((endMs - startMs) / 1000 * 44100), 0, samples.Length);
                float a = phrase.dynamics[i];
                float b = (i + 1) == phrase.dynamics.Length ? phrase.dynamics[i] : phrase.dynamics[i + 1];
                if (endSample > startSample && (a != 1f || b != 1f)) {
                    ApplyGain(samples.AsSpan(startSample, endSample - startSample), a, b);
                }
                startTick = endTick;
                startSample = endSample;
            }
        }

        /// <summary>恒定增益省去插值。渐变仍先乘再除，与逐样本参考实现保持相同的舍入顺序。</summary>
        private static void ApplyGain(Span<float> samples, float start, float end) {
            int i = 0;
            if (Vector.IsHardwareAccelerated) {
                int last = samples.Length - Vector<float>.Count;
                var gain = new Vector<float>(start);
                if (start == end) {
                    for (; i <= last; i += Vector<float>.Count) {
                        (new Vector<float>(samples[i..]) * gain).CopyTo(samples[i..]);
                    }
                } else {
                    var delta = new Vector<float>(end - start);
                    var length = new Vector<float>(samples.Length);
                    for (; i <= last; i += Vector<float>.Count) {
                        var offsets = new Vector<float>(i) + Vector<float>.Indices;
                        var gains = gain + delta * offsets / length;
                        (new Vector<float>(samples[i..]) * gains).CopyTo(samples[i..]);
                    }
                }
            }
            for (; i < samples.Length; i++) {
                samples[i] *= start + (end - start) * i / samples.Length;
            }
        }

        public static IReadOnlyList<IResampler> GetSupportedResamplers(IWavtool? wavtool) {
            if (wavtool is SharpWavtool || (wavtool != null && ToolsManager.Inst.IsPlatformWavtool(wavtool))) {
                return ToolsManager.Inst.Resamplers;
            } else {
                return ToolsManager.Inst.Resamplers
                    .Where(r => !(r is WorldlineResampler))
                    .ToArray();
            }
        }

        public static IReadOnlyList<IWavtool> GetSupportedWavtools(IResampler? resampler) {
            return ToolsManager.Inst.Wavtools;
        }
    }
}
