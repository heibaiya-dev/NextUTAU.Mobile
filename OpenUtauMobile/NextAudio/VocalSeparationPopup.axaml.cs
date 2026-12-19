using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.ViewModels;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using static OpenUtauMobile.NextAudio.SeparationText;

namespace OpenUtauMobile.NextAudio;

/// <summary>复用宿主弹窗的宽高约束、操作栏与返回键行为。</summary>
public partial class VocalSeparationPopup : PopupDialogControl
{
    public VocalSeparationPopup()
    {
        InitializeComponent();
    }
}

/// <summary>使用当前应用的界面语言，与操作系统语言可分别设置。</summary>
internal static class SeparationText
{
    internal static string T(string chinese, string english) =>
        LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans" ? chinese : english;
}

/// <summary>展示源分片及独占轨道时的静音策略，不修改原始音频。</summary>
public sealed record SeparationSource(UWavePart Part, string Label, string Hint, bool MuteSource);

/// <summary>用户选择的源分片与要提取的声部。</summary>
internal sealed record SeparationChoice(SeparationSource Source, bool VocalsOnly);

/// <summary>选择工程已有音频；选中目标后才检查模型，网络下载另行确认。</summary>
public sealed class VocalSeparationPopupViewModel : PopupViewModelBase
{
    public string Title => T("人声与伴奏分离", "Separate vocals and backing");
    public string SourceLabel => T("源音频片段", "Source audio clip");
    public string ExtractVocals => T("提取人声", "Extract vocals");
    public string ExtractBacking => T("提取伴奏", "Extract backing");
    public string PrivacyHint => T("音频仅在本机处理。首次使用需确认下载约 64 MiB 的 UVR-MDX 模型。",
        "Audio stays on this device. The first run asks before downloading the 64 MiB UVR-MDX model.");
    public SeparationSource[] Sources { get; }
    [Reactive] public SeparationSource? Selected { get; set; }
    public ReactiveCommand<Unit, Unit> VocalsCommand { get; }
    public ReactiveCommand<Unit, Unit> BackingCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    internal VocalSeparationPopupViewModel(UProject project, UWavePart? preferred)
    {
        Dictionary<int, int> counts = project.parts.CountBy(part => part.trackNo).ToDictionary();
        Sources = [.. project.parts.OfType<UWavePart>()
            .Where(part => part.trackNo >= 0 && part.trackNo < project.tracks.Count)
            .OrderBy(part => part.trackNo).ThenBy(part => part.position)
            .Select(part =>
            {
                bool mute = counts[part.trackNo] == 1;
                TimeSpan at = TimeSpan.FromMilliseconds(project.timeAxis.TickPosToMsPos(part.position));
                string label = $"#{part.trackNo + 1} · {(int)at.TotalMinutes:00}:{at.Seconds:00}.{at.Milliseconds / 100} · {part.DisplayName}";
                string hint = mute
                    ? T("分离结果会添加到新轨，并将原轨静音。可一步撤销。", "The result goes to a new track and the original track is muted. Undo restores both.")
                    : T("分离结果会添加到新轨。原轨还有其他片段，不会静音。", "The result goes to a new track. The original track stays audible because it contains other clips.");
                return new SeparationSource(part, label, hint, mute);
            })];
        Selected = Sources.FirstOrDefault(item => item.Part == preferred) ?? Sources.FirstOrDefault();
        VocalsCommand = ReactiveCommand.Create(() => Confirm(true));
        BackingCommand = ReactiveCommand.Create(() => Confirm(false));
        CancelCommand = ReactiveCommand.Create(RequestBack);
    }

    private void Confirm(bool vocalsOnly)
    {
        if (Selected != null) RaiseClose(new SeparationChoice(Selected, vocalsOnly));
    }
}
