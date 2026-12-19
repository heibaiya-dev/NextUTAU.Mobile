using Android.App;
using Android.Content;
using Android;
using Android.Provider;
using OpenUtauMobile.Storage;
using Serilog;
using System;
using System.Threading.Tasks;
using Environment = Android.OS.Environment;

namespace OpenUtauMobile.Android.Services.Storage;

/// <summary>文件权限由当前活动发起，设置页与旧系统权限对话框分别等待自己的回调。</summary>
public sealed class AndroidExternalStorageService : IExternalStorageService
{
    private const int StoragePermissionRequestCode = 1001;
    private readonly System.Func<Activity?> _activityProvider;
    private TaskCompletionSource<bool>? pending;
    private bool waitingForSettings;
    private bool legacyDeniedPermanently;

    public AndroidExternalStorageService(System.Func<Activity?> activityProvider)
    {
        _activityProvider = activityProvider;
    }

    /// <inheritdoc/>
    public bool HasAccess => OperatingSystem.IsAndroidVersionAtLeast(30)
        ? Environment.IsExternalStorageManager
        : Application.Context.CheckSelfPermission(Manifest.Permission.ReadExternalStorage) == global::Android.Content.PM.Permission.Granted &&
          Application.Context.CheckSelfPermission(Manifest.Permission.WriteExternalStorage) == global::Android.Content.PM.Permission.Granted;

    /// <inheritdoc/>
    public Task<bool> RequestAccessAsync()
    {
        if (pending != null) return pending.Task;
        if (HasAccess) return Task.FromResult(true);
        Activity? activity = _activityProvider();
        if (activity == null || activity.IsFinishing || activity.IsDestroyed) return Task.FromResult(false);
        TaskCompletionSource<bool> request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = request;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                waitingForSettings = true;
                try
                {
                    OpenAppSettings(activity, Settings.ActionManageAppAllFilesAccessPermission!);
                }
                catch (Exception error) when (error is ActivityNotFoundException or Java.Lang.SecurityException)
                {
                    // 少数系统没有单个应用的授权页，回退到所有文件访问权限列表。
                    Log.Warning(error, "无法打开本应用的文件权限页，尝试系统列表");
                    using Intent list = new(Settings.ActionManageAllFilesAccessPermission);
                    activity.StartActivity(list);
                }
            }
            else if (legacyDeniedPermanently)
            {
                waitingForSettings = true;
                OpenAppSettings(activity, Settings.ActionApplicationDetailsSettings!);
            }
            else
            {
                activity.RequestPermissions(
                    [Manifest.Permission.ReadExternalStorage, Manifest.Permission.WriteExternalStorage],
                    StoragePermissionRequestCode);
            }
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法发起文件访问授权，继续使用应用内工作区");
            Complete(false);
        }
        return request.Task;
    }

    private static void OpenAppSettings(Activity activity, string action)
    {
        using Intent intent = new(action, global::Android.Net.Uri.Parse($"package:{activity.PackageName}"));
        activity.StartActivity(intent);
    }

    /// <summary>特殊权限没有可靠的结果码，恢复前台时重新读取。</summary>
    internal void OnResumed()
    {
        if (waitingForSettings) Complete(HasAccess);
    }

    /// <summary>Android 10 及以前以运行时权限回调为准。永久拒绝后可手动重试进入应用设置。</summary>
    internal void OnPermissionResult(int code)
    {
        if (code != StoragePermissionRequestCode || pending == null || waitingForSettings) return;
        bool granted = HasAccess;
        legacyDeniedPermanently = !granted && _activityProvider() is Activity activity &&
            !activity.ShouldShowRequestPermissionRationale(Manifest.Permission.WriteExternalStorage) &&
            !activity.ShouldShowRequestPermissionRationale(Manifest.Permission.ReadExternalStorage);
        Complete(granted);
    }

    /// <summary>真正退出时释放挂起请求，不干预配置变化引起的活动重建。</summary>
    internal void CancelPending() => Complete(false);

    private void Complete(bool granted)
    {
        TaskCompletionSource<bool>? request = pending;
        pending = null;
        waitingForSettings = false;
        request?.TrySetResult(granted);
    }
}
