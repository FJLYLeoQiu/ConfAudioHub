using System.IO;
using System.Text.Json;
using ConfAudioHub.Models;

namespace ConfAudioHub.Services;

/// <summary>
/// Persists and manages named conference room presets in %AppData%\ConfAudioHub\presets.json
/// with atomic temp-file swap and automatic migration from legacy app-directory presets.json.
/// </summary>
public sealed class PresetManager
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _presetsPath;
    private readonly string _legacyPresetsPath = Path.Combine(AppContext.BaseDirectory, "presets.json");

    public PresetManager()
    {
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ConfAudioHub");
        try { Directory.CreateDirectory(appDataDir); } catch { }
        _presetsPath = Path.Combine(appDataDir, "presets.json");
    }

    public List<PresetEntry> LoadAll()
    {
        string pathToRead = File.Exists(_presetsPath)
            ? _presetsPath
            : (File.Exists(_legacyPresetsPath) ? _legacyPresetsPath : string.Empty);
        if (string.IsNullOrEmpty(pathToRead))
            return new List<PresetEntry>();

        try
        {
            return JsonSerializer.Deserialize<List<PresetEntry>>(File.ReadAllText(pathToRead), JsonOpts)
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

        WriteAtomic(list);
    }

    public void DeletePreset(string name)
    {
        var list = LoadAll();
        list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        WriteAtomic(list);
    }

    private void WriteAtomic(List<PresetEntry> list)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_presetsPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = _presetsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
            File.Move(tmp, _presetsPath, overwrite: true);
        }
        catch { }
    }
}
