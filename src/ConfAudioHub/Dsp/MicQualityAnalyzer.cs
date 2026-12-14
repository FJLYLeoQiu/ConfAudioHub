using System.Diagnostics;
using ConfAudioHub.Models;

namespace ConfAudioHub.Dsp;

/// <summary>
/// Lock-free, zero-GC per-channel real-time microphone quality analyzer with SeqLock snapshot consistency.
/// Separates:
/// - SignalHealthScore (0..100): electrical/link health (connected, no clipping, no jitter).
/// - SpeechQualityScore (0..100 or null): valid ONLY when HasValidSpeech is true; null (N/A) during silence, mute, or pure ambient noise.
/// Can be instantiated independently for Raw (pre-AEC/pre-DSP) and Processed (post-AEC/post-DSP) stages.
/// </summary>
public sealed class MicQualityAnalyzer
{
    private const float ClipThreshold = 0.99f;
    private const float MinValidSpeechRmsDb = -52.0f;
    private const float MinValidSpeechSnrDb = 4.0f;
    private const float MinValidSpeechVadProb = 0.55f;

    internal struct SnapshotState
    {
        public long FrameSequence;
        public float RmsDb;
        public float PeakDb;
        public float NoiseFloorDb;
        public float EstimatedSnrDb;
        public float VadProbability;
        public float ClippingRatio;
        public float EchoResidualRatio;
        public long BufferDiscontinuityEvents;
        public bool IsMuted;
        public bool HasValidSpeech;
        public DeviceHealthStatus HealthStatus;
        public float SignalHealthScore;
        public float SpeechQualityScoreValue;
        public bool HasSpeechQualityScore;
        public long MeasuredTimestampTicks;
    }

    // Internal writer-only state (touched exclusively on MixLoop / single writer thread)
    private float _noiseFloorDb = -62.0f;
    private float _vadProb = 0.0f;
    private float _smoothedSpeechScore = 0.0f;
    private bool _hasSmoothedSpeech;
    private long _frameSeq;

    // SeqLock-protected published snapshot (single writer, lock-free multi-reader)
    private long _seq;
    private SnapshotState _published;

    /// <summary>Writer-only accessor used by PairedMicQualityBuffer after AnalyzeFrame completes on MixLoop.</summary>
    internal SnapshotState WriterLastPublishedState => _published;

    public MicQualityAnalyzer()
    {
        _published = CreateDefaultState();
    }

    internal static SnapshotState CreateDefaultState() => new()
    {
        FrameSequence = 0,
        RmsDb = -90.0f,
        PeakDb = -90.0f,
        NoiseFloorDb = -62.0f,
        EstimatedSnrDb = 0.0f,
        VadProbability = 0.0f,
        ClippingRatio = 0.0f,
        EchoResidualRatio = -1.0f,
        BufferDiscontinuityEvents = 0,
        IsMuted = false,
        HasValidSpeech = false,
        // No published frame yet (or a bounded SeqLock read could not validate one).
        // Report unavailable/disconnected rather than presenting an unobserved channel as healthy.
        HealthStatus = DeviceHealthStatus.Disconnected,
        SignalHealthScore = 0.0f,
        SpeechQualityScoreValue = 0.0f,
        HasSpeechQualityScore = false,
        MeasuredTimestampTicks = 0
    };

    public void Reset()
    {
        _noiseFloorDb = -62.0f;
        _vadProb = 0.0f;
        _smoothedSpeechScore = 0.0f;
        _hasSmoothedSpeech = false;
        _frameSeq = 0;
        PublishState(CreateDefaultState());
    }

    private void PublishState(in SnapshotState next)
    {
        long current = Volatile.Read(ref _seq);
        Volatile.Write(ref _seq, current + 1); // odd => write in progress
        Thread.MemoryBarrier();
        _published = next;
        Thread.MemoryBarrier();
        Volatile.Write(ref _seq, current + 2); // even => write committed
    }

