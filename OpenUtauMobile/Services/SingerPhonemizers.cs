using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Enunu;
using OpenUtau.Core.Neutrino;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vogen;
using OpenUtau.Core.Voicevox;
using OpenUtau.Plugin.Builtin;
using Serilog;
using Voicevox;

namespace OpenUtauMobile.Services;

/// <summary>按已加载声库的实际别名选择音素器，不依赖歌手名或界面语言。</summary>
internal static class SingerPhonemizers
{
    /// <summary>只排除已知需要其他引擎的内建音素器，不按语言限制跨语种声库。</summary>
    internal static bool Supports(USinger? singer, Type type)
    {
        if (singer is not { Found: true, SingerType: USingerType.Classic or USingerType.DiffSinger }) return true;
        if (typeof(DiffSingerBasePhonemizer).IsAssignableFrom(type) || type == typeof(DiffSingerRhythmizerPhonemizer))
            return singer.SingerType == USingerType.DiffSinger;
        if (typeof(EnunuPhonemizer).IsAssignableFrom(type) || typeof(EnunuOnnxPhonemizer).IsAssignableFrom(type) ||
            typeof(VogenBasePhonemizer).IsAssignableFrom(type) || type == typeof(NeutrinoPhonemizer) ||
            type == typeof(VoicevoxPhonemizer) || type == typeof(SimpleVoicevoxPhonemizer) ||
            type == typeof(SimpleVoicevoxENtoJAPhonemizer)) return false;
        // 内建采样音素器输出 OTO 别名；第三方音素器不按程序集名或语言猜测兼容性。
        return singer.SingerType != USingerType.DiffSinger ||
            (type != typeof(DefaultPhonemizer) && type.Assembly != typeof(JapanesePresampPhonemizer).Assembly);
    }

    /// <summary>优先实际可用的偏好和声库声明；不能沿用上一位歌手的采样音素器实例。</summary>
    internal static Phonemizer? Prepare(USinger singer, string? remembered = null, Type? suggested = null)
    {
        Phonemizer? selected = TryCreate(singer, remembered);
        if (singer is { Found: true, SingerType: USingerType.DiffSinger })
        {
            if (selected != null) return selected;
            Phonemizer? declared = TryCreate(singer, singer.DefaultPhonemizer);
            // 多语库可能默认中文，但已有的日语轨应交给同库的日语词典。用户明确记住的选择仍优先。
            if (suggested == typeof(DiffSingerJapanesePhonemizer) && declared is DiffSingerChinesePhonemizer or DiffSingerPhonemizer &&
                singer.Otos.Any(oto => oto.Alias.StartsWith("ja/", StringComparison.Ordinal)))
                return PhonemizerFactory.Get(suggested).Create();
            return declared ?? PhonemizerFactory.Get(suggested ?? typeof(DiffSingerPhonemizer)).Create();
        }
        if (singer is not { Found: true, SingerType: USingerType.Classic })
            return selected ?? TryCreate(singer, singer.DefaultPhonemizer);

        // 新轨还没有音符，以中央 C 探测。旧版允许把不产生假名的 CVV 记到日语库上。
        bool kana = NeedsKana(singer, 60);
        if (kana && selected is DefaultPhonemizer or ChineseCVVMonophonePhonemizer) selected = null;
        selected ??= TryCreate(singer, singer.DefaultPhonemizer);
        if (kana && selected is null or DefaultPhonemizer) return JapanesePresamp();
        return selected ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
    }

