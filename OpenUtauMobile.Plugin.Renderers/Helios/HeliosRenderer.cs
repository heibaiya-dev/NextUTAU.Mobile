using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Classic.Helios;

/// <summary>直接读取传统音源并整句推理，按插件接口注册。</summary>

[Renderer("HELIOS", USingerType.Classic)]
public sealed class HeliosRenderer : IRenderer {
    public const string Version = "2.0";
    static readonly HashSet<string> supported = [
        Ustx.DYN, Ustx.PITD, Ustx.CLR, Ustx.CLRY, Ustx.XSY, Ustx.SHFT,
        Ustx.VEL, Ustx.VOL, Ustx.ATK, Ustx.DEC, Ustx.MODP, Ustx.ALT, Ustx.DIR,
        Ustx.GENC, Ustx.TENC, Ustx.BREC, Ustx.VOIC, "opec", Ustx.GRWC,
        HeliosControls.Nat, HeliosControls.Leg, HeliosControls.Art, HeliosControls.Neural,
    ];

    public USingerType SingerType => USingerType.Classic;
    public bool SupportsRenderPitch => false;
    public override string ToString() => "HELIOS";
    public bool SupportsExpression(UExpressionDescriptor descriptor) => supported.Contains(descriptor.abbr);
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;

    /// <summary>附加表情会同时写入普通工程曲线，供桌面端读取。</summary>
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) => [
        new("Helios natural pitch", HeliosControls.Nat, 0, 100, 35) { type = UExpressionType.Curve },
        new("Helios legato", HeliosControls.Leg, 0, 100, 65) { type = UExpressionType.Curve },
        new("Helios articulation", HeliosControls.Art, 0, 100, 75) { type = UExpressionType.Curve },
        new("Helios neural transition", HeliosControls.Neural, 0, 100, 55) { type = UExpressionType.Curve }
    ];

    public RenderResult Layout(RenderPhrase phrase) => new() {
        positionMs = phrase.positionMs,
        leadingMs = phrase.leadingMs,
        estimatedLengthMs = phrase.durationMs + phrase.leadingMs
    };

    /// <summary>准备模型、分析乐句并合成，取消时不落盘半成品。</summary>
    public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
            CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null) {
        var token = cancellation.Token;
        return Task.Run(async () => {
            var result = Layout(phrase);
            string info = $"Track {trackNo + 1}: Helios {Version} {string.Join(" ", phrase.phones.Select(p => p.phoneme))}";
            progress.Complete(0, info);
            try {
                token.ThrowIfCancellationRequested();
                double start = result.positionMs - result.leadingMs;
                int count = Math.Max(1, checked((int)Math.Round(result.estimatedLengthMs * HeliosSource.Rate / 1000)));
                HeliosUnit[] units = [.. phrase.phones.Select(p => HeliosUnit.FromPhone(p, start))];
                string path = HeliosCache.PhrasePath(phrase.hash, units);
                phrase.AddCacheFile(path);
                var samples = HeliosCache.Read(path, count);
                if (samples == null) {
                    if (units.Any(u => !u.Direct)) {
                        foreach (var id in new[] { OpenUtau.Core.Analysis.Hnsep.PackageId, HeliosVocoder.PackageId }) {
                            if (PackageManager.Inst.GetInstalledPath(id) == null) {
                                await ModelAssets.EnsureAsync(id, null, token);
                            }
                        }
                    }
                    // 纯直通音素和已有 Helios 缓存都不依赖运行库，保持原样。
                    if (HeliosRuntime.Unavailable && units.Any(u => !u.Direct))
                    {
                        return await HeliosRuntime.RenderAcoustic(phrase, progress, trackNo, cancellation,
                            isPreRender, renderEvents).ConfigureAwait(false);
                    }
                    var controls = HeliosControls.SamplePhrase(phrase, HeliosEngine.FrameCount(count));
                    var engine = new HeliosEngine(count, controls, token);
                    try
                    {
                        samples = engine.Render(units, file => HeliosCache.Source(file, token), (mel, f0) =>
                        {
                            var vocoder = HeliosVocoder.Instance;
                            new HifiSamplerConfig().Validate(vocoder.Config);
                            return vocoder.Synthesize(mel, f0);
                        });
                    }
                    catch (Exception error) when (Onnx.IsNativeLoadFailure(error))
                    {
                        return await HeliosRuntime.RenderAcoustic(phrase, progress, trackNo, cancellation,
                            isPreRender, renderEvents, error).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    HeliosCache.Write(path, samples, token);
                }
                token.ThrowIfCancellationRequested();
                result.samples = samples;
                Renderers.ApplyDynamics(phrase, result);
                progress.Complete(phrase.phones.Length, info);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            }
            return result;
        });
    }
}
