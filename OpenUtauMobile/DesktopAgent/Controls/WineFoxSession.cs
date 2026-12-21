using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Controls
{
    /// <summary>输入栏和桌宠共用同一会话。状态气泡只显示当前操作，展开时才读取可见对话。</summary>
    public sealed partial class WineFoxSession : IDisposable
    {
        private static readonly string[] Costumes = ["store", "school", "spring", "hanfu", "kungfu", "maid", "magic"];
        private static readonly string[] Names = ["店员", "学院", "新年", "汉服", "功夫", "大正女仆", "魔法"];
        internal static int HelperLookCount => Costumes.Length + 2; // 子任务另有店员和女仆的蓝色变体。
        private readonly AssistantSidebarViewModel model;
        private readonly Action showAssistant;
        private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };
        private readonly DispatcherTimer waveEnd = new() { Interval = TimeSpan.FromMilliseconds(1010) };
        private string sessionId;
        private int costume;
        private bool disposed;
        private long waveUntil;
        private int greeting;
        internal const int SwitchFrames = 34;
        private const int SwitchDelay = 41;
        private const long SwitchDuration = SwitchFrames * SwitchDelay;
        private bool playing;
        private long transitionStart;
        private long transitionFrom;

        internal WineFoxSession(AssistantSidebarViewModel model, Action showAssistant)
        {
            this.model = model;
            this.showAssistant = showAssistant;
            sessionId = Chat.SessionId;
            SetQuestion(Chat.PendingQuestion);
            Chat.PropertyChanged += OnPropertyChanged;
            model.Transcribe.PropertyChanged += OnPropertyChanged;
            Chat.ContentChanged += ContentChanged;
            refresh.Tick += OnRefresh;
            waveEnd.Tick += EndWave;
            PlaybackManager.Inst.MasterPlaybackChanged += PlaybackChanged;
            playing = PlaybackManager.Inst.PlayingMaster;
            transitionFrom = playing ? SwitchDuration : 0;
            transitionStart = Environment.TickCount64;
        }

        private AssistantChatViewModel Chat => model.Chat;
        public event Action? Changed;
        public event Action? DockRequested;
        public bool IsDisposed => disposed;
        public bool IsDragging { get; private set; }
        public bool Expanded { get; private set; }
        public bool Working => !NeedsAttention && (Chat.IsRunning || model.Transcribe.IsRunning);
        public string CostumeName => Names[costume];
        public string SpriteKey => Costumes[costume];
        internal int Costume => costume;
        internal bool Playing => playing;
        public string Title => string.IsNullOrWhiteSpace(Chat.SessionTitle) ? "当前会话" : Chat.SessionTitle;
        public bool RequiresFullChat => !Chat.IsModelConfigured || Chat.Input.StartsWith('/');
        public string PrimaryAction => RequiresFullChat ? "打开助手" : Chat.IsRunning ? "排队" : "发送";

        /// <summary>只取公开状态，不把私有推理、诊断日志和输入正文放在桌面气泡上。</summary>
        public string Bubble
        {
            get
            {
                if (IsDragging) return "松手把我放在这里";
                if (Approval != null) return "需要你确认 · " + Clip(Approval.Label, 19);
                if (Questions != null) return Questions.Count > 1 ? $"有 {Questions.Count} 个问题等你回答" : "有个问题等你回答";
                if (Chat.IsRunning)
                {
                    string activity = Chat.StatusText.Trim();
                    if (activity.StartsWith("正在执行 ", StringComparison.Ordinal) ||
                        activity.StartsWith("正在准备", StringComparison.Ordinal) ||
                        activity.StartsWith("正在整理", StringComparison.Ordinal) ||
                        activity.StartsWith("第 ", StringComparison.Ordinal) && activity.Contains("正在思考"))
                        return Clip(activity, 38);
                    return "正在处理你的任务…";
                }
                if (model.Transcribe.IsRunning) return "正在从音频识别音符…";
                if (Environment.TickCount64 < waveUntil)
                    return (greeting % 3) switch { 1 => "在呢！", 2 => "今天写哪一段？", _ => "听到你啦！" };
                return "";
            }
        }

        /// <summary>共用输入栏草稿；待回答的问题单独保存，不覆盖尚未发送的消息。</summary>
        public string Draft
        {
            get => Chat.Input;
            set
            {
                if (!disposed && !NeedsAttention) Chat.Input = value;
            }
        }

        public string ContextHint => Chat.HasNoteAttachment ? Chat.NoteAttachmentLabel : Chat.HasQueue ? Chat.QueueText : "";

        public string Status => NeedsAttention || Working ? Bubble : "当前会话";

        public string Placeholder => "回复当前会话…";

        /// <summary>最多读取最近八条对话，避免把整段会话复制到悬浮窗。</summary>
        public string RecentMessages()
        {
            List<string> lines = [];
            for (int i = Chat.Messages.Count - 1; i >= 0 && lines.Count < 8; i--)
            {
                AssistantMessageViewModel item = Chat.Messages[i];
                if (!item.HasText || (!item.IsUser && !item.IsAssistant)) continue;
                lines.Add((item.IsUser ? "你  " : "助手  ") + Clip(item.Text, 650));
            }
            lines.Reverse();
            if (lines.Count == 0) lines.Add("还没有消息。可以直接告诉我想改哪一段。");
            if (ContextHint.Length > 0) lines.Add(Clip(ContextHint, 700));
            return string.Join("\n\n", lines);
        }

        private static string Clip(string text, int maximum)
        {
            if (text.Length <= maximum) return text;
            if (char.IsHighSurrogate(text[maximum - 1])) maximum--;
            return text[..maximum] + "…";
        }

        /// <summary>明确点击后通过原助手的发送、排队或提问接口提交，不代替用户确认工具操作。</summary>
        public bool Submit()
        {
            if (disposed || NeedsAttention || Chat.PendingQuestion != null || sessionId != Chat.SessionId) return false;
            if (!Chat.IsModelConfigured || !Chat.HasInput)
            {
                if (!Chat.IsModelConfigured || Chat.Input.StartsWith('/')) OpenAssistant();
                return false;
            }
            Chat.Send();
            Changed?.Invoke();
            return string.IsNullOrEmpty(Chat.Input);
        }

        public void OpenAssistant()
        {
            if (!disposed) showAssistant();
        }

        /// <summary>按需读取选中装扮的一张图集；始终使用应用资源，运行时不需要模型目录。</summary>
        public Stream OpenAtlas(bool standing, bool mixer)
        {
            string pose = mixer ? standing ? "standmix" : "mix" : standing ? "stand" : "desk";
            return AssetLoader.Open(new Uri($"avares://OpenUtauMobile/Assets/WineFox/{SpriteKey}-{pose}.png"));
        }

        public void NextCostume()
        {
            costume = (costume + 1) % Costumes.Length;
            Wave();
        }

        public void ReturnToDock() => DockRequested?.Invoke();

        public void Wave()
        {
            if (disposed) return;
            greeting++;
            waveUntil = Environment.TickCount64 + 1000;
            waveEnd.Stop();
            waveEnd.Start();
            Changed?.Invoke();
        }

        private void EndWave(object? sender, EventArgs args)
        {
            waveEnd.Stop();
            Changed?.Invoke();
        }

        public void Drag(bool active)
        {
            if (IsDragging == active) return;
            IsDragging = active;
            Changed?.Invoke();
        }

        private long SwitchPosition(long now) =>
            Math.Clamp(transitionFrom + (playing ? 1 : -1) * (now - transitionStart), 0L, SwitchDuration);

        /// <summary>播放状态可以由工作线程变更。快速切换时从当前帧逆转，循环播放不重放入场。</summary>
        private void PlaybackChanged()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (disposed) return;
                bool active = PlaybackManager.Inst.PlayingMaster;
                if (active == playing) return;
                long now = Environment.TickCount64;
                transitionFrom = SwitchPosition(now);
                transitionStart = now;
                playing = active;
                Changed?.Invoke();
            });
        }

        /// <summary>单调时钟驱动。按下一个帧边界调度，避免回调延迟累积后连续跳帧。</summary>
        public (int Frame, int DelayMs) Pose(bool standing)
        {
            long now = Environment.TickCount64;
            if (!ToolActivityMotion.Enabled)
            {
                if (playing) return (MixerOffset + SwitchFrames, 0);
                if (standing && IsDragging) return (128, 0);
                if (now < waveUntil) return (116, (int)Math.Max(1, waveUntil - now));
                return (Working ? 78 : 0, 0);
            }
            static (int, int) Cycle(long elapsed, int start, int count, int step) =>
                (start + (int)(elapsed / step % count), step - (int)(elapsed % step));
            long position = SwitchPosition(now);
            if (playing || position > 0)
            {
                if (position < SwitchDuration || !playing)
                {
                    int delay = playing ? SwitchDelay - (int)(position % SwitchDelay)
                        : 1 + (int)((position - 1) % SwitchDelay);
                    long step = playing ? position : position - 1;
                    return (MixerOffset + (int)(step / SwitchDelay), delay);
                }
                long elapsed = Math.Max(0, now - transitionStart - (SwitchDuration - transitionFrom));
                return Cycle(elapsed, MixerOffset + SwitchFrames, 38, 40);
            }
            if (standing && IsDragging) return Cycle(now, 128, 16, 47);
            if (now < waveUntil) return Cycle(now - waveUntil + 1000, 104, 24, 42);
            if (Working) return Cycle(now, 72, 32, 40);
            return Cycle(now, 0, 72, 45);
        }

        /// <summary>播放帧在独立图集中，空闲时无需把调音台贴图常驻内存。</summary>
        public const int MixerOffset = 144;

        /// <summary>帧边缘各留 4 像素透明隔离带。缩小及非整数缩放时不采到上行的电脑底边。</summary>
        public static (int X, int Y, int Width, int Height) FrameBounds(int frame, bool standing, bool mixer)
        {
            int columns = mixer ? 9 : standing ? 12 : 16;
            int width = standing ? 160 : 168, height = standing ? 220 : 140;
            return (frame % columns * (width + 8) + 4, frame / columns * (height + 8) + 4, width, height);
        }

        public void SetExpanded(bool value)
        {
            if (Expanded == value) return;
            Expanded = value;
            if (!value) refresh.Stop();
            Changed?.Invoke();
        }

        private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (disposed) return;
            if (e.PropertyName is nameof(AssistantChatViewModel.SessionId) or nameof(AssistantChatViewModel.PendingQuestion))
            {
                sessionId = Chat.SessionId;
                if (Approval != null && !Approval.IsCurrent(sessionId)) Approval.Complete(false);
                SetQuestion(Chat.PendingQuestion);
                Changed?.Invoke();
            }
            else if (e.PropertyName is nameof(AssistantChatViewModel.IsRunning) or nameof(AssistantChatViewModel.StatusText))
            {
                Changed?.Invoke();
            }
            else if (Expanded && e.PropertyName is (nameof(AssistantChatViewModel.Input)
                or nameof(AssistantChatViewModel.HasNoteAttachment) or nameof(AssistantChatViewModel.QueueText)
                or nameof(AssistantChatViewModel.IsModelConfigured) or nameof(AssistantChatViewModel.SessionTitle)))
            {
                ContentChanged(null, EventArgs.Empty);
            }
        }

        private void ContentChanged(object? sender, EventArgs args)
        {
            if (Expanded && !refresh.IsEnabled) refresh.Start();
        }

        private void OnRefresh(object? sender, EventArgs args)
        {
            refresh.Stop();
            if (!disposed && Expanded) Changed?.Invoke();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            PlaybackManager.Inst.MasterPlaybackChanged -= PlaybackChanged;
            lifetime.Cancel();
            Approval?.Complete(false);
            Questions?.Expire();
            RequestChanged = null;
            waveEnd.Stop();
            waveEnd.Tick -= EndWave;
            refresh.Stop();
            refresh.Tick -= OnRefresh;
            Chat.ContentChanged -= ContentChanged;
            Chat.PropertyChanged -= OnPropertyChanged;
            model.Transcribe.PropertyChanged -= OnPropertyChanged;
            Changed = null;
            DockRequested = null;
            Approval = null;
            Questions = null;
        }
    }
}
