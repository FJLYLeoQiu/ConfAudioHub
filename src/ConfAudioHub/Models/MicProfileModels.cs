using System.Diagnostics;

namespace ConfAudioHub.Models;

/// <summary>
/// Monotonic clock helper that anchors Stopwatch ticks to UTC once at process startup,
/// allowing the 10ms real-time MixLoop to record low-overhead monotonic timestamps without
/// calling DateTime.UtcNow, while readers reconstruct accurate measurement UTC timestamps.
/// </summary>
public static class MonotonicClock
{
    private static readonly DateTime AnchorUtc = DateTime.UtcNow;
    private static readonly long AnchorTimestamp = Stopwatch.GetTimestamp();
    private static readonly double TicksToSeconds = 1.0 / Stopwatch.Frequency;

    public static long GetTimestamp() => Stopwatch.GetTimestamp();

    public static DateTime ToUtc(long monotonicTimestampTicks)
    {
        if (monotonicTimestampTicks <= 0)
            return DateTime.MinValue;

        double deltaSeconds = (monotonicTimestampTicks - AnchorTimestamp) * TicksToSeconds;
        return AnchorUtc.AddSeconds(deltaSeconds);
    }

    public static double ElapsedMs(long earlierTicks, long laterTicks)
    {
        if (earlierTicks <= 0 || laterTicks < earlierTicks)
            return 0.0;

        return (laterTicks - earlierTicks) * TicksToSeconds * 1000.0;
    }
}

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
/// Note: A muted healthy device remains Healthy (never Faulted).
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
/// Atomic single-frame per-microphone acoustic quality snapshot computed from actual audio frames.
/// - Stage: "Raw" (pre-AEC/pre-DSP physical pickup) or "Processed" (post-AEC/post-DSP output).
/// - SignalHealthScore (0..100): electrical/link health (connected, no clipping, no jitter).
/// - SpeechQualityScore (0..100 or null): valid ONLY when HasValidSpeech is true; null (N/A) during silence/noise/mute.
/// - BufferDiscontinuityEvents: ring-buffer underrun + overflow event count (NOT exact dropped sample/frame count).
/// - EchoResidualRatio: AEC error-energy / mic-energy proxy (not ERLE or a direct acoustic echo measurement);
///   -1 when software AEC is inactive, far-end is silent, or double-talk is active.
/// - MeasuredAtUtc: reconstructed from the real-time monotonic timestamp captured during MixLoop analysis (NOT UI query time).
/// </summary>
public sealed record MicQualityMetrics(
    string ChannelId,
    string Stage,
    long FrameSequence,
    float RmsDb,
    float PeakDb,
    float VadProbability,
    float EstimatedSnrDb,
    float NoiseFloorDb,
    bool IsMuted,
    bool HasValidSpeech,
    float ClippingRatio,
    float EchoResidualRatio,
    long BufferDiscontinuityEvents,
    DeviceHealthStatus HealthStatus,
    float SignalHealthScore,
    float? SpeechQualityScore,
    long MeasuredTimestampTicks,
    DateTime MeasuredAtUtc
);

/// <summary>
/// Paired quality snapshot separating raw pre-DSP physical pickup quality from post-DSP output quality.
/// </summary>
public sealed record ChannelQualitySnapshot(
    string ChannelId,
    MicQualityMetrics RawMicQuality,
    MicQualityMetrics ProcessedAudioQuality
)
{
    /// <summary>True only when Raw and Processed measurements belong to the same MixLoop frame.</summary>
    public bool IsFrameAligned => RawMicQuality.FrameSequence == ProcessedAudioQuality.FrameSequence;
}

/// <summary>
/// Per-device buffer stability and monotonic clock-rate telemetry derived from DriftCompensatingRingBuffer.
/// IMPORTANT:
/// - BufferCorrectionPpm reflects PI buffer fill-level correction, NOT true hardware clock drift.
/// - HostArrivalRateDeviationPpm is computed from samples and host-arrival timestamps at the ring-buffer
///   write boundary after >= 5s; it includes upstream resampling/scheduling effects and is NOT hardware clock drift.
///   A legacy RealClockDriftPpm alias is retained for compatibility.
/// - IsBufferStable indicates single-device ring-buffer stability ONLY; it does NOT prove multi-device acoustic time alignment.
/// - LastBufferWriteTimestampTicks is the host monotonic timestamp when PCM arrived at the ring buffer (NOT hardware capture time).
/// </summary>
public sealed record DeviceClockMetrics(
    string ChannelId,
    long FrameSequence,
    int NativeSampleRate,
    double EstimatedLatencyMs,
    double TargetLatencyMs,
    double ResampleRatio,
    double BufferCorrectionPpm,
    double? HostArrivalRateDeviationPpm,
    long UnderrunCount,
    long OverflowCount,
    long BufferDiscontinuityEvents,
    bool HasRecentJitter,
    bool IsBufferStable,
    long LastBufferWriteTimestampTicks,
    double MsSinceLastBufferWrite,
    long MeasuredTimestampTicks,
    DateTime MeasuredAtUtc
)
{
    /// <summary>Legacy compatibility alias. This is host-arrival rate deviation, not a hardware clock measurement.</summary>
    [Obsolete("Use HostArrivalRateDeviationPpm; this is not a hardware clock measurement.")]
    public double? RealClockDriftPpm => HostArrivalRateDeviationPpm;
}
