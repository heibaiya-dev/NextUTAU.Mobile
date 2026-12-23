using System;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>区分能显示的音高、可写表情和实际会读曲线的重采样器。</summary>
    public readonly record struct PitchCapabilities(bool SupportsPitd, bool SupportsTenc,
            bool ClassicPreview, bool ModelPitch, string TensionHint) {
        public const string ExternalHint = "当前外部重采样器不读取张力曲线。请切换到内置 Worldline、Hifisampler 或 Helios。";

        /// <summary>不载入模型，不启动重采样器。Classic 的独立音素设置仍由渲染器逐个处理。</summary>
        public static PitchCapabilities For(UProject project, UTrack track) {
            var renderer = track.RendererSettings?.Renderer;
            bool Available(string key) => track.TryGetExpDescriptor(project, key, out var descriptor)
                && descriptor.type == UExpressionType.Curve && renderer?.SupportsExpression(descriptor) == true
                && DiffSingerUtils.IsExpressionAvailable(track.Singer, key);
            bool pitch = Available(Expr.PITD);
            bool external = UsesExternalResampler(track);
            bool tension = !external && Available(Expr.TENC);
            return new(pitch, tension, pitch && renderer?.SingerType == USingerType.Classic,
                renderer?.SupportsRenderPitch == true, tension ? "" : external ? ExternalHint : "当前音源或渲染器不支持 TENC 张力曲线。");
        }

        /// <summary>显式名称优先，避免切换重采样器的瞬间仍使用上一次解析的对象。</summary>
        public static bool UsesExternalResampler(UTrack track) {
            var settings = track.RendererSettings;
            if (settings?.Renderer is not ClassicRenderer) return false;
            string? name = settings.resampler;
            if (settings.Resampler is { } resolved &&
                    (string.IsNullOrEmpty(name) || name == resolved.ToString()))
                return resolved is not (WorldlineResampler or HifisamplerResampler);
            return !string.IsNullOrEmpty(name) && !IsBuiltIn(name);
        }

        internal static bool IsBuiltIn(string name) =>
            name == WorldlineResampler.name || name == HifisamplerResampler.name;
    }
}
