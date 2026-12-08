using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class OfflineTranslationModelAdvisorTests
{
    [Theory]
    [InlineData(0, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData((8L << 30) - 1, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData(8L << 30, OfflineTranslationTier.Auto, true, "opus-mt-tc-big-en-vi")]
    [InlineData(8L << 30, OfflineTranslationTier.Auto, false, "opus-mt-en-vi")]
    [InlineData(16L << 30, OfflineTranslationTier.Light, true, "opus-mt-en-vi")]
    [InlineData(4L << 30, OfflineTranslationTier.Standard, true, "opus-mt-tc-big-en-vi")]
    [InlineData(4L << 30, OfflineTranslationTier.Standard, false, "opus-mt-en-vi")]
    public void Selects_the_installed_preference_or_light_fallback(
        long memory, OfflineTranslationTier choice, bool standardInstalled, string expected)
    {
        Assert.Equal(expected, OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(choice, memory, standardInstalled));
    }
}
