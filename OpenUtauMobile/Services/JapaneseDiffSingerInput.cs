using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using OpenUtau.Core.DiffSinger;

namespace OpenUtauMobile.Services;

/// <summary>导入的 VCV 歌词可能包含前元音和音阶后缀。只把确定的假名交给原日语词典，不改写歌词或拼接模型音素。</summary>
internal sealed class JapaneseDiffSingerInput : DiffSingerJapanesePhonemizer
{
    private static readonly Regex Alias = new(@"\A(?:[-aiueoNn]\s+)?([ぁ-ゖァ-ヺー]+)[↑↓]*\z", RegexOptions.CultureInvariant);

    public override string Id => typeof(DiffSingerJapanesePhonemizer).FullName!;

    protected override string[] Romanize(IEnumerable<string> lyrics) => base.Romanize(lyrics.Select(StripAlias));

    private string StripAlias(string lyric)
    {
        if (string.IsNullOrEmpty(lyric) || (!lyric.Contains(' ') && !lyric.EndsWith('↑') && !lyric.EndsWith('↓')) ||
            IsPhonemeSupported(lyric)) return lyric;
        Match match = Alias.Match(lyric);
        return match.Success ? match.Groups[1].Value : lyric;
    }
}
