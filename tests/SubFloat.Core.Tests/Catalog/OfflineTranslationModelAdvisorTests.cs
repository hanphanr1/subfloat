using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class OfflineTranslationModelAdvisorTests
{
    private const long GiB = 1L << 30;
    private const long MiB = 1L << 20;

    [Theory]
    [InlineData(0, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData(-1, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData(4 * GiB, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData(6 * GiB, OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData((8 * GiB) - (600 * MiB), OfflineTranslationTier.Auto, true, "opus-mt-en-vi")]
    [InlineData((8 * GiB) - (200 * MiB), OfflineTranslationTier.Auto, true, "opus-mt-tc-big-en-vi")]
    [InlineData(8 * GiB, OfflineTranslationTier.Auto, true, "opus-mt-tc-big-en-vi")]
    [InlineData(8 * GiB, OfflineTranslationTier.Auto, false, "opus-mt-en-vi")]
    [InlineData(16 * GiB, OfflineTranslationTier.Light, true, "opus-mt-en-vi")]
    [InlineData(4 * GiB, OfflineTranslationTier.Standard, true, "opus-mt-tc-big-en-vi")]
    [InlineData(4 * GiB, OfflineTranslationTier.Standard, false, "opus-mt-en-vi")]
    public void Selects_the_installed_preference_or_light_fallback(
        long memory, OfflineTranslationTier choice, bool standardInstalled, string expected)
    {
        Assert.Equal(expected, OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(choice, memory, standardInstalled));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6 * GiB)]
    [InlineData((8 * GiB) - (200 * MiB))]
    [InlineData(16 * GiB)]
    public void Agrees_with_the_speech_model_memory_tier(long memory)
    {
        bool standard = OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(OfflineTranslationTier.Auto, memory)
            == OfflineTranslationModelAdvisor.StandardPack;
        Assert.Equal(!AsrModelAdvisor.IsUnder8GiB(memory), standard);
    }
}
