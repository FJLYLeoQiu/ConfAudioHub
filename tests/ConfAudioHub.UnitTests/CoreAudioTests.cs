using System.IO;
using ConfAudioHub.Dsp;
using ConfAudioHub.Services;
using Xunit;

namespace ConfAudioHub.UnitTests;

public sealed class CoreAudioTests
{
    [Fact]
    public void DuganAutoMixer_SharesGainAndReusesDictionary()
    {
        var mixer = new DuganAutoMixer();
        var loud = new float[480];
        var quiet = new float[480];
        Array.Fill(loud, 0.25f);
        Array.Fill(quiet, 0.01f);

        IReadOnlyDictionary<string, float>? firstRef = null;
        for (int i = 0; i < 20; i++)
        {
            var gains = mixer.ComputeGains(
                new (string, float[], bool)[]
                {
                    ("ch1", loud, true),
                    ("ch2", quiet, true)
                },
                autoMixEnabled: true);

            firstRef ??= gains;
            Assert.Same(firstRef, gains); // Zero-GC dictionary reuse
        }

        Assert.True(firstRef!["ch1"] > firstRef["ch2"]);
        Assert.InRange(firstRef["ch1"] + firstRef["ch2"], 0.85f, 1.15f);
    }

    [Fact]
    public void DuganAutoMixer_PreAgcRmsPreservesNearFarSeparation()
    {
        using var nearDsp = new ChannelDsp(48000);
        using var farDsp = new ChannelDsp(48000);
        var mixer = new DuganAutoMixer();

        var nearFrame = new float[480];
        var farFrame = new float[480];

        IReadOnlyDictionary<string, float>? gains = null;
        for (int f = 0; f < 30; f++)
        {
            for (int i = 0; i < 480; i++)
            {
                float s = MathF.Sin(2f * MathF.PI * 440f * (f * 480 + i) / 48000f);
                nearFrame[i] = s * 0.25f; // ~ -12 dBFS
                farFrame[i] = s * 0.05f;  // ~ -26 dBFS (14 dB quieter crosstalk)
            }

            nearDsp.ProcessInPlace(nearFrame, 0f, -50f, enableHighPass: false, enableAgc: true, enableDenoiser: false);
            farDsp.ProcessInPlace(farFrame, 0f, -50f, enableHighPass: false, enableAgc: true, enableDenoiser: false);

            gains = mixer.ComputeGainsFromRms(
                new (string, float, bool)[]
                {
                    ("near", nearDsp.LastPreAgcRms, true),
                    ("far", farDsp.LastPreAgcRms, true)
                },
                autoMixEnabled: true);
        }

        Assert.True(gains!["near"] > 0.75f, $"Near mic should dominate Dugan gain (got {gains["near"]})");
        Assert.True(gains["far"] < 0.25f, $"Far crosstalk mic should be attenuated (got {gains["far"]})");
    }

    [Fact]
    public void RingBuffer_NoFalseJitterDuringWarmup()
    {
        var rb = new DriftCompensatingRingBuffer(capacityPow2: 16384, targetFillSamples: 1920, sampleRate: 48000);
        var input = new float[480];
        for (int i = 0; i < input.Length; i++) input[i] = 0.5f;

        // Read before filling (warmup grace period should not trigger HasRecentJitter)
        var output = new float[480];
        rb.ReadResampled(output);
        Assert.False(rb.HasRecentJitter);

        for (int i = 0; i < 6; i++)
            rb.Write(input);
        rb.ReadResampled(output);

        Assert.False(rb.HasRecentJitter);
        Assert.True(output[240] > 0.4f);
    }

    [Fact]
    public void AcousticEchoCanceller_AttenuatesSyntheticEcho()
    {
        var aec = new AcousticEchoCanceller(filterLengthSamples: 480) { DelayMs = 0 };
        var far = new float[480];
        var mic = new float[480];
        var rng = new Random(42);

        float initialErr = 0f;
        float finalErr = 0f;

        for (int frame = 0; frame < 40; frame++)
        {
            for (int i = 0; i < far.Length; i++)
            {
                far[i] = (float)(rng.NextDouble() * 0.4 - 0.2);
                mic[i] = far[i] * 0.5f; // pure echo path
            }

            aec.ProcessInPlace(mic, far);

            float energy = 0f;
            for (int i = 0; i < mic.Length; i++) energy += mic[i] * mic[i];
            if (frame == 0) initialErr = energy;
            if (frame == 39) finalErr = energy;
        }

        Assert.True(finalErr < initialErr * 0.2f, $"Expected NLMS AEC to attenuate echo (init={initialErr}, final={finalErr})");
    }

    [Fact]
    public void MultitrackRecorder_WritesManifestImmediatelyOnStartAndFlushesAsyncQueueOnStop()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ConfAudioHub_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var recorder = new MultitrackRecorder();
            string sessionDir = recorder.Start(new[] { ("ch1", "前排左") }, customBaseDir: tempRoot);

            string manifestPath = Path.Combine(sessionDir, "session_manifest.json");
            string segmentsPath = Path.Combine(sessionDir, "speech_segments.json");
            string trackPath = Path.Combine(sessionDir, "01_前排左.wav");

            // Crash-safe check: manifest and timeline file must exist BEFORE Stop() is called
            Assert.True(File.Exists(manifestPath));
            Assert.True(File.Exists(segmentsPath));

            var frame = new float[480];
            Array.Fill(frame, 0.1f);
            for (int i = 0; i < 10; i++)
            {
                recorder.WriteTrackFrame("ch1", frame);
                recorder.WriteTrackFrame("__master__", frame);
            }

            recorder.Stop();
            string manifestJson = File.ReadAllText(manifestPath);
            Assert.Contains("01_前排左.wav", manifestJson);
            Assert.DoesNotContain("in-progress", manifestJson);
            Assert.True(new FileInfo(trackPath).Length > 44 + 4800, "Async writer should flush all queued PCM frames before Stop() returns");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void MultitrackRecorder_DynamicTrackMidSessionPadsSilenceToStayAligned()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ConfAudioHub_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var recorder = new MultitrackRecorder();
            string sessionDir = recorder.Start(new[] { ("ch1", "先接入") }, customBaseDir: tempRoot);

            var frame = new float[480];
            Array.Fill(frame, 0.1f);
            for (int i = 0; i < 20; i++)
            {
                recorder.WriteTrackFrame("ch1", frame);
                recorder.WriteTrackFrame("__master__", frame);
            }

            // Add a second channel mid-recording; it should pad 20 frames (20 * 960 = 19200 bytes) of silence
            recorder.EnsureTrack("ch2", "中途接入");
            for (int i = 0; i < 10; i++)
            {
                recorder.WriteTrackFrame("ch1", frame);
                recorder.WriteTrackFrame("ch2", frame);
                recorder.WriteTrackFrame("__master__", frame);
            }

            recorder.Stop();
            long ch1Len = new FileInfo(Path.Combine(sessionDir, "01_先接入.wav")).Length;
            long ch2Len = new FileInfo(Path.Combine(sessionDir, "02_中途接入.wav")).Length;
            Assert.Equal(ch1Len, ch2Len);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
