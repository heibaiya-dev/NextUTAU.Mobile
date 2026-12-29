using System;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.ViewModels;
using OpenUtauMobile.Views.Tokens;

namespace OpenUtauMobile.Views;

/// <summary>触控工作区，侧栏和底栏共用同一套命令、选择和长按行为。</summary>
public partial class HomeView : UserControl
{
    private bool? _wide;

    /// <summary>注册长按手势；移动越过阈值或失去捕获时取消。</summary>
    public HomeView()
    {
        InitializeComponent();
        _newProjectHoldTimer.Tick += NewProjectHoldElapsed;
        NewProjectButton.AddHandler(PointerPressedEvent, NewProjectPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        NewProjectButton.AddHandler(PointerMovedEvent, NewProjectPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        NewProjectButton.AddHandler(PointerReleasedEvent, (_, _) => CancelNewProjectHold(), RoutingStrategies.Tunnel, handledEventsToo: true);
        NewProjectButton.PointerCaptureLost += (_, _) => CancelNewProjectHold();
        NewProjectButton.AddHandler(KeyDownEvent, (_, _) => _templateHold = false, RoutingStrategies.Tunnel);
    }

    private readonly DispatcherTimer _newProjectHoldTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private IPointer? _newProjectPointer;
    private Point _newProjectPressPosition;
    private bool _templateHold;

    private void NewProjectPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelNewProjectHold();
        _templateHold = false;
        if (!e.GetCurrentPoint(NewProjectButton).Properties.IsLeftButtonPressed) return;
        _newProjectPointer = e.Pointer;
        _newProjectPressPosition = e.GetPosition(NewProjectButton);
        _newProjectHoldTimer.Start();
    }

    private void NewProjectPointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _newProjectPointer) return;
        Point position = e.GetPosition(NewProjectButton);
        Point delta = position - _newProjectPressPosition;
        if (delta.X * delta.X + delta.Y * delta.Y > 64 ||
            !new Rect(NewProjectButton.Bounds.Size).Contains(position))
        {
            CancelNewProjectHold();
        }
    }

    private void CancelNewProjectHold()
    {
        _newProjectHoldTimer.Stop();
        _newProjectPointer = null;
    }

    private async void NewProjectHoldElapsed(object? sender, EventArgs e)
    {
        IPointer? pointer = _newProjectPointer;
        CancelNewProjectHold();
        if (pointer == null || !NewProjectButton.IsEffectivelyEnabled) return;
        // 先阻止本次按下产生点击，再释放捕获，让弹窗接管后续输入。
        _templateHold = true;
        pointer.Capture(null);
        if (DataContext is HomeViewModel vm) await vm.OpenTemplatesAsync();
    }

    private HomeViewModel? recentOwner;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HotfixService.Current.Changed += RefreshRecentSearch;
        DataContextChanged += OnOwnerChanged;
        OnOwnerChanged(this, EventArgs.Empty);
    }

    private void OnOwnerChanged(object? sender, EventArgs e)
    {
        if (recentOwner != null) recentOwner.RecentProjects.CollectionChanged -= OnRecentChanged;
        recentOwner = DataContext as HomeViewModel;
        if (recentOwner != null) recentOwner.RecentProjects.CollectionChanged += OnRecentChanged;
        RefreshRecentSearch();
    }

    private void OnRecentChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshRecentSearch();

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        RefreshRecentSearch();
        LibraryScroll.Offset = default;
    }

    /// <summary>只筛选路径的展示副本。撤回补丁时清空查询，立即恢复原始可观察列表。</summary>
    private void RefreshRecentSearch()
    {
        bool enabled = HotfixService.Current.Plan.RecentSearch && recentOwner?.RecentProjects.Count > 0;
        RecentSearch.IsVisible = enabled;
        if (!enabled && !string.IsNullOrEmpty(RecentSearch.Text)) RecentSearch.Clear();
        string query = RecentSearch.Text?.Trim() ?? string.Empty;
        NoRecentMatches.IsVisible = false;
        if (!enabled || query.Length == 0)
        {
            RecentItems.ItemsSource = recentOwner?.RecentProjects;
            return;
        }
        RecentProject[] matches = [.. recentOwner!.RecentProjects.Where(item =>
            item.Path.Contains(query, StringComparison.OrdinalIgnoreCase))];
        RecentItems.ItemsSource = matches;
        NoRecentMatches.IsVisible = matches.Length == 0;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        HotfixService.Current.Changed -= RefreshRecentSearch;
        DataContextChanged -= OnOwnerChanged;
        if (recentOwner != null) recentOwner.RecentProjects.CollectionChanged -= OnRecentChanged;
        recentOwner = null;
        CancelNewProjectHold();
        base.OnDetachedFromVisualTree(e);
    }

    private void NewProjectClick(object? sender, RoutedEventArgs e)
    {
        if (!_templateHold && DataContext is HomeViewModel vm)
        {
            vm.NewCommand.Execute().Subscribe();
        }
        e.Handled = true;
    }

    private void RecentClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel vm) vm.ShowingTemplates = false;
        LibraryScroll.Offset = default;
    }

    private void TemplatesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel vm) vm.ShowingTemplates = true;
        LibraryScroll.Offset = default;
    }

    private void BrandPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 3)
        {
            return;
        }

        string? lyrics = typeof(HomeView).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "VersionLyrics")?
            .Value;
        if (!string.IsNullOrWhiteSpace(lyrics))
        {
            ToastService.Enqueue(lyrics);
        }
    }

    /// <summary>依据可用宽度分栏，低高度独立收紧留白，平板竖屏也可使用侧栏。</summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        bool wide = e.NewSize.Width >= HomeTokens.RailBreakpoint;
        Root.Classes.Set("compact", e.NewSize.Height < HomeTokens.CompactHeight);
        Root.Classes.Set("tablet", e.NewSize.Width >= HomeTokens.TabletBreakpoint);
        if (_wide == wide) return;
        _wide = wide;
        Root.Classes.Set("wide", wide);
        Root.ColumnDefinitions = new ColumnDefinitions(wide ? "232,*" : "*");
        Root.RowDefinitions = new RowDefinitions(wide ? "Auto,*" : "Auto,*,Auto");
        Grid.SetColumn(LibrarySurface, wide ? 1 : 0);
        Grid.SetRow(LibrarySurface, wide ? 0 : 1);
        Grid.SetRowSpan(LibrarySurface, wide ? 2 : 1);
        Grid.SetRow(NavigationHost, wide ? 1 : 2);
        Actions.Columns = wide ? 1 : 2;
        Actions.Rows = wide ? 2 : 1;
        Navigation.Columns = wide ? 1 : 3;
        Navigation.Rows = wide ? 3 : 1;
    }
}
