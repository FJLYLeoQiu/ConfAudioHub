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
    public void MultitrackRecorder_WritesManifestImmediatelyOnStartAndSavesTimelineOnStop()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ConfAudioHub_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var recorder = new MultitrackRecorder();
            string sessionDir = recorder.Start(new[] { ("ch1", "前排左") }, customBaseDir: tempRoot);

            string manifestPath = Path.Combine(sessionDir, "session_manifest.json");
            string segmentsPath = Path.Combine(sessionDir, "speech_segments.json");

            // Crash-safe check: manifest and timeline file must exist BEFORE Stop() is called
            Assert.True(File.Exists(manifestPath));
            Assert.True(File.Exists(segmentsPath));

            var frame = new float[480];
            Array.Fill(frame, 0.1f);
            recorder.WriteTrackFrame("ch1", frame);
            recorder.WriteTrackFrame("__master__", frame);

            recorder.Stop();
            string manifestJson = File.ReadAllText(manifestPath);
            Assert.Contains("01_前排左.wav", manifestJson);
            Assert.DoesNotContain("in-progress", manifestJson);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
