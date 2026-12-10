using System.Collections.Concurrent;
using System.Diagnostics;
using ConfAudioHub.Dsp;
using ConfAudioHub.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ConfAudioHub.Engine;

/// <summary>
/// Core real-time WASAPI audio routing &amp; mixing engine:
/// - Captures multiple Bluetooth headsets / USB dongles / Line-In endpoints concurrently
/// - Captures remote conference audio from the virtual speaker bridge
/// - Runs a 10ms master-clock mixing loop (48kHz float32)
/// - Feeds Dugan Auto-Mixed audio to the Virtual Mic bridge
/// - Feeds N-1 Mix-Minus (remote + other local teammates, excluding self) to each headset's Render endpoint
/// </summary>
public sealed class AudioRoutingEngine : IDisposable
{
    public const int MasterSampleRate = 48000;
    public const int FrameSamples = 480; // 10ms @ 48kHz

    private readonly object _lifecycleLock = new();
    private readonly DuganAutoMixer _autoMixer = new();
    private readonly ConcurrentDictionary<string, ChannelRuntime> _channels = new();

    private EngineConfig _config = new();
    private volatile bool _isRunning;
    private CancellationTokenSource? _cts;
    private Thread? _mixThread;

    // Virtual Microphone output (feeds meeting software's Mic via virtual cable)
    private OutputEndpointRuntime? _virtualMicOut;
    // Virtual Speaker input (receives meeting software's Speaker audio via virtual cable)
    private InputCaptureRuntime? _virtualSpeakerIn;
    // Optional Room Speaker output
    private OutputEndpointRuntime? _roomSpeakerOut;

    private float _conferenceOutLevelDb = -90.0f;
    private float _remoteInLevelDb = -90.0f;

    public bool IsRunning => _isRunning;

    public EngineConfig GetConfig()
    {
        lock (_lifecycleLock)
            return _config;
    }

    public void UpdateConfig(EngineConfig newConfig)
    {
        bool wasRunning;
        lock (_lifecycleLock)
        {
            wasRunning = _isRunning;
            _config = newConfig;
        }

        if (wasRunning)
        {
            Stop();
            Start();
        }
    }

    /// <summary>
    /// Hot-updates channel parameters (mute, gain, routing flags) without restarting audio streams.
    /// </summary>
    public bool PatchChannel(string channelId, Action<InputChannelConfig> mutator)
    {
        lock (_lifecycleLock)
        {
            var cfg = _config.Channels.FirstOrDefault(c => c.ChannelId == channelId);
            if (cfg is null) return false;
            mutator(cfg);
            return true;
        }
    }

