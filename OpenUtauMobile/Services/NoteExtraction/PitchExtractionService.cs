using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.NextTuning;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtauMobile.Services.NoteExtraction;

/// <summary>只识别一次裁切后的音频，按工程时间把有声音高投到目标轨的已有音符上。</summary>
internal static class PitchExtractionService
{
    /// <summary>工程分片或临时文件的有效区间，单独保存起点毫秒以免外部偏移被 tick 取整。</summary>
    internal readonly record struct Clip(UWavePart Source, double OriginMs, int End);

    /// <summary>保留选择时的轨道和分片引用，不能只凭编号写回重排后的工程。</summary>
    internal sealed record Target(int Index, UTrack Track, UVoicePart[] Parts);

    /// <summary>分片内与源音频相交的半开音符区间，基准音高包含音符微调。</summary>
    internal readonly record struct NoteSpan(int Start, int End, float Tone);

    /// <summary>后台只读取音符与手绘曲线快照，分片本身只作写回标识。</summary>
    private sealed record Input(UVoicePart Part, int Position, NoteSpan[] Notes, UCurve? Before);

    /// <summary>仅列出实际有音符与音频重叠的轨道，保持工程轨道顺序。</summary>
    internal static Target[] GetTargets(UProject project, Clip clip) =>
        [.. project.parts.OfType<UVoicePart>()
            .Where(part => (uint)part.trackNo < (uint)project.tracks.Count && Notes(part, clip).Any())
            .GroupBy(part => part.trackNo).OrderBy(group => group.Key)
            .Select(group => new Target(group.Key, project.tracks[group.Key], [.. group]))];

    private static IEnumerable<NoteSpan> Notes(UVoicePart part, Clip clip)
    {
        int start = Math.Max(0, clip.Source.position - part.position);
        int end = Math.Min(part.Duration, clip.End - part.position);
        if (start >= end) yield break;
        foreach (UNote note in part.notes)
        {
            if (note.position >= end) yield break;
            int left = Math.Max(start, note.position);
            int right = Math.Min(end, note.End);
            if (left >= right) continue;
            yield return new NoteSpan(left, right, note.AdjustedTone);
            start = right;
        }
    }

    /// <summary>在 UI 线程取得源 PCM 和工程快照；推理和曲线合成都不修改工程。</summary>
    internal static Task<List<(UVoicePart Part, UCurve Curve)>> ExtractAsync(UProject project, Clip clip,
        Target target, CancellationToken cancellation, Action<int, int> progress)
    {
        cancellation.ThrowIfCancellationRequested();
        UWavePart source = clip.Source;
        if (!target.Track.TryGetExpDescriptor(project, Expr.PITD, out UExpressionDescriptor descriptor)
            || descriptor.type != UExpressionType.Curve)
            throw new InvalidOperationException(L.S("PitchExtraction.MissingPitd"));
        float[] samples = source.Samples;
        int channels = Math.Min(source.channels, 2); // Wave.GetStereoSamples 会将多声道缩混为双声道。
        int rate = source.sampleRate;
        if (samples == null || channels <= 0 || rate <= 0)
            throw new InvalidOperationException(string.Format(L.S("ImportTracks.UnreadableAudio"), source.name));

        // 和 GetTrimmedSamples 使用相同的整帧裁切，不复制整段 PCM。跳过的文件时间不再加到工程起点上。
        int start = Math.Max(0, (int)(source.GetSkipMs(project) * rate / 1000));
        int end = samples.Length / channels - Math.Max(0, (int)(source.GetTrimMs(project) * rate / 1000));
        TimeAxis axis = project.timeAxis.Clone();
        double originMs = clip.OriginMs;
        Input[] inputs = [.. target.Parts.Select(part => new Input(part, part.position, [.. Notes(part, clip)],
            part.curves.Find(curve => curve.abbr == Expr.PITD)?.Clone()))];
        return Task.Run(() =>
        {
            List<(UVoicePart, UCurve)> changes = [];
            if (end - start < rate / 100) return changes;
            using RmvpeTranscriber rmvpe = new(cancellation);
            using CancellationTokenRegistration registration = cancellation.Register(rmvpe.Interrupt);
            bool[] voiced = [];
            float[] midi = InferInChunks(rmvpe, samples, channels, rate, start, end, pcm => InferChunk(rmvpe, pcm),
                cancellation, progress, mask => voiced = mask);
            cancellation.ThrowIfCancellationRequested();
            // RMVPE 每 10 ms 一帧。末帧可能不完整，不能越过实际音频末尾。
            int[] ticks = new int[midi.Length + 1];
            axis.SampleMsToTickPos(originMs, 10, ticks);
            ticks[^1] = axis.MsPosToTickPos(originMs + (end - start) * 1000d / rate);
            foreach (Input input in inputs)
            {
                cancellation.ThrowIfCancellationRequested();
                List<CurveShape> shapes = MapPitch(input.Position, input.Notes, descriptor, ticks, midi, voiced);
                if (shapes.Count == 0) continue;
                UCurve after = OverlayPitch(descriptor, input.Before, shapes);
                if (!TuningCurves.Same(input.Before, after)) changes.Add((input.Part, after));
            }
            return changes;
        }, cancellation);
    }

