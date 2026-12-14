using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ConfAudioHub.Dsp;
using ConfAudioHub.Models;
using ConfAudioHub.Services;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ConfAudioHub.Engine;

/// <summary>
/// Full-featured real-time WASAPI audio routing engine (v0.7.0-stage3):
/// - Hot-plug IMMNotificationClient watcher + independent single-channel auto-reconnect
/// - Lightweight pre-check mic preview mode (LED metering before starting meeting)
/// - Headset pairing chime generator ("响一声" test tone)
/// - 10ms master-clock 48kHz float32 mixing, Dugan Auto-Mix / SmartPickupCoordinator, Adaptive/RNNoise Denoiser, N-1 Intercom
/// - Simultaneous isolated per-speaker WAV multitrack recording
/// </summary>
public sealed class AudioRoutingEngine : IDisposable
{
    public const int MasterSampleRate = 48000;
    public const int FrameSamples = 480; // 10ms @ 48kHz

    private readonly object _lifecycleLock = new();
    private readonly DuganAutoMixer _autoMixer = new();
    private readonly MultitrackRecorder _recorder = new();
    private readonly DeviceClockManager _clockManager = new();
    private readonly SmartPickupCoordinator _smartPickup = new();
    private readonly ConcurrentDictionary<string, ChannelRuntime> _channels = new();
    private readonly ConcurrentDictionary<string, PreviewCaptureRuntime> _previewCaptures = new();
    private readonly ConcurrentQueue<IDisposable> _pendingDispose = new();
    private readonly object _bridgeReconnectLock = new();

    private readonly MMDeviceEnumerator _watcherEnumerator;
    private readonly DeviceNotificationWatcher _deviceWatcher;
    private readonly Timer _reconnectTimer;

    private EngineConfig _config = new();
    private volatile bool _isRunning;
    private volatile bool _isPreviewing;
    private volatile bool _isPrivateDiscussion;
    private CancellationTokenSource? _cts;
    private Thread? _mixThread;

    private OutputEndpointRuntime? _virtualMicOut;
    private InputCaptureRuntime? _virtualSpeakerIn;
    private OutputEndpointRuntime? _roomSpeakerOut;

    private float _conferenceOutLevelDb = -90.0f;
    private float _remoteInLevelDb = -90.0f;
    private float _roomSpeakerOutLevelDb = -90.0f;
    private float _remoteDuckingGainLin = 1.0f;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    public event Action? DevicesChanged;
    public event Action<string>? RecordingFaulted;
    public event Action<string>? RecordingWarning;

    public bool IsRunning => _isRunning;
    public bool IsPreviewing => _isPreviewing;
    public bool IsPrivateDiscussion => _isPrivateDiscussion;
    public bool IsRecording => _recorder.IsRecording;
    public RecorderState RecorderState => _recorder.State;
    public string? LastRecordingDirectory => _recorder.LastSessionDirectory;

    public void SetPrivateDiscussion(bool enabled) => _isPrivateDiscussion = enabled;

    public AudioRoutingEngine()
    {
        _watcherEnumerator = new MMDeviceEnumerator();
        _deviceWatcher = new DeviceNotificationWatcher(OnSystemAudioDeviceEvent);
        try
        {
            _watcherEnumerator.RegisterEndpointNotificationCallback(_deviceWatcher);
        }
        catch { }

        _recorder.RecordingFaulted += msg => RecordingFaulted?.Invoke(msg);
        _recorder.RecordingWarning += msg => RecordingWarning?.Invoke(msg);
        _reconnectTimer = new Timer(_ => TryAutoReconnectDisconnectedChannels(), null, 1500, 1500);
    }

    private void OnSystemAudioDeviceEvent(string deviceId)
    {
        // Mark matching channel(s) as needing check/reconnect without disrupting other participants
        foreach (var ch in _channels.Values)
        {
            if (ch.Config.CaptureDeviceId == deviceId || ch.Config.PairedRenderDeviceId == deviceId)
            {
                ch.MarkNeedsReconnectCheck();
            }
        }
        DevicesChanged?.Invoke();
    }

    public EngineConfig GetConfig()
    {
        lock (_lifecycleLock)
            return _config;
    }

