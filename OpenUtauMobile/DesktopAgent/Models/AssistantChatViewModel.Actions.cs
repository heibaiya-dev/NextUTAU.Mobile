using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using OpenUtau.Core.Assistant;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    public sealed partial class AssistantChatViewModel {
        readonly List<AssistantLocalActionViewModel> localActions = new();
        public ObservableCollection<AssistantLocalActionViewModel> VisibleLocalActions { get; } = new();
        public bool HasLocalActions => VisibleLocalActions.Count > 0;
        public bool NoToolResults => !HasLocalActions && ToolGroups.Count == 0;
        public Action? RefreshContext { get; set; }
        public event Action? DraftPrepared;
        bool IsSlashQuery => Input.StartsWith('/') && Input.IndexOfAny(new[] { '\r', '\n' }) < 0;
        bool slashSearch, showQueue;
        public ObservableCollection<AssistantQueuedInputViewModel> QueuedInputs { get; } = new();
        public bool ShowQueue { get => showQueue; set => this.RaiseAndSetIfChanged(ref showQueue, value); }

        void SyncQueue() {
            IsRunning = runtime.IsRunning;
            var queue = runtime.QueuedInputs;
            if (!queue.Select(item => item.Id).SequenceEqual(QueuedInputs.Select(item => item.Id))) {
                QueuedInputs.Clear();
                foreach (var item in queue) {
                    QueuedInputs.Add(new(item.Id, item.Text, ReactiveCommand.Create(() => { runtime.RemoveQueuedInput(item.Id); })));
                }
            }
            if (queue.Count == 0) ShowQueue = false;
            this.RaisePropertyChanged(nameof(QueueText));
            this.RaisePropertyChanged(nameof(HasQueue));
            this.RaisePropertyChanged(nameof(HasActivity));
        }

        void OnInputChanged() {
            if (IsSlashQuery) {
                slashSearch = true;
                ToolSearch = Input[1..].TrimStart();
                ShowTools = true;
            } else if (slashSearch) {
                slashSearch = false;
                ShowTools = false;
                ToolSearch = "";
            }
        }

        static bool Matches(string query, params string[] labels) => query.Length == 0
            || labels.Any(label => label.Contains(query, StringComparison.OrdinalIgnoreCase));

        AssistantContext? noteAttachment;
        public bool HasNoteAttachment => noteAttachment != null;
        public string NoteAttachmentLabel => noteAttachment is { } attached
            ? $"{attached.Part?.name} · {attached.SelectedNotes.Count} 个音符" : "";
        public void AttachNotes(AssistantContext target) {
            if (target.Part == null || target.SelectedNotes.Count == 0) return;
            noteAttachment = target;
            if (IsSlashQuery) Input = "";
            ShowTools = ShowHistory = false;
            NotifyAttachment();
            DraftPrepared?.Invoke();
        }
        public void ClearNoteAttachment() {
            if (noteAttachment == null) return;
            noteAttachment = null;
            NotifyAttachment();
        }
        void NotifyAttachment() {
            this.RaisePropertyChanged(nameof(HasNoteAttachment));
            this.RaisePropertyChanged(nameof(NoteAttachmentLabel));
        }

        public void PrepareDraft(string text) {
            Input = string.IsNullOrWhiteSpace(Input) || IsSlashQuery ? text : Input.TrimEnd() + "\n" + text;
            ShowTools = false;
            DraftPrepared?.Invoke();
        }

        void DraftTool(AssistantToolItemViewModel item) => PrepareDraft(item.HasParameters
            ? $"请使用 {item.Name}（{item.Title}）。按我的要求填写参数；必要参数不明时先问我，不要猜测。"
            : $"请使用 {item.Name}（{item.Title}）并报告结果。");

        void InitializeLocalActions() {
            void Add(string name, string title, string description, string args = "{}", bool writes = false) =>
                localActions.Add(new(name, title, description, ReactiveCommand.Create(() => RunLocal(name, args, writes))));
            Add("get_project_info", "工程概况", "查看 BPM、拍号、轨道与片段");
            Add("inspect_selection", "查看选区", "列出选中的音符、歌词与时值");
            Add("quantize_selection", "对齐到十六分音符", "仅量化选区起点，保留时值", """{"denominator":16}""", writes: true);
            Add("quantize_selection", "对齐到三十二分音符", "以更细的网格量化选区", """{"denominator":32}""", writes: true);
            Add("legato_selection", "填平音符间隙", "延长选中的音符，填补一拍以内的间隙", writes: true);
        }

        void RunLocal(string name, string args, bool writes) {
            if (disposed) return;
            if (writes && (IsRunning || runtime.IsRunning)) {
                AddLocalError("当前会话正在运行。请等任务结束后再修改工程。");
                ShowTools = false;
                return;
            }
            RefreshContext?.Invoke();
            var result = AssistantToolRegistry.InvokeJson(name, args);
            Messages.Add(result.Ok ? AssistantMessageViewModel.Notice(result.Summary, result.Detail)
                : AssistantMessageViewModel.Error(result.Summary, result.Detail));
            ShowTools = false;
            NotifyContent();
        }
    }

    public sealed record AssistantQueuedInputViewModel(Guid Id, string Text, ICommand RemoveCommand);

    public sealed record AssistantLocalActionViewModel(string Name, string Title, string Description, ICommand RunCommand);
}
