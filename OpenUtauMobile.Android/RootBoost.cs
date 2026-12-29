using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Widget;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using Serilog;
using App = Android.App.Application;
using AndroidProcess = Android.OS.Process;

namespace NextUtau.PerformanceUI;

/// <summary>仅在用户勾选并确认后，向设备已有的授权管理器申请本次前台 UI 线程的调度增强。</summary>
internal static class RootBoost
{
    private static bool registered, foreground, requesting, limited, limitKnown;
    private static bool requestPending;
    private static int? previous;
    private static int selectionGeneration;

    /// <summary>生命周期回调在 Android 主线程执行。切至后台或离开最高档时恢复，不自动重申请。</summary>
    internal static void SetForeground(bool active)
    {
        if (!registered)
        {
            PerformanceProfile.BoostRequested += Request;
            PerformanceProfile.Changed += level =>
            {
                // 已离开最高档的请求，即使后来切回，也不应复用先前的授权结果。
                selectionGeneration++;
                requestPending = false;
                if (level != 4) Restore();
            };
            registered = true;
        }
        foreground = active;
        if (!active)
        {
            // 授权框可能晚于下一次恢复才返回，旧前台周期的结果不能在新周期继续生效。
            selectionGeneration++;
            requestPending = false;
            Restore();
        }
    }

    /// <summary>首次采样完成前不允许提交授权；该次采样若受限则立即撤销本次增强。</summary>
    internal static void SetLimitUnknown()
    {
        limitKnown = false;
        limited = true;
        requestPending = false;
        selectionGeneration++;
        Restore();
    }

    /// <summary>系统余量不足时立即撤销本次增强；余量恢复也不重放已失效授权。</summary>
    internal static void SetLimited(bool value)
    {
        if (limitKnown && limited == value) return;
        // 仅本轮首次采样可以消耗等待中的手动确认，后续解除限制不补发。
        bool submit = !limitKnown && !value && requestPending;
        requestPending = false;
        limitKnown = true;
        limited = value;
        if (value)
        {
            selectionGeneration++;
            Restore();
        }
        else if (submit)
        {
            Request();
        }
    }

    private static void Restore()
    {
        if (previous is not int nice) return;
        try
        {
            int pid = AndroidProcess.MyPid();
            // 系统可能已因前后台切换重新调度主线程，不覆盖系统的新值。
            if ((int)AndroidProcess.GetThreadPriority(pid) == nice - 1)
                AndroidProcess.SetThreadPriority(pid, (Android.OS.ThreadPriority)nice);
            previous = null;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to restore UI thread priority");
        }
    }

    private static void Request()
    {
        if (!foreground || requesting || previous != null || PerformanceProfile.Level != 4) return;
        if (!limitKnown)
        {
            requestPending = true;
            return;
        }
        if (limited) return;
        requestPending = false;
        _ = RequestAsync();
    }

    private static async Task RequestAsync()
    {
        requesting = true;
        bool granted = false;
        int pid = AndroidProcess.MyPid();
        int uid = AndroidProcess.MyUid();
        int original = 0, generation = selectionGeneration;
        try
        {
            original = (int)AndroidProcess.GetThreadPriority(pid);
            if (original <= -12) return;
            // Android toybox 的 -n 是增量而非绝对值。只操作当前 UID 下的主线程，且只提高一级。
            string command = FormattableString.Invariant(
                $"[ \"$(/system/bin/stat -c %u /proc/{pid})\" = {uid} ] && /system/bin/toybox renice -n -1 -p {pid}");
            granted = await Task.Run(() =>
            {
                using var builder = new Java.Lang.ProcessBuilder("su", "-c", command);
                using var helper = builder.Start();
                if (helper == null) return false;
                // 带超时的 WaitFor 从 API 26 才提供，使用可取消的等待兼容 Android 7。
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var stop = timeout.Token.Register(() =>
                {
                    try { helper.Destroy(); }
                    catch (Exception e) { Log.Debug(e, "Root request already ended"); }
                });
                return helper.WaitFor() == 0 && (int)AndroidProcess.GetThreadPriority(pid) == original - 1;
            });
        }
        catch (Exception e)
        {
            Log.Information("Optional Android priority adjustment unavailable: {Reason}", e.Message);
        }
        finally
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                requesting = false;
                if (granted) previous = original;
                if (!foreground || PerformanceProfile.Level != 4 || generation != selectionGeneration)
                {
                    Restore();
                    return;
                }
                bool zh = LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language)
                    .StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                string message = previous != null
                    ? zh ? "已增强前台界面线程，切至后台时恢复。" : "UI thread boosted until the app leaves the foreground."
                    : zh ? "未启用 Root 增强，仍可正常使用性能档位。" : "Root boost is off. Your performance profile still works.";
                Toast.MakeText(App.Context, message, ToastLength.Long)?.Show();
            });
        }
    }
}
