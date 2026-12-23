using System;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.NextTuning;

/// <summary>钢琴卷帘中的 NEXTUTAU 本地调音面板。</summary>
public partial class TuningPanel : PopupDialogControl
{
    private static bool _showing;

    public TuningPanel()
    {
        InitializeComponent();
    }

    internal static bool IsChinese =>
        LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans";

    internal static string Text(string zh, string en) => IsChinese ? zh : en;

    /// <summary>在编辑器的 UI 线程调用。无选区时要求用户明确确认全片段范围。</summary>
    public static async Task ShowAsync(PianoRollViewModel editor)
    {
        if (_showing) return;
        UProject project = DocManager.Inst.Project;
        if (editor.EditingVoicePart is not { } part || !project.parts.Contains(part) ||
            (uint)part.trackNo >= (uint)project.tracks.Count || part.notes.Count == 0)
        {
            ToastService.Enqueue(Text("请先打开含有音符的声乐片段。", "Open a vocal part containing notes first."));
            return;
        }
        if (PianoRollViewModel.IsBatchEditRunning || DocManager.Inst.HasOpenUndoGroup)
        {
            ToastService.Enqueue(Text("请先完成当前编辑。", "Finish the current edit first."));
            return;
        }
        bool wholePart = editor.SelectedNotes.Count == 0;
        UNote[] notes = wholePart ? [.. part.notes] : [.. editor.SelectedNotes.Distinct().OrderBy(n => n.position)];
        if (notes.Any(n => !part.notes.Contains(n)))
        {
            ToastService.Enqueue(Text("选区已失效，请重新选择音符。", "Select the target notes again."));
            return;
        }
        if (notes.Length > OpenUtau.Core.Editing.SmartPitch.MaxNotes &&
            !part.maskedCurves.Exists(OpenUtau.Core.Editing.PitchTakes.IsVersion))
        {
            ToastService.Enqueue(Text("请分批选择，每次最多 1024 个音符。", "Select up to 1,024 notes at a time."));
            return;
        }
        _showing = true;
        try
        {
            UTrack track = project.tracks[part.trackNo];
            USinger? singer = track.Singer;
            DsConfig? config = null;
            if (singer is { SingerType: USingerType.DiffSinger, Loaded: true } &&
                track.RendererSettings?.Renderer is DiffSingerRenderer && !string.IsNullOrEmpty(singer.Location))
            {
                string directory = singer.Location;
                config = await Task.Run(() => SelectionTuning.ReadConfig(directory));
            }
            if (editor.EditingVoicePart != part || !ReferenceEquals(track.Singer, singer) || DocManager.Inst.Project != project) return;
            TuningPanelModel model = new(editor, project, part, track, notes, wholePart, config);
            string? message = await PopupService.Show<string>(new TuningPanel(), model);
            model.CancelGeneration();
            if (!string.IsNullOrEmpty(message)) ToastService.Enqueue(message, 3200);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "无法打开调音面板");
            ToastService.Enqueue(Text("无法打开调音面板，请检查片段和音轨设置。", "Check your part and track settings and try again."));
        }
        finally
        {
            _showing = false;
        }
    }
}
