using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.NextTuning;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Services.NoteExtraction;

internal sealed class NoteExtractionAction
{
    private bool running;

    /// <summary>提取新音符，并可选同时提取音高。</summary>
    public Task RunAsync(UWavePart source) => RunAsync(source, pitchOnly: false);

    /// <summary>选择已有目标轨道，只提取 PITD；与音符提取共用运行互斥和取消机制。</summary>
    public Task RunPitchAsync(UWavePart source) => RunAsync(source, pitchOnly: true);

    /// <summary>从本地文件提取 PIT；音频第 0 帧对应工程中的偏移秒数，可为负。临时音频不加入工程。</summary>
    public Task RunPitchAsync(string audioPath, double offsetSeconds) =>
        RunAsync(new UWavePart { FilePath = audioPath }, pitchOnly: true, fileOriginMs: offsetSeconds * 1000d);

    private async Task RunAsync(UWavePart source, bool pitchOnly, double? fileOriginMs = null)
    {
        if (running) return;
        running = true;
        UProject project = DocManager.Inst.Project;
        try
        {
            if (pitchOnly)
            {
                await RunPitchOnlyAsync(project, source, fileOriginMs);
                return;
            }
            NoteExtractionRequest? request = await PopupService.Show<NoteExtractionRequest>(
                new NoteExtractionPopup(), new NoteExtractionPopupViewModel());
            if (request == null || !ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(source)) return;
            UVoicePart? result = null;
            string notes = L.S("NoteExtraction.Running");
            string pitch = L.S("NoteExtraction.ExtractingPitch");
            await RunWithProgressAsync(source, notes, async (cancellation, report) =>
            {
                result = await Task.Run(() =>
                {
                    UVoicePart extracted;
                    using (IGameBackend backend = GameBackendProvider.Create(request.Backend))
                    {
                        Log.Information("Note extraction: requested and active backend = {Backend}", backend.Name);
                        extracted = NoteExtractionService.Extract(project, source, backend, cancellation,
                            (current, total) => report(notes, current, total), request.Settings);
                    }
                    // 释放 GAME 模型后再加载 RMVPE，避免两套模型同时占用移动设备内存。
                    if (request.Settings.ExtractPitch)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        report(pitch, 0, 1);
                        NoteExtractionService.ExtractPitch(project, source, extracted, cancellation,
                            (current, total) => report(pitch, current, total));
                    }
                    return extracted;
                }, cancellation);
            });
            if (!ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(source)) return;
            if (result == null || result.notes.Count == 0)
            {
                ToastService.Enqueue(L.S("NoteExtraction.Empty"));
                return;
            }
            result.trackNo = project.tracks.Count;
            DocManager.Inst.StartUndoGroup();
            try
            {
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, new UTrack(project) { TrackNo = result.trackNo }));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, result));
            }
            finally
            {
                DocManager.Inst.EndUndoGroup();
            }
        }
        catch (OperationCanceledException)
        {
            if (pitchOnly) ToastService.Enqueue(L.S("SingerSetup.Cancelled"));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Extraction failed (pitch only: {PitchOnly})", pitchOnly);
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(ex)));
        }
        finally
        {
            running = false;
        }
    }

    private static async Task RunPitchOnlyAsync(UProject project, UWavePart source, double? fileOriginMs)
    {
        if (!RmvpeTranscriber.IsInstalled())
        {
            ToastService.Enqueue(L.S("NoteExtraction.RmvpeMissing"));
            return;
        }
        DocManager doc = DocManager.Inst;
        DocRevision revision = doc.Revision;
        if (fileOriginMs is double offset)
        {
            if (!double.IsFinite(offset)) throw new ArgumentOutOfRangeException(nameof(fileOriginMs));
            source.position = project.timeAxis.MsPosToTickPos(offset);
            source.Load(project);
            if (source.Duration <= 0)
            {
                ToastService.Enqueue(string.Format(L.S("ImportTracks.UnreadableAudio"), source.name));
                return;
            }
        }
        (int, int, int, int, int) placement = (source.trackNo, source.position, source.End, source.skip, source.trim);
        PitchExtractionService.Clip clip = new(source, fileOriginMs ?? project.timeAxis.TickPosToMsPos(source.position),
            fileOriginMs.HasValue ? project.timeAxis.MsPosToTickPos(fileOriginMs.Value + source.fileDurationMs) : source.End);
        PitchExtractionService.Target[] targets = PitchExtractionService.GetTargets(project, clip);
        if (targets.Length == 0)
        {
            ToastService.Enqueue(L.S("PitchExtraction.NoTarget"));
            return;
        }

        GraphPickerItem[] items = [.. targets.Select(target => new GraphPickerItem((target.Index + 1).ToString(),
            $"{target.Index + 1} · {(string.IsNullOrWhiteSpace(target.Track.TrackName) ? L.S("ImportTracks.Unassigned") : target.Track.TrackName)}",
            string.Format(L.S("PitchExtraction.Parts"), target.Parts.Length)))];
        int selected = -1;
        using GraphItemPickerViewModel picker = new(L.S("PitchExtraction.Title"), L.S("PitchExtraction.Target"), items,
            item => { selected = Array.IndexOf(items, item); return null; }, searchHint: L.S("PitchExtraction.Search"));
        if (!await PopupService.Show<bool>(new GraphItemPickerPopup(), picker) || selected < 0) return;
        PitchExtractionService.Target target = targets[selected];

        bool IsCurrent() => doc.Project == project && doc.Revision == revision && !doc.HasOpenUndoGroup
            && (fileOriginMs.HasValue || project.parts.Contains(source))
            && placement == (source.trackNo, source.position, source.End, source.skip, source.trim)
            && (uint)target.Index < (uint)project.tracks.Count && project.tracks[target.Index] == target.Track
            && target.Parts.All(part => part.trackNo == target.Index && project.parts.Contains(part));

        List<(UVoicePart Part, UCurve Curve)> changes = [];
        string stage = L.S("NoteExtraction.ExtractingPitch");
        if (IsCurrent())
        {
            await RunWithProgressAsync(source, stage, async (cancellation, report) =>
            {
                if (!IsCurrent()) return;
                changes = await PitchExtractionService.ExtractAsync(project, clip, target, cancellation,
                    (current, total) => report(stage, current, total));
            });
        }
        if (!IsCurrent())
        {
            ToastService.Enqueue(L.S("PitchExtraction.Changed"));
            return;
        }
        if (changes.Count == 0)
        {
            ToastService.Enqueue(L.S("PitchExtraction.Empty"));
            return;
        }

        // 所有分片推理成功并再次核对目标后，才在 UI 线程一次提交。
        doc.StartUndoGroup("PitchExtraction.Title");
        try
        {
            foreach ((UVoicePart part, UCurve curve) in changes) doc.ExecuteCmd(new ReplaceTuningCurveCommand(part, curve));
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
        ToastService.Enqueue(string.Format(L.S("PitchExtraction.Success"), items[selected].Title, changes.Count));
    }

    /// <summary>等待音频加载，并将弹窗与后台通知的取消请求传到同一推理任务。</summary>
    private static async Task RunWithProgressAsync(UWavePart source, string message,
        Func<CancellationToken, Action<string, int, int>, Task> run)
    {
        using CancellationTokenSource stop = new();
        using IExtractionProgress? background = ServiceHub.BeginNoteExtraction?.Invoke(message, stop.Cancel);
        await LoadingPopupService.RunAsync(message, 0, async (loading, dialogToken) =>
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(dialogToken, stop.Token);
            CancellationToken cancellation = linked.Token;
            void Report(string stage, int current, int total)
            {
                double percent = total > 0 ? Math.Clamp(100d * current / total, 0, 100) : 0;
                loading.UpdateProgress(percent, stage);
                background?.Report(stage, percent);
            }

            loading.SetIndeterminate();
            if (source.Peaks != null) await source.Peaks.WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            await run(cancellation, Report);
            cancellation.ThrowIfCancellationRequested();
        });
        stop.Token.ThrowIfCancellationRequested();
    }
}
