using System.Collections.Concurrent;
using ConfAudioHub.Models;

namespace ConfAudioHub.Dsp;

/// <summary>
/// Stage 3 real-time Smart Mic Selector, Host Dynamic Tracker & Smooth Adaptive Gain Allocator.
/// Design guarantees:
/// - Zero per-frame heap allocation in ProcessFrame() on the 10ms MixLoop hot path (when channels are pre-registered).
/// - Compares pre-AEC / pre-AGC Raw physical pickup quality ONLY after confirming RawHasValidSpeech == true.
/// - Anti-ping-pong hysteresis (SwitchMarginScore) + confirmation window (SwitchConfirmMs) + minimum hold time (MinHoldMs).
/// - Instant failover (0ms hold) when the current primary mic disconnects, faults, or is muted.
/// - Preserves simultaneous multi-speaker double-talk via CoSpeaker unity-normalized gain sharing.
/// - Lock-free SeqLock snapshots for both global SmartPickupSnapshot and per-channel SmartPickupChannelDecision.
/// </summary>
public sealed class SmartPickupCoordinator
{
    private struct GlobalSnapshotState
    {
        public bool Enabled;
        public long FrameSequence;
        public PickupSelectionMode Mode;
        public string? PrimaryChannelId;
        public string? PrimaryZoneId;
        public string? PrimaryZoneName;
        public int CoSpeakerCount;
        public long HandoverCount;
        public HandoverReason LastHandoverReason;
        public long LastHandoverTimestampTicks;
        public long MeasuredTimestampTicks;
    }

    private struct ChannelDecisionState
    {
        public long FrameSequence;
        public ChannelSelectionRole Role;
        public float CompositeScore;
        public float TargetGain;
        public float SmoothedGain;
        public bool HasValidSpeech;
    }

    private sealed class ChannelSlot
    {
        public float SmoothedGain;
        public bool HasInitializedGain;

        private long _seq;
        private ChannelDecisionState _published;

        public ChannelDecisionState WriterLastState => _published;

        public void Publish(in ChannelDecisionState next)
        {
            long current = Volatile.Read(ref _seq);
            Volatile.Write(ref _seq, current + 1);
            Thread.MemoryBarrier();
            _published = next;
            Thread.MemoryBarrier();
            Volatile.Write(ref _seq, current + 2);
        }

        public bool TryReadConsistent(out ChannelDecisionState state)
        {
            for (int attempt = 0; attempt < 64; attempt++)
            {
                long v1 = Volatile.Read(ref _seq);
                if ((v1 & 1) != 0)
                {
                    Thread.SpinWait(10);
                    continue;
                }
                Thread.MemoryBarrier();
                ChannelDecisionState copy = _published;
                Thread.MemoryBarrier();
                long v2 = Volatile.Read(ref _seq);
                if (v1 == v2)
                {
                    state = copy;
                    return copy.FrameSequence > 0;
                }
            }
            state = default;
            return false;
        }
    }

    private readonly SmartPickupOptions _options;
    private readonly ConcurrentDictionary<string, ChannelSlot> _slots = new(StringComparer.Ordinal);

    // Writer-only scratch buffers (pre-allocated, zero per-frame GC)
    private float[] _scores = new float[16];
    private ChannelSelectionRole[] _roles = new ChannelSelectionRole[16];
    private float[] _targetGains = new float[16];

    // Writer-only state machine fields
    private long _frameSeq;
    private string? _primaryChannelId;
    private string? _primaryZoneId;
    private string? _primaryZoneName;
    private double _primaryHoldMs;
    private double _primarySilenceMs;
    private string? _pendingChallengerId;
    private double _pendingChallengerMs;
    private long _handoverCount;
    private HandoverReason _lastHandoverReason = HandoverReason.None;
    private long _lastHandoverTicks;
    private bool _lastPublishedEnabled;

    // Global SeqLock snapshot
    private long _globalSeq;
    private GlobalSnapshotState _globalPublished;

