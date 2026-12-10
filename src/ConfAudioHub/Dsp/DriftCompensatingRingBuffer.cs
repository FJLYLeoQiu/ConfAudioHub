namespace ConfAudioHub.Dsp;

/// <summary>
/// Thread-safe mono float32 ring buffer with lightweight PI-controlled fractional resampling (ASRC)
/// to absorb clock drift across multiple Bluetooth headsets, USB dongles, and Line-In devices.
/// </summary>
public sealed class DriftCompensatingRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private readonly object _sync = new();

    private int _writePos;
    private int _readPos;
    private int _count;

    private double _fracPos;
    private float _lastSample;
    private double _integralError;
    private readonly int _targetFillSamples;
    private readonly int _capacity;

    public double CurrentResampleRatio { get; private set; } = 1.0;
    public double FillRatio => (double)_count / _capacity;

    /// <param name="capacityPow2">Must be a power of 2 (e.g. 16384 for ~340ms @ 48kHz).</param>
    /// <param name="targetFillSamples">Desired steady-state buffer depth (e.g. 1920 for 40ms @ 48kHz).</param>
    public DriftCompensatingRingBuffer(int capacityPow2 = 16384, int targetFillSamples = 1920)
    {
        if ((capacityPow2 & (capacityPow2 - 1)) != 0)
            throw new ArgumentException("Capacity must be a power of 2.", nameof(capacityPow2));

        _capacity = capacityPow2;
        _mask = capacityPow2 - 1;
        _buffer = new float[capacityPow2];
        _targetFillSamples = Math.Clamp(targetFillSamples, 480, capacityPow2 / 2);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _writePos = 0;
            _readPos = 0;
            _count = 0;
            _fracPos = 0;
            _lastSample = 0;
            _integralError = 0;
            CurrentResampleRatio = 1.0;
        }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        lock (_sync)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                if (_count >= _capacity - 1)
                {
                    // Drop oldest sample on severe overflow to keep latency bounded
                    _readPos = (_readPos + 1) & _mask;
                    _count--;
                }

                _buffer[_writePos] = samples[i];
                _writePos = (_writePos + 1) & _mask;
                _count++;
            }
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="dest"/>.Length samples at the master clock rate,
    /// gently adjusting fractional read step (+/- 0.8%) to keep buffer depth locked to target.
    /// </summary>
    public void ReadResampled(Span<float> dest)
    {
        lock (_sync)
        {
            if (_count < 8)
            {
                dest.Clear();
                return;
            }

            // PI controller on buffer fill error (in samples)
            double error = _count - _targetFillSamples;
            _integralError = Math.Clamp(_integralError + error * 1e-6, -0.004, 0.004);
            double ratio = 1.0 + Math.Clamp(error * 1.5e-5 + _integralError, -0.008, 0.008);
            CurrentResampleRatio = ratio;

            for (int i = 0; i < dest.Length; i++)
            {
                if (_count < 2)
                {
                    dest[i] = _lastSample * 0.95f;
                    _lastSample = dest[i];
                    continue;
                }

                float s0 = _buffer[_readPos];
                float s1 = _buffer[(_readPos + 1) & _mask];
                float frac = (float)_fracPos;
                float sample = s0 + (s1 - s0) * frac;
                dest[i] = sample;
                _lastSample = sample;

                _fracPos += ratio;
                int advance = (int)_fracPos;
                if (advance > 0)
                {
                    _fracPos -= advance;
                    int actualAdvance = Math.Min(advance, _count - 1);
                    _readPos = (_readPos + actualAdvance) & _mask;
                    _count -= actualAdvance;
                }
            }
        }
    }
}
