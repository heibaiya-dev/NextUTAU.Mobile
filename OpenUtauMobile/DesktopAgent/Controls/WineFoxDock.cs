using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using Serilog;

namespace OpenUtau.App.Controls
{
    /// <summary>输入栏上沿是桌面。只捕获酒狐本身的按键，不影响输入、滚动和发送。</summary>
    public sealed class WineFoxDock : IDisposable
    {
        /// <summary>由 Android 宿主提供系统悬浮窗。只有明确拖出或选择桌宠才进入权限流程。</summary>
        public static Func<WineFoxSession, PixelPoint, Task<IDisposable?>>? OpenOverlayAsync { get; set; }

        private readonly WineFoxSession session;
        internal WineFoxSession Session => session;
        internal bool Floating => desktop != null || overlay != null;
        private readonly AssistantSidebarViewModel model;
        private readonly Grid desk;
        private readonly Border bubble;
        private readonly TextBlock label;
        private readonly Button recall;
        private readonly WineFoxSprite sprite;
        private readonly WineFoxCrew crew;
        private readonly DispatcherTimer feedback = new() { Interval = TimeSpan.FromMilliseconds(1300) };
        private IPointer? pointer;
        private Point start;
        private long pressedAt;
        private bool moving, opening, disposed;
        private WineFoxDesktop? desktop;
        private IDisposable? overlay;
        private WineFoxSprite? ghost;
        private OverlayLayer? layer;
        private string? hint;

        internal WineFoxDock(AssistantSidebarViewModel model, Grid desk, Grid seat, Grid crewSeat, Border bubble,
            TextBlock label, Button recall, Action showAssistant)
        {
            this.model = model;
            this.desk = desk;
            this.bubble = bubble;
            this.label = label;
            this.recall = recall;
            session = new WineFoxSession(model, showAssistant);
            crew = new WineFoxCrew(session, model);
            crewSeat.Children.Add(crew);
            sprite = new WineFoxSprite(session, false) { Width = 96, Height = 80, Focusable = true };
            seat.Children.Add(sprite);
            Avalonia.Automation.AutomationProperties.SetName(sprite, "酒狐");
            Avalonia.Automation.AutomationProperties.SetHelpText(sprite, "拖出输入栏变成桌宠，右键或触屏长按换装");
            sprite.PointerPressed += Pressed;
            sprite.PointerMoved += Moved;
            sprite.PointerReleased += Released;
            sprite.PointerCaptureLost += CaptureLost;
            sprite.KeyDown += Key;
            recall.Click += Recall;
            bubble.PointerPressed += OpenBubble;
            session.DockRequested += Dock;
            session.Changed += Update;
            feedback.Tick += (_, _) => { feedback.Stop(); hint = null; Update(); };
            Update();
        }

        /// <summary>键盘或问答卡压缩编辑区域时缩小酒狐，保留完整文本栏宽度。</summary>
        internal void Resize(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            double size = Math.Clamp(Math.Min(width * .222, (height - 220) * .205), 38, 92);
            sprite.Width = Math.Round(size * 1.2);
            sprite.Height = Math.Round(size);
            crew.Resize(Math.Min(width * .41, Math.Max(40, width - sprite.Width - 154)), size * .77);
            label.MaxLines = size < 54 ? 1 : 2;
        }

        private void Update()
        {
            if (disposed) return;
            string text = session.NeedsAttention ? session.Bubble : hint ?? (session.Working || session.IsDragging
                ? session.Bubble : model.Chat.StatusText.Length > 0 ? model.Chat.StatusText : session.Bubble);
            if (label.Text != text) label.Text = text;
            bubble.IsVisible = text.Length > 0;
            bool floating = desktop != null || overlay != null;
            // 拖动途中保留原控件的指针捕获，完成后才切换为召回按钮。
            sprite.Opacity = moving ? .22 : 1;
            sprite.IsVisible = !floating || pointer != null;
            recall.IsVisible = floating && pointer == null;
        }

        private void OpenBubble(object? sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(bubble).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            session.OpenAssistant();
        }

        private void Greet(string? message = null)
        {
            hint = message;
            session.Wave();
            feedback.Stop();
            feedback.Start();
        }

        private async void Key(object? sender, KeyEventArgs e)
        {
            if (e.Key is not (Avalonia.Input.Key.Space or Avalonia.Input.Key.Enter)) return;
            e.Handled = true;
            if (e.Key == Avalonia.Input.Key.Space) Greet();
            else await FloatAsync(sprite.PointToScreen(new Point(sprite.Bounds.Width / 2, sprite.Bounds.Height / 2)));
        }

        private void Pressed(object? sender, PointerPressedEventArgs e)
        {
            if (disposed || opening || pointer != null) return;
            var state = e.GetCurrentPoint(sprite).Properties;
            if (state.IsRightButtonPressed)
            {
                session.NextCostume();
                Greet(session.CostumeName + "酒狐");
                e.Handled = true;
                return;
            }
            if (!state.IsLeftButtonPressed && e.Pointer.Type == PointerType.Mouse) return;
            start = e.GetPosition(sprite);
            pressedAt = Environment.TickCount64;
            pointer = e.Pointer;
            pointer.Capture(sprite);
            e.PreventGestureRecognition();
            e.Handled = true;
        }

