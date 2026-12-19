using System;
using System.Collections.Generic;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Audio;
using OpenUtauMobile.Tools;
using Serilog;
using Debug = System.Diagnostics.Debug;

namespace OpenUtauMobile.Android.Services.Audio
{
    public class AudioTrackOutput : IAudioOutput
    {
        // 只保护播放状态和非阻塞设备操作。解码、渲染都在锁外进行。
        private readonly object _gate = new();
        private AudioTrack? _audioTrack;
        private Thread? _playbackThread;
        private PlaybackState _state;
        private ISampleProvider? _sampleProvider;
        private readonly int _bufferSize;
        private const Encoding WaveFormat = Encoding.PcmFloat;
        private const int SampleRate = 44100;

        /// <summary>返回当前会话状态，不在界面每帧更新时访问 JNI。</summary>
        public PlaybackState PlaybackState
        {
            get { lock (_gate) return _state; }
        }
        public int DeviceNumber { get; set; } = 0; // Android不能选择设备
        
        /// <summary>
        /// 列出可用播放设备
        /// </summary>
        /// <returns></returns>
        public List<AudioOutputDevice> GetOutputDevices()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.M)
            {
                // Android6 以下版本不支持列出音频设备
                return [];
            }

            Context context = Application.Context;
            Java.Lang.Object? audioManagerObject = context.GetSystemService(Context.AudioService);
            if (audioManagerObject is not AudioManager audioManager) return [];
            AudioDeviceInfo[]? devices = audioManager.GetDevices(GetDevicesTargets.Outputs);
            if (devices == null || devices.Length == 0)
            {
                return [];
            }
            List<AudioOutputDevice> deviceList = [];
            for (int i = 0; i < devices.Length; i++)
            {
                AudioDeviceInfo device = devices[i];
                deviceList.Add(new AudioOutputDevice
                {
                    api = "AudioTrack",
                    name = (device.ProductName ?? "") + " " + device.Type,
                    deviceNumber = i,
                    guid = GuidTools.CreateGuidFromStrings(device.Id.ToString(), device.Type.ToString()),
                });
            }
            foreach (AudioOutputDevice device in deviceList)
            {
                Debug.WriteLine($"找到音频输出设备: {device.name}, guid: {device.guid}");
            }
            return deviceList;
        }

        /// <summary>每帧两个浮点采样，内核时钟使用单声道字节数。</summary>
        public long GetPosition()
        {
            lock (_gate)
            {
                if (_audioTrack == null || _state == PlaybackState.Stopped) return 0;
                try
                {
                    return (long)(uint)_audioTrack.PlaybackHeadPosition * sizeof(float);
                }
                catch (Java.Lang.IllegalStateException error)
                {
                    FailLocked(error);
                    return 0;
                }
            }
        }

        /// <summary>构造失败交给宿主回退到其他后端，不返回不可用的输出实例。</summary>
        public AudioTrackOutput()
        {
            _bufferSize = AudioTrack.GetMinBufferSize(SampleRate, ChannelOut.Stereo, WaveFormat);
            if (_bufferSize <= 0) throw new InvalidOperationException($"AudioTrack 缓冲区不可用：{_bufferSize}");
            _audioTrack = CreateTrack();
            if (!string.IsNullOrEmpty(OpenUtau.Core.Util.Preferences.Default.PlaybackDevice))
            {
                SelectDevice(Guid.Empty, OpenUtau.Core.Util.Preferences.Default.PlaybackDeviceNumber);
            }
        }

        private AudioTrack CreateTrack()
        {
            using AudioAttributes.Builder attributes = new();
            attributes.SetUsage(AudioUsageKind.Media);
            attributes.SetContentType(AudioContentType.Music);
            using AudioFormat.Builder format = new();
            format.SetSampleRate(SampleRate);
            format.SetChannelMask(ChannelOut.Stereo);
            format.SetEncoding(WaveFormat);
            using AudioTrack.Builder builder = new();
            using AudioAttributes audioAttributes = attributes.Build() ?? throw new InvalidOperationException("无法创建音频属性。");
            using AudioFormat audioFormat = format.Build() ?? throw new InvalidOperationException("无法创建音频格式。");
            builder.SetAudioAttributes(audioAttributes);
            builder.SetAudioFormat(audioFormat);
            builder.SetBufferSizeInBytes(_bufferSize);
            builder.SetTransferMode(AudioTrackMode.Stream);
            AudioTrack track = builder.Build() ?? throw new InvalidOperationException("无法创建 AudioTrack。");
            if (track.State == AudioTrackState.Initialized) return track;
            track.Dispose();
            throw new InvalidOperationException("AudioTrack 未初始化。");
        }

        /// <summary>换源时先让旧线程失效，防止它再向同一设备写入上一段音频。</summary>
        public void Init(ISampleProvider sampleProvider)
        {
            if (sampleProvider.WaveFormat.SampleRate != SampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, SampleRate);
            }
            if (sampleProvider.WaveFormat.Channels == 1) sampleProvider = sampleProvider.ToStereo();
            if (sampleProvider.WaveFormat.Channels != 2) throw new NotSupportedException("仅支持单声道或双声道音频。");
            lock (_gate)
            {
                StopLocked();
                _sampleProvider = sampleProvider;
            }
        }

        public void Pause()
        {
            lock (_gate)
            {
                if (_state != PlaybackState.Playing) return;
                try
                {
                    _audioTrack!.Pause();
                    _state = PlaybackState.Paused;
                }
                catch (Exception error) { FailLocked(error); }
            }
        }

        public void Play()
        {
            lock (_gate)
            {
                if (_state == PlaybackState.Playing || _sampleProvider == null) return;
                try
                {
                    _audioTrack ??= CreateTrack();
                    _audioTrack.Play();
                    _state = PlaybackState.Playing;
                    if (_playbackThread != null)
                    {
                        Monitor.PulseAll(_gate);
                        return;
                    }
                    ISampleProvider source = _sampleProvider;
                    _playbackThread = new Thread(() => PlaybackLoop(source)) { IsBackground = true, Name = "AudioTrack" };
                    _playbackThread.Start();
                }
                catch (Exception error) { FailLocked(error); }
            }
        }

        /// <summary>暂停保留未写完的缓冲。停止只撤销线程所有权，不等待解码器或系统声卡。</summary>
        private void PlaybackLoop(ISampleProvider source)
        {
            try
            {
                float[] buffer = new float[_bufferSize / sizeof(float)];
                int offset = 0, count = 0;
                while (true)
                {
                    lock (_gate)
                    {
                        while (_playbackThread == Thread.CurrentThread && _state == PlaybackState.Paused)
                            Monitor.Wait(_gate);
                        if (_playbackThread != Thread.CurrentThread) return;
                        if (offset < count)
                        {
                            int written = _audioTrack!.Write(buffer, offset, count - offset, WriteMode.NonBlocking);
                            if (written < 0) throw new InvalidOperationException($"AudioTrack 写入失败：{written}");
                            offset += written;
                            if (written == 0) Monitor.Wait(_gate, 5);
                            continue;
                        }
                    }
                    count = source.Read(buffer, 0, buffer.Length);
                    offset = 0;
                    if ((uint)count > (uint)buffer.Length) throw new InvalidOperationException("音频源返回了无效的采样数。");
                    if (count == 0)
                    {
                        lock (_gate)
                        {
                            if (_playbackThread == Thread.CurrentThread) StopLocked(drain: true);
                        }
                        return;
                    }
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (_playbackThread == Thread.CurrentThread) FailLocked(error);
                }
            }
        }

        /// <summary>
        /// 选择音频输出设备
        /// </summary>
        /// <param name="guid"></param>
        /// <param name="deviceNumber">主要依据</param>
        public void SelectDevice(Guid guid, int deviceNumber)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.M || _audioTrack == null)
            {
                Log.Warning("当前系统版本不支持手动选择音频设备或 AudioTrack 未初始化");
                return;
            }
            if (string.IsNullOrEmpty(OpenUtau.Core.Util.Preferences.Default.PlaybackDevice) && deviceNumber == 0)
            {
                Log.Information("未指定音频输出设备，保持系统默认路由");
                return;
            }
            try
            {
                // 获取当前所有可用的输出设备
                Context context = Application.Context;
                AudioManager? audioManager = context.GetSystemService(Context.AudioService) as AudioManager;
                AudioDeviceInfo[]? devices = audioManager?.GetDevices(GetDevicesTargets.Outputs);

                if (devices == null) return;

                // 根据传入的 deviceNumber 找到对应的设备对象
                if (deviceNumber < 0 || deviceNumber >= devices.Length) return;
                AudioDeviceInfo targetDevice = devices[deviceNumber];
            
                bool success;
                lock (_gate)
                {
                    if (_audioTrack == null) return;
                    success = _audioTrack.SetPreferredDevice(targetDevice);
                    if (success) DeviceNumber = deviceNumber;
                }
            
                if (success)
                {
                    Log.Information("已成功切换音频输出设备至: {DeviceName}", targetDevice.ProductName);
                }
                else
                {
                    Log.Warning("无法设置首选设备: {DeviceName}", targetDevice.ProductName);
                }
            }
            catch (Exception ex)
            {
                Log.Error("SelectDevice 失败: {Message}", ex.Message);
            }
        }

        public void Stop()
        {
            lock (_gate) StopLocked();
        }

        /// <summary>正常播完允许设备排空尾音；主动停止则立即清除队列。</summary>
        private void StopLocked(bool drain = false)
        {
            _sampleProvider = null;
            _playbackThread = null;
            Monitor.PulseAll(_gate);
            if (_state == PlaybackState.Stopped) return;
            _state = PlaybackState.Stopped;
            try
            {
                if (!drain)
                {
                    _audioTrack!.Pause();
                    _audioTrack.Flush();
                }
                _audioTrack!.Stop();
            }
            catch (Exception error) { FailLocked(error); }
        }

        /// <summary>设备失效或解码失败只终止当前会话；下次播放重新创建设备。</summary>
        private void FailLocked(Exception error)
        {
            _state = PlaybackState.Stopped;
            _playbackThread = null;
            _sampleProvider = null;
            Monitor.PulseAll(_gate);
            AudioTrack? failed = _audioTrack;
            _audioTrack = null;
            Log.Error(error, "AudioTrack 播放中断");
            try
            {
                failed?.Release();
                failed?.Dispose();
            }
            catch (Exception releaseError) { Log.Warning(releaseError, "释放 AudioTrack 失败"); }
        }
    }
}
