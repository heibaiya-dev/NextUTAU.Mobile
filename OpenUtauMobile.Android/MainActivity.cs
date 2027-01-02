using System;
using System.IO;
using System.Reactive;
using System.Text;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Media;
using NextUtau.PerformanceUI;
using ReactiveUI.Avalonia;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtauMobile.Android.Services.Audio;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Graphics;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.Android.Services.Graphics;
using OpenUtauMobile.Android.Services.Platform;
using OpenUtauMobile.Android.Services.Performance;
using OpenUtauMobile.Android.Services.Storage;
using Environment = System.Environment;
using Log = Serilog.Log;
using Path = System.IO.Path;

namespace OpenUtauMobile.Android;

[Activity(
    Label = "@string/app_name",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true, // 主activity
    LaunchMode = LaunchMode.SingleTask, // 单例模式
    WindowSoftInputMode = SoftInput.AdjustResize, // 键盘弹出时调整布局
    ResizeableActivity = true, // 允许调整大小
    HardwareAccelerated = true, // 启用硬件加速
    ConfigurationChanges = ConfigChanges.Orientation | 
                           ConfigChanges.ScreenSize | 
                           ConfigChanges.UiMode)]
// 注册对 file:// 和 content:// 协议的支持
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "file", // file协议
    DataHost = "*",
    DataMimeType = "*/*",
    DataPathPattern = ".*\\\\.ustx")] // 匹配 ".*\\.ustx"
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "content",
    DataPathPattern = ".*\\\\.ustx")]
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "content",
    DataMimeType = "application/yaml")]
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "content",
    DataMimeType = "application/x-yaml")]
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "content",
    DataMimeType = "text/yaml")]
