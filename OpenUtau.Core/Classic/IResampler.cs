using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Classic {
    /// <summary>允许长期运行的重采样器在停止或重新编辑时及时释放资源。</summary>
    public interface ICancellableResampler : IResampler {
        string RenderFile(ResamplerItem args, System.Threading.CancellationToken cancellation);
    }

    public interface IResampler {
        string FilePath { get; }
        bool NoWrapperScript { get; }
        float[] DoResampler(ResamplerItem args, ILogger logger);
        string DoResamplerReturnsFile(ResamplerItem args, ILogger logger);
        void CheckPermissions();
        ResamplerManifest Manifest {  get; }
        bool SupportsFlag(string abbr);
    }
}
