using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.Core.Assistant {
    public enum SubAgentState {
        Queued,
        Running,
        Waiting,
        Succeeded,
        Failed,
        Cancelled,
    }

    public sealed class SubAgentLogEntry {
        public DateTime Time { get; init; } = DateTime.Now;
        public string Message { get; init; } = string.Empty;
        public bool IsError { get; init; }
        public override string ToString() => $"{Time:HH:mm:ss} {Message}";
    }

    /// <summary>
    /// One child agent created from the sidebar.  It carries its own instruction,
    /// its own progress and its own log so several can run at the same time.
    /// </summary>
    public sealed class SubAgentTask : INotifyPropertyChanged {
        readonly List<SubAgentLogEntry> log = new List<SubAgentLogEntry>();

        public SubAgentTask(string id, string title, string instruction) {
            Id = id;
            Title = title;
            Instruction = instruction;
            CreatedAt = DateTime.Now;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; }
        public string Title { get; }
        public string Instruction { get; }
        public string Role { get; init; } = "general";
        public string SessionId { get; init; } = string.Empty;
        public string ModelId { get; init; } = string.Empty;
        public AgentExecutionMode Mode { get; init; } = AgentExecutionMode.Agent;
        public string? ParentId { get; init; }
        public int Depth { get; init; }
        public int Turns { get; internal set; }
        // Local UI only; never include in tool results, log entries or team messages.
        [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
        public string? Diagnostic { get; internal set; }
        public int ToolCalls { get; internal set; }
        public string AgentId => Id;
        public DateTime CreatedAt { get; }
        public DateTime? FinishedAt { get; internal set; }

        SubAgentState state = SubAgentState.Queued;
        public SubAgentState State {
            get => state;
            internal set {
                if (state == value) {
                    return;
                }
                state = value;
                if (value is SubAgentState.Succeeded or SubAgentState.Failed or SubAgentState.Cancelled) {
                    FinishedAt = DateTime.Now;
                }
                Raise();
            }
        }

        int progress;
        /// <summary>0..100, monotonic.</summary>
        public int Progress {
            get => progress;
            internal set {
                var clamped = Math.Clamp(value, 0, 100);
                if (progress == clamped) {
                    return;
                }
                progress = clamped;
                Raise();
            }
        }

        string status = string.Empty;
        /// <summary>One line describing the current step, shown under the title.</summary>
        public string Status {
            get => status;
            internal set {
                if (status == value) {
                    return;
                }
                status = value;
                Raise();
            }
        }

        string? result;
        /// <summary>Final human-readable summary, or the failure reason.</summary>
        public string? Result {
            get => result;
            internal set {
                if (result == value) {
                    return;
                }
                result = value;
                Raise();
            }
        }

        public IReadOnlyList<SubAgentLogEntry> Log { get { lock (log) return log.ToArray(); } }

        public bool IsFinished => State is SubAgentState.Succeeded
            or SubAgentState.Failed or SubAgentState.Cancelled;

        internal void AppendLog(string message, bool isError = false) {
            lock (log) log.Add(new SubAgentLogEntry { Message = message, IsError = isError });
            Raise(nameof(Log));
            Raise(nameof(LogTail));
        }

        /// <summary>Last log line, handy for compact list rows.</summary>
        public string LogTail { get { lock (log) return log.Count == 0 ? string.Empty : log[^1].Message; } }

        void Raise(string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name ?? string.Empty));
    }
}