    /// <summary>按主歌词判断，不让一两个假名覆盖整条中文或拼音轨的默认词典。连读前缀和显式音标不参与计数。</summary>
    internal static Type? SuggestDiffSinger(IEnumerable<UVoicePart> parts)
    {
        int kana = 0, others = 0;
        bool hanzi = false;
        foreach (UNote note in parts.SelectMany(part => part.notes))
        {
            string lyric = note.lyric ?? string.Empty;
            if (lyric.StartsWith('+') || lyric.Contains('/') || lyric is "R" or "SP" or "AP") continue;
            bool hasKana = false, hasText = false;
            foreach (char c in lyric)
            {
                if (c == '[') break;
                if (c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ') hasKana = true;
                if (c is >= '一' and <= '鿿') hanzi = true;
                if (char.IsLetter(c)) hasText = true;
            }
            if (hasKana) kana++;
            else if (hasText) others++;
        }
        if (kana > others) return typeof(DiffSingerJapanesePhonemizer);
        return hanzi ? typeof(DiffSingerChinesePhonemizer) : null;
    }

    private static Phonemizer? TryCreate(USinger singer, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return null;
        try
        {
            PhonemizerFactory? factory = PhonemizerFactory.Get(identifier);
            return factory != null && Supports(singer, factory.type) ? factory.Create() : null;
        }
        catch (Exception error)
        {
            Log.Error(error, "无法准备音素器 {Phonemizer}", identifier);
            return null;
        }
    }

    private static Phonemizer JapanesePresamp() => PhonemizerFactory.Get(typeof(JapanesePresampPhonemizer)).Create();

    /// <summary>原样可唱时不转换；按音高映射兼容带前后缀的单独音和连续音。</summary>
    private static bool NeedsKana(USinger singer, int tone) =>
        !singer.TryGetMappedOto("a", tone, out _) &&
        (singer.TryGetMappedOto("あ", tone, out _) || singer.TryGetMappedOto("- あ", tone, out _));

    /// <summary>只调整新建音符的初始元音，避免声库自带的替换表缺少罗马音。</summary>
    internal static void SetInitialLyric(UTrack track, UNote note)
    {
        if (note.lyric != "a" || track.Singer is not { Loaded: true, SingerType: USingerType.Classic } singer ||
            !NeedsKana(singer, note.tone)) return;
        if (track.Phonemizer is JapanesePresampPhonemizer or JapaneseVCVPhonemizer or JapaneseCVVCPhonemizer)
            note.lyric = "あ";
        else if (track.Phonemizer is DefaultPhonemizer)
            note.lyric = singer.TryGetMappedOto("あ", note.tone, out _) ? "あ" : "- あ";
    }

    /// <summary>旧工程从文件恢复音素器，绕过了选歌手流程。只纠正确认不兼容的组合。</summary>
    internal static bool Normalize(UProject project)
    {
        bool changed = false;
        var parts = project.parts.OfType<UVoicePart>().ToLookup(part => part.trackNo);
        foreach (UTrack track in project.tracks)
        {
            if (track.Singer is not { Found: true, Loaded: true, SingerType: USingerType.Classic or USingerType.DiffSinger } singer) continue;
            var trackParts = parts[track.TrackNo];
            bool isDiffSinger = singer.SingerType == USingerType.DiffSinger;
            HashSet<string>? symbols = DiffSingerSymbols(singer);
            // 保留旧工程中全部直写为模型音素的轨道；不要让普通歌词经直通模式流入声学模型。
            bool direct = isDiffSinger && track.Phonemizer is DefaultPhonemizer;
            bool replace = direct
                ? symbols != null && trackParts.SelectMany(p => p.notes).Any(n => !CanPassThrough(n, symbols))
                : !Supports(singer, track.Phonemizer.GetType());
            if (replace)
            {
                track.Phonemizer = Prepare(singer, suggested: isDiffSinger ? SuggestDiffSinger(trackParts) : null)!;
                changed = true;
            }
            if (isDiffSinger) track.Phonemizer = ForTrack(singer, track.Phonemizer);
            // 已有工程按实际音高和歌词判断，不能因为声库有假名就改动能正常唱的轨道。
            else if (track.Phonemizer is DefaultPhonemizer or JapaneseVCVPhonemizer or JapaneseCVVCPhonemizer or ChineseCVVMonophonePhonemizer &&
                parts[track.TrackNo].SelectMany(part => part.notes).Any(note => NeedsPresamp(singer, note)))
            {
                track.Phonemizer = JapanesePresamp();
                changed = true;
            }
            foreach (UCommand command in RepairOverrides(trackParts, track, symbols))
            {
                command.Execute();
                changed = true;
            }
        }
        return changed;
    }

    private static bool NeedsPresamp(USinger singer, UNote note)
    {
        if (note.lyric != "a" || (!string.IsNullOrEmpty(note.PhonemizerOverride) && !IncompatibleOverride(singer, note))) return false;
        string? alias = note.phonemeOverrides.FirstOrDefault(o => o.index == 0)?.phoneme;
        if (!string.IsNullOrEmpty(alias) && (alias is not ("a" or "あ") || singer.TryGetOto(alias, out _))) return false;
        return NeedsKana(singer, note.tone) && !singer.TryGetMappedOto("- a", note.tone, out _);
    }

    /// <summary>默认音素器只输出一个音素，首音素的有效覆盖也可直接使用。</summary>
    private static bool CanPassThrough(UNote note, HashSet<string> symbols) =>
        (note.lyric is { } lyric && (lyric.StartsWith('+') || symbols.Contains(lyric))) ||
        note.phonemeOverrides.Any(o => o.index == 0 && o.phoneme != null && symbols.Contains(o.phoneme));

    private static bool IncompatibleOverride(USinger singer, UNote note, HashSet<string>? symbols = null)
    {
        if (string.IsNullOrEmpty(note.PhonemizerOverride) ||
            NotePhonemizerResolver.Resolve(note.PhonemizerOverride) is not { } factory) return false;
        if (singer.SingerType == USingerType.DiffSinger && factory.type == typeof(DefaultPhonemizer))
            return symbols != null && !CanPassThrough(note, symbols);
        return !Supports(singer, factory.type);
    }

    /// <summary>别名框直接写入 OTO 名。没有对应字面采样的起始元音应继续由日语音素器按上下文映射。</summary>
    internal static bool UseGeneratedVowel(UTrack track, UNote note, string? alias) =>
        alias is "a" or "あ" && note.lyric is "a" or "あ" && string.IsNullOrEmpty(note.PhonemizerOverride) &&
        track.Phonemizer is JapanesePresampPhonemizer && track.Singer is { Loaded: true, SingerType: USingerType.Classic } singer &&
        !singer.TryGetOto(alias, out _) && NeedsKana(singer, note.tone);

    /// <summary>DiffSinger 的 TryGetOto 对任意输入都成功，仅已加载的 Otos 对应实际声学词表。</summary>
    internal static HashSet<string>? DiffSingerSymbols(USinger? singer) =>
        singer is { Found: true, Loaded: true, SingerType: USingerType.DiffSinger, Otos.Count: > 0 }
            ? new HashSet<string>(singer.Otos.Select(oto => oto.Alias), StringComparer.Ordinal) : null;

    /// <summary>只在分词副本上兼容旧连读歌词，保持工程所用的标准音素器标识。</summary>
    internal static Phonemizer ForTrack(USinger? singer, Phonemizer phonemizer) =>
        singer?.SingerType == USingerType.DiffSinger && phonemizer.GetType() == typeof(DiffSingerJapanesePhonemizer)
            ? new JapaneseDiffSingerInput { Name = phonemizer.Name, Tag = phonemizer.Tag, Language = phonemizer.Language }
            : phonemizer;

    /// <summary>和音素器切换放在同一个撤销组中，避免中间状态触发分词。</summary>
    internal static void RepairOverrides(UProject project, UTrack track)
    {
        var parts = project.parts.OfType<UVoicePart>().Where(part => part.trackNo == track.TrackNo);
        foreach (UCommand repair in RepairOverrides(parts, track, DiffSingerSymbols(track.Singer))) DocManager.Inst.ExecuteCmd(repair);
    }

    /// <summary>手填别名优先级高于分词结果。只撤掉当前模型不支持的别名，保留其余音素及时间调整。</summary>
    private static IEnumerable<UCommand> RepairOverrides(IEnumerable<UVoicePart> parts, UTrack track, HashSet<string>? symbols)
    {
        if (track.Singer is not { Loaded: true, SingerType: USingerType.Classic or USingerType.DiffSinger } singer) yield break;
        foreach (UVoicePart part in parts)
        {
            foreach (UNote note in part.notes)
            {
                if (IncompatibleOverride(singer, note, symbols))
                    yield return new ChangeNotePhonemizerCommand(part, note, null);

                if (note.phonemeOverrides.Count == 0) continue;
                if (singer.SingerType == USingerType.DiffSinger)
                {
                    if (symbols == null) continue;
                    foreach (UPhonemeOverride item in note.phonemeOverrides)
                        if (!string.IsNullOrWhiteSpace(item.phoneme) && !symbols.Contains(item.phoneme))
                            yield return new ChangePhonemeAliasCommand(part, note, item.index, null);
                    continue;
                }
                string? alias = note.phonemeOverrides.FirstOrDefault(o => o.index == 0)?.phoneme;
                if (UseGeneratedVowel(track, note, alias))
                    yield return new ChangePhonemeAliasCommand(part, note, 0, null);
            }
        }
    }
}