    /// <summary>仅连接同一音符内连续的浊音帧；休止和清音间隙保留原曲线。</summary>
    internal static List<CurveShape> MapPitch(int position, NoteSpan[] notes, UExpressionDescriptor descriptor,
        int[] ticks, float[] midi, bool[] voiced)
    {
        List<CurveShape> shapes = [];
        if (notes.Length == 0) return shapes;
        int frame = Array.BinarySearch(ticks, position + notes[0].Start);
        if (frame < 0) frame = Math.Max(0, ~frame - 1);
        foreach (NoteSpan note in notes)
        {
            // 按帧区间求交，音符边界落在一帧中间时也不留空洞或越过音符末尾。
            while (frame < midi.Length && ticks[frame + 1] - position <= note.Start) frame++;
            List<(int X, int Y)> points = [];
            int end = 0;
            for (int i = frame; i < midi.Length && ticks[i] - position < note.End; i++)
            {
                int x = Math.Max(note.Start, ticks[i] - position);
                int right = Math.Min(note.End, ticks[i + 1] - position);
                if (right <= x) continue;
                if (!voiced[i] || !float.IsFinite(midi[i]))
                {
                    Flush();
                    continue;
                }
                end = right;
                int y = (int)Math.Round(Math.Clamp((midi[i] - note.Tone) * 100, descriptor.min, descriptor.max));
                if (points.Count >= 2 && points[^1].Y == y && points[^2].Y == y) points[^1] = (x, y);
                else points.Add((x, y));
            }
            Flush();

            void Flush()
            {
                if (points.Count == 0) return;
                if (points[^1].X < end - 1) points.Add((end - 1, points[^1].Y));
                shapes.Add(new CurveShape(points[0].X, end, points));
                points = [];
            }
        }
        return shapes;
    }

    /// <summary>原斜线在边界取整后可能令区间外的采样偏差一音分。只对被边界截断的斜线补点。</summary>
    private static UCurve OverlayPitch(UExpressionDescriptor descriptor, UCurve? before, List<CurveShape> shapes)
    {
        UCurve overlay = TuningCurves.Overlay(descriptor, before, shapes);
        if (before == null || before.xs.Count < 2) return overlay;
        UCurve result = new(descriptor);
        int shape = 0;
        for (int i = 0; i < overlay.xs.Count; i++)
        {
            int x = overlay.xs[i];
            while (shape < shapes.Count && shapes[shape].End <= x) shape++;
            if (i > 0 && (shape == shapes.Count || x < shapes[shape].Start)
                && (before.xs.BinarySearch(x) < 0 || before.xs.BinarySearch(overlay.xs[i - 1]) < 0))
                Preserve(overlay.xs[i - 1], x, overlay.ys[i - 1], overlay.ys[i]);
            result.xs.Add(x);
            result.ys.Add(overlay.ys[i]);
        }
        return result;

        void Preserve(int left, int right, int from, int to)
        {
            if (from == to || (long)right - left <= 1) return;
            // 超长缓坡先二分，跳过取整后恒定的区间，不逐 tick 遍历整首歌。
            if ((long)right - left <= 4096)
            {
                int tick = left + 1;
                while (tick < right && Math.Round(MusicMath.Linear(left, right, from, to, tick)) == before.Sample(tick)) tick++;
                if (tick == right) return;
            }
            int mid = (int)(((long)left + right) >> 1);
            int value = before.Sample(mid);
            Preserve(left, mid, from, value);
            result.xs.Add(mid);
            result.ys.Add(value);
            Preserve(mid, right, value, to);
        }
    }

    // 公开的 Infer 会把首尾和内部所有清音帧插满。复用 Core 分块管线的插值前掩码，避免另写模型 IO。
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "InferInChunks")]
    private static extern float[] InferInChunks(RmvpeTranscriber owner, float[] samples, int channels, int rate,
        int start, int end, Func<float[], float[]> infer, CancellationToken token, Action<int, int> progress, Action<bool[]> voiced);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InferChunk")]
    private static extern float[] InferChunk(RmvpeTranscriber owner, float[] pcm);
}