    private SnapshotState ReadConsistentState()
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
            SnapshotState copy = _published;
            Thread.MemoryBarrier();
            long v2 = Volatile.Read(ref _seq);
            if (v1 == v2)
                return copy;
        }
        // Never expose an unvalidated multi-field struct. FrameSequence == 0 marks
        // this known-consistent baseline as temporarily unavailable under read contention.
        return CreateDefaultState();
    }

    /// <summary>
    /// Updates all quality metrics in-place with zero heap allocations and zero locks,
    /// then publishes an atomic SeqLock snapshot with a monotonic measurement timestamp.
    /// Safe to invoke inside the 10ms MixLoop.
    /// </summary>
    /// <param name="externalVadHint">
    /// Optional VAD hint from downstream ChannelDsp (pass null for Raw pre-DSP stage so speech detection
    /// relies purely on raw SNR above the adaptive noise floor without AGC bias).
    /// </param>
    public void AnalyzeFrame(
        ReadOnlySpan<float> frame,
        bool isConnected,
        bool isFaulted,
        bool isMuted,
        bool? externalVadHint,
        bool hasRecentJitter,
        long bufferDiscontinuityEvents,
        float echoResidualRatio)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        long nextSeq = ++_frameSeq;

        if (!isConnected)
        {
            _vadProb = 0.0f;
            _hasSmoothedSpeech = false;
            _smoothedSpeechScore = 0.0f;
            PublishState(new SnapshotState
            {
                FrameSequence = nextSeq,
                RmsDb = -90.0f,
                PeakDb = -90.0f,
                NoiseFloorDb = _noiseFloorDb,
                EstimatedSnrDb = 0.0f,
                VadProbability = 0.0f,
                ClippingRatio = 0.0f,
                EchoResidualRatio = -1.0f,
                BufferDiscontinuityEvents = bufferDiscontinuityEvents,
                IsMuted = isMuted,
                HasValidSpeech = false,
                HealthStatus = isFaulted ? DeviceHealthStatus.Faulted : DeviceHealthStatus.Disconnected,
                SignalHealthScore = 0.0f,
                SpeechQualityScoreValue = 0.0f,
                HasSpeechQualityScore = false,
                MeasuredTimestampTicks = nowTicks
            });
            return;
        }

        if (isMuted || frame.Length == 0)
        {
            // A muted connected device is NOT faulted; its link/signal health remains healthy (unless jittering),
            // while SpeechQualityScore is N/A (null) because there is no valid speech.
            _vadProb *= 0.7f;
            _hasSmoothedSpeech = false;
            _smoothedSpeechScore = 0.0f;
            DeviceHealthStatus muteHealth = hasRecentJitter ? DeviceHealthStatus.Degraded : DeviceHealthStatus.Healthy;
            float muteSignalHealth = hasRecentJitter ? 75.0f : 100.0f;

            PublishState(new SnapshotState
            {
                FrameSequence = nextSeq,
                RmsDb = -90.0f,
                PeakDb = -90.0f,
                NoiseFloorDb = _noiseFloorDb,
                EstimatedSnrDb = 0.0f,
                VadProbability = _vadProb,
                ClippingRatio = 0.0f,
                EchoResidualRatio = -1.0f,
                BufferDiscontinuityEvents = bufferDiscontinuityEvents,
                IsMuted = isMuted,
                HasValidSpeech = false,
                HealthStatus = muteHealth,
                SignalHealthScore = muteSignalHealth,
                SpeechQualityScoreValue = 0.0f,
                HasSpeechQualityScore = false,
                MeasuredTimestampTicks = nowTicks
            });
            return;
        }

        float sumSq = 0.0f;
        float peak = 0.0f;
        int clipSamples = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            float s = frame[i];
            float abs = MathF.Abs(s);
            sumSq += s * s;
            if (abs > peak) peak = abs;
            if (abs >= ClipThreshold) clipSamples++;
        }

        float rms = MathF.Sqrt(sumSq / frame.Length);
        float rmsDb = Math.Clamp(ChannelDsp.LinearToDb(rms), -90.0f, 0.0f);
        float peakDb = Math.Clamp(ChannelDsp.LinearToDb(peak), -90.0f, 0.0f);
        float clipRatio = (float)clipSamples / frame.Length;

        // Adaptive noise-floor tracker:
        // - Drops rapidly when room becomes quieter
        // - Rises slowly when stationary ambient noise increases without speech
        bool probableSpeechForFloor = externalVadHint ?? ((rmsDb - _noiseFloorDb) > 9.0f && rmsDb > -48.0f);
        if (rmsDb < _noiseFloorDb)
        {
            _noiseFloorDb += (rmsDb - _noiseFloorDb) * 0.15f;
        }
        else if (!probableSpeechForFloor && rmsDb < -20.0f)
        {
            _noiseFloorDb += (rmsDb - _noiseFloorDb) * 0.02f;
        }
        _noiseFloorDb = Math.Clamp(_noiseFloorDb, -85.0f, -20.0f);

        float estSnrDb = Math.Clamp(rmsDb - _noiseFloorDb, 0.0f, 60.0f);

        // Smoothed VAD probability
        float snrFactor = Math.Clamp((estSnrDb - 3.0f) / 14.0f, 0.0f, 1.0f);
        float targetVad;
        if (externalVadHint.HasValue)
        {
            targetVad = externalVadHint.Value ? Math.Max(0.65f, snrFactor) : snrFactor * 0.35f;
        }
        else
        {
            targetVad = rmsDb > MinValidSpeechRmsDb ? snrFactor : 0.0f;
        }
        float vadAlpha = targetVad > _vadProb ? 0.35f : 0.12f;
        _vadProb = Math.Clamp(_vadProb + (targetVad - _vadProb) * vadAlpha, 0.0f, 1.0f);

        // 1) SignalHealthScore (0..100): electrical & link integrity, independent of whether anyone is speaking
        bool severeClip = clipRatio > 0.02f;
        DeviceHealthStatus healthStatus = (hasRecentJitter || severeClip) ? DeviceHealthStatus.Degraded : DeviceHealthStatus.Healthy;
        float signalHealth = 100.0f;
        signalHealth -= Math.Min(60.0f, clipRatio * 600.0f);
        if (hasRecentJitter) signalHealth -= 25.0f;
        signalHealth = Math.Clamp(signalHealth, 0.0f, 100.0f);

        // 2) Valid speech gate: silence or stationary ambient noise MUST NOT receive a fake speech score
        bool vadActive = externalVadHint.HasValue
            ? (externalVadHint.Value || _vadProb >= MinValidSpeechVadProb)
            : (_vadProb >= MinValidSpeechVadProb);
        bool hasValidSpeech = vadActive && rmsDb > MinValidSpeechRmsDb && estSnrDb >= MinValidSpeechSnrDb;

        float speechScoreOut = 0.0f;
        bool hasSpeechScore = false;
        if (hasValidSpeech)
        {
            // Deterministic speech quality score (0..100):
            // - Estimated SNR clarity: 0..45 pts (0..25 dB -> 0..45)
            float snrScore = Math.Clamp(estSnrDb / 25.0f, 0.0f, 1.0f) * 45.0f;

            // - Speech level optimality: 0..25 pts (sweet spot -28..-10 dBFS; quiet speech gets proportionally less)
            float levelScore;
            if (rmsDb >= -28.0f && rmsDb <= -10.0f)
                levelScore = 25.0f;
            else if (rmsDb < -28.0f)
                levelScore = Math.Clamp((rmsDb + 60.0f) / 32.0f, 0.0f, 1.0f) * 25.0f;
            else
                levelScore = Math.Clamp(1.0f - (rmsDb + 10.0f) / 10.0f, 0.2f, 1.0f) * 25.0f;

            // - Cleanliness & stability: 0..30 pts minus clipping / jitter / echo penalties
            float cleanlinessScore = 30.0f;
            cleanlinessScore -= Math.Min(30.0f, clipRatio * 600.0f);
            if (hasRecentJitter) cleanlinessScore -= 15.0f;
            if (echoResidualRatio > 0.0f) cleanlinessScore -= Math.Clamp(echoResidualRatio, 0.0f, 1.0f) * 15.0f;
            cleanlinessScore = Math.Max(0.0f, cleanlinessScore);

            float rawSpeechScore = Math.Clamp(snrScore + levelScore + cleanlinessScore, 0.0f, 100.0f);
            if (!_hasSmoothedSpeech)
            {
                _smoothedSpeechScore = rawSpeechScore;
                _hasSmoothedSpeech = true;
            }
            else
            {
                float scoreAlpha = rawSpeechScore > _smoothedSpeechScore ? 0.25f : 0.15f;
                _smoothedSpeechScore = Math.Clamp(_smoothedSpeechScore + (rawSpeechScore - _smoothedSpeechScore) * scoreAlpha, 0.0f, 100.0f);
            }
            speechScoreOut = _smoothedSpeechScore;
            hasSpeechScore = true;
        }
        else
        {
            _hasSmoothedSpeech = false;
            _smoothedSpeechScore = 0.0f;
        }

        PublishState(new SnapshotState
        {
            FrameSequence = nextSeq,
            RmsDb = rmsDb,
            PeakDb = peakDb,
            NoiseFloorDb = _noiseFloorDb,
            EstimatedSnrDb = estSnrDb,
            VadProbability = _vadProb,
            ClippingRatio = clipRatio,
            EchoResidualRatio = echoResidualRatio,
            BufferDiscontinuityEvents = bufferDiscontinuityEvents,
            IsMuted = false,
            HasValidSpeech = hasValidSpeech,
            HealthStatus = healthStatus,
            SignalHealthScore = signalHealth,
            SpeechQualityScoreValue = speechScoreOut,
            HasSpeechQualityScore = hasSpeechScore,
            MeasuredTimestampTicks = nowTicks
        });
    }

    /// <summary>
    /// Lock-free atomic snapshot read guaranteed to reflect a single consistent analysis frame.
    /// MeasuredAtUtc is derived from the monotonic timestamp captured during AnalyzeFrame (not UI query time).
    /// </summary>
    public MicQualityMetrics CreateSnapshot(string channelId, string stage = "Processed")
    {
        SnapshotState s = ReadConsistentState();
        return Materialize(channelId, stage, s);
    }

    internal static MicQualityMetrics Materialize(string channelId, string stage, in SnapshotState s)
    {
        return new MicQualityMetrics(
            channelId,
            stage,
            s.FrameSequence,
            s.RmsDb,
            s.PeakDb,
            s.VadProbability,
            s.EstimatedSnrDb,
            s.NoiseFloorDb,
            s.IsMuted,
            s.HasValidSpeech,
            s.ClippingRatio,
            s.EchoResidualRatio,
            s.BufferDiscontinuityEvents,
            s.HealthStatus,
            s.SignalHealthScore,
            s.HasSpeechQualityScore ? s.SpeechQualityScoreValue : null,
            s.MeasuredTimestampTicks,
            MonotonicClock.ToUtc(s.MeasuredTimestampTicks)
        );
    }
}

