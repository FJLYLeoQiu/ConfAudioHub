using ConfAudioHub.Models;

namespace ConfAudioHub.Dsp;

/// <summary>
/// Zero-GC per-channel real-time microphone quality analyzer.
/// Computes transparent, physically grounded metrics from live 48kHz/10ms frames:
/// - RMS &amp; Peak level (dBFS)
/// - Adaptive noise-floor tracking &amp; Estimated SNR (dB)
/// - Smoothed VAD probability (0..1)
/// - Clipping sample ratio (|x| &gt;= 0.99)
/// - Echo residual ratio (from AEC when active, -1 when inactive)
/// - Composite QualityScore (0..100) with explicit deterministic weighting
/// </summary>
public sealed class MicQualityAnalyzer
{
    private const float ClipThreshold = 0.99f;

    private float _noiseFloorDb = -62.0f;
    private float _vadProb = 0.0f;
    private float _smoothedScore = 0.0f;

    public float LastRmsDb { get; private set; } = -90.0f;
    public float LastPeakDb { get; private set; } = -90.0f;
    public float LastNoiseFloorDb => _noiseFloorDb;
    public float LastEstimatedSnrDb { get; private set; } = 0.0f;
    public float LastVadProbability => _vadProb;
    public float LastClippingRatio { get; private set; } = 0.0f;
    public float LastEchoResidualRatio { get; private set; } = -1.0f;
    public float LastQualityScore => _smoothedScore;
    public DeviceHealthStatus LastHealthStatus { get; private set; } = DeviceHealthStatus.Healthy;
    public long LastDroppedFrames { get; private set; }

    public void Reset()
    {
        _noiseFloorDb = -62.0f;
        _vadProb = 0.0f;
        _smoothedScore = 0.0f;
        LastRmsDb = -90.0f;
        LastPeakDb = -90.0f;
        LastEstimatedSnrDb = 0.0f;
        LastClippingRatio = 0.0f;
        LastEchoResidualRatio = -1.0f;
        LastHealthStatus = DeviceHealthStatus.Healthy;
        LastDroppedFrames = 0;
    }

    /// <summary>
    /// Updates all quality metrics in-place with zero heap allocations.
    /// Safe to invoke inside the 10ms MixLoop.
    /// </summary>
    public void AnalyzeFrame(
        ReadOnlySpan<float> frame,
        bool isConnected,
        bool isFaulted,
        bool isMuted,
        bool dspVoiceActive,
        bool hasRecentJitter,
        long droppedFrames,
        float echoResidualRatio)
    {
        LastDroppedFrames = droppedFrames;
        LastEchoResidualRatio = echoResidualRatio;

        if (!isConnected)
        {
            LastHealthStatus = isFaulted ? DeviceHealthStatus.Faulted : DeviceHealthStatus.Disconnected;
            LastRmsDb = -90.0f;
            LastPeakDb = -90.0f;
            LastEstimatedSnrDb = 0.0f;
            LastClippingRatio = 0.0f;
            _vadProb = 0.0f;
            _smoothedScore = 0.0f;
            return;
        }

        if (isMuted || frame.Length == 0)
        {
            LastHealthStatus = hasRecentJitter ? DeviceHealthStatus.Degraded : DeviceHealthStatus.Healthy;
            LastRmsDb = -90.0f;
            LastPeakDb = -90.0f;
            LastEstimatedSnrDb = 0.0f;
            LastClippingRatio = 0.0f;
            _vadProb *= 0.7f;
            _smoothedScore = 0.0f;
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

        LastRmsDb = rmsDb;
        LastPeakDb = peakDb;
        LastClippingRatio = clipRatio;

        // Adaptive noise-floor tracker:
        // - Drops rapidly when room becomes quieter
        // - Rises very slowly only during non-speech so HVAC drift is tracked without tracking speech
        if (rmsDb < _noiseFloorDb)
        {
            _noiseFloorDb += (rmsDb - _noiseFloorDb) * 0.15f;
        }
        else if (!dspVoiceActive && rmsDb < -28.0f)
        {
            _noiseFloorDb += (rmsDb - _noiseFloorDb) * 0.005f;
        }
        _noiseFloorDb = Math.Clamp(_noiseFloorDb, -85.0f, -25.0f);

        float estSnrDb = Math.Clamp(rmsDb - _noiseFloorDb, 0.0f, 60.0f);
        LastEstimatedSnrDb = estSnrDb;

        // Smooth VAD probability combining DSP gate state + SNR margin above noise floor
        float snrFactor = Math.Clamp((estSnrDb - 3.0f) / 14.0f, 0.0f, 1.0f);
        float targetVad = dspVoiceActive ? Math.Max(0.65f, snrFactor) : snrFactor * 0.35f;
        float vadAlpha = targetVad > _vadProb ? 0.35f : 0.12f;
        _vadProb = Math.Clamp(_vadProb + (targetVad - _vadProb) * vadAlpha, 0.0f, 1.0f);

        // Health classification
        bool severeClip = clipRatio > 0.02f;
        LastHealthStatus = (hasRecentJitter || severeClip) ? DeviceHealthStatus.Degraded : DeviceHealthStatus.Healthy;

        // Deterministic composite score (0..100):
        // 1) Estimated SNR clarity: 0..45 pts (0..25 dB -> 0..45)
        float snrScore = Math.Clamp(estSnrDb / 25.0f, 0.0f, 1.0f) * 45.0f;

        // 2) Speech level optimality: 0..25 pts (sweet spot -32..-10 dBFS)
        float levelScore;
        if (rmsDb >= -32.0f && rmsDb <= -10.0f)
            levelScore = 25.0f;
        else if (rmsDb < -32.0f)
            levelScore = Math.Clamp((rmsDb + 65.0f) / 33.0f, 0.0f, 1.0f) * 25.0f;
        else
            levelScore = Math.Clamp(1.0f - (rmsDb + 10.0f) / 10.0f, 0.2f, 1.0f) * 25.0f;

        // 3) Stability & signal cleanliness: 0..30 pts minus clipping / jitter / echo penalties
        float stabilityScore = 30.0f;
        stabilityScore -= Math.Min(30.0f, clipRatio * 600.0f);
        if (hasRecentJitter) stabilityScore -= 15.0f;
        if (echoResidualRatio > 0.0f) stabilityScore -= Math.Clamp(echoResidualRatio, 0.0f, 1.0f) * 15.0f;
        stabilityScore = Math.Max(0.0f, stabilityScore);

        float rawScore = Math.Clamp(snrScore + levelScore + stabilityScore, 0.0f, 100.0f);
        float scoreAlpha = rawScore > _smoothedScore ? 0.25f : 0.10f;
        _smoothedScore = Math.Clamp(_smoothedScore + (rawScore - _smoothedScore) * scoreAlpha, 0.0f, 100.0f);
    }

    public MicQualityMetrics CreateSnapshot(string channelId, bool isMuted) =>
        new(
            channelId,
            LastRmsDb,
            LastPeakDb,
            LastVadProbability,
            LastEstimatedSnrDb,
            LastNoiseFloorDb,
            isMuted,
            LastClippingRatio,
            LastEchoResidualRatio,
            LastDroppedFrames,
            LastHealthStatus,
            LastQualityScore,
            DateTime.UtcNow
        );
}
