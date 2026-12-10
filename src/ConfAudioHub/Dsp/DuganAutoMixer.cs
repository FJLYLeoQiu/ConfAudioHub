namespace ConfAudioHub.Dsp;

/// <summary>
/// Dugan-style Gain-Sharing Auto-Mixer.
/// Keeps total open-mic gain normalized to unity across active channels so multiple
/// headsets in the same room do not suffer from comb filtering or room crosstalk buildup.
/// </summary>
public sealed class DuganAutoMixer
{
    private readonly Dictionary<string, float> _smoothedEnergy = new();
    private readonly Dictionary<string, float> _smoothedGain = new();

    private const float EnergyFloor = 1e-5f;
    private const float AttackCoeff = 0.35f;
    private const float ReleaseCoeff = 0.06f;

    public void Reset()
    {
        _smoothedEnergy.Clear();
        _smoothedGain.Clear();
    }

    public IReadOnlyDictionary<string, float> ComputeGains(
        IReadOnlyList<(string ChannelId, float[] Frame, bool Enabled)> activeChannels,
        bool autoMixEnabled)
    {
        var result = new Dictionary<string, float>(activeChannels.Count);
        if (activeChannels.Count == 0)
            return result;

        if (!autoMixEnabled || activeChannels.Count == 1)
        {
            foreach (var ch in activeChannels)
            {
                float g = ch.Enabled ? 1.0f : 0.0f;
                _smoothedGain[ch.ChannelId] = g;
                result[ch.ChannelId] = g;
            }
            return result;
        }

        float totalEnergy = EnergyFloor;
        var currentEnergies = new Dictionary<string, float>(activeChannels.Count);

        foreach (var ch in activeChannels)
        {
            float rms = 0.0f;
            if (ch.Enabled && ch.Frame.Length > 0)
            {
                float sumSq = 0.0f;
                for (int i = 0; i < ch.Frame.Length; i++)
                    sumSq += ch.Frame[i] * ch.Frame[i];
                rms = MathF.Sqrt(sumSq / ch.Frame.Length);
            }

            float prevE = _smoothedEnergy.GetValueOrDefault(ch.ChannelId, EnergyFloor);
            float coeff = rms > prevE ? AttackCoeff : ReleaseCoeff;
            float smoothE = prevE + (rms - prevE) * coeff;
            _smoothedEnergy[ch.ChannelId] = smoothE;

            float effectiveE = ch.Enabled ? smoothE + EnergyFloor * 0.25f : 0.0f;
            currentEnergies[ch.ChannelId] = effectiveE;
            totalEnergy += effectiveE;
        }

        foreach (var ch in activeChannels)
        {
            float targetGain = ch.Enabled
                ? Math.Clamp(currentEnergies[ch.ChannelId] / totalEnergy, 0.08f, 1.0f)
                : 0.0f;

            float prevG = _smoothedGain.GetValueOrDefault(ch.ChannelId, targetGain);
            float coeff = targetGain > prevG ? AttackCoeff : ReleaseCoeff;
            float smoothG = prevG + (targetGain - prevG) * coeff;
            _smoothedGain[ch.ChannelId] = smoothG;
            result[ch.ChannelId] = smoothG;
        }

        return result;
    }
}
