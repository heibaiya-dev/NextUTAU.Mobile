using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.Classic.Helios;

/// <summary>离线乐句过渡预测。模型只看到接缝两侧各四帧的实测上下文，预测中间八帧的
/// 频谱包络、能量和音高残差。只修正低分辨率包络，保留原音的细致谐波结构。</summary>
internal static class HeliosNeural {
    const int Window = 16, Inputs = 20, Outputs = 18, Bands = 16;
    const int JoinFrames = 8, First = 4, Last = First + JoinFrames;
    static readonly Lazy<InferenceSession?> model = new(Load);

    /// <summary>同一应用内共享小型 CPU 会话，不触发第二个 GPU 图编译。</summary>
    static InferenceSession? Load() {
        try {
            using var stream = typeof(HeliosNeural).Assembly.GetManifestResourceStream("Helios.Join.onnx")
                ?? throw new FileNotFoundException("Helios.Join.onnx");
            using var data = new MemoryStream();
            stream.CopyTo(data);
            using var scope = Onnx.EnterDmlScope();
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            return new InferenceSession(data.ToArray(), options);
        } catch (Exception e) when (e is IOException or OnnxRuntimeException || Onnx.IsNativeLoadFailure(e)) {
            Log.Warning(e, "Helios: join model unavailable, using acoustic transitions");
            return null;
        }
    }

    /// <summary>跳过清音、停顿、大跳、过短的音素和没有足够上下文的位置。</summary>
    static bool Eligible(int center, int[] owners, double[] voice, HeliosControls[] c) {
        if (owners[center] == owners[center - 1]) return false;
        bool enabled = false;
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = center - 8; i < center + 8; i++) {
            if (voice[i] < 0.36 || c[i].Voicing < 20 ||
                owners[i] != owners[i < center ? center - 1 : center]) return false;
            lo = Math.Min(lo, c[i].Pitch);
            hi = Math.Max(hi, c[i].Pitch);
            if (i >= center - 4 && i < center + 4 && c[i].Prediction > 0 && c[i].Legato > 0) enabled = true;
        }
        return enabled && hi - lo < 950;
    }

    /// <summary>以八个 Mel 频带为一组，分离音色、对数能量与相对音高。</summary>
    internal static void Measure(float[] logMel, double pitch, Span<float> row) {
        double total = 0;
        for (int b = 0; b < Bands; b++) {
            double sum = 0;
            for (int k = 0; k < 8; k++) sum += Math.Exp(logMel[8 * b + k]);
            double mag = sum * 0.125;
            row[b] = (float)Math.Log(mag + 1e-9);
            total += mag * mag;
        }
        float level = (float)Math.Log(Math.Sqrt(total / Bands) + 1e-9);
        for (int b = 0; b < Bands; b++) row[b] = Math.Clamp(row[b] - level, -8, 1.5f);
        row[16] = level;
        row[17] = (float)pitch;
    }

    static void Context(float[][] mel, double[] f0, int start, Span<float> x) {
        for (int j = 0; j < Window; j++) {
            if (j >= First && j < Last) continue;
            Measure(mel[start + j], 1200 * Math.Log2(f0[start + j] / 440), x.Slice(j * Inputs, Outputs));
        }
        var left = x.Slice((First - 1) * Inputs, Outputs);
        var right = x.Slice(Last * Inputs, Outputs);
        float midLevel = (left[16] + right[16]) * 0.5f;
        float midPitch = (left[17] + right[17]) * 0.5f;
        for (int j = First; j < Last; j++) {
            float t = (j - First + 1f) / (JoinFrames + 1);
            for (int k = 0; k < Outputs; k++) x[j * Inputs + k] = left[k] + (right[k] - left[k]) * t;
        }
        for (int j = 0; j < Window; j++) {
            var row = x.Slice(j * Inputs, Inputs);
            for (int b = 0; b < Bands; b++) row[b] = (row[b] + 3) / 3;
            row[16] = Math.Clamp(row[16] - midLevel, -2, 2);
            row[17] = Math.Clamp((row[17] - midPitch) / 600, -2, 2);
            row[18] = (j - 7.5f) / 7.5f;
            row[19] = j >= First && j < Last ? 1 : 0;
        }
    }

    /// <summary>一次推理覆盖同一乐句的全部有效接缝。返回值用于检查是否真正运行了模型。</summary>
    public static int Refine(float[][] mel, double[] f0, int[] owners, double[] voice,
            HeliosControls[] c, bool[] locked) {
        var centers = new List<int>();
        for (int i = 8; i <= mel.Length - 8; i++) {
            if (Eligible(i, owners, voice, c)) centers.Add(i);
        }
        if (centers.Count == 0 || model.Value == null) return 0;
        var input = new DenseTensor<float>(new[] { centers.Count, Window, Inputs });
        for (int n = 0; n < centers.Count; n++) {
            Context(mel, f0, centers[n] - 8, input.Buffer.Span.Slice(n * Window * Inputs, Window * Inputs));
        }
        try {
            NamedOnnxValue[] feed = [NamedOnnxValue.CreateFromTensor("context", input)];
            using var scope = Onnx.EnterDmlScope();
            using var result = model.Value.Run(feed);
            var prediction = result[0].AsTensor<float>().ToDenseTensor().Buffer.Span;
            if (prediction.Length != centers.Count * JoinFrames * Outputs) return 0;
            foreach (float value in prediction) if (!float.IsFinite(value)) return 0;
            for (int n = 0; n < centers.Count; n++) {
                int start = centers[n] - 8;
                for (int j = 0; j < JoinFrames; j++) {
                    int i = start + j + First;
                    double taper = Math.Sin(Math.PI * (j + 1) / (JoinFrames + 1));
                    double strength = Math.Clamp(c[i].Prediction * 0.01, 0, 1)
                        * Math.Clamp(c[i].Legato * 0.01, 0, 1) * taper * voice[i];
                    if (strength <= 0) continue;
                    var residual = prediction.Slice((n * JoinFrames + j) * Outputs, Outputs);
                    // 不替换演唱者的细节。模型只贡献相对于两端插值的修正量。
                    for (int b = 0; b < mel[i].Length; b++) {
                        double band = Math.Clamp((b - 3.5) / 8, 0, Bands - 1);
                        int a = (int)band, z = Math.Min(a + 1, Bands - 1);
                        double shape = residual[a] + (residual[z] - residual[a]) * (band - a);
                        double delta = Math.Clamp(shape * 0.65 + residual[16], -0.45, 0.45);
                        mel[i][b] += (float)(strength * delta);
                    }
                    if (!locked[i] && c[i].Natural > 0) {
                        double cents = Math.Clamp(residual[17] * 100, -25, 25);
                        f0[i] *= Math.Pow(2, strength * Math.Min(1, c[i].Natural / 100) * cents / 1200);
                    }
                }
            }
            return centers.Count;
        } catch (OnnxRuntimeException e) {
            Log.Warning(e, "Helios: transition prediction failed, keeping acoustic joins");
            return 0;
        }
    }
}
