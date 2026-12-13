using System.IO;
using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using NAudio.Wave;

namespace ConfAudioHub.Services;

/// <summary>
/// Records per-speaker isolated 48kHz 16-bit mono WAV tracks plus remote conference audio
/// and the mixed master track into a timestamped session folder.
/// v0.6.0 stability upgrades:
/// - Pre-start free disk space check (>= 100 MB).
/// - Dedicated background I/O thread with pooled PCM buffers so MixLoop never blocks on disk or crashes on disk-full.
/// - Writes `session_manifest.json` immediately on Start (atomic temp-file swap) and flushes WAV + `speech_segments.json` every 5s.
/// </summary>
public sealed class MultitrackRecorder : IDisposable
{
    private const int FlushIntervalFrames = 500; // 500 * 10ms = 5 seconds
    private const int SilenceMergeMs = 350;      // merge brief pauses < 350ms within same utterance
    private const int MaxQueuedItems = 4096;     // bounded backlog to prevent unbounded RAM if disk stalls
    private const long MinFreeDiskBytes = 100L * 1024 * 1024; // 100 MB minimum free space

    private static readonly JsonSerializerOptions PrettyJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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

    private readonly struct WriteWorkItem
    {
        public string Key { get; init; }
        public byte[] Buffer { get; init; }
        public int ByteCount { get; init; }
    }

    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, WaveFileWriter> _writers = new();
    private readonly ConcurrentDictionary<string, VadTracker> _vadTrackers = new();
    private readonly List<object> _trackManifest = new();
    private readonly List<SpeechSegment> _segments = new();

    private readonly ConcurrentQueue<WriteWorkItem> _writeQueue = new();
    private readonly ConcurrentBag<byte[]> _bufferPool = new();
    private readonly AutoResetEvent _dataReady = new(false);

    private Thread? _ioThread;
    private string? _sessionDir;
    private DateTime _startedUtc;
    private volatile bool _isRecording;
    private int _queuedCount;
    private int _framesSinceFlush;
    private int _nextTrackIndex;
    private long _masterFramesRecorded;

    public event Action<string>? RecordingFaulted;

    public bool IsRecording => _isRecording;
    public string? LastSessionDirectory => _sessionDir;
    public string? LastError { get; private set; }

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

            EnsureSufficientDiskSpace(baseDir);

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _sessionDir = Path.Combine(baseDir, $"Meeting_{stamp}");
            Directory.CreateDirectory(_sessionDir);

            _trackManifest.Clear();
            _writers.Clear();
            _vadTrackers.Clear();
            _segments.Clear();
            while (_writeQueue.TryDequeue(out var stale))
                ReturnBuffer(stale.Buffer);
            Interlocked.Exchange(ref _queuedCount, 0);
            _framesSinceFlush = 0;
            Interlocked.Exchange(ref _masterFramesRecorded, 0);
            LastError = null;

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
            _nextTrackIndex = idx;

            _startedUtc = DateTime.UtcNow;
            _isRecording = true;

            // Crash-safe: persist initial manifest and empty timeline immediately on Start
            PersistManifestLocked(stoppedAtLocal: null);
            PersistSegmentsLocked();

