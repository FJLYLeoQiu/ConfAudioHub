using System.Collections.Concurrent;
using System.Diagnostics;
using ConfAudioHub.Dsp;
using ConfAudioHub.Models;

namespace ConfAudioHub.Engine;

/// <summary>
/// Monitors per-device ring-buffer stability (BufferCorrectionPpm, IsBufferStable, discontinuity events)
/// and long-term monotonic host-arrival sample-rate drift (RealClockDriftPpm, computed ONLY after >= 5s).
/// IMPORTANT:
/// - IsBufferStable monitors single-device ring-buffer health ONLY; it does NOT claim multi-device acoustic sync.
/// - Pre-register channels via RegisterChannel() during initialization so MixLoop performs zero allocations.
/// - Uses per-channel SeqLock snapshots for tear-free concurrent UI reads with zero locks on MixLoop.
/// </summary>
public sealed class DeviceClockManager
{
    public const double MinObservationSecondsForRealDrift = 5.0;
    private const double MaxStableLatencyErrorMs = 25.0;
    private const double MaxStableBufferCorrectionPpm = 1500.0;

    private struct ClockSnapshotState
    {
        public long FrameSequence;
        public int NativeSampleRate;
        public double EstimatedLatencyMs;
        public double TargetLatencyMs;
        public double ResampleRatio;
        public double BufferCorrectionPpm;
        public double RealClockDriftPpmValue;
        public bool HasRealClockDriftPpm;
        public long UnderrunCount;
        public long OverflowCount;
        public long BufferDiscontinuityEvents;
        public bool HasRecentJitter;
        public bool IsBufferStable;
        public long LastBufferWriteTimestampTicks;
        public long MeasuredTimestampTicks;
    }

    private sealed class ChannelClockState
    {
        // Writer-only fields (single writer: MixLoop)
        public double SmoothedBufferCorrectionPpm;
        public long FrameSeq;

        // SeqLock-protected snapshot
        private long _seq;
        private ClockSnapshotState _published;

        public void Publish(in ClockSnapshotState next)
        {
            long current = Volatile.Read(ref _seq);
            Volatile.Write(ref _seq, current + 1);
            Thread.MemoryBarrier();
            _published = next;
            Thread.MemoryBarrier();
            Volatile.Write(ref _seq, current + 2);
        }

        public bool TryReadConsistent(out ClockSnapshotState state)
        {
            for (int attempt = 0; attempt < 64; attempt++)
            {
                long v1 = Volatile.Read(ref _seq);
                if ((v1 & 1) != 0)
                {
                    Thread.SpinWait(10);
                    continue;
                }
                Thread.MemoryBarrier();
                ClockSnapshotState copy = _published;
                Thread.MemoryBarrier();
                long v2 = Volatile.Read(ref _seq);
                if (v1 == v2)
                {
                    state = copy;
                    return true;
                }
            }
            // Bounded SeqLock retries exhausted: report failure and return a known-consistent baseline.
            state = new ClockSnapshotState { TargetLatencyMs = 40.0, ResampleRatio = 1.0 };
            return false;
        }
    }

