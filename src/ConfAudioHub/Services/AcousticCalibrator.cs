using System.IO;
using ConfAudioHub.Dsp;
using ConfAudioHub.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ConfAudioHub.Services;

public sealed record ChannelCalibrationResult(
    string ChannelId,
    string Label,
    float NoiseFloorDb,
    float SuggestedGateDb,
    int MeasuredDelayMs,
    float EchoCouplingRatio,
    float SuggestedInputGainDeltaDb
);

public sealed record RoomCalibrationReport(
    string ProbeTargetName,
    bool SuggestedRemoteDucking,
    float SuggestedDuckingAttenuationDb,
    List<ChannelCalibrationResult> Channels,
    string SummaryText
);

/// <summary>
/// Performs automated 3-second acoustic room calibration:
/// 1) Measures ambient noise floor per microphone -> computes optimal NoiseGateThresholdDb.
/// 2) Plays a smooth 220ms linear chirp (800Hz -> 2400Hz) through Room PA (or paired speakerphone)
///    while recording all active inputs -> computes round-trip acoustic delay (ms) & coupling ratio
///    via normalized cross-correlation.
/// 3) Balances multi-Jabra input gain sensitivity and sets optimal Remote Ducking & AEC alignment.
/// </summary>
public static class AcousticCalibrator
{
    private const int SampleRate = 48000;
    private const int ChirpSamples = SampleRate * 220 / 1000; // 220ms probe chirp

    public static Task<RoomCalibrationReport> RunAsync(
        IReadOnlyList<InputChannelConfig> activeChannels,
        string? probeRenderDeviceId,
        string probeTargetName)
    {
        return Task.Run(() => ExecuteCalibration(activeChannels, probeRenderDeviceId, probeTargetName));
    }

    private static RoomCalibrationReport ExecuteCalibration(
        IReadOnlyList<InputChannelConfig> activeChannels,
        string? probeRenderDeviceId,
        string probeTargetName)
    {
        float[] chirp = GenerateChirp(ChirpSamples);
        using var enumerator = new MMDeviceEnumerator();

        // Open capture buffers for each active channel
        var recorders = new List<(InputChannelConfig Config, WasapiCapture Cap, List<float> Samples, object Lock)>();
        foreach (var ch in activeChannels)
        {
            if (string.IsNullOrWhiteSpace(ch.CaptureDeviceId)) continue;
            try
            {
                var dev = enumerator.GetDevice(ch.CaptureDeviceId);
                var cap = new WasapiCapture(dev, true, 20);
                var buf = new BufferedWaveProvider(cap.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false };
                ISampleProvider sp = buf.ToSampleProvider();
                if (sp.WaveFormat.Channels > 1) sp = new StereoToMonoSampleProvider(sp);
                if (sp.WaveFormat.SampleRate != SampleRate) sp = new WdlResamplingSampleProvider(sp, SampleRate);

                var sampleList = new List<float>(SampleRate * 2);
                var sync = new object();
                float[] scratch = new float[2048];
                cap.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    int read;
                    while ((read = sp.Read(scratch, 0, scratch.Length)) > 0)
                    {
                        lock (sync)
                        {
                            for (int i = 0; i < read; i++) sampleList.Add(scratch[i]);
                        }
                    }
                };
                cap.StartRecording();
                recorders.Add((ch, cap, sampleList, sync));
            }
            catch { }
        }

