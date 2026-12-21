using System.Collections.Generic;

namespace OpenUtau.Core.SignalChain {
    public class WaveMix : ISignalSource {
        private readonly ISignalSource[] sources;

        public WaveMix(IEnumerable<ISignalSource> sources) {
            this.sources = [.. sources];
        }

        /// <summary>按轨道顺序检查，遇到未就绪的音源立即返回，音频回调不创建闭包。</summary>
        public bool IsReady(int position, int count) {
            foreach (ISignalSource source in sources)
            {
                if (!source.IsReady(position, count)) return false;
            }
            return true;
        }

        /// <summary>保留浮点累加顺序和第一路的实际结束位置（可以是负值）。</summary>
        public int Mix(int position, float[] buffer, int index, int count) {
            if (sources.Length == 0) return 0;
            int end = sources[0].Mix(position, buffer, index, count);
            for (int i = 1; i < sources.Length; i++)
            {
                int next = sources[i].Mix(position, buffer, index, count);
                if (next > end) end = next;
            }
            return end;
        }
    }
}
