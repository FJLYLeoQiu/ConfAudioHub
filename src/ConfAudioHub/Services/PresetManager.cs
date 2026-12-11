using System.IO;
using System.Text.Json;
using ConfAudioHub.Models;

namespace ConfAudioHub.Services;

/// <summary>
/// Persists and manages named conference room presets (e.g. "3人蓝牙快会", "大会议室Line-In") in presets.json.
/// </summary>
public sealed class PresetManager
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _presetsPath = Path.Combine(AppContext.BaseDirectory, "presets.json");

    public List<PresetEntry> LoadAll()
    {
        if (!File.Exists(_presetsPath))
            return new List<PresetEntry>();

        try
        {
            return JsonSerializer.Deserialize<List<PresetEntry>>(File.ReadAllText(_presetsPath), JsonOpts)
                ?? new List<PresetEntry>();
        }
        catch
        {
            return new List<PresetEntry>();
        }
    }

    public void SavePreset(string name, EngineConfig config)
    {
        var list = LoadAll();
        var clone = JsonSerializer.Deserialize<EngineConfig>(JsonSerializer.Serialize(config, JsonOpts), JsonOpts)
            ?? new EngineConfig();

        var existing = list.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            existing.Config = clone;
        else
            list.Add(new PresetEntry { Name = name, Config = clone });

        File.WriteAllText(_presetsPath, JsonSerializer.Serialize(list, JsonOpts));
    }

    public void DeletePreset(string name)
    {
        var list = LoadAll();
        list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        File.WriteAllText(_presetsPath, JsonSerializer.Serialize(list, JsonOpts));
    }
}
