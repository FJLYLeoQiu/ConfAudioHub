namespace ConfAudioHub.Dsp;

/// <summary>
/// Lightweight pure-managed NLMS (Normalized Least Mean Squares) Acoustic Echo Canceller
/// with Geigel-style Double-Talk Detection (DTD) and calibrated far-end delay alignment.
/// Cancels Room PA -> tabletop speakerphone (Jabra) acoustic coupling without ducking local barge-in speech.
/// </summary>
public sealed class AcousticEchoCanceller
{
    private const int MaxDelaySamples = 7200; // up to 150ms @ 48kHz

    private readonly int _taps;
    private readonly float[] _weights;
    private readonly float[] _refHistory;
    private readonly float[] _delayRing;
    private int _histPos;
    private int _delayWritePos;
    private volatile int _delaySamples;

    public AcousticEchoCanceller(int filterLengthSamples = 1920) // 40ms active window @ 48kHz
    {
        _taps = Math.Max(240, filterLengthSamples);
        _weights = new float[_taps];
        _refHistory = new float[_taps];
        _delayRing = new float[MaxDelaySamples + _taps];
    }

    public int FilterLengthSamples => _taps;

    public int DelayMs
    {
        get => _delaySamples / 48;
        set => _delaySamples = Math.Clamp(value, 0, 140) * 48;
    }

    public void Reset()
    {
        Array.Clear(_weights);
        Array.Clear(_refHistory);
        Array.Clear(_delayRing);
        _histPos = 0;
        _delayWritePos = 0;
    }

    /// <summary>
    /// Subtracts estimated far-end echo (from Room PA) out of the mic frame in-place,
    /// aligned by the calibrated acoustic round-trip delay.
    /// </summary>
    public void ProcessInPlace(Span<float> micFrame, ReadOnlySpan<float> farEndRefFrame)
    {
        int len = Math.Min(micFrame.Length, farEndRefFrame.Length);
        if (len == 0) return;

        int delay = _delaySamples;
        int ringLen = _delayRing.Length;

        float farEnergy = 0f;
        float micEnergy = 0f;
        for (int i = 0; i < len; i++)
        {
            _delayRing[_delayWritePos] = farEndRefFrame[i];
            int readIdx = (_delayWritePos - delay + ringLen) % ringLen;
            float alignedRef = delay > 0 ? _delayRing[readIdx] : farEndRefFrame[i];

            farEnergy += alignedRef * alignedRef;
            micEnergy += micFrame[i] * micFrame[i];
            _delayWritePos = (_delayWritePos + 1) % ringLen;
        }

        if (farEnergy < 1e-6f)
        {
            for (int i = 0; i < len; i++)
            {
                int readIdx = (_delayWritePos - len + i - delay + ringLen * 2) % ringLen;
                _refHistory[_histPos] = delay > 0 ? _delayRing[readIdx] : farEndRefFrame[i];
                _histPos = (_histPos + 1) % _taps;
            }
            return;
        }

        bool doubleTalk = micEnergy > farEnergy * 1.8f && micEnergy > 1e-3f;
        const float mu = 0.18f;
        const float eps = 1e-4f;

        for (int i = 0; i < len; i++)
        {
            int readIdx = (_delayWritePos - len + i - delay + ringLen * 2) % ringLen;
            float rAligned = delay > 0 ? _delayRing[readIdx] : farEndRefFrame[i];
            _refHistory[_histPos] = rAligned;

            float echoEst = 0f;
            float normSq = eps;
            int idx = _histPos;
            for (int k = 0; k < _taps; k++)
            {
                float r = _refHistory[idx];
                echoEst += _weights[k] * r;
                normSq += r * r;
                idx--;
                if (idx < 0) idx = _taps - 1;
            }

            float err = micFrame[i] - echoEst;
            micFrame[i] = Math.Clamp(err, -1.0f, 1.0f);

            if (!doubleTalk)
            {
                float step = (mu * err) / normSq;
                idx = _histPos;
                for (int k = 0; k < _taps; k++)
                {
                    _weights[k] = Math.Clamp(_weights[k] + step * _refHistory[idx], -2.0f, 2.0f);
                    idx--;
                    if (idx < 0) idx = _taps - 1;
                }
            }

            _histPos = (_histPos + 1) % _taps;
        }
    }
}
