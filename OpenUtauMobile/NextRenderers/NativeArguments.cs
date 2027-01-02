using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;

namespace OpenUtau.Classic;

/// <summary>与可执行引擎相同的 UTAU 参数。直接传 argv，空标志和带空格的文件名不经过命令行拆分。</summary>
internal static class NativeArguments
{
    private static string Number(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);

    internal static string[] Resample(ResamplerItem item) =>
    [
        item.inputTemp, item.outputFile, MusicMath.GetToneName(item.tone), Number(item.velocity), item.GetFlagsString(),
        Number(item.offset), Number(item.durRequired), Number(item.consonant), Number(item.cutoff), Number(item.volume),
        Number(item.modulation), "!" + Number(item.tempo), Base64.Base64EncodeInt12(item.pitches),
    ];

    internal static string[] Append(ResamplerItem item, string output)
    {
        RenderPhone phone = item.phone;
        string length = phone.direct
            ? phone.durationMs.ToString("F1", CultureInfo.InvariantCulture)
            : FormattableString.Invariant($"{phone.duration}@{phone.adjustedTempo}{(item.durCorrection >= 0 ? "+" : "")}{item.durCorrection}");
        var env = phone.envelope;
        return
        [
            output, phone.direct ? item.inputTemp : item.outputFile, Number(phone.direct ? item.offset : item.skipOver), length,
            "0", Number(env[1].X - env[0].X), Number(env[4].X - env[3].X), Number(env[0].Y), Number(env[1].Y),
            Number(env[3].Y), Number(env[4].Y), Number(item.overlap), "0", Number(env[2].X - env[1].X), Number(env[2].Y),
        ];
    }

    /// <summary>整句引擎使用输入 JSON 和输出 WAV 两个路径。音高单位为音分，时间与工程时间轴一致。</summary>
    internal static void WritePhrase(string path, RenderPhrase phrase)
    {
        using FileStream stream = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(stream, new
        {
            version = 1, sampleRate = 44100, phrase.positionMs, phrase.leadingMs, phrase.durationMs,
            phrase.pitches,
            pitchMs = Enumerable.Range(0, phrase.pitches.Length).Select(i => phrase.timeAxis.TickPosToMsPos(phrase.position - phrase.leading + i * 5)),
            phones = phrase.phones.Select(p => new
            {
                file = Path.GetFullPath(p.oto.File), p.phoneme, p.tone, p.positionMs, p.durationMs,
                p.preutterMs, p.overlapMs, p.durCorrectionMs, p.adjustedTempo, p.velocity, p.volume, p.modulation, p.direct,
                offset = p.oto.Offset, consonant = p.oto.Consonant, cutoff = p.oto.Cutoff, preutter = p.oto.Preutter,
                flags = string.Concat(p.flags.Select(f => f.Item1 + f.Item2?.ToString(CultureInfo.InvariantCulture))),
                envelope = p.envelope.Select(point => new[] { point.X, point.Y }),
            }),
        });
    }
}
