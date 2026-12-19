using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>团队成员的收件箱；send_message 不直接修改对方历史，在下一轮前消费。</summary>
    public sealed class AgentMailbox {
        readonly ConcurrentQueue<(string From, string Message)> inbox = new();
        public void Send(string from, string message) => inbox.Enqueue((from, message));
        public IReadOnlyList<(string From, string Message)> Drain() {
            var result = new List<(string From, string Message)>();
            while (inbox.TryDequeue(out var item)) result.Add(item);
            return result;
        }
    }

    public sealed record AgentDescriptor(string Id, string Name, string Role, string Status, int Depth);

    /// <summary>
    /// 音乐编辑器专用 Team Runtime。语义参考 DSH Agent Teams：独立身份、收件箱、
    /// 子智能体委派、完成通知、深度上限；工程修改仍由执行器串行提交。
    /// </summary>
    public sealed class AgentTeamRuntime {
        public const int MaxDepth = 1;
        readonly object gate = new();
        readonly Dictionary<string, AgentDescriptor> agents = new(StringComparer.Ordinal);
        readonly Dictionary<string, AgentMailbox> mailboxes = new(StringComparer.Ordinal);
        readonly Dictionary<string, Action<string,string>> leadInboxes = new(StringComparer.Ordinal);
        readonly Dictionary<string, Task<SubAgentTask>> runs = new(StringComparer.Ordinal);

        public AgentTeamRuntime() {
            agents["lead"] = new("lead", "lead", "Team Lead", "inactive", 0);
            mailboxes["lead"] = new AgentMailbox();
        }

        public IReadOnlyList<AgentDescriptor> ListAgents() {
            lock (gate) return agents.Values.OrderBy(a => a.Id, StringComparer.Ordinal).ToArray();
        }

        public AgentMailbox Mailbox(string id) {
            lock (gate) {
                if (!mailboxes.TryGetValue(id, out var mailbox)) {
                    mailbox = new AgentMailbox();
                    mailboxes[id] = mailbox;
                }
                return mailbox;
            }
        }

        internal string RegisterFromMain(string id, string name, string role, Action<string,string>? inbox = null) {
            lock (gate) {
                if (string.IsNullOrWhiteSpace(id) || agents.ContainsKey(id)) throw new InvalidOperationException("智能体 ID 无效或已存在。");
                if (inbox != null) leadInboxes[id] = inbox;
                agents[id] = new AgentDescriptor(id, name, role, "queued", MaxDepth);
                mailboxes[id] = new AgentMailbox();
                return id;
            }
        }

        public void SetStatus(string id, string status) {
            lock (gate) {
                if (agents.TryGetValue(id, out var agent)) agents[id] = agent with { Status = status };
            }
        }

        public string SendMessage(string from, string target, string message) {
            AgentMailbox mailbox;
            lock (gate) {
                if (!agents.ContainsKey(target)) throw new InvalidOperationException($"未知智能体：{target}");
                mailbox = mailboxes[target];
            }
            Action<string,string>? deliver = null;
            if (target == "lead") { lock(gate) leadInboxes.TryGetValue(from, out deliver); }
            if (deliver == null) mailbox.Send(from, message); else deliver(from, message);
            return $"已发送给 {target}，对方会在下一轮推理前读取。";
        }

        public void Track(string id, Task<SubAgentTask> run) {
            lock (gate) runs[id] = run;
        }

        public async Task<string> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken) {
            Task<SubAgentTask>? run;
            lock (gate) runs.TryGetValue(id, out run);
            if (run == null) return "该智能体没有可等待的运行任务。";
            var completed = await Task.WhenAny(run, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
            if (completed != run) {
                cancellationToken.ThrowIfCancellationRequested();
                return $"等待 {timeout.TotalSeconds:0} 秒，任务仍在运行。";
            }
            var task = await run.ConfigureAwait(false);
            return $"{task.Title}：{task.State}，{task.Result}";
        }
    }
}
