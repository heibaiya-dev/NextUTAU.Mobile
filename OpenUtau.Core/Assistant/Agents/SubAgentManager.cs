using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 子代理调度器：侧边栏丢一条中文指令进来就开一个子代理，多个子代理并发排队、
    /// 各自持有独立的状态机、进度、日志与取消令牌。
    ///
    /// 约定：
    /// * <see cref="Spawn"/> 立刻返回 Queued 状态的任务，真正的启动在后台 pump 里；
    /// * 规划可以并发（各任务自己的线程），工具调用经 <c>projectGate</c> 串行，
    ///   否则多条代理的 undo 组会互相打断；
    /// * 事件不持锁触发，订阅方（UI）自己决定是否切回 UI 线程。
    /// </summary>
    public sealed class SubAgentManager : IDisposable {
        public const int DefaultMaxConcurrency = 3;
        const int MinConcurrency = 1;
        const int MaxConcurrencyCeiling = 8;
        const int DefaultTitleLength = 24;

        static readonly object sharedGate = new object();
        static SubAgentManager? shared;

        /// <summary>进程级单例。默认带 DocManager 的 UI 线程投递能力。</summary>
        public static SubAgentManager Shared {
            get {
                lock (sharedGate) {
                    return shared ??= new SubAgentManager(
                        DefaultMaxConcurrency, CreateDispatcherDispatch());
                }
            }
        }

        readonly object gate = new object();
        readonly List<SubAgentTask> tasks = new List<SubAgentTask>();
        readonly Dictionary<string, Entry> entries =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>保护「Project 写入段」：同一时刻只允许一个子代理动工程。</summary>
        readonly SemaphoreSlim projectGate = new SemaphoreSlim(1, 1);
        /// <summary>pump 的唤醒信号：有任务入队 / 有任务结束 / 并发上限变化时 Release。</summary>
        readonly SemaphoreSlim pumpSignal = new SemaphoreSlim(0);
        readonly CancellationTokenSource shutdown = new CancellationTokenSource();

        readonly Func<Action, Task>? dispatch;
        readonly Func<IAgentToolPort?> toolPortProvider;
        readonly Func<IAgentToolPort, IAssistantPlanner> plannerProvider;
        readonly Func<AssistantContext> contextProvider;
        readonly AgentTeamRuntime teamRuntime = new();

        int maxConcurrency = DefaultMaxConcurrency;
        int runningCount;
        Task? pumpTask;
        bool disposed;

        /// <param name="maxConcurrency">同时运行的子代理数量，会被夹到 1..8。</param>
        /// <param name="dispatch">
        /// 工具调用的 UI 线程投递器。为空则直接在当前线程执行（测试场景）。
        /// Core 不引用 Avalonia；UI 侧通常注入 Dispatcher.UIThread 的包装。
        /// </param>
        /// <param name="toolPortProvider">工具层来源，默认取 AssistantToolRegistry。</param>
        /// <param name="plannerProvider">规划器工厂，默认为 RecipePlanner + HttpChatPlanner 链。</param>
        /// <param name="contextProvider">每轮开始时取一次编辑器上下文。</param>
        public SubAgentManager(
                int maxConcurrency = DefaultMaxConcurrency,
                Func<Action, Task>? dispatch = null,
                Func<IAgentToolPort?>? toolPortProvider = null,
                Func<IAgentToolPort, IAssistantPlanner>? plannerProvider = null,
                Func<AssistantContext>? contextProvider = null) {
            this.maxConcurrency = Clamp(maxConcurrency);
            this.dispatch = dispatch;
            this.toolPortProvider = toolPortProvider ?? AssistantToolRegistryPort.TryCreate;
            this.plannerProvider = plannerProvider ?? (port => PlannerChain.CreateDefault(port));
            this.contextProvider = contextProvider ?? DefaultContextProvider;
        }

        ~SubAgentManager() {
            // 兜底：被 GC 时也不留下悬挂的取消源。
            try {
                shutdown.Cancel();
            } catch {
                // 终结器里不允许抛异常。
            }
        }

        /// <summary>同时运行的子代理上限（1..8）。调大后立刻放行排队中的任务。</summary>
        public int MaxConcurrency {
            get {
                lock (gate) {
                    return maxConcurrency;
                }
            }
            set {
                int clamped = Clamp(value);
                bool changed;
                lock (gate) {
                    changed = maxConcurrency != clamped;
                    maxConcurrency = clamped;
                }
                if (changed && !disposed) {
                    ReleasePump();
                }
            }
        }

        /// <summary>当前全部子代理（含已结束的）。返回快照，可安全跨线程枚举。</summary>
        public IReadOnlyList<SubAgentTask> Tasks {
            get {
                lock (gate) {
                    return tasks.ToArray();
                }
            }
        }

        /// <summary>任一任务的状态/进度/日志变化都会触发；不持锁调用。</summary>
        public event EventHandler<SubAgentTask>? TaskChanged;

        /// <summary>
        /// 新建一个子代理。立刻返回 Queued 状态的任务，后台按并发上限启动。
        /// </summary>
        [Obsolete("Only the main agent can create subagents. Use SpawnFromMain from the main agent host.")]
        public SubAgentTask Spawn(string instruction, string? title = null) =>
            throw new InvalidOperationException("只有主智能体可以创建子智能体。");

        internal SemaphoreSlim ProjectGate => projectGate;
        internal Func<Action,Task>? Dispatch => dispatch;

        /// <summary>Host entry point for a delegation issued by the main agent.</summary>
        internal SubAgentTask SpawnFromMain(string instruction, string title, string role, string sessionId,
                AgentModelConfiguration model, AgentExecutionMode mode, AssistantContext context,
                Action<string,string> inbox, Func<AssistantStep,CancellationToken,Task<bool>>? confirm) {
            model.ThrowIfInvalid();
            if (string.IsNullOrWhiteSpace(instruction)) {
                throw new ArgumentException("子代理需要一条非空指令。", nameof(instruction));
            }
            string text = instruction.Trim();
            var task = new SubAgentTask(NewId(), ResolveTitle(title, text), text) {
                ParentId = "lead", Depth = AgentTeamRuntime.MaxDepth,
                Role = string.IsNullOrWhiteSpace(role) ? "specialist" : role.Trim(),
                ModelId = model.Id, SessionId = sessionId,
                Mode = mode,
            };
            var entry = new Entry(task) { Model = model, Context = context, Confirm = confirm };
            lock (gate) {
                if (disposed) {
                    entry.TokenSource.Dispose();
                    throw new ObjectDisposedException(nameof(SubAgentManager));
                }
                teamRuntime.RegisterFromMain(task.Id, task.Title, task.Role, inbox);
                teamRuntime.Track(task.Id, entry.Completion.Task);
                tasks.Add(task);
                entries[task.Id] = entry;
            }
            task.Status = "排队中，等待空闲线程…";
            EnsurePump();
            ReleasePump();
            RaiseChanged(task);
            return task;
        }

        public Task<string> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken) =>
            teamRuntime.WaitAsync(id, timeout, cancellationToken);

        public IReadOnlyList<AgentDescriptor> ListAgents() => teamRuntime.ListAgents();

        public string SendFromMain(string id, string message) => teamRuntime.SendMessage("lead", id, message);

        /// <summary>Main-agent writes use exactly the same UI dispatch and project gate as children.</summary>
        public async Task<AssistantToolResult> ExecuteFromMainAsync(string name, JsonElement arguments,
                AssistantContext context, CancellationToken token) {
            var port = toolPortProvider();
            if (port == null) return AssistantToolResult.Failure("工具层尚未就绪。");
            await projectGate.WaitAsync(token).ConfigureAwait(false);
            try {
                AssistantToolResult? captured = null;
                void Body() {
                    token.ThrowIfCancellationRequested();
                    captured = port.InvokeInContext(name, arguments, context, AssistantToolSource.Lead(), token);
                }
                if (dispatch == null) Body(); else await dispatch(Body).ConfigureAwait(false);
                return captured ?? AssistantToolResult.Failure("工具未执行。");
            } finally {
                projectGate.Release();
            }
        }

        public IReadOnlyList<(string From, string Message)> DrainMainMessages() => teamRuntime.Mailbox("lead").Drain();

        /// <summary>取消一个子代理：排队中的立刻转为 Cancelled，运行中的打断当前步骤。</summary>
        public bool Cancel(string id) {
            Entry? entry = null;
            lock (gate) {
                if (!disposed && !string.IsNullOrWhiteSpace(id)) {
                    entries.TryGetValue(id, out entry);
                }
            }
            if (entry == null || entry.Task.IsFinished) {
                return false;
            }
            if (!entry.MarkCancelled()) {
                return false; // 已经取消过，不重复写日志。
            }
            entry.Task.AppendLog("· 已请求取消");
            entry.Task.Progress = 100;
            entry.Task.Status = "已取消";
            entry.Task.Result ??= "已取消";
            entry.Task.State = SubAgentState.Cancelled;
            teamRuntime.SetStatus(id, "cancelled");
            lock (gate) {
                if (!entry.Started && entry.Completion.TrySetResult(entry.Task)) {
                    teamRuntime.SendMessage(id, "lead", $"{entry.Task.Title}：{entry.Task.State}，{entry.Task.Result}");
                }
            }
            try {
                entry.TokenSource.Cancel();
            } catch (ObjectDisposedException) {
                // 任务刚好在同一刻结束，忽略。
            }
            ReleasePump();
            RaiseChanged(entry.Task);
            return true;
        }

        /// <summary>取消全部（未结束的）子代理。</summary>
        public void CancelAll() {
            List<SubAgentTask> snapshot;
            lock (gate) {
                snapshot = tasks.Where(t => !t.IsFinished).ToList();
            }
            foreach (var task in snapshot) {
                Cancel(task.Id);
            }
        }

        /// <summary>从列表里移除一个已结束的任务；运行中的不移除。</summary>
        public bool Remove(string id) {
            if (string.IsNullOrWhiteSpace(id)) {
                return false;
            }
            Entry? entry;
            lock (gate) {
                if (!entries.TryGetValue(id, out entry)) {
                    return false;
                }
                if (!entry.Task.IsFinished) {
                    return false;
                }
                entries.Remove(id);
                tasks.Remove(entry.Task);
            }
            entry.DisposeToken();
            return true;
        }

        /// <summary>清掉所有已结束的任务。</summary>
        public void ClearFinished() {
            var removed = new List<Entry>();
            lock (gate) {
                foreach (var pair in entries.Where(p => p.Value.Task.IsFinished).ToList()) {
                    entries.Remove(pair.Key);
                    tasks.Remove(pair.Value.Task);
                    removed.Add(pair.Value);
                }
            }
            foreach (var entry in removed) {
                entry.DisposeToken();
            }
        }

        public void Dispose() {
            List<Entry> snapshot;
            lock (gate) {
                if (disposed) {
                    return;
                }
                disposed = true;
                snapshot = entries.Values.ToList();
            }
            foreach (var entry in snapshot) {
                try {
                    entry.TokenSource.Cancel();
                } catch (ObjectDisposedException) {
                    // 已结束的任务，忽略。
                }
            }
            try {
                shutdown.Cancel();
            } catch (ObjectDisposedException) {
                // 已释放，忽略。
            }
            var pump = pumpTask;
            if (pump != null) {
                try {
                    pump.Wait(500);
                } catch (AggregateException) {
                    // 取消是正常收尾路径。
                }
            }
            foreach (var entry in snapshot) {
                entry.DisposeToken();
            }
            shutdown.Dispose();
            GC.SuppressFinalize(this);
            // 信号量与串行门不主动 Dispose：可能还有被取消的等待者在收尾。
        }

        // ───────────────────────────── 调度 ─────────────────────────────

        void EnsurePump() {
            lock (gate) {
                if (disposed || pumpTask != null) {
                    return;
                }
                CancellationToken token;
                try {
                    token = shutdown.Token;
                } catch (ObjectDisposedException) {
                    return; // 已经开始 Dispose，不再启动泵。
                }
                pumpTask = Task.Run(() => PumpAsync(token));
            }
        }

        /// <summary>
        /// 后台泵：把 Queued 的任务按并发上限丢进线程池，然后等下一个信号。
        /// 永不因异常退出，否则整个侧边栏会静默停摆。
        /// </summary>
        async Task PumpAsync(CancellationToken token) {
            while (!token.IsCancellationRequested) {
                List<Entry> startable = new List<Entry>();
                lock (gate) {
                    if (disposed) {
                        return;
                    }
                    foreach (var entry in entries.Values) {
                        if (runningCount >= maxConcurrency) {
                            break;
                        }
                        if (entry.Started || entry.Task.State != SubAgentState.Queued) {
                            continue;
                        }
                        entry.Started = true;
                        runningCount++;
                        startable.Add(entry);
                    }
                }
                foreach (var entry in startable) {
                    var captured = entry;
                    entry.Runner = Task.Run(() => RunEntryAsync(captured));
                }
                try {
                    await pumpSignal.WaitAsync(token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    return;
                } catch (ObjectDisposedException) {
                    return;
                }
            }
        }

        async Task RunEntryAsync(Entry entry) {
            var task = entry.Task;
            try {
                var port = toolPortProvider();
                if (port == null) {
                    task.AppendLog("✗ 工具层尚未就绪，无法执行指令。", isError: true);
                    task.Result = "工具层尚未就绪，无法执行指令。";
                    task.State = SubAgentState.Failed;
                    return;
                }
                using var model = new AgentModelClient(entry.Model!);
                var executor = new AutonomousAgentExecutor(model, port, teamRuntime, dispatch,
                    (_,_,_,_) => throw new InvalidOperationException("只有主 Agent 可委派。"), RaiseChanged) { ConfirmAction = entry.Confirm };
                await executor.RunAsync(task, entry.Context, projectGate, entry.TokenSource.Token)
                    .ConfigureAwait(false);
            } catch (OperationCanceledException) {
                // 取消由 Cancel() 或执行器收尾，这里只保证状态干净。
                if (!task.IsFinished) {
                    task.Progress = 100;
                    task.Status = "已取消";
                    task.Result ??= "已取消";
                    task.State = SubAgentState.Cancelled;
                }
            } catch (Exception e) {
                // 任何未预料异常都不能吞掉：转成用户可读的失败。
                if (!task.IsFinished) {
                    task.AppendLog("✗ 子代理异常：" + e.Message, isError: true);
                    task.Result = "子代理异常：" + e.Message;
                    task.State = SubAgentState.Failed;
                }
            } finally {
                lock (gate) {
                    runningCount = Math.Max(0, runningCount - 1);
                }
                teamRuntime.SetStatus(task.Id, task.State.ToString().ToLowerInvariant());
                teamRuntime.SendMessage(task.Id, "lead", $"{task.Title}：{task.State}，{task.Result}");
                entry.Completion.TrySetResult(task);
                entry.DisposeToken();
                ReleasePump();
                RaiseChanged(task);
            }
        }

        void ReleasePump() {
            try {
                pumpSignal.Release();
            } catch (ObjectDisposedException) {
                // 已释放，忽略。
            } catch (SemaphoreFullException) {
                // 信号已经堆满，说明 pump 一定会醒，无需再放。
            }
        }

        // ───────────────────────────── 辅助 ─────────────────────────────

        void RaiseChanged(SubAgentTask task) {
            var handler = TaskChanged;
            if (handler == null || task == null) {
                return;
            }
            try {
                handler(this, task);
            } catch {
                // 订阅方（UI）的异常不能打断调度循环。
            }
        }

        AssistantContext SafeContext() {
            try {
                return contextProvider() ?? AssistantContext.Empty;
            } catch {
                return AssistantContext.Empty;
            }
        }

        /// <summary>
        /// 取本轮上下文：有 UI 投递通道时在 UI 线程抓快照，避免与编辑器写入打架；
        /// 通道不可用就直接读（测试场景）。
        /// </summary>
        async Task<AssistantContext> ResolveContextAsync() {
            if (dispatch == null) {
                return SafeContext();
            }
            try {
                AssistantContext? captured = null;
                await dispatch(() => captured = SafeContext()).ConfigureAwait(false);
                return captured ?? AssistantContext.Empty;
            } catch {
                return SafeContext();
            }
        }

        /// <summary>
        /// 默认上下文：当前工程 + 含选中音符的声乐片段（没有就取第一个声乐片段）。
        /// 侧边栏可以注入更精确的 provider。
        /// </summary>
        static AssistantContext DefaultContextProvider() {
            try {
                var project = DocManager.Inst?.Project;
                if (project?.parts == null) {
                    return AssistantContext.Empty;
                }
                var voiceParts = project.parts.OfType<UVoicePart>().ToList();
                if (voiceParts.Count == 0) {
                    return new AssistantContext { Project = project };
                }
                var part = voiceParts.FirstOrDefault(p => p.notes.Any(n => n.Selected))
                    ?? voiceParts[0];
                var selected = part.notes.Where(n => n.Selected).ToList();
                return new AssistantContext {
                    Project = project,
                    Part = part,
                    SelectedNotes = selected,
                };
            } catch {
                return AssistantContext.Empty;
            }
        }

        /// <summary>
        /// 没有注入 dispatch 时的 Shared 默认值：借用 DocManager 的 UI 投递通道。
        /// 通道还没装好（例如启动早期）就在当前线程执行。
        /// </summary>
        static Func<Action, Task> CreateDispatcherDispatch() {
            return action => {
                var post = DocManager.Inst?.PostOnUIThread;
                if (post == null) {
                    action();
                    return Task.CompletedTask;
                }
                var completion = new TaskCompletionSource<object?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                try {
                    post(() => {
                        try {
                            action();
                            completion.TrySetResult(null);
                        } catch (OperationCanceledException e) {
                            completion.TrySetCanceled(e.CancellationToken);
                        } catch (Exception e) {
                            completion.TrySetException(e);
                        }
                    });
                } catch (Exception e) {
                    completion.TrySetException(e);
                }
                return completion.Task;
            };
        }

        static int Clamp(int value) =>
            Math.Clamp(value, MinConcurrency, MaxConcurrencyCeiling);

        static string NewId() => "agent-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        static string ResolveTitle(string? title, string instruction) {
            if (!string.IsNullOrWhiteSpace(title)) {
                return title!.Trim();
            }
            var text = instruction.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length <= DefaultTitleLength) {
                return text;
            }
            int cut = DefaultTitleLength;
            // 不要从代理对中间切断，否则 UI 会显示半个字符。
            if (char.IsHighSurrogate(text[cut - 1])) {
                cut--;
            }
            return text.Substring(0, cut) + "…";
        }

        sealed class Entry : IDisposable {
            int cancelled;
            int tokenDisposed;

            public Entry(SubAgentTask task) {
                Task = task;
                TokenSource = new CancellationTokenSource();
            }

            public AgentModelConfiguration? Model { get; init; }
            public AssistantContext Context { get; init; } = AssistantContext.Empty;
            public Func<AssistantStep,CancellationToken,Task<bool>>? Confirm { get; init; }
            public SubAgentTask Task { get; }
            public TaskCompletionSource<SubAgentTask> Completion { get; } =
                new TaskCompletionSource<SubAgentTask>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenSource TokenSource { get; }
            public Task? Runner { get; set; }
            public bool Started { get; set; }

            public bool MarkCancelled() => Interlocked.Exchange(ref cancelled, 1) == 0;

            public void DisposeToken() {
                if (Interlocked.Exchange(ref tokenDisposed, 1) == 0) {
                    TokenSource.Dispose();
                }
            }

            public void Dispose() => DisposeToken();
        }
    }
}