    public List<AudioDeviceDto> ListDevices()
    {
        var list = new List<AudioDeviceDto>();
        using var enumerator = new MMDeviceEnumerator();

        string? defaultCaptureId = TryGetDefaultId(enumerator, DataFlow.Capture);
        string? defaultRenderId = TryGetDefaultId(enumerator, DataFlow.Render);

        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (dev)
                list.Add(new AudioDeviceDto(dev.ID, dev.FriendlyName, "Capture", dev.ID == defaultCaptureId));
        }

        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (dev)
                list.Add(new AudioDeviceDto(dev.ID, dev.FriendlyName, "Render", dev.ID == defaultRenderId));
        }

        return list;
    }

    private static string? TryGetDefaultId(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            using var dev = enumerator.GetDefaultAudioEndpoint(flow, Role.Communications);
            return dev.ID;
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> Start()
    {
        var warnings = new List<string>();
        lock (_lifecycleLock)
        {
            if (_isRunning) return warnings;

            _autoMixer.Reset();
            using var enumerator = new MMDeviceEnumerator();

            // 1. Open Virtual Mic bridge (Render endpoint that feeds virtual cable -> Meeting Mic)
            if (!string.IsNullOrWhiteSpace(_config.VirtualMicRenderDeviceId))
            {
                _virtualMicOut = OutputEndpointRuntime.TryOpen(enumerator, _config.VirtualMicRenderDeviceId);
                if (_virtualMicOut is null)
                    warnings.Add("虚拟麦克风写入端打开失败，请检查设备是否被独占或已断开。");
            }

            // 2. Open Virtual Speaker bridge (Capture endpoint receiving Meeting Speaker audio)
            if (!string.IsNullOrWhiteSpace(_config.VirtualSpeakerCaptureDeviceId))
            {
                _virtualSpeakerIn = InputCaptureRuntime.TryOpen(enumerator, _config.VirtualSpeakerCaptureDeviceId);
                if (_virtualSpeakerIn is null)
                    warnings.Add("虚拟扬声器采集端打开失败，将无法接收远端会议声音。");
            }

            // 3. Optional Room Speaker
            if (!string.IsNullOrWhiteSpace(_config.RoomSpeakerRenderDeviceId))
            {
                _roomSpeakerOut = OutputEndpointRuntime.TryOpen(enumerator, _config.RoomSpeakerRenderDeviceId);
                if (_roomSpeakerOut is null)
                    warnings.Add("会议室公共音箱打开失败。");
            }

            // 4. Open all participant channels (Capture Mic + optional Paired Headset Render)
            _channels.Clear();
            foreach (var chCfg in _config.Channels)
            {
                if (!chCfg.Enabled || string.IsNullOrWhiteSpace(chCfg.CaptureDeviceId))
                    continue;

                var cap = InputCaptureRuntime.TryOpen(enumerator, chCfg.CaptureDeviceId);
                if (cap is null)
                    warnings.Add($"输入通道「{chCfg.Label}」采集打开失败。");

                OutputEndpointRuntime? render = null;
                if (!string.IsNullOrWhiteSpace(chCfg.PairedRenderDeviceId))
                {
                    render = OutputEndpointRuntime.TryOpen(enumerator, chCfg.PairedRenderDeviceId);
                    if (render is null)
                        warnings.Add($"通道「{chCfg.Label}」配对耳机听筒打开失败。");
                }

                var runtime = new ChannelRuntime(chCfg, cap, render);
                _channels[chCfg.ChannelId] = runtime;
            }

            _cts = new CancellationTokenSource();
            _isRunning = true;

            _mixThread = new Thread(() => MixLoop(_cts.Token))
            {
                Name = "ConfAudioHub-MixLoop",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _mixThread.Start();
        }
        return warnings;
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (!_isRunning) return;
            _isRunning = false;
            _cts?.Cancel();
        }

        _mixThread?.Join(1500);
        _mixThread = null;

        lock (_lifecycleLock)
        {
            foreach (var ch in _channels.Values)
                ch.Dispose();
            _channels.Clear();

            _virtualMicOut?.Dispose();
            _virtualMicOut = null;

            _virtualSpeakerIn?.Dispose();
            _virtualSpeakerIn = null;

            _roomSpeakerOut?.Dispose();
            _roomSpeakerOut = null;

            _cts?.Dispose();
            _cts = null;
            _autoMixer.Reset();
            _conferenceOutLevelDb = -90.0f;
            _remoteInLevelDb = -90.0f;
        }
    }

    public EngineTelemetry GetTelemetry()
    {
        var chStats = new List<ChannelTelemetry>();
        foreach (var ch in _channels.Values)
        {
            chStats.Add(new ChannelTelemetry(
                ch.Config.ChannelId,
                ch.Config.Label,
                ch.Dsp.LastRmsDb,
                ChannelDsp.LinearToDb(ch.LastDuganGain),
                ch.Dsp.VoiceActive,
                ch.Capture is not null,
                ch.Capture?.RingBuffer.FillRatio ?? 0.0,
                ch.Capture?.RingBuffer.CurrentResampleRatio ?? 1.0
            ));
        }

        return new EngineTelemetry(_isRunning, _conferenceOutLevelDb, _remoteInLevelDb, chStats);
    }

    private void MixLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double nextTickMs = 0.0;

        float[] remoteFrame = new float[FrameSamples];
        float[] confOutFrame = new float[FrameSamples];
        float[] headsetMixFrame = new float[FrameSamples];

        while (!ct.IsCancellationRequested)
        {
            nextTickMs += 10.0; // 10ms master tick (480 samples @ 48kHz)

            // 1. Read remote conference audio from Virtual Speaker bridge
            Array.Clear(remoteFrame);
            if (_virtualSpeakerIn is not null)
            {
                _virtualSpeakerIn.RingBuffer.ReadResampled(remoteFrame);
            }
            _remoteInLevelDb = Math.Clamp(ComputeRmsDb(remoteFrame), -90.0f, 0.0f);

            // 2. Read & run per-channel DSP for every participant
            var activeList = _channels.Values.ToList();
            var duganInputs = new List<(string ChannelId, float[] Frame, bool Enabled)>(activeList.Count);

            foreach (var ch in activeList)
            {
                Array.Clear(ch.WorkFrame);
                if (ch.Capture is not null && ch.Config.Enabled)
                {
                    // Always drain ring buffer to prevent overflow and stale audio upon unmuting
                    ch.Capture.RingBuffer.ReadResampled(ch.WorkFrame);
                    if (ch.Config.Muted)
                    {
                        Array.Clear(ch.WorkFrame);
                        ch.Dsp.ResetMeter();
                    }
                    else
                    {
                        ch.Dsp.ProcessInPlace(
                            ch.WorkFrame,
                            ch.Config.InputGainDb,
                            ch.Config.NoiseGateThresholdDb,
                            ch.Config.EnableHighPass,
                            ch.Config.EnableAgc
                        );
                    }
                }

                bool feedsConf = ch.Config.Enabled && !ch.Config.Muted && ch.Config.SendToConference;
                duganInputs.Add((ch.Config.ChannelId, ch.WorkFrame, feedsConf));
            }

            // 3. Compute Dugan Gain-Sharing weights for conference uplink
            var duganGains = _autoMixer.ComputeGains(duganInputs, _config.EnableDuganAutoMix);

            // 4. Sum conference uplink -> Virtual Mic
            Array.Clear(confOutFrame);
            float confMasterLin = ChannelDsp.DbToLinear(_config.ConferenceMasterGainDb);

            foreach (var ch in activeList)
            {
                float dg = duganGains.GetValueOrDefault(ch.Config.ChannelId, 0.0f);
                ch.LastDuganGain = dg;

                if (!ch.Config.Enabled || ch.Config.Muted || !ch.Config.SendToConference || dg <= 0.0f)
                    continue;

                float g = dg * confMasterLin;
                for (int i = 0; i < FrameSamples; i++)
                    confOutFrame[i] += ch.WorkFrame[i] * g;
            }

            for (int i = 0; i < FrameSamples; i++)
                confOutFrame[i] = MathF.Tanh(confOutFrame[i]);

            _conferenceOutLevelDb = Math.Clamp(ComputeRmsDb(confOutFrame), -90.0f, 0.0f);
            _virtualMicOut?.WriteMonoFrame(confOutFrame);

            // 5. Distribute N-1 Mix-Minus to each participant's headset (Remote + Other Local Teammates, NEVER self)
            float remoteLin = ChannelDsp.DbToLinear(_config.RemoteReturnGainDb);
            float intercomLin = ChannelDsp.DbToLinear(_config.LocalIntercomGainDb);

            foreach (var target in activeList)
            {
                if (target.Render is null || !target.Config.Enabled)
                    continue;

                Array.Clear(headsetMixFrame);
                float outGain = ChannelDsp.DbToLinear(target.Config.OutputGainDb);

                if (target.Config.ReceiveConferenceAudio)
                {
                    for (int i = 0; i < FrameSamples; i++)
                        headsetMixFrame[i] += remoteFrame[i] * remoteLin;
                }

                if (target.Config.ReceiveLocalIntercom)
                {
                    foreach (var src in activeList)
                    {
                        // N-1 rule: strictly exclude self to prevent Bluetooth echo/stutter!
                        if (src.Config.ChannelId == target.Config.ChannelId)
                            continue;
                        if (!src.Config.Enabled || src.Config.Muted || !src.Config.SendToLocalIntercom)
                            continue;

                        for (int i = 0; i < FrameSamples; i++)
                            headsetMixFrame[i] += src.WorkFrame[i] * intercomLin;
                    }
                }

                for (int i = 0; i < FrameSamples; i++)
                    headsetMixFrame[i] = MathF.Tanh(headsetMixFrame[i] * outGain);

                target.Render.WriteMonoFrame(headsetMixFrame);
            }

            // 6. Optional Room Speaker (remote audio only, never local mics to prevent feedback)
            if (_roomSpeakerOut is not null)
            {
                for (int i = 0; i < FrameSamples; i++)
                    headsetMixFrame[i] = MathF.Tanh(remoteFrame[i] * remoteLin);
                _roomSpeakerOut.WriteMonoFrame(headsetMixFrame);
            }

            // Precise hybrid sleep + spin wait to stay locked to 10ms master tick
            double remaining = nextTickMs - sw.Elapsed.TotalMilliseconds;
            if (remaining > 2.0)
                Thread.Sleep((int)(remaining - 1.5));
            while (!ct.IsCancellationRequested && sw.Elapsed.TotalMilliseconds < nextTickMs)
                Thread.SpinWait(50);

            // Resync clock if OS stalled > 50ms
            if (sw.Elapsed.TotalMilliseconds - nextTickMs > 50.0)
                nextTickMs = sw.Elapsed.TotalMilliseconds;
        }
    }

    private static float ComputeRmsDb(ReadOnlySpan<float> frame)
    {
        float sumSq = 0.0f;
        for (int i = 0; i < frame.Length; i++)
            sumSq += frame[i] * frame[i];
        return ChannelDsp.LinearToDb(MathF.Sqrt(sumSq / Math.Max(1, frame.Length)));
    }

    public void Dispose() => Stop();

    private sealed class ChannelRuntime : IDisposable
    {
        public InputChannelConfig Config { get; }
        public InputCaptureRuntime? Capture { get; }
        public OutputEndpointRuntime? Render { get; }
        public ChannelDsp Dsp { get; } = new(MasterSampleRate);
        public float[] WorkFrame { get; } = new float[FrameSamples];
        public float LastDuganGain { get; set; } = 1.0f;

        public ChannelRuntime(InputChannelConfig config, InputCaptureRuntime? capture, OutputEndpointRuntime? render)
        {
            Config = config;
            Capture = capture;
            Render = render;
        }

        public void Dispose()
        {
            Capture?.Dispose();
            Render?.Dispose();
        }
    }

    /// <summary>
    /// Wraps a WASAPI Capture device, downmixing and resampling any native device format
    /// (e.g. Bluetooth HFP 16kHz mono or Line-In 44.1/48kHz stereo) into 48kHz mono float32.
    /// </summary>
    private sealed class InputCaptureRuntime : IDisposable
    {
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _rawBuffer;
        private readonly ISampleProvider _convertedProvider;
        private readonly float[] _readScratch = new float[4096];

        public DriftCompensatingRingBuffer RingBuffer { get; } = new(16384, 1920);

        private InputCaptureRuntime(MMDevice device)
        {
            _capture = new WasapiCapture(device, true, 20);
            _rawBuffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };

            ISampleProvider sp = _rawBuffer.ToSampleProvider();
            if (sp.WaveFormat.Channels == 2)
                sp = new StereoToMonoSampleProvider(sp);
            else if (sp.WaveFormat.Channels > 2)
                sp = new MultiChannelToMonoSampleProvider(sp);
            if (sp.WaveFormat.SampleRate != MasterSampleRate)
                sp = new WdlResamplingSampleProvider(sp, MasterSampleRate);

            _convertedProvider = sp;
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
        }

        public static InputCaptureRuntime? TryOpen(MMDeviceEnumerator enumerator, string deviceId)
        {
            MMDevice? dev = null;
            try
            {
                dev = enumerator.GetDevice(deviceId);
                return new InputCaptureRuntime(dev);
            }
            catch
            {
                dev?.Dispose();
                return null;
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0) return;
            _rawBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

            int read;
            while ((read = _convertedProvider.Read(_readScratch, 0, _readScratch.Length)) > 0)
            {
                RingBuffer.Write(_readScratch.AsSpan(0, read));
            }
        }

        public void Dispose()
        {
            try
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.StopRecording();
            }
            catch { }
            _capture.Dispose();
        }
    }

    /// <summary>
    /// Wraps a WASAPI Render endpoint, accepting 48kHz mono float32 frames and converting
    /// to the device's native mix format (sample rate &amp; channel count) for playback.
    /// </summary>
    private sealed class OutputEndpointRuntime : IDisposable
    {
        private readonly WasapiOut _out;
        private readonly BufferedWaveProvider _buffer;
        private readonly byte[] _byteScratch = new byte[FrameSamples * sizeof(float)];

        private OutputEndpointRuntime(MMDevice device)
        {
            var monoFormat = WaveFormat.CreateIeeeFloatWaveFormat(MasterSampleRate, 1);
            _buffer = new BufferedWaveProvider(monoFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(160),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            var mixFormat = device.AudioClient.MixFormat;
            ISampleProvider sp = _buffer.ToSampleProvider();
            if (mixFormat.SampleRate != MasterSampleRate)
                sp = new WdlResamplingSampleProvider(sp, mixFormat.SampleRate);

            if (mixFormat.Channels == 2)
                sp = new MonoToStereoSampleProvider(sp);
            else if (mixFormat.Channels > 2)
                sp = new MonoToMultiChannelSampleProvider(sp, mixFormat.Channels);

            _out = InitWithFallback(device, sp);
            _out.Play();
        }

        private static WasapiOut InitWithFallback(MMDevice device, ISampleProvider provider)
        {
            var wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, true, 25);
            try
            {
                wasapiOut.Init(provider);
                return wasapiOut;
            }
            catch
            {
                wasapiOut.Dispose();
                var fallbackOut = new WasapiOut(device, AudioClientShareMode.Shared, false, 25);
                fallbackOut.Init(provider);
                return fallbackOut;
            }
        }

        public static OutputEndpointRuntime? TryOpen(MMDeviceEnumerator enumerator, string deviceId)
        {
            MMDevice? dev = null;
            try
            {
                dev = enumerator.GetDevice(deviceId);
                return new OutputEndpointRuntime(dev);
            }
            catch
            {
                dev?.Dispose();
                return null;
            }
        }

        public void WriteMonoFrame(ReadOnlySpan<float> monoFrame)
        {
            int offset = 0;
            for (int i = 0; i < monoFrame.Length; i++)
            {
                BitConverter.TryWriteBytes(_byteScratch.AsSpan(offset, 4), monoFrame[i]);
                offset += 4;
            }
            _buffer.AddSamples(_byteScratch, 0, offset);
        }

        public void Dispose()
        {
            try { _out.Stop(); } catch { }
            _out.Dispose();
        }
    }

    private sealed class MultiChannelToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public WaveFormat WaveFormat { get; }

        public MultiChannelToMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int needed = count * _channels;
            if (_sourceBuffer.Length < needed)
                _sourceBuffer = new float[needed];

            int read = _source.Read(_sourceBuffer, 0, needed);
            int frames = read / _channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0.0f;
                int baseIdx = f * _channels;
                for (int c = 0; c < _channels; c++)
                    sum += _sourceBuffer[baseIdx + c];
                buffer[offset + f] = sum / _channels;
            }
            return frames;
        }
    }

    private sealed class MonoToMultiChannelSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public WaveFormat WaveFormat { get; }

        public MonoToMultiChannelSampleProvider(ISampleProvider source, int channels)
        {
            _source = source;
            _channels = channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, channels);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int framesRequested = count / _channels;
            if (_sourceBuffer.Length < framesRequested)
                _sourceBuffer = new float[framesRequested];

            int framesRead = _source.Read(_sourceBuffer, 0, framesRequested);
            for (int f = 0; f < framesRead; f++)
            {
                float s = _sourceBuffer[f];
                int baseIdx = offset + f * _channels;
                buffer[baseIdx] = s;
                buffer[baseIdx + 1] = s;
                for (int c = 2; c < _channels; c++)
                    buffer[baseIdx + c] = 0.0f;
            }
            return framesRead * _channels;
        }
    }
}
