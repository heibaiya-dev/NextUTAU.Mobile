using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.SingerInstallation;
using OpenUtauMobile.Services.SingerPlugins;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace OpenUtauMobile.ViewModels
{
    /// <summary>快装默认自动识别归档内每个歌手，也允许手动指定类型和两种编码。</summary>
    public sealed class QuickSingerSetupViewModel(MainViewModel navigator, BuiltinSingerInstaller installer, string path)
        : BuiltinSingerSetupViewModel(navigator, installer, path);

    /// <summary>内置声库快装、可取消安装及结果页。指定类型入口仍保留其预选类型。</summary>
    public abstract class BuiltinSingerSetupViewModel : NavigateViewModelBase, ISingerInstallationPage, IDisposable
    {
        private readonly BuiltinSingerInstaller installer;
        private readonly CompositeDisposable subscriptions = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly SemaphoreSlim previewGate = new(1, 1);
        private readonly List<Task> previewOperations = [];
        private CancellationTokenSource? previewCancellation;
        private CancellationTokenSource? installCancellation;
        private Task installation = Task.CompletedTask;
        private Task? closing;
        private bool initialized;
        private VoicebankAnalysis? analysis;
        private bool disposed;
        private long previewVersion;
        private static readonly string[] viewProperties =
        [
            nameof(ShowPreview), nameof(ShowPackageMetadata), nameof(ShowPackageMetadataError),
            nameof(ShowForm), nameof(IsSuccessful), nameof(ResultTitle),
        ];

        private sealed record PreviewResult(VoicebankAnalysis? Analysis, (string Name, string Version)? Package);
        public string ArchiveFilePath { get; }
        public string FileName => Path.GetFileName(ArchiveFilePath);
        public string InstallerName => IsArchive ? L.S("SingerSetup.Quick") : installer.DisplayName;
        public bool IsArchive => installer.IsArchive;
        private readonly Encoding[] encodings = VoicebankInstaller.SupportedEncodings;
        private static readonly string[] Types = ["utau", "diffsinger", "enunu", "neutrino"];
        public string[] EncodingNames { get; }
        public string[] SingerTypes { get; }
        [Reactive] public int ArchiveEncodingIndex { get; set; }
        [Reactive] public int TextEncodingIndex { get; set; }
        [Reactive] public int CharacterEncodingIndex { get; set; }
        [Reactive] public int SingerTypeIndex { get; set; }
        [Reactive] public string SettingsSummary { get; private set; } = "";
        [Reactive] public string CheckResult { get; private set; } = "";
        [Reactive] public string Warning { get; private set; } = "";
        [Reactive] public bool IsIncomplete { get; private set; }
        [Reactive] public bool AllowIncomplete { get; set; }
        [Reactive] public IReadOnlyList<string> TextItems { get; private set; } = [];
        /// <summary>单文件安装确认中的歌手名称，不与编码样例混用。</summary>
        [Reactive] public string PackageName { get; private set; } = "";
        /// <summary>安装包声明的声库版本，缺失时不显示对应信息行。</summary>
        [Reactive] public string PackageVersion { get; private set; } = "";
        [Reactive] public bool IsPreviewLoading { get; private set; }
        [Reactive] public bool HasPreviewError { get; private set; }
        [Reactive] public bool IsBusy { get; private set; }
        [Reactive] public bool IsCancelling { get; private set; }
        [Reactive] public bool IsClosing { get; private set; }
        [Reactive] public bool IsFinished { get; private set; }
        [Reactive] public bool IsCancelled { get; private set; }
        [Reactive] public bool HasFailed { get; private set; }
        [Reactive] public bool IsProgressIndeterminate { get; private set; }
        [Reactive] public double ProgressPercent { get; private set; }
        [Reactive] public string Message { get; private set; } = "";
        [Reactive] public string Error { get; private set; } = "";
        public bool ShowForm => !IsFinished && !IsBusy;
        public bool ShowPreview => ShowForm && IsArchive;
        /// <summary>单文件包读取成功后展示带标签的元数据确认区域。</summary>
        public bool ShowPackageMetadata => ShowForm && !IsArchive && !IsPreviewLoading && !HasPreviewError;
        /// <summary>元数据读取失败仅显示简短提示，不作为单文件安装的前置条件。</summary>
        public bool ShowPackageMetadataError => ShowForm && !IsArchive && !IsPreviewLoading && HasPreviewError;
        /// <summary>结果页成功状态，与取消、失败状态互斥。</summary>
        public bool IsSuccessful => IsFinished && !IsCancelled && !HasFailed;
        public string ResultTitle => L.S(IsCancelled ? "SingerSetup.Cancelled" : HasFailed ? "SingerSetup.Failed" : "SingerSetup.Success");
        public ReactiveCommand<Unit, Unit> InstallCommand { get; }
        public ReactiveCommand<Unit, Unit> CancelCommand { get; }
        public ReactiveCommand<Unit, Unit> ExitCommand { get; }

        protected BuiltinSingerSetupViewModel(MainViewModel navigator, BuiltinSingerInstaller installer, string sourcePath)
            : base(navigator)
        {
            this.installer = installer;
            ArchiveFilePath = sourcePath;
            EncodingNames = [L.S("SingerSetup.Auto"), .. encodings.Select(Label)];
            SingerTypes = [L.S("SingerSetup.Auto"), "UTAU", "DiffSinger", "ENUNU", "NEUTRINO"];
            SingerTypeIndex = Array.IndexOf(Types, installer.SingerType) + 1;
            IsPreviewLoading = true;
            IObservable<bool> editable = this.WhenAnyValue(item => item.IsBusy, item => item.IsClosing,
                item => item.IsFinished, item => item.IsPreviewLoading, item => item.HasPreviewError,
                (busy, leaving, finished, loading, failed) => !busy && !leaving && !finished && !loading && (!IsArchive || !failed));
            InstallCommand = ReactiveCommand.CreateFromTask(() => installation = InstallCoreAsync(), editable.CombineLatest(
                this.WhenAnyValue(item => item.IsIncomplete, item => item.AllowIncomplete,
                    (incomplete, allowed) => !incomplete || allowed), (ready, install) => ready && install));
            CancelCommand = ReactiveCommand.Create(() =>
            {
                IsCancelling = true;
                IsProgressIndeterminate = true;
                Message = L.S("SingerSetup.RollingBack");
                installCancellation?.Cancel();
            }, this.WhenAnyValue(item => item.IsBusy, item => item.IsCancelling, (busy, canceling) => busy && !canceling));
            ExitCommand = ReactiveCommand.CreateFromTask(LeaveAsync);
            this.WhenAnyValue(item => item.IsFinished, item => item.IsBusy,
                item => item.IsPreviewLoading, item => item.HasPreviewError).Subscribe(_ =>
            {
                foreach (string name in viewProperties) this.RaisePropertyChanged(name);
            }).DisposeWith(subscriptions);
            this.WhenAnyValue(item => item.SingerTypeIndex, item => item.ArchiveEncodingIndex,
                    item => item.TextEncodingIndex, item => item.CharacterEncodingIndex)
                .Skip(1).Subscribe(_ =>
                {
                    if (initialized && IsArchive && !IsBusy && !IsClosing && !IsFinished) StartPreview();
                }).DisposeWith(subscriptions);
        }

        /// <summary>直接进入页面，在后台读取编码声明并生成有限预览。</summary>
        public override void OnNavigatedTo()
        {
            if (initialized) return;
            initialized = true;
            StartPreview();
        }

        private void StartPreview()
        {
            previewOperations.RemoveAll(task => task.IsCompleted);
            previewOperations.Add(RefreshPreviewAsync());
        }

        /// <summary>归档打开和文本读取均在后台串行运行；旧任务不覆盖较新的编码选择。</summary>
        private async Task RefreshPreviewAsync()
        {
            previewCancellation?.Cancel();
            CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            previewCancellation = cancellation;
            CancellationToken token = cancellation.Token;
            long version = ++previewVersion;
            Encoding? archiveEncoding = ArchiveEncodingIndex > 0 ? encodings[ArchiveEncodingIndex - 1] : null;
            Encoding? textEncoding = TextEncodingIndex > 0 ? encodings[TextEncodingIndex - 1] : null;
            Encoding? characterEncoding = CharacterEncodingIndex > 0 ? encodings[CharacterEncodingIndex - 1] : null;
            string? type = SingerTypeIndex > 0 ? Types[SingerTypeIndex - 1] : null;
            IsPreviewLoading = true;
            analysis = null;
            AllowIncomplete = IsIncomplete = false;
            SettingsSummary = CheckResult = Warning = "";
            TextItems = [];
            HasPreviewError = false;
            Error = "";
            Message = L.S(!IsArchive ? "SingerSetup.ReadingMetadata" : "SingerSetup.Checking");
            try
            {
                await previewGate.WaitAsync(token);
                PreviewResult result;
                try { result = await Task.Run(() => ReadPreview(archiveEncoding, textEncoding, characterEncoding, type, token), token); }
                finally { previewGate.Release(); }
                if (version != previewVersion || IsClosing) return;
                analysis = result.Analysis;
                PackageName = result.Package?.Name ?? "";
                PackageVersion = result.Package?.Version ?? "";
                HasPreviewError = !IsArchive && result.Package == null;
                if (analysis != null) ShowAnalysis(analysis);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (version != previewVersion || IsClosing) return;
                Error = IsArchive ? exception.Message : "";
                PackageName = "";
                PackageVersion = "";
                HasPreviewError = true;
            }
            finally
            {
                if (version == previewVersion)
                {
                    IsPreviewLoading = false;
                    Message = "";
                }
                if (ReferenceEquals(previewCancellation, cancellation)) previewCancellation = null;
                cancellation.Dispose();
            }
        }

        /// <summary>预检中只处理小型文本和目录，完整解压留到确认后进行。</summary>
        private PreviewResult ReadPreview(Encoding? archiveEncoding, Encoding? textEncoding, Encoding? characterEncoding,
            string? type, CancellationToken token)
        {
            if (!IsArchive) return new(null, VogenPackage.ReadMetadata(ArchiveFilePath, token));
            return new(VoicebankInstaller.Analyze(ArchiveFilePath, archiveEncoding, textEncoding, type, token, characterEncoding), null);
        }

        private static string Label(Encoding encoding) => encoding.CodePage switch
        {
            932 => "Shift-JIS",
            936 => "GBK / GB2312",
            949 => "CP949",
            950 => "Big5",
            _ => encoding.WebName.ToUpperInvariant(),
        };

        /// <summary>列出文件名、歌手信息和 OTO 的实际编码及可用样本数量。</summary>
        private void ShowAnalysis(VoicebankAnalysis result)
        {
            string content = $"OTO {Label(result.TextEncoding)}";
            if (result.TextEncoding.CodePage != result.CharacterEncoding.CodePage)
                content += $" · character.txt {Label(result.CharacterEncoding)}";
            SettingsSummary = result.BankCount == 1
                ? $"{result.SingerType.ToUpperInvariant()} · {Label(result.ArchiveEncoding)} → {content}"
                : string.Format(L.S("SingerSetup.MultipleBanks"), result.BankCount, Label(result.ArchiveEncoding));
            CheckResult = result.NeedsOto || result.OtoFiles > 0
                ? string.Format(L.S("SingerSetup.OtoSummary"), result.OtoFiles, result.ValidOtos, result.FoundAudio, result.ReferencedAudio)
                : L.S("SingerSetup.NoOtoRequired");
            IsIncomplete = !result.CanInstall;
            Warning = IsIncomplete ? L.S("SingerSetup.NoAudio")
                : result.InvalidOtos > 0 || result.ReferencedAudio != result.FoundAudio
                    ? string.Format(L.S("SingerSetup.Partial"), result.InvalidOtos, result.ReferencedAudio - result.FoundAudio) : "";
            TextItems = [.. result.Issues, .. result.Preview, .. result.AudioPaths];
        }

        /// <summary>安装取消后等待回滚完成，任何失败均进入结果页；取消失败同时弹窗。</summary>
        private async Task InstallCoreAsync()
        {
            if (IsBusy || IsClosing || IsFinished || IsPreviewLoading ||
                IsArchive && (HasPreviewError || analysis == null || !analysis.CanInstall && !AllowIncomplete)) return;
            IsBusy = true;
            Error = "";
            Message = L.S("SingerSetup.Installing");
            installCancellation = new();
            IProgress<(double Percent, string Message)> progress = new Progress<(double Percent, string Message)>(item =>
            {
                if (!IsBusy || IsSessionClosed) return;
                IsProgressIndeterminate = item.Percent < 0;
                ProgressPercent = Math.Clamp(item.Percent, 0, 100);
                Message = item.Message;
            });
            try
            {
                await BuiltinSingerInstallers.InstallAsync(installer, ArchiveFilePath, analysis, AllowIncomplete, progress, installCancellation.Token);
                // 到这里发布已经提交。目录重扫失败不能误报为安装已回滚。
                try { await SingerDiscoveryService.Instance.RefreshAsync(); }
                catch (Exception refreshError)
                {
                    Serilog.Log.Warning(refreshError, "Singer rescan failed after installation");
                    Error = L.S("SingerSetup.RefreshNeeded");
                }
                Message = L.S("SingerSetup.InstallComplete");
            }
            catch (OperationCanceledException) when (installCancellation.IsCancellationRequested)
            {
                IsCancelled = true;
                Message = L.S("SingerSetup.Cancelled");
            }
            catch (Exception exception)
            {
                HasFailed = true;
                Error = exception.Message;
                Message = L.S("SingerSetup.Failed");
                ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
            }
            finally
            {
                IsFinished = true;
                IsBusy = false;
                installCancellation.Dispose();
                installCancellation = null;
                TextItems = [];
            }
        }

        /// <summary>所有返回入口在安装和回滚阶段均提示用户先取消，不自动离开。</summary>
        public bool TryLeave()
        {
            if (!IsBusy) return true;
            ToastService.Enqueue(L.S("SingerSetup.InstallInProgress"));
            return false;
        }

        public bool IsSessionClosed { get; private set; }
        public Task CloseSessionAsync() => closing ??= CloseCoreAsync();
        private async Task CloseCoreAsync()
        {
            IsClosing = true;
            lifetime.Cancel();
            await Task.WhenAll(previewOperations);
            await installation;
            IsSessionClosed = true;
        }

        private async Task LeaveAsync()
        {
            if (!TryLeave()) return;
            await CloseSessionAsync();
            Navigator.NavigateBack(this);
        }

        public override void OnBackRequested() => _ = LeaveAsync();

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            subscriptions.Dispose();
            InstallCommand.Dispose();
            CancelCommand.Dispose();
            ExitCommand.Dispose();
        }
    }
}
