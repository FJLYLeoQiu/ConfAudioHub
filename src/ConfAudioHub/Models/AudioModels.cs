namespace ConfAudioHub.Models;

public sealed record AudioDeviceDto(
    string Id,
    string Name,
    string Flow, // "Capture" | "Render"
    bool IsDefault
);

public sealed class InputChannelConfig
{
    public string ChannelId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "未命名麦克风";
    public string CaptureDeviceId { get; set; } = string.Empty;
    /// <summary>
    /// Optional paired headset speaker (Render endpoint) for N-1 Mix-Minus monitoring &amp; intercom.
    /// </summary>
    public string? PairedRenderDeviceId { get; set; }

    public bool Enabled { get; set; } = true;
    public bool Muted { get; set; } = false;
    /// <summary>
    /// Send this mic to the virtual conference microphone (meeting software input).
    /// </summary>
    public bool SendToConference { get; set; } = true;
    /// <summary>
    /// Send this mic to other local participants' headsets (N-1 intercom, never back to self).
    /// </summary>
    public bool SendToLocalIntercom { get; set; } = true;
    /// <summary>
    /// Whether this participant's headset hears remote meeting audio.
    /// </summary>
    public bool ReceiveConferenceAudio { get; set; } = true;
    /// <summary>
    /// Whether this participant's headset hears other local participants (excluding self).
    /// </summary>
    public bool ReceiveLocalIntercom { get; set; } = true;

    public float InputGainDb { get; set; } = 0.0f;
    public float OutputGainDb { get; set; } = 0.0f;
    public float NoiseGateThresholdDb { get; set; } = -45.0f;
    public bool EnableAgc { get; set; } = true;
    public bool EnableHighPass { get; set; } = true;
}

public sealed class EngineConfig
{
    /// <summary>
    /// Render endpoint feeding the virtual microphone cable (e.g. "CABLE Input (VB-Audio Virtual Cable)").
    /// Meeting software selects the paired Capture side ("CABLE Output") as its Microphone.
    /// </summary>
    public string VirtualMicRenderDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Capture endpoint receiving remote meeting audio from the virtual speaker cable
    /// (e.g. "CABLE-B Output" or loopback of a dedicated virtual speaker).
    /// Meeting software selects the paired Render side ("CABLE-B Input") as its Speaker.
    /// </summary>
    public string VirtualSpeakerCaptureDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Optional room speaker for monitoring remote audio.
    /// </summary>
    public string? RoomSpeakerRenderDeviceId { get; set; }

    public bool EnableDuganAutoMix { get; set; } = true;
    public float ConferenceMasterGainDb { get; set; } = 0.0f;
    public float RemoteReturnGainDb { get; set; } = 0.0f;
    public float LocalIntercomGainDb { get; set; } = -3.0f;

    public List<InputChannelConfig> Channels { get; set; } = new();
}

public sealed record ChannelTelemetry(
    string ChannelId,
    string Label,
    float InputLevelDb,
    float DuganGainDb,
    bool VoiceActive,
    bool IsRunning,
    double BufferFillRatio,
    double ResampleRatio
);

public sealed record EngineTelemetry(
    bool IsRunning,
    float ConferenceOutLevelDb,
    float RemoteInLevelDb,
    List<ChannelTelemetry> Channels
);
