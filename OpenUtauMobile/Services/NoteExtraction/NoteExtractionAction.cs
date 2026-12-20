using System;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Services.NoteExtraction;

internal sealed class NoteExtractionAction
{
    private bool running;

    public async Task RunAsync(UWavePart source)
    {
        if (running) return;
        running = true;
        UProject project = DocManager.Inst.Project;
        try
        {
            NoteExtractionRequest? request = await PopupService.Show<NoteExtractionRequest>(
                new NoteExtractionPopup(), new NoteExtractionPopupViewModel());
            if (request == null || !ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(source)) return;
            UVoicePart? result = null;
            string notes = L.S("NoteExtraction.Running");
            string pitch = L.S("NoteExtraction.ExtractingPitch");
            using CancellationTokenSource stop = new();
            using IExtractionProgress? background = ServiceHub.BeginNoteExtraction?.Invoke(notes, stop.Cancel);
            await LoadingPopupService.RunAsync(notes, 0,
                async (loading, dialogToken) =>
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
                    // 加载任务完成后再读取 PCM；操作期间弹窗阻止编辑源分片。
                    if (source.Peaks != null) await source.Peaks.WaitAsync(cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    result = await Task.Run(() =>
                    {
                        UVoicePart extracted;
                        using (var backend = GameBackendProvider.Create(request.Backend))
                        {
                            Log.Information("Note extraction: requested and active backend = {Backend}", backend.Name);
                            extracted = NoteExtractionService.Extract(project, source, backend, cancellation,
                                (current, total) => Report(notes, current, total), request.Settings);
                        }
                        // 释放 GAME 模型后再加载 RMVPE，避免两套模型同时占用移动设备内存。
                        if (request.Settings.ExtractPitch)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            Report(pitch, 0, 1);
                            NoteExtractionService.ExtractPitch(project, source, extracted, cancellation,
                                (current, total) => Report(pitch, current, total));
                        }
                        return extracted;
                    }, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                });

            stop.Token.ThrowIfCancellationRequested();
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
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error(ex, "Note extraction failed");
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(ex)));
        }
        finally
        {
            running = false;
        }
    }
}
