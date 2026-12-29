using System;
using System.Linq;
using Android.Content;
using Android.OS;
using Android.Views;
using Avalonia.Threading;
using NextUtau.PerformanceUI;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtauMobile.Android.Services.Performance;

/// <summary>仅在主活动前台期间向本窗口建议刷新率。系统保留省电、热管理和最终调度权。</summary>
internal sealed class AndroidRefreshRate : IDisposable
{
    private readonly MainActivity activity;
    private float? originalRate, originalViewRate;
    private int originalMode;
    private AndroidBoostMonitor? monitor;
    private int boostLimit = 1;
    private PerformanceHintManager.Session? hints;
    private long nextReport, reportInterval;
    private bool disposed;

    internal AndroidRefreshRate(MainActivity activity)
    {
        this.activity = activity;
        PerformanceProfile.Changed += OnLevelChanged;
        Refresh();
    }

    // 档位可能由其他线程通知；在界面线程读取最新值，避免快速切档后回放过期请求。
    private void OnLevelChanged(int _)
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    /// <summary>首次恢复时视图可能尚未挂到显示器，获得焦点后再检查一次。</summary>
    internal void Refresh()
    {
        if (disposed || !ReferenceEquals(activity, MainActivity.CurrentActivity)) return;
        int level = PerformanceProfile.Level;
        if (level == 4)
        {
            if (monitor == null)
            {
                RootBoost.SetLimitUnknown();
                monitor = new AndroidBoostMonitor(ApplyLimit);
            }
            // 首次采样或受限期间不强求高刷，仅恢复窗口原值。
            SetPreference(boostLimit == 4 ? 4 : 1);
        }
        else
        {
            StopBoost();
            SetPreference(level);
        }
    }

    /// <summary>同一份余量同时控制推理、窗口和前台线程，不在后台回放排队中的提档请求。</summary>
    private void ApplyLimit(int limit)
    {
        if (disposed || !ReferenceEquals(activity, MainActivity.CurrentActivity) || PerformanceProfile.Level != 4) return;
        boostLimit = limit;
        PerformanceProfile.SetBoostLimit(limit);
        RootBoost.SetLimited(limit != 4);
        SetPreference(limit == 4 ? 4 : 1);
    }

    private void StopBoost()
    {
        monitor?.Dispose();
        monitor = null;
        boostLimit = 1;
        StopHints();
        if (!ReferenceEquals(activity, MainActivity.CurrentActivity)) return;
        PerformanceProfile.SetBoostLimit(1);
        // 停止监测不是一次允许增强的采样，直接作废尚未提交的授权请求。
        RootBoost.SetLimitUnknown();
    }

    /// <summary>撤销本次前台期间的请求，已入队的通知不再触碰窗口。</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        PerformanceProfile.Changed -= OnLevelChanged;
        StopBoost();
        SetPreference(1);
    }

    private void SetPreference(int level)
    {
        if (level != 4) StopHints();
        if (level == 1 && originalRate == null && originalViewRate == null) return;
        try
        {
            Window? window = activity.Window;
            if (window?.Attributes is not { } attributes) return;
            View? view = window.DecorView;
            Display.Mode? mode = level == 1 ? null : SelectMode(view?.Display, level);
            bool boost = level == 4 && mode != null;
            if (!boost) StopHints();
            if (mode != null && originalRate == null)
            {
                originalRate = attributes.PreferredRefreshRate;
                originalMode = attributes.PreferredDisplayModeId;
            }
            if (originalRate is float baseline)
            {
                float rate = mode?.RefreshRate ?? baseline;
                // 旧系统用同分辨率模式；Android 14 起让系统按窗口帧率建议选择无缝切换。
                int modeId = boost ? OperatingSystem.IsAndroidVersionAtLeast(34) ? 0 : mode!.ModeId : originalMode;
                if (attributes.PreferredRefreshRate != rate || attributes.PreferredDisplayModeId != modeId)
                {
                    attributes.PreferredRefreshRate = rate;
                    attributes.PreferredDisplayModeId = modeId;
                    window.Attributes = attributes;
                }
                if (mode == null) originalRate = null;
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(35) && view != null)
            {
                if (boost) originalViewRate ??= view.RequestedFrameRate;
                if (originalViewRate is float previous)
                {
                    view.RequestedFrameRate = boost ? mode!.RefreshRate : previous;
                    if (!boost) originalViewRate = null;
                }
            }
            if (boost && OperatingSystem.IsAndroidVersionAtLeast(31)) StartHints(window, mode!.RefreshRate);
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法更新当前窗口的刷新率偏好");
        }
    }

    /// <summary>只选当前分辨率支持的模式，避免切换分辨率和拉伸画面。</summary>
    private static Display.Mode? SelectMode(Display? display, int level)
    {
        if (display?.GetMode() is not { } current || display.GetSupportedModes() is not { } modes) return null;
        float target = level switch { 0 => 60, 2 => 90, _ => 120 };
        return modes.Where(mode => mode.PhysicalWidth == current.PhysicalWidth && mode.PhysicalHeight == current.PhysicalHeight &&
                float.IsFinite(mode.RefreshRate) && mode.RefreshRate > 0)
            .OrderBy(mode => level == 4 ? -mode.RefreshRate : Math.Abs(mode.RefreshRate - target))
            .ThenByDescending(mode => mode.RefreshRate).FirstOrDefault();
    }

    /// <summary>仅对自身主线程提交帧预算和真实帧耗时，由 Android 决定频率和核心分配。</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("android31.0")]
    private void StartHints(Window window, float rate)
    {
        long budget = (long)(1_000_000_000d / rate);
        if (hints != null)
        {
            hints.UpdateTargetWorkDuration(budget);
            return;
        }
        if (activity.GetSystemService(Context.PerformanceHintService) is not PerformanceHintManager manager) return;
        reportInterval = Math.Max(16, manager.PreferredUpdateRateNanos / 1_000_000);
        hints = manager.CreateHintSession([Process.MyPid()], budget);
        if (hints == null) return;
        try { window.FrameMetricsAvailable += OnFrame; }
        catch { StopHints(); throw; }
    }

    /// <summary>按系统建议限速上报，不启动持续绘制或伪造负载。</summary>
    private void OnFrame(object? sender, Window.FrameMetricsAvailableEventArgs e)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31) || hints == null || disposed) return;
        long now = SystemClock.ElapsedRealtime();
        if (now < nextReport || e.FrameMetrics is not { } metrics) return;
        nextReport = now + reportInterval;
        try
        {
            long duration = metrics.GetMetric((int)FrameMetricsId.TotalDuration);
            if (duration > 0) hints.ReportActualWorkDuration(duration);
        }
        catch (Exception error)
        {
            Log.Debug(error, "系统不接受帧耗时提示");
            StopHints();
        }
    }

    private void StopHints()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31) || hints == null) return;
        using PerformanceHintManager.Session session = hints;
        hints = null;
        try { if (activity.Window is { } window) window.FrameMetricsAvailable -= OnFrame; }
        catch (Exception error) { Log.Debug(error, "窗口帧监听已失效"); }
        try { session.Close(); }
        catch (Exception error) { Log.Debug(error, "系统调度提示已失效"); }
    }
}
