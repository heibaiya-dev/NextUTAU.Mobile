using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Classic;

/// <summary>原生整句渲染器。每次调用使用独立文件，不把中断或失败的波形留在缓存中。</summary>
internal sealed class NativeRenderer(string id, string path) : IRenderer
{
    private readonly ClassicRenderer classic = new();
    public USingerType SingerType => USingerType.Classic;
    public bool SupportsRenderPitch => false;
    public bool SupportsExpression(UExpressionDescriptor descriptor) => classic.SupportsExpression(descriptor);
    public RenderResult Layout(RenderPhrase phrase) => classic.Layout(phrase);
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null!;
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings settings) => [];
    public override string ToString() => id;

    /// <summary>输出包含先行时间的干声，由宿主统一应用力度曲线。</summary>
    public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation,
        bool isPreRender = false, RenderPhraseEvents? renderEvents = null)
    {
        CancellationToken token = cancellation.Token;
        return Task.Run(() =>
        {
            string input = Path.Combine(PathManager.Inst.CachePath, $"phrase-{Guid.NewGuid():N}.json");
            string output = Path.ChangeExtension(input, ".wav");
            try
            {
                NativeArguments.WritePhrase(input, phrase);
                NativeTool.Run(path, "renderer", [input, output], token);
                NativeTool.CheckOutput(output);
                using var stream = Wave.OpenFile(output);
                RenderResult result = Layout(phrase);
                result.samples = Wave.GetMonoSamples(stream);
                token.ThrowIfCancellationRequested();
                Renderers.ApplyDynamics(phrase, result);
                progress.Complete(phrase.phones.Length, $"Track {trackNo + 1}: {id}");
                return result;
            }
            finally
            {
                File.Delete(input);
                File.Delete(output);
            }
        }, token);
    }
}