        private void Moved(object? sender, PointerEventArgs e)
        {
            if (pointer != e.Pointer || disposed) return;
            Point at = e.GetPosition(sprite);
            if (!moving && double.Hypot(at.X - start.X, at.Y - start.Y) < (pointer.Type == PointerType.Touch ? 10 : 5)) return;
            if (!moving)
            {
                moving = true;
                hint = null;
                session.Drag(true);
            }
            PixelPoint screen = sprite.PointToScreen(at);
            if (TopLevel.GetTopLevel(sprite) is Window)
            {
                if (!OverDesk(screen))
                {
                    try
                    {
                        desktop ??= new WineFoxDesktop(session, OverDesk, desk);
                        desktop.Follow(screen);
                    }
                    catch (Exception error)
                    {
                        Log.Warning(error, "WineFox window unavailable");
                        Dock();
                    }
                }
                else if (desktop != null)
                {
                    desktop.Dispose();
                    desktop = null;
                }
            }
            if (desktop == null) MoveGhost(e);
            else ClearGhost();
            e.Handled = true;
        }

        private void MoveGhost(PointerEventArgs e)
        {
            layer ??= OverlayLayer.GetOverlayLayer(sprite);
            if (layer == null) return;
            if (ghost == null)
            {
                ghost = new WineFoxSprite(session, true) { Width = 100, Height = 138, IsHitTestVisible = false };
                layer.Children.Add(ghost);
            }
            Point at = e.GetPosition(layer);
            Canvas.SetLeft(ghost, at.X - 50);
            Canvas.SetTop(ghost, at.Y - 45);
        }

        private void ClearGhost()
        {
            if (ghost != null)
            {
                layer?.Children.Remove(ghost);
                ghost.Dispose();
                ghost = null;
            }
            layer = null;
        }

        private bool OverDesk(PixelPoint screen)
        {
            if (!desk.IsEffectivelyVisible || TopLevel.GetTopLevel(desk) == null) return false;
            if (TopLevel.GetTopLevel(desk) is Window { WindowState: WindowState.Minimized }) return false;
            return new Rect(desk.Bounds.Size).Inflate(4).Contains(desk.PointToClient(screen));
        }

        private async void Released(object? sender, PointerReleasedEventArgs e)
        {
            if (pointer != e.Pointer || disposed) return;
            e.Handled = true;
            PixelPoint screen = sprite.PointToScreen(e.GetPosition(sprite));
            bool detach = moving && !OverDesk(screen);
            bool click = !moving;
            Release();
            if (detach) await FloatAsync(screen);
            else if (!click) Dock();
            else if (e.Pointer.Type == PointerType.Touch && Environment.TickCount64 - pressedAt >= 540)
            {
                session.NextCostume();
                Greet(session.CostumeName + "酒狐");
            }
            else
            {
                Greet();
                session.OpenAssistant();
            }
        }

        private void Release()
        {
            IPointer? held = pointer;
            pointer = null;
            moving = false;
            if (held?.Captured == sprite) held.Capture(null);
            session.Drag(false);
            ClearGhost();
            Update();
        }

        private void CaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (pointer == null) return;
            Release();
            Dock();
        }

        private async Task FloatAsync(PixelPoint screen)
        {
            if (disposed || opening) return;
            opening = true;
            try
            {
                if (TopLevel.GetTopLevel(desk) is Window)
                {
                    desktop ??= new WineFoxDesktop(session, OverDesk, desk);
                    desktop.Follow(screen);
                }
                else if (OpenOverlayAsync is { } open)
                {
                    IDisposable? next = await open(session, screen);
                    if (disposed) { next?.Dispose(); return; }
                    overlay = next;
                    if (overlay == null) Greet("未开启悬浮窗，我先留在这里。");
                }
                else
                {
                    Greet("此设备不支持系统悬浮窗。");
                }
            }
            catch (Exception error)
            {
                Log.Warning(error, "Could not open WineFox");
                Dock();
                Greet("没能打开桌宠，稍后再试。");
            }
            finally
            {
                opening = false;
                Update();
            }
        }

        private void Recall(object? sender, RoutedEventArgs args) => Dock();

        private void Dock()
        {
            WineFoxDesktop? window = desktop;
            IDisposable? native = overlay;
            desktop = null;
            overlay = null;
            native?.Dispose();
            window?.Dispose();
            session.SetExpanded(false);
            Update();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            feedback.Stop();
            session.Changed -= Update;
            session.DockRequested -= Dock;
            recall.Click -= Recall;
            bubble.PointerPressed -= OpenBubble;
            Release();
            Dock();
            sprite.Dispose();
            crew.Dispose();
            session.Dispose();
        }
    }
}
