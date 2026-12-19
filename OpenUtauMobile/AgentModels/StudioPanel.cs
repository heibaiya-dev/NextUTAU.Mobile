using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using ReactiveUI;

namespace OpenUtauMobile.AgentModels;

/// <summary>共用移动端可滚动的设置面板，所有异步操作串行执行，出错时保留草稿。</summary>
public abstract class StudioPanel : PopupDialogControl
{
    private sealed class State : PopupViewModelBase;
    private readonly State state = new();
    protected override PopupDialogWidthPreset WidthPreset => PopupDialogWidthPreset.Wide;
    protected readonly StackPanel Body = new() { Spacing = 12, Margin = new Thickness(18, 2, 18, 16) };
    protected readonly TextBlock Status = Text("", 13);
    private readonly ScrollViewer scroll;
    private bool working;
    protected StudioPanel(string title)
    {
        Classes.Add("PopupDialogRoot"); Classes.Add("DialogHeightExpanded");
        scroll = new ScrollViewer { Content = Body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Status.Margin = new Thickness(18, 0, 18, 12);
        Status.IsVisible = false;
        Content = new DialogShell { Header = title, Content = scroll, Footer = Status,
            CloseCommand = ReactiveCommand.Create(state.RequestBack) };
    }
    protected Task Open() => PopupService.Show<object>(this, state);
    protected void Top() => scroll.ScrollToHome();
    protected void Info(string message) { Status.IsVisible = message.Length > 0; Status.Text = message; }
    protected static TextBlock Text(string text, double size = 14, bool bold = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
    };
    protected static TextBox Field(string value, string hint, bool password = false) => new()
    {
        Text = value, PlaceholderText = hint, MinHeight = 45, PasswordChar = password ? '●' : '\0',
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    protected static CheckBox Check(string text, bool value) => new() { Content = Text(text), IsChecked = value, MinHeight = 40 };
    protected static ComboBox Choices(string[] values, int index) => new() { ItemsSource = values, SelectedIndex = index,
        HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
    protected static Grid Row(params Control[] items)
    {
        Grid result = new() { ColumnSpacing = 8 };
        for (int i=0; i<items.Length; i++) {
            result.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Grid.SetColumn(items[i], i); result.Children.Add(items[i]);
        }
        return result;
    }
    protected void Add(params Control[] items) { foreach (var item in items) Body.Children.Add(item); }
    protected Button Action(string label, Action callback, bool primary = false) =>
        ButtonFor(label, () => { callback(); return Task.CompletedTask; }, primary);
    protected Button ButtonFor(string label, Func<Task> callback, bool primary = false)
    {
        var button = new Button { Content = Text(label, 14, true), MinHeight = 44, Padding = new Thickness(9, 6),
            CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Classes.Add(primary ? "filled" : "tonal");
        button.Click += async (_, _) => {
            if (working) return;
            working = true; Body.IsEnabled = false; Info("");
            try { await callback(); }
            catch (OperationCanceledException) { Info("已取消或超时。"); }
            catch (Exception e) { Info(e is System.Net.Http.HttpRequestException ? "连接失败，请检查服务地址、网络和授权。" : e.Message); }
            finally { working = false; Body.IsEnabled = true; }
        };
        return button;
    }
    protected static async Task<bool> Confirm(string title, string text, string action) =>
        await OptionConfirmPopupService.ShowAsync(title, text, [new OptionConfirmOption("取消", "no", isDefault:true),
            new OptionConfirmOption(action, "yes", isPrimary:true)]) == "yes";
}
