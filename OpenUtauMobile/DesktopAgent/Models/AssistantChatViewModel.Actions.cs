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
        public bool ShowTranscribeAction => Matches(ToolSearch.Trim(), "打开音频扒谱", "transcribe");
        public bool ShowModelAction => Matches(ToolSearch.Trim(), "下载与管理本地模型资源", "models");
        int OtherActions => (ShowTranscribeAction ? 1 : 0) + (ShowModelAction ? 1 : 0);
        public bool HasLocalActions => VisibleLocalActions.Count > 0 || OtherActions > 0;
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

        // 示例先进入草稿，点击工具不会发请求，也不会直接覆盖曲线。
        void DraftTool(AssistantToolItemViewModel item) {
            // 追加到用户已有的要求时，不用示例数字覆盖他们的参数。
            if (!string.IsNullOrWhiteSpace(Input) && !IsSlashQuery) {
                PrepareDraft($"请使用 {item.Name}（{item.Title}）处理以上要求。");
                return;
            }
            PrepareDraft(PromptFor(item));
        }

        static string PromptFor(AssistantToolItemViewModel item) => item.Name switch {
            "inspect_pitch_curve" => "用 inspect_pitch_curve 检查选区，告诉我音高线的起伏范围和哪些音符已有曲线。不要修改工程。",
            "generate_smart_pitch" => "用 generate_smart_pitch 给选区生成有力的音高线，保留已有手绘曲线。",
            "generate_smart_tension" => "用 generate_smart_tension 给选区生成自然的张力曲线，保留已有手绘曲线。",
            "retake_performance" => "用 retake_performance 预览选区的全部重录，告诉我哪些维度可用，先不要写入。",
            "draw_pitch_curve" => "用 draw_pitch_curve 重画选区内每个音符的音高线。起音下探 45 音分，前 1/4 处回弹到 +8 音分，中段回到 0，收尾下滑 20 音分。平滑连接。",
            "apply_pitch_formula" => "用 apply_pitch_formula 把选区里已有的音高线放大到 1.4 倍，公式为 p * 1.4。只改选区，并检查写入后的音分范围。",
            _ => item.HasParameters
                ? $"请使用 {item.Name}（{item.Title}）。按我的要求填写参数；必要参数不明时先问我，不要猜测。"
                : $"请使用 {item.Name}（{item.Title}）并报告结果。",
        };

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
