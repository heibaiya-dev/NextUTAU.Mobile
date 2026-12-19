using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>The child-agent page observes existing tasks; it cannot create or mutate them.</summary>
    public sealed class AssistantAgentsViewModel : ViewModelBase {
        readonly SubAgentManager manager = SubAgentManager.Shared;
        readonly Dictionary<string, AssistantAgentViewModel> byId = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, byte> pending = new(StringComparer.Ordinal);
        volatile int generation;
        volatile bool attached;
        public ObservableCollection<AssistantAgentViewModel> Agents { get; } = new();
        public bool IsEmpty => Agents.Count == 0;
        public bool HasTasks => !IsEmpty;
        public int TaskCount => Agents.Count;
        void NotifyCount() {
            this.RaisePropertyChanged(nameof(IsEmpty));
            this.RaisePropertyChanged(nameof(HasTasks));
            this.RaisePropertyChanged(nameof(TaskCount));
        }
        string? sessionId;
        public void Attach(string id) {
            if (attached && sessionId == id) return;
            Detach();
            sessionId = id;
            attached = true;
            manager.TaskChanged += OnTaskChanged;
            foreach (var task in manager.Tasks) Upsert(task);
        }
        public void Detach() {
            if (!attached) return;
            attached = false; generation++;
            manager.TaskChanged -= OnTaskChanged;
            foreach (var agent in Agents) agent.Source.PropertyChanged -= OnTaskPropertyChanged;
            pending.Clear(); byId.Clear(); Agents.Clear(); NotifyCount();
        }
        void OnTaskChanged(object? sender, SubAgentTask task) => Schedule(task);
        void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) { if (sender is SubAgentTask task) Schedule(task); }
        void Schedule(SubAgentTask task) {
            int version = generation;
            if (!attached || task.SessionId != sessionId || !pending.TryAdd(task.Id, 0)) return;
            Dispatcher.UIThread.Post(() => {
                if (!attached || version != generation) return;
                pending.TryRemove(task.Id, out _);
                Upsert(task);
            });
        }
        void Upsert(SubAgentTask task) {
            if (task.SessionId != sessionId) return;
            if (!byId.TryGetValue(task.Id, out var card)) {
                card = new AssistantAgentViewModel(task);
                byId.Add(task.Id, card);
                task.PropertyChanged += OnTaskPropertyChanged;
                Agents.Insert(0, card); NotifyCount();
            }
            card.Sync();
        }
    }

    public sealed class AssistantAgentViewModel : ViewModelBase {
        SubAgentState state;
        string statusLine = "", result = "", log = "";
        int progress, logCount;
        bool expanded;
        public AssistantAgentViewModel(SubAgentTask source) { Source = source; }
        public SubAgentTask Source { get; }
        public string TaskId => Source.Id;
        public string Title => Source.Title;
        public string Role => Source.Role;
        public string StatusText => state switch {
            SubAgentState.Queued => "排队中", SubAgentState.Running => "运行中", SubAgentState.Waiting => "等待中",
            SubAgentState.Succeeded => "已完成", SubAgentState.Failed => "失败", SubAgentState.Cancelled => "已取消", _ => "未知",
        };
        public string StatusLine { get => statusLine; private set => this.RaiseAndSetIfChanged(ref statusLine, value); }
        public int Progress { get => progress; private set => this.RaiseAndSetIfChanged(ref progress, value); }
        public string ResultText { get => result; private set => this.RaiseAndSetIfChanged(ref result, value); }
        public string? Diagnostic => Source.Diagnostic;
        public bool HasDiagnostic => !string.IsNullOrEmpty(Diagnostic);
        public string LogText { get => log; private set => this.RaiseAndSetIfChanged(ref log, value); }
        public bool IsLogExpanded { get => expanded; set { this.RaiseAndSetIfChanged(ref expanded, value); if (value) SyncLog(); } }
        public void Sync() {
            if (state != Source.State) { state = Source.State; this.RaisePropertyChanged(nameof(StatusText)); this.RaisePropertyChanged(nameof(Diagnostic)); this.RaisePropertyChanged(nameof(HasDiagnostic)); }
            StatusLine = Source.Status; Progress = Source.Progress; ResultText = Source.Result ?? "";
            if (expanded) SyncLog();
        }
        void SyncLog() {
            var entries = Source.Log;
            if (entries.Count == logCount) return;
            logCount = entries.Count;
            LogText = string.Join("\n", entries.Select(entry => entry.ToString()));
        }
    }
}
