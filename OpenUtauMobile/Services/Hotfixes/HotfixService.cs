using System;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>主视图和原生前台生命周期共同拥有的串行检查器。界面事件只在 UI 线程发布。</summary>
public sealed class HotfixService
{
    internal static HotfixService Current { get; } = new();
    internal static bool Supported => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim gate = new(1, 1);
    private HotfixStore? store;
    private HotfixDevice? device;
    private HotfixSnapshot? snapshot;
    private CancellationTokenSource? checking;
    private IDisposable? nextCheck;
    private IDisposable? routeChange;
    private DateTimeOffset nextIndex;
    private bool attached;
    private bool foreground;
    private bool guideCompleted;
    private bool sponsorThanksShown;
    private bool initializing;
    private bool watching;
    private readonly TaskCompletionSource initialCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HotfixSnapshot? restriction;

    /// <summary>仅等待本地验签；外部打开请求不必等待首次联网。</summary>
    public static Task LocalAccessReady => OperatingSystem.IsAndroid() ? Current.initialCheck.Task : Task.CompletedTask;

    /// <summary>Android 宿主和应用视图使用同一项已验证的设备限制。</summary>
    public static bool IsAccessDenied => Current.DeniedReason != null;
    internal string? DeniedReason => restriction?.Catalog.IsCurrent(DateTimeOffset.UtcNow) == true
        ? restriction.LocalPlan.DeniedReason : null;

    /// <summary>索引切换时会暂时发布空快照；只有已验证的后续清单才能提前解除限制。</summary>
    private void ApplySnapshot(HotfixSnapshot? value)
    {
        snapshot = value;
        if (value == null || !value.Catalog.IsCurrent(DateTimeOffset.UtcNow)) return;
        if (value.LocalPlan.DeniedReason != null) restriction = value;
        else if (restriction != null && value.Catalog.Revision > restriction.Catalog.Revision) restriction = null;
    }

    private HotfixService() { }

    internal event Action? Changed;
    internal event Action<int, int>? Progress;
    internal HotfixSettings Settings { get; private set; } = HotfixSettings.Default;
    internal bool Saving { get; private set; }
    internal bool Busy => checking != null;
    internal bool Failed { get; private set; }
    internal bool Ready => device != null && !initializing;
    internal bool CanScan => Ready && !Saving && attached && foreground && guideCompleted;
    internal string? Code => device?.Code;
    internal string? Rid => device?.Rid;
    internal string? Version => device?.Version;
    internal DateTimeOffset? LastCheck { get; private set; }
    internal long Revision => snapshot?.Catalog.Revision ?? 0;
    internal HotfixPlan Plan => snapshot?.Catalog.IsCurrent(DateTimeOffset.UtcNow) == true
        ? snapshot.Plan : HotfixPlan.Empty;

    /// <summary>仅展示系统能覆盖安装的最高构建，不能把已经安装的版本当成新更新。</summary>
    internal AndroidOffer? Update => Plan.Update is { } offer &&
        MobileUpdatePlatform.Installer is { InstalledVersionCode: > 0 } platform &&
        offer.Package.VersionCode > platform.InstalledVersionCode ? offer : null;

    /// <summary>下载可能跨过撤回或名单变更；移交系统前必须再次在线确认，不使用离线结果。</summary>
    internal async Task<bool> ConfirmUpdateAsync(AndroidOffer expected, CancellationToken token)
    {
        if (IsAccessDenied || !CanScan || Busy || Update != expected) return false;
        token.ThrowIfCancellationRequested();
        bool refreshed = await ScanAsync(true, token);
        token.ThrowIfCancellationRequested();
        return refreshed && !IsAccessDenied && CanScan && !Busy && Update == expected;
    }

    /// <summary>等本轮检查结束再展示，避免在索引刷新期间提前使用即将撤回的缓存。</summary>
    internal bool SponsorThanksPending => !IsAccessDenied && !sponsorThanksShown && CanScan && !Busy && Plan.SponsorThanks;

    /// <summary>显示后先在本次进程内去重，再保存到沙箱，避免复查或视图重建时重弹。</summary>
    internal async Task MarkSponsorThanksShownAsync()
    {
        if (sponsorThanksShown || store == null) return;
        sponsorThanksShown = true;
        try { await Task.Run(store.MarkSponsorThanksShown); }
        catch (Exception error) when (HotfixSource.Recoverable(error))
        {
            Log.Warning("无法保存致谢展示记录：{Category}", error.GetType().Name);
        }
    }

