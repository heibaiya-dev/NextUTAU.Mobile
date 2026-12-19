using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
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
        PageHost.PropertyChanged += (_, change) =>
        {
            if (change.Property == ContentControl.ContentProperty)
                WarningOverlay.SetPresentationReady(PageHost.Content is ViewModelBase and not SplashScreenViewModel);
        };
        WarningOverlay.CenterVisibilityChanged += open => PerformanceLayer.IsVisible = !open;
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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _validationScheduler?.Dispose();
        _validationScheduler = null;
        if (_host != null) _host.BackRequested -= OnBackRequested;
        _host = null;
        ErrorDialogService.Unregister();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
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
