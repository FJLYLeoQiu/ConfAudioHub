using ConfAudioHub.Services;
using Xunit;

namespace ConfAudioHub.UnitTests;

public sealed class LocalizationTests
{
    [Fact]
    public void LocalizationService_ResolveLanguage_HandlesExplicitAndAutoDetect()
    {
        Assert.Equal(LocalizationService.English, LocalizationService.ResolveLanguage("en-US", "zh-CN"));
        Assert.Equal(LocalizationService.Chinese, LocalizationService.ResolveLanguage("zh-CN", "en-US"));
        Assert.Equal(LocalizationService.Chinese, LocalizationService.ResolveLanguage(null, "zh-Hans-CN"));
        Assert.Equal(LocalizationService.English, LocalizationService.ResolveLanguage(null, "en-GB"));
        Assert.Equal(LocalizationService.English, LocalizationService.ResolveLanguage(null, "ja-JP"));
        Assert.Equal(LocalizationService.English, LocalizationService.ResolveLanguage("", "de-DE"));
    }

    [Fact]
    public void LocalizationService_GetAndFormat_FallbackSafelyWithoutWpfApp()
    {
        Assert.Equal("FallbackText", LocalizationService.Get("NonExistentKey_Test", "FallbackText"));
        Assert.Equal("Count: 4", LocalizationService.Format("NonExistentFmt_Test", "Count: {0}", 4));
    }
}
