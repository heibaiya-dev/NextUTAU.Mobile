using System;
using System.Collections.Generic;
using System.Threading;
using NAudio.Wave;
using NextUTAU.Watermarks;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.Services.Performance;

namespace OpenUtauMobile.NextAudio;

/// <summary>只复用热更新已有的本机设备码。共享不可变标记，每次播放或导出独立创建流状态。</summary>
internal static class MobileAudioMark
{
    private static readonly Lock Gate = new();
    private static string? cachedCode;
    private static string? cachedTarget;
    private static AudioMark? cachedMark;

    /// <summary>获取输出开始时的本机标记。引导或沙箱尚未就绪时不另造身份，也不缓存缺失状态。</summary>
    internal static AudioMark? Current
    {
        get
        {
            string? code = MobileUpdatePlatform.HotfixDeviceHex ?? HotfixService.Current.Code;
            if (code is not { Length: 32 or 35 }) return null;
            string? target = MobileUpdatePlatform.ScreenTarget;
            lock (Gate)
            {
                if (code == cachedCode && target == cachedTarget) return cachedMark;
                for (int i = 0; i < code.Length; i++)
                {
                    bool separator = code.Length == 35 && i % 9 == 8;
                    if (separator ? code[i] != '-' : !char.IsAsciiHexDigit(code[i])) return null;
                }
                try { cachedMark = new AudioMark(code, target); }
                catch (Exception error) when (error is FormatException or ArgumentOutOfRangeException)
                {
                    // 标识无效时透传音频，不让异常或标识进入播放、导出日志。
                    return null;
                }
                cachedCode = code;
                cachedTarget = target;
                return cachedMark;
            }
        }
    }

    /// <summary>平台完成设备选择和回退后再装饰一次，不改变后端的初始化顺序。</summary>
    internal static void AttachOutput()
    {
        IAudioOutput output = PlaybackManager.Inst.AudioOutput;
        if (output is not MarkedOutput) PlaybackManager.Inst.AudioOutput = new MarkedOutput(output);
    }

    /// <summary>只在工程播放换源时标记。暂停和恢复沿用同一采样源，试听和设备操作透传。</summary>
    private sealed class MarkedOutput(IAudioOutput output) : IAudioOutput, IAudioLatencySource, IDisposable
    {
        public PlaybackState PlaybackState => output.PlaybackState;
        public int DeviceNumber => output.DeviceNumber;
        public double? OutputLatencyMilliseconds => (output as IAudioLatencySource)?.OutputLatencyMilliseconds;

        /// <summary>在进入设备线程前创建本次输出的标记流，读取采样时不访问设备码。</summary>
        public void Init(ISampleProvider sampleProvider)
        {
            if (PlaybackManager.Inst.PlayingMaster && Current is { } mark)
                sampleProvider = mark.Wrap(sampleProvider);
            output.Init(sampleProvider);
        }

        public void SelectDevice(Guid guid, int deviceNumber) => output.SelectDevice(guid, deviceNumber);
        public List<AudioOutputDevice> GetOutputDevices() => output.GetOutputDevices();
        public long GetPosition() => output.GetPosition();
        public void Pause() => output.Pause();
        public void Play() => output.Play();
        public void Stop() => output.Stop();
        public void Dispose() => (output as IDisposable)?.Dispose();
    }
}
