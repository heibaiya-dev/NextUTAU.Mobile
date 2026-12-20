using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia.Threading;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using Serilog;
using Application = Android.App.Application;
using AndroidResource = Android.Resource;
using AndroidManifest = Android.Manifest;
using Environment = System.Environment;

namespace OpenUtauMobile.Android.Services.Audio;

/// <summary>仅在本地音频任务运行期间保活。任务状态驻留于同一进程，系统重建服务时不重放旧任务。</summary>
[Service(Name = "org.nextutau.mobile.AudioProcessingService", Exported = false)]
public sealed class NoteExtractionForegroundService : Service
{
    private const string ChannelId = "nextutau.audio.processing";
    private const int NotificationId = 4302;
    private const int PermissionCode = 4303;
    private const string CancelAction = "org.nextutau.mobile.CANCEL_EXTRACTION";
    private static Job? current;
    private static NoteExtractionForegroundService? instance;
    private static int nextId;
    private static bool permissionRequested;
    private PowerManager.WakeLock? wakeLock;
    private long lastUpdate;
    private bool queued;
    private readonly Handler handler = new(Looper.MainLooper!);

    /// <summary>所有权跟随推理任务而非 Activity，旧通知的取消按钮不能取消新任务。</summary>
    private sealed class Job(int id, string stage, Action cancel) : IExtractionProgress
    {
        internal int Id { get; } = id;
        internal string Stage { get; private set; } = stage;
        internal int? Percent { get; private set; }
        internal bool Cancelling { get; private set; }

        public void Report(string message, double? percent)
        {
            int? value = percent is double p && double.IsFinite(p) ? (int)Math.Clamp(p, 0, 100) : null;
            void Apply()
            {
                if (current != this || Cancelling || (Stage == message && Percent == value)) return;
                Stage = message;
                Percent = value;
                instance?.ScheduleUpdate();
            }
            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Dispatcher.UIThread.Post(Apply);
        }

        internal void Cancel()
        {
            if (Cancelling || current != this) return;
            Cancelling = true;
            try { cancel(); }
            catch (Exception error) { Log.Warning(error, "取消音频任务失败"); }
        }

        public void Dispose()
        {
            if (current != this) return;
            current = null;
            instance?.End();
        }
    }

    /// <summary>由前台用户操作启动；设备禁用前台服务时仍允许在应用内完成提取。</summary>
    internal static IExtractionProgress? Begin(string stage, Action cancel)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (current != null) throw new InvalidOperationException("已有音频分析任务正在运行，请稍后重试。");
        MainActivity? activity = MainActivity.CurrentActivity;
        if (activity == null || activity.IsFinishing || activity.IsDestroyed) return null;
        Job job = new(++nextId, stage, cancel);
        current = job;
        try
        {
            using Intent intent = new(activity, typeof(NoteExtractionForegroundService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) activity.StartForegroundService(intent);
            else activity.StartService(intent);
        }
        catch (Exception error)
        {
            current = null;
            Log.Warning(error, "无法启动音频前台服务");
            ToastService.Enqueue("请保持应用在前台，系统未允许后台处理。");
            return null;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            activity.CheckSelfPermission(AndroidManifest.Permission.PostNotifications) != Permission.Granted && !permissionRequested)
        {
            permissionRequested = true;
            try { activity.RequestPermissions([AndroidManifest.Permission.PostNotifications], PermissionCode); }
            catch (Exception error) { Log.Warning(error, "无法显示通知授权对话框"); }
        }
        return job;
    }

    internal static void OnPermissionResult(int code)
    {
        if (code != PermissionCode || !OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        if (Application.Context.CheckSelfPermission(AndroidManifest.Permission.PostNotifications) == Permission.Granted)
            instance?.Update();
        else ToastService.Enqueue("通知已关闭。可在系统设置中允许 NextUTAU 显示提取进度。");
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == CancelAction)
        {
            if (current == null) StopSelf(startId);
            else if (intent.GetIntExtra("job", 0) == current.Id)
            {
                current.Cancel();
                Update();
            }
            return StartCommandResult.NotSticky;
        }

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                using NotificationChannel channel = new(ChannelId, "NextUTAU · 音频处理", NotificationImportance.Low);
                Manager.CreateNotificationChannel(channel);
            }
            using Notification notification = BuildNotification();
            if (OperatingSystem.IsAndroidVersionAtLeast(35))
                StartForeground(NotificationId, notification, ForegroundService.TypeMediaProcessing);
            else if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else StartForeground(NotificationId, notification);
            instance = this;
            if (current == null) End();
            else if (wakeLock == null && GetSystemService(PowerService) is PowerManager power)
            {
                wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "NextUTAU:AudioProcessing");
                wakeLock?.Acquire((long)TimeSpan.FromHours(6).TotalMilliseconds);
            }
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法建立音频任务通知");
            End();
            ToastService.Enqueue("后台处理不可用，请保持应用在前台。");
        }
        return StartCommandResult.NotSticky;
    }

    private NotificationManager Manager => (NotificationManager)GetSystemService(NotificationService)!;

    /// <summary>点击通知恢复当前编辑器，通知不包含工程名、音频路径或歌词。</summary>
    private Notification BuildNotification()
    {
        Job? job = current;
        string stage = job?.Stage ?? "NextUTAU";
        int? percent = job?.Percent;
        using Intent open = new(this, typeof(MainActivity));
        open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        const PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable;
        using PendingIntent? resume = PendingIntent.GetActivity(this, 0, open, flags);
        using Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId) : new Notification.Builder(this);
        builder.SetSmallIcon(AndroidResource.Drawable.IcPopupSync);
        builder.SetContentTitle("NextUTAU Mobile");
        builder.SetContentText(percent.HasValue ? $"{stage}  {percent}%" : stage);
        builder.SetProgress(100, percent ?? 0, !percent.HasValue);
        builder.SetContentIntent(resume);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetShowWhen(false);
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
        if (job is { Cancelling: false })
        {
            using Intent stop = new Intent(this, typeof(NoteExtractionForegroundService))
                .SetAction(CancelAction).PutExtra("job", job.Id);
            using PendingIntent? action = PendingIntent.GetService(this, job.Id, stop, flags);
            using global::Android.Graphics.Drawables.Icon? icon = global::Android.Graphics.Drawables.Icon.CreateWithResource(this, AndroidResource.Drawable.IcMenuCloseClearCancel);
            using Notification.Action.Builder cancel = new(icon, L.S("Common.Cancel"), action);
            builder.AddAction(cancel.Build());
        }
        return builder.Build();
    }

    /// <summary>合并密集进度回调，最多每半秒提交一次系统通知。</summary>
    private void ScheduleUpdate()
    {
        if (queued) return;
        queued = true;
        handler.PostDelayed(Update, Math.Max(0, lastUpdate + 500 - Environment.TickCount64));
    }

    private void Update()
    {
        queued = false;
        if (instance != this || current == null) return;
        try
        {
            lastUpdate = Environment.TickCount64;
            using Notification notification = BuildNotification();
            Manager.Notify(NotificationId, notification);
        }
        catch (Exception error) { Log.Warning(error, "无法更新提取进度"); }
    }

    private void Release()
    {
        if (instance == this) instance = null;
        handler.RemoveCallbacksAndMessages(null);
        queued = false;
        if (wakeLock?.IsHeld == true) wakeLock.Release();
        wakeLock?.Dispose();
        wakeLock = null;
    }

    private void End()
    {
        Release();
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        current?.Cancel();
        End();
    }

    public override void OnDestroy()
    {
        Release();
        base.OnDestroy();
    }
}
