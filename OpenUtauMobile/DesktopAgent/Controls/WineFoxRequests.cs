using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.App.Views;
using Serilog;

namespace OpenUtau.App.Controls
{
    /// <summary>同一次提问只有一份草稿。桌宠、悬浮窗和原问题卡共用页码、选项及补充文本。</summary>
    public sealed class WineFoxQuestions
    {
        private sealed class Draft
        {
            internal readonly HashSet<int> Choices = [];
            internal string Text = "";
            internal bool Ready => Choices.Count != 0 || !string.IsNullOrWhiteSpace(Text);
        }

        private readonly Draft[] drafts;
        internal AgentQuestionPrompt Prompt { get; }
        public event Action? Changed;
        public bool Completed { get; private set; }
        public int Page { get; private set; }
        public int Count => drafts.Length;
        public AgentQuestionItem Item => Prompt.Questions[Page];
        public bool CanAdvance => !Completed && drafts[Page].Ready;
        public string NextLabel => Page + 1 == Count ? "提交答案" : "下一题";
        public string Placeholder => Item.Options.Count == 0 ? "输入回答" : Item.Multiple ? "补充说明（可选）" : "或输入自定义回答";
        public string Text => drafts[Page].Text;
        public bool Selected(int index) => drafts[Page].Choices.Contains(index);

        internal WineFoxQuestions(AgentQuestionPrompt prompt)
        {
            Prompt = prompt;
            drafts = [.. prompt.Questions.Select(_ => new Draft())];
        }

        public void Toggle(int page, int index)
        {
            if (Completed || Page != page || (uint)index >= (uint)Item.Options.Count) return;
            Draft draft = drafts[Page];
            bool wasSelected = draft.Choices.Contains(index);
            if (!Item.Multiple) draft.Choices.Clear();
            if (wasSelected) draft.Choices.Remove(index);
            else
            {
                draft.Choices.Add(index);
                if (!Item.Multiple) draft.Text = "";
            }
            Changed?.Invoke();
        }

        public void Edit(int page, string text)
        {
            if (Completed || Page != page || Text == text || text.Length > AgentQuestionPrompt.MaxAnswerLength) return;
            drafts[Page].Text = text;
            if (!Item.Multiple && !string.IsNullOrWhiteSpace(text)) drafts[Page].Choices.Clear();
            Changed?.Invoke();
        }

        public void Back(int page)
        {
            if (Completed || page != Page || Page == 0) return;
            Page--;
            Changed?.Invoke();
        }

        public void Advance(int page)
        {
            if (!CanAdvance || page != Page) return;
            if (Page + 1 < Count) Page++;
            else
            {
                if (drafts.Any(draft => !draft.Ready)) return;
                if (!Prompt.TryAnswer([.. drafts.Select(draft => new AgentQuestionAnswer([.. draft.Choices], draft.Text))])) return;
                Completed = true;
            }
            Changed?.Invoke();
        }

        public void Skip()
        {
            if (Completed || !Prompt.Skip()) return;
            Expire();
        }

        internal void Expire()
        {
            Completed = true;
            Changed?.Invoke();
        }
    }

    /// <summary>只代表一个待确认的工具调用。旧窗口、重复点击、取消和工程切换都不能放行下一次请求。</summary>
    public sealed class WineFoxApproval
    {
        private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken cancellation;
        private readonly object? project;
        private readonly string sessionId;
        public string Tool { get; }
        public string Label { get; }
        public string Arguments { get; }
        public bool Completed => completion.Task.IsCompleted;
        internal Task<bool> Result => completion.Task;

        internal WineFoxApproval(AssistantStep step, CancellationToken token, string id, object? project)
        {
            cancellation = token;
            this.project = project;
            sessionId = id;
            Tool = step.ToolName;
            Label = string.IsNullOrWhiteSpace(step.Label)
                ? AssistantToolRegistry.TryGet(step.ToolName, out var tool) ? tool.Spec.Title : step.ToolName
                : step.Label;
            Arguments = step.Arguments.GetRawText();
        }

        internal bool IsCurrent(string id) => !cancellation.IsCancellationRequested &&
            id == sessionId && ReferenceEquals(project, DocManager.Inst.Project);

        internal void Complete(bool accepted) => completion.TrySetResult(accepted && !cancellation.IsCancellationRequested);
    }

    public sealed partial class WineFoxSession
    {
        private readonly SemaphoreSlim confirmationGate = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        public WineFoxQuestions? Questions { get; private set; }
        public WineFoxApproval? Approval { get; private set; }
        public bool NeedsAttention => Approval != null || Questions != null;
        internal event Action? RequestChanged;

        private void SetQuestion(AgentQuestionPrompt? prompt)
        {
            if (ReferenceEquals(Questions?.Prompt, prompt)) return;
            Questions?.Expire();
            Questions = prompt == null ? null : new WineFoxQuestions(prompt);
            RequestChanged?.Invoke();
        }

        /// <summary>主助手和子任务的确认按次排队。仅点击对应请求的允许按钮可以返回 true。</summary>
        internal async Task<bool> ConfirmAsync(AssistantStep step, CancellationToken cancellation)
        {
            if (disposed || cancellation.IsCancellationRequested) return false;
            using CancellationTokenSource ticket = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
            try
            {
                string id = Chat.SessionId;
                WineFoxApproval request = new(step, ticket.Token, id, DocManager.Inst.Project);
                await confirmationGate.WaitAsync(ticket.Token).ConfigureAwait(false);
                try
                {
                    using CancellationTokenRegistration registration = ticket.Token.Register(() => request.Complete(false));
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (disposed || !request.IsCurrent(Chat.SessionId) || request.Completed)
                        {
                            request.Complete(false);
                            return;
                        }
                        Approval = request;
                        RequestChanged?.Invoke();
                        Changed?.Invoke();
                    });
                    bool allowed = await request.Result.ConfigureAwait(false);
                    return allowed && !disposed && request.IsCurrent(Chat.SessionId);
                }
                finally
                {
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (disposed || Approval != request) return;
                            Approval = null;
                            RequestChanged?.Invoke();
                            Changed?.Invoke();
                        });
                    }
                    finally { confirmationGate.Release(); }
                }
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception error)
            {
                Log.Warning(error, "酒狐未完成工具确认，已拒绝本次调用");
                return false;
            }
        }

        /// <summary>从按钮闭包传入原始请求，避免旧事件确认刚到达的新操作。</summary>
        public void Decide(WineFoxApproval request, bool allow)
        {
            if (disposed || request != Approval || request.Completed) return;
            request.Complete(allow && request.IsCurrent(Chat.SessionId));
        }
    }
}
