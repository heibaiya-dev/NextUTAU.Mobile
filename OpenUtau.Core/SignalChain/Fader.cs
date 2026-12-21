using System;

namespace OpenUtau.Core.SignalChain {
    public class Fader : ISignalSource {
        private readonly ISignalSource source;
        private float pan = 0;
        private float scale = 1;
        private float scaleTarget = 1;
        private float[] scaleBuffer = Array.Empty<float>();
        private float appliedPan = float.NaN;
        private float volumeLeft, volumeRight;
        private readonly bool balance;

        public Fader(ISignalSource source, bool balance = false) {
            this.source = source;
            this.balance = balance;
        }

        public float Scale {
            get => scaleTarget;
            set => scaleTarget = value;
        }

        public float Pan {
            get => pan;
            set => pan = value;
        }

        public void SetScaleToTarget() {
            scale = scaleTarget;
        }

        public bool IsReady(int position, int count) {
            return source.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int index, int count) {
            // 效果后的静音推子在稳态全开时为单位变换，不需要另一份中间音频。
            if (balance && pan == 0 && scale == 1 && scaleTarget == 1)
            {
                return source.Mix(position, buffer, index, count);
            }
            if (scaleBuffer.Length < count) {
                scaleBuffer = new float[count];
            }
            int ret;
            if (source is SlotMixSource slots)
            {
                ret = slots.MixToScratch(position, scaleBuffer, count, out bool silent);
                if (silent)
                {
                    // 静音区也必须推进尚未完成的推子渐变。
                    if (scale == scaleTarget) return ret;
                    Array.Clear(scaleBuffer, 0, count);
                }
            }
            else
            {
                Array.Clear(scaleBuffer, 0, count);
                ret = source.Mix(position, scaleBuffer, 0, count);
            }
            float blockPan = pan;
            if (blockPan != appliedPan)
            {
                appliedPan = blockPan;
                if (balance)
                {
                    float value = Math.Clamp(blockPan, -100, 100) / 100;
                    volumeLeft = Math.Min(1, 1 - value);
                    volumeRight = Math.Min(1, 1 + value);
                }
                else
                {
                    (volumeLeft, volumeRight) = MusicMath.PanToChannelVolumes(blockPan);
                }
            }
            if (scale == scaleTarget)
            {
                AudioBuffer.MixStereo(scaleBuffer.AsSpan(0, count), buffer.AsSpan(index, count),
                    scale, volumeLeft, volumeRight);
                return ret;
            }
            for (int i = 0; i < count; ++i) {
                if (scaleTarget > scale) {
                    scale = Math.Min(scaleTarget, scale + 0.0005f);
                } else if (scaleTarget < scale) {
                    scale = Math.Max(scaleTarget, scale - 0.0005f);
                }
                buffer[index + i] += scaleBuffer[i] * scale * (i % 2 == 0 ? volumeLeft : volumeRight);
            }
            return ret;
        }
    }
}
