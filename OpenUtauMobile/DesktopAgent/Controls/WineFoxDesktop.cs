using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.Views;

namespace OpenUtau.App.Controls
{
    /// <summary>不设置 Owner，主窗口最小化时继续显示。应用结束时由侧栏会话显式关闭。</summary>
    internal sealed class WineFoxDesktop : IDisposable
    {
        private const int Width = 168;
        private const int Height = 238;
        private readonly WineFoxSession session;
        private readonly Func<PixelPoint, bool> overDesk;
        private readonly Grid desk;
        private readonly WineFoxSprite sprite;
        private readonly Window pet;
        private readonly TextBlock bubbleText = new()
        {
            FontSize = 12, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White,
        };
        private readonly Border bubble;
        private Window? chatWindow;
        private TextBox? input;
        private SelectableTextBlock? history;
        private ScrollViewer? scroller;
        private Button? submit;
        private Button? outfit;
        private TextBlock? heading;
        private ContentControl? requestHost;
        private object? displayedRequest;
        private IPointer? pointer;
        private PixelPoint press, origin;
        private bool moved, updating, disposed;

        internal WineFoxDesktop(WineFoxSession session, Func<PixelPoint, bool> overDesk, Grid desk)
        {
            this.session = session;
            this.overDesk = overDesk;
            this.desk = desk;
            sprite = new WineFoxSprite(session, true)
            {
                Width = 133, Height = 182, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            bubble = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(246, 46, 49, 63)),
                CornerRadius = new CornerRadius(15, 15, 15, 4), Padding = new Thickness(11, 7),
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center,
                Child = bubbleText, MaxWidth = Width - 4,
            };
            Grid surface = new() { RowDefinitions = new RowDefinitions("*,182") };
            Grid.SetRow(sprite, 1);
            surface.Children.Add(bubble);
            surface.Children.Add(sprite);
            pet = FloatingWindow("酒狐", Width, Height, false);
            pet.Content = surface;
            pet.Closed += Closed;
            sprite.PointerPressed += Pressed;
            sprite.PointerMoved += Moved;
            sprite.PointerReleased += Released;
            sprite.PointerCaptureLost += (_, _) => EndDrag();
            bubble.PointerPressed += (_, e) => { e.Handled = true; ToggleChat(); };
            session.Changed += Update;
            Update();
        }

        private static Window FloatingWindow(string title, double width, double height, bool activate) => new()
        {
            Title = title, Width = width, Height = height, Topmost = true,
            WindowDecorations = WindowDecorations.None, ShowInTaskbar = false, ShowActivated = activate,
            WindowStartupLocation = WindowStartupLocation.Manual, Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            CanResize = false, CanMinimize = false, CanMaximize = false,
        };

        internal void Follow(PixelPoint point)
        {
            if (disposed) return;
            double scale = pet.Screens.ScreenFromPoint(point)?.Scaling ?? pet.RenderScaling;
            MoveInside(new PixelPoint(point.X - (int)(Width * scale / 2), point.Y - (int)(101 * scale)), point);
            if (!pet.IsVisible)
            {
                pet.Show();
                pet.Screens.Changed += ScreensChanged;
            }
        }

        private void ScreensChanged(object? sender, EventArgs args) => MoveInside(pet.Position, pet.Position);

