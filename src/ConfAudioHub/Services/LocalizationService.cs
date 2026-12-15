using System.Globalization;
using System.IO;
using System.Windows;

namespace ConfAudioHub.Services;

/// <summary>
/// Runtime WPF UI localization service supporting instant EN / zh-CN switching
/// without interrupting active audio engine sessions.
/// </summary>
public static class LocalizationService
{
    public const string English = "en-US";
    public const string Chinese = "zh-CN";

    private const string DictPrefix = "Resources/Strings.";

    private static readonly string PrefPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ConfAudioHub",
        "language.txt");

    public static string CurrentLanguage { get; private set; } = ResolveLanguage(null);

    public static bool IsEnglish => CurrentLanguage.Equals(English, StringComparison.OrdinalIgnoreCase);

    public static event Action? LanguageChanged;

    /// <summary>
    /// Resolves the target UI language from an explicit user preference or system OS culture.
    /// Defaults to zh-CN for Chinese Windows locales and en-US for all other global locales.
    /// </summary>
    public static string ResolveLanguage(string? preferredLanguage, string? systemCultureName = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            string trimmed = preferredLanguage.Trim();
            if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return Chinese;
            if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                return English;
        }

        string osCulture = string.IsNullOrWhiteSpace(systemCultureName)
            ? CultureInfo.CurrentUICulture.Name
            : systemCultureName.Trim();

        return osCulture.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? Chinese
            : English;
    }

    public static void Initialize()
    {
        string? saved = null;
        try
        {
            if (File.Exists(PrefPath))
                saved = File.ReadAllText(PrefPath).Trim();
        }
        catch
        {
            // Ignore unreadable preference file and fall back to OS culture.
        }

        ApplyLanguage(saved, persist: false);
    }

    public static void ApplyLanguage(string? preferredLanguage, bool persist = true)
    {
        string target = ResolveLanguage(preferredLanguage);
        CurrentLanguage = target;

        if (persist)
        {
            try
            {
                string? dir = Path.GetDirectoryName(PrefPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(PrefPath, target);
            }
            catch
            {
                // Non-fatal if preference cannot be written.
            }
        }

        var app = Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null && src.Contains(DictPrefix, StringComparison.OrdinalIgnoreCase))
                    merged.RemoveAt(i);
            }

            var uri = new Uri($"{DictPrefix}{target}.xaml", UriKind.Relative);
            merged.Insert(0, new ResourceDictionary { Source = uri });
        }

        LanguageChanged?.Invoke();
    }

    public static string ToggleLanguage()
    {
        string next = IsEnglish ? Chinese : English;
        ApplyLanguage(next, persist: true);
        return next;
    }

    public static string Get(string key, string fallback = "")
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is string found)
                return found;
        }
        catch
        {
            // Safe fallback when invoked in headless unit test environments.
        }

        return fallback;
    }

    public static string Format(string key, string fallback, params object[] args)
    {
        string fmt = Get(key, fallback);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, fmt, args);
        }
        catch
        {
            return string.Format(CultureInfo.CurrentCulture, fallback, args);
        }
    }
}
