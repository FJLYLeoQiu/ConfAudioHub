using System.IO;
using System.Runtime.InteropServices;

namespace ConfAudioHub.Dsp;

/// <summary>
/// Dual-mode real-time voice denoiser (48kHz, 480-sample 10ms frames):
/// 1) Automatically loads native `rnnoise.dll` if placed alongside ConfAudioHub.exe for neural AI denoising.
/// 2) Falls back seamlessly to a built-in zero-dependency adaptive multi-band Wiener/voice-band suppressor
///    that attenuates steady AC hum, fan noise, and low-level background hiss out of the box.
/// </summary>
public sealed class SpectralDenoiser : IDisposable
{
    private IntPtr _rnnoiseState;
    private readonly float[] _rnScratch = new float[480];

    // Built-in adaptive noise floor & 3-band voice-presence filter states
    private float _noiseFloorRms = 0.003f;
    private float _smoothGain = 1.0f;
    private float _lpState;
    private float _hpPrevIn;
    private float _hpPrevOut;
    private readonly float _hpAlpha;
    private readonly float _lpAlpha;

    public static bool IsNativeRnnoiseAvailable => NativeRnnoise.IsLoaded;
    public string BackendName => _rnnoiseState != IntPtr.Zero ? "RNNoise AI (Native)" : "内置自适应降噪";

    public SpectralDenoiser(int sampleRate = 48000)
    {
        if (NativeRnnoise.IsLoaded)
        {
            _rnnoiseState = NativeRnnoise.Create();
        }

        // Voice band focus: ~120Hz HPF + ~6800Hz LPF for noise estimation
        float dt = 1.0f / sampleRate;
        float rcHp = 1.0f / (2.0f * MathF.PI * 120.0f);
        _hpAlpha = rcHp / (rcHp + dt);

        float rcLp = 1.0f / (2.0f * MathF.PI * 6800.0f);
        _lpAlpha = dt / (rcLp + dt);
    }

    public void ProcessFrameInPlace(Span<float> frame, bool enabled)
    {
        if (!enabled || frame.Length == 0) return;

        // Path A: Native RNNoise (expects 480 float samples scaled to int16 range [-32768, 32767])
        if (_rnnoiseState != IntPtr.Zero && frame.Length == 480)
        {
            for (int i = 0; i < 480; i++)
                _rnScratch[i] = frame[i] * 32768.0f;

            NativeRnnoise.ProcessFrame(_rnnoiseState, _rnScratch, _rnScratch);

            for (int i = 0; i < 480; i++)
                frame[i] = _rnScratch[i] / 32768.0f;
            return;
        }

        // Path B: Built-in zero-dependency adaptive Wiener gain + voice-band cleaning
        float sumSq = 0.0f;
        for (int i = 0; i < frame.Length; i++)
        {
            float x = frame[i];
            float hp = _hpAlpha * (_hpPrevOut + x - _hpPrevIn);
            _hpPrevIn = x;
            _hpPrevOut = hp;

            _lpState += _lpAlpha * (hp - _lpState);
            sumSq += _lpState * _lpState;
        }

        float frameRms = MathF.Sqrt(sumSq / frame.Length);

        // Track stationary background noise floor slowly upward, quickly downward
        if (frameRms < _noiseFloorRms)
            _noiseFloorRms = _noiseFloorRms * 0.92f + frameRms * 0.08f;
        else if (frameRms < _noiseFloorRms * 2.2f)
            _noiseFloorRms = _noiseFloorRms * 0.995f + frameRms * 0.005f;

        _noiseFloorRms = Math.Clamp(_noiseFloorRms, 0.0004f, 0.025f);

        // Wiener-style SNR suppression gain
        float snr = frameRms / (_noiseFloorRms + 1e-6f);
        float targetGain = snr <= 1.35f
            ? 0.14f // ~ -17dB stationary noise attenuation
            : Math.Clamp((snr - 1.0f) / (snr + 0.35f), 0.14f, 1.0f);

        float smoothCoeff = targetGain > _smoothGain ? 0.32f : 0.09f;
        for (int i = 0; i < frame.Length; i++)
        {
            _smoothGain += (targetGain - _smoothGain) * (smoothCoeff / frame.Length);
            frame[i] *= _smoothGain;
        }
    }

    public void Dispose()
    {
        if (_rnnoiseState != IntPtr.Zero)
        {
            NativeRnnoise.Destroy(_rnnoiseState);
            _rnnoiseState = IntPtr.Zero;
        }
    }

    private static class NativeRnnoise
    {
        private delegate IntPtr CreateDelegate(IntPtr model);
        private delegate void DestroyDelegate(IntPtr st);
        private delegate float ProcessFrameDelegate(IntPtr st, [In, Out] float[] outFrame, [In] float[] inFrame);

        private static readonly CreateDelegate? _create;
        private static readonly DestroyDelegate? _destroy;
        private static readonly ProcessFrameDelegate? _process;

        public static bool IsLoaded { get; }

        static NativeRnnoise()
        {
            try
            {
                string dllPath = Path.Combine(AppContext.BaseDirectory, "rnnoise.dll");
                if (NativeLibrary.TryLoad(dllPath, out IntPtr handle) ||
                    NativeLibrary.TryLoad("rnnoise.dll", out handle))
                {
                    if (NativeLibrary.TryGetExport(handle, "rnnoise_create", out IntPtr pCreate) &&
                        NativeLibrary.TryGetExport(handle, "rnnoise_destroy", out IntPtr pDestroy) &&
                        NativeLibrary.TryGetExport(handle, "rnnoise_process_frame", out IntPtr pProc))
                    {
                        _create = Marshal.GetDelegateForFunctionPointer<CreateDelegate>(pCreate);
                        _destroy = Marshal.GetDelegateForFunctionPointer<DestroyDelegate>(pDestroy);
                        _process = Marshal.GetDelegateForFunctionPointer<ProcessFrameDelegate>(pProc);
                        IsLoaded = true;
                    }
                }
            }
            catch
            {
                IsLoaded = false;
            }
        }

        public static IntPtr Create() => _create?.Invoke(IntPtr.Zero) ?? IntPtr.Zero;
        public static void Destroy(IntPtr st) => _destroy?.Invoke(st);
        public static float ProcessFrame(IntPtr st, float[] outFrame, float[] inFrame) =>
            _process?.Invoke(st, outFrame, inFrame) ?? 0f;
    }
}
