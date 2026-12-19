using System;
using System.IO;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Util;

/// <summary>手机内核使用轨道或工程上的表情描述符，不改变 USTX 文件结构。</summary>
internal static class ExpressionDefaultResolver
{
    public static float GetEffectiveDefault(UProject project, UTrack track, string key) =>
        track.TryGetExpDescriptor(project, key, out var descriptor) ? descriptor.CustomDefaultValue : 0;
    public static int GetEffectiveDefaultInt(UProject project, UTrack track, string key) =>
        (int)Math.Round(GetEffectiveDefault(project, track, key));

    public static int Sample(this UCurve curve, int tick, int baseline) =>
        curve.xs.Count == 0 || tick < curve.xs[0] || tick > curve.xs[^1] ? baseline : curve.Sample(tick);

    /// <summary>源采样裁剪量按毫秒传递，目标工程含变速时重新换算到 tick。</summary>
    public static UWavePart SliceAt(this UWavePart source, UProject project, int from, int to, int destination, int track)
    {
        if (!File.Exists(source.FilePath)) throw new InvalidOperationException("音频文件不存在，不能裁剪。");
        var axis = project.timeAxis;
        double offset = axis.MsBetweenTickPos(source.position - source.skip, from);
        double start = axis.TickPosToMsPos(destination);
        int skip = destination - axis.MsPosToTickPos(start - offset);
        double length = axis.MsBetweenTickPos(from, to);
        var wave = new UWavePart { FilePath = source.FilePath, name = source.name, comment = source.comment,
            trackNo = track, position = destination, skip = skip,
            fadein = from == source.position ? source.fadein : 0, fadeout = to == source.End ? source.fadeout : 0 };
        wave.Load(project);
        wave.trim = Math.Max(0, wave.End - axis.MsPosToTickPos(start + length));
        wave.Validate(new ValidateOptions(), project, project.tracks[source.trackNo]);
        return wave;
    }
}
