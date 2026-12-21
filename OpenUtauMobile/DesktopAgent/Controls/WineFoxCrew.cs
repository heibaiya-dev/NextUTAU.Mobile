using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant;
using Serilog;

namespace OpenUtau.App.Controls
{
    /// <summary>每个在场的子任务持有独立外观和入场时刻。共用小图集与一个计时器，避免重复解码主角色。</summary>
    internal sealed class WineFoxCrew : Control, IDisposable
    {
        private sealed class Member(AssistantAgentViewModel agent, int look, long start)
        {
            internal AssistantAgentViewModel Agent { get; } = agent;
            internal int Look = look;
            internal long Start = start;
            internal long Leaving;
        }

        private readonly WineFoxSession session;
        private readonly AssistantSidebarViewModel model;
        private readonly List<Member> members = [];
        private readonly HashSet<AssistantAgentViewModel> watched = [];
        private readonly DispatcherTimer timer = new();
        private Visual[] ancestors = [];
        private Bitmap? atlas;
        private bool loading, attached, disposed;
        private double limit = 160;
        private int leader;
        private bool playing;

        internal WineFoxCrew(WineFoxSession session, AssistantSidebarViewModel model)
        {
            this.session = session;
            this.model = model;
            leader = session.Costume;
            playing = session.Playing;
            ClipToBounds = true;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.LowQuality);
            VerticalAlignment = VerticalAlignment.Bottom;
            HorizontalAlignment = HorizontalAlignment.Left;
            Height = 56;
            Width = 0;
            timer.Tick += Frame;
            session.Changed += SessionChanged;
            model.Agents.Agents.CollectionChanged += TasksChanged;
            Reconcile();
        }

        internal void Resize(double width, double height)
        {
            limit = Math.Max(0, width);
            Height = Math.Min(64, height);
            SetWidth();
        }

        private void SetWidth()
        {
            Width = Math.Min(limit, members.Count * Height * 1.17);
            IsVisible = members.Count > 0;
            IsHitTestVisible = members.Count > 0;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            attached = true;
            ancestors = [.. this.GetVisualAncestors()];
            foreach (Visual node in ancestors) node.PropertyChanged += VisibilityChanged;
            Refresh();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Unwatch();
            base.OnDetachedFromVisualTree(e);
        }

        private void Unwatch()
        {
            attached = false;
            foreach (Visual node in ancestors) node.PropertyChanged -= VisibilityChanged;
            ancestors = [];
            Refresh();
        }