/// <summary>
/// Single-writer, lock-free multi-reader SeqLock buffer that publishes a matched (Raw, Processed)
/// microphone quality snapshot pair atomically under one version sequence.
/// Guarantees readers never observe cross-frame mismatches during the AEC/DSP window between
/// Raw and Processed analysis, and never drop channels during UI telemetry polling.
/// </summary>
public sealed class PairedMicQualityBuffer
{
    private struct PairState
    {
        public MicQualityAnalyzer.SnapshotState Raw;
        public MicQualityAnalyzer.SnapshotState Processed;
    }

    private long _seq;
    private PairState _published;

    public PairedMicQualityBuffer()
    {
        _published = new PairState
        {
            Raw = MicQualityAnalyzer.CreateDefaultState(),
            Processed = MicQualityAnalyzer.CreateDefaultState()
        };
    }

    /// <summary>
    /// Atomically publishes the latest writer-side Raw and Processed snapshots together.
    /// Must be called on the same single writer thread (MixLoop) immediately after both analyzers
    /// have processed the current 10ms frame.
    /// </summary>
    public void PublishFromWriter(MicQualityAnalyzer rawAnalyzer, MicQualityAnalyzer processedAnalyzer)
    {
        PairState next = new()
        {
            Raw = rawAnalyzer.WriterLastPublishedState,
            Processed = processedAnalyzer.WriterLastPublishedState
        };

        long current = Volatile.Read(ref _seq);
        Volatile.Write(ref _seq, current + 1); // odd => write in progress
        Thread.MemoryBarrier();
        _published = next;
        Thread.MemoryBarrier();
        Volatile.Write(ref _seq, current + 2); // even => write committed
    }