    private readonly ConcurrentDictionary<string, ChannelClockState> _states = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pre-registers a channel's clock state during device initialization (off the real-time thread)
    /// so the first MixLoop frame does not allocate a ChannelClockState object.
    /// </summary>
    public void RegisterChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return;
        _states.GetOrAdd(channelId, static _ => new ChannelClockState());
    }

    public void RemoveChannel(string channelId)
    {
        if (!string.IsNullOrWhiteSpace(channelId))
            _states.TryRemove(channelId, out _);
    }

    public void Clear() => _states.Clear();

    /// <summary>
    /// Updates per-channel buffer stability and monotonic drift telemetry from DriftCompensatingRingBuffer.
    /// Zero allocations when RegisterChannel() was called during channel setup.
    /// </summary>
    public void UpdateFromRingBuffer(string channelId, int nativeSampleRate, DriftCompensatingRingBuffer ringBuffer, bool isConnected)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        bool hasArrivalSnapshot = ringBuffer.TryGetArrivalRateSnapshot(
            out long firstTs,
            out long lastTs,
            out long samplesSinceFirstWrite);
        double observedSec = hasArrivalSnapshot && firstTs > 0 && lastTs > firstTs
            ? (lastTs - firstTs) / (double)Stopwatch.Frequency
            : 0.0;

        UpdateObservation(
            channelId,
            nativeSampleRate,
            nominalBufferSampleRate: ringBuffer.SampleRate,
            estimatedLatencyMs: ringBuffer.EstimatedLatencyMs,
            targetLatencyMs: ringBuffer.TargetLatencyMs,
            resampleRatio: ringBuffer.CurrentResampleRatio,
            underrunCount: ringBuffer.UnderrunCount,
            overflowCount: ringBuffer.OverflowCount,
            hasRecentJitter: ringBuffer.HasRecentJitter,
            isConnected: isConnected,
            samplesSinceFirstWrite: hasArrivalSnapshot ? samplesSinceFirstWrite : 0,
            observedElapsedSeconds: observedSec,
            lastBufferWriteTimestampTicks: lastTs,
            measuredTimestampTicks: nowTicks
        );
    }

    /// <summary>
    /// Deterministic observation update entry point (used by UpdateFromRingBuffer and unit tests).
    /// Distinguishes PI BufferCorrectionPpm from long-term monotonic RealClockDriftPpm.
    /// </summary>
    public void UpdateObservation(
        string channelId,
        int nativeSampleRate,
        int nominalBufferSampleRate,
        double estimatedLatencyMs,
        double targetLatencyMs,
        double resampleRatio,
        long underrunCount,
        long overflowCount,
        bool hasRecentJitter,
        bool isConnected,
        long samplesSinceFirstWrite,
        double observedElapsedSeconds,
        long lastBufferWriteTimestampTicks,
        long measuredTimestampTicks)
    {
        // Channel state must be registered off the real-time thread. A hot-removed
        // ChannelRuntime may still exist in MixLoop's local snapshot; skip its telemetry
        // instead of recreating state (and allocating) from the 10ms audio thread.
        if (!_states.TryGetValue(channelId, out var state))
            return;

        long nextSeq = ++state.FrameSeq;
        long discontinuities = underrunCount + overflowCount;

        if (!isConnected)
        {
            state.Publish(new ClockSnapshotState
            {
                FrameSequence = nextSeq,
                NativeSampleRate = nativeSampleRate,
                EstimatedLatencyMs = 0.0,
                TargetLatencyMs = targetLatencyMs,
                ResampleRatio = 1.0,
                BufferCorrectionPpm = 0.0,
                RealClockDriftPpmValue = 0.0,
                HasRealClockDriftPpm = false,
                UnderrunCount = underrunCount,
                OverflowCount = overflowCount,
                BufferDiscontinuityEvents = discontinuities,
                HasRecentJitter = hasRecentJitter,
                IsBufferStable = false,
                LastBufferWriteTimestampTicks = lastBufferWriteTimestampTicks,
                MeasuredTimestampTicks = measuredTimestampTicks
            });
            return;
        }

        double instantBufferPpm = (resampleRatio - 1.0) * 1_000_000.0;
        state.SmoothedBufferCorrectionPpm += (instantBufferPpm - state.SmoothedBufferCorrectionPpm) * 0.08;

        // RealClockDriftPpm is ONLY computed when we have >= 5s of monotonic elapsed time and positive sample count.
        // Otherwise it stays null (never fabricated from buffer fill error).
        bool hasRealDrift = false;
        double realDriftPpm = 0.0;
        if (observedElapsedSeconds >= MinObservationSecondsForRealDrift &&
            samplesSinceFirstWrite > 0 &&
            nominalBufferSampleRate > 0)
        {
            double measuredRateHz = samplesSinceFirstWrite / observedElapsedSeconds;
            realDriftPpm = ((measuredRateHz - nominalBufferSampleRate) / nominalBufferSampleRate) * 1_000_000.0;
            hasRealDrift = true;
        }

        double latencyErr = Math.Abs(estimatedLatencyMs - targetLatencyMs);
        bool isBufferStable =
            !hasRecentJitter &&
            latencyErr <= MaxStableLatencyErrorMs &&
            Math.Abs(state.SmoothedBufferCorrectionPpm) <= MaxStableBufferCorrectionPpm;

        state.Publish(new ClockSnapshotState
        {
            FrameSequence = nextSeq,
            NativeSampleRate = nativeSampleRate,
            EstimatedLatencyMs = estimatedLatencyMs,
            TargetLatencyMs = targetLatencyMs,
            ResampleRatio = resampleRatio,
            BufferCorrectionPpm = state.SmoothedBufferCorrectionPpm,
            RealClockDriftPpmValue = realDriftPpm,
            HasRealClockDriftPpm = hasRealDrift,
            UnderrunCount = underrunCount,
            OverflowCount = overflowCount,
            BufferDiscontinuityEvents = discontinuities,
            HasRecentJitter = hasRecentJitter,
            IsBufferStable = isBufferStable,
            LastBufferWriteTimestampTicks = lastBufferWriteTimestampTicks,
            MeasuredTimestampTicks = measuredTimestampTicks
        });
    }

    public bool TryGetMetrics(string channelId, out DeviceClockMetrics metrics)
    {
        if (_states.TryGetValue(channelId, out var state) && state.TryReadConsistent(out var snap))
        {
            metrics = Materialize(channelId, snap);
            return true;
        }

        metrics = new DeviceClockMetrics(
            channelId, 0, 0, 0.0, 40.0, 1.0, 0.0, null, 0, 0, 0, false, false, 0, 0.0, 0, DateTime.MinValue);
        return false;
    }

    public List<DeviceClockMetrics> GetAllSnapshots()
    {
        var list = new List<DeviceClockMetrics>(_states.Count);
        foreach (var (id, state) in _states)
        {
            if (state.TryReadConsistent(out var snap))
                list.Add(Materialize(id, snap));
        }
        return list;
    }

    private static DeviceClockMetrics Materialize(string channelId, in ClockSnapshotState s)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        double msSinceWrite = s.LastBufferWriteTimestampTicks > 0
            ? MonotonicClock.ElapsedMs(s.LastBufferWriteTimestampTicks, nowTicks)
            : 0.0;

        return new DeviceClockMetrics(
            channelId,
            s.FrameSequence,
            s.NativeSampleRate,
            s.EstimatedLatencyMs,
            s.TargetLatencyMs,
            s.ResampleRatio,
            s.BufferCorrectionPpm,
            s.HasRealClockDriftPpm ? s.RealClockDriftPpmValue : null,
            s.UnderrunCount,
            s.OverflowCount,
            s.BufferDiscontinuityEvents,
            s.HasRecentJitter,
            s.IsBufferStable,
            s.LastBufferWriteTimestampTicks,
            msSinceWrite,
            s.MeasuredTimestampTicks,
            MonotonicClock.ToUtc(s.MeasuredTimestampTicks)
        );
    }
}
