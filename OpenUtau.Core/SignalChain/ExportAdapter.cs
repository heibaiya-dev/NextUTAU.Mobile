using System;
using NAudio.Wave;

namespace OpenUtau.Core.SignalChain {
    public class ExportAdapter : ISampleProvider {
        private readonly WaveFormat waveFormat;
        private readonly ISignalSource source;
        private int position;

        public WaveFormat WaveFormat => waveFormat;

        public ExportAdapter(ISignalSource source) {
            waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            this.source = source;
        }

        public int Read(float[] buffer, int offset, int count) {
            // NAudio WaveBuffer 的 float[] 视图可能由 byte[] 承载，必须按浮点采样数清零。
            buffer.AsSpan(offset, count).Clear();
            if (!source.IsReady(position, count)) {
                throw new Exception("All sources must be ready when exporting.");
            } else {
                int pos = source.Mix(position, buffer, offset, count);
                int n = Math.Max(0, pos - position);
                position = pos;
                return n;
            }
        }
    }
}
