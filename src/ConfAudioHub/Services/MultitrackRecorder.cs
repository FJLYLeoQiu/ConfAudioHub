using System.IO;
using System.Collections.Concurrent;
using System.Text.Json;
using NAudio.Wave;

namespace ConfAudioHub.Services;

/// <summary>
/// Records per-speaker isolated 48kHz 16-bit mono WAV tracks plus remote conference audio
/// and the mixed master track into a timestamped session folder.
/// v0.6.0 crash-safe upgrades:
/// - Writes `session_manifest.json` immediately on Start (atomic temp-file swap).
/// - Periodically flushes WAV headers AND atomically persists `speech_segments.json` every 5s
///   so unexpected power-off/crash preserves audio, participant manifest, and VAD timeline.
/// </summary>
public sealed class MultitrackRecorder : IDisposable
{
    private const int FlushIntervalFrames = 500; // 500 * 10ms = 5 seconds
    private const int SilenceMergeMs = 350;      // merge brief pauses < 350ms within same utterance

    private static readonly JsonSerializerOptions PrettyJsonOpts = new() { WriteIndented = true };

    private sealed class VadTracker
    {
        public string ChannelId { get; init; } = string.Empty;
        public string Speaker { get; set; } = string.Empty;
        public bool IsSpeaking { get; set; }
        public long SegmentStartMs { get; set; }
        public long LastVoiceMs { get; set; }
    }

    public sealed record SpeechSegment(
        string ChannelId,
        string Speaker,
        long StartMs,
        long EndMs,
        long DurationMs
    );

    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, WaveFileWriter> _writers = new();
    private readonly ConcurrentDictionary<string, VadTracker> _vadTrackers = new();
    private readonly List<object> _trackManifest = new();
    private readonly List<SpeechSegment> _segments = new();

    private byte[] _pcmScratch = new byte[960]; // Reused 480-sample PCM16 buffer (zero GC per 10ms frame)
    private string? _sessionDir;
    private DateTime _startedUtc;
    private volatile bool _isRecording;
    private int _framesSinceFlush;

    public bool IsRecording => _isRecording;
    public string? LastSessionDirectory => _sessionDir;

    public string DurationText =>
        _isRecording ? (DateTime.UtcNow - _startedUtc).ToString(@"hh\:mm\:ss") : "00:00:00";

    public string Start(IReadOnlyList<(string ChannelId, string Label)> activeChannels, string? customBaseDir = null)
    {
        lock (_sync)
        {
            if (_isRecording && _sessionDir is not null)
                return _sessionDir;

            string baseDir = string.IsNullOrWhiteSpace(customBaseDir)
                ? Path.Combine(AppContext.BaseDirectory, "Recordings")
                : customBaseDir;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _sessionDir = Path.Combine(baseDir, $"Meeting_{stamp}");
            Directory.CreateDirectory(_sessionDir);

            _trackManifest.Clear();
            _writers.Clear();
            _vadTrackers.Clear();
            _segments.Clear();
            _framesSinceFlush = 0;

            var wavFormat = new WaveFormat(48000, 16, 1);

            CreateTrack("__remote__", "00_远端会议.wav", "远端会议声音", wavFormat);
            CreateTrack("__master__", "99_混音总轨.wav", "会议混音总轨", wavFormat);
            _vadTrackers["__remote__"] = new VadTracker { ChannelId = "__remote__", Speaker = "远端参会人" };

            int idx = 1;
            foreach (var (chId, label) in activeChannels)
            {
                string safe = SanitizeFileName(string.IsNullOrWhiteSpace(label) ? $"参会者{idx}" : label);
                string fileName = $"{idx:00}_{safe}.wav";
                CreateTrack(chId, fileName, label, wavFormat);
                _vadTrackers[chId] = new VadTracker { ChannelId = chId, Speaker = label };
                idx++;
            }

            _startedUtc = DateTime.UtcNow;
            _isRecording = true;

            // Crash-safe: persist initial manifest and empty timeline immediately on Start
            PersistManifestLocked(stoppedAtLocal: null);
            PersistSegmentsLocked();

            return _sessionDir;
        }
    }

    private void CreateTrack(string key, string fileName, string speakerLabel, WaveFormat format)
    {
        if (_sessionDir is null) return;
        string fullPath = Path.Combine(_sessionDir, fileName);
        _writers[key] = new WaveFileWriter(fullPath, format);
        _trackManifest.Add(new { key, file = fileName, speaker = speakerLabel });
    }

