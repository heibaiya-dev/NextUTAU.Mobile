using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>变长乐句的模型加载、结果所有权与 DirectML 内存不足时的单次恢复。</summary>
    internal static class DiffSingerInference {
        private static int reported;

        /// <summary>按乐句内的计算规模区分音素编码、参数预测与大卷积网络。</summary>
        internal enum Workload { Linguistic, Predictor, Render }

        /// <summary>仅限制用户设置的整步输入，实时音高的浅扩散小数与旧模型速度换算保持原样。</summary>
        internal static int SamplingSteps(int value) => Math.Clamp(value, 1, 2500);

        /// <summary>分块读取模型计算原有缓存键，避免同时持有整个模型的托管和原生副本。</summary>
        internal static InferenceSession Load(string path, out ulong hash,
                Workload workload = Workload.Render, bool cpuOnly = false, PerformanceProfile.SessionBudget? budget = null) {
            using var model = File.OpenRead(path);
            using var digest = new RenderHashStream();
            model.CopyTo(digest);
            hash = digest.Digest();
            return CreateSession(path, workload, cpuOnly, budget);
        }

        /// <summary>仅调整 CPU 会话，硬件后端维持各平台已有的创建与回退逻辑。</summary>
        internal static InferenceSession CreateSession(string path, Workload workload, bool cpuOnly = false,
                PerformanceProfile.SessionBudget? budget = null)
        {
            if (!cpuOnly && !Onnx.IsCpuRunner()) return Onnx.getInferenceSession(path);
            using var options = new SessionOptions();
            Configure(options, workload, budget ?? PerformanceProfile.CurrentBudget);
            return new InferenceSession(path, options);
        }

        /// <summary>保留单次推理内部的自旋，结束后立刻让出核心，不与下一阶段争用。</summary>
        private static void Configure(SessionOptions options, Workload workload, PerformanceProfile.SessionBudget budget)
        {
            options.AddSessionConfigEntry("session.force_spinning_stop", "1");
            int level = budget.Level;
            options.IntraOpNumThreads = PerformanceProfile.Threads(workload, level);
            if (level == 0) {
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                if (budget.TrimMemory) {
                    // 系统内存或温控告急时，避免会话长期保留最长乐句的临时张量。
                    options.EnableCpuMemArena = false;
                    options.EnableMemoryPattern = false;
                }
            } else if (level == 4 && options.IntraOpNumThreads > 1) {
                // 大小核按完成速度领取递减的计算块；限制空转时间，避免抢占界面和音频线程。
                options.AddSessionConfigEntry("session.dynamic_block_base", "4");
                options.AddSessionConfigEntry("session.intra_op.spin_duration_us", "100");
            }
        }

        /// <summary>只认 DirectML 的实际分配错误。模型格式、形状、算子错误及其它后端继续原样报告。</summary>
        internal static bool IsDirectMlMemoryError(OnnxRuntimeException failure) {
            var message = failure.Message;
            bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
            return (Has("DmlExecutionProvider") || Has("DirectML") || Has(@"\providers\dml\") || Has("/providers/dml/")) &&
                (Has("8007000E") || Has("E_OUTOFMEMORY") || Has("out of memory") ||
                 Has("failed to allocate memory") || Has("not enough memory") ||
                 failure.HResult == unchecked((int)0x8007000E));
        }

        /// <summary>让已过期的预渲染在算子之间退出，尽早让出歌手锁。终止标志仅属于本次调用。</summary>
        internal static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunModel(
                InferenceSession model, List<NamedOnnxValue> inputs, CancellationToken token) {
            if (!token.CanBeCanceled) return model.Run(inputs);
            token.ThrowIfCancellationRequested();
            using var options = new RunOptions();
            // 先注销并等待进行中的回调，再释放原生 RunOptions。
            using var registration = token.UnsafeRegister(static state => ((RunOptions)state!).Terminate = true, options);
            try {
                return model.Run(inputs, model.OutputNames, options);
            } catch (OnnxRuntimeException) when (token.IsCancellationRequested) {
                throw new OperationCanceledException(token);
            }
        }

        /// <summary>缓存命中直接使用托管张量。未命中时在释放原生结果前完成拷贝及缓存写入。</summary>
        internal static T Run<T>(DiffSingerSinger singer, DsVocoder? vocoder, InferenceSession model,
                List<NamedOnnxValue> inputs, DiffSingerCache? cache, RenderPhrase phrase,
                int frames, CancellationToken token, Func<Tensor<float>, bool, T> materialize) {
            token.ThrowIfCancellationRequested();
            var cached = cache?.Load();
            if (cached != null) {
                token.ThrowIfCancellationRequested();
                return materialize(cached.First().AsTensor<float>(), true);
            }
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs;
            bool recovered = false;
            lock (singer.SessionLock) {
                token.ThrowIfCancellationRequested();
                try {
                    outputs = RunModel(model, inputs, token);
                } catch (OnnxRuntimeException failure) when (IsDirectMlMemoryError(failure)) {
                    outputs = Recover(singer, vocoder, model, inputs, frames, token, failure);
                    recovered = true;
                } catch (Exception error) when (error is not OperationCanceledException) {
                    Log.Error(error, "DiffSinger {Stage} ONNX failed for phrase {Hash:x16}",
                        vocoder == null ? "acoustic" : "vocoder", phrase.hash);
                    try { cache?.Delete(); } catch (IOException) { }
                    throw;
                }
            }
            using (outputs) {
                token.ThrowIfCancellationRequested();
                T value = materialize(outputs.First().AsTensor<float>(), false);
                if (cache != null) {
                    cache.Save([.. outputs]);
                    phrase.AddCacheFile(cache.Filename);
                }
                if (recovered) ReportRecovery();
                return value;
            }
        }

        /// <summary>在歌手模型锁与 DirectML 串行作用域内，仅替换失败的那一个模型。CPU 也失败时保留两份诊断。</summary>
        private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Recover(
                DiffSingerSinger singer, DsVocoder? vocoder, InferenceSession failed,
                List<NamedOnnxValue> inputs, int frames, CancellationToken token, OnnxRuntimeException error) {
            bool acoustic = vocoder == null;
            string stage = acoustic ? "acoustic" : "vocoder";
            if (acoustic ? !ReferenceEquals(singer.acousticSession, failed)
                         : !ReferenceEquals(singer.vocoder, vocoder) || !ReferenceEquals(vocoder!.session, failed)) {
                throw new InvalidOperationException("DiffSinger 模型已更换，请重新渲染。", error);
            }
            // 先移出缓存再释放。取消、模型变动或构造失败时，后续乐句不会取到已释放的会话。
            if (acoustic) singer.acousticSession = null!;
            else singer.vocoder = null!;
            failed.Dispose();
            token.ThrowIfCancellationRequested();
            Log.Warning(error,
                "DiffSinger {Stage}: DirectML allocation failed for {Frames} frames. Working set {WorkingMiB} MiB, managed {ManagedMiB} MiB. Retrying this model on CPU.",
                stage, frames, Environment.WorkingSet >> 20, GC.GetTotalMemory(false) >> 20);
            string path = acoustic ? Path.Combine(singer.Location, singer.dsConfig.acoustic)
                : Path.Combine(vocoder!.Location, vocoder.config.model);
            ulong expected = acoustic ? singer.acousticHash : vocoder!.hash;
            using var file = File.OpenRead(path);
            using var digest = new RenderHashStream();
            file.CopyTo(digest);
            if (expected != digest.Digest())
                throw new IOException("DiffSinger 模型文件在渲染时发生变化，请重新加载声库。", error);
            token.ThrowIfCancellationRequested();

            InferenceSession? cpu = null;
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? outputs = null;
            try {
                using var options = new SessionOptions {
                    EnableCpuMemArena = false, EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                };
                Configure(options, Workload.Render, singer.RenderBudget);
                cpu = new InferenceSession(path, options);
                token.ThrowIfCancellationRequested();
                outputs = RunModel(cpu, inputs, token);
                token.ThrowIfCancellationRequested();
                if (acoustic) singer.acousticSession = cpu;
                else {
                    vocoder!.session = cpu;
                    singer.vocoder = vocoder;
                }
                cpu = null;
                var result = outputs;
                outputs = null;
                return result;
            } catch (Exception retry) when (retry is not OperationCanceledException) {
                token.ThrowIfCancellationRequested();
                throw new AggregateException(
                    $"DiffSinger {stage} ({frames} frames): DirectML memory allocation and CPU retry both failed. {retry.Message}",
                    error, retry);
            } finally {
                outputs?.Dispose();
                cpu?.Dispose();
            }
        }

        /// <summary>恢复成功只提示一次。不会写入推理后端偏好或更改其它歌手的会话。</summary>
        private static void ReportRecovery() {
            if (Interlocked.Exchange(ref reported, 1) != 0) return;
            const string message = "DiffSinger ran out of DirectML memory. The affected model is now running on CPU.";
            DocManager.Inst.PostOnUIThread?.Invoke(() => DocManager.Inst.ExecuteCmd(
                new ToastNotification("MainWindow", message, "errors.diffsinger.dmlmemory") { durationSec = 9 }));
        }

        /// <summary>磁盘缓存每次反序列化都产生独立张量；原生输出则必须在释放前复制。</summary>
        internal static Tensor<float> ReadMel(Tensor<float> output, bool fromCache) => fromCache ? output : output.Clone();

        /// <summary>仅用于独占的托管张量。切片、非连续或外部缓冲必须按实际范围复制。</summary>
        internal static float[] ManagedValues(Tensor<float> tensor) {
            if (tensor is DenseTensor<float> dense && !dense.IsReversedStride &&
                MemoryMarshal.TryGetArray((ReadOnlyMemory<float>)dense.Buffer, out var segment) &&
                segment.Offset == 0 && segment.Array?.Length == tensor.Length) {
                return segment.Array;
            }
            return [.. tensor];
        }

        /// <summary>输入是本次渲染独占的梅尔谱。连续布局直接遍历底层数据，避免逐元素多维索引。</summary>
        internal static void ScaleMel(Tensor<float> mel, float scale) {
            if (mel is DenseTensor<float> dense) {
                var values = dense.Buffer.Span[..checked((int)mel.Length)];
                for (int i = 0; i < values.Length; ++i) values[i] *= scale;
            } else {
                for (int i = 0; i < mel.Length; ++i) mel.SetValue(i, mel.GetValue(i) * scale);
            }
        }

        /// <summary>在原生输出有效期间检查形状并取出独立的采样数组。</summary>
        internal static float[] ReadSamples(Tensor<float> samples, bool fromCache) {
            if (!DiffSingerUtils.ValidateShape(samples, [1, -1])) {
                throw new InvalidDataException(
                    $"The shape of vocoder output should be (1, length), but the actual shape is {DiffSingerUtils.ShapeString(samples)}");
            }
            if (fromCache) return ManagedValues(samples);
            if (samples is DenseTensor<float> dense && !dense.IsReversedStride) {
                return [.. dense.Buffer.Span[..checked((int)samples.Length)]];
            }
            return [.. samples];
        }
    }
}
