namespace ConfAudioHub.Dsp;

/// <summary>
/// Thread-safe mono float32 ring buffer with PI-controlled fractional resampling (ASRC)
/// and real-time health counters (underruns, overflows, estimated latency, and sustained jitter detection).
/// v0.6.0: ignores initial 500ms WASAPI warmup and requires >= 3 jitter events in 5s to avoid false
/// Bluetooth HFP burst alarms.
/// </summary>
public sealed class DriftCompensatingRingBuffer
{
    private const double WarmupGraceSeconds = 0.5;
    private const double JitterWindowSeconds = 5.0;
    private const int SustainedJitterThreshold = 3;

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
    private readonly int _sampleRate;

    private long _underrunCount;
    private long _overflowCount;
    private DateTime _startedUtc = DateTime.UtcNow;
    private DateTime _jitterWindowStartUtc = DateTime.MinValue;
    private DateTime _lastJitterUtc = DateTime.MinValue;
    private int _jitterEventsInWindow;

    private long _lastWriteUtcTicks;

    public double CurrentResampleRatio { get; private set; } = 1.0;
    public double FillRatio => (double)_count / _capacity;
    public double EstimatedLatencyMs => (_count * 1000.0) / _sampleRate;
    public double TargetLatencyMs => (_targetFillSamples * 1000.0) / _sampleRate;
    public DateTime LastWriteUtc => new(Interlocked.Read(ref _lastWriteUtcTicks), DateTimeKind.Utc);
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);
    public long OverflowCount => Interlocked.Read(ref _overflowCount);
    public bool HasRecentJitter =>
        _jitterEventsInWindow >= SustainedJitterThreshold &&
        (DateTime.UtcNow - _lastJitterUtc).TotalSeconds < JitterWindowSeconds;

    public DriftCompensatingRingBuffer(int capacityPow2 = 16384, int targetFillSamples = 1920, int sampleRate = 48000)
    {
        if ((capacityPow2 & (capacityPow2 - 1)) != 0)
            throw new ArgumentException("Capacity must be a power of 2.", nameof(capacityPow2));

        _capacity = capacityPow2;
        _mask = capacityPow2 - 1;
        _buffer = new float[capacityPow2];
        _targetFillSamples = Math.Clamp(targetFillSamples, 480, capacityPow2 / 2);
        _sampleRate = sampleRate;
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
            _startedUtc = DateTime.UtcNow;
            _jitterWindowStartUtc = DateTime.MinValue;
            _lastJitterUtc = DateTime.MinValue;
            _jitterEventsInWindow = 0;
        }
    }

    private void RecordJitterEvent()
    {
        var now = DateTime.UtcNow;
        if ((now - _startedUtc).TotalSeconds < WarmupGraceSeconds)
            return;

        if ((now - _jitterWindowStartUtc).TotalSeconds >= JitterWindowSeconds)
        {
            _jitterWindowStartUtc = now;
            _jitterEventsInWindow = 1;
        }
        else
        {
            _jitterEventsInWindow++;
        }
        _lastJitterUtc = now;
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        Interlocked.Exchange(ref _lastWriteUtcTicks, DateTime.UtcNow.Ticks);
        lock (_sync)
        {
            bool overflowed = false;
            for (int i = 0; i < samples.Length; i++)
            {
                if (_count >= _capacity - 1)
                {
                    _readPos = (_readPos + 1) & _mask;
                    _count--;
                    overflowed = true;
                }

                _buffer[_writePos] = samples[i];
                _writePos = (_writePos + 1) & _mask;
                _count++;
            }

            if (overflowed)
            {
                Interlocked.Increment(ref _overflowCount);
                RecordJitterEvent();
            }
        }
    }

    public void ReadResampled(Span<float> dest)
    {
        lock (_sync)
        {
            if (_count < 8)
            {
                dest.Clear();
                if (_writePos != 0 || _readPos != 0)
                {
                    Interlocked.Increment(ref _underrunCount);
                    RecordJitterEvent();
                }
                return;
            }

            double error = _count - _targetFillSamples;
            _integralError = Math.Clamp(_integralError + error * 1e-6, -0.004, 0.004);
            double ratio = 1.0 + Math.Clamp(error * 1.5e-5 + _integralError, -0.008, 0.008);
            CurrentResampleRatio = ratio;

            bool underran = false;
            for (int i = 0; i < dest.Length; i++)
            {
                if (_count < 2)
                {
                    dest[i] = _lastSample * 0.95f;
                    _lastSample = dest[i];
                    underran = true;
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

            if (underran)
            {
                Interlocked.Increment(ref _underrunCount);
                RecordJitterEvent();
            }
        }
    }
}
