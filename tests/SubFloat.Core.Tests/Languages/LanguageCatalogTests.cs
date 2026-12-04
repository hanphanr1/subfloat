using System.Globalization;
using System.Linq;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;
using Xunit;

namespace SubFloat.Core.Tests.Languages;

public sealed class LanguageCatalogTests
{
    [Fact]
    public void SourceLanguages_ContainsAutoAndFiveSupportedLanguages()
    {
        var codes = LanguageCatalog.SourceLanguages.Select(l => l.Code).ToArray();
        Assert.Equal(new[] { "auto", "vi", "en", "ja", "ko", "zh" }, codes);
    }

    [Fact]
    public void TargetLanguages_ContainsFiveSupportedLanguagesWithoutAuto()
    {
        var codes = LanguageCatalog.TargetLanguages.Select(l => l.Code).ToArray();
        Assert.Equal(new[] { "vi", "en", "ja", "ko", "zh" }, codes);
        Assert.DoesNotContain(LanguageCatalog.TargetLanguages, l => l.Code == "auto");
    }

    [Fact]
    public void DefaultTargetLanguage_IsVietnamese()
    {
        Assert.Equal("vi", LanguageCatalog.DefaultTargetCode);
    }

    [Theory]
    [InlineData("vi", "Tiếng Việt", "Tiếng Việt", "Vietnamese", "vi")]
    [InlineData("en", "English", "Tiếng Anh", "English", "en")]
    [InlineData("ja", "日本語", "Tiếng Nhật", "Japanese", "ja")]
    [InlineData("ko", "한국어", "Tiếng Hàn", "Korean", "ko")]
    [InlineData("zh", "中文", "Tiếng Trung", "Chinese", "zh")]
    [InlineData("auto", "Tự động", "Tự động", "Auto-detect", null)]
    public void CatalogEntries_HaveExpectedNamesAndDecoderCodes(
        string code,
        string nativeName,
        string viName,
        string enName,
        string? decoderCode)
    {
        var info = LanguageCatalog.FindByCode(code);
        Assert.NotNull(info);
        Assert.Equal(nativeName, info!.NativeName);
        Assert.Equal(viName, info.VietnameseName);
        Assert.Equal(enName, info.EnglishName);
        Assert.Equal(decoderCode, info.DecoderCode);
    }

    [Fact]
    public void FindByCode_ReturnsNullForUnknownOrEmpty()
    {
        Assert.Null(LanguageCatalog.FindByCode(null));
        Assert.Null(LanguageCatalog.FindByCode(""));
        Assert.Null(LanguageCatalog.FindByCode("fr"));
    }

    [Fact]
    public void GetDisplayName_FollowsLocalizerCultureAndDefaultsToVietnamese()
    {
        var ja = LanguageCatalog.FindByCode("ja")!;
        var localizer = new Localizer();

        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        try
        {
            // Even when the host thread UI culture is English, default and vi Localizer must show Vietnamese.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Tiếng Nhật", ja.GetDisplayName());
            Assert.Equal("Tiếng Nhật", ja.GetDisplayName(localizer));

            localizer.SetCulture("en");
            Assert.Equal("Japanese", ja.GetDisplayName(localizer));

            localizer.SetCulture("vi");
            Assert.Equal("Tiếng Nhật", ja.GetDisplayName(localizer));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousUi;
        }
    }
}