    /// <summary>
    /// Reads an atomic, same-frame (Raw, Processed) snapshot pair.
    /// Returns true only when a validated pair with FrameSequence &gt; 0 and matching Raw/Processed
    /// frame sequences was read. Otherwise returns false and outputs known-consistent unavailable
    /// baselines (FrameSequence == 0, Disconnected, SignalHealthScore == 0, SpeechQualityScore == null).
    /// </summary>
    public bool TryReadPair(string channelId, out MicQualityMetrics rawQuality, out MicQualityMetrics processedQuality)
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
            PairState copy = _published;
            Thread.MemoryBarrier();
            long v2 = Volatile.Read(ref _seq);
            if (v1 == v2)
            {
                rawQuality = MicQualityAnalyzer.Materialize(channelId, "Raw", copy.Raw);
                processedQuality = MicQualityAnalyzer.Materialize(channelId, "Processed", copy.Processed);
                return copy.Raw.FrameSequence > 0 && copy.Raw.FrameSequence == copy.Processed.FrameSequence;
            }
        }

        var unavailable = MicQualityAnalyzer.CreateDefaultState();
        rawQuality = MicQualityAnalyzer.Materialize(channelId, "Raw", unavailable);
        processedQuality = MicQualityAnalyzer.Materialize(channelId, "Processed", unavailable);
        return false;
    }
}