    public SmartPickupOptions Options => _options;

    public SmartPickupCoordinator(SmartPickupOptions? options = null)
    {
        _options = options ?? new SmartPickupOptions();
        PublishGlobal(CreateDisabledState(0, 0));
    }

    /// <summary>Pre-registers a channel slot outside MixLoop so ProcessFrame never allocates.</summary>
    public void RegisterChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
            return;
        _slots.TryAdd(channelId, new ChannelSlot());
    }

    /// <summary>Removes a hot-removed channel slot.</summary>
    public void RemoveChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
            return;
        _slots.TryRemove(channelId, out _);
    }

    public void Reset()
    {
        _primaryChannelId = null;
        _primaryZoneId = null;
        _primaryZoneName = null;
        _primaryHoldMs = 0.0;
        _primarySilenceMs = 0.0;
        _pendingChallengerId = null;
        _pendingChallengerMs = 0.0;
        _handoverCount = 0;
        _lastHandoverReason = HandoverReason.None;
        _lastHandoverTicks = 0;
        _lastPublishedEnabled = false;
        _slots.Clear();

        long nowTicks = MonotonicClock.GetTimestamp();
        _frameSeq++;
        PublishGlobal(CreateDisabledState(_frameSeq, nowTicks));
    }

    /// <summary>Publishes Disabled state once when SmartPickup is turned off (no-op if already disabled).</summary>
    public void PublishDisabled()
    {
        if (!_lastPublishedEnabled)
            return;

        _primaryChannelId = null;
        _primaryZoneId = null;
        _primaryZoneName = null;
        _primaryHoldMs = 0.0;
        _primarySilenceMs = 0.0;
        _pendingChallengerId = null;
        _pendingChallengerMs = 0.0;
        _lastPublishedEnabled = false;

        long nowTicks = MonotonicClock.GetTimestamp();
        _frameSeq++;
        PublishGlobal(CreateDisabledState(_frameSeq, nowTicks));
    }

    /// <summary>
    /// Evaluates one 10ms frame across all active channels and updates smoothed gains and atomic snapshots.
    /// </summary>
    public void ProcessFrame(
        IReadOnlyList<SmartPickupFrameInput> inputs,
        bool enabled,
        double frameDurationMs = 10.0)
    {
        if (!enabled)
        {
            PublishDisabled();
            return;
        }

        _lastPublishedEnabled = true;
        long nowTicks = MonotonicClock.GetTimestamp();
        long frameSeq = ++_frameSeq;
        int n = inputs.Count;
        EnsureScratchCapacity(n);

        // 1. Score all channels (STRICTLY requiring IsEligible && RawHasValidSpeech)
        int eligibleCount = 0;
        int currentPrimaryIdx = -1;
        int bestCandidateIdx = -1;
        float bestCandidateScore = -1.0f;

        for (int i = 0; i < n; i++)
        {
            var inp = inputs[i];
            _roles[i] = ChannelSelectionRole.Inactive;
            _targetGains[i] = 0.0f;

            if (inp.IsEligible)
                eligibleCount++;

            if (_primaryChannelId is not null && string.Equals(inp.ChannelId, _primaryChannelId, StringComparison.Ordinal))
                currentPrimaryIdx = i;

            float score = ComputeCompositeScore(in inp);
            _scores[i] = score;

            if (inp.IsEligible && inp.RawHasValidSpeech && score > bestCandidateScore)
            {
                bestCandidateScore = score;
                bestCandidateIdx = i;
            }
        }

        // 2. State machine transitions (Failover -> InitialLock -> Hysteresis Handover -> Silence Release)
        bool failoverOccurredThisFrame = false;

        // 2a. Check if current primary is gone, disconnected, faulted, or muted => instant failover (0ms hold)
        if (_primaryChannelId is not null)
        {
            bool primaryUnavailable = currentPrimaryIdx < 0 || !inputs[currentPrimaryIdx].IsEligible;
            if (primaryUnavailable)
            {
                _pendingChallengerId = null;
                _pendingChallengerMs = 0.0;
                _primaryHoldMs = 0.0;
                _primarySilenceMs = 0.0;

                if (bestCandidateIdx >= 0)
                {
                    var next = inputs[bestCandidateIdx];
                    _primaryChannelId = next.ChannelId;
                    _primaryZoneId = next.ZoneId;
                    _primaryZoneName = next.ZoneName;
                    currentPrimaryIdx = bestCandidateIdx;
                    _handoverCount++;
                    _lastHandoverReason = HandoverReason.PrimaryFaultFailover;
                    _lastHandoverTicks = nowTicks;
                    failoverOccurredThisFrame = true;
                }
                else
                {
                    _primaryChannelId = null;
                    _primaryZoneId = null;
                    _primaryZoneName = null;
                    currentPrimaryIdx = -1;
                    _lastHandoverReason = HandoverReason.PrimaryFaultFailover;
                    _lastHandoverTicks = nowTicks;
                }
            }
        }

        // 2b. No primary currently locked => lock onto best speaking candidate immediately
        if (_primaryChannelId is null)
        {
            _pendingChallengerId = null;
            _pendingChallengerMs = 0.0;
            _primaryHoldMs = 0.0;
            _primarySilenceMs = 0.0;

            if (bestCandidateIdx >= 0)
            {
                var first = inputs[bestCandidateIdx];
                _primaryChannelId = first.ChannelId;
                _primaryZoneId = first.ZoneId;
                _primaryZoneName = first.ZoneName;
                currentPrimaryIdx = bestCandidateIdx;
                _handoverCount++;
                _lastHandoverReason = first.MicRole == MicRole.Host
                    ? HandoverReason.HostPriorityLock
                    : HandoverReason.InitialLock;
                _lastHandoverTicks = nowTicks;
            }
        }
        else if (!failoverOccurredThisFrame && currentPrimaryIdx >= 0)
        {
            // 2c. Primary exists and is eligible
            _primaryHoldMs += frameDurationMs;
            var curPrimary = inputs[currentPrimaryIdx];
            _primaryZoneId = curPrimary.ZoneId;
            _primaryZoneName = curPrimary.ZoneName;
            float curPrimaryScore = _scores[currentPrimaryIdx];

            if (curPrimary.RawHasValidSpeech)
            {
                _primarySilenceMs = 0.0;

                // Evaluate challenger only if it beats current primary by SwitchMarginScore
                bool challengerBeats = bestCandidateIdx >= 0 &&
                                       bestCandidateIdx != currentPrimaryIdx &&
                                       bestCandidateScore >= curPrimaryScore + _options.SwitchMarginScore;

                if (challengerBeats)
                {
                    string challengerId = inputs[bestCandidateIdx].ChannelId;
                    if (string.Equals(_pendingChallengerId, challengerId, StringComparison.Ordinal))
                        _pendingChallengerMs += frameDurationMs;
                    else
                    {
                        _pendingChallengerId = challengerId;
                        _pendingChallengerMs = frameDurationMs;
                    }

                    if (_primaryHoldMs >= _options.MinHoldMs && _pendingChallengerMs >= _options.SwitchConfirmMs)
                    {
                        var nextPrimary = inputs[bestCandidateIdx];
                        CommitHandover(in nextPrimary, nowTicks);
                        currentPrimaryIdx = bestCandidateIdx;
                    }
                }
                else
                {
                    _pendingChallengerId = null;
                    _pendingChallengerMs = 0.0;
                }
            }
            else
            {
                // Current primary is silent
                _primarySilenceMs += frameDurationMs;

                if (bestCandidateIdx >= 0 && bestCandidateIdx != currentPrimaryIdx)
                {
                    string challengerId = inputs[bestCandidateIdx].ChannelId;
                    if (string.Equals(_pendingChallengerId, challengerId, StringComparison.Ordinal))
                        _pendingChallengerMs += frameDurationMs;
                    else
                    {
                        _pendingChallengerId = challengerId;
                        _pendingChallengerMs = frameDurationMs;
                    }

                    // Allow handover when challenger is confirmed and either hold elapsed or primary has been silent for confirm window
                    if (_pendingChallengerMs >= _options.SwitchConfirmMs &&
                        (_primaryHoldMs >= _options.MinHoldMs || _primarySilenceMs >= _options.SwitchConfirmMs))
                    {
                        var nextPrimary = inputs[bestCandidateIdx];
                        CommitHandover(in nextPrimary, nowTicks);
                        currentPrimaryIdx = bestCandidateIdx;
                    }
                }
                else
                {
                    _pendingChallengerId = null;
                    _pendingChallengerMs = 0.0;

                    if (_primarySilenceMs >= _options.SilenceReleaseMs)
                    {
                        _primaryChannelId = null;
                        _primaryZoneId = null;
                        _primaryZoneName = null;
                        currentPrimaryIdx = -1;
                        _primaryHoldMs = 0.0;
                        _primarySilenceMs = 0.0;
                        _lastHandoverReason = HandoverReason.PrimarySilentRelease;
                        _lastHandoverTicks = nowTicks;
                    }
                }
            }
        }

        // 3. Classify Primary / CoSpeaker / Standby roles and compute unity-normalized target gains
        int coSpeakerCount = 0;
        if (currentPrimaryIdx < 0)
        {
            // Idle mode: single eligible mic stays at unity (1.0), multi-mic settles smoothly to standby floor
            float idleGain = eligibleCount <= 1 ? 1.0f : _options.StandbyFloorGain;
            for (int i = 0; i < n; i++)
            {
                if (inputs[i].IsEligible)
                {
                    _roles[i] = ChannelSelectionRole.Standby;
                    _targetGains[i] = idleGain;
                }
            }
        }
        else
        {
            _roles[currentPrimaryIdx] = ChannelSelectionRole.Primary;
            float primaryScore = Math.Max(1.0f, _scores[currentPrimaryIdx]);
            bool primarySpeaking = inputs[currentPrimaryIdx].RawHasValidSpeech;
            float coSpeakerFloor = Math.Max(_options.MinCoSpeakerScore, primaryScore - _options.CoSpeakerScoreDelta);

            for (int i = 0; i < n; i++)
            {
                if (i == currentPrimaryIdx)
                    continue;
                var inp = inputs[i];
                if (!inp.IsEligible)
                    continue;

                if (primarySpeaking &&
                    inp.RawHasValidSpeech &&
                    inp.RawSpeechQualityScore >= _options.MinCoSpeakerScore &&
                    _scores[i] >= coSpeakerFloor)
                {
                    _roles[i] = ChannelSelectionRole.CoSpeaker;
                    coSpeakerCount++;
                }
                else
                {
                    _roles[i] = ChannelSelectionRole.Standby;
                }
            }

            if (coSpeakerCount == 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (_roles[i] == ChannelSelectionRole.Primary)
                        _targetGains[i] = 1.0f;
                    else if (_roles[i] == ChannelSelectionRole.Standby)
                        _targetGains[i] = _options.StandbyFloorGain;
                    else
                        _targetGains[i] = 0.0f;
                }
            }
            else
            {
                // Multi-speaker unity-normalized gain sharing: preserve both primary and co-speakers
                // without comb-filtering buildup or dropping simultaneous speech.
                float totalActiveWeight = 0.0f;
                for (int i = 0; i < n; i++)
                {
                    if (_roles[i] == ChannelSelectionRole.Primary || _roles[i] == ChannelSelectionRole.CoSpeaker)
                        totalActiveWeight += Math.Max(1.0f, _scores[i]);
                }

                for (int i = 0; i < n; i++)
                {
                    if (_roles[i] == ChannelSelectionRole.Primary || _roles[i] == ChannelSelectionRole.CoSpeaker)
                    {
                        float share = Math.Max(1.0f, _scores[i]) / Math.Max(1.0f, totalActiveWeight);
                        _targetGains[i] = Math.Clamp(share, 0.30f, 0.85f);
                    }
                    else if (_roles[i] == ChannelSelectionRole.Standby)
                    {
                        _targetGains[i] = _options.StandbyFloorGain;
                    }
                    else
                    {
                        _targetGains[i] = 0.0f;
                    }
                }
            }
        }

        // 4. Smooth per-channel gains (asymmetric attack/release) and publish per-channel SeqLock decisions
        for (int i = 0; i < n; i++)
        {
            var inp = inputs[i];
            if (!_slots.TryGetValue(inp.ChannelId, out var slot))
            {
                slot = new ChannelSlot();
                _slots[inp.ChannelId] = slot;
            }

            float target = _targetGains[i];
            float smooth;
            if (!slot.HasInitializedGain)
            {
                smooth = target;
                slot.HasInitializedGain = true;
            }
            else
            {
                float coeff = target > slot.SmoothedGain ? _options.GainAttackCoeff : _options.GainReleaseCoeff;
                smooth = slot.SmoothedGain + (target - slot.SmoothedGain) * coeff;
                if (MathF.Abs(smooth - target) < 1e-4f)
                    smooth = target;
            }
            slot.SmoothedGain = smooth;

            var chState = new ChannelDecisionState
            {
                FrameSequence = frameSeq,
                Role = _roles[i],
                CompositeScore = _scores[i],
                TargetGain = target,
                SmoothedGain = smooth,
                HasValidSpeech = inp.IsEligible && inp.RawHasValidSpeech
            };
            slot.Publish(in chState);
        }

        // 5. Publish global SeqLock snapshot
        PickupSelectionMode mode;
        if (currentPrimaryIdx < 0)
            mode = PickupSelectionMode.Idle;
        else if (failoverOccurredThisFrame)
            mode = PickupSelectionMode.Failover;
        else if (coSpeakerCount > 0)
            mode = PickupSelectionMode.MultiSpeaker;
        else if (inputs[currentPrimaryIdx].MicRole == MicRole.Host)
            mode = PickupSelectionMode.HostTracking;
        else
            mode = PickupSelectionMode.SingleSpeaker;

        var globalState = new GlobalSnapshotState
        {
            Enabled = true,
            FrameSequence = frameSeq,
            Mode = mode,
            PrimaryChannelId = _primaryChannelId,
            PrimaryZoneId = _primaryZoneId,
            PrimaryZoneName = _primaryZoneName,
            CoSpeakerCount = coSpeakerCount,
            HandoverCount = _handoverCount,
            LastHandoverReason = _lastHandoverReason,
            LastHandoverTimestampTicks = _lastHandoverTicks,
            MeasuredTimestampTicks = nowTicks
        };
        PublishGlobal(in globalState);
    }

    /// <summary>Writer-thread O(1) lookup for the smoothed linear gain computed in ProcessFrame.</summary>
    public float GetSmoothedGain(string channelId)
    {
        return _slots.TryGetValue(channelId, out var slot) ? slot.SmoothedGain : 0.0f;
    }

    /// <summary>Lock-free SeqLock read of the latest per-channel smart pickup decision.</summary>
    public bool TryGetChannelDecision(string channelId, out SmartPickupChannelDecision decision)
    {
        if (_slots.TryGetValue(channelId, out var slot) && slot.TryReadConsistent(out var state))
        {
            decision = new SmartPickupChannelDecision(
                channelId,
                state.FrameSequence,
                state.Role,
                state.CompositeScore,
                state.TargetGain,
                state.SmoothedGain,
                state.HasValidSpeech);
            return true;
        }

        decision = new SmartPickupChannelDecision(
            channelId,
            0,
            ChannelSelectionRole.Inactive,
            0.0f,
            0.0f,
            0.0f,
            false);
        return false;
    }

    /// <summary>Lock-free SeqLock read of the global coordinator state. Returns false on bounded spin exhaustion.</summary>
    public bool TryGetSnapshot(out SmartPickupSnapshot snapshot)
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            long v1 = Volatile.Read(ref _globalSeq);
            if ((v1 & 1) != 0)
            {
                Thread.SpinWait(10);
                continue;
            }
            Thread.MemoryBarrier();
            GlobalSnapshotState copy = _globalPublished;
            Thread.MemoryBarrier();
            long v2 = Volatile.Read(ref _globalSeq);
            if (v1 == v2)
            {
                snapshot = new SmartPickupSnapshot(
                    copy.Enabled,
                    copy.FrameSequence,
                    copy.Mode,
                    copy.PrimaryChannelId,
                    copy.PrimaryZoneId,
                    copy.PrimaryZoneName,
                    copy.CoSpeakerCount,
                    copy.HandoverCount,
                    copy.LastHandoverReason,
                    copy.LastHandoverTimestampTicks,
                    copy.MeasuredTimestampTicks,
                    MonotonicClock.ToUtc(copy.MeasuredTimestampTicks));
                return true;
            }
        }

        snapshot = new SmartPickupSnapshot(
            false, 0, PickupSelectionMode.Disabled, null, null, null, 0, 0,
            HandoverReason.None, 0, 0, DateTime.MinValue);
        return false;
    }

    private float ComputeCompositeScore(in SmartPickupFrameInput inp)
    {
        if (!inp.IsEligible || !inp.RawHasValidSpeech)
            return 0.0f;

        float baseSpeech = Math.Clamp(inp.RawSpeechQualityScore, 0.0f, 100.0f);
        float healthFactor = Math.Clamp(inp.RawSignalHealthScore / 100.0f, 0.25f, 1.0f);
        float hostBonus = inp.MicRole == MicRole.Host ? _options.HostRoleBonus : 0.0f;
        float priorityBonus = Math.Clamp((inp.Priority - 50) * 0.1f, -5.0f, 5.0f);

        return Math.Clamp(baseSpeech * healthFactor + hostBonus + priorityBonus, 0.0f, 110.0f);
    }

    private void CommitHandover(in SmartPickupFrameInput next, long nowTicks)
    {
        _primaryChannelId = next.ChannelId;
        _primaryZoneId = next.ZoneId;
        _primaryZoneName = next.ZoneName;
        _primaryHoldMs = 0.0;
        _primarySilenceMs = 0.0;
        _pendingChallengerId = null;
        _pendingChallengerMs = 0.0;
        _handoverCount++;
        _lastHandoverReason = next.MicRole == MicRole.Host
            ? HandoverReason.HostPriorityLock
            : HandoverReason.QualityHandover;
        _lastHandoverTicks = nowTicks;
    }

    private void EnsureScratchCapacity(int count)
    {
        if (count <= _scores.Length)
            return;
        int nextLen = Math.Max(count, _scores.Length * 2);
        _scores = new float[nextLen];
        _roles = new ChannelSelectionRole[nextLen];
        _targetGains = new float[nextLen];
    }

    private void PublishGlobal(in GlobalSnapshotState next)
    {
        long current = Volatile.Read(ref _globalSeq);
        Volatile.Write(ref _globalSeq, current + 1);
        Thread.MemoryBarrier();
        _globalPublished = next;
        Thread.MemoryBarrier();
        Volatile.Write(ref _globalSeq, current + 2);
    }

    private static GlobalSnapshotState CreateDisabledState(long frameSeq, long nowTicks) => new()
    {
        Enabled = false,
        FrameSequence = frameSeq,
        Mode = PickupSelectionMode.Disabled,
        PrimaryChannelId = null,
        PrimaryZoneId = null,
        PrimaryZoneName = null,
        CoSpeakerCount = 0,
        HandoverCount = 0,
        LastHandoverReason = HandoverReason.None,
        LastHandoverTimestampTicks = 0,
        MeasuredTimestampTicks = nowTicks
    };
}