    public string? UpdateConfig(EngineConfig newConfig)
    {
        bool needFullRestart = false;
        string? hotSwapWarning = null;
        lock (_lifecycleLock)
        {
            bool wasRunning = _isRunning;
            var oldConfig = _config;
            _config = newConfig;

            if (!wasRunning)
                return null;

            // Only restart the entire audio engine if a virtual sound card bridge endpoint changed.
            // Room PA speaker changes are hot-swapped seamlessly without dropping meeting audio.
            bool bridgeChanged =
                !string.Equals(oldConfig.VirtualMicRenderDeviceId, newConfig.VirtualMicRenderDeviceId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(oldConfig.VirtualSpeakerCaptureDeviceId, newConfig.VirtualSpeakerCaptureDeviceId, StringComparison.OrdinalIgnoreCase);

            if (bridgeChanged)
            {
                needFullRestart = true;
            }
            else
            {
                if (!string.Equals(oldConfig.RoomSpeakerRenderDeviceId ?? string.Empty, newConfig.RoomSpeakerRenderDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    HotSwapRoomSpeakerLocked(oldConfig.RoomSpeakerRenderDeviceId, newConfig.RoomSpeakerRenderDeviceId, out hotSwapWarning);
                }
                HotSyncChannelsLocked(newConfig);
            }
        }

        if (needFullRestart)
        {
            Stop();
            Start();
        }

        return hotSwapWarning;
    }

    public void SetDspFlagsLive(bool enableDuganAutoMix, bool enableGlobalDenoiser)
    {
        lock (_lifecycleLock)
        {
            _config.EnableDuganAutoMix = enableDuganAutoMix;
            _config.EnableGlobalDenoiser = enableGlobalDenoiser;
        }
    }

    private void HotSwapRoomSpeakerLocked(string? previousRoomSpeakerDeviceId, string? newRoomSpeakerDeviceId, out string? failureWarning)
    {
        failureWarning = null;
        var oldOut = _roomSpeakerOut;

        // Case 1: User intentionally cleared Room PA output
        if (string.IsNullOrWhiteSpace(newRoomSpeakerDeviceId))
        {
            _roomSpeakerOut = null;
            if (oldOut is not null)
                _pendingDispose.Enqueue(oldOut);
            return;
        }

        // Case 2: User selected a new Room PA output -> open first; only swap & dispose old on success
        OutputEndpointRuntime? nextOut;
        using (var enumerator = new MMDeviceEnumerator())
        {
            nextOut = OutputEndpointRuntime.TryOpen(enumerator, newRoomSpeakerDeviceId);
        }

        if (nextOut is null)
        {
            // Keep old working endpoint untouched and revert config so UI/state stay consistent
            _config.RoomSpeakerRenderDeviceId = previousRoomSpeakerDeviceId;
            failureWarning = "新选择的现场音响设备打开失败，已保留原输出设备继续播放（会议未中断）。";
            return;
        }

        _roomSpeakerOut = nextOut;
        if (oldOut is not null)
            _pendingDispose.Enqueue(oldOut);
    }

    private void HotSyncChannelsLocked(EngineConfig newConfig)
    {
        var desired = newConfig.Channels
            .Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.CaptureDeviceId))
            .ToDictionary(c => c.ChannelId, StringComparer.OrdinalIgnoreCase);

        // 1. Defer disposal of removed or disabled channels to MixLoop end-of-frame (prevents native rnnoise UAF)
        foreach (var existingId in _channels.Keys.ToList())
        {
            if (!desired.ContainsKey(existingId) && _channels.TryRemove(existingId, out var removed))
            {
                _clockManager.RemoveChannel(existingId);
                _smartPickup.RemoveChannel(existingId);
                _pendingDispose.Enqueue(removed);
            }
        }

        // 2. Update unchanged channels in place; open only newly added or rebound channels
        MMDeviceEnumerator? enumerator = null;
        try
        {
            foreach (var (chId, chCfg) in desired)
            {
                if (_channels.TryGetValue(chId, out var existing))
                {
                    bool sameCap = string.Equals(existing.Config.CaptureDeviceId, chCfg.CaptureDeviceId, StringComparison.OrdinalIgnoreCase);
                    bool sameRen = string.Equals(existing.Config.PairedRenderDeviceId ?? string.Empty, chCfg.PairedRenderDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    if (sameCap && sameRen)
                    {
                        existing.Config = chCfg;
                        existing.Aec.DelayMs = chCfg.AcousticDelayMs;
                        continue;
                    }
                    if (_channels.TryRemove(chId, out var oldRt))
                        _pendingDispose.Enqueue(oldRt);
                }

                enumerator ??= new MMDeviceEnumerator();
                var cap = InputCaptureRuntime.TryOpen(enumerator, chCfg.CaptureDeviceId);
                OutputEndpointRuntime? render = null;
                if (!string.IsNullOrWhiteSpace(chCfg.PairedRenderDeviceId))
                    render = OutputEndpointRuntime.TryOpen(enumerator, chCfg.PairedRenderDeviceId);

                var runtime = new ChannelRuntime(chCfg, cap, render);
                runtime.Aec.DelayMs = chCfg.AcousticDelayMs;
                _clockManager.RegisterChannel(chId);
                _smartPickup.RegisterChannel(chId);
                _channels[chId] = runtime;
                if (_recorder.IsRecording)
                    _recorder.EnsureTrack(chCfg.ChannelId, chCfg.Label);
            }
        }
        finally
        {
            enumerator?.Dispose();
        }
    }

    public bool PatchChannel(string channelId, Action<InputChannelConfig> mutator)
    {
        lock (_lifecycleLock)
        {
            var cfg = _config.Channels.FirstOrDefault(c => c.ChannelId == channelId);
            if (cfg is null) return false;
            mutator(cfg);
            if (_channels.TryGetValue(channelId, out var rt))
                rt.Aec.DelayMs = cfg.AcousticDelayMs;
            return true;
        }
    }

    public void SetRoomSpeakerLive(bool enabled, float gainDb)
    {
        lock (_lifecycleLock)
        {
            _config.RoomSpeakerEnabled = enabled;
            _config.RoomSpeakerGainDb = gainDb;
        }
    }

    public void SetRemoteDuckingLive(bool enabled, float attenuationDb = -12.0f, bool? softwareAec = null)
    {
        lock (_lifecycleLock)
        {
            _config.EnableRemoteDucking = enabled;
            _config.RemoteDuckingAttenuationDb = attenuationDb;
            if (softwareAec.HasValue)
                _config.EnableSoftwareAec = softwareAec.Value;
        }
    }

    public void SetSmartPickupLive(bool enabled)
    {
        lock (_lifecycleLock)
        {
            _config.EnableSmartPickup = enabled;
        }
    }

    public bool TryGetSmartPickupSnapshot(out SmartPickupSnapshot snapshot) =>
        _smartPickup.TryGetSnapshot(out snapshot);

    public List<AudioDeviceDto> ListDevices()
    {
        var list = new List<AudioDeviceDto>();
        using var enumerator = new MMDeviceEnumerator();

        string? defaultCaptureId = TryGetDefaultId(enumerator, DataFlow.Capture);
        string? defaultRenderId = TryGetDefaultId(enumerator, DataFlow.Render);

        var rawCaptures = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        var rawRenders = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();

        var dupCaptureNames = rawCaptures.GroupBy(d => d.FriendlyName).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var dupRenderNames = rawRenders.GroupBy(d => d.FriendlyName).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

        foreach (var dev in rawCaptures)
        {
            var (slot, containerId) = TryReadHardwareIdentity(dev, dupCaptureNames.Contains(dev.FriendlyName));
            list.Add(new AudioDeviceDto(dev.ID, dev.FriendlyName, "Capture", dev.ID == defaultCaptureId, slot, containerId));
        }

        foreach (var dev in rawRenders)
        {
            var (slot, containerId) = TryReadHardwareIdentity(dev, dupRenderNames.Contains(dev.FriendlyName));
            list.Add(new AudioDeviceDto(dev.ID, dev.FriendlyName, "Render", dev.ID == defaultRenderId, slot, containerId));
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

    private static readonly PropertyKey PkeyLocationInfo = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 15);
    private static readonly PropertyKey PkeyContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    private static (string? HardwareSlot, string? ContainerId) TryReadHardwareIdentity(MMDevice dev, bool forceSuffixIfMissing)
    {
        string? slot = null;
        string? containerId = null;

        try
        {
            var props = dev.Properties;
            if (props.Contains(PkeyLocationInfo))
            {
                var val = props[PkeyLocationInfo].Value?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    slot = val; // e.g. "Port_#0002.Hub_#0004"
            }
            if (props.Contains(PkeyContainerId))
            {
                containerId = props[PkeyContainerId].Value?.ToString()?.Trim();
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(slot) && forceSuffixIfMissing && !string.IsNullOrWhiteSpace(dev.ID))
        {
            string clean = dev.ID.Replace("{", "").Replace("}", "");
            slot = clean.Length >= 4 ? $"#{clean[^4..].ToUpperInvariant()}" : $"#{clean}";
        }

        return (slot, containerId);
    }

    /// <summary>
    /// Lightweight pre-check mic metering mode: opens capture streams only (no virtual mic output)
    /// so users can speak into any Bluetooth headset before starting the meeting and identify it immediately.
    /// </summary>
    public void StartPreviewMeters(IEnumerable<(string ChannelId, string CaptureDeviceId, string Label)> candidates)
    {
        lock (_lifecycleLock)
        {
            if (_isRunning) return;
            StopPreviewMetersInternal();

            using var enumerator = new MMDeviceEnumerator();
            foreach (var (chId, devId, label) in candidates)
            {
                if (string.IsNullOrWhiteSpace(devId)) continue;
                var preview = PreviewCaptureRuntime.TryOpen(enumerator, chId, devId, label);
                if (preview is not null)
                    _previewCaptures[chId] = preview;
            }
            _isPreviewing = true;
        }
    }

    public void StopPreviewMeters()
    {
        lock (_lifecycleLock)
            StopPreviewMetersInternal();
    }

    private void StopPreviewMetersInternal()
    {
        _isPreviewing = false;
        foreach (var p in _previewCaptures.Values)
            p.Dispose();
        _previewCaptures.Clear();
    }

    /// <summary>
    /// Plays a brief pleasant 2-tone chime into the target Render device so the user can confirm
    /// which physical Bluetooth headset corresponds to that dropdown item.
    /// </summary>
    public Task PlayTestChimeAsync(string renderDeviceId)
    {
        if (string.IsNullOrWhiteSpace(renderDeviceId))
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var dev = enumerator.GetDevice(renderDeviceId);
                var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

                int totalSamples = 48000 * 380 / 1000; // 380ms
                byte[] pcm = new byte[totalSamples * 2 * sizeof(float)];
                int offset = 0;

                for (int i = 0; i < totalSamples; i++)
                {
                    double t = i / 48000.0;
                    double freq = t < 0.16 ? 880.0 : 1174.66; // A5 -> D6 chime
                    double localT = t < 0.16 ? t : t - 0.16;
                    double env = Math.Exp(-localT * 14.0) * Math.Min(1.0, localT * 120.0);
                    float sample = (float)(Math.Sin(2.0 * Math.PI * freq * t) * env * 0.28);

                    BitConverter.TryWriteBytes(pcm.AsSpan(offset, 4), sample);
                    offset += 4;
                    BitConverter.TryWriteBytes(pcm.AsSpan(offset, 4), sample);
                    offset += 4;
                }

                var provider = new RawSourceWaveStream(new MemoryStream(pcm), format);
                using var output = new WasapiOut(dev, AudioClientShareMode.Shared, true, 40);
                output.Init(provider);
                output.Play();
                Thread.Sleep(460);
                output.Stop();
            }
            catch { }
        });
    }

