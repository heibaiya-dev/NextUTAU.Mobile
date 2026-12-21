using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenUtau.App.Controls
{
    /// <summary>完整展示工具标识和实参。允许按钮始终需要一次明确点击，返回和 Esc 不会批准。</summary>
    internal sealed class WineFoxApprovalCard : Border
    {
        private readonly ScrollViewer content;
        private readonly Button deny;
        internal WineFoxApproval Request { get; }

        internal WineFoxApprovalCard(WineFoxSession session, WineFoxApproval request)
        {
            Request = request;
            CornerRadius = new CornerRadius(14);
            Padding = new Thickness(12, 10);
            Background = new SolidColorBrush(Color.FromArgb(22, 230, 151, 34));
            BorderBrush = new SolidColorBrush(Color.FromArgb(106, 230, 151, 34));
            BorderThickness = new Thickness(1);
            Grid grid = new() { RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), RowSpacing = 7 };
            grid.Children.Add(new TextBlock
            {
                Text = "酒狐 · 确认工具调用", FontWeight = FontWeight.SemiBold, FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            StackPanel details = new() { Spacing = 5 };
            details.Children.Add(new TextBlock { Text = request.Label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (request.Tool != request.Label)
                details.Children.Add(new SelectableTextBlock { Text = request.Tool, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            details.Children.Add(new SelectableTextBlock
            {
                Text = request.Arguments, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            });
            content = new ScrollViewer
            {
                Content = details, MaxHeight = 140, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            Grid.SetRow(content, 1);
            grid.Children.Add(content);
            Grid choices = new() { ColumnDefinitions = new ColumnDefinitions("*,1.4*"), ColumnSpacing = 8 };
            deny = new Button { Content = "拒绝", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, MinHeight = 38, CornerRadius = new CornerRadius(10) };
            Button allow = new() { Content = "仅允许本次", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, MinHeight = 38, CornerRadius = new CornerRadius(10) };
            allow.Classes.Add("accent");
            Grid.SetColumn(allow, 1);
            choices.Children.Add(deny);
            choices.Children.Add(allow);
            Grid.SetRow(choices, 2);
            grid.Children.Add(choices);
            Child = grid;
            void Decide(bool accepted)
            {
                if (!IsEnabled || request.Completed) return;
                IsEnabled = false;
                session.Decide(request, accepted);
            }
            allow.Click += (_, _) => Decide(true);
            deny.Click += (_, _) => Decide(false);
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                Decide(false);
                e.Handled = true;
            };
        }

        internal void SizeForSidebar(double height) => content.MaxHeight = Math.Clamp((height - 280) * .54, 56, 195);
        internal void FocusDeny() => deny.Focus();
    }
}
