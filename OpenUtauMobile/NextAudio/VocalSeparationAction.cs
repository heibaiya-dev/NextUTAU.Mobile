using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.ViewModels;
using Serilog;
using static OpenUtauMobile.NextAudio.SeparationText;

namespace OpenUtauMobile.NextAudio;

/// <summary>编辑器入口：用户选片段、确认模型、本机分离，最后在 UI 线程一次性提交。</summary>
public static class VocalSeparationAction
{
    private static bool running;

    /// <summary>打开音频片段选择器；有选中分片时优先选中它，仍可切换到其他音频。</summary>
    public static async Task RunAsync(UWavePart? preferred = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => RunAsync(preferred));
            return;
        }
        if (running) return;
        if (OperatingSystem.IsBrowser())
        {
            ToastService.Enqueue(T("浏览器不支持本地音频分离。", "Local audio separation is unavailable in the browser."));
            return;
        }

        running = true;
        try
        {
            DocManager document = DocManager.Inst;
            UProject project = document.Project;
            VocalSeparationPopupViewModel picker = new(project, preferred);
            if (picker.Sources.Length == 0)
            {
                ToastService.Enqueue(T("请先通过“导入音频”添加一个音频片段。", "Use Import audio to add an audio clip first."));
                return;
            }
            using ProjectWatch watch = new(document);
            try
            {
                SeparationChoice? choice = await PopupService.Show<SeparationChoice>(new VocalSeparationPopup(), picker);
                if (choice == null) return;
                watch.Token.ThrowIfCancellationRequested();
                await ProcessAsync(document, project, choice, watch);
            }
            catch (OperationCanceledException)
            {
                if (watch.Token.IsCancellationRequested)
                    ToastService.Enqueue(T("工程已更改，已取消分离。", "The project changed. Separation was cancelled."));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Audio separation failed");
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(ex)));
        }
        finally
        {
            running = false;
        }
    }

    /// <summary>先验证现有音频与模型，避免无效片段触发下载；只让后台任务接触快照和新分片。</summary>
    private static async Task ProcessAsync(DocManager document, UProject project, SeparationChoice choice, ProjectWatch watch)
    {
        UWavePart source = choice.Source.Part;
        UTrack track = project.tracks[source.trackNo];
        Clip snapshot = Clip.Capture(source);
        void CheckDocument()
        {
            watch.Token.ThrowIfCancellationRequested();
            if (document.Project != project || document.HasOpenUndoGroup || !project.parts.Contains(source) ||
                project.tracks.ElementAtOrDefault(snapshot.TrackNo) != track || snapshot != Clip.Capture(source) ||
                choice.Source.MuteSource != (project.parts.Count(part => part.trackNo == source.trackNo) == 1))
                throw new InvalidOperationException(T("工程已更改，请重新选择音频。", "The project changed. Select the clip again."));
        }

        CheckDocument();
        if (!File.Exists(snapshot.Path)) throw new FileNotFoundException(T("找不到源音频文件。", "Source audio file not found."), snapshot.Path);
        string model = Path.Combine(PathManager.Inst.DependencyPath, "uvr-mdx", SeparationModel.FileName);
        bool installed = false;
        if (File.Exists(model) || source.Peaks is { IsCompleted: false })
        {
            await LoadingPopupService.RunAsync(T("正在检查音频与分离模型…", "Checking audio and separation model…"), async (_, cancel) =>
            {
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, watch.Token);
                if (source.Peaks != null) await source.Peaks.WaitAsync(linked.Token);
                installed = await Task.Run(() => SeparationModel.VerifyAsync(model, linked.Token), linked.Token);
                linked.Token.ThrowIfCancellationRequested();
            });
        }
        CheckDocument();
        float[] samples = source.Samples;
        int channels = source.channels;
        VocalSeparationService.ValidateSource(samples, channels, source.sampleRate);
        if (!installed && !await ConfirmDownloadAsync()) return;
        CheckDocument();

        // 独立时间轴只用于后台加载结果；不要把可能正在编辑的工程交给工作线程。
        UProject timing = new()
        {
            tempos = [.. project.tempos.Select(t => new UTempo(t.position, t.bpm))],
            timeSignatures = [.. project.timeSignatures.Select(s => new UTimeSignature(s.barPosition, s.beatPerBar, s.beatUnit))],
        };
        timing.timeAxis.BuildSegments(timing);
        string folder = Path.Combine(PathManager.Inst.DataPath, "Separated Audio");
        UWavePart result = new()
        {
            position = snapshot.Position, skip = snapshot.Skip, trim = snapshot.Trim,
            fadein = snapshot.FadeIn, fadeout = snapshot.FadeOut, trackNo = snapshot.TrackNo + 1,
        };
        string label = choice.VocalsOnly ? T("人声", "Vocals") : T("伴奏", "Backing");
        string separating = T($"正在提取{label}…", $"Extracting {label.ToLowerInvariant()}…");
        string loadingWave = T("正在生成新轨波形…", "Building the new waveform…");
        string downloading = T("正在下载 UVR-MDX 模型…", "Downloading UVR-MDX…");
        string firstStage = installed ? separating : downloading;
        using CancellationTokenSource stop = new();
        using IExtractionProgress? background = ServiceHub.BeginNoteExtraction?.Invoke(firstStage, stop.Cancel);
        string? ownedFile = null;
        try
        {
            await LoadingPopupService.RunAsync(firstStage,
                async (loading, cancel) =>
                {
                    using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, watch.Token, stop.Token);
                    CancellationToken token = linked.Token;
                    await Task.Run(async () =>
                    {
                        if (!installed)
                            await SeparationModel.DownloadAsync(model, new SeparationProgress(downloading, loading, background), token);
                        token.ThrowIfCancellationRequested();
                        loading.SetIndeterminate(separating);
                        background?.Report(separating, null);
                        Directory.CreateDirectory(folder);
                        string pending = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
                        using (FileStream file = new(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            ownedFile = pending;
                            VocalSeparationService.Separate(model, samples, channels, choice.VocalsOnly, file,
                                new SeparationProgress(separating, loading, background), token);
                        }

                        // 先释放 ONNX 及频谱缓冲，再由 Core 加载新音频。取消时也等待读取句柄关闭。
                        token.ThrowIfCancellationRequested();
                        loading.SetIndeterminate(loadingWave);
                        background?.Report(loadingWave, null);
                        result.FilePath = pending;
                        result.Load(timing);
                        if (await result.Peaks == null || result.Samples is not { Length: > 0 } || result.Duration <= 0)
                            throw new InvalidDataException("分离结果不是有效的音频片段。");
                        token.ThrowIfCancellationRequested();
                        ownedFile = Publish(pending, snapshot.Path, choice.VocalsOnly);
                        result.FilePath = ownedFile;
                    }, token);
                    token.ThrowIfCancellationRequested();
                });
            CheckDocument();
            stop.Token.ThrowIfCancellationRequested();
            watch.Stop();
            Commit(document, project, track, result, label, choice.Source.MuteSource);
            ownedFile = null;
            ToastService.Enqueue(T($"已将{label}添加到新轨。", $"Added {label.ToLowerInvariant()} to a new track."));
        }
        finally
        {
            // 只清理本次创建且未被工程使用的文件。已提交文件须保留，以便撤销后重做。
            if (ownedFile != null && !project.parts.Contains(result))
            {
                try { File.Delete(ownedFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Cannot clean up unused separation output {Path}", ownedFile);
                }
            }
        }
    }

    /// <summary>两个界面共享真实进度；用已处理的音频估算剩余时间，不虚增百分比。</summary>
    private sealed class SeparationProgress(string stage, LoadingPopupViewModel loading, IExtractionProgress? background)
        : IProgress<double>
    {
        private readonly long start = Environment.TickCount64;

        public void Report(double value)
        {
            double elapsed = (Environment.TickCount64 - start) / 1000d;
            string text = stage;
            if (elapsed >= 5 && value is > 0 and < 99)
            {
                int minutes = (int)Math.Ceiling(elapsed * (100 - value) / (60 * value));
                text += T($"  预计剩余 {minutes} 分钟", $"  About {minutes} min left");
            }
            loading.UpdateProgress(value, text);
            background?.Report(text, value);
        }
    }

    private static async Task<bool> ConfirmDownloadAsync()
    {
        OptionConfirmOption[] choices =
        [
            new(T("取消", "Cancel"), "cancel"),
            new(T("下载并分离", "Download"), "download", isPrimary: true),
        ];
        string? answer = await OptionConfirmPopupService.ShowAsync(T("下载分离模型？", "Download separation model?"),
            T("未找到有效的 UVR-MDX 模型。将从 GitHub 下载约 64 MiB 并校验 SHA-256，之后可离线使用。不会上传音频。",
                "A valid UVR-MDX model was not found. Download 64 MiB from GitHub and verify its SHA-256 for offline use? Audio is never uploaded."), choices);
        return answer == "download";
    }

    /// <summary>原子发布完整 WAV，重名时另取文件名，不覆盖源文件或历史分离结果。</summary>
    private static string Publish(string pending, string input, bool vocalsOnly)
    {
        string suffix = vocalsOnly ? "vocals" : "instrumental";
        string stem = $"{Path.GetFileNameWithoutExtension(input)}-{suffix}";
        for (int i = 1; ; i++)
        {
            string name = i == 1 ? stem : $"{stem} ({i})";
            string final = Path.Combine(Path.GetDirectoryName(pending)!, name + ".wav");
            try
            {
                File.Move(pending, final);
                return final;
            }
            catch (IOException) when (File.Exists(final)) { }
        }
    }

    /// <summary>插入音轨、分片和必要的独奏/静音变更，共用一个撤销组。</summary>
    private static void Commit(DocManager document, UProject project, UTrack source, UWavePart part, string label, bool muteSource)
    {
        Dispatcher.UIThread.VerifyAccess();
        UTrack output = new($"{source.TrackName} ({label})")
        {
            TrackNo = part.trackNo, TrackColor = source.TrackColor,
            Volume = source.Volume, Pan = source.Pan,
            Solo = source.Solo, Muted = !source.Solo && project.SoloTrackExist,
        };
        if (source.MixFx != null) output.MixFx = source.MixFx.Clone();
        PlaybackManager.Inst.StopPlayback();
        document.StartUndoGroup(T("人声与伴奏分离", "Separate vocals and backing"));
        try
        {
            document.ExecuteCmd(new AddTrackCommand(project, output));
            document.ExecuteCmd(new AddPartCommand(project, part));
            if (muteSource)
            {
                if (source.Solo) document.ExecuteCmd(new ChangeMixSoloCommand(project, source, false));
                if (!source.Mute) document.ExecuteCmd(new ChangeMixMuteCommand(project, source, true));
            }
        }
        catch
        {
            document.RollBackUndoGroup();
            throw;
        }
        finally
        {
            document.EndUndoGroup();
        }
    }

    /// <summary>保留裁剪、位置和淡入淡出参数，避免将编辑效果烘焙进文件而重复应用。</summary>
    private readonly record struct Clip(string Path, int TrackNo, int Position, int Skip, int Trim, int FadeIn, int FadeOut)
    {
        internal static Clip Capture(UWavePart part) => new(part.FilePath, part.trackNo, part.position, part.skip, part.trim, part.fadein, part.fadeout);
    }

    /// <summary>切换工程或编辑时取消；后台音素通知也可能递增工程版本，不能仅凭版本判定改动。</summary>
    private sealed class ProjectWatch : ICmdSubscriber, IDisposable
    {
        private readonly DocManager document;
        private readonly CancellationTokenSource changed = new();
        internal CancellationToken Token => changed.Token;

        internal ProjectWatch(DocManager document)
        {
            this.document = document;
            document.AddSubscriber(this);
        }

        public void OnNext(UCommand cmd, bool isUndo)
        {
            if (cmd is not UNotification || cmd is LoadProjectNotification) changed.Cancel();
        }

        internal void Stop() => document.RemoveSubscriber(this);

        public void Dispose()
        {
            Stop();
            changed.Dispose();
        }
    }
}
