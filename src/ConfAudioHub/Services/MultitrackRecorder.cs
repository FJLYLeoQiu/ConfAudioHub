using System.IO;
using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using NAudio.Wave;

namespace ConfAudioHub.Services;

public enum RecorderState
{
    Stopped,
    Recording,
    Stopping,
    Faulted
}

/// <summary>
/// Records per-speaker isolated 48kHz 16-bit mono WAV tracks plus remote conference audio,
/// local conference uplink mix, and full conference mix (local + remote) into a collision-proof
/// timestamped session folder under %LocalAppData%\ConfAudioHub\Recordings.
/// v0.6.1 reliability upgrades:
/// - Explicit state machine (Stopped / Recording / Stopping / Faulted) and per-session isolated context.
/// - Zero-blocking real-time audio path: audio thread never waits on disk I/O (snapshot-then-write JSON
///   outside VadSync; dynamic track creation & silence padding execute asynchronously on WriterLoop).
/// - Single-owner I/O thread writer disposal eliminates Stop() vs WriterLoop race conditions.
/// - Per-track dropped-frame counters, high-watermark warnings, auto-stop on sustained drops, and manifest diagnostics.
/// - Startup scan and RIFF/data header repair helper for incomplete (`in-progress`) sessions left by crashes.
/// </summary>
public sealed class MultitrackRecorder : IDisposable
{
    private const int FlushIntervalFrames = 500; // 500 * 10ms = 5 seconds
    private const int SilenceMergeMs = 350;      // merge brief pauses < 350ms within same utterance
    private const int MaxQueuedItems = 4096;     // bounded backlog to prevent unbounded RAM if disk stalls
    private const int HighWatermarkItems = 3072; // 75% queue warning threshold
    private const int MaxConsecutiveDrops = 50;  // 50 dropped frames -> fault & auto-stop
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

    private enum WorkItemKind : byte
    {
        WritePcm = 0,
        AddTrack = 1
    }

    private readonly struct WriteWorkItem
    {
        public WorkItemKind Kind { get; init; }
        public string Key { get; init; }
        public byte[]? Buffer { get; init; }
        public int ByteCount { get; init; }
        public string? Label { get; init; }
        public long PadFrames { get; init; }
    }

    /// <summary>
    /// Isolated mutable state for a single recording session so a new session can never collide
    /// with a still-draining or faulted previous session.
    /// VadSync is strictly memory-only (microsecond hold) — NEVER held during disk I/O.
    /// Writers dictionary is owned exclusively by WriterLoop after Start().
    /// </summary>
    private sealed class RecordingSession
    {
        public readonly object VadSync = new();
        public readonly ConcurrentDictionary<string, byte> KnownTrackKeys = new();
        public readonly Dictionary<string, WaveFileWriter> Writers = new(); // WriterLoop-exclusive after Start()
        public readonly ConcurrentDictionary<string, VadTracker> VadTrackers = new();
        public readonly ConcurrentDictionary<string, long> DroppedFramesByTrack = new();
        public readonly List<object> TrackManifest = new();
        public readonly List<SpeechSegment> Segments = new();
        public readonly List<string> Warnings = new();
        public readonly ConcurrentQueue<WriteWorkItem> WriteQueue = new();
        public readonly AutoResetEvent DataReady = new(false);

        public string SessionDir { get; init; } = string.Empty;
        public DateTime StartedUtc { get; init; }
        public Thread? IoThread { get; set; }
        public volatile bool AcceptingWrites = true;
        public volatile bool HighWatermarkWarned;
        public int QueuedCount;
        public int FramesSinceFlush;
        public int NextTrackIndex;
        public long MasterFramesRecorded;
        public long TotalDroppedFrames;
        public int ConsecutiveDroppedFrames;
    }

    private readonly object _lifecycleSync = new();
    private readonly ConcurrentBag<byte[]> _bufferPool = new();

    private volatile RecordingSession? _activeSession;
    private volatile RecorderState _state = RecorderState.Stopped;
    private string? _lastSessionDir;

    public event Action<string>? RecordingFaulted;
    public event Action<string>? RecordingWarning;

