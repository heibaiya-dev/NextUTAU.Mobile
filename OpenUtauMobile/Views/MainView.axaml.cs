using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtauMobile.NextHome;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Views;

public partial class MainView : UserControl
{
    private DocumentValidationScheduler? _validationScheduler;
    private TopLevel? _host;

    public MainView()
    {
        InitializeComponent();
        WarningOverlay.SetPageHost(PageHost);
        WarningOverlay.SetPresentationReady(false);
        Loaded += (_, _) => TryShowSponsorThanks();
        PageHost.PropertyChanged += (_, change) =>
        {
            if (change.Property == ContentControl.ContentProperty)
            {
                WarningOverlay.SetPresentationReady(PageHost.Content is ViewModelBase and not SplashScreenViewModel);
                TryShowSponsorThanks();
            }
        };
        WarningOverlay.CenterVisibilityChanged += open => PerformanceLayer.IsVisible = !open;
        MainDialogHost.DialogClosing += (_, args) =>
        {
            if (args.Session.Content is not SponsorThanksPopup && HotfixService.Current.SponsorThanksPending)
                Dispatcher.UIThread.Post(TryShowSponsorThanks, DispatcherPriority.Background);
            if (args.Session.Content is not WelcomeGuide || args.Parameter is not true) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (args.Session.IsEnded && !args.IsCancelled) HotfixService.Current.CompleteGuide();
            });
        };
    }

    public MainView(Avalonia.Controls.Templates.IDataTemplate pageTemplate) : this()
    {
        PageHost.ContentTemplate = pageTemplate;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        WarningOverlay.SetPresentationReady(PageHost.Content is ViewModelBase and not SplashScreenViewModel);
        // Android 的 Material You 色值在 TopLevel 建立后才可由平台设置读取。
        App.RefreshSystemThemeColor();
        _host = TopLevel.GetTopLevel(this);
        if (_host != null)
        {
            _validationScheduler = new DocumentValidationScheduler(_host);
            _host.BackRequested += OnBackRequested;
        }

        HotfixService.Current.Progress += ShowPatchProgress;
        HotfixService.Current.Changed += OnHotfixChanged;
        HotfixService.Current.Attach(true);
        OnHotfixChanged();
        ErrorDialogService.Register(
            async vm => { await PopupService.Show<object>(new ErrorDialogPopup(), vm); },
            () =>
            {
                if (DataContext is MainViewModel navigator)
                {
                    navigator.Navigate(new DependencyManagerViewModel(navigator));
                }
            });
    }

    /// <summary>限制层不进入导航栈；系统返回、弹窗关闭或导出结束都不能回到原页面。</summary>
    private void OnHotfixChanged()
    {
        string? reason = HotfixService.Current.DeniedReason;
        WorkspaceLayer.IsEnabled = reason == null && HotfixService.LocalAccessReady.IsCompleted;
        WorkspaceLayer.IsVisible = reason == null;
        EditorViewModel? editor = (DataContext as MainViewModel)?.ActiveEditor;
        if (reason == null)
        {
            if (Restriction.IsVisible) editor?.RefreshAccess();
            Restriction.IsVisible = false;
            TryShowSponsorThanks();
            return;
        }

        bool entering = !Restriction.IsVisible;
        Restriction.ShowReason(reason);
        if (!entering) return;
        MobileUpdatePlatform.CloseOverlay?.Invoke();
        (PageHost.Presenter?.Child as EditorView)?.EndWorkspaceGesture();
        editor?.RefreshAccess();
    }

    /// <summary>不抢占启动页、引导或其他弹窗；页面就绪和弹窗关闭后重新核对生效计划。</summary>
    private void TryShowSponsorThanks()
    {
        if (!HotfixService.Current.SponsorThanksPending || !IsLoaded || MainDialogHost.IsOpen ||
            PageHost.Content is not ViewModelBase or SplashScreenViewModel) return;
        _ = SponsorThanksPopup.ShowAsync();
    }

    /// <summary>三个以上缺失文件共用一个轻量进度浮层；普通检查完全静默。</summary>
    private void ShowPatchProgress(int done, int total)
    {
        HotfixOverlay.IsVisible = total >= 3;
        if (!HotfixOverlay.IsVisible) return;
        HotfixTitle.Text = HotfixText.Current.Syncing;
        HotfixProgress.Maximum = total;
        HotfixProgress.Value = done;
        HotfixCount.Text = $"{done} / {total}";
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        HotfixService.Current.Attach(false);
        HotfixService.Current.Progress -= ShowPatchProgress;
        HotfixService.Current.Changed -= OnHotfixChanged;
        _validationScheduler?.Dispose();
        _validationScheduler = null;
        if (_host != null) _host.BackRequested -= OnBackRequested;
        _host = null;
        ErrorDialogService.Unregister();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!WorkspaceLayer.IsEnabled || Restriction.IsVisible)
        {
            e.Handled = true;
            return;
        }
        if (MainDialogHost.CurrentSession is { IsEnded: false } session)
        {
            IPopupContext? popup = session.Content switch
            {
                IPopupContext context => context, // 使用ViewLocator解析的Dialog会直接是IDialogContext
                ContentControl { DataContext: IPopupContext pvm } => pvm, // 手动绑定
                _ => null
            };
            popup?.RequestBack();

            e.Handled = true;
            return;
        }

        if (WarningOverlay.RequestBack())
        {
            e.Handled = true;
            return;
        }

        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        vm.OnBackRequested();
        e.Handled = true;
    }
}
