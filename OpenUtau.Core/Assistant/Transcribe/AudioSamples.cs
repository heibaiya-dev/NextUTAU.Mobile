using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;
using Serilog;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>
    /// 音频解码 / 重采样失败时抛出。消息直接面向用户，因此统一使用中文，
    /// 由 <see cref="RmvpeTranscribeEngine"/> 转成 <c>AssistantTranscribeResult.Ok=false</c>。
    /// </summary>
    public sealed class TranscribeAudioException : Exception {
        public TranscribeAudioException(string message) : base(message) { }
        public TranscribeAudioException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// 一段可直接喂给 RMVPE 的单声道音频。
    /// <para>
    /// 只负责“把任意音频文件变成 RMVPE 需要的采样率”：解码走项目现有的
    /// <c>OpenUtau.Core.Format.Wave.OpenFile</c>（wav / mp3 / flac / ogg-vorbis / ogg-opus / aiff / m4a），
    /// 声道在读取时平均成单声道，重采样用本文件内的 Lanczos 多相表实现，不引入新依赖。
    /// </para>
    /// </summary>
    public sealed class AudioSamples {
        /// <summary>RMVPE 的固定输入采样率（见 Rmvpe.cs 的 SampleRate 常量）。</summary>
        public const int RmvpeSampleRate = 16000;

        /// <summary>单声道 float 采样，取值约在 [-1, 1]。</summary>
        public float[] Mono { get; }

        /// <summary><see cref="Mono"/> 的采样率。</summary>
        public int SampleRate { get; }

        public double DurationSeconds => SampleRate <= 0 ? 0 : (double)Mono.Length / SampleRate;

        AudioSamples(float[] mono, int sampleRate) {
            Mono = mono;
            SampleRate = sampleRate;
        }

        static readonly string[] SupportedExtensions = {
            ".wav", ".wave", ".mp3", ".flac", ".ogg", ".opus", ".aif", ".aiff", ".aifc", ".m4a", ".mp4",
        };

        /// <summary>
        /// 解码 <paramref name="path"/> 并重采样到 <paramref name="targetSampleRate"/>（默认 16 kHz）。
        /// 文件缺失、格式不支持、解码中途失败都会抛出 <see cref="TranscribeAudioException"/>。
        /// </summary>
        public static AudioSamples Load(string path, CancellationToken cancellationToken,
                int targetSampleRate = RmvpeSampleRate) {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) {
                throw new TranscribeAudioException("没有指定音频文件路径。");
            }
            if (!File.Exists(path)) {
                throw new TranscribeAudioException($"音频文件不存在：{path}");
            }
            if (targetSampleRate <= 0) {
                throw new TranscribeAudioException($"非法的目标采样率：{targetSampleRate}");
            }
            var (mono, sourceRate) = DecodeToMono(path, cancellationToken);
            if (mono.Length == 0) {
                throw new TranscribeAudioException($"音频解码结果为空，可能是空文件或损坏文件：{path}");
            }
            if (sourceRate == targetSampleRate) {
                return new AudioSamples(mono, sourceRate);
            }
            var resampled = LanczosResampler.Resample(mono, sourceRate, targetSampleRate, cancellationToken);
            Log.Debug("音频重采样 {Source}Hz -> {Target}Hz，{SourceLength} -> {TargetLength} 采样",
                sourceRate, targetSampleRate, mono.Length, resampled.Length);
            return new AudioSamples(resampled, targetSampleRate);
        }

        static (float[] mono, int sampleRate) DecodeToMono(string path, CancellationToken cancellationToken) {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (Array.IndexOf(SupportedExtensions, extension) < 0) {
                throw new TranscribeAudioException(
                    $"不支持的音频格式“{extension}”：{path}\n支持 wav / mp3 / flac / ogg / opus / aiff / m4a。");
            }
            WaveStream stream;
            try {
                stream = Format.Wave.OpenFile(path);
            } catch (FileNotFoundException e) {
                throw new TranscribeAudioException($"音频文件不存在：{path}", e);
            } catch (Exception e) {
                throw new TranscribeAudioException($"无法打开音频文件：{path}\n{e.Message}", e);
            }
            try {
                using (stream) {
                    return DecodeStream(stream, path, cancellationToken);
                }
            } catch (OperationCanceledException) {
                throw;
            } catch (TranscribeAudioException) {
                throw;
            } catch (Exception e) {
                throw new TranscribeAudioException($"音频解码失败：{path}\n{e.Message}", e);
            }
        }

        static (float[] mono, int sampleRate) DecodeStream(WaveStream stream, string path,
                CancellationToken cancellationToken) {
            int channels = Math.Max(1, stream.WaveFormat.Channels);
            int sampleRate = stream.WaveFormat.SampleRate;
            if (sampleRate <= 0) {
                throw new TranscribeAudioException($"音频文件采样率无效：{path}");
            }
            ISampleProvider provider;
            try {
                provider = stream.ToSampleProvider();
            } catch (Exception e) {
                throw new TranscribeAudioException($"音频格式无法转换为浮点采样：{path}\n{e.Message}", e);
            }
            // 预估长度只用于预分配；不可靠时退化成按块增长，不会影响正确性。
            // 上限 3000 万帧（约 120 MB）避免损坏的长文件头直接吃掉内存。
            long estimatedFrames = 0;
            try {
                if (stream.Length > 0 && stream.WaveFormat.BlockAlign > 0) {
                    estimatedFrames = stream.Length / stream.WaveFormat.BlockAlign;
                }
            } catch (NotSupportedException) {
                // 有些流不支持 Length，忽略。
            }
            int capacity = estimatedFrames > 0 && estimatedFrames < 30_000_000
                ? (int)estimatedFrames : 1 << 16;
            var result = new List<float>(capacity);
            var buffer = new float[16384 * channels];
            int read;
            while ((read = provider.Read(buffer, 0, buffer.Length)) > 0) {
                cancellationToken.ThrowIfCancellationRequested();
                int frames = read / channels;
                if (channels == 1) {
                    for (int i = 0; i < frames; i++) {
                        result.Add(buffer[i]);
                    }
                } else {
                    for (int i = 0; i < frames; i++) {
                        int offset = i * channels;
                        float sum = 0;
                        for (int channel = 0; channel < channels; channel++) {
                            sum += buffer[offset + channel];
                        }
                        result.Add(sum / channels);
                    }
                }
            }
            return (result.ToArray(), sampleRate);
        }
    }

    /// <summary>
    /// 定长多相 Lanczos（a = 3）重采样。相位量化成 512 张权重表，
    /// 逐输出点只做 6 次乘加，4 分钟音频在毫秒级完成；
    /// 相比线性插值，降采样时的抗混叠明显更好，f0 跟踪不会把镜像频率当成高音。
    /// </summary>
    internal static class LanczosResampler {
        const int Taps = 6;
        const int PhaseCount = 512;
        const double Support = 3.0;
        static readonly double[] weights = BuildWeights();

        static double[] BuildWeights() {
            var table = new double[PhaseCount * Taps];
            for (int phase = 0; phase < PhaseCount; phase++) {
                double fraction = (double)phase / PhaseCount;
                double sum = 0;
                for (int tap = 0; tap < Taps; tap++) {
                    double x = fraction - (tap - 2);
                    double w = Sinc(x) * Sinc(x / Support);
                    table[phase * Taps + tap] = w;
                    sum += w;
                }
                if (Math.Abs(sum) > 1e-12) {
                    for (int tap = 0; tap < Taps; tap++) {
                        table[phase * Taps + tap] /= sum;
                    }
                }
            }
            return table;
        }

        static double Sinc(double x) {
            if (Math.Abs(x) < 1e-9) {
                return 1.0;
            }
            double arg = Math.PI * x;
            return Math.Sin(arg) / arg;
        }

        public static float[] Resample(float[] input, int sourceRate, int targetRate,
                CancellationToken cancellationToken) {
            if (input.Length == 0 || sourceRate == targetRate) {
                return input;
            }
            double step = (double)sourceRate / targetRate;
            int length = (int)Math.Max(1, Math.Floor(input.Length / step));
            var output = new float[length];
            int last = input.Length - 1;
            for (int i = 0; i < length; i++) {
                if ((i & 0x3FFF) == 0) {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                double center = i * step;
                int baseIndex = (int)Math.Floor(center);
                double fraction = center - baseIndex;
                int phase = (int)(fraction * PhaseCount);
                if (phase >= PhaseCount) {
                    phase = PhaseCount - 1;
                }
                int weightBase = phase * Taps;
                double sum = 0;
                for (int tap = 0; tap < Taps; tap++) {
                    int index = baseIndex + tap - 2;
                    if (index < 0) {
                        index = 0;
                    } else if (index > last) {
                        index = last;
                    }
                    sum += input[index] * weights[weightBase + tap];
                }
                output[i] = (float)sum;
            }
            return output;
        }
    }
}
