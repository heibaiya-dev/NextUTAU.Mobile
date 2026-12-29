using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.OS.Health;
using Avalonia.Threading;
using Serilog;
using Environment = System.Environment;

namespace OpenUtauMobile.Android.Services.Performance;

/// <summary>只在前台最高档采样。系统服务可能阻塞，所有查询均在后台串行执行。</summary>
internal sealed class AndroidBoostMonitor : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private long previousTime, previousCpu;
    private bool cpuHeadroomSupported = true;

    internal AndroidBoostMonitor(Action<int> publish)
    {
        CancellationToken token = stop.Token;
        _ = Task.Run(() => MonitorAsync(publish, token));
    }

    /// <summary>压力上升立即退让，连续三次恢复才提档，避免在阈值附近反复重载模型。</summary>
    private async Task MonitorAsync(Action<int> publish, CancellationToken token)
    {
        int current = -1, healthy = 0;
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                int limit;
                try { limit = ReadLimit(); }
                catch (Exception error)
                {
                    Log.Debug(error, "无法读取 Android 资源余量，使用普通调度");
                    limit = 1;
                }
                if (limit <= current) healthy = 0;
                if (limit == current || current >= 0 && limit > current && ++healthy < 3) continue;
                current = limit;
                healthy = 0;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested) publish(limit);
                });
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>内存先扣除系统低内存阈值；温控、省电和可用核心数优先于性能偏好。</summary>
    private int ReadLimit()
    {
        Context context = Application.Context;
        if (context.GetSystemService(Context.ActivityService) is not ActivityManager manager ||
            context.GetSystemService(Context.PowerService) is not PowerManager power) return 1;
        using ActivityManager.MemoryInfo memory = new();
        manager.GetMemoryInfo(memory);
        long freeMiB = (memory.AvailMem - memory.Threshold) >> 20;
        if (memory.LowMemory || freeMiB < 384) return 0;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            ThermalStatus thermal = power.CurrentThermalStatus;
            if (thermal >= ThermalStatus.Severe) return 0;
            if (thermal >= ThermalStatus.Moderate) return 1;
        }
        // 冷启动要同时装入声学、声码器与预测模型；不足 1.5 GiB 时改为串行准备。
        if (manager.IsLowRamDevice || freeMiB < 1536 || power.IsPowerSaveMode) return 1;

        int cores = Environment.ProcessorCount;
        if (cores < 3 || CpuBusy(context, cores)) return 1;
        return 4;
    }

    /// <summary>Android 16 起优先读取系统 CPU 余量；旧设备只统计本进程，不依赖受限的 /proc/stat。</summary>
    private bool CpuBusy(Context context, int cores)
    {
        long now = SystemClock.ElapsedRealtime(), cpu = Process.ElapsedCpuTime;
        bool busy = previousTime > 0 && now > previousTime && cpu - previousCpu > (now - previousTime) * (cores - 0.5);
        previousTime = now;
        previousCpu = cpu;
        if (cpuHeadroomSupported && OperatingSystem.IsAndroidVersionAtLeast(36))
        {
            try
            {
                if (context.GetSystemService(Context.SystemHealthService) is SystemHealthManager health &&
                    health.GetCpuHeadroom(null) is >= 0 and < 6) return true;
            }
            catch (Exception error)
            {
                cpuHeadroomSupported = false;
                Log.Debug(error, "当前设备不提供系统 CPU 余量，改用本进程采样");
            }
        }
        return busy;
    }

    /// <summary>退出最高档即停止采样，排队中的旧回调也不再触碰新窗口。</summary>
    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
    }
}
