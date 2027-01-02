using System.Linq;
﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Transcribe;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.Storage;
using MobileSeparator = OpenUtauMobile.NextAudio.VocalSeparationService;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>
    /// 「扒谱」页：选音频 → 设参数 → RMVPE 扒谱（预览）→ 满意后写入工程。
    /// <para>
    /// 预览走 <see cref="AssistantTranscribeService.TranscribeAsync"/>（只算不动工程），
    /// 写工程走 <see cref="AssistantTranscribeService.Apply"/>；
    /// 两者都必须在 UI 线程等待，因为最终会下发 <c>UCommand</c>。
    /// </para>
    /// </summary>
    public sealed class AssistantTranscribeViewModel : ViewModelBase, IDisposable {
        const double DefaultBpm = 120;
        static readonly string[] ToneNames = {
            "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B",
        };

        bool engineReady;
        bool extractPitch = true;
        public Func<string, Task<bool>>? ConfirmModelDownload { get; set; }
        public bool ExtractPitch { get => extractPitch; set => this.RaiseAndSetIfChanged(ref extractPitch, value); }
        AssistantContext context = AssistantContext.Empty;
        AssistantTranscribeResult? transcribed;
        AssistantTranscribeRequest? previewRequest;
        UProject? previewProject;
        bool isolateVocals;
        public bool IsolateVocals { get => isolateVocals; set => this.RaiseAndSetIfChanged(ref isolateVocals, value); }
        public string SeparationEngineText => VocalSeparationService.IsInstalled() ? "人声分离模型已就绪" : "人声分离首次使用下载模型（约 64 MiB）";
        bool disposed;
        public bool CanSeparate => !disposed && !isRunning && !string.IsNullOrEmpty(AudioPath);

        CancellationTokenSource? cancellation;
        string audioPath = string.Empty;
        double minNoteMs = 80;
        double splitSemitones = 0.7;
        double offsetSeconds = 0;
        string defaultLyric = "a";
        bool quantize = true;
        int selectedDivisor = 16;
        int selectedTargetIndex;
        bool isRunning;
        double progress;
        string statusText;
        string summaryText = string.Empty;

        public AssistantTranscribeViewModel() {
            engineReady = RmvpeTranscriber.IsInstalled();
            statusText = engineReady
                ? "选一个音频文件，设好参数就能扒谱。"
                : "首次开始扒谱时会提示下载 RMVPE 模型。";
            StartCommand = ReactiveCommand.CreateFromTask(StartAsync);
            CancelCommand = ReactiveCommand.Create(Cancel);
            WriteCommand = ReactiveCommand.Create(WriteToProject);
        }

        /// <summary>量化网格（1/4、1/8、1/16、1/32）。</summary>
        public IReadOnlyList<int> QuantizeDivisors { get; } = new[] { 4, 8, 16, 32 };

        /// <summary>写入目标，顺序与 <see cref="TranscribeTarget"/> 的映射见 <see cref="BuildRequest"/>。</summary>
        public IReadOnlyList<string> TargetOptions { get; } = new[] {
            "新建轨道", "当前轨新建 part", "当前 part 追加",
        };

        public ICommand StartCommand { get; }

        public ICommand CancelCommand { get; }

        public ICommand WriteCommand { get; }

        public string AudioPath {
            get => audioPath;
            private set {
                audioPath = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(AudioDisplay));
                NotifyAvailability();
            }
        }

        /// <summary>路径显示（没选时给一句提示）。</summary>
        public string AudioDisplay => audioPath.Length == 0 ? "还没有选择音频" : audioPath;

        /// <summary>最小时值（ms），短于它的碎片会被丢掉。</summary>
        public double MinNoteMs {
            get => minNoteMs;
            set => this.RaiseAndSetIfChanged(ref minNoteMs, value);
        }

        /// <summary>半音跳变阈值：跳超过这个值就切一个新音符。</summary>
        public double SplitSemitones {
            get => splitSemitones;
            set => this.RaiseAndSetIfChanged(ref splitSemitones, value);
        }

        /// <summary>整体时间偏移（秒），负数表示提前。</summary>
        public double OffsetSeconds {
            get => offsetSeconds;
            set => this.RaiseAndSetIfChanged(ref offsetSeconds, value);
        }

        /// <summary>生成的音符默认歌词。</summary>
        public string DefaultLyric {
            get => defaultLyric;
            set => this.RaiseAndSetIfChanged(ref defaultLyric, value ?? string.Empty);
        }

        public bool Quantize {
            get => quantize;
            set => this.RaiseAndSetIfChanged(ref quantize, value);
        }

        /// <summary>网格下拉框的下标（0..3 ↔ 1/4、1/8、1/16、1/32）。</summary>
        public int QuantizeDivisorIndex {
            get => selectedDivisor switch {
                4 => 0,
                8 => 1,
                32 => 3,
                _ => 2,
            };
            set {
                int divisor = value switch {
                    0 => 4,
                    1 => 8,
                    3 => 32,
                    _ => 16,
                };
                if (selectedDivisor == divisor) {
                    return;
                }
                selectedDivisor = divisor;
                this.RaisePropertyChanged();
            }
        }

        /// <summary>当前网格（1/4、1/8、1/16、1/32）。</summary>
        public int SelectedDivisor => selectedDivisor;

        public int SelectedTargetIndex {
            get => selectedTargetIndex;
            set => this.RaiseAndSetIfChanged(ref selectedTargetIndex, value);
        }

        public bool IsRunning {
            get => isRunning;
            private set {
                this.RaiseAndSetIfChanged(ref isRunning, value);
                NotifyAvailability();
            }
        }

        public double Progress {
            get => progress;
            private set => this.RaiseAndSetIfChanged(ref progress, value);
        }

        public string StatusText {
            get => statusText;
            private set => this.RaiseAndSetIfChanged(ref statusText, value);
        }

        public string SummaryText {
            get => summaryText;
            private set => this.RaiseAndSetIfChanged(ref summaryText, value);
        }

        public bool HasResult {
            get => transcribed != null;
        }

        public bool IsEngineReady => engineReady;

        /// <summary>模型缺失（引擎状态用红色显示）。</summary>
        public bool IsEngineMissing => !engineReady;

        public string EngineText => engineReady ? "RMVPE 已就绪" : "RMVPE · 首次使用需下载";

        public bool CanRun => !disposed && !isRunning && audioPath.Length > 0 && context.Project != null;

        public bool CanWrite => !disposed && !isRunning && transcribed?.Notes.Count > 0 && ReferenceEquals(previewProject, context.Project);

        /// <summary>按钮禁用时的原因说明。</summary>
        public string ContextHint {
            get {
                if (context.Project == null) {
                    return "先打开一个工程。";
                }
                if (audioPath.Length == 0) {
                    return "先选择一个音频文件。";
                }
                return isRunning ? "正在扒谱…" : string.Empty;
            }
        }

        public bool IsHintVisible => !CanRun;

        void NotifyAvailability() {
            this.RaisePropertyChanged(nameof(CanRun));
            this.RaisePropertyChanged(nameof(CanSeparate));
            this.RaisePropertyChanged(nameof(CanWrite));
            this.RaisePropertyChanged(nameof(IsHintVisible));
            this.RaisePropertyChanged(nameof(ContextHint));
        }

        /// <summary>上下文变了（工程 / 片段），写入目标与可用性跟着变。</summary>
        public void UpdateContext(AssistantContext context) {
            if (disposed) return;
            var previousProject = this.context.Project;
            this.context = context ?? AssistantContext.Empty;
            if (!ReferenceEquals(previousProject, this.context.Project)) {
                cancellation?.Cancel();
                transcribed = null;
                previewProject = null;
                previewRequest = null;
                this.RaisePropertyChanged(nameof(HasResult));
            }
            NotifyAvailability();
            if (this.context.Project == null && statusText.Length == 0) {
                StatusText = "先打开一个工程。";
            }
        }

        /// <summary>通过工作区选择可由音频后端直接读取的文件；取消时保留原预览。</summary>
        public async Task PickAudioAsync()
        {
            if (disposed || IsRunning) return;
            UProject? project = context.Project;
            string path = await FilePicker.PickSingleFileAsync("选择音频",
                ["*.mp3", "*.wav", "*.flac", "*.aac", "*.ogg", "*.aiff", "*.aif", "*.aifc"]);
            if (ReferenceEquals(project, context.Project)) SetAudioPath(path);
        }

        /// <summary>文件选择器选完音频后写进这里。</summary>
        public void SetAudioPath(string? path) {
            if (string.IsNullOrWhiteSpace(path)) {
                return;
            }
            if (disposed || IsRunning) return;
            AudioPath = path.Trim();
            transcribed = null;
            SummaryText = string.Empty;
            this.RaisePropertyChanged(nameof(HasResult));
            NotifyAvailability();
            StatusText = "已选择音频，确认参数后开始扒谱。";
        }

        /// <summary>关闭工程时取消推理和下载；令牌由运行该任务的方法在退出时释放。</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ConfirmModelDownload = null;
            context = AssistantContext.Empty;
            previewProject = null;
            previewRequest = null;
            transcribed = null;
            cancellation?.Cancel();
        }

        /// <summary>取消正在跑的扒谱。</summary>
        public void Cancel() {
            if (cancellation == null) {
                return;
            }
            StatusText = "正在取消…";
            cancellation.Cancel();
        }

        /// <summary>把当前参数拼成 Core 的请求对象。</summary>
        public AssistantTranscribeRequest BuildRequest() => new AssistantTranscribeRequest {
            AudioPath = audioPath,
            PitchCurveAmount = ExtractPitch ? 1 : 0,
            OffsetSeconds = offsetSeconds,
            MinNoteMs = minNoteMs,
            SplitSemitones = splitSemitones,
            Quantize = quantize,
            QuantizeDivisor = selectedDivisor,
            DefaultLyric = string.IsNullOrWhiteSpace(defaultLyric) ? "a" : defaultLyric.Trim(),
            Target = selectedTargetIndex switch {
                1 => TranscribeTarget.NewPartOnSelectedTrack,
                2 => TranscribeTarget.SelectedTrack,
                _ => TranscribeTarget.NewTrack,
            },
        };

        async Task StartAsync() {
            if (disposed || isRunning) {
                return;
            }
            var project = context.Project;
            if (project == null) {
                StatusText = "先打开一个工程再扒谱。";
                return;
            }
            if (audioPath.Length == 0) {
                StatusText = "先选择一个音频文件。";
                return;
            }
            using var cts = new CancellationTokenSource();
            cancellation = cts;
            IsRunning = true;
            Progress = 0;
            SummaryText = string.Empty;
            this.RaisePropertyChanged(nameof(HasResult));
            StatusText = "正在用 RMVPE 扒谱…";
            var stopwatch = Stopwatch.StartNew();
            var request = BuildRequest();
            bool useIsolation = IsolateVocals;
            DirectoryInfo? temporary = null;
            try {
                if (!await EnsureRmvpe(cts.Token)) return;
                if (useIsolation && !await EnsureSeparation(cts.Token)) return;
                cts.Token.ThrowIfCancellationRequested();
                const string vocalsStage = "正在分离人声…";
                const string notesStage = "正在用 RMVPE 扒谱…";
                using IExtractionProgress? background = ServiceHub.BeginNoteExtraction?.Invoke(
                    useIsolation ? vocalsStage : notesStage, Cancel);
                IProgress<double> StageProgress(string stage) => new Progress<double>(value =>
                {
                    if (disposed || cancellation != cts || cts.IsCancellationRequested || StatusText != stage) return;
                    Progress = Math.Clamp(value * 100.0, 0.0, 100.0);
                    background?.Report(stage, Progress);
                });
                var analysisRequest = request;
                if (useIsolation) {
                    temporary = Directory.CreateTempSubdirectory("nextutau-vocals-");
                    string vocals = Path.Combine(temporary.FullName, "vocals.wav");
                    StatusText = vocalsStage;
                    Progress = 0;
                    IProgress<double> stemProgress = StageProgress(vocalsStage);
                    await MobileSeparator.SeparateFileAsync(request.AudioPath, vocals, true,
                        new Progress<double>(p => stemProgress.Report(p / 100d)), cts.Token);
                    analysisRequest = request with { AudioPath = vocals };
                }
                StatusText = notesStage;
                Progress = 0;
                background?.Report(notesStage, null);
                var result = await AssistantTranscribeService.Shared
                    .TranscribeAsync(analysisRequest, project, StageProgress(notesStage), cts.Token)
                    .ConfigureAwait(true);
                cts.Token.ThrowIfCancellationRequested();
                stopwatch.Stop();
                if (!result.Ok) {
                    transcribed = null;
                    SummaryText = result.Summary;
                    StatusText = "扒谱失败。";
                    return;
                }
                if (!ReferenceEquals(project, context.Project)) { StatusText = "已切换工程，丢弃旧工程的扒谱结果。"; return; }
                transcribed = result;
                previewProject = project;
                previewRequest = request;
                SummaryText = BuildSummary(result, stopwatch.Elapsed);
                StatusText = result.Notes.Count > 0
                    ? "扒谱完成，先看结果，满意再写入工程。"
                    : "没有识别到音符，试试调小「最小时值」或换一段干声。";
                Progress = 100;
            } catch (OperationCanceledException) {
                transcribed = null;
                StatusText = "已取消。";
            } catch (Exception e) {
                transcribed = null;
                StatusText = "扒谱失败：" + e.Message;
            } finally {
                if (temporary != null) { try { temporary.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                cancellation = null;
                IsRunning = false;
                this.RaisePropertyChanged(nameof(HasResult));
                NotifyAvailability();
            }
        }

        /// <summary>导出选定分轨，文件选择器返回时重新核对来源，避免误写其他工程。</summary>
        public async Task ExportStemAsync(bool vocalsOnly)
        {
            if (!CanSeparate) return;
            string path = AudioPath;
            UProject? project = context.Project;
            string stem = vocalsOnly ? "人声" : "伴奏";
            string destination = await FilePicker.SaveFileAsync($"导出{stem}", ".wav",
                $"{Path.GetFileNameWithoutExtension(path)}-{stem}");
            if (string.IsNullOrWhiteSpace(destination) || !CanSeparate || AudioPath != path ||
                !ReferenceEquals(project, context.Project)) return;
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            {
                StatusText = "请另选文件，不能覆盖源音频。";
                return;
            }
            using CancellationTokenSource cts = new();
            cancellation = cts;
            IsRunning = true;
            Progress = 0;
            try
            {
                if (!await EnsureSeparation(cts.Token)) return;
                string stage = $"正在生成{stem}…";
                StatusText = stage;
                Progress = 0;
                using IExtractionProgress? background = ServiceHub.BeginNoteExtraction?.Invoke(stage, Cancel);
                await MobileSeparator.SeparateFileAsync(path, destination, vocalsOnly, new Progress<double>(p =>
                {
                    if (disposed || cancellation != cts || cts.IsCancellationRequested) return;
                    Progress = p;
                    background?.Report(stage, p);
                }), cts.Token, directExport: true);
                StatusText = $"已保存{stem}：{destination}";
                Progress = 100;
            }
            catch (OperationCanceledException) { StatusText = "已取消。"; }
            catch (Exception ex) { StatusText = $"导出{stem}失败：{ex.Message}"; }
            finally { cancellation = null; IsRunning = false; }
        }

        async Task<bool> EnsureSeparation(CancellationToken token) {
            if (VocalSeparationService.IsInstalled()) return true;
            if (ConfirmModelDownload == null || !await ConfirmModelDownload("人声分离（约 64 MiB）")) {
                StatusText = "已跳过分离模型下载。";
                return false;
            }
            token.ThrowIfCancellationRequested();
            StatusText = "正在下载人声分离模型…";
            await VocalSeparationService.DownloadAsync(new System.Progress<double>(p => Progress = p * 100), token);
            this.RaisePropertyChanged(nameof(SeparationEngineText));
            return true;
        }

        async Task<bool> EnsureRmvpe(CancellationToken token) {
            RefreshEngineStatus();
            if (engineReady) return true;
            if (ConfirmModelDownload == null || !await ConfirmModelDownload("RMVPE 音高识别（约 319 MiB）")) {
                StatusText = "已跳过 RMVPE 下载。";
                return false;
            }
            token.ThrowIfCancellationRequested();
            StatusText = "正在下载 RMVPE 模型…";
            try {
                await OpenUtau.Core.ModelAssets.EnsureAsync("rmvpe", new System.Progress<double>(p => {
                    Progress = p * 100;
                    if (p >= .97 && !token.IsCancellationRequested && StatusText == "正在下载 RMVPE 模型…") {
                        StatusText = "正在校验并安装 RMVPE 模型…";
                    }
                }), token);
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                throw new InvalidOperationException(
                    $"RMVPE 模型下载失败：{e.Message}\n也可以手动把 rmvpe.onnx 放到 {RmvpeTranscriber.GetModelPath()}", e);
            }
            RefreshEngineStatus();
            if (!engineReady) throw new InvalidOperationException("模型下载完成，但未找到 rmvpe.onnx。");
            return true;
        }

        internal void RefreshEngineStatus() {
            engineReady = RmvpeTranscriber.IsInstalled();
            this.RaisePropertyChanged(nameof(SeparationEngineText));
            this.RaisePropertyChanged(nameof(EngineText));
            this.RaisePropertyChanged(nameof(IsEngineReady));
            this.RaisePropertyChanged(nameof(IsEngineMissing));
        }

        // 写入工程：一条 undo 记录（新建轨/片段 + 批量加音）。
        void WriteToProject() {
            var project = context.Project;
            var preview = transcribed;
            if (!CanWrite || project == null || preview == null || previewRequest == null) {
                StatusText = "还没有可写入的结果。";
                return;
            }
            try {
                var applied = AssistantTranscribeService.Shared
                    .Apply(previewRequest, preview, project, context.Part);
                StatusText = applied.Summary;
                if (applied.Ok) {
                    SummaryText = applied.Summary;
                    transcribed = null;
                    this.RaisePropertyChanged(nameof(HasResult));
                    NotifyAvailability();
                }
            } catch (Exception e) {
                StatusText = "写入失败：" + e.Message;
            }
        }

        string BuildSummary(AssistantTranscribeResult result, TimeSpan elapsed) {
            if (result.Notes.Count == 0) {
                return result.Summary;
            }
            int minTone = int.MaxValue;
            int maxTone = int.MinValue;
            int endTick = 0;
            foreach (var note in result.Notes) {
                minTone = Math.Min(minTone, note.Tone);
                maxTone = Math.Max(maxTone, note.Tone);
                endTick = Math.Max(endTick, note.Position + note.Duration);
            }
            double seconds = TicksToSeconds(context.Project, endTick);
            return $"音符 {result.Notes.Count} 个 · 音域 {ToneName(minTone)}–{ToneName(maxTone)}"
                + $" · 时长 {seconds.ToString("F1", CultureInfo.InvariantCulture)} s"
                + $" · 耗时 {elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s";
        }

        static string ToneName(int tone) {
            int index = ((tone % 12) + 12) % 12;
            int octave = tone / 12 - 1;
            return ToneNames[index] + octave.ToString(CultureInfo.InvariantCulture);
        }

        // tick → 秒：按工程的 tempo 列表分段累加，和钢琴卷帘上的时间轴保持一致。
        static double TicksToSeconds(UProject? project, int ticks) {
            if (project == null || ticks <= 0) {
                return 0;
            }
            int resolution = project.resolution;
            var tempos = project.tempos;
            if (tempos == null || tempos.Count == 0) {
                return ticks * 60.0 / (DefaultBpm * resolution);
            }
            double seconds = 0;
            for (int i = 0; i < tempos.Count; i++) {
                int start = tempos[i].position;
                int end = i + 1 < tempos.Count ? tempos[i + 1].position : int.MaxValue;
                if (ticks <= start) {
                    break;
                }
                double bpm = tempos[i].bpm > 0 ? tempos[i].bpm : DefaultBpm;
                int span = Math.Min(ticks, end) - start;
                seconds += span * 60.0 / (bpm * resolution);
            }
            return seconds;
        }
    }
}