[IntentFilter(actions:[Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "content",
    DataMimeType = "application/octet-stream")]
public class MainActivity : AvaloniaMainActivity
{
    private static MainActivity? _currentActivity;
    internal static MainActivity? CurrentActivity => _currentActivity;
    /// <summary>仅允许当前处于前台的宿主发起系统安装或授权请求。</summary>
    internal bool IsForegroundActivity { get; private set; }
    private AndroidRefreshRate? _refreshRate;

    internal static AppBuilder ConfigureAppBuilder(AppBuilder builder)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // 注册编码提供程序以支持更多编码格式
        InitPathManager();
        Services.AgentKeys.Initialize();
        InitLogging();
        AndroidCrashLogService crashLogService = new(global::Android.App.Application.Context);
        ServiceHub.PlatformCrashLogService = crashLogService;
        _ = crashLogService.CollectPreviousExitAsync();
        ServiceHub.InitAudioOutput = InitAudioOutput; // 设置初始化音频输出的委托
        ServiceHub.BeginNoteExtraction = NoteExtractionForegroundService.Begin;
        Compatibility.WindowsBridge.Runtime = new BoxedWineRuntime();
        ServiceHub.PlatformExitApplication = () => CurrentActivity?.FinishAffinity();
        ServiceHub.ExternalUrlLauncher = new AndroidExternalUrlLauncher(() => CurrentActivity);
        MobileUpdatePlatform.Installer = new AndroidAppUpdateInstaller();
        MobileUpdatePlatform.CloseOverlay = WineFoxOverlay.Shutdown;
        try
        {
            var resolver = global::Android.App.Application.Context.ContentResolver;
            MobileUpdatePlatform.ConfigureScreenIdentity(global::Android.Provider.Settings.Secure.GetString(
                resolver, global::Android.Provider.Settings.Secure.AndroidId));
        }
        catch (Exception error)
        {
            Log.Warning("无法初始化画面设备标识：{Category}", error.GetType().Name);
        }
        ServiceHub.ExternalStorageService =
            new AndroidExternalStorageService(() => CurrentActivity); // 设置外部存储服务
        // 未授权全部文件时，仍可用系统文档选择器交换应用目录内的工程。
        ServiceHub.SandboxFileTransferService = new OpenUtauMobile.Storage.StorageProviderSandboxTransferService();
        ServiceHub.TryGetPlatformAccentFallback = TryGetPlatformAccentFallback;
        ServiceHub.PlatformPerformanceProvider = new AndroidPerformanceProvider();
        ServiceHub.PlatformDisplayService = new AndroidDisplayService(() => CurrentActivity);
        OpenUtau.App.Controls.WineFoxDock.OpenOverlayAsync = WineFoxOverlay.OpenAsync;
        AndroidGraphicsBackendProvider graphicsProvider = new();
        GraphicsBackendService graphicsService = new(graphicsProvider);
        ServiceHub.GraphicsBackendService = graphicsService;
        builder = AndroidCjkFonts.Configure(builder);
        return builder.With(AndroidGraphicsBackendProvider.CreatePlatformOptions(graphicsService.StartupFallbackOrder))
            .UseReactiveUI(reactiveUIBuilder =>
            {
                reactiveUIBuilder.WithExceptionHandler(Observer.Create<Exception>(HandleReactiveException));
            });
    }

    /// <summary>区分真实键盘 Escape 和 Android 返回键，防止一次返回同时关闭弹窗与底层页面。</summary>
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e?.KeyCode != Keycode.Back) return base.DispatchKeyEvent(e);
        ServiceHub.DispatchingBackKey = true;
        try { return base.DispatchKeyEvent(e); }
        finally { ServiceHub.DispatchingBackKey = false; }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        HandleIntent(intent);
    }
    
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        _currentActivity = this;
        base.OnCreate(savedInstanceState);
        HandleIntent(Intent); // 处理启动时的 Intent
        ServiceHub.PlatformDisplayService?.Refresh();
    }

    /// <summary>用户可在系统设置停留任意时长，回到应用时再更新选择器。</summary>
    protected override void OnResume()
    {
        base.OnResume();
        IsForegroundActivity = true;
        RootBoost.SetForeground(true);
        _refreshRate ??= new AndroidRefreshRate(this);
        WineFoxOverlay.Resumed();
        (ServiceHub.ExternalStorageService as AndroidExternalStorageService)?.OnResumed();
    }

    /// <summary>转交旧版 Android 的权限结果，保留框架对其他权限的处理。</summary>
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        (ServiceHub.ExternalStorageService as AndroidExternalStorageService)?.OnPermissionResult(requestCode);
        NoteExtractionForegroundService.OnPermissionResult(requestCode);
    }

    protected override void OnDestroy()
    {
        _refreshRate?.Dispose();
        if (ReferenceEquals(_currentActivity, this))
        {
            if (_refreshRate != null) RootBoost.SetForeground(false);
            if (!IsChangingConfigurations) WineFoxOverlay.Shutdown();
            if (!IsChangingConfigurations && Compatibility.WindowsBridge.Runtime is { } runtime) _ = runtime.StopAsync();
            if (!IsChangingConfigurations)
                (ServiceHub.ExternalStorageService as AndroidExternalStorageService)?.CancelPending();
            _currentActivity = null;
        }

        base.OnDestroy();
    }

    /// <summary>退到后台立即释放窗口偏好，再异步刷新合并的偏好。</summary>
    protected override void OnPause()
    {
        IsForegroundActivity = false;
        RootBoost.SetForeground(false);
        _refreshRate?.Dispose();
        _refreshRate = null;
        base.OnPause();
        _ = FlushPreferencesAsync();
    }

    /// <summary>真正离开前台时补一次恢复点；重建界面和主动退出不重复保存。</summary>
    protected override void OnStop()
    {
        base.OnStop();
        if (!IsChangingConfigurations && !IsFinishing && ReferenceEquals(this, _currentActivity))
            App.RequestBackgroundSave();
    }

    /// <summary>异步刷新结束后记录异常，不在生命周期回调中等待磁盘。</summary>
    private static async Task FlushPreferencesAsync()
    {
        try
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                await OpenUtauMobile.Services.Projects.PreferencesWriter.Inst.FlushAsync());
        }
        catch (Exception error) { Log.Error(error, "暂停时刷新偏好失败"); }
    }
    /// <summary>
    /// 自动恢复沉浸模式
    /// </summary>
    /// <param name="hasFocus"></param>
    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);

        if (hasFocus)
        {
            ServiceHub.PlatformDisplayService?.Refresh();
            _refreshRate?.Refresh();
        }
    }
    /// <summary>
    /// 处理Intent
    /// </summary>
    /// <param name="intent"></param>
    private void HandleIntent(Intent? intent)
    {
        if (intent?.Action != global::Android.Content.Intent.ActionView || intent.Data == null)
        {
            return;
        }

        global::Android.Net.Uri uri = intent.Data;
        intent.SetData(null); // 防止 Activity 重建时重复处理同一请求
        _ = HandleViewIntentAsync(uri);
    }

    private async Task HandleViewIntentAsync(global::Android.Net.Uri uri)
    {
        try
        {
            await HotfixService.LocalAccessReady;
            if (HotfixService.IsAccessDenied) return;
            string scheme = uri.Scheme ?? string.Empty;
            if (scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                string path = uri.Path ?? string.Empty;
                EnsureUstxName(path);
                ExternalProjectOpenService.Enqueue(new ExternalProjectOpenRequest(path, false));
                return;
            }

            if (scheme.Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                string path = await Task.Run(() => CopyContentUriToCache(uri));
                ExternalProjectOpenService.Enqueue(new ExternalProjectOpenRequest(path, true));
                return;
            }

            throw new NotSupportedException($"Unsupported project URI scheme: {scheme}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to receive external USTX from {Uri}", uri);
            ExternalProjectOpenService.ReportFailure(ex);
        }
    }

    private string CopyContentUriToCache(global::Android.Net.Uri uri)
    {
        string displayName = GetContentDisplayName(uri) ?? uri.LastPathSegment ?? string.Empty;
        EnsureUstxName(displayName);
        ContentResolver resolver = ContentResolver
            ?? throw new InvalidOperationException("Android ContentResolver is unavailable.");

        string importDirectory = Path.Combine(PathManager.Inst.CachePath, "IntentImports");
        Directory.CreateDirectory(importDirectory);
        string destinationPath = Path.Combine(importDirectory, $"{Guid.NewGuid():N}.ustx");
        try
        {
            using Stream input = resolver.OpenInputStream(uri)
                ?? throw new IOException($"Unable to open project URI: {uri}");
            using FileStream output = File.Create(destinationPath);
            input.CopyTo(output);
            return destinationPath;
        }
        catch
        {
            File.Delete(destinationPath);
            throw;
        }
    }

    private string? GetContentDisplayName(global::Android.Net.Uri uri)
    {
        ContentResolver resolver = ContentResolver
            ?? throw new InvalidOperationException("Android ContentResolver is unavailable.");
        string[] projection = [global::Android.Provider.IOpenableColumns.DisplayName];
        using global::Android.Database.ICursor? cursor =
            resolver.Query(uri, projection, null, null, null);
        if (cursor == null || !cursor.MoveToFirst())
        {
            return null;
        }

        int column = cursor.GetColumnIndex(global::Android.Provider.IOpenableColumns.DisplayName);
        return column >= 0 ? cursor.GetString(column) : null;
    }

    private static void EnsureUstxName(string name)
    {
        if (!Path.GetExtension(name).Equals(".ustx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"External project is not a USTX file: {name}");
        }
    }
    /// <summary>
    /// 初始化路径
    /// </summary>
    internal static void InitPathManager()
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string cache = global::Android.App.Application.Context.CacheDir?.AbsolutePath
            ?? throw new InvalidOperationException("无法获取 Android 缓存目录。");
        PathManagerInitialization.Initialize(
            rootPath: localData,
            dataPath: localData,
            cachePath: cache);
    }
    /// <summary>
    /// 初始化日志记录
    /// </summary>
    private static void InitLogging()
    {
        AppLogging.Initialize(PathManager.Inst.LogFilePath, AndroidStartupInfo.Write);
    }

    private static void HandleReactiveException(Exception exception)
    {
        Log.Error(exception, "ReactiveUI 中发生的未处理异常！");
        GlobalErrorSubscriber.Instance.OnNext(new ErrorMessageNotification(exception), false);
    }

    /// <summary>
    /// 
    /// </summary>
    /// <remarks>AudioTrack > MiniAudio > Dummy</remarks>
    private static void InitAudioOutput()
    {
        string pref = OpenUtau.Core.Util.Preferences.Default.AudioBackend;
        Log.Information("初始化音频输出，偏好后端: {Backend}", string.IsNullOrEmpty(pref) ? "Auto" : pref);
        
        // Android 支持的后端优先级：AudioTrack > MiniAudio > Dummy
        // 如果指定了特定后端，优先尝试
        if (!string.IsNullOrEmpty(pref) && !pref.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            if (TryInitAudioBackend(pref))
            {
                return;
            }
            Log.Warning($"指定的音频后端 {pref} 初始化失败，尝试回退");
        }
        
        // 自动选择或回退：按优先级尝试
        string[] fallbackOrder = ["AudioTrack", "MiniAudio", "Dummy"];
        foreach (string backend in fallbackOrder)
        {
            if (TryInitAudioBackend(backend))
            {
                return;
            }
        }
        
        Log.Error("所有音频后端初始化失败");
    }
    
    /// <summary>
    /// 尝试初始化，失败返回false
    /// </summary>
    /// <param name="backend"></param>
    /// <returns></returns>
    private static bool TryInitAudioBackend(string backend)
    {
        try
        {
            switch (backend)
            {
                case "MiniAudio":
                    PlaybackManager.Inst.AudioOutput = new MiniAudioOutput();
                    Log.Information("使用 MiniAudio 音频后端");
                    return true;
                    
                case "AudioTrack":
                    PlaybackManager.Inst.AudioOutput = new AudioTrackOutput();
                    Log.Information("使用 AudioTrack 音频后端");
                    return true;
                    
                case "Dummy":
                    PlaybackManager.Inst.AudioOutput = new DummyAudioOutput();
                    Log.Information("使用 Dummy 音频后端（无声）");
                    return true;
                    
                default:
                    Log.Warning("未知的音频后端: {Backend}", backend);
                    return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "初始化音频后端 {Backend} 失败", backend);
            return false;
        }
    }

    private static (bool success, Color color, string source) TryGetPlatformAccentFallback()
    {
        MainActivity? activity = _currentActivity;
        if (activity?.Theme == null)
        {
            return (false, default, string.Empty);
        }

        TypedValue typedValue = new TypedValue();
        bool resolved = activity.Theme.ResolveAttribute(global::Android.Resource.Attribute.ColorAccent, typedValue, true);
        if (!resolved)
        {
            return (false, default, string.Empty);
        }

        int argb = typedValue.Data;
        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        if (a == 0)
        {
            a = 0xFF;
        }

        Color color = Color.FromArgb(a, r, g, b);
        string source = Build.VERSION.SdkInt >= BuildVersionCodes.S
            ? "Android.MaterialYou"
            : "Android.ThemeAccent";
        return (true, color, source);
    }
}
