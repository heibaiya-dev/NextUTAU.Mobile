using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using FftFlat;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Format;

namespace OpenUtau.Core.Assistant.Transcribe {
    /// <summary>Local two-stem MDX-Net inference. Only the model is fetched; no audio leaves the app.</summary>
    public static class VocalSeparationService {
        public static long ModelBytes => ModelCatalog.Get(ModelCatalog.Separation).Bytes;
        const int SampleRate = 44100, Hop = 1024, BinCount = 3072, FrameCount = 256;
        static string ModelPath => ModelAssets.GetPath(ModelCatalog.Separation);
        public static bool IsInstalled() => ModelAssets.IsReady(ModelCatalog.Separation);

        public static Task DownloadAsync(IProgress<double>? progress, CancellationToken token) =>
            ModelAssets.EnsureAsync(ModelCatalog.Separation, progress, token);

        // UVR metadata key 55657dd70583b0fedfba5f67df11d711 for the pinned file.
        const int FftSize = 6144;
        const float InstrumentalGain = 1.022f;

        public static Task SeparateAsync(string input, string destination, bool vocalsOnly, IProgress<double>? progress, CancellationToken token) =>
            SeparateModelAsync(ModelPath, input, destination, vocalsOnly, progress, token);

        internal static Task SeparateModelAsync(string model, string input, string destination, bool vocalsOnly,
                IProgress<double>? progress, CancellationToken token) =>
            Task.Run(() => Separate(model, input, destination, vocalsOnly, progress, token), token);

