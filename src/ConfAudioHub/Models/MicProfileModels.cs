namespace ConfAudioHub.Models;

/// <summary>
/// Semantic pickup role for a microphone in the conference room.
/// </summary>
public enum MicRole
{
    Host = 0,      // 主持人优先拾音设备
    Table = 1,     // 会议桌发言区域设备
    Auxiliary = 2  // 辅助拾音设备
}

/// <summary>
/// Explicit operational health state of a capture device.
/// </summary>
public enum DeviceHealthStatus
{
    Healthy = 0,
    Degraded = 1,
    Disconnected = 2,
    Faulted = 3
}

/// <summary>
/// Persistent profile for a physical microphone endpoint, supporting zone assignment,
/// role/priority, customizable 2D floorplan coordinates, and reconnect recovery.
/// </summary>
public sealed class MicDeviceProfile
{
    public string DeviceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = "未命名麦克风";
    public string ZoneId { get; set; } = "table-center";
    public string ZoneName { get; set; } = "会议桌中部";
    public MicRole MicRole { get; set; } = MicRole.Table;
    public int Priority { get; set; } = 50;
    public bool Enabled { get; set; } = true;
    public double LayoutX { get; set; } = 0.5;
    public double LayoutY { get; set; } = 0.5;
    public string LastKnownState { get; set; } = "未知";
    public string? LastError { get; set; }
    public string? ContainerId { get; set; }
    public string? HardwareSlot { get; set; }
}

/// <summary>
/// Real-time per-microphone acoustic quality snapshot computed from actual audio frames.
/// Note: EstimatedSnrDb is derived from adaptive noise-floor tracking (not a lab reference SNR).
/// EchoResidualRatio is -1 when software AEC is inactive or far-end is silent.
/// </summary>
public sealed record MicQualityMetrics(
    string ChannelId,
    float RmsDb,
    float PeakDb,
    float VadProbability,
    float EstimatedSnrDb,
    float NoiseFloorDb,
    bool IsMuted,
    float ClippingRatio,
    float EchoResidualRatio,
    long DroppedFrames,
    DeviceHealthStatus HealthStatus,
    float QualityScore,
    DateTime MeasuredAtUtc
);

/// <summary>
/// Per-device clock alignment and drift telemetry derived from DriftCompensatingRingBuffer.
/// </summary>
public sealed record DeviceClockMetrics(
    string ChannelId,
    int NativeSampleRate,
    double EstimatedLatencyMs,
    double TargetLatencyMs,
    double ResampleRatio,
    double EstimatedDriftPpm,
    long UnderrunCount,
    long OverflowCount,
    bool HasRecentJitter,
    bool IsClockAligned,
    DateTime LastCaptureUtc
);
