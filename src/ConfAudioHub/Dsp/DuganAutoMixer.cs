namespace ConfAudioHub.Dsp;

/// <summary>
/// Dugan-style Gain-Sharing Auto-Mixer (v0.6.0 zero-GC hot path + pre-AGC RMS support).
/// Keeps total open-mic gain normalized to unity across active channels so multiple
/// speakerphones/headsets in the same room do not suffer from comb filtering or room crosstalk buildup.
/// </summary>
public sealed class DuganAutoMixer
{
    private readonly Dictionary<string, float> _smoothedEnergy = new();
    private readonly Dictionary<string, float> _smoothedGain = new();
    private readonly Dictionary<string, float> _resultCache = new();
    private readonly Dictionary<string, float> _currentEnergiesCache = new();
    private readonly List<(string ChannelId, float Rms, bool Enabled)> _rmsScratch = new(16);

    private const float EnergyFloor = 1e-5f;
    private const float AttackCoeff = 0.35f;
    private const float ReleaseCoeff = 0.06f;

    public IReadOnlyDictionary<string, float> ComputeGains(
        IReadOnlyList<(string ChannelId, float[] Frame, bool Enabled)> activeChannels,
        bool autoMixEnabled)
    {
        _rmsScratch.Clear();
        for (int c = 0; c < activeChannels.Count; c++)
        {
            var ch = activeChannels[c];
            float rms = 0.0f;
            if (ch.Enabled && ch.Frame.Length > 0)
            {
                float sumSq = 0.0f;
                var frame = ch.Frame;
                for (int i = 0; i < frame.Length; i++)
                    sumSq += frame[i] * frame[i];
                rms = MathF.Sqrt(sumSq / frame.Length);
            }
            _rmsScratch.Add((ch.ChannelId, rms, ch.Enabled));
        }

        return ComputeGainsFromRms(_rmsScratch, autoMixEnabled);
    }

    public IReadOnlyDictionary<string, float> ComputeGainsFromRms(
        IReadOnlyList<(string ChannelId, float Rms, bool Enabled)> activeChannels,
        bool autoMixEnabled)
    {
        _resultCache.Clear();
        if (activeChannels.Count == 0)
            return _resultCache;

        if (!autoMixEnabled || activeChannels.Count == 1)
        {
            for (int i = 0; i < activeChannels.Count; i++)
            {
                var ch = activeChannels[i];
                float g = ch.Enabled ? 1.0f : 0.0f;
                _smoothedGain[ch.ChannelId] = g;
                _resultCache[ch.ChannelId] = g;
            }
            return _resultCache;
        }

        float totalEnergy = EnergyFloor;
        _currentEnergiesCache.Clear();

        for (int c = 0; c < activeChannels.Count; c++)
        {
            var ch = activeChannels[c];
            float rms = ch.Enabled ? Math.Max(0.0f, ch.Rms) : 0.0f;

            float prevE = _smoothedEnergy.GetValueOrDefault(ch.ChannelId, EnergyFloor);
            float coeff = rms > prevE ? AttackCoeff : ReleaseCoeff;
            float smoothE = prevE + (rms - prevE) * coeff;
            _smoothedEnergy[ch.ChannelId] = smoothE;

            float effectiveE = ch.Enabled ? smoothE + EnergyFloor * 0.25f : 0.0f;
            _currentEnergiesCache[ch.ChannelId] = effectiveE;
            totalEnergy += effectiveE;
        }

        for (int c = 0; c < activeChannels.Count; c++)
        {
            var ch = activeChannels[c];
            float targetGain = ch.Enabled
                ? Math.Clamp(_currentEnergiesCache[ch.ChannelId] / totalEnergy, 0.08f, 1.0f)
                : 0.0f;

            float prevG = _smoothedGain.GetValueOrDefault(ch.ChannelId, targetGain);
            float coeff = targetGain > prevG ? AttackCoeff : ReleaseCoeff;
            float smoothG = prevG + (targetGain - prevG) * coeff;
            _smoothedGain[ch.ChannelId] = smoothG;
            _resultCache[ch.ChannelId] = smoothG;
        }

        return _resultCache;
    }
}
