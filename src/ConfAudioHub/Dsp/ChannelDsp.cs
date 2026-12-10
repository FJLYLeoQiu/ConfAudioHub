namespace ConfAudioHub.Dsp;

/// <summary>
/// Per-channel real-time voice DSP chain:
/// 80Hz High-Pass Filter -> Input Gain -> Noise Gate (with hysteresis) -> Gentle AGC -> Soft Limiter.
/// </summary>
public sealed class ChannelDsp
{
    private readonly float _sampleRate;

    // 1st-order high-pass filter state (~80 Hz)
    private float _hpPrevIn;
    private float _hpPrevOut;
    private readonly float _hpAlpha;

    // Noise gate envelope
    private float _gateGain = 0.0f;
    private int _holdCounter;

    // AGC envelope
    private float _agcGain = 1.0f;

    public float LastRmsDb { get; private set; } = -90.0f;
    public bool VoiceActive { get; private set; }

    public ChannelDsp(int sampleRate = 48000)
    {
        _sampleRate = sampleRate;
        float rc = 1.0f / (2.0f * MathF.PI * 80.0f);
        float dt = 1.0f / sampleRate;
        _hpAlpha = rc / (rc + dt);
    }

    public static float DbToLinear(float db) => MathF.Pow(10.0f, db / 20.0f);

    public static float LinearToDb(float lin) =>
        lin <= 1e-6f ? -120.0f : 20.0f * MathF.Log10(lin);

    public void ResetMeter()
    {
        LastRmsDb = -90.0f;
        VoiceActive = false;
        _holdCounter = 0;
        _gateGain = 0.0f;
    }

    public void ProcessInPlace(
        Span<float> frame,
        float inputGainDb,
        float gateThresholdDb,
        bool enableHighPass,
        bool enableAgc)
    {
        float inputGain = DbToLinear(inputGainDb);
        float sumSq = 0.0f;

        for (int i = 0; i < frame.Length; i++)
        {
            float x = frame[i];
            if (!float.IsFinite(x))
                x = 0.0f;
            if (enableHighPass)
            {
                float y = _hpAlpha * (_hpPrevOut + x - _hpPrevIn);
                _hpPrevIn = x;
                _hpPrevOut = y;
                x = y;
            }

            x *= inputGain;
            frame[i] = x;
            sumSq += x * x;
        }

        float rms = MathF.Sqrt(sumSq / Math.Max(1, frame.Length));
        float rmsDb = LinearToDb(rms);
        LastRmsDb = Math.Clamp(rmsDb, -90.0f, 0.0f);

        // Noise gate with 4dB hysteresis + 180ms hold time (18 frames @ 10ms)
        float openThresh = gateThresholdDb;
        float closeThresh = gateThresholdDb - 4.0f;

        if (rmsDb >= openThresh)
        {
            VoiceActive = true;
            _holdCounter = 18;
        }
        else if (rmsDb < closeThresh)
        {
            if (_holdCounter > 0)
                _holdCounter--;
            else
                VoiceActive = false;
        }

        float targetGate = VoiceActive ? 1.0f : 0.06f; // -24dB attenuation floor (natural room tone)
        float gateCoeff = targetGate > _gateGain ? 0.35f : 0.08f;

        // Gentle AGC targeting -18 dBFS during active speech
        if (enableAgc && VoiceActive && rms > 1e-4f)
        {
            float desiredLinear = DbToLinear(-18.0f);
            float targetAgc = Math.Clamp(desiredLinear / rms, 0.35f, 3.5f);
            float agcCoeff = targetAgc < _agcGain ? 0.08f : 0.02f;
            _agcGain += (targetAgc - _agcGain) * agcCoeff;
        }
        else if (!enableAgc)
        {
            _agcGain = 1.0f;
        }

        for (int i = 0; i < frame.Length; i++)
        {
            _gateGain += (targetGate - _gateGain) * (gateCoeff / frame.Length);
            float s = frame[i] * _gateGain * _agcGain;
            // Soft tanh limiter to prevent digital clipping
            frame[i] = MathF.Tanh(s);
        }
    }
}
