using System.Collections.Concurrent;
using ConfAudioHub.Dsp;
using ConfAudioHub.Models;

namespace ConfAudioHub.Engine;

/// <summary>
/// Monitors clock synchronization, estimated drift (ppm), capture timestamps, and alignment health
/// across multiple independent USB/Bluetooth audio capture endpoints.
/// Zero-GC on the 10ms MixLoop update path; snapshot reads are lock-free.
/// </summary>
public sealed class DeviceClockManager
{
    private const double MaxAlignedLatencyErrorMs = 25.0;
    private const double MaxAlignedDriftPpm = 1500.0;

    private sealed class ChannelClockState
    {
        public int NativeSampleRate;
        public double EstimatedLatencyMs;
        public double TargetLatencyMs;
        public double ResampleRatio = 1.0;
        public double SmoothedDriftPpm;
        public long UnderrunCount;
        public long OverflowCount;
        public bool HasRecentJitter;
        public bool IsClockAligned = true;
        public DateTime LastCaptureUtc = DateTime.MinValue;
    }

    private readonly ConcurrentDictionary<string, ChannelClockState> _states = new(StringComparer.OrdinalIgnoreCase);

    public void RemoveChannel(string channelId)
    {
        if (!string.IsNullOrWhiteSpace(channelId))
            _states.TryRemove(channelId, out _);
    }

    public void Clear() => _states.Clear();

    /// <summary>
    /// Updates per-channel clock telemetry from DriftCompensatingRingBuffer.
    /// Allocation-free after first channel registration.
    /// </summary>
    public void UpdateFromRingBuffer(string channelId, int nativeSampleRate, DriftCompensatingRingBuffer ringBuffer, bool isConnected)
    {
        var state = _states.GetOrAdd(channelId, _ => new ChannelClockState());
        state.NativeSampleRate = nativeSampleRate;

        if (!isConnected)
        {
            state.IsClockAligned = false;
            return;
        }

        double ratio = ringBuffer.CurrentResampleRatio;
        double instantPpm = (ratio - 1.0) * 1_000_000.0;
        state.SmoothedDriftPpm += (instantPpm - state.SmoothedDriftPpm) * 0.08;
        state.ResampleRatio = ratio;
        state.EstimatedLatencyMs = ringBuffer.EstimatedLatencyMs;
        state.TargetLatencyMs = ringBuffer.TargetLatencyMs;
        state.UnderrunCount = ringBuffer.UnderrunCount;
        state.OverflowCount = ringBuffer.OverflowCount;
        state.HasRecentJitter = ringBuffer.HasRecentJitter;
        state.LastCaptureUtc = ringBuffer.LastWriteUtc;

        double latencyErr = Math.Abs(state.EstimatedLatencyMs - state.TargetLatencyMs);
        state.IsClockAligned =
            !state.HasRecentJitter &&
            latencyErr <= MaxAlignedLatencyErrorMs &&
            Math.Abs(state.SmoothedDriftPpm) <= MaxAlignedDriftPpm;
    }

    public bool TryGetMetrics(string channelId, out DeviceClockMetrics metrics)
    {
        if (_states.TryGetValue(channelId, out var s))
        {
            metrics = new DeviceClockMetrics(
                channelId,
                s.NativeSampleRate,
                s.EstimatedLatencyMs,
                s.TargetLatencyMs,
                s.ResampleRatio,
                s.SmoothedDriftPpm,
                s.UnderrunCount,
                s.OverflowCount,
                s.HasRecentJitter,
                s.IsClockAligned,
                s.LastCaptureUtc
            );
            return true;
        }

        metrics = new DeviceClockMetrics(channelId, 0, 0, 40.0, 1.0, 0, 0, 0, false, false, DateTime.MinValue);
        return false;
    }

    public List<DeviceClockMetrics> GetAllSnapshots()
    {
        var list = new List<DeviceClockMetrics>(_states.Count);
        foreach (var (id, s) in _states)
        {
            list.Add(new DeviceClockMetrics(
                id,
                s.NativeSampleRate,
                s.EstimatedLatencyMs,
                s.TargetLatencyMs,
                s.ResampleRatio,
                s.SmoothedDriftPpm,
                s.UnderrunCount,
                s.OverflowCount,
                s.HasRecentJitter,
                s.IsClockAligned,
                s.LastCaptureUtc
            ));
        }
        return list;
    }
}
