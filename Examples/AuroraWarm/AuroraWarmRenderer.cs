using System;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace AuroraWarm;

/// <summary>复用 Worldline-R 合成 Classic 声库，柔化高频，保持音高和乐句长度。</summary>
[RendererAttribute(AuroraWarmRenderer.Id, USingerType.Classic)]
public sealed class AuroraWarmRenderer : IRenderer
{
    internal const string Id = "Aurora Warm";
    private readonly WorldlineRenderer worldline = new(version: 10);

    /// <inheritdoc />
    public override string ToString() => Id;

    /// <inheritdoc />
    public USingerType SingerType => USingerType.Classic;

    /// <inheritdoc />
    public string ExpressionGraphSlot => worldline.ExpressionGraphSlot;

    /// <inheritdoc />
    public bool SupportsExpression(UExpressionDescriptor descriptor) => worldline.SupportsExpression(descriptor);

    /// <inheritdoc />
    public RenderResult Layout(RenderPhrase phrase) => worldline.Layout(phrase);

    /// <inheritdoc />
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => worldline.LoadRenderedPitch(phrase);

    /// <inheritdoc />
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
        worldline.GetSuggestedExpressions(singer, renderSettings);

    /// <summary>只处理当前乐句的副本；取消时按宿主约定返回布局，不发布部分音频。</summary>
    public async Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
        CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null)
    {
        if (cancellation.IsCancellationRequested)
        {
            return Layout(phrase);
        }

        var result = await worldline.Render(phrase, progress, trackNo, cancellation, isPreRender, renderEvents)
            .ConfigureAwait(false);
        if (cancellation.IsCancellationRequested || result.samples is not { Length: > 0 } source)
        {
            return Layout(phrase);
        }

        // 在 44.1 kHz 下将一阶低通与原声混合。滤波状态仅属于本次调用，支持并行渲染。
        float alpha = 1f - MathF.Exp(-2f * MathF.PI * 1800f / 44100f);
        float low = source[0];
        float[] output = new float[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            if ((i & 1023) == 0 && cancellation.IsCancellationRequested)
            {
                return Layout(phrase);
            }
            low += alpha * (source[i] - low);
            output[i] = 0.60f * source[i] + 0.40f * low;
        }
        result.samples = output;
        return result;
    }
}
