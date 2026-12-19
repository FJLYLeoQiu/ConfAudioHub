using ConfAudioHub.Models;
using ConfAudioHub.Engine;
using System.Text.Json;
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

        // Warmup Tier-1 JIT (35 calls triggers .NET 8 Tiered Compilation SIMD promotion before timing)
        for (int w = 0; w < 35; w++)
            aecs[0].ProcessInPlace(mic, far);
        aecs[0].Reset();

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

    [Fact]
    public void MicQualityAnalyzer_ComputesRealSnrClippingAndQualityScore()
    {
        var clean = new MicQualityAnalyzer();
        var clipped = new MicQualityAnalyzer();
        var quietNoise = new float[480];
        var speech = new float[480];
        var distorted = new float[480];

        var rng = new Random(99);
        for (int i = 0; i < 480; i++)
        {
            quietNoise[i] = (float)(rng.NextDouble() * 0.002 - 0.001); // ~ -65 dBFS
            speech[i] = 0.18f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f); // ~ -18 dBFS
            distorted[i] = Math.Clamp(2.5f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f), -1.0f, 1.0f);
        }

        // Establish ambient noise floor first
        for (int f = 0; f < 15; f++)
        {
            clean.AnalyzeFrame(quietNoise, true, false, false, false, false, 0, -1f);
            clipped.AnalyzeFrame(quietNoise, true, false, false, false, false, 0, -1f);
        }

        for (int f = 0; f < 15; f++)
        {
            clean.AnalyzeFrame(speech, true, false, false, true, false, 0, -1f);
            clipped.AnalyzeFrame(distorted, true, false, false, true, true, 5, 0.8f);
        }

        var cleanSnap = clean.CreateSnapshot("ch1", "Processed");
        var clippedSnap = clipped.CreateSnapshot("ch2", "Processed");

        Assert.True(cleanSnap.EstimatedSnrDb > 20f, $"Clean speech should have high estimated SNR (got {cleanSnap.EstimatedSnrDb})");
        Assert.Equal(0f, cleanSnap.ClippingRatio);
        Assert.True(cleanSnap.VadProbability > 0.7f);
        Assert.True(cleanSnap.HasValidSpeech);
        Assert.NotNull(cleanSnap.SpeechQualityScore);
        Assert.Equal(DeviceHealthStatus.Healthy, cleanSnap.HealthStatus);
        Assert.Equal(100f, cleanSnap.SignalHealthScore);

        Assert.True(clippedSnap.ClippingRatio > 0.3f, $"Clipped frame should report high clipping ratio (got {clippedSnap.ClippingRatio})");
        Assert.Equal(DeviceHealthStatus.Degraded, clippedSnap.HealthStatus);
        Assert.True(clippedSnap.SignalHealthScore < 50f);
        Assert.NotNull(clippedSnap.SpeechQualityScore);
        Assert.True(cleanSnap.SpeechQualityScore!.Value > clippedSnap.SpeechQualityScore!.Value + 15f,
            $"Clean mic ({cleanSnap.SpeechQualityScore}) should significantly outscore clipped/jittery mic ({clippedSnap.SpeechQualityScore})");

        // Disconnected / faulted mic must report Faulted, 0 SignalHealthScore, and null SpeechQualityScore
        clean.AnalyzeFrame(speech, false, true, false, false, false, 0, -1f);
        var faultedSnap = clean.CreateSnapshot("ch1", "Processed");
        Assert.Equal(DeviceHealthStatus.Faulted, faultedSnap.HealthStatus);
        Assert.Equal(0f, faultedSnap.SignalHealthScore);
        Assert.False(faultedSnap.HasValidSpeech);
        Assert.Null(faultedSnap.SpeechQualityScore);
    }

    [Fact]
    public void MicQualityAnalyzer_SilenceAndMutedDeviceHaveHealthySignalAndNullSpeechScore()
    {
        var analyzer = new MicQualityAnalyzer();
        var silence = new float[480];

        // 1. Continuous digital silence (connected, unmuted)
        for (int f = 0; f < 20; f++)
            analyzer.AnalyzeFrame(silence, isConnected: true, isFaulted: false, isMuted: false, externalVadHint: false, hasRecentJitter: false, bufferDiscontinuityEvents: 0, echoResidualRatio: -1f);

        var silentSnap = analyzer.CreateSnapshot("mic-silent", "Raw");
        Assert.Equal(DeviceHealthStatus.Healthy, silentSnap.HealthStatus);
        Assert.Equal(100f, silentSnap.SignalHealthScore);
        Assert.False(silentSnap.HasValidSpeech);
        Assert.Null(silentSnap.SpeechQualityScore); // Must NOT get a fake 30-point speech score

        // 2. Actively muted healthy device: must NOT be misclassified as Faulted
        var speech = new float[480];
        for (int i = 0; i < 480; i++) speech[i] = 0.2f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
        analyzer.AnalyzeFrame(speech, isConnected: true, isFaulted: false, isMuted: true, externalVadHint: false, hasRecentJitter: false, bufferDiscontinuityEvents: 0, echoResidualRatio: -1f);

        var mutedSnap = analyzer.CreateSnapshot("mic-silent", "Raw");
        Assert.Equal(DeviceHealthStatus.Healthy, mutedSnap.HealthStatus);
        Assert.Equal(100f, mutedSnap.SignalHealthScore);
        Assert.True(mutedSnap.IsMuted);
        Assert.False(mutedSnap.HasValidSpeech);
        Assert.Null(mutedSnap.SpeechQualityScore);
    }

    [Fact]
    public void MicQualityAnalyzer_LowVolumeSpeechScoresLowerThanNormalSpeech()
    {
        var lowMic = new MicQualityAnalyzer();
        var normalMic = new MicQualityAnalyzer();
        var quietFloor = new float[480];
        var lowSpeech = new float[480];
        var normalSpeech = new float[480];

        var rng = new Random(101);
        for (int i = 0; i < 480; i++)
        {
            quietFloor[i] = (float)(rng.NextDouble() * 0.001 - 0.0005); // ~ -71 dBFS
            lowSpeech[i] = 0.015f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f);    // ~ -39.5 dBFS (low volume)
            normalSpeech[i] = 0.20f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f);  // ~ -17.0 dBFS (optimal)
        }

        for (int f = 0; f < 15; f++)
        {
            lowMic.AnalyzeFrame(quietFloor, true, false, false, null, false, 0, -1f);
            normalMic.AnalyzeFrame(quietFloor, true, false, false, null, false, 0, -1f);
        }

        for (int f = 0; f < 15; f++)
        {
            lowMic.AnalyzeFrame(lowSpeech, true, false, false, null, false, 0, -1f);
            normalMic.AnalyzeFrame(normalSpeech, true, false, false, null, false, 0, -1f);
        }

        var lowSnap = lowMic.CreateSnapshot("low", "Raw");
        var normalSnap = normalMic.CreateSnapshot("normal", "Raw");

        Assert.True(lowSnap.HasValidSpeech);
        Assert.True(normalSnap.HasValidSpeech);
        Assert.NotNull(lowSnap.SpeechQualityScore);
        Assert.NotNull(normalSnap.SpeechQualityScore);
        Assert.True(normalSnap.SpeechQualityScore!.Value > lowSnap.SpeechQualityScore!.Value + 5f,
            $"Normal speech ({normalSnap.SpeechQualityScore}) should score higher than low-volume speech ({lowSnap.SpeechQualityScore})");
    }

    [Fact]
    public void MicQualityAnalyzer_HighAmbientNoiseDoesNotProduceFakeHighSpeechScore()
    {
        var noisyMic = new MicQualityAnalyzer();
        var cleanMic = new MicQualityAnalyzer();
        var highNoise = new float[480];
        var lowNoise = new float[480];
        var speechInNoise = new float[480];
        var cleanSpeech = new float[480];

        var rng = new Random(202);
        for (int i = 0; i < 480; i++)
        {
            highNoise[i] = (float)(rng.NextDouble() * 0.14 - 0.07);  // ~ -28 dBFS loud HVAC/fan noise
            lowNoise[i] = (float)(rng.NextDouble() * 0.002 - 0.001); // ~ -65 dBFS quiet room
            float voice = 0.12f * MathF.Sin(2f * MathF.PI * 600f * i / 48000f);
            speechInNoise[i] = Math.Clamp(highNoise[i] + voice, -1f, 1f);
            cleanSpeech[i] = Math.Clamp(lowNoise[i] + voice, -1f, 1f);
        }

        // Adapt both to their ambient room noise floors (stationary noise only, no speech)
        for (int f = 0; f < 160; f++)
        {
            noisyMic.AnalyzeFrame(highNoise, true, false, false, false, false, 0, -1f);
            cleanMic.AnalyzeFrame(lowNoise, true, false, false, false, false, 0, -1f);
        }

        var noiseOnlySnap = noisyMic.CreateSnapshot("noisy", "Processed");
        Assert.False(noiseOnlySnap.HasValidSpeech);
        Assert.Null(noiseOnlySnap.SpeechQualityScore);

        // Now add the same speech signal to both
        for (int f = 0; f < 15; f++)
        {
            noisyMic.AnalyzeFrame(speechInNoise, true, false, false, true, false, 0, -1f);
            cleanMic.AnalyzeFrame(cleanSpeech, true, false, false, true, false, 0, -1f);
        }

        var noisySpeechSnap = noisyMic.CreateSnapshot("noisy", "Processed");
        var cleanSpeechSnap = cleanMic.CreateSnapshot("clean", "Processed");

        Assert.True(cleanSpeechSnap.HasValidSpeech && cleanSpeechSnap.SpeechQualityScore.HasValue);
        Assert.True(noisySpeechSnap.EstimatedSnrDb < cleanSpeechSnap.EstimatedSnrDb - 15f);
        if (noisySpeechSnap.SpeechQualityScore.HasValue)
        {
            Assert.True(cleanSpeechSnap.SpeechQualityScore!.Value > noisySpeechSnap.SpeechQualityScore.Value + 15f,
                $"Clean speech ({cleanSpeechSnap.SpeechQualityScore}) should clearly outscore noisy speech ({noisySpeechSnap.SpeechQualityScore})");
        }
    }

    [Fact]
    public void MicQualityAnalyzer_RawVsProcessedSeparatesPhysicalPickupFromAgcBoost()
    {
        using var dsp = new ChannelDsp(48000);
        var rawAnalyzer = new MicQualityAnalyzer();
        var procAnalyzer = new MicQualityAnalyzer();
        var frame = new float[480];
        var quietNoise = new float[480];
        var rng = new Random(303);
        for (int i = 0; i < 480; i++) quietNoise[i] = (float)(rng.NextDouble() * 0.001 - 0.0005);

        for (int f = 0; f < 10; f++)
        {
            rawAnalyzer.AnalyzeFrame(quietNoise, true, false, false, null, false, 0, -1f);
            procAnalyzer.AnalyzeFrame(quietNoise, true, false, false, false, false, 0, -1f);
        }

        // Weak physical pickup (~ -36 dBFS) that ChannelDsp AGC will boost significantly
        for (int f = 0; f < 40; f++)
        {
            for (int i = 0; i < 480; i++)
                frame[i] = 0.022f * MathF.Sin(2f * MathF.PI * 500f * (f * 480 + i) / 48000f);

            // 1. Pre-DSP raw physical pickup analysis
            rawAnalyzer.AnalyzeFrame(frame, true, false, false, null, false, 0, -1f);

            // 2. Run ChannelDsp with AGC enabled
            dsp.ProcessInPlace(frame, inputGainDb: 0f, gateThresholdDb: -50f, enableHighPass: false, enableAgc: true, enableDenoiser: false);

            // 3. Post-DSP output analysis
            procAnalyzer.AnalyzeFrame(frame, true, false, false, dsp.VoiceActive, false, 0, -1f);
        }

        var rawSnap = rawAnalyzer.CreateSnapshot("mic1", "Raw");
        var procSnap = procAnalyzer.CreateSnapshot("mic1", "Processed");

        Assert.Equal("Raw", rawSnap.Stage);
        Assert.Equal("Processed", procSnap.Stage);
        Assert.True(rawSnap.RmsDb < -30f, $"RawMicQuality must reflect weak physical pickup (got {rawSnap.RmsDb} dBFS)");
        Assert.True(procSnap.RmsDb > rawSnap.RmsDb + 6f, $"ProcessedAudioQuality must reflect AGC-boosted output (raw={rawSnap.RmsDb}, proc={procSnap.RmsDb})");
    }

    [Fact]
    public void TelemetrySnapshots_ConcurrentSeqLockReadsAreConsistentAndTimestampStable()
    {
        var quality = new MicQualityAnalyzer();
        var clockMgr = new DeviceClockManager();
        clockMgr.RegisterChannel("ch1");

        var frameA = new float[480];
        var frameB = new float[480];
        Array.Fill(frameA, 0.15f);
        Array.Fill(frameB, 0.0f);

        using var cts = new CancellationTokenSource();
        Exception? readerError = null;
        int readsCompleted = 0;

        var writerTask = Task.Run(() =>
        {
            for (int i = 1; i <= 4000 && !cts.IsCancellationRequested; i++)
            {
                bool active = (i % 2) == 0;
                quality.AnalyzeFrame(active ? frameA : frameB, true, false, false, active, false, i, -1f);
                clockMgr.UpdateObservation(
                    "ch1", 48000, 48000,
                    estimatedLatencyMs: active ? 40.0 : 90.0,
                    targetLatencyMs: 40.0,
                    resampleRatio: 1.0,
                    underrunCount: i,
                    overflowCount: 0,
                    hasRecentJitter: false,
                    isConnected: true,
                    samplesSinceFirstWrite: i * 480L,
                    observedElapsedSeconds: 1.0,
                    lastBufferWriteTimestampTicks: MonotonicClock.GetTimestamp(),
                    measuredTimestampTicks: MonotonicClock.GetTimestamp());
            }
        });

        var readerTask = Task.Run(() =>
        {
            try
            {
                long prevQualitySeq = 0;
                long prevClockSeq = 0;
                while (!writerTask.IsCompleted)
                {
                    var q = quality.CreateSnapshot("ch1", "Processed");
                    if (q.FrameSequence > 0)
                    {
                        Assert.True(q.FrameSequence >= prevQualitySeq);
                        prevQualitySeq = q.FrameSequence;
                        // Invariant: BufferDiscontinuityEvents == FrameSequence for every atomic frame written above
                        Assert.Equal(q.FrameSequence, q.BufferDiscontinuityEvents);
                    }
                    else
                    {
                        // Spin-exhaustion fallback must never expose torn state
                        Assert.Equal(0, q.BufferDiscontinuityEvents);
                        Assert.Null(q.SpeechQualityScore);
                    }
                    if (!q.HasValidSpeech)
                        Assert.Null(q.SpeechQualityScore);

                    if (clockMgr.TryGetMetrics("ch1", out var c) && c.FrameSequence > 0)
                    {
                        Assert.True(c.FrameSequence >= prevClockSeq);
                        prevClockSeq = c.FrameSequence;
                        Assert.Equal(c.FrameSequence, c.UnderrunCount);
                        Assert.Equal(c.UnderrunCount + c.OverflowCount, c.BufferDiscontinuityEvents);
                    }
                    readsCompleted++;
                }
            }
            catch (Exception ex)
            {
                readerError = ex;
                cts.Cancel();
            }
        });

        Task.WaitAll(writerTask, readerTask);
        Assert.Null(readerError);
        Assert.True(readsCompleted > 50);

        // Verify MeasuredAtUtc reflects measurement time, NOT UI query time
        var snap1 = quality.CreateSnapshot("ch1", "Processed");
        Thread.Sleep(25);
        var snap2 = quality.CreateSnapshot("ch1", "Processed");
        Assert.Equal(snap1.MeasuredTimestampTicks, snap2.MeasuredTimestampTicks);
        Assert.Equal(snap1.MeasuredAtUtc, snap2.MeasuredAtUtc);
    }

    [Fact]
    public void MicQualityAnalyzer_EchoResidualReflectsAecAttenuation()
    {
        var aec = new AcousticEchoCanceller(480) { DelayMs = 0 };
        var far = new float[480];
        var mic = new float[480];
        var rng = new Random(77);

        // Silent far-end -> echo residual must be -1 (not fabricated)
        aec.ProcessInPlace(mic, far);
        Assert.Equal(-1.0f, aec.LastEchoResidualRatio);

        float earlyResidual = 0f;
        float lateResidual = 0f;
        for (int frame = 0; frame < 45; frame++)
        {
            for (int i = 0; i < 480; i++)
            {
                far[i] = (float)(rng.NextDouble() * 0.4 - 0.2);
                mic[i] = far[i] * 0.5f;
            }
            aec.ProcessInPlace(mic, far);
            if (frame == 0) earlyResidual = aec.LastEchoResidualRatio;
            if (frame == 44) lateResidual = aec.LastEchoResidualRatio;
        }

        Assert.InRange(earlyResidual, 0.0f, 1.0f);
        Assert.True(lateResidual >= 0f && lateResidual < earlyResidual * 0.3f,
            $"Expected AEC echo residual ratio to drop after convergence (early={earlyResidual}, late={lateResidual})");
    }

    [Fact]
    public void DeviceClockManager_SeparatesBufferCorrectionPpmFromRealClockDriftPpm()
    {
        var clockMgr = new DeviceClockManager();
        clockMgr.RegisterChannel("mic1");
        long nowTs = MonotonicClock.GetTimestamp();

        // 1. Short observation (< 5s): RealClockDriftPpm MUST be null (never fabricated), even when BufferCorrectionPpm != 0
        clockMgr.UpdateObservation(
            "mic1", nativeSampleRate: 48000, nominalBufferSampleRate: 48000,
            estimatedLatencyMs: 42.0, targetLatencyMs: 40.0, resampleRatio: 1.0003,
            underrunCount: 0, overflowCount: 0, hasRecentJitter: false, isConnected: true,
            samplesSinceFirstWrite: 48000 * 2, observedElapsedSeconds: 2.0,
            lastBufferWriteTimestampTicks: nowTs, measuredTimestampTicks: nowTs);

        Assert.True(clockMgr.TryGetMetrics("mic1", out var shortObs));
        Assert.True(shortObs.BufferCorrectionPpm > 0.0);
        Assert.Null(shortObs.RealClockDriftPpm);
        Assert.True(shortObs.IsBufferStable);

        // 2. Long observation (>= 5s) with +500ppm monotonic arrival rate (48024 Hz over 10s = 480240 samples)
        //    while resampleRatio is 1.0000 -> RealClockDriftPpm must accurately report ~ +500ppm independently
        clockMgr.UpdateObservation(
            "mic1", nativeSampleRate: 48000, nominalBufferSampleRate: 48000,
            estimatedLatencyMs: 40.0, targetLatencyMs: 40.0, resampleRatio: 1.0,
            underrunCount: 0, overflowCount: 0, hasRecentJitter: false, isConnected: true,
            samplesSinceFirstWrite: 480240, observedElapsedSeconds: 10.0,
            lastBufferWriteTimestampTicks: nowTs, measuredTimestampTicks: nowTs);

        Assert.True(clockMgr.TryGetMetrics("mic1", out var longObs));
        Assert.NotNull(longObs.RealClockDriftPpm);
        Assert.InRange(longObs.RealClockDriftPpm!.Value, 495.0, 505.0);
        Assert.True(longObs.IsBufferStable);

        // 3. Large buffer latency deviation -> IsBufferStable must flip false
        clockMgr.UpdateObservation(
            "mic1", nativeSampleRate: 48000, nominalBufferSampleRate: 48000,
            estimatedLatencyMs: 120.0, targetLatencyMs: 40.0, resampleRatio: 1.004,
            underrunCount: 0, overflowCount: 0, hasRecentJitter: false, isConnected: true,
            samplesSinceFirstWrite: 480240, observedElapsedSeconds: 10.0,
            lastBufferWriteTimestampTicks: nowTs, measuredTimestampTicks: nowTs);

        Assert.True(clockMgr.TryGetMetrics("mic1", out var unstable));
        Assert.False(unstable.IsBufferStable);
    }

    [Fact]
    public void RingBufferAndTelemetry_CountsBufferDiscontinuityEventsAccurately()
    {
        var rb = new DriftCompensatingRingBuffer(capacityPow2: 1024, targetFillSamples: 480, sampleRate: 48000);
        var clockMgr = new DeviceClockManager();
        clockMgr.RegisterChannel("mic-disc");
        var analyzer = new MicQualityAnalyzer();

        var chunk = new float[480];
        var outBuf = new float[480];

        // Trigger 1 overflow event (write 3 * 480 = 1440 > 1024 capacity)
        rb.Write(chunk);
        rb.Write(chunk);
        rb.Write(chunk);
        Assert.True(rb.OverflowCount >= 1);

        // Drain buffer until underrun occurs
        for (int i = 0; i < 6; i++)
            rb.ReadResampled(outBuf);
        Assert.True(rb.UnderrunCount >= 1);

        long expectedEvents = rb.UnderrunCount + rb.OverflowCount;
        Assert.Equal(expectedEvents, rb.BufferDiscontinuityEvents);

        clockMgr.UpdateFromRingBuffer("mic-disc", 48000, rb, isConnected: true);
        analyzer.AnalyzeFrame(outBuf, true, false, false, false, rb.HasRecentJitter, rb.BufferDiscontinuityEvents, -1f);

        Assert.True(clockMgr.TryGetMetrics("mic-disc", out var clk));
        var qual = analyzer.CreateSnapshot("mic-disc", "Raw");
        Assert.Equal(expectedEvents, clk.BufferDiscontinuityEvents);
        Assert.Equal(expectedEvents, qual.BufferDiscontinuityEvents);
    }

    [Fact]
    public void DeviceClockManager_TracksBufferStabilityAndPreRegistration()
    {
        var clockMgr = new DeviceClockManager();
        clockMgr.RegisterChannel("mic1");
        var rb = new DriftCompensatingRingBuffer(capacityPow2: 16384, targetFillSamples: 1920, sampleRate: 48000);
        var frame = new float[480];
        var outBuf = new float[480];

        // Fill near target (4 frames = 1920 samples = 40ms) -> buffer should be stable, RealClockDriftPpm null (< 5s)
        for (int i = 0; i < 4; i++) rb.Write(frame);
        rb.ReadResampled(outBuf);
        clockMgr.UpdateFromRingBuffer("mic1", 48000, rb, isConnected: true);

        Assert.True(clockMgr.TryGetMetrics("mic1", out var stable));
        Assert.True(stable.IsBufferStable);
        Assert.Null(stable.RealClockDriftPpm);
        Assert.Equal(48000, stable.NativeSampleRate);
        Assert.True(stable.LastBufferWriteTimestampTicks > 0);
        Assert.NotEqual(DateTime.MinValue, stable.MeasuredAtUtc);

        // Overfill buffer far beyond target (+100ms latency error) -> should flag unstable
        for (int i = 0; i < 16; i++) rb.Write(frame);
        rb.ReadResampled(outBuf);
        clockMgr.UpdateFromRingBuffer("mic1", 48000, rb, isConnected: true);

        Assert.True(clockMgr.TryGetMetrics("mic1", out var unstable));
        Assert.False(unstable.IsBufferStable);

        // Disconnected channel -> must report unstable and null real drift
        clockMgr.UpdateFromRingBuffer("mic1", 48000, rb, isConnected: false);
        Assert.True(clockMgr.TryGetMetrics("mic1", out var disc));
        Assert.False(disc.IsBufferStable);
        Assert.Null(disc.RealClockDriftPpm);
    }

    [Fact]
    public void InputChannelConfig_V07ProfileFieldsHaveBackwardCompatibleDefaults()
    {
        // Old v0.6.1 JSON without ZoneId/MicRole/Priority/LayoutX/LayoutY/EnableSmartPickup
        string legacyJson = "{\"virtualMicRenderDeviceId\":\"dev1\",\"channels\":[{\"channelId\":\"c1\",\"label\":\"前排左\"}]}";
        var cfg = JsonSerializer.Deserialize<EngineConfig>(legacyJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(cfg);
        Assert.False(cfg!.EnableSmartPickup);
        Assert.Single(cfg.Channels);
        Assert.Equal("table-center", cfg.Channels[0].ZoneId);
        Assert.Equal(MicRole.Table, cfg.Channels[0].MicRole);
        Assert.Equal(50, cfg.Channels[0].Priority);
    }

    [Fact]
    public void RingBuffer_ArrivalRateSnapshotIsConsistentAcrossWriteAndClear()
    {
        var rb = new DriftCompensatingRingBuffer(capacityPow2: 16384, targetFillSamples: 1920, sampleRate: 48000);
        var frame = new float[480];

        rb.Write(frame);
        Assert.True(rb.TryGetArrivalRateSnapshot(out long first1, out long last1, out long samples1));
        Assert.True(first1 > 0);
        Assert.True(last1 >= first1);
        Assert.Equal(0L, samples1);

        rb.Write(frame);
        Assert.True(rb.TryGetArrivalRateSnapshot(out long first2, out long last2, out long samples2));
        Assert.Equal(first1, first2);
        Assert.True(last2 >= last1);
        Assert.Equal(480L, samples2);

        rb.Clear();
        Assert.True(rb.TryGetArrivalRateSnapshot(out long first3, out long last3, out long samples3));
        Assert.Equal(0L, first3);
        Assert.Equal(0L, last3);
        Assert.Equal(0L, samples3);
    }

    [Fact]
    public void DeviceClockManager_DoesNotCreateChannelStateFromUpdatePath()
    {
        var manager = new DeviceClockManager();

        manager.UpdateObservation(
            "not-registered", 48000, 48000, 40.0, 40.0, 1.0,
            0, 0, false, true, 48000, 1.0, 100, 200);

        Assert.False(manager.TryGetMetrics("not-registered", out _));

        manager.RegisterChannel("registered");
        manager.UpdateObservation(
            "registered", 48000, 48000, 40.0, 40.0, 1.0,
            0, 0, false, true, 48000, 1.0, 100, 200);
        Assert.True(manager.TryGetMetrics("registered", out var metrics));
        Assert.Equal(1L, metrics.FrameSequence);

        manager.RemoveChannel("registered");
        manager.UpdateObservation(
            "registered", 48000, 48000, 40.0, 40.0, 1.0,
            0, 0, false, true, 48000, 1.0, 100, 300);
        Assert.False(manager.TryGetMetrics("registered", out _));
    }

    [Fact]
    public void PairedMicQualityBuffer_ConcurrentReadsAlwaysMatchFrameSequenceDuringDspWindow()
    {
        var rawAnalyzer = new MicQualityAnalyzer();
        var procAnalyzer = new MicQualityAnalyzer();
        var pairBuffer = new PairedMicQualityBuffer();

        // Before frame 1: TryReadPair returns false with safe unavailable baseline (never throws/tears)
        Assert.False(pairBuffer.TryReadPair("ch-pair", out var initRaw, out var initProc));
        Assert.Equal(0L, initRaw.FrameSequence);
        Assert.Equal(0L, initProc.FrameSequence);
        Assert.Equal(DeviceHealthStatus.Disconnected, initProc.HealthStatus);
        Assert.Null(initProc.SpeechQualityScore);

        var frame = new float[480];
        for (int i = 0; i < frame.Length; i++)
            frame[i] = 0.15f * MathF.Sin(2.0f * MathF.PI * 500.0f * i / 48000.0f);

        // Publish frame 1 before starting concurrent readers
        rawAnalyzer.AnalyzeFrame(frame, true, false, false, null, false, 0, -1.0f);
        procAnalyzer.AnalyzeFrame(frame, true, false, false, true, false, 0, -1.0f);
        pairBuffer.PublishFromWriter(rawAnalyzer, procAnalyzer);

        bool done = false;
        int mismatches = 0;
        int droppedReads = 0;
        int successfulReads = 0;

        var readerTask = Task.Run(() =>
        {
            long lastSeq = 0;
            while (!Volatile.Read(ref done))
            {
                if (!pairBuffer.TryReadPair("ch-pair", out var r, out var pSnap))
                {
                    Interlocked.Increment(ref droppedReads);
                    continue;
                }
                Interlocked.Increment(ref successfulReads);
                if (r.FrameSequence != pSnap.FrameSequence || r.FrameSequence < lastSeq)
                    Interlocked.Increment(ref mismatches);
                else
                    lastSeq = r.FrameSequence;
            }
        });

        // Simulate 400 frames with an explicit gap between Raw and Processed (mimicking AEC + DSP)
        for (int f = 0; f < 400; f++)
        {
            rawAnalyzer.AnalyzeFrame(frame, true, false, false, null, false, f, -1.0f);
            Thread.SpinWait(400); // simulate AEC/DSP window where raw.FrameSequence == processed.FrameSequence + 1
            procAnalyzer.AnalyzeFrame(frame, true, false, false, true, false, f, -1.0f);
            pairBuffer.PublishFromWriter(rawAnalyzer, procAnalyzer);
        }

        Volatile.Write(ref done, true);
        readerTask.Wait();

        Assert.True(successfulReads > 0);
        Assert.Equal(0, mismatches);
        Assert.Equal(0, droppedReads);
        Assert.True(pairBuffer.TryReadPair("ch-pair", out var finalRaw, out var finalProc));
        Assert.Equal(401L, finalRaw.FrameSequence);
        Assert.Equal(401L, finalProc.FrameSequence);
    }

    private static SmartPickupFrameInput MakePickupInput(
        string id,
        string zoneId,
        bool eligible,
        bool hasSpeech,
        float speechScore,
        MicRole role = MicRole.Table,
        int priority = 50,
        float healthScore = 100.0f) => new()
    {
        ChannelId = id,
        ZoneId = zoneId,
        ZoneName = zoneId,
        MicRole = role,
        Priority = priority,
        IsEligible = eligible,
        IsFaultedOrDisconnected = !eligible,
        RawHasValidSpeech = hasSpeech,
        RawSpeechQualityScore = hasSpeech ? speechScore : 0.0f,
        RawRmsDb = hasSpeech ? -22.0f : -75.0f,
        RawEstimatedSnrDb = hasSpeech ? 20.0f : 0.0f,
        RawSignalHealthScore = healthScore,
        PreAgcRms = hasSpeech ? 0.08f : 0.0005f
    };

    [Fact]
    public void SmartPickup_SilentAndMutedMicsNeverWinSelection()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");

        var frame = new List<SmartPickupFrameInput>
        {
            MakePickupInput("m1", "host-podium", eligible: true, hasSpeech: false, speechScore: 0.0f, role: MicRole.Host),
            MakePickupInput("m2", "table-left", eligible: false, hasSpeech: true, speechScore: 95.0f, role: MicRole.Table)
        };

        for (int i = 0; i < 30; i++)
            coord.ProcessFrame(frame, enabled: true);

        Assert.True(coord.TryGetSnapshot(out var snap));
        Assert.True(snap.Enabled);
        Assert.Equal(PickupSelectionMode.Idle, snap.Mode);
        Assert.Null(snap.PrimaryChannelId);
        Assert.Equal(0L, snap.HandoverCount);
        Assert.Equal(0.0f, coord.GetSmoothedGain("m2"));
    }

    [Fact]
    public void SmartPickup_HostWalkingAcrossThreeMicsHandsOverSmoothlyWithoutPingPong()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("j1");
        coord.RegisterChannel("j2");
        coord.RegisterChannel("j3");

        // Phase 1: Host starts near Jabra 1 (400ms)
        for (int i = 0; i < 40; i++)
        {
            var inputs = new List<SmartPickupFrameInput>
            {
                MakePickupInput("j1", "zone-front", true, true, 85.0f),
                MakePickupInput("j2", "zone-mid", true, true, 52.0f),
                MakePickupInput("j3", "zone-rear", true, false, 0.0f)
            };
            coord.ProcessFrame(inputs, enabled: true);
        }

        Assert.True(coord.TryGetSnapshot(out var s1));
        Assert.Equal("j1", s1.PrimaryChannelId);
        Assert.Equal("zone-front", s1.PrimaryZoneId);
        float j1GainBeforeWalk = coord.GetSmoothedGain("j1");
        float j2GainBeforeWalk = coord.GetSmoothedGain("j2");
        Assert.True(j1GainBeforeWalk > 0.95f);
        Assert.True(j2GainBeforeWalk < 0.15f);

        // Phase 2: Host walks to Jabra 2 (400ms) — Jabra 2 clearly stronger than Jabra 1
        float maxStepDelta = 0.0f;
        float prevJ2Gain = j2GainBeforeWalk;
        for (int i = 0; i < 40; i++)
        {
            var inputs = new List<SmartPickupFrameInput>
            {
                MakePickupInput("j1", "zone-front", true, true, 55.0f),
                MakePickupInput("j2", "zone-mid", true, true, 86.0f),
                MakePickupInput("j3", "zone-rear", true, false, 0.0f)
            };
            coord.ProcessFrame(inputs, enabled: true);
            float g2 = coord.GetSmoothedGain("j2");
            maxStepDelta = MathF.Max(maxStepDelta, MathF.Abs(g2 - prevJ2Gain));
            prevJ2Gain = g2;
        }

        Assert.True(coord.TryGetSnapshot(out var s2));
        Assert.Equal("j2", s2.PrimaryChannelId);
        Assert.Equal("zone-mid", s2.PrimaryZoneId);
        Assert.Equal(HandoverReason.QualityHandover, s2.LastHandoverReason);
        Assert.True(coord.GetSmoothedGain("j2") > 0.90f);
        Assert.True(maxStepDelta < 0.40f, $"Handover gain jumped too abruptly: {maxStepDelta:0.00}");

        // Phase 3: Host walks to Jabra 3 (400ms)
        for (int i = 0; i < 40; i++)
        {
            var inputs = new List<SmartPickupFrameInput>
            {
                MakePickupInput("j1", "zone-front", true, false, 0.0f),
                MakePickupInput("j2", "zone-mid", true, true, 50.0f),
                MakePickupInput("j3", "zone-rear", true, true, 88.0f)
            };
            coord.ProcessFrame(inputs, enabled: true);
        }

        Assert.True(coord.TryGetSnapshot(out var s3));
        Assert.Equal("j3", s3.PrimaryChannelId);
        Assert.Equal("zone-rear", s3.PrimaryZoneId);
        Assert.Equal(3L, s3.HandoverCount); // InitialLock(j1) + j2 + j3
    }

    [Fact]
    public void SmartPickup_HysteresisRejectsBriefNoiseSpikesAndPreventsPingPong()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");

        // Lock m1 for 400ms
        for (int i = 0; i < 40; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("m1", "z1", true, true, 78.0f),
                MakePickupInput("m2", "z2", true, true, 60.0f)
            }, enabled: true);
        }

        // Case A: Small jitter (+5 pts < 8 pt SwitchMarginScore) for 300ms => must NOT switch
        for (int i = 0; i < 30; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("m1", "z1", true, true, 75.0f),
                MakePickupInput("m2", "z2", true, true, 80.0f)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var afterJitter));
        Assert.Equal("m1", afterJitter.PrimaryChannelId);
        Assert.Equal(1L, afterJitter.HandoverCount);

        // Case B: Brief 50ms spike (+20 pts, shorter than 120ms SwitchConfirmMs) => must NOT switch
        for (int i = 0; i < 5; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("m1", "z1", true, true, 70.0f),
                MakePickupInput("m2", "z2", true, true, 92.0f)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var afterSpike));
        Assert.Equal("m1", afterSpike.PrimaryChannelId);
        Assert.Equal(1L, afterSpike.HandoverCount);
    }

    [Fact]
    public void SmartPickup_SimultaneousMultiSpeakerRetainsCoSpeakerWithoutDroppingVoice()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");
        coord.RegisterChannel("m3");

        for (int i = 0; i < 35; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("m1", "z1", true, true, 82.0f),
                MakePickupInput("m2", "z2", true, true, 79.0f), // within CoSpeakerScoreDelta (10) & >= 45
                MakePickupInput("m3", "z3", true, false, 0.0f)
            }, enabled: true);
        }

        Assert.True(coord.TryGetSnapshot(out var snap));
        Assert.Equal(PickupSelectionMode.MultiSpeaker, snap.Mode);
        Assert.Equal("m1", snap.PrimaryChannelId);
        Assert.Equal(1, snap.CoSpeakerCount);

        Assert.True(coord.TryGetChannelDecision("m1", out var d1));
        Assert.True(coord.TryGetChannelDecision("m2", out var d2));
        Assert.True(coord.TryGetChannelDecision("m3", out var d3));

        Assert.Equal(ChannelSelectionRole.Primary, d1.Role);
        Assert.Equal(ChannelSelectionRole.CoSpeaker, d2.Role);
        Assert.Equal(ChannelSelectionRole.Standby, d3.Role);
        Assert.True(d1.SmoothedGain >= 0.40f && d2.SmoothedGain >= 0.40f,
            $"Both simultaneous speakers should remain clearly audible: m1={d1.SmoothedGain:0.00}, m2={d2.SmoothedGain:0.00}");
        Assert.True(d3.SmoothedGain <= 0.12f, $"Silent standby mic should stay attenuated: m3={d3.SmoothedGain:0.00}");
    }

    [Fact]
    public void SmartPickup_ImmediateFailoverWhenPrimaryDisconnectsOrMutes()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");

        // Lock m1 for only 50ms (< 300ms MinHoldMs)
        for (int i = 0; i < 5; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("m1", "z1", true, true, 85.0f),
                MakePickupInput("m2", "z2", true, true, 70.0f)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var before));
        Assert.Equal("m1", before.PrimaryChannelId);

        // Next single frame: m1 disconnects / mutes -> MUST failover immediately without waiting MinHoldMs
        coord.ProcessFrame(new[]
        {
            MakePickupInput("m1", "z1", eligible: false, hasSpeech: false, speechScore: 0.0f),
            MakePickupInput("m2", "z2", eligible: true, hasSpeech: true, speechScore: 70.0f)
        }, enabled: true);

        Assert.True(coord.TryGetSnapshot(out var after));
        Assert.Equal("m2", after.PrimaryChannelId);
        Assert.Equal(PickupSelectionMode.Failover, after.Mode);
        Assert.Equal(HandoverReason.PrimaryFaultFailover, after.LastHandoverReason);
    }

    [Fact]
    public void SmartPickup_AlternatingChallengersMustEachEarnAFullConfirmationWindow()
    {
        var coord = new SmartPickupCoordinator();
        foreach (string id in new[] { "a", "b", "c" })
            coord.RegisterChannel(id);

        void Run(int frames, float a, float b, float c, string expectedPrimary)
        {
            var inputs = new[]
            {
                MakePickupInput("a", "front", true, true, a),
                MakePickupInput("b", "middle", true, true, b),
                MakePickupInput("c", "rear", true, true, c)
            };
            for (int i = 0; i < frames; i++)
            {
                coord.ProcessFrame(inputs, enabled: true);
                Assert.True(coord.TryGetSnapshot(out var snap));
                Assert.Equal(expectedPrimary, snap.PrimaryChannelId);
            }
        }

        Run(31, 90, 55, 55, "a"); // Initial lock plus the 300 ms hold.
        Run(11, 55, 90, 55, "a");
        Run(11, 55, 55, 90, "a");
        Run(11, 55, 90, 55, "a");
        Run(1, 55, 90, 55, "b"); // Only B has led for 120 consecutive ms.
        Run(30, 55, 90, 55, "b");
        Run(11, 55, 55, 90, "b");
        Run(1, 55, 55, 90, "c");
    }

    [Fact]
    public void SmartPickup_PrimaryFaultPromotesActiveCoSpeakerOnTheSameFrame()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");
        var other = MakePickupInput("m2", "z2", true, true, 79);
        coord.ProcessFrame(new[] { MakePickupInput("m1", "z1", true, true, 82), other }, enabled: true);
        Assert.True(coord.TryGetChannelDecision("m2", out var before));
        Assert.Equal(ChannelSelectionRole.CoSpeaker, before.Role);

        coord.ProcessFrame(new[] { MakePickupInput("m1", "z1", false, false, 0), other }, enabled: true);

        Assert.True(coord.TryGetSnapshot(out var snap));
        Assert.Equal("m2", snap.PrimaryChannelId);
        Assert.Equal(HandoverReason.PrimaryFaultFailover, snap.LastHandoverReason);
        Assert.Equal(0, snap.CoSpeakerCount);
        Assert.True(coord.TryGetChannelDecision("m1", out var failed));
        Assert.Equal(ChannelSelectionRole.Inactive, failed.Role);
        Assert.Equal(0f, failed.TargetGain);
        Assert.True(coord.TryGetChannelDecision("m2", out var promoted));
        Assert.Equal(ChannelSelectionRole.Primary, promoted.Role);
        Assert.Equal(1f, promoted.TargetGain);
        Assert.True(promoted.SmoothedGain > before.SmoothedGain && promoted.SmoothedGain < 1f);
    }

    [Fact]
    public void SmartPickup_SilenceReleasesPrimaryAndDecaysToStandbyFloor()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");
        var quiet = MakePickupInput("m2", "z2", true, false, 0);
        coord.ProcessFrame(new[] { MakePickupInput("m1", "z1", true, true, 85), quiet }, enabled: true);
        var silence = new[] { MakePickupInput("m1", "z1", true, false, 0), quiet };
        for (int i = 0; i < 44; i++)
            coord.ProcessFrame(silence, enabled: true);
        Assert.True(coord.TryGetSnapshot(out var held));
        Assert.Equal("m1", held.PrimaryChannelId);

        coord.ProcessFrame(silence, enabled: true); // 450 ms of silence.
        Assert.True(coord.TryGetSnapshot(out var released));
        Assert.Equal(PickupSelectionMode.Idle, released.Mode);
        Assert.Equal(HandoverReason.PrimarySilentRelease, released.LastHandoverReason);
        Assert.True(coord.TryGetChannelDecision("m1", out var first));
        float floor = coord.Options.StandbyFloorGain;
        Assert.Equal(floor, first.TargetGain);
        Assert.True(first.SmoothedGain > floor && first.SmoothedGain < 1f);

        float previous = first.SmoothedGain;
        for (int i = 0; i < 100; i++)
        {
            coord.ProcessFrame(silence, enabled: true);
            Assert.True(coord.TryGetChannelDecision("m1", out var current));
            Assert.True(float.IsFinite(current.SmoothedGain));
            Assert.InRange(current.SmoothedGain, floor, previous);
            previous = current.SmoothedGain;
        }
        Assert.Equal(floor, previous, 4);
    }

    [Theory]
    [InlineData(300, 290)] // Minimum hold is the last gate.
    [InlineData(0, 110)]   // Only the 120 ms confirmation window applies.
    public void SmartPickup_LongSilentGapResetsHandoverTimers(double minHoldMs, double beforeSwitchMs)
    {
        var coord = new SmartPickupCoordinator(new SmartPickupOptions { MinHoldMs = minHoldMs });
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");
        var first = new[] { MakePickupInput("m1", "z1", true, true, 85), MakePickupInput("m2", "z2", true, true, 55) };
        var second = new[] { MakePickupInput("m1", "z1", true, true, 55), MakePickupInput("m2", "z2", true, true, 85) };
        var silence = new[] { MakePickupInput("m1", "z1", true, false, 0), MakePickupInput("m2", "z2", true, false, 0) };
        coord.ProcessFrame(first, enabled: true);
        coord.ProcessFrame(second, enabled: true, frameDurationMs: 110);
        coord.ProcessFrame(silence, enabled: true, frameDurationMs: 60_000);
        Assert.True(coord.TryGetSnapshot(out var idle));
        Assert.Equal(PickupSelectionMode.Idle, idle.Mode);

        coord.ProcessFrame(first, enabled: true);
        coord.ProcessFrame(second, enabled: true, frameDurationMs: beforeSwitchMs);
        Assert.True(coord.TryGetSnapshot(out var held));
        Assert.Equal("m1", held.PrimaryChannelId);
        coord.ProcessFrame(second, enabled: true);
        Assert.True(coord.TryGetSnapshot(out var switched));
        Assert.Equal("m2", switched.PrimaryChannelId);
    }

    [Fact]
    public void SmartPickup_HostRoleBonusPrefersHostDuringEqualSpeechButAllowsWalkHandover()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("host");
        coord.RegisterChannel("table");

        // Equal raw speech quality (76 vs 76): Host (+6 bonus) wins
        for (int i = 0; i < 40; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("host", "podium", true, true, 76.0f, role: MicRole.Host),
                MakePickupInput("table", "table-1", true, true, 76.0f, role: MicRole.Table)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var sTie));
        Assert.Equal("host", sTie.PrimaryChannelId);

        // Host clearly dominant over room crosstalk -> HostTracking mode
        for (int i = 0; i < 5; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("host", "podium", true, true, 80.0f, role: MicRole.Host),
                MakePickupInput("table", "table-1", true, true, 60.0f, role: MicRole.Table)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var sHost));
        Assert.Equal("host", sHost.PrimaryChannelId);
        Assert.Equal(PickupSelectionMode.HostTracking, sHost.Mode);

        // Host walks away from podium to table-1: table raw quality jumps to 90 vs podium 65 -> must hand over
        for (int i = 0; i < 30; i++)
        {
            coord.ProcessFrame(new[]
            {
                MakePickupInput("host", "podium", true, true, 65.0f, role: MicRole.Host),
                MakePickupInput("table", "table-1", true, true, 90.0f, role: MicRole.Table)
            }, enabled: true);
        }
        Assert.True(coord.TryGetSnapshot(out var sWalk));
        Assert.Equal("table", sWalk.PrimaryChannelId);
        Assert.Equal("table-1", sWalk.PrimaryZoneId);
    }

    [Fact]
    public void SmartPickup_ConcurrentSeqLockSnapshotReadsAreConsistent()
    {
        var coord = new SmartPickupCoordinator();
        coord.RegisterChannel("m1");
        coord.RegisterChannel("m2");

        var inputs = new List<SmartPickupFrameInput>
        {
            MakePickupInput("m1", "z1", true, true, 82.0f),
            MakePickupInput("m2", "z2", true, false, 0.0f)
        };
        coord.ProcessFrame(inputs, enabled: true);

        bool done = false;
        int errors = 0;
        int reads = 0;

        var reader = Task.Run(() =>
        {
            long lastSeq = 0;
            while (!Volatile.Read(ref done))
            {
                if (coord.TryGetSnapshot(out var snap))
                {
                    Interlocked.Increment(ref reads);
                    if (snap.FrameSequence < lastSeq)
                        Interlocked.Increment(ref errors);
                    else
                        lastSeq = snap.FrameSequence;
                }
            }
        });

        for (int f = 0; f < 500; f++)
        {
            inputs[0] = MakePickupInput("m1", "z1", true, (f % 40) < 25, 82.0f);
            inputs[1] = MakePickupInput("m2", "z2", true, (f % 40) >= 20, 88.0f);
            coord.ProcessFrame(inputs, enabled: true);
        }

        Volatile.Write(ref done, true);
        reader.Wait();

        Assert.True(reads > 0);
        Assert.Equal(0, errors);
        Assert.True(coord.TryGetSnapshot(out var finalSnap));
        Assert.Equal(501L, finalSnap.FrameSequence);
    }
}
