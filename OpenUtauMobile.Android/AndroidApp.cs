using System;
using Android.App;
using Android.OS;
using Android.Runtime;
using OpenUtauMobile.Services.Hotfixes;
using Avalonia;
using Avalonia.Android;

namespace OpenUtauMobile.Android;

[Application]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // 基类及后续服务可能提前读取偏好，先确保路径已完成初始化。
        MainActivity.InitPathManager();
        AppBuilder configuredBuilder = base.CustomizeAppBuilder(builder);
        RegisterActivityLifecycleCallbacks(new HotfixLifecycle());
        return MainActivity.ConfigureAppBuilder(configuredBuilder);
    }

    /// <summary>只跟踪编辑器宿主，系统选择器及其他 Activity 不拥有热更新轮询。</summary>
    private sealed class HotfixLifecycle : Java.Lang.Object, global::Android.App.Application.IActivityLifecycleCallbacks
    {
        private Activity? active;

        /// <summary>首次进入或从后台恢复时补查。</summary>
        public void OnActivityResumed(Activity activity)
        {
            if (activity is not MainActivity) return;
            active = activity;
            HotfixService.SetForeground(true);
        }

        /// <summary>失去前台时中断下载，忽略已被替代的宿主。</summary>
        public void OnActivityPaused(Activity activity)
        {
            if (!ReferenceEquals(active, activity)) return;
            active = null;
            HotfixService.SetForeground(false);
        }

        public void OnActivityDestroyed(Activity activity) => OnActivityPaused(activity);
        public void OnActivityStopped(Activity activity) => OnActivityPaused(activity);
        public void OnActivityCreated(Activity activity, Bundle? savedInstanceState) { }
        public void OnActivityStarted(Activity activity) { }
        public void OnActivitySaveInstanceState(Activity activity, Bundle outState) { }
    }
}