        /// <summary>坐标均为物理像素，按所在显示器的缩放和工作区夹紧，支持负坐标副屏。</summary>
        private void MoveInside(PixelPoint at, PixelPoint reference)
        {
            var screen = pet.Screens.ScreenFromPoint(reference) ?? pet.Screens.Primary;
            if (screen == null) { pet.Position = at; return; }
            PixelRect area = screen.WorkingArea;
            double scale = screen.Scaling;
            int x = Math.Clamp(at.X, area.X, Math.Max(area.X, area.Right - (int)Math.Ceiling(Width * scale)));
            int y = Math.Clamp(at.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Ceiling(Height * scale)));
            pet.Position = new PixelPoint(x, y);
            if (chatWindow == null) return;
            int w = (int)Math.Ceiling(chatWindow.Width * scale);
            int h = (int)Math.Ceiling(chatWindow.Height * scale);
            int left = x >= area.X + w ? x - w : x + (int)(Width * scale);
            chatWindow.Position = new PixelPoint(Math.Clamp(left, area.X, Math.Max(area.X, area.Right - w)),
                Math.Clamp(y + (int)(Height * scale) - h, area.Y, Math.Max(area.Y, area.Bottom - h)));
        }

        private void Pressed(object? sender, PointerPressedEventArgs e)
        {
            if (pointer != null) return;
            if (e.GetCurrentPoint(sprite).Properties.IsRightButtonPressed)
            {
                session.NextCostume();
                e.Handled = true;
                return;
            }
            if (!e.GetCurrentPoint(sprite).Properties.IsLeftButtonPressed) return;
            press = sprite.PointToScreen(e.GetPosition(sprite));
            origin = pet.Position;
            pointer = e.Pointer;
            moved = false;
            pointer.Capture(sprite);
            e.Handled = true;
        }

        private void Moved(object? sender, PointerEventArgs e)
        {
            if (pointer != e.Pointer) return;
            PixelPoint current = sprite.PointToScreen(e.GetPosition(sprite));
            int dx = current.X - press.X, dy = current.Y - press.Y;
            if (!moved && Math.Abs(dx) + Math.Abs(dy) < 6 * pet.RenderScaling) return;
            if (!moved)
            {
                moved = true;
                session.Drag(true);
            }
            MoveInside(new PixelPoint(origin.X + dx, origin.Y + dy), current);
            e.Handled = true;
        }

        private void Released(object? sender, PointerReleasedEventArgs e)
        {
            if (pointer != e.Pointer) return;
            PixelPoint point = sprite.PointToScreen(e.GetPosition(sprite));
            bool drag = moved;
            EndDrag();
            e.Handled = true;
            if (drag)
            {
                if (overDesk(point)) session.ReturnToDock();
                return;
            }
            session.Wave();
            ToggleChat();
        }

        private void EndDrag()
        {
            IPointer? held = pointer;
            pointer = null;
            if (held?.Captured == sprite) held.Capture(null);
            if (moved) session.Drag(false);
            moved = false;
        }

        private static Button MakeButton(string label, Action clicked)
        {
            Button button = new()
            {
                Content = label, CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 6),
                HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12,
            };
            button.Click += (_, _) => clicked();
            return button;
        }

        /// <summary>小窗仅在用户点击时显示，沿用当前对话和草稿，停止更新后不再占用计时器。</summary>
        private void ToggleChat()
        {
            if (disposed) return;
            if (chatWindow != null) { chatWindow.Close(); return; }
            Window window = FloatingWindow("酒狐 · 当前会话", 324, 356, true);
            chatWindow = window;
            window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            // 独立窗口不继承助手侧栏的局部图标资源，复用原问题卡的两个图标。
            if (desk.TryFindResource("AgentIconQuestion", out var question) && question is Geometry questionIcon)
                window.Resources["AgentIconQuestion"] = questionIcon;
            if (desk.TryFindResource("AgentIconClose", out var closeIcon) && closeIcon is Geometry closeGeometry)
                window.Resources["AgentIconClose"] = closeGeometry;
            window.Resources["AgentSurfaceBrush"] = new SolidColorBrush(Color.FromRgb(39, 42, 54));
            window.Resources["AgentStrokeBrush"] = new SolidColorBrush(Color.FromRgb(84, 89, 104));
            window.Resources["AgentDividerBrush"] = new SolidColorBrush(Color.FromRgb(84, 89, 104));
            window.Resources["AgentHoverBrush"] = new SolidColorBrush(Color.FromRgb(62, 66, 82));
            window.Resources["AgentAccentSoftBrush"] = new SolidColorBrush(Color.FromRgb(52, 72, 104));
            window.Resources["AgentAccentBrush"] = new SolidColorBrush(Color.FromRgb(172, 210, 255));
            Grid card = new() { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 9 };
            Grid header = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            heading = new TextBlock
            {
                FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Button close = MakeButton("收起", window.Close);
            Grid.SetColumn(close, 1);
            header.Children.Add(heading);
            header.Children.Add(close);
            card.Children.Add(header);
            history = new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(235, 237, 246)),
            };
            scroller = new ScrollViewer { Content = history };
            Grid.SetRow(scroller, 1);
            card.Children.Add(scroller);
            input = new TextBox
            {
                TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 44, MaxHeight = 82,
                MaxLength = 20000, FontSize = 13, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(12),
            };
            input.TextChanged += (_, _) =>
            {
                if (!updating && chatWindow == window && input != null) session.Draft = input.Text ?? "";
            };
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { Send(); e.Handled = true; }
            };
            Grid.SetRow(input, 2);
            card.Children.Add(input);
            requestHost = new ContentControl
            {
                IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            Grid.SetRow(requestHost, 1);
            Grid.SetRowSpan(requestHost, 2);
            card.Children.Add(requestHost);
            StackPanel actions = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
            outfit = MakeButton("换装", session.NextCostume);
            actions.Children.Add(outfit);
            actions.Children.Add(MakeButton("停靠", session.ReturnToDock));
            actions.Children.Add(MakeButton("会话", () => { window.Close(); session.OpenAssistant(); }));
            submit = MakeButton("发送", Send);
            actions.Children.Add(submit);
            Grid.SetRow(actions, 3);
            card.Children.Add(actions);
            window.Content = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(39, 42, 54)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(79, 84, 103)), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(20), Padding = new Thickness(14), Child = card,
            };
            window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
            window.Closed += (_, _) =>
            {
                chatWindow = null;
                input = null;
                history = null;
                scroller = null;
                submit = outfit = null;
                heading = null;
                requestHost = null;
                displayedRequest = null;
                session.SetExpanded(false);
            };
            session.SetExpanded(true);
            MoveInside(pet.Position, pet.Position);
            window.Show();
            if (!session.NeedsAttention) input?.Focus();
        }

        private void Send()
        {
            if (input == null || session.NeedsAttention) return;
            session.Draft = input.Text ?? "";
            if (session.RequiresFullChat)
            {
                chatWindow?.Close();
                session.OpenAssistant();
                return;
            }
            session.Submit();
            Update();
        }

        private void Update()
        {
            if (disposed) return;
            string message = session.Bubble;
            bubbleText.Text = message;
            bubble.IsVisible = message.Length != 0;
            if (chatWindow == null || input == null || history == null || scroller == null) return;
            heading!.Text = session.Approval != null ? "需要你的确认" :
                session.Questions != null ? "酒狐 · 助手提问" : session.Title;
            object? request = (object?)session.Approval ?? session.Questions;
            if (!ReferenceEquals(request, displayedRequest))
            {
                displayedRequest = request;
                requestHost!.IsVisible = request != null;
                scroller.IsVisible = input.IsVisible = submit!.IsVisible = request == null;
                if (session.Approval is { } approval)
                {
                    WineFoxApprovalCard review = new(session, approval);
                    review.SizeForSidebar(510);
                    requestHost.Content = review;
                }
                else if (session.Questions is { } form)
                {
                    AssistantQuestionCard card = new(form);
                    card.SizeForSidebar(488);
                    requestHost.Content = card;
                }
                else requestHost.Content = null;
            }
            if (request != null) return;
            submit!.Content = session.PrimaryAction;
            ToolTip.SetTip(outfit!, session.CostumeName + " · 点击换装");
            input.PlaceholderText = session.Placeholder;
            if (input.Text != session.Draft)
            {
                updating = true;
                input.Text = session.Draft;
                input.CaretIndex = session.Draft.Length;
                updating = false;
            }
            string text = session.RecentMessages();
            if (history.Text == text) return;
            bool follow = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y < 24;
            history.Text = text;
            if (follow) Dispatcher.UIThread.Post(() => scroller?.ScrollToEnd(), DispatcherPriority.Loaded);
        }

        private void Closed(object? sender, EventArgs args)
        {
            if (!disposed) session.ReturnToDock();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            session.Changed -= Update;
            pet.Screens.Changed -= ScreensChanged;
            EndDrag();
            sprite.Dispose();
            chatWindow?.Close();
            pet.Closed -= Closed;
            if (pet.IsVisible) pet.Close();
        }
    }
}
