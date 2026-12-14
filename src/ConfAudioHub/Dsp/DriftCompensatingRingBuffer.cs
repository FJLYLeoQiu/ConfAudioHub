using System.Diagnostics;

namespace ConfAudioHub.Dsp;

/// <summary>
/// Thread-safe mono float32 ring buffer with PI-controlled fractional resampling (ASRC)
/// and real-time health counters (underruns, overflows, estimated latency, monotonic arrival timestamps,
/// and sustained jitter detection).
/// Note: Uses a short internal lock (_sync) between WASAPI capture callbacks and MixLoop reads.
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
    private long _startedTimestampTicks = Stopwatch.GetTimestamp();
    private long _jitterWindowStartTicks;
    private long _lastJitterTicks;
    private int _jitterEventsInWindow;

    // Monotonic host-arrival counters for long-term rate estimation (NOT hardware capture timestamps)
    private long _firstWriteTimestampTicks;
    private long _lastWriteTimestampTicks;
    private long _firstWriteSampleCount;
    private long _totalSamplesWritten;
    // Versioned host-arrival observation; writers update it under _sync.
    private long _arrivalObservationSeq;

    public int SampleRate => _sampleRate;
    public double CurrentResampleRatio { get; private set; } = 1.0;
    public double FillRatio => (double)_count / _capacity;
    public double EstimatedLatencyMs => (_count * 1000.0) / _sampleRate;
    public double TargetLatencyMs => (_targetFillSamples * 1000.0) / _sampleRate;
    public long FirstWriteTimestampTicks => Interlocked.Read(ref _firstWriteTimestampTicks);
    public long LastWriteTimestampTicks => Interlocked.Read(ref _lastWriteTimestampTicks);
    public long TotalSamplesWritten => Interlocked.Read(ref _totalSamplesWritten);
    public long SamplesSinceFirstWrite => Math.Max(0, Interlocked.Read(ref _totalSamplesWritten) - Interlocked.Read(ref _firstWriteSampleCount));
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);
    public long OverflowCount => Interlocked.Read(ref _overflowCount);
    public long BufferDiscontinuityEvents => UnderrunCount + OverflowCount;

    public bool HasRecentJitter
    {
        get
        {
            long last = Interlocked.Read(ref _lastJitterTicks);
            if (last <= 0 || Volatile.Read(ref _jitterEventsInWindow) < SustainedJitterThreshold)
                return false;
            double elapsedSec = (Stopwatch.GetTimestamp() - last) / (double)Stopwatch.Frequency;
            return elapsedSec < JitterWindowSeconds;
        }
    }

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
            _startedTimestampTicks = Stopwatch.GetTimestamp();
            _jitterWindowStartTicks = 0;
            Interlocked.Exchange(ref _lastJitterTicks, 0);
            Volatile.Write(ref _jitterEventsInWindow, 0);
            Interlocked.Increment(ref _arrivalObservationSeq); // odd: observation update in progress
            Interlocked.Exchange(ref _firstWriteTimestampTicks, 0);
            Interlocked.Exchange(ref _lastWriteTimestampTicks, 0);
            Interlocked.Exchange(ref _firstWriteSampleCount, 0);
            Interlocked.Exchange(ref _totalSamplesWritten, 0);
            Interlocked.Increment(ref _arrivalObservationSeq); // even: observation committed
        }
    }

    private void RecordJitterEvent()
    {
        long now = Stopwatch.GetTimestamp();
        double invFreq = 1.0 / Stopwatch.Frequency;
        if ((now - _startedTimestampTicks) * invFreq < WarmupGraceSeconds)
            return;

        if (_jitterWindowStartTicks == 0 || (now - _jitterWindowStartTicks) * invFreq >= JitterWindowSeconds)
        {
            _jitterWindowStartTicks = now;
            Volatile.Write(ref _jitterEventsInWindow, 1);
        }
        else
        {
            Volatile.Write(ref _jitterEventsInWindow, Volatile.Read(ref _jitterEventsInWindow) + 1);
        }
        Interlocked.Exchange(ref _lastJitterTicks, now);
    }

    /// <summary>
    /// Reads a consistent host-arrival observation. False means a writer/clear overlapped
    /// every bounded attempt; callers must treat the rate estimate as temporarily unavailable.
    /// </summary>
    public bool TryGetArrivalRateSnapshot(out long firstTimestampTicks, out long lastTimestampTicks, out long samplesSinceFirstWrite)
    {
        for (int attempt = 0; attempt < 16; attempt++)
        {
            long v1 = Volatile.Read(ref _arrivalObservationSeq);
            if ((v1 & 1) != 0)
            {
                Thread.SpinWait(10);
                continue;
            }

            long first = Interlocked.Read(ref _firstWriteTimestampTicks);
            long last = Interlocked.Read(ref _lastWriteTimestampTicks);
            long firstCount = Interlocked.Read(ref _firstWriteSampleCount);
            long total = Interlocked.Read(ref _totalSamplesWritten);

            long v2 = Volatile.Read(ref _arrivalObservationSeq);
            if (v1 == v2)
            {
                firstTimestampTicks = first;
                lastTimestampTicks = last;
                samplesSinceFirstWrite = Math.Max(0, total - firstCount);
                return true;
            }
        }

        firstTimestampTicks = 0;
        lastTimestampTicks = 0;
        samplesSinceFirstWrite = 0;
        return false;
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return;

        long nowTicks = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            // Keep first/last timestamps and sample counters in one versioned observation.
            // The lock serializes writers; readers use the version to reject mixed generations.
            Interlocked.Increment(ref _arrivalObservationSeq); // odd
            if (Interlocked.CompareExchange(ref _firstWriteTimestampTicks, nowTicks, 0) == 0)
                Interlocked.Exchange(ref _firstWriteSampleCount, samples.Length);
            Interlocked.Exchange(ref _lastWriteTimestampTicks, nowTicks);
            Interlocked.Add(ref _totalSamplesWritten, samples.Length);
            Interlocked.Increment(ref _arrivalObservationSeq); // even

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
