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
    internal static bool Supports(USinger? singer, Type type) =>
        singer is not { Found: true, SingerType: USingerType.Classic } ||
        !(typeof(DiffSingerBasePhonemizer).IsAssignableFrom(type) || type == typeof(DiffSingerRhythmizerPhonemizer) ||
          typeof(EnunuPhonemizer).IsAssignableFrom(type) || typeof(EnunuOnnxPhonemizer).IsAssignableFrom(type) ||
          typeof(VogenBasePhonemizer).IsAssignableFrom(type) || type == typeof(NeutrinoPhonemizer) ||
          type == typeof(VoicevoxPhonemizer) || type == typeof(SimpleVoicevoxPhonemizer) ||
          type == typeof(SimpleVoicevoxENtoJAPhonemizer));

    /// <summary>优先实际可用的偏好和声库声明；普通采样库不能沿用上一位歌手的音素器实例。</summary>
    internal static Phonemizer? Prepare(USinger singer, string? remembered = null)
    {
        Phonemizer? selected = TryCreate(singer, remembered);
        if (singer is not { Found: true, SingerType: USingerType.Classic })
            return selected ?? TryCreate(singer, singer.DefaultPhonemizer);

        // 新轨还没有音符，以中央 C 探测。旧版允许把不产生假名的 CVV 记到日语库上。
        bool kana = NeedsKana(singer, 60);
        if (kana && selected is DefaultPhonemizer or ChineseCVVMonophonePhonemizer) selected = null;
        selected ??= TryCreate(singer, singer.DefaultPhonemizer);
        if (kana && selected is null or DefaultPhonemizer) return JapanesePresamp();
        return selected ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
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
            if (track.Singer is not { Found: true, Loaded: true, SingerType: USingerType.Classic } singer) continue;
            if (!Supports(singer, track.Phonemizer.GetType()))
            {
                track.Phonemizer = Prepare(singer)!;
                changed = true;
            }
            // 已有工程按实际音高和歌词判断，不能因为声库有假名就改动能正常唱的轨道。
            if (track.Phonemizer is DefaultPhonemizer or JapaneseVCVPhonemizer or JapaneseCVVCPhonemizer or ChineseCVVMonophonePhonemizer &&
                parts[track.TrackNo].SelectMany(part => part.notes).Any(note => NeedsPresamp(singer, note)))
            {
                track.Phonemizer = JapanesePresamp();
                changed = true;
            }
            foreach (UCommand command in RepairOverrides(parts[track.TrackNo], track))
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

    private static bool IncompatibleOverride(USinger singer, UNote note) =>
        !string.IsNullOrEmpty(note.PhonemizerOverride) && NotePhonemizerResolver.Resolve(note.PhonemizerOverride) is { } factory &&
        !Supports(singer, factory.type);

    /// <summary>别名框直接写入 OTO 名。没有对应字面采样的起始元音应继续由日语音素器按上下文映射。</summary>
    internal static bool UseGeneratedVowel(UTrack track, UNote note, string? alias) =>
        alias is "a" or "あ" && note.lyric is "a" or "あ" && string.IsNullOrEmpty(note.PhonemizerOverride) &&
        track.Phonemizer is JapanesePresampPhonemizer && track.Singer is { Loaded: true, SingerType: USingerType.Classic } singer &&
        !singer.TryGetOto(alias, out _) && NeedsKana(singer, note.tone);

    /// <summary>和音素器切换放在同一个撤销组中，避免中间状态触发分词。</summary>
    internal static void RepairOverrides(UProject project, UTrack track)
    {
        var parts = project.parts.OfType<UVoicePart>().Where(part => part.trackNo == track.TrackNo);
        foreach (UCommand repair in RepairOverrides(parts, track)) DocManager.Inst.ExecuteCmd(repair);
    }

    /// <summary>手填别名优先级高于分词结果。仅撤掉找不到采样的重复元音，保留有效别名及时间调整。</summary>
    private static IEnumerable<UCommand> RepairOverrides(IEnumerable<UVoicePart> parts, UTrack track)
    {
        if (track.Singer is not { Loaded: true, SingerType: USingerType.Classic } singer) yield break;
        foreach (UVoicePart part in parts)
        {
            foreach (UNote note in part.notes)
            {
                if (IncompatibleOverride(singer, note))
                    yield return new ChangeNotePhonemizerCommand(part, note, null);

                if (note.phonemeOverrides.Count == 0) continue;
                string? alias = note.phonemeOverrides.FirstOrDefault(o => o.index == 0)?.phoneme;
                if (UseGeneratedVowel(track, note, alias))
                    yield return new ChangePhonemeAliasCommand(part, note, 0, null);
            }
        }
    }
}
