using System.Collections.ObjectModel;
using System.Linq;
using OpenUtau.Core.Editing;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    public enum AssistantMessageKind { User, Assistant, Thinking, Notice, Error }

    public sealed class AssistantMessageViewModel : ViewModelBase {
        string text;
        bool isExpanded;
        AssistantMessageViewModel(AssistantMessageKind kind, string text) { Kind = kind; this.text = text; }
        public static AssistantMessageViewModel User(string text) => new(AssistantMessageKind.User, text);
        public static AssistantMessageViewModel Assistant(string text) => new(AssistantMessageKind.Assistant, text);
        public static AssistantMessageViewModel Thinking() => new(AssistantMessageKind.Thinking, "");
        public static AssistantMessageViewModel Notice(string text, string? diagnostic = null) => new(AssistantMessageKind.Notice, text) { Diagnostic = diagnostic };
        public static AssistantMessageViewModel Error(string text, string? diagnostic = null) => new(AssistantMessageKind.Error, text) { Diagnostic = diagnostic };
        public string? Diagnostic { get; private init; }
        public bool HasErrorDetail => IsError && HasDiagnostic;
        public bool HasResultDetail => !IsError && HasDiagnostic;
        public bool HasDiagnostic => !string.IsNullOrEmpty(Diagnostic);
        public AssistantMessageKind Kind { get; }
        public bool IsUser => Kind == AssistantMessageKind.User;
        public bool IsAssistant => Kind == AssistantMessageKind.Assistant;
        public bool IsThinking => Kind == AssistantMessageKind.Thinking;
        public bool IsError => Kind == AssistantMessageKind.Error;
        public bool IsNotice => IsError || Kind == AssistantMessageKind.Notice;
        public string Text { get => text; private set { this.RaiseAndSetIfChanged(ref text, value); this.RaisePropertyChanged(nameof(HasText)); } }
        public bool HasText => Text.Length != 0;
        public void AppendText(string delta) => Text += delta;
        public void Complete(string final) => Text = final;
        public bool IsExpanded { get => isExpanded; set => this.RaiseAndSetIfChanged(ref isExpanded, value); }
        public ObservableCollection<AssistantStepViewModel> Steps { get; } = new();
        public ObservableCollection<AssistantToolSummaryItem> ToolSummary { get; } = new();
        public bool HasSteps => Steps.Count != 0;
        public bool IsPending => Steps.Any(step => step.IsPending);
        public string StepCountText {
            get {
                int failed = Steps.Count(step => step.IsFailed);
                var groups = Steps.GroupBy(step => step.DisplayLabel)
                    .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ×{group.Count()}").ToArray();
                string calls = string.Join("、", groups.Take(2));
                if (groups.Length > 2) calls += $" 等 {Steps.Count} 次";
                return (IsPending ? "正在执行" : "工具调用") + (calls.Length == 0 ? "" : " · " + calls)
                    + (failed == 0 ? "" : $" · {failed} 失败");
            }
        }
        public void AddToolStart(string id, string name) {
            AddStep(new AssistantStepViewModel(id, name));
            NotifySteps();
        }
        public void AddToolResult(string id, string observation, bool ok, SmartPitchPreview? preview = null) {
            var step = Steps.LastOrDefault(item => item.Id == id && item.IsPending);
            if (step == null) AddStep(step = new AssistantStepViewModel(id, "工具结果"));
            step.Complete(observation, ok, preview);
            if (!ok) IsExpanded = true;
            NotifySteps();
        }
        void AddStep(AssistantStepViewModel step) {
            Steps.Add(step);
            var group = ToolSummary.FirstOrDefault(item => item.Key == step.Label);
            if (group == null) ToolSummary.Add(new AssistantToolSummaryItem(step.Label, step.DisplayLabel, ToolSummary.Count == 0));
            else group.Increment();
        }
        void NotifySteps() {
            this.RaisePropertyChanged(nameof(HasSteps));
            this.RaisePropertyChanged(nameof(IsPending));
            this.RaisePropertyChanged(nameof(StepCountText));
        }
    }

    public sealed class AssistantToolSummaryItem(string key, string title, bool first) : ViewModelBase {
        int count = 1;
        public string Key => key;
        public string Title => title;
        public string Separator => first ? "" : ",";
        public string CountSuffix => count > 1 ? $"×{count}" : "";
        public void Increment() { count++; this.RaisePropertyChanged(nameof(CountSuffix)); }
    }

    public sealed class AssistantStepViewModel : ViewModelBase {
        string summary = "正在执行…";
        bool showOutput;
        bool ok;
        bool pending = true;
        public AssistantStepViewModel(string id, string name) {
            Id = id;
            Label = name;
            DisplayLabel = OpenUtau.Core.Assistant.AssistantToolRegistry.Specs.FirstOrDefault(tool => tool.Name == name)?.Title ?? name;
        }
        public string Id { get; }
        public string Label { get; }
        public string DisplayLabel { get; }
        public string StatusLabel => IsPending ? "执行中" : !Ok ? "失败" : PitchPreview?.DryRun == true ? "预览"
            : Label == "inspect_pitch_curve" ? "只读" : "完成";
        public SmartPitchPreview? PitchPreview { get; private set; }
        public bool HasPitchPreview => PitchPreview is { Points.Count: > 1 };
        public string PitchCaption {
            get {
                if (PitchPreview is not { } p || !HasPitchPreview) return "";
                if (Label == "generate_smart_tension") return $"张力 TENC · 起始音符 {p.NoteIndex + 1} · 最大偏移 {p.PeakCents}";
                string scope = p.NoteIndex >= 0 ? $"第 {p.NoteIndex + 1} 个音符" : $"tick {p.Points[0].Tick}–{p.Points[^1].Tick}";
                return scope + (p.Excerpt ? "开头" : "") + $" · 峰值 {p.PeakCents} 音分" + (p.Seed is int seed ? $" · 种子 {seed}" : "");
            }
        }
        public string PreviewLine { get; private set; } = "正在执行…";
        public bool HasLongOutput { get; private set; }
        public bool OutputExpanded { get => showOutput; set => this.RaiseAndSetIfChanged(ref showOutput, value); }
        public string Summary { get => summary; private set => this.RaiseAndSetIfChanged(ref summary, value); }
        public bool Ok { get => ok; private set => this.RaiseAndSetIfChanged(ref ok, value); }
        public bool IsPending { get => pending; private set => this.RaiseAndSetIfChanged(ref pending, value); }
        public bool IsFailed => !IsPending && !Ok;
        public string Glyph => IsPending ? "⋯" : Ok ? "✓" : "×";
        public void Complete(string observation, bool success, SmartPitchPreview? preview = null) {
            string prefix = success ? "OK: " : "ERROR: ";
            Summary = observation.StartsWith(prefix, System.StringComparison.Ordinal) ? observation[prefix.Length..] : observation;
            int newline = Summary.IndexOf('\n');
            int length = newline >= 0 ? newline : Summary.Length;
            PreviewLine = length > 160 ? Summary[..157] + "…" : Summary[..length];
            HasLongOutput = newline >= 0 || length > 160;
            PitchPreview = success ? preview : null;
            Ok = success; IsPending = false;
            if (!success) OutputExpanded = true;
            foreach (string property in new[] { nameof(Glyph), nameof(IsFailed), nameof(StatusLabel), nameof(PreviewLine),
                    nameof(HasLongOutput), nameof(PitchPreview), nameof(HasPitchPreview), nameof(PitchCaption) })
                this.RaisePropertyChanged(property);
        }
    }
}
