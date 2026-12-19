using System;
using System.IO;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.NextHome;

/// <summary>一段四小节动机。预览和实际写入的音符共用八分音符时值与 MIDI 音高。</summary>
public sealed record StarterProject(string Name, int Bpm, int Beats, StarterVoice[] Voices)
{
    /// <summary>显示工程的实际拍号和速度。</summary>
    public string Meter => $"{Beats}/4  ·  {Bpm} BPM";

    /// <summary>生成两个独立的起步编排，不绑定用户未安装的歌手或音源。</summary>
    public static StarterProject[] CreateLibrary(HomeLabels labels) =>
    [
        new(labels.Duet, 108, 4,
        [
            new(labels.Melody,
            [
                (64, 2), (67, 3), (69, 1), (67, 2),
                (65, 3), (64, 1), (62, 4),
                (64, 2), (65, 2), (67, 3), (69, 1),
                (67, 2), (64, 2), (60, 3),
            ]),
            new(labels.Harmony,
            [
                (60, 2), (64, 3), (65, 1), (64, 2),
                (62, 3), (60, 1), (59, 4),
                (60, 2), (62, 2), (64, 3), (65, 1),
                (64, 2), (60, 2), (55, 3),
            ]),
        ]),
        new(labels.Waltz, 92, 3,
        [
            new(labels.Melody,
            [
                (60, 3), (62, 1), (64, 2),
                (67, 4), (69, 2),
                (71, 2), (69, 1), (67, 1), (64, 2),
                (62, 2), (60, 3),
            ]),
        ]),
    ];

    /// <summary>只序列化新建的独立工程；交给普通模板读取流程清理临时源，不触碰当前工程或恢复点。</summary>
    internal ProjectOpenOptions Prepare()
    {
        UProject project = Ustx.Create();
        project.ustxVersion = Ustx.kUstxVersion;
        project.name = Name;
        project.tempos = [new UTempo(0, Bpm)];
        project.timeSignatures = [new UTimeSignature(0, Beats, 4)];
        project.tracks.Clear();
        int eighth = project.resolution / 2;
        // 仅内置示例使用电子元音，绝不改变用户已有工程或新建工程的音源偏好。
        SingerManager.Inst.Singers.TryGetValue(AuroraBank.Id, out USinger? singer);
        string[] vowels = ["a", "o", "i", "u", "e", "a", "o", "e"];
        foreach (StarterVoice voice in Voices)
        {
            int index = project.tracks.Count;
            project.tracks.Add(new UTrack(voice.Name)
            {
                TrackNo = index,
                Volume = index == 0 ? -2 : -6,
                TrackColor = index == 0 ? "Blue" : "Purple",
            });
            if (singer != null) project.tracks[index].Singer = singer;
            UVoicePart part = new() { name = voice.Name, trackNo = index, Duration = 4 * Beats * project.resolution };
            int position = 0;
            foreach ((int tone, int length) in voice.Notes)
            {
                UNote note = project.CreateNote(tone, position, length * eighth);
                if (singer != null) note.lyric = vowels[(part.notes.Count + index) % vowels.Length];
                part.notes.Add(note);
                position += length * eighth;
            }
            project.parts.Add(part);
        }
        string path = Path.Combine(PathManager.Inst.CachePath, $"starter-{Guid.NewGuid():N}.ustx");
        project.BeforeSave();
        AtomicFileWriter.Write(path, writer => Yaml.DefaultSerializer.Serialize(writer, project));
        return new(path, ProjectOpenKind.Template, DeleteSourceAfterRead: true);
    }
}

/// <summary>单声部轨道；每个音符以音高和持续的八分音符数量表示。</summary>
public sealed record StarterVoice(string Name, (int Tone, int Length)[] Notes);