    public string StartRecording()
    {
        var activeTracks = _channels.Values
            .Select(c => (c.Config.ChannelId, c.Config.Label))
            .ToList();
        return _recorder.Start(activeTracks);
    }

    public string? StopRecording() => _recorder.Stop();

    public EngineStartReport Start()
    {
        lock (_lifecycleLock)
        {
            if (_isRunning)
            {
                int readyNow = _channels.Values.Count(c => c.Capture is not null && !c.Capture.IsFaulted);
                return new EngineStartReport(
                    _virtualMicOut is not null && !_virtualMicOut.IsFaulted,
                    !string.IsNullOrWhiteSpace(_config.VirtualSpeakerCaptureDeviceId),
                    _virtualSpeakerIn is not null && !_virtualSpeakerIn.IsFaulted,
                    !string.IsNullOrWhiteSpace(_config.RoomSpeakerRenderDeviceId),
                    _roomSpeakerOut is not null && !_roomSpeakerOut.IsFaulted,
                    readyNow,
                    _channels.Count);
            }
            StopPreviewMetersInternal();

            using var enumerator = new MMDeviceEnumerator();

            if (!string.IsNullOrWhiteSpace(_config.VirtualMicRenderDeviceId))
                _virtualMicOut = OutputEndpointRuntime.TryOpen(enumerator, _config.VirtualMicRenderDeviceId);

            if (!string.IsNullOrWhiteSpace(_config.VirtualSpeakerCaptureDeviceId))
                _virtualSpeakerIn = InputCaptureRuntime.TryOpen(enumerator, _config.VirtualSpeakerCaptureDeviceId);

            if (!string.IsNullOrWhiteSpace(_config.RoomSpeakerRenderDeviceId))
                _roomSpeakerOut = OutputEndpointRuntime.TryOpen(enumerator, _config.RoomSpeakerRenderDeviceId);

            _channels.Clear();
            int requested = 0;
            int ready = 0;
            foreach (var chCfg in _config.Channels)
            {
                if (!chCfg.Enabled || string.IsNullOrWhiteSpace(chCfg.CaptureDeviceId))
                    continue;

                requested++;
                var cap = InputCaptureRuntime.TryOpen(enumerator, chCfg.CaptureDeviceId);
                if (cap is not null) ready++;
                OutputEndpointRuntime? render = null;
                if (!string.IsNullOrWhiteSpace(chCfg.PairedRenderDeviceId))
                    render = OutputEndpointRuntime.TryOpen(enumerator, chCfg.PairedRenderDeviceId);

                var runtime = new ChannelRuntime(chCfg, cap, render);
                runtime.Aec.DelayMs = chCfg.AcousticDelayMs;
                _clockManager.RegisterChannel(chCfg.ChannelId);
                _smartPickup.RegisterChannel(chCfg.ChannelId);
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

            return new EngineStartReport(
                _virtualMicOut is not null,
                !string.IsNullOrWhiteSpace(_config.VirtualSpeakerCaptureDeviceId),
                _virtualSpeakerIn is not null,
                !string.IsNullOrWhiteSpace(_config.RoomSpeakerRenderDeviceId),
                _roomSpeakerOut is not null,
                ready,
                requested);
        }
    }

    public void Stop()
    {
        if (_recorder.IsRecording)
            _recorder.Stop();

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
            _clockManager.Clear();
            _smartPickup.Reset();
            DrainPendingDisposals();

            _virtualMicOut?.Dispose();
            _virtualMicOut = null;

            _virtualSpeakerIn?.Dispose();
            _virtualSpeakerIn = null;

            _roomSpeakerOut?.Dispose();
            _roomSpeakerOut = null;

            _cts?.Dispose();
            _cts = null;
            _conferenceOutLevelDb = -90.0f;
            _remoteInLevelDb = -90.0f;
            _roomSpeakerOutLevelDb = -90.0f;
            _remoteDuckingGainLin = 1.0f;
        }
    }