    public void UpdateVadState(string key, string speakerLabel, bool voiceActive)
    {
        if (!_isRecording) return;
        if (!_vadTrackers.TryGetValue(key, out var tracker)) return;

        long nowMs = Math.Max(0, (long)(DateTime.UtcNow - _startedUtc).TotalMilliseconds);
        lock (_sync)
        {
            if (!_isRecording) return;
            tracker.Speaker = speakerLabel;

            if (voiceActive)
            {
                if (!tracker.IsSpeaking)
                {
                    tracker.IsSpeaking = true;
                    tracker.SegmentStartMs = nowMs;
                }
                tracker.LastVoiceMs = nowMs;
            }
            else if (tracker.IsSpeaking && (nowMs - tracker.LastVoiceMs) >= SilenceMergeMs)
            {
                CloseTrackerSegment(tracker, tracker.LastVoiceMs);
            }
        }
    }

    private void CloseTrackerSegment(VadTracker tracker, long endMs)
    {
        tracker.IsSpeaking = false;
        long dur = endMs - tracker.SegmentStartMs;
        if (dur >= 180)
        {
            _segments.Add(new SpeechSegment(tracker.ChannelId, tracker.Speaker, tracker.SegmentStartMs, endMs, dur));
        }
    }

    public void WriteTrackFrame(string key, ReadOnlySpan<float> monoFloatFrame)
    {
        if (!_isRecording) return;
        if (!_writers.TryGetValue(key, out var writer)) return;

        int byteCount = monoFloatFrame.Length * 2;
        lock (_sync)
        {
            if (!_isRecording || !_writers.ContainsKey(key)) return;
            if (_pcmScratch.Length < byteCount)
                _pcmScratch = new byte[byteCount];

            for (int i = 0; i < monoFloatFrame.Length; i++)
            {
                short pcm = (short)Math.Clamp(monoFloatFrame[i] * 32767.0f, -32768.0f, 32767.0f);
                _pcmScratch[i * 2] = (byte)(pcm & 0xFF);
                _pcmScratch[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
            }

            writer.Write(_pcmScratch, 0, byteCount);
            if (key == "__master__" && ++_framesSinceFlush >= FlushIntervalFrames)
            {
                _framesSinceFlush = 0;
                foreach (var w in _writers.Values)
                {
                    try { w.Flush(); } catch { }
                }
                PersistSegmentsLocked();
            }
        }
    }

    public string? Stop()
    {
        lock (_sync)
        {
            if (!_isRecording) return _sessionDir;
            _isRecording = false;

            long endMs = Math.Max(0, (long)(DateTime.UtcNow - _startedUtc).TotalMilliseconds);
            foreach (var tracker in _vadTrackers.Values)
            {
                if (tracker.IsSpeaking)
                    CloseTrackerSegment(tracker, endMs);
            }

            foreach (var writer in _writers.Values)
            {
                try { writer.Flush(); writer.Dispose(); } catch { }
            }
            _writers.Clear();

            PersistManifestLocked(stoppedAtLocal: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            PersistSegmentsLocked();

            return _sessionDir;
        }
    }

    private void PersistManifestLocked(string? stoppedAtLocal)
    {
        if (_sessionDir is null) return;
        try
        {
            var manifest = new
            {
                startedAtLocal = _startedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                stoppedAtLocal = stoppedAtLocal ?? "in-progress",
                sampleRate = 48000,
                channels = 1,
                bitDepth = 16,
                crashSafeFlushSeconds = 5,
                tracks = _trackManifest
            };
            WriteJsonAtomic(Path.Combine(_sessionDir, "session_manifest.json"), manifest);
        }
        catch { }
    }

    private void PersistSegmentsLocked()
    {
        if (_sessionDir is null) return;
        try
        {
            var sortedSegments = _segments.OrderBy(s => s.StartMs).ToList();
            WriteJsonAtomic(Path.Combine(_sessionDir, "speech_segments.json"), sortedSegments);
        }
        catch { }
    }

    private static void WriteJsonAtomic(string targetPath, object payload)
    {
        string tmpPath = targetPath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(payload, PrettyJsonOpts));
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Track" : (cleaned.Length > 28 ? cleaned[..28] : cleaned);
    }

    public void Dispose() => Stop();
}