    public RecorderState State => _state;
    public bool IsRecording => _state == RecorderState.Recording;
    public string? LastSessionDirectory => _lastSessionDir;
    public string? LastError { get; private set; }
    public long CurrentDroppedFrames => _activeSession is { } s ? Interlocked.Read(ref s.TotalDroppedFrames) : 0;
    public int CurrentQueueDepth => _activeSession is { } s ? Volatile.Read(ref s.QueuedCount) : 0;

    public static string DefaultRecordingsBaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ConfAudioHub", "Recordings");

    public string DurationText =>
        _state == RecorderState.Recording && _activeSession is { } s
            ? (DateTime.UtcNow - s.StartedUtc).ToString(@"hh\:mm\:ss")
            : "00:00:00";

    public static List<string> FindIncompleteSessions(string? customBaseDir = null)
    {
        var result = new List<string>();
        string baseDir = string.IsNullOrWhiteSpace(customBaseDir) ? DefaultRecordingsBaseDir : customBaseDir;
        if (!Directory.Exists(baseDir)) return result;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(baseDir, "Meeting_*").OrderByDescending(d => d).Take(20))
            {
                string manifestPath = Path.Combine(dir, "session_manifest.json");
                if (!File.Exists(manifestPath)) continue;
                try
                {
                    string txt = File.ReadAllText(manifestPath);
                    if (txt.Contains("\"stoppedAtLocal\": \"in-progress\"", StringComparison.Ordinal))
                        result.Add(dir);
                }
                catch { }
            }
        }
        catch { }

        return result;
    }

    /// <summary>
    /// Repairs RIFF and data chunk sizes in unclosed 16-bit PCM WAV files left by an unexpected crash,
    /// and marks session_manifest.json as recovered. Returns the number of WAV files repaired.
    /// </summary>
    public static int RepairIncompleteSession(string sessionDir)
    {
        if (string.IsNullOrWhiteSpace(sessionDir) || !Directory.Exists(sessionDir))
            return 0;

        int repairedCount = 0;
        foreach (var wavPath in Directory.EnumerateFiles(sessionDir, "*.wav"))
        {
            try
            {
                using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (fs.Length < 44) continue;

                byte[] header = new byte[44];
                fs.ReadExactly(header, 0, 44);
                // Verify standard RIFF / WAVE / data header written by NAudio WaveFileWriter
                if (header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F' ||
                    header[8] != 'W' || header[9] != 'A' || header[10] != 'V' || header[11] != 'E' ||
                    header[36] != 'd' || header[37] != 'a' || header[38] != 't' || header[39] != 'a')
                {
                    continue;
                }

                long fileLen = fs.Length;
                // Align PCM data length to 2-byte 16-bit sample boundary
                long pcmLen = Math.Max(0, fileLen - 44);
                if ((pcmLen & 1L) != 0)
                {
                    pcmLen -= 1;
                    fs.SetLength(44 + pcmLen);
                    fileLen = 44 + pcmLen;
                }

                uint expectedRiffSize = (uint)Math.Min(uint.MaxValue, fileLen - 8);
                uint expectedDataSize = (uint)Math.Min(uint.MaxValue, pcmLen);
                uint currentRiffSize = BitConverter.ToUInt32(header, 4);
                uint currentDataSize = BitConverter.ToUInt32(header, 40);

                if (currentRiffSize != expectedRiffSize || currentDataSize != expectedDataSize)
                {
                    fs.Position = 4;
                    fs.Write(BitConverter.GetBytes(expectedRiffSize), 0, 4);
                    fs.Position = 40;
                    fs.Write(BitConverter.GetBytes(expectedDataSize), 0, 4);
                    fs.Flush();
                    repairedCount++;
                }
            }
            catch { }
        }

        string manifestPath = Path.Combine(sessionDir, "session_manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                string txt = File.ReadAllText(manifestPath);
                if (txt.Contains("\"stoppedAtLocal\": \"in-progress\"", StringComparison.Ordinal))
                {
                    string replaced = txt.Replace(
                        "\"stoppedAtLocal\": \"in-progress\"",
                        $"\"stoppedAtLocal\": \"recovered@{DateTime.Now:yyyy-MM-dd HH:mm:ss}\"",
                        StringComparison.Ordinal);
                    string tmp = manifestPath + ".tmp";
                    File.WriteAllText(tmp, replaced);
                    File.Move(tmp, manifestPath, overwrite: true);
                }
            }
            catch { }
        }

        return repairedCount;
    }

    public string Start(IReadOnlyList<(string ChannelId, string Label)> activeChannels, string? customBaseDir = null)
    {
        lock (_lifecycleSync)
        {
            if (_state == RecorderState.Recording && _activeSession is not null)
                return _activeSession.SessionDir;

            if (_state == RecorderState.Stopping)
                throw new InvalidOperationException("上一轮录音正在落盘收尾，请稍候几秒后再开始新录制。");

            string baseDir = string.IsNullOrWhiteSpace(customBaseDir)
                ? DefaultRecordingsBaseDir
                : customBaseDir;

            EnsureSufficientDiskSpace(baseDir);

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string uniqueSuffix = Guid.NewGuid().ToString("N")[..4];
            string sessionDir = Path.Combine(baseDir, $"Meeting_{stamp}_{uniqueSuffix}");
            Directory.CreateDirectory(sessionDir);

            var session = new RecordingSession
            {
                SessionDir = sessionDir,
                StartedUtc = DateTime.UtcNow
            };
            LastError = null;

            var wavFormat = new WaveFormat(48000, 16, 1);

            CreateTrackOnStartup(session, "__remote__", "00_远端会议.wav", "远端会议声音", wavFormat);
            CreateTrackOnStartup(session, "__fullmix__", "98_完整会议混音.wav", "完整会议混音（本地上行 + 远端回传）", wavFormat);
            CreateTrackOnStartup(session, "__master__", "99_本地上行混音.wav", "本地上行混音（送往会议软件）", wavFormat);
            session.VadTrackers["__remote__"] = new VadTracker { ChannelId = "__remote__", Speaker = "远端参会人" };

            int idx = 1;
            foreach (var (chId, label) in activeChannels)
            {
                string safe = SanitizeFileName(string.IsNullOrWhiteSpace(label) ? $"参会者{idx}" : label);
                string fileName = $"{idx:00}_{safe}.wav";
                CreateTrackOnStartup(session, chId, fileName, label, wavFormat);
                session.VadTrackers[chId] = new VadTracker { ChannelId = chId, Speaker = label };
                idx++;
            }
            session.NextTrackIndex = idx;

            _activeSession = session;
            _lastSessionDir = sessionDir;
            _state = RecorderState.Recording;

            // Crash-safe: persist initial manifest and empty timeline immediately on Start
            PersistManifestSnapshot(session, stoppedAtLocal: null);
            PersistSegmentsSnapshot(session);

            var ioThread = new Thread(() => WriterLoop(session))
            {
                Name = $"ConfAudioHub-RecorderIO-{uniqueSuffix}",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            session.IoThread = ioThread;
            ioThread.Start();

            return sessionDir;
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

    private static void CreateTrackOnStartup(RecordingSession session, string key, string fileName, string speakerLabel, WaveFormat format)
    {
        string fullPath = Path.Combine(session.SessionDir, fileName);
        session.Writers[key] = new WaveFileWriter(fullPath, format);
        session.KnownTrackKeys[key] = 1;
        session.TrackManifest.Add(new { key, file = fileName, speaker = speakerLabel });
    }

    /// <summary>
    /// Non-blocking dynamic track registration mid-recording.
    /// Enqueues an AddTrack task into the FIFO WriteQueue so file creation, silence padding,
    /// and manifest persistence execute strictly on the background WriterLoop without blocking audio.
    /// </summary>
    public void EnsureTrack(string channelId, string label)
    {
        var session = _activeSession;
        if (session is null || _state != RecorderState.Recording || !session.AcceptingWrites || string.IsNullOrWhiteSpace(channelId))
            return;

        if (!session.KnownTrackKeys.TryAdd(channelId, 1))
            return;

        long framesToPad = Interlocked.Read(ref session.MasterFramesRecorded);
        session.VadTrackers[channelId] = new VadTracker { ChannelId = channelId, Speaker = label };
        session.WriteQueue.Enqueue(new WriteWorkItem
        {
            Kind = WorkItemKind.AddTrack,
            Key = channelId,
            Label = label,
            PadFrames = framesToPad
        });
        Interlocked.Increment(ref session.QueuedCount);
        session.DataReady.Set();
    }

    /// <summary>
    /// Memory-only VAD state update (microsecond lock, never blocked by disk I/O).
    /// </summary>
    public void UpdateVadState(string key, string speakerLabel, bool voiceActive)
    {
        var session = _activeSession;
        if (session is null || _state != RecorderState.Recording || !session.AcceptingWrites) return;
        if (!session.VadTrackers.TryGetValue(key, out var tracker)) return;

        long nowMs = Math.Max(0, (long)(DateTime.UtcNow - session.StartedUtc).TotalMilliseconds);
        lock (session.VadSync)
        {
            if (!session.AcceptingWrites) return;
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
                CloseTrackerSegmentLocked(session, tracker, tracker.LastVoiceMs);
            }
        }
    }

    private static void CloseTrackerSegmentLocked(RecordingSession session, VadTracker tracker, long endMs)
    {
        tracker.IsSpeaking = false;
        long dur = endMs - tracker.SegmentStartMs;
        if (dur >= 180)
        {
            session.Segments.Add(new SpeechSegment(tracker.ChannelId, tracker.Speaker, tracker.SegmentStartMs, endMs, dur));
        }
    }

    private static void AppendWarningMemoryOnly(RecordingSession session, string warn)
    {
        lock (session.VadSync)
            session.Warnings.Add($"{DateTime.Now:HH:mm:ss} {warn}");
    }

    /// <summary>
    /// Non-blocking enqueue from MixLoop (never stalls real-time audio on disk I/O).
    /// Tracks queue high-watermark warnings and dropped frames instead of dropping silently.
    /// </summary>
    public void WriteTrackFrame(string key, ReadOnlySpan<float> monoFloatFrame)
    {
        var session = _activeSession;
        if (session is null || _state != RecorderState.Recording || !session.AcceptingWrites) return;
        if (!session.KnownTrackKeys.ContainsKey(key)) return;

        int depth = Volatile.Read(ref session.QueuedCount);
        if (depth >= HighWatermarkItems && !session.HighWatermarkWarned)
        {
            session.HighWatermarkWarned = true;
            string warn = $"录音磁盘写入积压（队列 {depth}/{MaxQueuedItems}），请检查磁盘负载。";
            AppendWarningMemoryOnly(session, warn);
            try { RecordingWarning?.Invoke(warn); } catch { }
        }

        if (depth >= MaxQueuedItems)
        {
            long totalDrops = Interlocked.Increment(ref session.TotalDroppedFrames);
            session.DroppedFramesByTrack.AddOrUpdate(key, 1, (_, prev) => prev + 1);
            int consec = Interlocked.Increment(ref session.ConsecutiveDroppedFrames);

            if (totalDrops == 1 || totalDrops % 50 == 0)
            {
                string warn = $"录音写盘队列已满，累计丢失 {totalDrops} 帧（通道 {key}）。";
                AppendWarningMemoryOnly(session, warn);
                try { RecordingWarning?.Invoke(warn); } catch { }
            }

            if (consec >= MaxConsecutiveDrops)
            {
                session.AcceptingWrites = false;
                session.DataReady.Set();
                string msg = $"磁盘持续跟不上录音写入（连续丢帧 {consec} 帧），已自动中止录制以防产生残缺录音（会议通话不受影响）。";
                LastError = msg;
                _state = RecorderState.Faulted;
                try { RecordingFaulted?.Invoke(msg); } catch { }
            }
            return;
        }

        Interlocked.Exchange(ref session.ConsecutiveDroppedFrames, 0);

        int byteCount = monoFloatFrame.Length * 2;
        byte[] buf = RentBuffer(byteCount);
        for (int i = 0; i < monoFloatFrame.Length; i++)
        {
            short pcm = (short)Math.Clamp(monoFloatFrame[i] * 32767.0f, -32768.0f, 32767.0f);
            buf[i * 2] = (byte)(pcm & 0xFF);
            buf[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
        }

        if (key == "__master__")
            Interlocked.Increment(ref session.MasterFramesRecorded);

        session.WriteQueue.Enqueue(new WriteWorkItem
        {
            Kind = WorkItemKind.WritePcm,
            Key = key,
            Buffer = buf,
            ByteCount = byteCount
        });
        Interlocked.Increment(ref session.QueuedCount);
        session.DataReady.Set();
    }

    private void HandleAddTrackOnIoThread(RecordingSession session, WriteWorkItem item)
    {
        if (session.Writers.ContainsKey(item.Key))
            return;

        string label = string.IsNullOrWhiteSpace(item.Label) ? "新增参会者" : item.Label;
        try
        {
            int idx = session.NextTrackIndex++;
            string safe = SanitizeFileName(string.IsNullOrWhiteSpace(item.Label) ? $"参会者{idx}" : item.Label);
            string fileName = $"{idx:00}_{safe}.wav";
            string fullPath = Path.Combine(session.SessionDir, fileName);
            var writer = new WaveFileWriter(fullPath, new WaveFormat(48000, 16, 1));

            if (item.PadFrames > 0)
            {
                // 480 samples * 2 bytes = 960 bytes per 10ms frame
                long totalSilentBytes = item.PadFrames * 960L;
                byte[] zeroChunk = new byte[9600]; // 100ms chunk
                while (totalSilentBytes > 0)
                {
                    int toWrite = (int)Math.Min(zeroChunk.Length, totalSilentBytes);
                    writer.Write(zeroChunk, 0, toWrite);
                    totalSilentBytes -= toWrite;
                }
            }

            session.Writers[item.Key] = writer;
            lock (session.VadSync)
            {
                session.TrackManifest.Add(new { key = item.Key, file = fileName, speaker = label });
            }
            PersistManifestSnapshot(session, stoppedAtLocal: null);
        }
        catch (Exception ex)
        {
            session.KnownTrackKeys.TryRemove(item.Key, out _);
            string warn = $"动态新建录音轨「{label}」失败：{ex.Message}";
            AppendWarningMemoryOnly(session, warn);
            try { RecordingWarning?.Invoke(warn); } catch { }
        }
    }

    private void WriterLoop(RecordingSession session)
    {
        bool faulted = false;
        try
        {
            while (true)
            {
                bool drainedAny = false;
                while (session.WriteQueue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref session.QueuedCount);
                    drainedAny = true;

                    if (item.Kind == WorkItemKind.AddTrack)
                    {
                        HandleAddTrackOnIoThread(session, item);
                        continue;
                    }

                    try
                    {
                        if (item.Buffer is not null && session.Writers.TryGetValue(item.Key, out var writer))
                        {
                            writer.Write(item.Buffer, 0, item.ByteCount);
                            if (item.Key == "__master__" && ++session.FramesSinceFlush >= FlushIntervalFrames)
                            {
                                session.FramesSinceFlush = 0;
                                foreach (var w in session.Writers.Values)
                                    w.Flush();
                                // Snapshot under brief VadSync, then serialize & write JSON outside lock
                                PersistSegmentsSnapshot(session);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        faulted = true;
                        session.AcceptingWrites = false;
                        string msg = $"录音写盘失败已自动停止录制（不影响会议通话）：{ex.Message}";
                        LastError = msg;
                        AppendWarningMemoryOnly(session, msg);
                        _state = RecorderState.Faulted;
                        try { RecordingFaulted?.Invoke(msg); } catch { }
                        return;
                    }
                    finally
                    {
                        if (item.Buffer is not null)
                            ReturnBuffer(item.Buffer);
                    }
                }

                if (!session.AcceptingWrites)
                    break;

                if (!drainedAny)
                    session.DataReady.WaitOne(25);
            }
        }
        finally
        {
            // Close active VAD segments under brief memory-only lock
            lock (session.VadSync)
            {
                long endMs = Math.Max(0, (long)(DateTime.UtcNow - session.StartedUtc).TotalMilliseconds);
                foreach (var tracker in session.VadTrackers.Values)
                {
                    if (tracker.IsSpeaking)
                        CloseTrackerSegmentLocked(session, tracker, endMs);
                }
            }

            // Sole owner of WaveFileWriter disposal (no lock needed: Writers is WriterLoop-exclusive)
            foreach (var writer in session.Writers.Values)
            {
                try { writer.Flush(); writer.Dispose(); } catch { }
            }
            session.Writers.Clear();

            while (session.WriteQueue.TryDequeue(out var stale))
            {
                if (stale.Buffer is not null)
                    ReturnBuffer(stale.Buffer);
            }
            Interlocked.Exchange(ref session.QueuedCount, 0);

            string stopStamp = faulted
                ? $"faulted@{DateTime.Now:yyyy-MM-dd HH:mm:ss}"
                : DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            PersistManifestSnapshot(session, stoppedAtLocal: stopStamp);
            PersistSegmentsSnapshot(session);

            session.DataReady.Dispose();

            lock (_lifecycleSync)
            {
                if (ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                    if (_state != RecorderState.Faulted)
                        _state = RecorderState.Stopped;
                }
            }
        }
    }

    public string? Stop()
    {
        RecordingSession? session;
        Thread? threadToJoin;

        lock (_lifecycleSync)
        {
            session = _activeSession;
            if (session is null)
            {
                if (_state == RecorderState.Faulted)
                    _state = RecorderState.Stopped;
                return _lastSessionDir;
            }

            _state = RecorderState.Stopping;
            session.AcceptingWrites = false;
            threadToJoin = session.IoThread;
        }

        try { session.DataReady.Set(); } catch { }

        if (threadToJoin is not null && threadToJoin != Thread.CurrentThread)
        {
            bool exited = false;
            try { exited = threadToJoin.Join(3000); } catch { }
            if (!exited)
            {
                // Do NOT touch session.Writers while IO thread is still blocked on disk;
                // IO thread's finally block will close them cleanly once disk unblocks.
                string warn = "录音后台写盘线程收尾超时（磁盘繁忙），正在后台继续落盘，完成后自动切换为已停止。";
                LastError = warn;
                try { RecordingWarning?.Invoke(warn); } catch { }
            }
        }

        return _lastSessionDir;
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

    /// <summary>
    /// Snapshots in-memory metadata under a brief lock, then serializes and writes JSON outside any lock.
    /// </summary>
    private static void PersistManifestSnapshot(RecordingSession session, string? stoppedAtLocal)
    {
        try
        {
            List<string> warningsCopy;
            List<object> tracksCopy;
            lock (session.VadSync)
            {
                warningsCopy = session.Warnings.ToList();
                tracksCopy = session.TrackManifest.ToList();
            }

            var manifest = new
            {
                startedAtLocal = session.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                stoppedAtLocal = stoppedAtLocal ?? "in-progress",
                sampleRate = 48000,
                channels = 1,
                bitDepth = 16,
                crashSafeFlushSeconds = 5,
                droppedFrames = Interlocked.Read(ref session.TotalDroppedFrames),
                droppedFramesByTrack = session.DroppedFramesByTrack.ToDictionary(kv => kv.Key, kv => kv.Value),
                recordingWarnings = warningsCopy,
                tracks = tracksCopy
            };
            WriteJsonAtomic(Path.Combine(session.SessionDir, "session_manifest.json"), manifest);
        }
        catch { }
    }

    /// <summary>
    /// Copies VAD segments under a brief memory-only lock, then sorts/serializes/writes outside the lock
    /// so MixLoop.UpdateVadState() is never stalled by slow disk I/O.
    /// </summary>
    private static void PersistSegmentsSnapshot(RecordingSession session)
    {
        try
        {
            List<SpeechSegment> segmentsCopy;
            lock (session.VadSync)
            {
                segmentsCopy = new List<SpeechSegment>(session.Segments);
            }

            segmentsCopy.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            WriteJsonAtomic(Path.Combine(session.SessionDir, "speech_segments.json"), segmentsCopy);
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
    }
}