        static void Separate(string model, string input, string destination, bool vocalsOnly, IProgress<double>? progress, CancellationToken token) {
            if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(destination), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("输出文件不能覆盖源音频。");
            using var reader = Wave.OpenFile(input);
            if (reader.TotalTime > TimeSpan.FromMinutes(12)) throw new InvalidDataException("请先把音频切成 12 分钟以内的片段再分离。");
            ISampleProvider provider = reader.ToSampleProvider();
            if (provider.WaveFormat.SampleRate != SampleRate) provider = new WdlResamplingSampleProvider(provider, SampleRate);
            if (provider.WaveFormat.Channels == 1) provider = new MonoToStereoSampleProvider(provider);
            if (provider.WaveFormat.Channels != 2) throw new InvalidDataException("分离人声仅支持单声道或双声道音频。");
            using var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
            using var session = new InferenceSession(model, options);
            var (inputName, metadata) = session.InputMetadata.Single();
            int[] dimensions = metadata.Dimensions;
            if (dimensions.Length != 4 || dimensions[1] != 4 || dimensions[2] != BinCount || dimensions[3] != FrameCount)
                throw new InvalidDataException("此 ONNX 文件的输入形状与分离模型不符。");
            using var run = new RunOptions();
            using var abort = token.Register(() => run.Terminate = true);
            var codec = new SpectrumCodec(FftSize);
            int blockSize = Hop * (FrameCount - 1), margin = FftSize / 2;
            int useful = blockSize - 2 * margin;
            var wav = new float[blockSize * 2];
            var output = new float[useful * 2];
            // Reuse the inverse STFT buffers for the entire file. A song can contain hundreds
            // of model windows, each with a 12 MiB spectrum and ~4 MiB of scratch data.
            var instrumental = new float[blockSize * 2];
            var norm = new double[blockSize];
            var spec = new DenseTensor<float>(new[] { 1, 4, BinCount, FrameCount });
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var writer = new WaveFileWriter(temp, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2))) {
                    int buffered = ReadFully(provider, wav, margin * 2, (blockSize - margin) * 2);
                    double expected = Math.Max(1, reader.TotalTime.TotalSeconds * SampleRate * 2);
                    int written = 0;
                    while (buffered > 0) {
                        token.ThrowIfCancellationRequested();
                        int emitted = Math.Min(buffered, useful * 2);
                        // Silence does not need a model pass, and must remain silent.
                        if (wav.AsSpan().IndexOfAnyExcept(0f) < 0) Array.Clear(output, 0, emitted);
                        else {
                            codec.Analyze(wav, spec.Buffer.Span, token);
                            using var result = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, spec) }, session.OutputNames, run);
                            var prediction = result.First().AsTensor<float>();
                            if (prediction.Length != spec.Length) throw new InvalidDataException("分离模型输出形状无效。");
                            ReadOnlySpan<float> bins = prediction is DenseTensor<float> dense ? dense.Buffer.Span : prediction.ToArray();
                            codec.Synthesize(bins, instrumental, norm, token);
                            for (int i = 0; i < emitted; i++) {
                                float estimate = instrumental[margin * 2 + i] * InstrumentalGain;
                                output[i] = float.IsFinite(estimate) ? (vocalsOnly ? wav[margin * 2 + i] - estimate : estimate) : 0;
                            }
                        }
                        writer.WriteSamples(output, 0, emitted);
                        written += emitted;
                        if (written > 12 * 60 * SampleRate * 2) throw new InvalidDataException("音频超过 12 分钟。");
                        progress?.Report(Math.Min(.99, written / expected));
                        if (emitted < useful * 2) break;
                        Array.Copy(wav, useful * 2, wav, 0, margin * 4);
                        Array.Clear(wav, margin * 4, wav.Length - margin * 4);
                        int carry = buffered - useful * 2;
                        buffered = carry + ReadFully(provider, wav, margin * 2 + carry, wav.Length - margin * 2 - carry);
                    }
                    if (written == 0) throw new InvalidDataException("音频没有可用内容。");
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, destination, overwrite: true);
                progress?.Report(1);
            } catch (OnnxRuntimeException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static int ReadFully(ISampleProvider provider, float[] data, int offset, int count) {
            int total = 0;
            while (total < count) {
                int read = provider.Read(data, offset + total, count - total);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        sealed class SpectrumCodec(int size) {
            readonly ArbitraryFft fft = new(size);
            readonly Complex[] values = new Complex[size];
            readonly double[] window = Enumerable.Range(0, size).Select(i => .5 - .5 * Math.Cos(Math.Tau * i / size)).ToArray();
            static int Index(int c, int f, int t) => (c * BinCount + f) * FrameCount + t;
            public void Analyze(float[] samples, Span<float> spectrum, CancellationToken token) {
                int frames = samples.Length / 2;
                for (int c = 0; c < 2; c++) for (int t = 0; t < FrameCount; t++) {
                    token.ThrowIfCancellationRequested();
                    int offset = t * Hop - size / 2;
                    for (int i = 0; i < size; i++) {
                        int at = offset + i;
                        at = at < 0 ? -at : at >= frames ? 2 * frames - 2 - at : at;
                        values[i] = samples[2 * at + c] * window[i];
                    }
                    fft.Transform(values, inverse: false);
                    for (int f = 0; f < BinCount; f++) {
                        spectrum[Index(2 * c, f, t)] = f < 3 ? 0 : (float)values[f].Real;
                        spectrum[Index(2 * c + 1, f, t)] = f < 3 ? 0 : (float)values[f].Imaginary;
                    }
                }
            }
            public void Synthesize(ReadOnlySpan<float> spectrum, float[] output, double[] norm, CancellationToken token) {
                int frames = norm.Length;
                Array.Clear(output);
                Array.Clear(norm);
                for (int c = 0; c < 2; c++) for (int t = 0; t < FrameCount; t++) {
                    token.ThrowIfCancellationRequested();
                    Array.Clear(values);
                    for (int f = 0; f < BinCount; f++) {
                        var value = new Complex(spectrum[Index(2 * c, f, t)], spectrum[Index(2 * c + 1, f, t)]);
                        values[f] = f == 0 || f == size / 2 ? value.Real : value;
                        if (f != 0 && f != size / 2) values[size - f] = Complex.Conjugate(value);
                    }
                    fft.Transform(values, inverse: true);
                    int offset = t * Hop - size / 2;
                    for (int i = Math.Max(0, -offset); i < Math.Min(size, frames - offset); i++) {
                        int frame = offset + i;
                        output[frame * 2 + c] += (float)(values[i].Real * window[i]);
                        if (c == 0) norm[frame] += window[i] * window[i];
                    }
                }
                for (int i = 0; i < frames; i++) if (norm[i] > 1e-12) {
                    output[2 * i] /= (float)norm[i]; output[2 * i + 1] /= (float)norm[i];
                }
            }
        }

        // Bluestein transform for MDX's non-power-of-two FFT windows.
        internal sealed class ArbitraryFft {
            readonly FastFourierTransform fft;
            readonly Complex[] chirp, kernel, scratch;
            public ArbitraryFft(int n) {
                int m = 1;
                while (m < 2 * n - 1) m *= 2;
                chirp = new Complex[n]; kernel = new Complex[m]; scratch = new Complex[m]; fft = new(m);
                for (int i = 0; i < n; i++) {
                    chirp[i] = Complex.FromPolarCoordinates(1, -Math.PI * ((long)i * i % (2L * n)) / n);
                    kernel[i] = Complex.Conjugate(chirp[i]);
                    if (i > 0) kernel[m - i] = kernel[i];
                }
                fft.Forward(kernel);
            }
            public void Transform(Complex[] data, bool inverse) {
                Array.Clear(scratch);
                for (int i = 0; i < chirp.Length; i++) scratch[i] = (inverse ? Complex.Conjugate(data[i]) : data[i]) * chirp[i];
                fft.Forward(scratch);
                for (int i = 0; i < scratch.Length; i++) scratch[i] *= kernel[i];
                fft.Inverse(scratch);
                for (int i = 0; i < chirp.Length; i++) {
                    Complex value = scratch[i] * chirp[i];
                    data[i] = inverse ? Complex.Conjugate(value) / chirp.Length : value;
                }
            }
        }
    }
}
