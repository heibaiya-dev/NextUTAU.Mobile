using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Platform;
using OpenUtauMobile.ViewModels;
using OpenUtauMobile.Views;

namespace OpenUtauMobile;

public partial class App : Application
{
    internal static MainView? ActivityMainView { get; private set; }

    /// <summary>让出系统生命周期回调后再捕获工程快照，不覆盖用户保存的原文件。</summary>
    public static void RequestBackgroundSave()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ActivityMainView?.DataContext is MainViewModel { ActiveEditor: { } editor })
                _ = editor.AutoSaveProjectAsync();
        });
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        PreferencesWriter.Inst.Install();
        // Load language preference before constructing any UI/view-models.
        LocalizationManager.LoadLanguage(Preferences.Default.Language);

        RequestedThemeVariant = ParseThemePreference(Preferences.Default.ThemeName);

        ServiceHub.SystemAccentColorProvider ??= new DefaultSystemAccentColorProvider();

        // Initialize runtime theme resources before creating UI.
        ThemeManagerV2.Initialize();
        ThemeManagerV2.ApplyConfiguredTheme(ServiceHub.SystemAccentColorProvider, out _, out _);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainViewModel main = new();
            desktop.MainWindow = ServiceHub.DesktopWindowFactory?.Invoke(main) ?? new MainWindow
            {
                DataContext = main
            };
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activityPlatform)
        {
            activityPlatform.MainViewFactory = CreateActivityMainView;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new MainView
            {
                DataContext = new MainViewModel()
            };
        }

        base.OnFrameworkInitializationCompleted();

        // Follow system light/dark changes with runtime-generated semantic theme.
        ActualThemeVariantChanged += (_, _) => ThemeManagerV2.OnThemeVariantChanged();

        IPlatformSettings? platformSettings = PlatformSettings;
        if (platformSettings is not null)
        {
            platformSettings.ColorValuesChanged += (_, _) => RefreshSystemThemeColor();
        }
    }

    /// <summary>同一进程重建 Activity 时保留工程、选区和弹窗，避免重复启动内核与音频线程。</summary>
    private static MainView CreateActivityMainView()
    {
        if (ActivityMainView is { } existing)
        {
            // 旧宿主可能尚未释放逻辑子节点；挂到新窗口前先解除所有权。
            if (existing.Parent is ContentControl parent && ReferenceEquals(parent.Content, existing))
                parent.Content = null;
            return existing;
        }
        ActivityMainView = new MainView { DataContext = new MainViewModel() };
        return ActivityMainView;
    }

    internal static void RefreshSystemThemeColor()
    {
        if (Preferences.Default.ThemeColorMode != (int)ThemeColorMode.FollowSystem)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshSystemThemeColor);
            return;
        }

        ThemeManagerV2.ApplyConfiguredTheme(ServiceHub.SystemAccentColorProvider, out _, out _);
    }

    private static ThemeVariant ParseThemePreference(string? value) => value switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };
}