        private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) Refresh();
        }

        private void SessionChanged()
        {
            if (leader != session.Costume)
            {
                leader = session.Costume;
                Reconcile();
            }
            if (playing != session.Playing)
            {
                playing = session.Playing;
                Refresh();
            }
        }

        private void TasksChanged(object? sender, NotifyCollectionChangedEventArgs e) => Reconcile();

        private void TaskChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AssistantAgentViewModel.StatusText)) Reconcile();
        }

        private int FreeLook()
        {
            int count = WineFoxSession.HelperLookCount;
            for (int i = 1; i < count; i++)
            {
                int look = (leader + i) % count;
                if (members.TrueForAll(member => member.Look != look)) return look;
            }
            return (leader + 1) % count;
        }

        /// <summary>只在任务集合、状态或主皮肤改变时更新，不在每个流式文本事件中遍历任务。</summary>
        private void Reconcile()
        {
            if (disposed) return;
            long now = Environment.TickCount64;
            bool animate = attached && ToolActivityMotion.Enabled;
            foreach (AssistantAgentViewModel old in watched) old.PropertyChanged -= TaskChanged;
            watched.Clear();
            foreach (AssistantAgentViewModel agent in model.Agents.Agents)
            {
                if (agent.Source.IsFinished || agent.Source.SessionId != model.Chat.SessionId) continue;
                watched.Add(agent);
                agent.PropertyChanged += TaskChanged;
            }
            for (int i = members.Count - 1; i >= 0; i--)
            {
                Member member = members[i];
                if (watched.Contains(member.Agent)) member.Leaving = 0;
                else if (!animate || member.Agent.Source.SessionId != model.Chat.SessionId) members.RemoveAt(i);
                else if (member.Leaving == 0) member.Leaving = now;
            }
            foreach (Member member in members)
            {
                if (member.Look == leader) member.Look = FreeLook();
            }
            int delay = 0;
            foreach (AssistantAgentViewModel agent in watched.OrderBy(a => a.Source.State == SubAgentState.Queued)
                         .ThenBy(a => a.Source.CreatedAt))
            {
                if (members.Exists(member => member.Agent == agent)) continue;
                // 给主酒狐保留自己的装扮，额外排队任务仍可在任务中心查看。
                if (members.Count >= WineFoxSession.HelperLookCount - 1) break;
                members.Add(new Member(agent, FreeLook(), animate ? now + delay : now - 500));
                delay += 85;
            }
            ToolTip.SetTip(this, watched.Count == 0 ? null :
                string.Join("\n", watched.Take(WineFoxSession.HelperLookCount - 1).Select(a => $"{a.Title} · {a.StatusText}")));
            SetWidth();
            Refresh();
        }

        private bool VisibleNow()
        {
            if (!attached || disposed || members.Count == 0) return false;
            foreach (Visual parent in ancestors)
            {
                if (!parent.IsVisible || parent is Window { WindowState: WindowState.Minimized }) return false;
            }
            return true;
        }

        private void Refresh()
        {
            if (!VisibleNow())
            {
                timer.Stop();
                atlas?.Dispose();
                atlas = null;
                return;
            }
            if (atlas == null && !loading) _ = LoadAsync();
            Frame(null, EventArgs.Empty);
        }

        private async Task LoadAsync()
        {
            loading = true;
            try
            {
                using Stream input = AssetLoader.Open(new Uri("avares://OpenUtauMobile/Assets/WineFox/helpers.png"));
                Bitmap image = await Task.Run(() => new Bitmap(input));
                if (!VisibleNow()) { image.Dispose(); return; }
                atlas = image;
                InvalidateVisual();
            }
            catch (Exception error) { Log.Warning(error, "酒狐子任务图集读取失败"); }
            finally { loading = false; }
        }

        private void Frame(object? sender, EventArgs e)
        {
            long now = Environment.TickCount64;
            bool animate = ToolActivityMotion.Enabled;
            bool transition = false, removed = false;
            for (int i = members.Count - 1; i >= 0; i--)
            {
                Member member = members[i];
                if (member.Leaving != 0 && (!animate || now - member.Leaving > 220))
                {
                    members.RemoveAt(i);
                    removed = true;
                }
                else if (member.Leaving != 0 || now - member.Start < 480) transition = true;
            }
            if (removed) { Reconcile(); return; }
            InvalidateVisual();
            if (!animate || !VisibleNow()) { timer.Stop(); return; }
            int mixer = session.Pose(false).Frame - WineFoxSession.MixerOffset;
            bool switching = mixer is >= 0 and < WineFoxSession.SwitchFrames;
            TimeSpan interval = TimeSpan.FromMilliseconds(transition ? 25 : switching ? 40 : 64);
            if (timer.Interval != interval) timer.Interval = interval;
            if (!timer.IsEnabled) timer.Start();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (members.Count == 0 || atlas == null || Bounds.Width <= 0) return;
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
            long now = Environment.TickCount64;
            bool animate = ToolActivityMotion.Enabled;
            double stride = Bounds.Width / members.Count;
            double width = Math.Min(Height * 1.2, stride * (members.Count > 1 ? 1.19 : 1));
            double height = width / 1.2;
            int mixer = session.Pose(false).Frame - WineFoxSession.MixerOffset;
            for (int i = 0; i < members.Count; i++)
            {
                Member member = members[i];
                double t = animate ? Math.Clamp((now - member.Start) / 460d, 0, 1) : 1;
                double y = height * (1 - t) * (1 - t) * (1 - 3.35 * t);
                if (member.Leaving > 0) y += height * Math.Pow(Math.Clamp((now - member.Leaving) / 215d, 0, 1), 2);
                // 每套 64 帧，最后 20 帧与主酒狐共用切换进度。透明边只参与滤波，不占布局。
                int phase = animate ? (int)((now / 80 + i * 5) % 16) : 0;
                int frame = mixer switch
                {
                    < 0 => member.Agent.Source.State == SubAgentState.Running ? 12 + phase :
                        animate ? (int)((now / 270 + i * 3) % 12) : 0,
                    < WineFoxSession.SwitchFrames => 44 + (int)Math.Round(mixer * 19d / (WineFoxSession.SwitchFrames - 1)),
                    _ => 28 + (animate ? (int)((now / 95 + i * 5) % 16) : 0),
                };
                int cell = member.Look * 64 + frame;
                Rect src = new(cell % 24 * 86 + 4, cell / 24 * 73 + 4, 78, 65);
                double x = members.Count == 1 ? 0 : i * (Bounds.Width - width) / (members.Count - 1);
                context.DrawImage(atlas, src, new Rect(x, Bounds.Height - height + y, width, height));
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (members.Count == 0) return;
            model.IsTaskCenterOpen = true;
            e.Handled = true;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            model.Agents.Agents.CollectionChanged -= TasksChanged;
            session.Changed -= SessionChanged;
            foreach (AssistantAgentViewModel vm in watched) vm.PropertyChanged -= TaskChanged;
            watched.Clear();
            members.Clear();
            Unwatch();
            timer.Tick -= Frame;
        }
    }
}
