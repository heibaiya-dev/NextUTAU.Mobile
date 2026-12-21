using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>UI-thread projection of a runtime. Sending is not itself a transcript event.</summary>
    public sealed partial class AssistantChatViewModel : ViewModelBase, IDisposable {
        readonly AgentLoopRuntime runtime;
        readonly AssistantToolGroupViewModel[] toolCatalog;
        readonly ConcurrentQueue<AgentLoopEvent> events = new();
        readonly Dictionary<string, AssistantMessageViewModel> pendingCalls = new(StringComparer.Ordinal);
        int scheduled;
        volatile bool disposed;
        AssistantMessageViewModel? output, reasoning, tools;
        AgentModelConfiguration? model;
        AgentContextStats stats;
        AgentExecutionMode mode = AgentExecutionMode.Agent;
        string contextLine = "未打开工程", input = "", status = "", search = "", countText = "", effortError = "";
        bool running, showTools, showPlan = true, showHistory, effortOpen, modelListOpen;

        public AssistantChatViewModel() : this(new AgentLoopRuntime(SubAgentManager.Shared, AssistantToolRegistryPort.Shared)) { }
        public AssistantChatViewModel(AgentLoopRuntime runtime) {
            this.runtime = runtime;
            stats = runtime.ContextStats;
            running = runtime.IsRunning;
            SendCommand = ReactiveCommand.Create(Send);
            CancelCommand = ReactiveCommand.Create(Cancel);
            NewSessionCommand = ReactiveCommand.CreateFromTask(NewSessionAsync);
            ForkSessionCommand = ReactiveCommand.CreateFromTask(ForkSessionAsync);
            InitializeLocalActions();
            // 工具定义不随搜索词变化，复用命令与参数解析结果。
            toolCatalog = [.. AssistantToolRegistry.Specs.GroupBy(spec => spec.Category).OrderBy(group => group.Key)
                .Select(group => new AssistantToolGroupViewModel(CategoryTitle(group.Key),
                    [.. group.Select(spec => new AssistantToolItemViewModel(spec, DraftTool))]))];
            ApplyToolFilter();
            SyncModels();
            Messages.CollectionChanged += (_, _) => this.RaisePropertyChanged(nameof(IsEmpty));
            runtime.Event += OnRuntimeEvent;
            runtime.InteractiveQuestions = true;
        }
        public void Dispose() {
            if (disposed) return;
            disposed = true;
            runtime.InteractiveQuestions = false;
            runtime.Event -= OnRuntimeEvent;
            runtime.Dispose();
            events.Clear();
        }

        public Func<AssistantStep,CancellationToken,Task<bool>>? ConfirmAction { set => runtime.ConfirmAction = value; }
        AgentQuestionPrompt? pendingQuestion;
        public AgentQuestionPrompt? PendingQuestion { get => pendingQuestion; private set => this.RaiseAndSetIfChanged(ref pendingQuestion, value); }
        public event EventHandler? ContentChanged;
        public ObservableCollection<AssistantMessageViewModel> Messages { get; } = new();
        public ObservableCollection<AssistantToolGroupViewModel> ToolGroups { get; } = new();
        public ObservableCollection<AssistantSessionViewModel> Sessions { get; } = new();
        public ObservableCollection<AssistantModelChoiceViewModel> Models { get; } = new();
        public ObservableCollection<AssistantPlanItemViewModel> PlanItems { get; } = new();
        public ICommand SendCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand NewSessionCommand { get; }
        public ICommand ForkSessionCommand { get; }
        public string ContextLine { get => contextLine; private set => this.RaiseAndSetIfChanged(ref contextLine, value); }
        public string ContextUsage => stats.Display;
        public string ContextTooltip => stats.Estimated ? "本地估算；模型服务未报告用量。" : "最近一次请求的供应商实报 prompt tokens。";
        public string SessionId => runtime.SessionId;
        public string SessionTitle => runtime.Title;
        public bool IsEmpty => Messages.Count == 0;
        public string Input {
            get => input;
            set {
                if (input == (value ?? "")) return;
                this.RaiseAndSetIfChanged(ref input, value ?? "");
                OnInputChanged();
                NotifyComposer();
            }
        }
        public bool IsRunning {
            get => running;
            private set {
                if (running == value) return;
                this.RaiseAndSetIfChanged(ref running, value);
                if (value) IsEffortOpen = false;
                this.RaisePropertyChanged(nameof(IsIdle));
                this.RaisePropertyChanged(nameof(HasActivity));
                this.RaisePropertyChanged(nameof(CanChangeEffort));
                NotifyComposer();
            }
        }
        public bool IsIdle => !IsRunning;
        public bool HasInput => !string.IsNullOrWhiteSpace(Input) && !IsSlashQuery;
        public bool HasQueue => runtime.QueuedCount != 0;
        public bool CanQueue => IsRunning && HasInput;
        public string QueueText => runtime.QueuedCount == 0 ? "" : $"排队 {runtime.QueuedCount}";
        public string StatusText { get => status; private set { this.RaiseAndSetIfChanged(ref status, value); this.RaisePropertyChanged(nameof(HasActivity)); } }
        public bool HasActivity => IsRunning || HasQueue || StatusText.Length > 0;
        void NotifyComposer() { this.RaisePropertyChanged(nameof(HasInput)); this.RaisePropertyChanged(nameof(CanQueue)); }
        public bool NoSessions => Sessions.Count == 0;
        public bool ShowHistory {
            get => showHistory;
            set {
                if (showHistory == value) return;
                this.RaiseAndSetIfChanged(ref showHistory, value);
                if (value) { ShowTools = false; RefreshSessions(); }
                this.RaisePropertyChanged(nameof(IsTranscriptVisible));
            }
        }
        public bool HasPlan => PlanItems.Count != 0;
        public bool ShowPlan { get => showPlan; set => this.RaiseAndSetIfChanged(ref showPlan, value); }
        public string PlanSummary => $"执行计划 {PlanItems.Count(item => item.IsDone)}/{PlanItems.Count}";
        public bool ShowTools {
            get => showTools;
            set {
                if (showTools == value) return;
                this.RaiseAndSetIfChanged(ref showTools, value);
                if (value) ShowHistory = false;
                else if (IsSlashQuery) Input = "";
                this.RaisePropertyChanged(nameof(IsTranscriptVisible));
            }
        }
        public bool IsTranscriptVisible => !ShowHistory && !ShowTools;
        public string ToolSearch { get => search; set { if (search == value) return; this.RaiseAndSetIfChanged(ref search, value ?? ""); ApplyToolFilter(); } }
        public string ToolCountText { get => countText; private set => this.RaiseAndSetIfChanged(ref countText, value); }
        public string ModeLabel => mode.ToString();
        public bool IsPlanMode => mode == AgentExecutionMode.Plan;
        public bool IsAgentMode => mode == AgentExecutionMode.Agent;
        public bool IsAutoMode => mode == AgentExecutionMode.Auto;
        public double PlanProgress => PlanItems.Count(item => item.IsDone);
        public void SetMode(AgentExecutionMode next) {
            if (IsRunning || runtime.IsRunning || next == mode) return;
            runtime.SetMode(next);
            mode = next;
            this.RaisePropertyChanged(nameof(ModeLabel));
            this.RaisePropertyChanged(nameof(IsPlanMode));
            this.RaisePropertyChanged(nameof(IsAgentMode));
            this.RaisePropertyChanged(nameof(IsAutoMode));
        }
        public void UpdateContext(AssistantContext context) {
            if (noteAttachment != null && !ReferenceEquals(noteAttachment.Project, context?.Project)) ClearNoteAttachment();
            AssistantToolRegistry.Context = context ?? AssistantContext.Empty;
            runtime.UpdateContext(context ?? AssistantContext.Empty);
            ContextLine = context?.Project == null ? "未打开工程" : context.Project.name
                + (context.Part == null ? "" : $" · 轨道 {context.Part.trackNo + 1}")
                + (context.SelectedNotes.Count == 0 ? "" : $" · 已选 {context.SelectedNotes.Count} 个音符");
        }

        // The UI reads the current session model snapshot.
        public AgentModelConfiguration? CurrentModel => model;
        public string CurrentModelId => model?.Id ?? "";
        public string ModelShortStatus => model == null ? "添加模型"
            : Models.Any(entry => entry.Id != model.Id && entry.Name == model.Name && entry.ChannelId != model.ChannelId) ? $"{model.Provider} / {model.Name}" : model.Name;
        public bool IsModelConfigured => model?.IsValid == true;
        /// <summary>已有可用渠道时仍让用户自行切换，只有无可用模型时才显示首次接入提示。</summary>
        public bool NeedsModelSetup => !IsModelConfigured && !Models.Any(item => item.IsEnabled);
        public bool HasYegouAccount => YegouApi.IsConnected;
        public event Action? ModelSetupRequested;
        public string ModelStatus => model == null ? "请先添加并启用一个模型。" : model.IsValid ? $"{model.Provider} · {model.Name} · {EffortLabel}" : model.ValidationError;
        public IReadOnlyList<string> CurrentEfforts => model?.ReasoningEfforts ?? Array.Empty<string>();
        public int EffortMaximum => CurrentEfforts.Count;
        public bool HasEfforts => EffortMaximum != 0;
        public int EffortIndex {
            get {
                for (int i = 0; i < CurrentEfforts.Count; i++) if (CurrentEfforts[i] == runtime.SessionEffort) return i + 1;
                return 0;
            }
        }
        string LabelAt(int index) => AgentModelCatalog.EffortLabel(index > 0 && index <= CurrentEfforts.Count ? CurrentEfforts[index - 1] : null);
        public string EffortLabel => LabelAt(EffortIndex);
        public bool CanChangeEffort => IsModelConfigured && HasEfforts && IsIdle;
        public string EffortError { get => effortError; private set { this.RaiseAndSetIfChanged(ref effortError, value); this.RaisePropertyChanged(nameof(HasEffortError)); } }
        public bool HasEffortError => EffortError.Length != 0;
        public bool IsEffortOpen {
            get => effortOpen;
            set {
                this.RaiseAndSetIfChanged(ref effortOpen, value);
                if (!value) IsModelListOpen = false;
                EffortError = "";
            }
        }
        public bool IsModelListOpen { get => modelListOpen; set => this.RaiseAndSetIfChanged(ref modelListOpen, value); }
        public bool CommitEffort(int index) {
            if (!CanChangeEffort || !IsEffortOpen || runtime.IsRunning || index < 0 || index > EffortMaximum) return false;
            EffortError = "";
            try {
                if (index != EffortIndex) EffortError = runtime.SetEffort(index == 0 ? null : CurrentEfforts[index - 1]);
            } catch (Exception ex) { EffortError = ex.Message; }
            SyncModels();
            return !HasEffortError;
        }
        public bool SelectModel(string id) {
            if (IsRunning || runtime.IsRunning || !Models.Any(item => item.Id == id && item.IsEnabled)) return false;
            try { runtime.SetModel(id); SyncModels(); return true; }
            catch (Exception ex) { EffortError = ex.Message; return false; }
        }
        public void RefreshModelStatus() { runtime.RefreshModels(); SyncModels(); }
        void SyncModels() {
            model = runtime.CurrentModel;
            Models.Clear();
            foreach (var entry in AgentModelCatalog.Models) Models.Add(new AssistantModelChoiceViewModel(entry, entry.Id == CurrentModelId));
            foreach (var name in new[] { nameof(CurrentModel), nameof(CurrentModelId), nameof(ModelShortStatus), nameof(ModelStatus), nameof(IsModelConfigured),
                    nameof(NeedsModelSetup), nameof(HasYegouAccount), nameof(CurrentEfforts), nameof(EffortIndex), nameof(EffortMaximum), nameof(EffortLabel), nameof(HasEfforts), nameof(CanChangeEffort) }) this.RaisePropertyChanged(name);
            SyncUsage();
        }
        void SyncUsage() { stats = runtime.ContextStats; this.RaisePropertyChanged(nameof(ContextUsage)); this.RaisePropertyChanged(nameof(ContextTooltip)); }

        public void Send() {
            string instruction = Input.Trim();
            if (disposed || !HasInput) return;
            if (!IsRunning && ModelSetupRequested != null && runtime.CurrentModel?.IsValid != true) {
                SyncModels();
                if (NeedsModelSetup) {
                    // 注册或授权与发送分开，草稿及附加的选区保留到用户再次点击发送。
                    ModelSetupRequested.Invoke();
                    return;
                }
            }
            RefreshContext?.Invoke();
            // Invalid configuration is handled by the same Failed event as a provider failure.
            // Keep that draft so the user can fix their settings and retry it.
            try {
                var attachment = noteAttachment;
                if (attachment is { Part: { } part, Project: { } project }) {
                    if (!ReferenceEquals(project, OpenUtau.Core.DocManager.Inst.Project) || !project.parts.Contains(part)
                            || attachment.SelectedNotes.Any(note => !part.notes.Contains(note))) {
                        ClearNoteAttachment();
                        AddLocalError("引用的音符已变化，请重新框选并添加到对话。");
                        return;
                    }
                    instruction += $"\n\n[用户附加的选区：第 {part.trackNo + 1} 轨，声乐片段索引 {project.parts.IndexOf(part)}，共 {attachment.SelectedNotes.Count} 个音符。工具以此选区为当前目标。]";
                }
                runtime.Send(instruction, attachment);
                if (IsModelConfigured) { Input = ""; ClearNoteAttachment(); }
            }
            catch (Exception ex) { AddLocalError(ex.Message); }
        }
        public void Cancel() { runtime.Cancel(); }
        public Task NewSessionAsync() => ChangeSession(() => runtime.NewSessionAsync());
        public Task ForkSessionAsync() => ChangeSession(() => runtime.ForkSessionAsync());
        public Task LoadSessionAsync(string id) => ChangeSession(() => runtime.LoadSessionAsync(id));
        async Task ChangeSession(Func<Task> change) {
            if (IsRunning || runtime.IsRunning) { StatusText = "请先停止当前回合再切换会话。"; return; }
            try { await change(); } catch (Exception ex) { AddLocalError(ex.Message); }
        }
        public void OpenHistory() => ShowHistory = !ShowHistory;
        void RefreshSessions() {
            try {
                Sessions.Clear();
                foreach (var session in runtime.Sessions) Sessions.Add(new AssistantSessionViewModel(session, this));
                this.RaisePropertyChanged(nameof(NoSessions));
            } catch (Exception ex) { AddLocalError(ex.Message); }
        }
        public void DeleteSession(string id) {
            try { runtime.DeleteSession(id); RefreshSessions(); } catch (Exception ex) { AddLocalError(ex.Message); }
        }
        void AddLocalError(string message) { Messages.Add(AssistantMessageViewModel.Error(message)); NotifyContent(); }

        // Always marshal, even when the sender is already on the UI thread. A UI-thread event
        // must not overtake an earlier event from the worker. Batch render notifications per drain.
        void OnRuntimeEvent(AgentLoopEvent value) {
            if (disposed) return;
            events.Enqueue(value);
            ScheduleDrain();
        }
        void ScheduleDrain() {
            if (Interlocked.Exchange(ref scheduled, 1) == 0) Dispatcher.UIThread.Post(DrainEvents);
        }
        void DrainEvents() {
            if (disposed) return;
            bool changed = false, queueChanged = false;
            for (int i = 0; i < 256 && events.TryDequeue(out var e); i++) {
                switch (e.Kind) {
                    case AgentLoopEventKind.SessionReset: RestoreTranscript(); changed = true; break;
                    case AgentLoopEventKind.QueueChanged: queueChanged = true; break;
                    case AgentLoopEventKind.QuestionClosed:
                        if (ReferenceEquals(PendingQuestion, e.Question)) {
                            PendingQuestion = null;
                            StatusText = "正在继续…";
                            changed |= Project(new(AgentLoopEventKind.Question, e.Question?.Summary ?? ""));
                        }
                        break;
                    case AgentLoopEventKind.SessionChanged: SyncModels(); break;
                    case AgentLoopEventKind.PlanChanged: SyncPlan(); break;
                    case AgentLoopEventKind.Usage: SyncUsage(); break;
                    case AgentLoopEventKind.Status:
                    case AgentLoopEventKind.CompactionStarted: StatusText = e.Text; IsRunning = runtime.IsRunning; break;
                    default:
                        changed |= Project(e);
                        if (e.Kind == AgentLoopEventKind.UserMessage) { IsRunning = true; StatusText = "正在准备上下文…"; }
                        if (e.Kind == AgentLoopEventKind.ToolStarted)
                            StatusText = "正在执行 " + (AssistantToolRegistry.TryGet(e.Text, out var tool) ? tool.Spec.Title : e.Text);
                        if (e.Kind == AgentLoopEventKind.Question) {
                            StatusText = "等待你的回答";
                            PendingQuestion = e.Question;
                        }
                        if (e.Kind is AgentLoopEventKind.Finished or AgentLoopEventKind.Failed or AgentLoopEventKind.Cancelled) {
                            PendingQuestion = null;
                            IsRunning = runtime.IsRunning;
                            StatusText = "";
                            if (ShowHistory) RefreshSessions();
                        }
                        break;
                }
            }
            if (queueChanged) SyncQueue();
            this.RaisePropertyChanged(nameof(SessionTitle));
            if (changed) NotifyContent();
            Interlocked.Exchange(ref scheduled, 0);
            if (!events.IsEmpty) ScheduleDrain();
        }
        AssistantMessageViewModel Add(AssistantMessageViewModel message) { Messages.Add(message); return message; }
        bool Project(AgentLoopEvent e) {
            switch (e.Kind) {
                case AgentLoopEventKind.UserMessage:
                    EndTurn("未收到工具结果。"); Add(AssistantMessageViewModel.User(e.Text)); break;
                case AgentLoopEventKind.ReasoningDelta:
                    if (e.Text.Length == 0 || e.Number == -1) return false;
                    tools = null;
                    (reasoning ??= Add(AssistantMessageViewModel.Thinking())).AppendText(e.Text); break;
                case AgentLoopEventKind.TextDelta:
                    if (e.Text.Length == 0) return false;
                    reasoning = tools = null;
                    (output ??= Add(AssistantMessageViewModel.Assistant(""))).AppendText(e.Text); break;
                case AgentLoopEventKind.AssistantMessage:
                    if (e.Text.Length != 0) (output ?? Add(AssistantMessageViewModel.Assistant(""))).Complete(e.Text);
                    output = reasoning = tools = null; break;
                case AgentLoopEventKind.ToolStarted:
                    output = reasoning = null;
                    tools ??= Add(AssistantMessageViewModel.Assistant(""));
                    tools.AddToolStart(e.Id, e.Text); pendingCalls[e.Id] = tools; break;
                case AgentLoopEventKind.ToolResult:
                    var owner = pendingCalls.Remove(e.Id, out var card) ? card : tools ??= Add(AssistantMessageViewModel.Assistant(""));
                    owner.AddToolResult(e.Id, e.Text, e.Success, e.PitchPreview); break;
                case AgentLoopEventKind.Question:
                    if (e.Question != null) return false; // The live card displays the question until it is closed.
                    output = reasoning = tools = null; Add(AssistantMessageViewModel.Assistant(e.Text)); break;
                case AgentLoopEventKind.CompactionFinished:
                    output = reasoning = tools = null; Add(AssistantMessageViewModel.Notice(e.Text)); break;
                case AgentLoopEventKind.Failed:
                    EndTurn("未收到工具结果。"); Add(AssistantMessageViewModel.Error(e.Text, e.Diagnostic)); break;
                case AgentLoopEventKind.Cancelled:
                    EndTurn("已停止，未收到工具结果。"); Add(AssistantMessageViewModel.Notice(e.Text)); break;
                case AgentLoopEventKind.Finished:
                    EndTurn("未收到工具结果。"); break;
                default: return false;
            }
            return true;
        }
        void EndTurn(string missingResult) {
            foreach (var pair in pendingCalls) pair.Value.AddToolResult(pair.Key, missingResult, false);
            pendingCalls.Clear(); output = reasoning = tools = null;
        }
        void RestoreTranscript() {
            PendingQuestion = null;
            pendingCalls.Clear(); output = reasoning = tools = null; Messages.Clear();
            foreach (var item in runtime.Transcript) {
                var kind = item.Role switch {
                    "user" => AgentLoopEventKind.UserMessage, "assistant" => AgentLoopEventKind.AssistantMessage,
                    "reasoning" => AgentLoopEventKind.ReasoningDelta, "tool_start" => AgentLoopEventKind.ToolStarted,
                    "tool_result" => AgentLoopEventKind.ToolResult, "question" => AgentLoopEventKind.Question,
                    "error" => AgentLoopEventKind.Failed, "cancelled" => AgentLoopEventKind.Cancelled,
                    _ => AgentLoopEventKind.CompactionFinished, // notice, compaction, and older display-only records
                };
                Project(new AgentLoopEvent(kind, item.Text, item.CallId ?? item.Id, Success: item.Success) { PitchPreview = item.PitchPreview });
            }
            EndTurn("此会话没有记录工具结果。");
            IsRunning = false; Input = ""; ClearNoteAttachment(); StatusText = ""; IsEffortOpen = false; ShowHistory = false; ShowTools = false; ShowQueue = false;
            this.RaisePropertyChanged(nameof(SessionId));
            SyncModels(); SyncPlan();
        }
        void SyncPlan() {
            PlanItems.Clear();
            foreach (var item in runtime.Plan.Items) PlanItems.Add(new AssistantPlanItemViewModel(item));
            this.RaisePropertyChanged(nameof(HasPlan)); this.RaisePropertyChanged(nameof(PlanSummary)); this.RaisePropertyChanged(nameof(PlanProgress));
        }
        void NotifyContent() => ContentChanged?.Invoke(this, EventArgs.Empty);
        void ApplyToolFilter() {
            string query = ToolSearch.Trim(); ToolGroups.Clear(); int matched = 0;
            VisibleLocalActions.Clear();
            foreach (var action in localActions.Where(action => Matches(query, action.Title, action.Description, action.Name)))
                VisibleLocalActions.Add(action);
            this.RaisePropertyChanged(nameof(HasLocalActions));
            this.RaisePropertyChanged(nameof(ShowTranscribeAction));
            this.RaisePropertyChanged(nameof(ShowModelAction));
            foreach (var group in toolCatalog) {
                if (query.Length == 0) {
                    ToolGroups.Add(group);
                    continue;
                }
                AssistantToolItemViewModel[] items = [.. group.Items.Where(item => item.MatchesSearch(query))];
                if (items.Length == 0) continue;
                matched += items.Length;
                ToolGroups.Add(group with { Items = items });
            }
            int total = (query.Length == 0 ? AssistantToolRegistry.Specs.Count : matched) + VisibleLocalActions.Count + OtherActions;
            ToolCountText = query.Length == 0 ? $"{total} 项操作" : $"匹配 {total} 项";
            this.RaisePropertyChanged(nameof(NoToolResults));
        }
        static string CategoryTitle(AssistantToolCategory category) => category switch {
            AssistantToolCategory.Edit => "音符编辑", AssistantToolCategory.Tuning => "调教 / 声学参数", AssistantToolCategory.Mix => "混音 / 轨道电平",
            AssistantToolCategory.Track => "轨道管理", AssistantToolCategory.Project => "工程设置", AssistantToolCategory.Transcribe => "扒谱", _ => "其他",
        };
    }

    public sealed record AssistantToolGroupViewModel(string Title, IReadOnlyList<AssistantToolItemViewModel> Items);
    public sealed class AssistantToolItemViewModel {
        readonly string searchText;
        public AssistantToolItemViewModel(AssistantToolSpec spec, Action<AssistantToolItemViewModel> run) {
            Name = spec.Name;
            Title = spec.Title;
            Description = Name switch {
                "inspect_pitch_curve" => "只读查看音高线的范围、峰值和采样点。",
                "draw_pitch_curve" => "用控制点画出下探、回弹或上扬的音高线。",
                "apply_pitch_formula" => "用公式放大音高线或叠加尾颤，例如 p * 1.4。",
                "generate_smart_pitch" => "自动生成轻柔、自然或有力的音高线，保留已有手绘线。",
                "generate_smart_tension" => "按乐句生成张力曲线，调整起音、延音和收尾。",
                "retake_performance" => "重录音高、音色、时值、发音，或一次处理全部维度。",
                _ => spec.Description,
            };
            searchText = $"{Name}\n{Title}\n{Description}\n{spec.Description}";
            try {
                using var schema = JsonDocument.Parse(spec.ParametersSchemaJson);
                HasParameters = schema.RootElement.TryGetProperty("properties", out var properties)
                    && properties.ValueKind == JsonValueKind.Object && properties.EnumerateObject().Any();
            } catch (JsonException) { HasParameters = false; }
            RunCommand = ReactiveCommand.Create(() => run(this));
        }
        public string Name { get; } public string Title { get; } public string Description { get; }
        public bool HasParameters { get; }
        internal bool MatchesSearch(string query) => searchText.Contains(query, StringComparison.OrdinalIgnoreCase);
        public ICommand RunCommand { get; }
    }
    public sealed class AssistantPlanItemViewModel(AgentPlanItem item) {
        public string Title => item.Title; public string Glyph => item.Glyph; public string Error => item.Error ?? "";
        public bool IsDone => item.Status is "completed" or "skipped"; public bool IsFailed => item.Status == "failed";
    }
    public sealed class AssistantModelChoiceViewModel(AgentModelConfiguration model, bool selected) {
        public string Id => model.Id; public string Name => model.Name; public string Provider => model.Provider;
        public string ChannelId => string.IsNullOrEmpty(model.ChannelId) ? model.Provider : model.ChannelId;
        public bool IsSelected => selected; public bool IsEnabled => model.IsValid;
    }
    public sealed class AssistantSessionViewModel {
        public AssistantSessionViewModel(AgentSessionSummary session, AssistantChatViewModel owner) {
            Id = session.Id; Title = session.Title; Preview = session.Preview;
            OpenCommand = ReactiveCommand.CreateFromTask(() => owner.LoadSessionAsync(Id)); DeleteCommand = ReactiveCommand.Create(() => owner.DeleteSession(Id));
        }
        public string Id { get; } public string Title { get; } public string Preview { get; }
        public ICommand OpenCommand { get; } public ICommand DeleteCommand { get; }
    }
}
