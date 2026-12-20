using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Extensions;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Assistant.Agents {
    public enum AgentLoopEventKind { SessionReset, UserMessage, TextDelta, ReasoningDelta, AssistantMessage, ToolStarted, ToolResult, Status, Usage, CompactionStarted, CompactionFinished, PlanChanged, Question, Finished, Failed, Cancelled, SessionChanged, QueueChanged, QuestionClosed }
    public sealed record AgentLoopEvent(AgentLoopEventKind Kind, string Text = "", string Id = "", string ModelId = "", bool Success = true, int Number = 0, string? Diagnostic = null, AgentQuestionPrompt? Question = null) {
        public Editing.SmartPitchPreview? PitchPreview { get; init; }
    }

    /// <summary>A single consumer owns the session journal through the final disk write. No idle polling or additional model calls.</summary>
    public sealed class AgentLoopRuntime : IDisposable {
        sealed record Input(string Text, AssistantContext Context, bool Notice = false, bool HasAttachment = false) {
            public Guid Id { get; } = Guid.NewGuid();
        }
        readonly object gate = new();
        readonly Queue<Input> queue = new();
        readonly List<(string From,string Message)> inbox = new();
        readonly HashSet<string> children = new(StringComparer.Ordinal);
        readonly SubAgentManager manager; readonly IAgentToolPort tools; readonly AgentSessionStore store;
        readonly AgentSkillRegistry skills; readonly AgentMemoryStore memory;
        readonly Func<AgentModelConfiguration,AgentModelClient> makeModel;
        readonly AgentMcpStore? mcpStore;
        AgentTaskPlan plan = new(); AgentContextHistory history = new(); AgentSessionRecord session = new();
        AgentExecutionMode mode = AgentExecutionMode.Agent; AssistantContext context = AssistantContext.Empty;
        CancellationTokenSource? active; int generation; bool switching, disposed;
        public AgentLoopRuntime(SubAgentManager manager, IAgentToolPort tools, AgentSessionStore? sessions = null,
            AgentSkillRegistry? skills = null, AgentMemoryStore? memory = null, Func<AgentModelConfiguration,AgentModelClient>? modelFactory = null, AgentMcpStore? mcpStore = null) {
            this.manager = manager; this.tools = tools; this.store = sessions ?? new(); this.skills = skills ?? new(); this.memory = memory ?? new();
            this.mcpStore = mcpStore; makeModel = modelFactory ?? (config => new(config)); AgentModelCatalog.MigrateLegacyIfNeeded();
        }
        public event Action<AgentLoopEvent>? Event;
        public Func<AssistantStep,CancellationToken,Task<bool>>? ConfirmAction { get; set; }
        public bool InteractiveQuestions { get; set; }
        public string SessionId { get { lock(gate) return session.Id; } }
        public string Title { get { lock(gate) return session.Title; } }
        public AgentTaskPlan Plan => plan;
        public bool IsRunning { get { lock(gate) return active != null; } }
        public int QueuedCount { get { lock(gate) return queue.Count(item => !item.Notice); } }
        public IReadOnlyList<(Guid Id, string Text)> QueuedInputs {
            get { lock (gate) return queue.Where(item => !item.Notice).Select(item => (item.Id, item.Text)).ToArray(); }
        }
        public bool RemoveQueuedInput(Guid id) {
            lock (gate) {
                var remaining = queue.Where(item => item.Notice || item.Id != id).ToArray();
                if (remaining.Length == queue.Count) return false;
                queue.Clear();
                foreach (var item in remaining) queue.Enqueue(item);
            }
            Emit(new(AgentLoopEventKind.QueueChanged));
            return true;
        }
        public IReadOnlyList<AgentSessionSummary> Sessions => store.List();
        public IReadOnlyList<AgentTranscriptItem> Transcript { get { lock(gate) return session.Transcript.ToArray(); } }
        AgentModelConfiguration? Resolve() {
            var m = AgentModelCatalog.Find(session.ModelId) ?? AgentModelCatalog.Selected;
            if (m != null && session.EffortOverrides.TryGetValue(m.Id, out var effort) && m.ReasoningEfforts.Contains(effort)) m = m with { ReasoningEffort = effort };
            return m;
        }
        public AgentModelConfiguration? CurrentModel { get { lock(gate) return Resolve(); } }
        public string? SessionEffort { get { lock(gate) { var m = Resolve(); return m != null && session.EffortOverrides.TryGetValue(m.Id,out var effort) && m.ReasoningEfforts.Contains(effort) ? effort : null; } } }
        public AgentContextStats ContextStats { get { lock(gate) return new(session.ContextTokens, Resolve()?.ContextWindow ?? 0,session.ContextEstimated,0,0,session.ContextTokens,session.Archived.Count,session.Compactions); } }
        public void SetMode(AgentExecutionMode next) { lock(gate) { RequireIdle(); mode = next; } }
        public void UpdateContext(AssistantContext next) {
            bool changed;
            lock(gate) { changed = !ReferenceEquals(context.Project,next.Project); context = next; }
            if (changed) Cancel();
        }
        public void SetModel(string id) {
            lock(gate) { RequireIdle(); var found = AgentModelCatalog.Find(id); if (found?.IsValid != true) throw new InvalidOperationException("模型未启用或配置无效。"); session.ModelId = id; SaveIdle(); }
            Emit(new(AgentLoopEventKind.SessionChanged));
        }
        public string SetEffort(string? effort) {
            lock(gate) { RequireIdle(); var m = Resolve(); if (m == null) return "没有可用模型。";
                if (effort != null && !m.ReasoningEfforts.Contains(effort)) return "模型未声明此档位。";
                session.ModelId = m.Id; if (effort == null) session.EffortOverrides.Remove(m.Id); else session.EffortOverrides[m.Id] = effort; SaveIdle(); }
            Emit(new(AgentLoopEventKind.SessionChanged)); return "";
        }
        void SaveIdle() => store.SaveAsync(session).GetAwaiter().GetResult();
        public void RefreshModels() => Emit(new(AgentLoopEventKind.SessionChanged));
        void RequireIdle() { if (disposed || switching || active != null) throw new InvalidOperationException("请先停止当前回合。"); }
        async Task SwitchAsync(Func<Task<AgentSessionRecord>> load) {
            lock(gate) { RequireIdle(); switching = true; }
            try {
                Cancel(); var record = await load().ConfigureAwait(false);
                lock(gate) { session = record; plan = new(); plan.Restore(record.PlanJson); history = new(); foreach(var m in record.History) history.Add(m); history.RestoreArchive(record.Archived); }
            } finally { lock(gate) switching = false; }
            Emit(new(AgentLoopEventKind.SessionReset));
        }
        public Task LoadSessionAsync(string id, CancellationToken token = default) => SwitchAsync(() => store.LoadAsync(id,token));
        public Task ForkSessionAsync(CancellationToken token = default) => SwitchAsync(() => store.ForkAsync(session,token));
        public Task NewSessionAsync(CancellationToken token = default) => SwitchAsync(() => Task.FromResult(new AgentSessionRecord()));
        public void DeleteSession(string id) {
            lock(gate) { RequireIdle(); store.Delete(id); if (session.Id != id) return; }
            NewSessionAsync().GetAwaiter().GetResult();
        }
        public void Send(string text, AssistantContext? attachment = null) {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock(gate) { if (disposed || switching) throw new InvalidOperationException("会话正在切换或已关闭。");
                if (queue.Count >= 8) throw new InvalidOperationException("发送队列已满（8 条）。");
                queue.Enqueue(new(text.Trim(), attachment ?? context, HasAttachment: attachment != null)); StartNext(); }
            Emit(new(AgentLoopEventKind.QueueChanged));
        }
        // Called under gate. Claim the turn synchronously, before returning control to the UI.
        void StartNext() {
            if (disposed || switching || active != null || queue.Count == 0) return;
            var input = queue.Dequeue(); var cts = active = new(); int owner = generation; var config = Resolve();
            if (config != null) session.ModelId = config.Id;
            _ = Task.Run(() => Consume(input,config,owner,cts));
            Emit(new(AgentLoopEventKind.QueueChanged));
        }
        void Record(string role,string text,string? callId = null,bool success = true, Editing.SmartPitchPreview? preview = null) {
            lock(gate) session.Transcript.Add(AgentTranscriptItem.Create(role,text) with { CallId = callId, Success = success, PitchPreview = preview });
        }
        async Task Consume(Input input, AgentModelConfiguration? config, int owner, CancellationTokenSource cts) {
            var terminal = new AgentLoopEvent(AgentLoopEventKind.Finished); var trace = new StringBuilder(); var partialText = new StringBuilder();
            void FlushThinking() { if(trace.Length == 0) return; Record("reasoning",trace.ToString()); trace.Clear(); }
            void Observe(AgentLoopEvent e) {
                if (e.Kind == AgentLoopEventKind.ReasoningDelta) trace.Append(e.Text);
                else if (e.Kind != AgentLoopEventKind.Status) FlushThinking();
                switch(e.Kind) {
                    case AgentLoopEventKind.TextDelta: partialText.Append(e.Text); break;
                    case AgentLoopEventKind.AssistantMessage: Record("assistant",e.Text); partialText.Clear(); break;
                    case AgentLoopEventKind.ToolStarted: Record("tool_start",e.Text,e.Id); break;
                    case AgentLoopEventKind.ToolResult: Record("tool_result",e.Text,e.Id,e.Success,e.PitchPreview); break;
                    case AgentLoopEventKind.Question: Record("question",e.Text); break;
                    case AgentLoopEventKind.CompactionFinished: Record("compaction",e.Text); session.Compactions++; break;
                }
                Emit(e);
            }
            try {
                var token = cts.Token; token.ThrowIfCancellationRequested();
                if (!input.Notice) { if (session.Title == "新会话") session.Title = string.Concat(input.Text.Take(28)); Record("user",input.Text); Emit(new(AgentLoopEventKind.UserMessage,input.Text)); }
                else { Record("notice",input.Text); Emit(new(AgentLoopEventKind.CompactionFinished,input.Text)); }
                if (config == null || !config.IsValid) throw new InvalidOperationException(config?.ValidationError ?? "请先选择并启用模型。");
                using var model = makeModel(config);
                void Receive(string id,string msg) {
                    lock(gate) { if (disposed || owner != generation) return;
                        inbox.Add((id,msg));
                        if (active == null && queue.Count == 0) { queue.Enqueue(new("子代理报告已送达，请核对结果并更新结论。",input.Context,true)); StartNext(); }
                    }
                }
                IReadOnlyList<(string From,string Message)> Drain() { lock(gate) { var notes = inbox.ToArray(); inbox.Clear(); return notes; } }
                AssistantContext Target() {
                    if (tools is AssistantToolRegistryPort && !ReferenceEquals(input.Context.Project,DocManager.Inst.Project)) throw new InvalidOperationException("工程已切换，已停止原任务。");
                    if (input.HasAttachment && (input.Context.Project is not { } project || input.Context.Part is not { } part
                            || !project.parts.Contains(part) || input.Context.SelectedNotes.Any(note => !part.notes.Contains(note))))
                        throw new InvalidOperationException("附加的音符已变化，请重新添加到对话。");
                    return input.Context;
                }
                var choices = AgentModelCatalog.SubAgentChoices.Select(choice => (Choice: choice, Model: AgentModelCatalog.Find(choice.ModelId)))
                    .Where(choice => choice.Model?.IsValid == true).ToArray();
                var engine = new AgentConversationEngine {
                    SummaryModelFactory = () => AgentModelCatalog.SummaryModel is { } summary && summary.Id != config.Id ? makeModel(summary) : null,
                    SubAgentModels = choices.Select(entry => (entry.Choice.ModelId, entry.Model!.Name, entry.Choice.Description)).ToArray(),
                    IsMain = true, IsWake = input.Notice, ToolSource = AssistantToolSource.Lead(session.Id),
                    ContextProvider = Target, Skills = skills, Memory = memory, McpStore = mcpStore, ConfirmAction = ConfirmAction, Emit = Observe, InteractiveQuestions = InteractiveQuestions,
                    Instructions = Preferences.Default.AssistantCustomInstructions, PlanChanged = _ => Emit(new(AgentLoopEventKind.PlanChanged)),
                    UsageChanged = usage => { session.ContextEstimated = usage == null; session.ContextTokens = usage?.PromptTokens ?? history.Measure(tools.Specs,config).UsedTokens;
                        session.PromptTokens += usage?.PromptTokens ?? 0; session.CompletionTokens += usage?.CompletionTokens ?? 0; Emit(new(AgentLoopEventKind.Usage)); },
                    Spawn = (name,role,prompt,modelId) => { lock(gate) { token.ThrowIfCancellationRequested();
                        if (input.Notice || owner != generation || children.Count >= 8) throw new InvalidOperationException("自动回报不可继续委派，或已达到会话委派上限（8 个）。");
                        var target = string.IsNullOrEmpty(modelId) ? config : choices.Any(entry => entry.Choice.ModelId == modelId)
                            && AgentModelCatalog.Find(modelId) is { IsValid: true } childModel ? childModel
                            : throw new InvalidOperationException("此模型不是已启用的子代理候选。请省略模型参数以继承会话模型。");
                        var readonlyChild = mode == AgentExecutionMode.Plan || role.Equals("readonly",StringComparison.OrdinalIgnoreCase) || role.Contains("只读",StringComparison.Ordinal);
                        var child = manager.SpawnFromMain(prompt,name,role,session.Id,target,readonlyChild ? AgentExecutionMode.Plan : mode,input.Context,Receive,ConfirmAction);
                        children.Add(child.Id); return child.Id; } },
                    IsOwnedChild = (id,_) => { lock(gate) return children.Contains(id); },
                    ListChildren = () => { lock(gate) return manager.ListAgents().Where(a => a.Id == "lead" || children.Contains(a.Id)).ToArray(); },
                    SendToChild = manager.SendFromMain, WaitChild = async (id,t,ct) => { var result = await manager.WaitAsync(id,t,ct).ConfigureAwait(false);
                        if (manager.Tasks.Any(a => a.Id == id && a.IsFinished)) lock(gate) inbox.RemoveAll(i => i.From == id); return result; }, DrainInbox = Drain,
                };
                await engine.RunAsync(input.Text,history,plan,model,config,tools,mode,manager.Dispatch,manager.ProjectGate,token).ConfigureAwait(false);
            } catch (OperationCanceledException) when(cts.IsCancellationRequested) { terminal = new(AgentLoopEventKind.Cancelled,"已停止；未发送的队列已清空。"); }
            catch (AgentModelException e) { terminal = new(AgentLoopEventKind.Failed, e.Message, Diagnostic: e.DisplayDiagnostic); }
            catch (Exception e) { terminal = new(AgentLoopEventKind.Failed,e switch { OperationCanceledException => "模型或工具请求超时。", HttpRequestException => "连接失败，请检查网络和服务地址。", JsonException => "服务返回了无效 JSON。", _ => e.Message }); }
            finally {
                FlushThinking(); if(partialText.Length != 0) Record("assistant",partialText.ToString());
                if (terminal.Kind != AgentLoopEventKind.Finished) Record(terminal.Kind == AgentLoopEventKind.Cancelled ? "cancelled" : "error",terminal.Text,success:false);
                session.History = history.Snapshot().Where(m => m.Role != "system").ToList(); session.Archived = history.Archived.ToList(); session.PlanJson = plan.Serialize();
                try { await store.SaveAsync(session).ConfigureAwait(false); } catch (Exception) { terminal = terminal with { Kind = AgentLoopEventKind.Failed, Text = (terminal.Text.Length > 0 ? terminal.Text + "\n" : "") + "未能保存会话，本次内容仍在内存中。" }; }
                lock(gate) {
                    active = null; cts.Dispose(); Emit(terminal);
                    if (!disposed && owner == generation && terminal.Kind == AgentLoopEventKind.Finished && queue.Count == 0 && inbox.Count > 0)
                        queue.Enqueue(new("子代理报告已送达，请核对结果并更新结论。",input.Context,true));
                    StartNext();
                }
            }
        }
        public void Cancel() {
            string[] ids;
            lock(gate) { generation++; queue.Clear(); inbox.Clear(); ids = children.ToArray(); children.Clear(); active?.Cancel(); }
            foreach (string id in ids) manager.Cancel(id);
            Emit(new(AgentLoopEventKind.QueueChanged));
        }
        void Emit(AgentLoopEvent value) { Event?.Invoke(value); }
        public void Dispose() { lock(gate) disposed = true; Cancel(); }
    }
}