            _ioThread = new Thread(WriterLoop)
            {
                Name = "ConfAudioHub-RecorderIO",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _ioThread.Start();

            return _sessionDir;
        }
    }

    private static void EnsureSufficientDiskSpace(string baseDir)
    {
        try
        {
            string fullPath = Path.GetFullPath(baseDir);
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < MinFreeDiskBytes)
            {
                double freeMb = drive.AvailableFreeSpace / (1024.0 * 1024.0);
                throw new InvalidOperationException($"录音目录所在磁盘剩余空间不足（仅剩 {freeMb:0.0} MB，至少需要 100 MB），请清理磁盘后再开始录制。");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Ignore DriveInfo query errors on non-standard filesystems
        }
    }

    private void CreateTrack(string key, string fileName, string speakerLabel, WaveFormat format)
    {
        if (_sessionDir is null) return;
        string fullPath = Path.Combine(_sessionDir, fileName);
        _writers[key] = new WaveFileWriter(fullPath, format);
        _trackManifest.Add(new { key, file = fileName, speaker = speakerLabel });
    }

    /// <summary>
    /// Dynamically adds a newly connected channel mid-recording and pads leading silence
    /// to match the master timeline so all WAV tracks remain sample-aligned.
    /// </summary>
    public void EnsureTrack(string channelId, string label)
    {
        if (!_isRecording || string.IsNullOrWhiteSpace(channelId)) return;
        if (_writers.ContainsKey(channelId)) return;

        lock (_sync)
        {
            if (!_isRecording || _sessionDir is null || _writers.ContainsKey(channelId)) return;
            try
            {
                int idx = _nextTrackIndex++;
                string safe = SanitizeFileName(string.IsNullOrWhiteSpace(label) ? $"参会者{idx}" : label);
                string fileName = $"{idx:00}_{safe}.wav";
                string fullPath = Path.Combine(_sessionDir, fileName);
                var writer = new WaveFileWriter(fullPath, new WaveFormat(48000, 16, 1));

                long framesToPad = Interlocked.Read(ref _masterFramesRecorded);
                if (framesToPad > 0)
                {
                    // 480 samples * 2 bytes = 960 bytes per 10ms frame
                    long totalSilentBytes = framesToPad * 960L;
                    byte[] zeroChunk = new byte[9600]; // 100ms chunk
                    while (totalSilentBytes > 0)
                    {
                        int toWrite = (int)Math.Min(zeroChunk.Length, totalSilentBytes);
                        writer.Write(zeroChunk, 0, toWrite);
                        totalSilentBytes -= toWrite;
                    }
                }

                _vadTrackers[channelId] = new VadTracker { ChannelId = channelId, Speaker = label };
                _trackManifest.Add(new { key = channelId, file = fileName, speaker = label });
                _writers[channelId] = writer;
                PersistManifestLocked(stoppedAtLocal: null);
            }
            catch { }
        }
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

    /// <summary>
    /// Non-blocking enqueue from MixLoop (never stalls real-time audio on disk I/O).
    /// </summary>
    public void WriteTrackFrame(string key, ReadOnlySpan<float> monoFloatFrame)
    {
        if (!_isRecording) return;
        if (!_writers.ContainsKey(key)) return;
        if (Volatile.Read(ref _queuedCount) >= MaxQueuedItems) return;

        int byteCount = monoFloatFrame.Length * 2;
        byte[] buf = RentBuffer(byteCount);
        for (int i = 0; i < monoFloatFrame.Length; i++)
        {
            short pcm = (short)Math.Clamp(monoFloatFrame[i] * 32767.0f, -32768.0f, 32767.0f);
            buf[i * 2] = (byte)(pcm & 0xFF);
            buf[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
        }

        if (key == "__master__")
            Interlocked.Increment(ref _masterFramesRecorded);

        _writeQueue.Enqueue(new WriteWorkItem { Key = key, Buffer = buf, ByteCount = byteCount });
        Interlocked.Increment(ref _queuedCount);
        _dataReady.Set();
    }

    private void WriterLoop()
    {
        while (true)
        {
            bool drainedAny = false;
            while (_writeQueue.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _queuedCount);
                drainedAny = true;
                try
                {
                    if (_writers.TryGetValue(item.Key, out var writer))
                    {
                        writer.Write(item.Buffer, 0, item.ByteCount);
                        if (item.Key == "__master__" && ++_framesSinceFlush >= FlushIntervalFrames)
                        {
                            _framesSinceFlush = 0;
                            foreach (var w in _writers.Values)
                                w.Flush();
                            lock (_sync)
                                PersistSegmentsLocked();
                        }
                    }
                }
                catch (Exception ex)
                {
                    HandleIoFault(ex);
                    ReturnBuffer(item.Buffer);
                    return;
                }
                finally
                {
                    ReturnBuffer(item.Buffer);
                }
            }

            if (!_isRecording)
                break;

            if (!drainedAny)
                _dataReady.WaitOne(25);
        }
    }

    private void HandleIoFault(Exception ex)
    {
        string msg = $"录音写盘失败已自动停止录制（不影响会议通话）：{ex.Message}";
        LastError = msg;
        _isRecording = false;

        lock (_sync)
        {
            foreach (var writer in _writers.Values)
            {
                try { writer.Dispose(); } catch { }
            }
            _writers.Clear();
            while (_writeQueue.TryDequeue(out var stale))
                ReturnBuffer(stale.Buffer);
            Interlocked.Exchange(ref _queuedCount, 0);
        }

        try { RecordingFaulted?.Invoke(msg); } catch { }
    }

    public string? Stop()
    {
        Thread? threadToJoin;
        lock (_sync)
        {
            if (!_isRecording && _ioThread is null) return _sessionDir;
            _isRecording = false;
            threadToJoin = _ioThread;
            _ioThread = null;
        }

        _dataReady.Set();
        if (threadToJoin is not null && threadToJoin != Thread.CurrentThread)
        {
            try { threadToJoin.Join(3000); } catch { }
        }

        lock (_sync)
        {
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

            while (_writeQueue.TryDequeue(out var stale))
                ReturnBuffer(stale.Buffer);
            Interlocked.Exchange(ref _queuedCount, 0);

            PersistManifestLocked(stoppedAtLocal: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            PersistSegmentsLocked();

            return _sessionDir;
        }
    }

    private byte[] RentBuffer(int minLength)
    {
        while (_bufferPool.TryTake(out var buf))
        {
            if (buf.Length >= minLength)
                return buf;
        }
        return new byte[Math.Max(960, minLength)];
    }

    private void ReturnBuffer(byte[] buf)
    {
        if (_bufferPool.Count < 256)
            _bufferPool.Add(buf);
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

    public void Dispose()
    {
        Stop();
        _dataReady.Dispose();
    }
}