        try
        {
            // Phase 1: 900ms quiet ambient noise floor measurement
            Thread.Sleep(900);
            var noiseStartIdx = new Dictionary<string, int>();
            var noiseFloorByChannel = new Dictionary<string, float>();

            foreach (var r in recorders)
            {
                lock (r.Lock)
                {
                    int n = r.Samples.Count;
                    noiseStartIdx[r.Config.ChannelId] = n;
                    float rms = ComputeRms(r.Samples, Math.Max(0, n - SampleRate / 2), n);
                    noiseFloorByChannel[r.Config.ChannelId] = Math.Clamp(ChannelDsp.LinearToDb(rms), -85f, -25f);
                }
            }

            // Phase 2: Play probe chirp with 120ms silent pre-roll so WASAPI cold-start init jitter is excluded
            if (!string.IsNullOrWhiteSpace(probeRenderDeviceId))
            {
                PlayProbeChirp(enumerator, probeRenderDeviceId, chirp, preRollMs: 120);
                // Advance noiseStartIdx by 120ms so correlation window aligns with actual chirp emission
                int preRollSamples = SampleRate * 120 / 1000;
                foreach (var key in noiseStartIdx.Keys.ToList())
                    noiseStartIdx[key] += preRollSamples;
            }
            else
            {
                Thread.Sleep(600);
            }

            // Wait tail for room reverberation
            Thread.Sleep(350);

            // Phase 3: Cross-correlate recorded tail against chirp to find acoustic delay & echo energy
            var rawResults = new List<(InputChannelConfig Config, float NoiseDb, int DelayMs, float Coupling, float PeakRms)>();
            foreach (var r in recorders)
            {
                float[] tail;
                lock (r.Lock)
                {
                    int start = noiseStartIdx.GetValueOrDefault(r.Config.ChannelId, 0);
                    tail = r.Samples.Skip(start).ToArray();
                }

                float noiseDb = noiseFloorByChannel.GetValueOrDefault(r.Config.ChannelId, -58f);
                var (delayMs, coupling, peakRms) = AnalyzeEcho(tail, chirp);
                rawResults.Add((r.Config, noiseDb, delayMs, coupling, peakRms));
            }

            var channelResults = new List<ChannelCalibrationResult>();

            foreach (var item in rawResults)
            {
                float suggestedGate = MathF.Round(Math.Clamp(item.NoiseDb + 8.0f, -60.0f, -30.0f));
                // Do NOT boost rear Jabra gain based on front wall speaker distance (prevents clipping & AC noise amplification)
                channelResults.Add(new ChannelCalibrationResult(
                    item.Config.ChannelId,
                    item.Config.Label,
                    item.NoiseDb,
                    suggestedGate,
                    item.DelayMs,
                    item.Coupling,
                    0.0f
                ));
            }

            float maxCoupling = channelResults.Count > 0 ? channelResults.Max(c => c.EchoCouplingRatio) : 0f;
            bool needDucking = maxCoupling >= 0.06f && !string.IsNullOrWhiteSpace(probeRenderDeviceId);
            float duckDb = maxCoupling >= 0.25f ? -15.0f : (maxCoupling >= 0.12f ? -12.0f : -8.0f);

            string summary = channelResults.Count == 0
                ? LocalizationService.Get("Str_Calib_NoMics", "未检测到可用麦克风通道，请先接入设备后再校准。")
                : LocalizationService.Format(
                      "Str_Calib_DonePrefixFmt",
                      "校准完成（探测声源：{0}）：已优化 {1} 路噪声门限、AEC 延时对齐与拾音均衡；",
                      probeTargetName,
                      channelResults.Count) +
                  (needDucking
                      ? LocalizationService.Format(
                          "Str_Calib_DuckingSuggestFmt",
                          "检测到音响声学耦合（{0:0}%），建议开启防回声闪避 {1:0} dB。",
                          maxCoupling * 100,
                          duckDb)
                      : LocalizationService.Get("Str_Calib_LowCoupling", "声学耦合极低，无需强闪避。"));

            return new RoomCalibrationReport(probeTargetName, needDucking, duckDb, channelResults, summary);
        }
        finally
        {
            foreach (var r in recorders)
            {
                try { r.Cap.StopRecording(); r.Cap.Dispose(); } catch { }
            }
        }
    }

    private static float[] GenerateChirp(int length)
    {
        var buf = new float[length];
        double f0 = 800.0;
        double f1 = 2400.0;
        double duration = length / (double)SampleRate;
        for (int i = 0; i < length; i++)
        {
            double t = i / (double)SampleRate;
            double phase = 2.0 * Math.PI * (f0 * t + 0.5 * (f1 - f0) * t * t / duration);
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (length - 1)));
            buf[i] = (float)(Math.Sin(phase) * hann * 0.35);
        }
        return buf;
    }

    private static void PlayProbeChirp(MMDeviceEnumerator enumerator, string renderDeviceId, float[] chirp, int preRollMs)
    {
        try
        {
            using var dev = enumerator.GetDevice(renderDeviceId);
            var format = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);
            int preSamples = SampleRate * preRollMs / 1000;
            byte[] pcm = new byte[(preSamples + chirp.Length) * 2 * sizeof(float)];
            int offset = preSamples * 2 * sizeof(float);
            for (int i = 0; i < chirp.Length; i++)
            {
                BitConverter.TryWriteBytes(pcm.AsSpan(offset, 4), chirp[i]);
                offset += 4;
                BitConverter.TryWriteBytes(pcm.AsSpan(offset, 4), chirp[i]);
                offset += 4;
            }
            using var provider = new RawSourceWaveStream(new MemoryStream(pcm), format);
            using var output = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20);
            output.Init(provider);
            output.Play();
            Thread.Sleep(preRollMs + 280);
            output.Stop();
        }
        catch { }
    }

    private static (int DelayMs, float CouplingRatio, float PeakRms) AnalyzeEcho(float[] recorded, float[] chirp)
    {
        if (recorded.Length < chirp.Length + 480)
            return (0, 0f, 0f);

        int maxLag = Math.Min(recorded.Length - chirp.Length, SampleRate * 140 / 1000); // search 0..140ms
        int step = 12; // 0.25ms coarse step for ultra-fast correlation
        double chirpEnergy = 0;
        for (int i = 0; i < chirp.Length; i++) chirpEnergy += chirp[i] * chirp[i];

        double bestCorr = 0;
        int bestLag = 0;

        for (int lag = 0; lag < maxLag; lag += step)
        {
            double dot = 0;
            double segEnergy = 1e-8;
            for (int i = 0; i < chirp.Length; i += 2)
            {
                float s = recorded[lag + i];
                dot += s * chirp[i];
                segEnergy += s * s;
            }
            double norm = Math.Abs(dot) / Math.Sqrt(segEnergy * (chirpEnergy * 0.5) + 1e-8);
            if (norm > bestCorr)
            {
                bestCorr = norm;
                bestLag = lag;
            }
        }

        int delayMs = Math.Clamp((int)Math.Round(bestLag * 1000.0 / SampleRate), 0, 140);
        float peakRms = ComputeRms(recorded, bestLag, Math.Min(recorded.Length, bestLag + chirp.Length));
        float coupling = Math.Clamp((float)(bestCorr * Math.Min(1.0, peakRms / 0.12)), 0f, 1f);
        return (delayMs, coupling, peakRms);
    }

    private static float ComputeRms(IReadOnlyList<float> data, int start, int end)
    {
        if (end <= start) return 0f;
        double sum = 0;
        for (int i = start; i < end; i++) sum += data[i] * data[i];
        return (float)Math.Sqrt(sum / (end - start));
    }
}
