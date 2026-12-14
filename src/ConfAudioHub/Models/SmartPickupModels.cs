namespace ConfAudioHub.Models;

/// <summary>
/// High-level operating mode of the Stage 3 Smart Pickup & Host Tracking coordinator.
/// </summary>
public enum PickupSelectionMode
{
    Disabled = 0,
    Idle = 1,
    SingleSpeaker = 2,
    MultiSpeaker = 3,
    HostTracking = 4,
    Failover = 5
}

/// <summary>
/// Explicit reason for the most recent primary microphone lock or handover.
/// </summary>
public enum HandoverReason
{
    None = 0,
    InitialLock = 1,
    QualityHandover = 2,
    HostPriorityLock = 3,
    PrimarySilentRelease = 4,
    PrimaryFaultFailover = 5
}

/// <summary>
/// Per-channel role assigned by SmartPickupCoordinator for the current 10ms frame.
/// </summary>
public enum ChannelSelectionRole
{
    Inactive = 0,
    Primary = 1,
    CoSpeaker = 2,
    Standby = 3
}

/// <summary>
/// Tunable hysteresis, hold-time, co-speaker, and gain-smoothing parameters for SmartPickupCoordinator.
/// Defaults are conservative for multi-Jabra conference rooms (48kHz / 10ms frames).
/// </summary>
public sealed class SmartPickupOptions
{
    /// <summary>Minimum composite score advantage required for a challenger mic to take over from the current primary.</summary>
    public float SwitchMarginScore { get; set; } = 8.0f;

    /// <summary>Minimum time (ms) to hold the current primary mic before switching to another healthy mic (bypassed on fault/mute).</summary>
    public double MinHoldMs { get; set; } = 300.0;

    /// <summary>Continuous time (ms) a challenger must maintain its advantage before handover commits (anti-spike / anti-ping-pong).</summary>
    public double SwitchConfirmMs { get; set; } = 120.0;

    /// <summary>Continuous silence duration (ms) on the current primary before releasing back to Idle when nobody else is speaking.</summary>
    public double SilenceReleaseMs { get; set; } = 450.0;

    /// <summary>Bounded priority bonus applied ONLY when a MicRole.Host channel has valid speech (never applied during silence).</summary>
    public float HostRoleBonus { get; set; } = 6.0f;

    /// <summary>Max score gap below primary for a simultaneous speaker to remain active as a CoSpeaker rather than being attenuated to standby.</summary>
    public float CoSpeakerScoreDelta { get; set; } = 10.0f;

    /// <summary>Minimum raw speech quality score required for a secondary mic to qualify as a simultaneous CoSpeaker.</summary>
    public float MinCoSpeakerScore { get; set; } = 45.0f;

    /// <summary>Linear gain floor for non-speaking / room-crosstalk standby microphones (0.08 ≈ -22 dB, matching classic Dugan floor).</summary>
    public float StandbyFloorGain { get; set; } = 0.08f;

    /// <summary>Per-10ms-frame exponential smoothing coefficient when gain is rising (fast attack ≈ 25-30ms).</summary>
    public float GainAttackCoeff { get; set; } = 0.35f;

    /// <summary>Per-10ms-frame exponential smoothing coefficient when gain is falling (smooth release/crossfade ≈ 90-120ms).</summary>
    public float GainReleaseCoeff { get; set; } = 0.10f;
}

/// <summary>
/// Zero-allocation value-type per-channel input passed from MixLoop into SmartPickupCoordinator on each 10ms frame.
/// Uses pre-AEC / pre-AGC RawMicQuality metrics so AGC boost on distant mics never distorts physical mic comparison.
/// </summary>
public readonly struct SmartPickupFrameInput
{
    public string ChannelId { get; init; }
    public string ZoneId { get; init; }
    public string ZoneName { get; init; }
    public MicRole MicRole { get; init; }
    public int Priority { get; init; }
    public bool IsEligible { get; init; }
    public bool IsFaultedOrDisconnected { get; init; }
    public bool RawHasValidSpeech { get; init; }
    public float RawSpeechQualityScore { get; init; }
    public float RawRmsDb { get; init; }
    public float RawEstimatedSnrDb { get; init; }
    public float RawSignalHealthScore { get; init; }
    public float PreAgcRms { get; init; }
}

/// <summary>
/// Atomic single-frame per-channel smart pickup decision exposed to telemetry / UI.
/// </summary>
public sealed record SmartPickupChannelDecision(
    string ChannelId,
    long FrameSequence,
    ChannelSelectionRole Role,
    float CompositeScore,
    float TargetGain,
    float SmoothedGain,
    bool HasValidSpeech
);

/// <summary>
/// Atomic single-frame global coordinator snapshot exposed to telemetry / UI via lock-free SeqLock.
/// </summary>
public sealed record SmartPickupSnapshot(
    bool Enabled,
    long FrameSequence,
    PickupSelectionMode Mode,
    string? PrimaryChannelId,
    string? PrimaryZoneId,
    string? PrimaryZoneName,
    int CoSpeakerCount,
    long HandoverCount,
    HandoverReason LastHandoverReason,
    long LastHandoverTimestampTicks,
    long MeasuredTimestampTicks,
    DateTime MeasuredAtUtc
);
