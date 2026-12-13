using System.Diagnostics;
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

    [Fact]
    public void AcousticEchoCanceller_AttenuatesPositiveDelayEchoAndPreservesDoubleTalk()
    {
        var aec = new AcousticEchoCanceller(1920) { DelayMs = 10 }; // 10ms = 480 samples
        var rng = new Random(123);
        var prevFar = new float[480];
        var far = new float[480];
        var mic = new float[480];
        float initialErr = 0f, finalErr = 0f;

        for (int frame = 0; frame < 60; frame++)
        {
            for (int i = 0; i < 480; i++)
            {
                far[i] = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.45f;
                // True echo arrives 10ms (1 full frame) after far-end reference
                mic[i] = prevFar[i] * 0.45f;
            }
            aec.ProcessInPlace(mic, far);
            float err = mic.Sum(s => s * s);
            if (frame == 2) initialErr = err;
            if (frame == 59) finalErr = err;
            Array.Copy(far, prevFar, 480);
        }

        Assert.True(finalErr < initialErr * 0.25f, $"Expected positive-delay AEC attenuation (init={initialErr}, final={finalErr})");

        // Double-talk check: strong near-end speech should NOT be cancelled out
        for (int i = 0; i < 480; i++)
        {
            far[i] = 0.05f * MathF.Sin(2f * MathF.PI * 300f * i / 48000f);
            mic[i] = 0.6f * MathF.Sin(2f * MathF.PI * 1000f * i / 48000f) + prevFar[i] * 0.45f;
        }
        float nearEnergyBefore = mic.Sum(s => s * s);
        aec.ProcessInPlace(mic, far);
        float nearEnergyAfter = mic.Sum(s => s * s);
        Assert.True(nearEnergyAfter > nearEnergyBefore * 0.5f, "Double-talk near-end speech should be preserved");
    }

    [Fact]
    public void MultitrackRecorder_WritesFullMixTrackAndDetectsIncompleteSession()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ConfAudioHub_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var recorder = new MultitrackRecorder();
            string sessionDir = recorder.Start(new[] { ("ch1", "主持人") }, customBaseDir: tempRoot);

            Assert.Equal(RecorderState.Recording, recorder.State);
            var incompleteBeforeStop = MultitrackRecorder.FindIncompleteSessions(tempRoot);
            Assert.Contains(sessionDir, incompleteBeforeStop);

            var frame = new float[480];
            Array.Fill(frame, 0.2f);
            for (int i = 0; i < 5; i++)
            {
                recorder.WriteTrackFrame("ch1", frame);
                recorder.WriteTrackFrame("__fullmix__", frame);
                recorder.WriteTrackFrame("__master__", frame);
            }

            recorder.Stop();
            Assert.Equal(RecorderState.Stopped, recorder.State);
            Assert.True(File.Exists(Path.Combine(sessionDir, "98_完整会议混音.wav")));
            Assert.True(File.Exists(Path.Combine(sessionDir, "99_本地上行混音.wav")));

            string manifestJson = File.ReadAllText(Path.Combine(sessionDir, "session_manifest.json"));
            Assert.Contains("\"droppedFrames\": 0", manifestJson);
            Assert.DoesNotContain(sessionDir, MultitrackRecorder.FindIncompleteSessions(tempRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LanRemoteControlServer_StrictSameOriginRejectsMissingOrCrossOrigin()
    {
        Assert.True(LanRemoteControlServer.IsStrictSameOrigin("http://192.168.1.10:5188", "192.168.1.10:5188", 5188));
        Assert.True(LanRemoteControlServer.IsStrictSameOrigin("http://localhost:5188", "localhost:5188", 5188));
        Assert.False(LanRemoteControlServer.IsStrictSameOrigin(null, "localhost:5188", 5188));
        Assert.False(LanRemoteControlServer.IsStrictSameOrigin("", "localhost:5188", 5188));
        Assert.False(LanRemoteControlServer.IsStrictSameOrigin("http://evil.example:5188", "192.168.1.10:5188", 5188));
        Assert.False(LanRemoteControlServer.IsStrictSameOrigin("http://192.168.1.10:9999", "192.168.1.10:5188", 5188));
    }

    [Fact]
    public void MultitrackRecorder_RepairIncompleteSessionFixesZeroedWavHeader()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ConfAudioHub_Repair_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tempRoot);
            string sessionDir = Path.Combine(tempRoot, "Meeting_20261213_000000_000_abcd");
            Directory.CreateDirectory(sessionDir);

            // Simulate a crashed 48kHz 16-bit mono WAV whose RIFF & data chunk sizes stayed 0
            string wavPath = Path.Combine(sessionDir, "01_测试.wav");
            byte[] wav = new byte[44 + 1920]; // 44 header + 1920 bytes PCM
            wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
            wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
            wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
            BitConverter.GetBytes(16u).CopyTo(wav, 16);
            BitConverter.GetBytes((ushort)1).CopyTo(wav, 20);
            BitConverter.GetBytes((ushort)1).CopyTo(wav, 22);
            BitConverter.GetBytes(48000u).CopyTo(wav, 24);
            BitConverter.GetBytes(96000u).CopyTo(wav, 28);
            BitConverter.GetBytes((ushort)2).CopyTo(wav, 32);
            BitConverter.GetBytes((ushort)16).CopyTo(wav, 34);
            wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
            File.WriteAllBytes(wavPath, wav);
            File.WriteAllText(Path.Combine(sessionDir, "session_manifest.json"), "{\"stoppedAtLocal\": \"in-progress\"}");

            int repaired = MultitrackRecorder.RepairIncompleteSession(sessionDir);
            Assert.Equal(1, repaired);

            byte[] fixedBytes = File.ReadAllBytes(wavPath);
            Assert.Equal((uint)(wav.Length - 8), BitConverter.ToUInt32(fixedBytes, 4));
            Assert.Equal((uint)1920, BitConverter.ToUInt32(fixedBytes, 40));
            Assert.Contains("recovered@", File.ReadAllText(Path.Combine(sessionDir, "session_manifest.json")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void AcousticEchoCanceller_FourChannelSimdBenchmarkWithinRealTimeBudget()
    {
        var aecs = Enumerable.Range(0, 4).Select(_ => new AcousticEchoCanceller(1920) { DelayMs = 10 }).ToArray();
        var far = new float[480];
        var mic = new float[480];
        var rng = new Random(7);
        for (int i = 0; i < 480; i++)
        {
            far[i] = (float)(rng.NextDouble() * 0.4 - 0.2);
            mic[i] = far[i] * 0.4f;
        }

        // Warmup JIT
        aecs[0].ProcessInPlace(mic, far);

        // Process 20 frames (200ms of 4-channel real-time audio)
        var sw = Stopwatch.StartNew();
        for (int f = 0; f < 20; f++)
        {
            for (int ch = 0; ch < 4; ch++)
                aecs[ch].ProcessInPlace(mic, far);
        }
        sw.Stop();

        // Must stay comfortably inside the 200ms real-time budget (even on shared CI VMs)
        Assert.True(sw.ElapsedMilliseconds < 200, $"4-ch 1920-tap SIMD AEC took {sw.ElapsedMilliseconds}ms for 200ms audio");
    }
}
