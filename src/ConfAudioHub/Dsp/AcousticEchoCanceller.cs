using System.Numerics;

namespace ConfAudioHub.Dsp;

/// <summary>
/// SIMD-accelerated pure-managed NLMS (Normalized Least Mean Squares) Acoustic Echo Canceller
/// with Geigel-style Double-Talk Detection (DTD) and calibrated far-end delay alignment.
/// Uses a contiguous linear sliding reference buffer and System.Numerics.Vector&lt;float&gt; (SSE/AVX2)
/// for branchless dot products and weight updates, plus O(1) incremental norm updates,
/// keeping 4-channel 1920-tap (40ms @ 48kHz) processing well within the 10ms real-time frame budget.
/// </summary>
public sealed class AcousticEchoCanceller
{
    private const int MaxDelaySamples = 7200; // up to 150ms @ 48kHz
    private const int MaxBlockSamples = 960;

    private readonly int _taps;
    private readonly float[] _weights;     // chronological order: _weights[_taps - 1] aligns with newest ref sample
    private readonly float[] _refLinear;   // contiguous buffer: [_taps - 1 history samples | current block]
    private readonly float[] _delayRing;
    private int _delayWritePos;
    private volatile int _delaySamples;

    public AcousticEchoCanceller(int filterLengthSamples = 1920) // 40ms active window @ 48kHz
    {
        // Round taps up to Vector<float>.Count multiple for full SIMD utilization
        int vecSize = Vector<float>.Count;
        int requested = Math.Max(240, filterLengthSamples);
        _taps = ((requested + vecSize - 1) / vecSize) * vecSize;
        _weights = new float[_taps];
        _refLinear = new float[_taps + MaxBlockSamples];
        _delayRing = new float[MaxDelaySamples + _taps];
    }

    public int FilterLengthSamples => _taps;
    public float LastEchoResidualRatio { get; private set; } = -1.0f;
    public bool LastDoubleTalkDetected { get; private set; }

    public int DelayMs
    {
        get => _delaySamples / 48;
        set => _delaySamples = Math.Clamp(value, 0, 140) * 48;
    }

    public void Reset()
    {
        Array.Clear(_weights);
        Array.Clear(_refLinear);
        Array.Clear(_delayRing);
        _delayWritePos = 0;
        LastEchoResidualRatio = -1.0f;
        LastDoubleTalkDetected = false;
    }

    /// <summary>
    /// Subtracts estimated far-end echo (from Room PA or other speakerphones) out of the mic frame in-place,
    /// aligned by the calibrated acoustic round-trip delay.
    /// </summary>
    public void ProcessInPlace(Span<float> micFrame, ReadOnlySpan<float> farEndRefFrame)
    {
        int totalLen = Math.Min(micFrame.Length, farEndRefFrame.Length);
        if (totalLen == 0) return;

        // Process in chunks <= MaxBlockSamples so _refLinear never overflows even for arbitrary test lengths
        int offset = 0;
        while (offset < totalLen)
        {
            int len = Math.Min(MaxBlockSamples, totalLen - offset);
            ProcessBlock(micFrame.Slice(offset, len), farEndRefFrame.Slice(offset, len));
            offset += len;
        }
    }

    private void ProcessBlock(Span<float> micBlock, ReadOnlySpan<float> farBlock)
    {
        int len = micBlock.Length;
        int delay = _delaySamples;
        int ringLen = _delayRing.Length;
        int histPrefix = _taps - 1;

        float farEnergy = 0f;
        float micEnergy = 0f;

        // 1. Fill contiguous aligned reference tail right after the (_taps - 1) history samples
        for (int i = 0; i < len; i++)
        {
            _delayRing[_delayWritePos] = farBlock[i];
            int readIdx = _delayWritePos - delay;
            if (readIdx < 0) readIdx += ringLen;
            float alignedRef = delay > 0 ? _delayRing[readIdx] : farBlock[i];

            _refLinear[histPrefix + i] = alignedRef;
            farEnergy += alignedRef * alignedRef;
            micEnergy += micBlock[i] * micBlock[i];

            if (++_delayWritePos >= ringLen)
                _delayWritePos = 0;
        }

        if (farEnergy < 1e-6f)
        {
            LastEchoResidualRatio = -1.0f;
            LastDoubleTalkDetected = false;
            // Slide history window forward without running NLMS
            Array.Copy(_refLinear, len, _refLinear, 0, histPrefix);
            return;
        }

        bool doubleTalk = micEnergy > farEnergy * 1.8f && micEnergy > 1e-3f;
        LastDoubleTalkDetected = doubleTalk;
        const float mu = 0.18f;
        const float eps = 1e-4f;
        int vecSize = Vector<float>.Count;

        // Precompute initial sliding window energy for i = 0 (indices [0 .. _taps - 1])
        float normSq = eps + DotSimd(_refLinear, 0, _refLinear, 0, _taps, vecSize);
        float errEnergy = 0f;

        for (int i = 0; i < len; i++)
        {
            if (i > 0)
            {
                float leaving = _refLinear[i - 1];
                float entering = _refLinear[i + _taps - 1];
                normSq += entering * entering - leaving * leaving;
                if (normSq < eps) normSq = eps;
            }

            float echoEst = DotSimd(_weights, 0, _refLinear, i, _taps, vecSize);
            float err = micBlock[i] - echoEst;
            float clamped = Math.Clamp(err, -1.0f, 1.0f);
            micBlock[i] = clamped;
            errEnergy += clamped * clamped;

            if (!doubleTalk)
            {
                float step = (mu * err) / normSq;
                UpdateWeightsSimd(_weights, _refLinear, i, step, _taps, vecSize);
            }
        }

        LastEchoResidualRatio = (!doubleTalk && micEnergy > 1e-6f)
            ? Math.Clamp(errEnergy / micEnergy, 0.0f, 1.0f)
            : -1.0f;

        // Preserve last (_taps - 1) aligned reference samples for the next block
        Array.Copy(_refLinear, len, _refLinear, 0, histPrefix);
    }

    private static float DotSimd(float[] a, int aOffset, float[] b, int bOffset, int count, int vecSize)
    {
        var acc = Vector<float>.Zero;
        int k = 0;
        for (; k <= count - vecSize; k += vecSize)
        {
            var va = new Vector<float>(a, aOffset + k);
            var vb = new Vector<float>(b, bOffset + k);
            acc += va * vb;
        }

        float sum = Vector.Dot(acc, Vector<float>.One);
        for (; k < count; k++)
            sum += a[aOffset + k] * b[bOffset + k];
        return sum;
    }

    private static void UpdateWeightsSimd(float[] weights, float[] refBuf, int refOffset, float step, int count, int vecSize)
    {
        var vStep = new Vector<float>(step);
        var vMin = new Vector<float>(-2.0f);
        var vMax = new Vector<float>(2.0f);
        int k = 0;
        for (; k <= count - vecSize; k += vecSize)
        {
            var vw = new Vector<float>(weights, k);
            var vr = new Vector<float>(refBuf, refOffset + k);
            var updated = Vector.Min(vMax, Vector.Max(vMin, vw + vStep * vr));
            updated.CopyTo(weights, k);
        }

        for (; k < count; k++)
            weights[k] = Math.Clamp(weights[k] + step * refBuf[refOffset + k], -2.0f, 2.0f);
    }
}