    /// <summary>由 Android 主 Activity 或 iOS 应用激活事件调用，退到后台时立即中断请求。</summary>
    public static void SetForeground(bool value)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetForeground(value));
            return;
        }
        if (Current.foreground == value) return;
        Current.foreground = value;
        Current.Restart();
    }

    /// <summary>引导正常关闭后再放行首次联网，不因打开设置、旋转屏幕或弹窗重建而提前检查。</summary>
    internal void CompleteGuide()
    {
        if (guideCompleted) return;
        guideCompleted = true;
        Restart();
    }

    internal void Attach(bool value)
    {
        if (!Supported || attached == value) return;
        attached = value;
        if (value)
        {
            guideCompleted |= Preferences.Default.WelcomeGuideCompleted;
            if (!Ready && !initializing) _ = InitializeAsync();
        }
        Restart();
    }

    private async Task InitializeAsync()
    {
        initializing = true;
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root)) throw new IOException("应用沙箱不可用。");
            store = new(Path.Combine(root, "NEXTUTAU", "Hotfixes"), HotfixSource.Create());
            string language = CultureInfo.InstalledUICulture.Name;
            bool optionalSeed = OperatingSystem.IsAndroid() && MobileUpdatePlatform.HotfixDeviceHex != null;
            (Settings, device, sponsorThanksShown) = await Task.Run(() =>
                (store.LoadSettings(), HotfixDevice.Create(store.LoadSeed(optionalSeed), language), store.SponsorThanksShown));
            ApplySnapshot(await Task.Run(() => store.LoadLocal(device, Settings)));
            Failed = false;
        }
        catch (Exception error)
        {
            Failed = true;
            Log.Warning("不能初始化移动热更新：{Category}", error.GetType().Name);
        }
        finally
        {
            initializing = false;
            initialCheck.TrySetResult();
            Restart();
        }
    }

    /// <summary>先撤销旧决策，持久化成功后才可根据新选择发起请求。</summary>
    internal async Task<bool> ConfigureAsync(HotfixSettings value)
    {
        if (!Ready || Saving || store == null || IsAccessDenied) return false;
        HotfixSettings previous = Settings;
        Saving = true;
        Settings = value;
        snapshot = null;
        Restart();
        try
        {
            await Task.Run(() => store.SaveSettings(value));
            Failed = false;
            return true;
        }
        catch (Exception error) when (HotfixSource.Recoverable(error))
        {
            Settings = previous;
            Failed = true;
            return false;
        }
        finally
        {
            Saving = false;
            Restart();
        }
    }

    private void Restart()
    {
        nextCheck?.Dispose();
        routeChange?.Dispose();
        checking?.Cancel();
        checking = null;
        ForgetLocation();
        Progress?.Invoke(0, 0);
        if (!CanScan)
        {
            if (watching) NetworkChange.NetworkAddressChanged -= OnNetworkChange;
            watching = false;
            Changed?.Invoke();
            return;
        }
        if (!watching)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkChange;
                watching = true;
            }
            catch (Exception error) when (error is NetworkInformationException or NotSupportedException)
            {
                // 不支持此通知的平台仍会在恢复前台和定时检查时重新确认出口。
            }
        }
        CheckNow();
    }

    private void ForgetLocation()
    {
        if (snapshot != null) snapshot = snapshot with { Plan = snapshot.LocalPlan };
    }

    private void OnNetworkChange(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (!CanScan || snapshot?.Regional != true) return;
        ForgetLocation();
        checking?.Cancel();
        checking = null;
        Progress?.Invoke(0, 0);
        Changed?.Invoke();
        routeChange?.Dispose();
        routeChange = DispatcherTimer.RunOnce(() =>
        {
            if (CanScan && !Busy) _ = ScanAsync(DateTimeOffset.UtcNow >= nextIndex);
        }, TimeSpan.FromSeconds(3));
    });

    internal void CheckNow()
    {
        if (!CanScan || Busy) return;
        routeChange?.Dispose();
        _ = ScanAsync(true);
    }

    /// <summary>周期从上次索引检查开始计算；若签名更早到期，在到期时立即撤回并补查。</summary>
    private void Schedule()
    {
        if (!CanScan) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset due = nextIndex;
        if (snapshot != null && snapshot.Catalog.ExpiresAt > now && snapshot.Catalog.ExpiresAt < due)
            due = snapshot.Catalog.ExpiresAt;
        TimeSpan delay = due - now;
        if (delay <= TimeSpan.Zero) delay = TimeSpan.FromSeconds(1);
        nextCheck = DispatcherTimer.RunOnce(CheckNow, delay > Interval ? Interval : delay);
    }

    private async Task<bool> ScanAsync(bool refreshIndex, CancellationToken token = default)
    {
        if (store == null || device == null) return false;
        nextCheck?.Dispose();
        using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        checking = operation;
        ForgetLocation();
        Changed?.Invoke();
        if (refreshIndex) nextIndex = DateTimeOffset.UtcNow + Interval;
        bool acquired = false;
        try
        {
            await gate.WaitAsync(operation.Token);
            acquired = true;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(1));
            HotfixSettings settings = Settings;
            HotfixDevice current = device with { Language = CultureInfo.InstalledUICulture.Name };
            void Publish(HotfixSnapshot? value) => Dispatcher.UIThread.Post(() =>
            {
                if (checking != operation) return;
                ApplySnapshot(value);
                Changed?.Invoke();
            });
            void Report(int done, int total) => Dispatcher.UIThread.Post(() =>
            {
                if (checking == operation) Progress?.Invoke(done, total);
            });
            HotfixSnapshot result = await Task.Run(() => store.SyncAsync(current, settings, refreshIndex,
                Publish, Report, deadline.Token), deadline.Token);
            if (checking != operation || operation.IsCancellationRequested) return false;
            ApplySnapshot(result);
            if (refreshIndex) LastCheck = DateTimeOffset.Now;
            Failed = result.Incomplete || !result.Catalog.IsCurrent(DateTimeOffset.UtcNow);
            return !Failed;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            if (checking != operation) return false;
            Failed = true;
            ForgetLocation();
            Log.Warning("移动热更新未完成：{Category}", error.GetType().Name);
            return false;
        }
        finally
        {
            if (acquired) gate.Release();
            if (checking == operation)
            {
                checking = null;
                Progress?.Invoke(0, 0);
                Changed?.Invoke();
                Schedule();
            }
        }
    }
}
