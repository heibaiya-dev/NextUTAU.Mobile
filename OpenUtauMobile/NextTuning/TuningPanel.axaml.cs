using System;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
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
        LivePitchSettings.Click += (_, _) =>
        {
            if (DataContext is not TuningPanelModel model) return;
            model.OpenLiveSettings();
            TuningBody.ScrollToHome();
        };
    }

    internal static bool IsChinese =>
        LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans";

    internal static string Text(string zh, string en) => IsChinese ? zh : en;

    /// <summary>保存设置时由同一条命令开启 Live，单独开关则保留原参数。钢琴卷帘按原有订阅刷新。</summary>
    private static void CommitLivePitch(DocManager doc, UVoicePart part, LivePitchChange change)
    {
        UCommand command = change.Settings is { } settings
            ? ClassicLivePitch.SetSettings(part, settings)
            : ClassicLivePitch.SetEnabled(part, change.Enabled);
        doc.StartUndoGroup();
        try
        {
            doc.ExecuteCmd(command);
        }
        catch
        {
            doc.RollBackUndoGroup();
            throw;
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    /// <summary>在编辑器的 UI 线程调用。无选区时要求用户明确确认全片段范围。</summary>
    public static async Task ShowAsync(PianoRollViewModel editor)
    {
        if (_showing) return;
        DocManager doc = DocManager.Inst;
        UProject project = doc.Project;
        if (editor.EditingVoicePart is not { } part || !project.parts.Contains(part) ||
            (uint)part.trackNo >= (uint)project.tracks.Count || part.notes.Count == 0)
        {
            ToastService.Enqueue(Text("请先打开含有音符的声乐片段。", "Open a vocal part containing notes first."));
            return;
        }
        if (PianoRollViewModel.IsBatchEditRunning || doc.HasOpenUndoGroup)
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
        _showing = true;
        try
        {
            UTrack track = project.tracks[part.trackNo];
            USinger? singer = track.Singer;
            IRenderer? renderer = track.RendererSettings?.Renderer;
            DocRevision revision = doc.Revision;
            bool supportsLivePitch = ClassicLivePitch.IsSupported(project, track);
            // 生成上限不应阻止长片段切换实时音高或已保存的版本。
            if (notes.Length > SmartPitch.MaxNotes && !supportsLivePitch && !part.maskedCurves.Exists(PitchTakes.IsVersion))
            {
                ToastService.Enqueue(Text("请分批选择，每次最多 1024 个音符。", "Select up to 1,024 notes at a time."));
                return;
            }
            DsConfig? config = null;
            if (singer is { SingerType: USingerType.DiffSinger, Loaded: true } &&
                renderer is DiffSingerRenderer && !string.IsNullOrEmpty(singer.Location))
            {
                string directory = singer.Location;
                config = await Task.Run(() => SelectionTuning.ReadConfig(directory));
            }
            if (editor.EditingVoicePart != part || !ReferenceEquals(track.Singer, singer) || doc.Project != project) return;
            bool liveEnabled = supportsLivePitch && ClassicLivePitch.IsEnabled(part);
            SmartPitchSettings? liveSettings = supportsLivePitch ? ClassicLivePitch.GetSettings(part) : null;
            TuningPanelModel model = new(editor, project, part, track, notes, wholePart, config, liveEnabled, liveSettings);
            object? result = await PopupService.Show<object>(new TuningPanel(), model);
            model.CancelGeneration();
            string? message = result as string;
            // 只有 Live 页脚会返回请求；取消、系统返回及弹窗异常都不会提交草稿。
            if (result is LivePitchChange change)
            {
                if (doc.Project != project || doc.Revision != revision || editor.EditingVoicePart != part ||
                    !project.parts.Contains(part) || (uint)part.trackNo >= (uint)project.tracks.Count ||
                    project.tracks[part.trackNo] != track || !ReferenceEquals(track.Singer, singer) ||
                    track.RendererSettings?.Renderer != renderer || PianoRollViewModel.IsBatchEditRunning || doc.HasOpenUndoGroup ||
                    !ClassicLivePitch.IsSupported(project, track) || ClassicLivePitch.IsEnabled(part) != liveEnabled ||
                    ClassicLivePitch.GetSettings(part) != liveSettings)
                {
                    ToastService.Enqueue(Text("片段或音轨已变化，请重新打开智能调音。", "The part or track changed. Reopen Smart tuning."));
                    return;
                }
                CommitLivePitch(doc, part, change);
                message = !change.Enabled ? Text("已关闭整段实时音高线。", "Live pitch disabled for the entire part.")
                    : liveEnabled ? Text("已更新本片段的自动音高设置。", "Auto pitch settings updated for this part.")
                    : Text("已开启整段实时音高线。", "Live pitch enabled for the entire part.");
            }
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