    /// <summary>
    /// Independently reconnects any dropped Bluetooth headset or USB dongle channel
    /// without stopping the master mix thread or interrupting other participants.
    /// </summary>
    private void TryAutoReconnectDisconnectedChannels()
    {
        if (!_isRunning) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var ch in _channels.Values)
            {
                ch.TryReconnectIfDisconnected(enumerator);
            }

            lock (_bridgeReconnectLock)
            {
                var cfg = _config;
                if (!string.IsNullOrWhiteSpace(cfg.VirtualMicRenderDeviceId) && (_virtualMicOut is null || _virtualMicOut.IsFaulted))
                {
                    var reopened = OutputEndpointRuntime.TryOpen(enumerator, cfg.VirtualMicRenderDeviceId);
                    if (reopened is not null)
                    {
                        var oldOut = _virtualMicOut;
                        _virtualMicOut = reopened;
                        if (oldOut is not null) _pendingDispose.Enqueue(oldOut);
                    }
                }

                if (!string.IsNullOrWhiteSpace(cfg.VirtualSpeakerCaptureDeviceId) && (_virtualSpeakerIn is null || _virtualSpeakerIn.IsFaulted))
                {
                    var reopened = InputCaptureRuntime.TryOpen(enumerator, cfg.VirtualSpeakerCaptureDeviceId);
                    if (reopened is not null)
                    {
                        var oldIn = _virtualSpeakerIn;
                        _virtualSpeakerIn = reopened;
                        if (oldIn is not null) _pendingDispose.Enqueue(oldIn);
                    }
                }

                if (!string.IsNullOrWhiteSpace(cfg.RoomSpeakerRenderDeviceId) && (_roomSpeakerOut is null || _roomSpeakerOut.IsFaulted))
                {
                    var reopened = OutputEndpointRuntime.TryOpen(enumerator, cfg.RoomSpeakerRenderDeviceId);
                    if (reopened is not null)
                    {
                        var oldRoom = _roomSpeakerOut;
                        _roomSpeakerOut = reopened;
                        if (oldRoom is not null) _pendingDispose.Enqueue(oldRoom);
                    }
                }
            }
        }
        catch { }
    }

    private void DrainPendingDisposals()
    {
        while (_pendingDispose.TryDequeue(out var item))
        {
            try { item.Dispose(); } catch { }
        }
    }

    public EngineTelemetry GetTelemetry()
    {
        var chStats = new List<ChannelTelemetry>();

        _smartPickup.TryGetSnapshot(out var smartSnap);

        if (_isRunning)
        {
            string? primaryId = (smartSnap.Enabled && !string.IsNullOrEmpty(smartSnap.PrimaryChannelId))
                ? smartSnap.PrimaryChannelId
                : _channels.Values
                    .Where(c => c.Capture is not null && !c.Capture.IsFaulted && c.Config.Enabled && !c.Config.Muted && c.Dsp.VoiceActive)
                    .OrderByDescending(c => c.LastDuganGain)
                    .Select(c => c.Config.ChannelId)
                    .FirstOrDefault();

            foreach (var ch in _channels.Values)
            {
                var cap = ch.Capture;
                bool connected = cap is not null && !cap.IsFaulted;
                string state = connected ? "在线" : (ch.IsReconnecting ? "重连中" : "已断开");

                _clockManager.TryGetMetrics(ch.Config.ChannelId, out var clk);
                // Atomic paired SeqLock read: always returns a same-frame (Raw, Processed) pair
                // once frame 1 has completed, or a known-consistent unavailable baseline before
                // frame 1 — never drops the channel from UI telemetry during the AEC/DSP window.
                ch.QualityPair.TryReadPair(ch.Config.ChannelId, out var rawQ, out var procQ);
                _smartPickup.TryGetChannelDecision(ch.Config.ChannelId, out var pickupDec);

                chStats.Add(new ChannelTelemetry(
                    ch.Config.ChannelId,
                    ch.Config.Label,
                    connected ? procQ.RmsDb : -90.0f,
                    ChannelDsp.LinearToDb(ch.LastDuganGain),
                    connected && ch.Dsp.VoiceActive,
                    connected,
                    state,
                    clk.NativeSampleRate,
                    clk.EstimatedLatencyMs,
                    clk.UnderrunCount,
                    clk.OverflowCount,
                    clk.HasRecentJitter,
                    clk.ResampleRatio,
                    ch.Config.ChannelId == primaryId,
                    ch.Config.Muted,
                    procQ.PeakDb,
                    procQ.VadProbability,
                    procQ.EstimatedSnrDb,
                    procQ.ClippingRatio,
                    procQ.EchoResidualRatio,
                    procQ.SignalHealthScore,
                    procQ.SpeechQualityScore,
                    procQ.HasValidSpeech,
                    rawQ.RmsDb,
                    rawQ.EstimatedSnrDb,
                    rawQ.SpeechQualityScore,
                    clk.BufferCorrectionPpm,
                    clk.RealClockDriftPpm,
                    clk.IsBufferStable,
                    clk.BufferDiscontinuityEvents,
                    ch.Config.ZoneId,
                    ch.Config.MicRole.ToString(),
                    procQ.HealthStatus.ToString(),
                    smartSnap.Enabled ? pickupDec.Role.ToString() : "Inactive",
                    smartSnap.Enabled ? pickupDec.CompositeScore : 0.0f
                ));
            }
        }
        else if (_isPreviewing)
        {
            foreach (var p in _previewCaptures.Values)
            {
                chStats.Add(new ChannelTelemetry(
                    p.ChannelId,
                    p.Label,
                    p.LastRmsDb,
                    0.0f,
                    p.LastRmsDb > -45.0f,
                    true,
                    "试麦",
                    p.NativeSampleRate,
                    0.0,
                    0,
                    0,
                    false,
                    1.0,
                    p.LastRmsDb > -38.0f,
                    false
                ));
            }
        }

        string denoiserBackend = SpectralDenoiser.IsNativeRnnoiseAvailable
            ? "RNNoise AI (Native)"
            : "内置自适应降噪";

        string? bridgeWarning = null;
        if (_isRunning)
        {
            var issues = new List<string>();
            if (!string.IsNullOrWhiteSpace(_config.VirtualMicRenderDeviceId) && (_virtualMicOut is null || _virtualMicOut.IsFaulted))
                issues.Add("虚拟麦通道断开(重连中)");
            if (!string.IsNullOrWhiteSpace(_config.VirtualSpeakerCaptureDeviceId) && (_virtualSpeakerIn is null || _virtualSpeakerIn.IsFaulted))
                issues.Add("远端回传断开(重连中)");
            if (!string.IsNullOrWhiteSpace(_config.RoomSpeakerRenderDeviceId) && _config.RoomSpeakerEnabled && (_roomSpeakerOut is null || _roomSpeakerOut.IsFaulted))
                issues.Add("现场音响断开(重连中)");
            if (issues.Count > 0)
                bridgeWarning = string.Join(" · ", issues);
        }

        return new EngineTelemetry(
            _isRunning,
            _isPreviewing,
            _recorder.IsRecording,
            _recorder.DurationText,
            denoiserBackend,
            _conferenceOutLevelDb,
            _remoteInLevelDb,
            _roomSpeakerOutLevelDb,
            ChannelDsp.LinearToDb(_remoteDuckingGainLin),
            chStats,
            _isPrivateDiscussion,
            bridgeWarning,
            _recorder.State.ToString(),
            _recorder.CurrentQueueDepth,
            _recorder.CurrentDroppedFrames,
            smartSnap.Enabled,
            smartSnap.Mode.ToString(),
            smartSnap.PrimaryChannelId,
            smartSnap.PrimaryZoneId,
            smartSnap.HandoverCount
        );
    }

    public List<DeviceClockMetrics> GetClockMetricsSnapshot() => _clockManager.GetAllSnapshots();

    public List<ChannelQualitySnapshot> GetMicQualitySnapshots()
    {
        var list = new List<ChannelQualitySnapshot>(_channels.Count);
        foreach (var ch in _channels.Values)
        {
            // Read atomic same-frame pair; skip channels that have not published a frame yet.
            if (ch.QualityPair.TryReadPair(ch.Config.ChannelId, out var raw, out var processed))
                list.Add(new ChannelQualitySnapshot(ch.Config.ChannelId, raw, processed));
        }
        return list;
    }

    public List<MicDeviceProfile> GetMicProfilesSnapshot()
    {
        lock (_lifecycleLock)
        {
            return _config.Channels.Select(c =>
            {
                bool online = _channels.TryGetValue(c.ChannelId, out var rt) && rt.Capture is not null && !rt.Capture.IsFaulted;
                return new MicDeviceProfile
                {
                    DeviceId = c.CaptureDeviceId,
                    DisplayName = c.Label,
                    ZoneId = c.ZoneId,
                    ZoneName = c.ZoneName,
                    MicRole = c.MicRole,
                    Priority = c.Priority,
                    Enabled = c.Enabled,
                    LayoutX = c.LayoutX,
                    LayoutY = c.LayoutY,
                    LastKnownState = online ? "在线" : "离线",
                    ContainerId = c.ContainerId,
                    HardwareSlot = c.HardwareSlot
                };
            }).ToList();
        }
    }

    private void MixLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double nextTickMs = 0.0;

        float[] remoteFrame = new float[FrameSamples];
        float[] confOutFrame = new float[FrameSamples];
        float[] fullMixFrame = new float[FrameSamples];
        float[] headsetMixFrame = new float[FrameSamples];
        float[] silentFrame = new float[FrameSamples];
        var activeList = new List<ChannelRuntime>(16);
        var duganRmsInputs = new List<(string ChannelId, float Rms, bool Enabled)>(16);
        var smartPickupInputs = new List<SmartPickupFrameInput>(16);

        try
        {
            try { SetThreadExecutionState(EsContinuous | EsSystemRequired); } catch { }
            while (!ct.IsCancellationRequested)
            {
            nextTickMs += 10.0;
            bool privateDiscussion = _isPrivateDiscussion;

            Array.Clear(remoteFrame);
            var virtualSpkIn = _virtualSpeakerIn;
            if (virtualSpkIn is not null && !virtualSpkIn.IsFaulted)
                virtualSpkIn.RingBuffer.ReadResampled(remoteFrame);
            _remoteInLevelDb = Math.Clamp(ComputeRmsDb(remoteFrame), -90.0f, 0.0f);

            activeList.Clear();
            foreach (var item in _channels.Values) activeList.Add(item);
            duganRmsInputs.Clear();
            smartPickupInputs.Clear();
            bool globalDenoiser = _config.EnableGlobalDenoiser;
            bool smartPickupEnabled = _config.EnableSmartPickup;
            int speakerphonesPlayingRemote = 0;
            for (int i = 0; i < activeList.Count; i++)
            {
                var c = activeList[i];
                if (c.Config.Enabled && c.Config.DeviceRole == ChannelDeviceRole.Speakerphone && c.Config.ReceiveConferenceAudio && c.Render is not null)
                    speakerphonesPlayingRemote++;
            }
            var roomSpkOut = _roomSpeakerOut;
            bool roomPaPlaying = _config.RoomSpeakerEnabled && roomSpkOut is not null && !roomSpkOut.IsFaulted;
            bool softwareAecNeeded = roomPaPlaying || speakerphonesPlayingRemote >= 2;
            float roomPaGainLin = roomPaPlaying ? ChannelDsp.DbToLinear(_config.RoomSpeakerGainDb) : 0.0f;
            float remoteLin = ChannelDsp.DbToLinear(_config.RemoteReturnGainDb);


            foreach (var ch in activeList)
            {
                Array.Clear(ch.WorkFrame);
                var cap = ch.Capture;
                bool capAlive = cap is not null && !cap.IsFaulted && ch.Config.Enabled;
                if (capAlive)
                {
                    // Always drain ring buffer even while muted to prevent 341ms stale-audio burst on unmute
                    cap!.RingBuffer.ReadResampled(ch.WorkFrame);
                }

                // Stage 2: lock-free telemetry update (buffer stability + pre-DSP Raw physical mic quality)
                long discontinuities = cap?.RingBuffer.BufferDiscontinuityEvents ?? 0;
                bool jitter = cap?.RingBuffer.HasRecentJitter ?? false;
                if (cap is not null)
                    _clockManager.UpdateFromRingBuffer(ch.Config.ChannelId, cap.NativeSampleRate, cap.RingBuffer, capAlive);

                ch.RawQualityAnalyzer.AnalyzeFrame(
                    ch.WorkFrame,
                    isConnected: capAlive,
                    isFaulted: cap?.IsFaulted ?? false,
                    isMuted: ch.Config.Muted,
                    externalVadHint: null,
                    hasRecentJitter: jitter,
                    bufferDiscontinuityEvents: discontinuities,
                    echoResidualRatio: -1.0f
                );

                if (capAlive && !ch.Config.Muted)
                {
                    if (_config.EnableSoftwareAec && softwareAecNeeded && ch.Config.DeviceRole == ChannelDeviceRole.Speakerphone)
                    {
                        // Per-device echo reference scaling: match actual playback gain path for this speakerphone
                        bool chPlaysRemote = ch.Config.ReceiveConferenceAudio && ch.Render is not null;
                        float chRefScale = roomPaPlaying
                            ? (chPlaysRemote ? roomPaGainLin + remoteLin * ChannelDsp.DbToLinear(ch.Config.OutputGainDb) : roomPaGainLin)
                            : (chPlaysRemote ? remoteLin * ChannelDsp.DbToLinear(ch.Config.OutputGainDb) : remoteLin);
                        for (int i = 0; i < FrameSamples; i++)
                            ch.AecRefFrame[i] = MathF.Tanh(remoteFrame[i] * chRefScale);
                        ch.Aec.ProcessInPlace(ch.WorkFrame, ch.AecRefFrame);
                    }
                    ch.Dsp.ProcessInPlace(
                        ch.WorkFrame,
                        ch.Config.InputGainDb,
                        ch.Config.NoiseGateThresholdDb,
                        ch.Config.EnableHighPass,
                        ch.Config.EnableAgc,
                        globalDenoiser && ch.Config.EnableDenoiser
                    );
                }
                else
                {
                    Array.Clear(ch.WorkFrame);
                    ch.Dsp.ResetMeter();
                }

                // Stage 2: post-AEC / post-DSP processed output quality (SeqLock atomic publish)
                bool aecRan = capAlive && !ch.Config.Muted && _config.EnableSoftwareAec && softwareAecNeeded && ch.Config.DeviceRole == ChannelDeviceRole.Speakerphone;
                float echoRes = aecRan ? ch.Aec.LastEchoResidualRatio : -1.0f;
                ch.ProcessedQualityAnalyzer.AnalyzeFrame(
                    ch.WorkFrame,
                    isConnected: capAlive,
                    isFaulted: cap?.IsFaulted ?? false,
                    isMuted: ch.Config.Muted,
                    externalVadHint: ch.Dsp.VoiceActive,
                    hasRecentJitter: jitter,
                    bufferDiscontinuityEvents: discontinuities,
                    echoResidualRatio: echoRes
                );
                ch.QualityPair.PublishFromWriter(ch.RawQualityAnalyzer, ch.ProcessedQualityAnalyzer);

                // Write isolated clean post-DSP speaker track & VAD timeline (muted to silence during private discussion)
                if (_recorder.IsRecording)
                {
                    if (privateDiscussion)
                    {
                        _recorder.WriteTrackFrame(ch.Config.ChannelId, silentFrame);
                        _recorder.UpdateVadState(ch.Config.ChannelId, ch.Config.Label, false);
                    }
                    else
                    {
                        _recorder.WriteTrackFrame(ch.Config.ChannelId, ch.WorkFrame);
                        _recorder.UpdateVadState(ch.Config.ChannelId, ch.Config.Label, capAlive && !ch.Config.Muted && ch.Dsp.VoiceActive);
                    }
                }

                bool feedsConf = !privateDiscussion && capAlive && !ch.Config.Muted && ch.Config.SendToConference;
                duganRmsInputs.Add((ch.Config.ChannelId, ch.Dsp.LastPreAgcRms, feedsConf));

                if (smartPickupEnabled)
                {
                    var rawState = ch.RawQualityAnalyzer.WriterLastPublishedState;
                    smartPickupInputs.Add(new SmartPickupFrameInput
                    {
                        ChannelId = ch.Config.ChannelId,
                        ZoneId = ch.Config.ZoneId,
                        ZoneName = ch.Config.ZoneName,
                        MicRole = ch.Config.MicRole,
                        Priority = ch.Config.Priority,
                        IsEligible = feedsConf,
                        IsFaultedOrDisconnected = !capAlive,
                        RawHasValidSpeech = rawState.HasValidSpeech,
                        RawSpeechQualityScore = rawState.HasSpeechQualityScore ? rawState.SpeechQualityScoreValue : 0.0f,
                        RawRmsDb = rawState.RmsDb,
                        RawEstimatedSnrDb = rawState.EstimatedSnrDb,
                        RawSignalHealthScore = rawState.SignalHealthScore,
                        PreAgcRms = ch.Dsp.LastPreAgcRms
                    });
                }
            }

            IReadOnlyDictionary<string, float>? duganGains = null;
            if (smartPickupEnabled)
            {
                _smartPickup.ProcessFrame(smartPickupInputs, enabled: true, frameDurationMs: 10.0);
            }
            else
            {
                _smartPickup.PublishDisabled();
                duganGains = _autoMixer.ComputeGainsFromRms(duganRmsInputs, _config.EnableDuganAutoMix);
            }

            // Smooth Remote PA Ducking: when Room PA is loudly playing remote speech, attenuate tabletop speakerphone mics
            // (Jabra) to suppress acoustic echo from PA -> Jabra, while keeping in-ear headset mics at full gain for free interruption.
            bool paPlayingRemote = _config.EnableRemoteDucking && _config.RoomSpeakerEnabled && _roomSpeakerOut is not null && _remoteInLevelDb > -42.0f;
            float duckTarget = paPlayingRemote ? ChannelDsp.DbToLinear(_config.RemoteDuckingAttenuationDb) : 1.0f;
            float duckCoeff = duckTarget < _remoteDuckingGainLin ? 0.35f : 0.08f; // fast attack (~25ms), smooth release (~180ms)
            _remoteDuckingGainLin += (duckTarget - _remoteDuckingGainLin) * duckCoeff;

            Array.Clear(confOutFrame);
            float confMasterLin = ChannelDsp.DbToLinear(_config.ConferenceMasterGainDb);

            foreach (var ch in activeList)
            {
                float dg = smartPickupEnabled
                    ? _smartPickup.GetSmoothedGain(ch.Config.ChannelId)
                    : duganGains!.GetValueOrDefault(ch.Config.ChannelId, 0.0f);
                ch.LastDuganGain = dg;

                if (privateDiscussion || !ch.Config.Enabled || ch.Config.Muted || !ch.Config.SendToConference || dg <= 0.0f)
                    continue;

                float roleDuck = ch.Config.DeviceRole == ChannelDeviceRole.Speakerphone ? _remoteDuckingGainLin : 1.0f;
                float g = dg * confMasterLin * roleDuck;
                for (int i = 0; i < FrameSamples; i++)
                    confOutFrame[i] += ch.WorkFrame[i] * g;
            }

            for (int i = 0; i < FrameSamples; i++)
                confOutFrame[i] = MathF.Tanh(confOutFrame[i]);

            _conferenceOutLevelDb = Math.Clamp(ComputeRmsDb(confOutFrame), -90.0f, 0.0f);
            _virtualMicOut?.WriteMonoFrame(confOutFrame);

            if (_recorder.IsRecording)
            {
                for (int i = 0; i < FrameSamples; i++)
                    fullMixFrame[i] = MathF.Tanh(confOutFrame[i] + remoteFrame[i] * remoteLin);
                _recorder.WriteTrackFrame("__remote__", remoteFrame);
                _recorder.WriteTrackFrame("__fullmix__", fullMixFrame);
                _recorder.WriteTrackFrame("__master__", confOutFrame);
                _recorder.UpdateVadState("__remote__", "远端参会人", _remoteInLevelDb > -45.0f);
            }
            float intercomLin = ChannelDsp.DbToLinear(_config.LocalIntercomGainDb);

            foreach (var target in activeList)
            {
                var targetRender = target.Render;
                if (targetRender is null || !target.Config.Enabled)
                    continue;

                Array.Clear(headsetMixFrame);
                float outGain = ChannelDsp.DbToLinear(target.Config.OutputGainDb);

                if (target.Config.ReceiveConferenceAudio)
                {
                    for (int i = 0; i < FrameSamples; i++)
                        headsetMixFrame[i] += remoteFrame[i] * remoteLin;
                }

                bool targetReceivesIntercom = target.Config.ReceiveLocalIntercom ||
                    (privateDiscussion && target.Config.DeviceRole == ChannelDeviceRole.InEarHeadset);
                if (targetReceivesIntercom)
                {
                    foreach (var src in activeList)
                    {
                        if (src.Config.ChannelId == target.Config.ChannelId)
                            continue;
                        // In hybrid hall mode, avoid routing tabletop speakerphone pickup back into in-ear headsets (prevents self-echo)
                        if (!privateDiscussion &&
                            target.Config.DeviceRole == ChannelDeviceRole.InEarHeadset &&
                            src.Config.DeviceRole == ChannelDeviceRole.Speakerphone)
                            continue;
                        bool srcSendsIntercom = privateDiscussion || src.Config.SendToLocalIntercom;
                        if (!src.Config.Enabled || src.Config.Muted || !srcSendsIntercom)
                            continue;

                        for (int i = 0; i < FrameSamples; i++)
                            headsetMixFrame[i] += src.WorkFrame[i] * intercomLin;
                    }
                }

                for (int i = 0; i < FrameSamples; i++)
                    headsetMixFrame[i] = MathF.Tanh(headsetMixFrame[i] * outGain);

                targetRender.WriteMonoFrame(headsetMixFrame);
            }

            if (_roomSpeakerOut is not null && _config.RoomSpeakerEnabled)
            {
                float roomGainLin = ChannelDsp.DbToLinear(_config.RoomSpeakerGainDb);
                for (int i = 0; i < FrameSamples; i++)
                    headsetMixFrame[i] = MathF.Tanh(remoteFrame[i] * roomGainLin);
                _roomSpeakerOutLevelDb = Math.Clamp(ComputeRmsDb(headsetMixFrame), -90.0f, 0.0f);
                _roomSpeakerOut.WriteMonoFrame(headsetMixFrame);
            }
            else
            {
                _roomSpeakerOutLevelDb = -90.0f;
            }

            double remaining = nextTickMs - sw.Elapsed.TotalMilliseconds;
            if (remaining > 2.0)
                Thread.Sleep((int)(remaining - 1.5));
            while (!ct.IsCancellationRequested && sw.Elapsed.TotalMilliseconds < nextTickMs)
                Thread.SpinWait(50);

            // Safely dispose any hot-removed channels / faulted endpoints now that no frame references them
            activeList.Clear();
            DrainPendingDisposals();

            if (sw.Elapsed.TotalMilliseconds - nextTickMs > 50.0)
                nextTickMs = sw.Elapsed.TotalMilliseconds;
            }
        }
        finally
        {
            try { SetThreadExecutionState(EsContinuous); } catch { }
        }
    }

    private static float ComputeRmsDb(ReadOnlySpan<float> frame)
    {
        float sumSq = 0.0f;
        for (int i = 0; i < frame.Length; i++)
            sumSq += frame[i] * frame[i];
        return ChannelDsp.LinearToDb(MathF.Sqrt(sumSq / Math.Max(1, frame.Length)));
    }

    public void Dispose()
    {
        _reconnectTimer.Dispose();
        StopPreviewMeters();
        Stop();
        try { _watcherEnumerator.UnregisterEndpointNotificationCallback(_deviceWatcher); } catch { }
        _watcherEnumerator.Dispose();
        _recorder.Dispose();
    }

    private sealed class DeviceNotificationWatcher : IMMNotificationClient
    {
        private readonly Action<string> _onChanged;
        public DeviceNotificationWatcher(Action<string> onChanged) => _onChanged = onChanged;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _onChanged(deviceId);
        public void OnDeviceAdded(string pwstrDeviceId) => _onChanged(pwstrDeviceId);
        public void OnDeviceRemoved(string deviceId) => _onChanged(deviceId);
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    private sealed class ChannelRuntime : IDisposable
    {
        private readonly object _reconnectSync = new();
        private volatile bool _needsReconnectCheck;

        public InputChannelConfig Config { get; set; }
        public InputCaptureRuntime? Capture { get; private set; }
        public OutputEndpointRuntime? Render { get; private set; }
        public ChannelDsp Dsp { get; } = new(MasterSampleRate);
        public AcousticEchoCanceller Aec { get; } = new(1920);
        public MicQualityAnalyzer RawQualityAnalyzer { get; } = new();
        public MicQualityAnalyzer ProcessedQualityAnalyzer { get; } = new();
        public PairedMicQualityBuffer QualityPair { get; } = new();
        public float[] WorkFrame { get; } = new float[FrameSamples];
        public float[] AecRefFrame { get; } = new float[FrameSamples];
        public float LastDuganGain { get; set; } = 1.0f;
        public bool IsReconnecting { get; private set; }

        public ChannelRuntime(InputChannelConfig config, InputCaptureRuntime? capture, OutputEndpointRuntime? render)
        {
            Config = config;
            Capture = capture;
            Render = render;
        }

        public void MarkNeedsReconnectCheck() => _needsReconnectCheck = true;

        public void TryReconnectIfDisconnected(MMDeviceEnumerator enumerator)
        {
            bool capDown = Capture is null || Capture.IsFaulted;
            bool renDown = !string.IsNullOrWhiteSpace(Config.PairedRenderDeviceId) && (Render is null || Render.IsFaulted);
            if (!capDown && !renDown && !_needsReconnectCheck) return;

            lock (_reconnectSync)
            {
                _needsReconnectCheck = false;
                if (capDown)
                {
                    IsReconnecting = true;
                    var old = Capture;
                    var reopened = InputCaptureRuntime.TryOpen(enumerator, Config.CaptureDeviceId);
                    if (reopened is not null)
                    {
                        Capture = reopened;
                        old?.Dispose();
                        IsReconnecting = false;
                    }
                }

                if (renDown && !string.IsNullOrWhiteSpace(Config.PairedRenderDeviceId))
                {
                    var old = Render;
                    var reopened = OutputEndpointRuntime.TryOpen(enumerator, Config.PairedRenderDeviceId);
                    if (reopened is not null)
                    {
                        Render = reopened;
                        old?.Dispose();
                    }
                }
            }
        }

        public void Dispose()
        {
            Capture?.Dispose();
            Render?.Dispose();
            Dsp.Dispose();
        }
    }

    private sealed class PreviewCaptureRuntime : IDisposable
    {
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _rawBuffer;
        private readonly ISampleProvider _sampleProvider;
        private readonly float[] _scratch = new float[2048];

        public string ChannelId { get; }
        public string Label { get; }
        public int NativeSampleRate { get; }
        public float LastRmsDb { get; private set; } = -90.0f;

        private PreviewCaptureRuntime(MMDevice device, string channelId, string label)
        {
            ChannelId = channelId;
            Label = label;
            _capture = new WasapiCapture(device, true, 30);
            NativeSampleRate = _capture.WaveFormat.SampleRate;
            _rawBuffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };

            ISampleProvider sp = _rawBuffer.ToSampleProvider();
            if (sp.WaveFormat.Channels > 1)
                sp = new StereoToMonoSampleProvider(sp);
            _sampleProvider = sp;

            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
        }

        public static PreviewCaptureRuntime? TryOpen(MMDeviceEnumerator enumerator, string chId, string deviceId, string label)
        {
            try
            {
                var dev = enumerator.GetDevice(deviceId);
                return new PreviewCaptureRuntime(dev, chId, label);
            }
            catch
            {
                return null;
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0) return;
            _rawBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

            int read;
            float sumSq = 0;
            int total = 0;
            while ((read = _sampleProvider.Read(_scratch, 0, _scratch.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                    sumSq += _scratch[i] * _scratch[i];
                total += read;
            }

            if (total > 0)
            {
                LastRmsDb = Math.Clamp(ChannelDsp.LinearToDb(MathF.Sqrt(sumSq / total)), -90.0f, 0.0f);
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

    private sealed class InputCaptureRuntime : IDisposable
    {
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _rawBuffer;
        private readonly ISampleProvider _convertedProvider;
        private readonly float[] _readScratch = new float[4096];

        public DriftCompensatingRingBuffer RingBuffer { get; }
        public int NativeSampleRate { get; }
        public volatile bool IsFaulted;

        private InputCaptureRuntime(MMDevice device)
        {
            _capture = new WasapiCapture(device, true, 20);
            NativeSampleRate = _capture.WaveFormat.SampleRate;
            bool isBluetoothBursty = NativeSampleRate <= 24000 ||
                device.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
                device.FriendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                device.FriendlyName.Contains("耳机", StringComparison.OrdinalIgnoreCase);
            RingBuffer = new DriftCompensatingRingBuffer(16384, isBluetoothBursty ? 2400 : 1920, MasterSampleRate);
            _rawBuffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };

            ISampleProvider sp = _rawBuffer.ToSampleProvider();
            if (sp.WaveFormat.Channels > 1)
                sp = new StereoToMonoSampleProvider(sp);
            if (sp.WaveFormat.SampleRate != MasterSampleRate)
                sp = new WdlResamplingSampleProvider(sp, MasterSampleRate);

            _convertedProvider = sp;
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null)
                    IsFaulted = true;
            };
            _capture.StartRecording();
        }

        public static InputCaptureRuntime? TryOpen(MMDeviceEnumerator enumerator, string deviceId)
        {
            try
            {
                var dev = enumerator.GetDevice(deviceId);
                if (dev.State != DeviceState.Active) return null;
                return new InputCaptureRuntime(dev);
            }
            catch
            {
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

    private sealed class OutputEndpointRuntime : IDisposable
    {
        private readonly WasapiOut _out;
        private readonly BufferedWaveProvider _buffer;
        private readonly byte[] _byteScratch = new byte[FrameSamples * 2 * sizeof(float)];
        public volatile bool IsFaulted;

        private OutputEndpointRuntime(MMDevice device)
        {
            var format = WaveFormat.CreateIeeeFloatWaveFormat(MasterSampleRate, 2);
            _buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(160),
                DiscardOnBufferOverflow = true
            };

            _out = new WasapiOut(device, AudioClientShareMode.Shared, true, 25);
            _out.PlaybackStopped += (_, args) =>
            {
                if (args.Exception is not null)
                    IsFaulted = true;
            };
            _out.Init(_buffer);
            _out.Play();
        }

        public static OutputEndpointRuntime? TryOpen(MMDeviceEnumerator enumerator, string deviceId)
        {
            try
            {
                var dev = enumerator.GetDevice(deviceId);
                if (dev.State != DeviceState.Active) return null;
                return new OutputEndpointRuntime(dev);
            }
            catch
            {
                return null;
            }
        }

        public void WriteMonoFrame(ReadOnlySpan<float> monoFrame)
        {
            if (IsFaulted) return;
            int offset = 0;
            for (int i = 0; i < monoFrame.Length; i++)
            {
                float s = monoFrame[i];
                BitConverter.TryWriteBytes(_byteScratch.AsSpan(offset, 4), s);
                offset += 4;
                BitConverter.TryWriteBytes(_byteScratch.AsSpan(offset, 4), s);
                offset += 4;
            }
            try
            {
                _buffer.AddSamples(_byteScratch, 0, offset);
            }
            catch
            {
                IsFaulted = true;
            }
        }

        public void Dispose()
        {
            try { _out.Stop(); } catch { }
            _out.Dispose();
        }
    }
}
