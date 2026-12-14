namespace ConfAudioHub.Models;

public sealed record AudioDeviceDto(
    string Id,
    string Name,
    string Flow, // "Capture" | "Render"
    bool IsDefault,
    string? HardwareSlot = null, // e.g. "Port_#0002.Hub_#0004" or short endpoint suffix
    string? ContainerId = null   // Shared GUID linking Capture & Render on the exact same USB Dongle
);

public enum ChannelDeviceRole
{
    Speakerphone = 0, // Jabra Speak 750 / 桌面全向麦
    InEarHeadset = 1  // 入耳式蓝牙耳机 / 头戴耳麦
}

public sealed class InputChannelConfig
{
    public ChannelDeviceRole DeviceRole { get; set; } = ChannelDeviceRole.Speakerphone;
    public string ChannelId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "未命名麦克风";
    public string CaptureDeviceId { get; set; } = string.Empty;
    public string? PairedRenderDeviceId { get; set; }
    public string? HardwareSlot { get; set; }
    public string? ContainerId { get; set; }

    public bool Enabled { get; set; } = true;
    public bool Muted { get; set; } = false;
    public bool SendToConference { get; set; } = true;
    public bool SendToLocalIntercom { get; set; } = false;
    public bool ReceiveConferenceAudio { get; set; } = true;
    public bool ReceiveLocalIntercom { get; set; } = false;

    public float InputGainDb { get; set; } = 0.0f;
    public float OutputGainDb { get; set; } = 0.0f;
    public float NoiseGateThresholdDb { get; set; } = -45.0f;
    public int AcousticDelayMs { get; set; } = 0;
    public bool EnableAgc { get; set; } = true;
    public bool EnableHighPass { get; set; } = true;
    public bool EnableDenoiser { get; set; } = true;

    // V0.7 MicDeviceProfile & Zone persistence (backward compatible defaults)
    public string ZoneId { get; set; } = "table-center";
    public string ZoneName { get; set; } = "会议桌中部";
    public MicRole MicRole { get; set; } = MicRole.Table;
    public int Priority { get; set; } = 50;
    public double LayoutX { get; set; } = 0.5;
    public double LayoutY { get; set; } = 0.5;
}

public sealed class EngineConfig
{
    public string VirtualMicRenderDeviceId { get; set; } = string.Empty;
    public string VirtualSpeakerCaptureDeviceId { get; set; } = string.Empty;
    public string? RoomSpeakerRenderDeviceId { get; set; }

    // Independent control for 3.5mm headphone jack / live room mixer PA output
    public bool RoomSpeakerEnabled { get; set; } = true;
    public float RoomSpeakerGainDb { get; set; } = 0.0f;

    public bool EnableDuganAutoMix { get; set; } = true;
    // V0.7 Smart Pickup master switch (false = 100% classic v0.6.1 Dugan fallback)
    public bool EnableSmartPickup { get; set; } = false;
    public bool EnableRemoteDucking { get; set; } = false;
    public bool EnableSoftwareAec { get; set; } = true;
    public float RemoteDuckingAttenuationDb { get; set; } = -12.0f;
    public bool EnableGlobalDenoiser { get; set; } = true;
    public float ConferenceMasterGainDb { get; set; } = 0.0f;
    public float RemoteReturnGainDb { get; set; } = 0.0f;
    public float LocalIntercomGainDb { get; set; } = -3.0f;

    public List<InputChannelConfig> Channels { get; set; } = new();
}

public sealed class PresetEntry
{
    public string Name { get; set; } = "默认会议预设";
    public EngineConfig Config { get; set; } = new();
}

public sealed record EngineStartReport(
    bool VirtualMicReady,
    bool VirtualSpeakerConfigured,
    bool VirtualSpeakerReady,
    bool RoomSpeakerConfigured,
    bool RoomSpeakerReady,
    int ActiveChannelsReady,
    int ActiveChannelsRequested
);

public sealed record ChannelTelemetry(
    string ChannelId,
    string Label,
    float InputLevelDb,
    float DuganGainDb,
    bool VoiceActive,
    bool IsConnected,
    string ConnectionState,
    int NativeSampleRate,
    double EstimatedLatencyMs,
    long UnderrunCount,
    long OverflowCount,
    bool HasJitterWarning,
    double ResampleRatio,
    bool IsPrimarySpeaker,
    bool Muted,
    float PeakDb = -90.0f,
    float VadProbability = 0.0f,
    float EstimatedSnrDb = 0.0f,
    float ClippingRatio = 0.0f,
    float EchoResidualRatio = -1.0f,
    float SignalHealthScore = 100.0f,
    float? SpeechQualityScore = null,
    bool HasValidSpeech = false,
    float RawRmsDb = -90.0f,
    float RawEstimatedSnrDb = 0.0f,
    float? RawSpeechQualityScore = null,
    double BufferCorrectionPpm = 0.0,
    double? RealClockDriftPpm = null,
    bool IsBufferStable = true,
    long BufferDiscontinuityEvents = 0,
    string ZoneId = "table-center",
    string MicRole = "Table",
    string HealthStatus = "Healthy",
    string PickupRole = "Inactive",
    float SmartPickupScore = 0.0f
);

public sealed record EngineTelemetry(
    bool IsRunning,
    bool IsPreviewing,
    bool IsRecording,
    string RecordingDurationText,
    string ActiveDenoiserBackend,
    float ConferenceOutLevelDb,
    float RemoteInLevelDb,
    float RoomSpeakerOutLevelDb,
    float RemoteDuckingGainDb,
    List<ChannelTelemetry> Channels,
    bool IsPrivateDiscussion = false,
    string? BridgeHealthWarning = null,
    string RecorderState = "Stopped",
    int RecordingQueueDepth = 0,
    long RecordingDroppedFrames = 0,
    bool SmartPickupEnabled = false,
    string SmartPickupMode = "Disabled",
    string? PrimarySpeakerChannelId = null,
    string? ActiveZoneId = null,
    long SmartPickupHandoverCount = 0
);
