using System.Reflection;
using SubFloat.Core.Text;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class HallucinationFilterTests
{
    private readonly HallucinationFilter filter = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\n  ")]
    [InlineData("...")]
    [InlineData("?!.,—")]
    [InlineData("。。。")]
    public void Evaluate_EmptyOrPunctuationOnly_DropsWithEmptyOrPunctuationReason(string? input)
    {
        var result = filter.Evaluate(input, "en", isLowEnergy: false);

        Assert.True(result.IsHallucination);
        Assert.Equal(HallucinationDropReason.EmptyOrPunctuation, result.Reason);
        Assert.Equal(string.Empty, result.CleanedText);
    }

    [Theory]
    [InlineData("[Music]", "en")]
    [InlineData("(Applause) [Silence]", "en")]
    [InlineData("<|nospeech|>", "en")]
    [InlineData("♪ ♪", "en")]
    [InlineData("【音楽】", "ja")]
    [InlineData("[Nhạc]", "vi")]
    public void Evaluate_NonSpeechTagsOnly_DropsWithNonSpeechTagReason(string input, string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: false);

        Assert.True(result.IsHallucination);
        Assert.Equal(HallucinationDropReason.NonSpeechTag, result.Reason);
    }

    [Theory]
    [InlineData("no no no no", "en")]
    [InlineData("the end the end the end", "en")]
    [InlineData("Thank you, thank you, thank you.", "en")]
    [InlineData("xin chào xin chào xin chào", "vi")]
    [InlineData("ああああ", "ja")]
    [InlineData("ありがとうありがとうありがとう", "ja")]
    [InlineData("谢谢谢谢谢谢", "zh")]
    [InlineData("はいはいはいはい", "ja")]
    [InlineData("Dạ dạ dạ dạ", "vi")]
    public void Evaluate_ShortWholeSegmentRepeats_DropsAtLowEnergy(string input, string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: true);

        Assert.True(result.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, result.Reason);
    }

    [Theory]
    [InlineData("No no no no.", "en")]
    [InlineData("No, no, no, no, no!", "en")]
    [InlineData("Go go go go go go!", "en")]
    [InlineData("Very very very very good", "en")]
    [InlineData("对对对对对对", "zh")]
    [InlineData("好好好好好", "zh")]
    [InlineData("谢谢谢谢", "zh")]
    [InlineData("はいはいはいはい", "ja")]
    [InlineData("ドキドキドキドキドキ", "ja")]
    [InlineData("Dạ dạ dạ dạ", "vi")]
    [InlineData("Ba bà bá bạ ba", "vi")]
    [InlineData("Má mà mả mã ma", "vi")]
    public void Evaluate_ShortRealRepeatedUtterances_AreKeptAtNormalEnergy(string input, string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: false);

        Assert.False(result.IsHallucination);
        Assert.True(result.IsKept);
        Assert.Equal(HallucinationDropReason.None, result.Reason);
        Assert.Equal(input, result.CleanedText);
    }

    [Theory]
    [InlineData("Ba bà bá bạ ba", "vi")]
    [InlineData("Má mà mả mã ma", "vi")]
    public void Evaluate_VietnameseToneDistinctSequences_AreNotTreatedAsLoopsEvenAtLowEnergy(string input, string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: true);

        Assert.False(result.IsHallucination);
        Assert.True(result.IsKept);
        Assert.Equal(HallucinationDropReason.None, result.Reason);
        Assert.Equal(input, result.CleanedText);
    }

    [Theory]
    [InlineData("Yes.", "en")]
    [InlineData("No.", "en")]
    [InlineData("no no no", "en")]
    [InlineData("Vâng.", "vi")]
    [InlineData("Không.", "vi")]
    [InlineData("はい。", "ja")]
    [InlineData("是的。", "zh")]
    public void Evaluate_RealShortAnswersAndGenuineTripleRepeat_AreKept(string input, string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: true);

        Assert.False(result.IsHallucination);
        Assert.True(result.IsKept);
        Assert.Equal(HallucinationDropReason.None, result.Reason);
        Assert.Equal(input, result.CleanedText);
    }

    [Theory]
    [InlineData("価格は100000円です。", "ja")]
    [InlineData("人口は10000人です。", "ja")]
    [InlineData("一共10000元。", "zh")]
    [InlineData("他说哈哈哈哈太好笑了", "zh")]
    [InlineData("すごーーーーい", "ja")]
    [InlineData("どんどんどん進む", "ja")]
    [InlineData("I said go, go, go, go now and we left the building quickly after that", "en")]
    [InlineData("she said bye bye bye bye", "en")]
    public void Evaluate_RealSpeechWithNumbersModifiersLaughterAndShortRepeats_IsKeptAtNormalEnergy(
        string input,
        string language)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: false);

        Assert.False(result.IsHallucination);
        Assert.True(result.IsKept);
        Assert.Equal(HallucinationDropReason.None, result.Reason);
        Assert.Equal(input, result.CleanedText);
    }

    [Fact]
    public void Evaluate_RealRunawayLoops_AreDropped()
    {
        string tenPhrasesEn = string.Join(" ", Enumerable.Repeat("see you later", 10));
        var enPhraseResult = filter.Evaluate(tenPhrasesEn, "en", isLowEnergy: false);
        Assert.True(enPhraseResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, enPhraseResult.Reason);

        string thirtyTokensEn = string.Join(" ", Enumerable.Repeat("yeah", 30));
        var enTokenResult = filter.Evaluate(thirtyTokensEn, "en", isLowEnergy: false);
        Assert.True(enTokenResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, enTokenResult.Reason);

        string tenPhrasesJa = string.Concat(Enumerable.Repeat("ありがとう", 10));
        var jaPhraseResult = filter.Evaluate(tenPhrasesJa, "ja", isLowEnergy: false);
        Assert.True(jaPhraseResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, jaPhraseResult.Reason);

        string sixLongPhrasesJa = string.Concat(Enumerable.Repeat("ありがとうございます", 6));
        var jaLongPhraseResult = filter.Evaluate(sixLongPhrasesJa, "ja", isLowEnergy: false);
        Assert.True(jaLongPhraseResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, jaLongPhraseResult.Reason);

        string fivePhrasesZh = string.Concat(Enumerable.Repeat("谢谢大家", 5));
        var zhPhraseResult = filter.Evaluate(fivePhrasesZh, "zh", isLowEnergy: false);
        Assert.True(zhPhraseResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, zhPhraseResult.Reason);

        string thirtyCharsZh = new string('啊', 30);
        var zhTokenResult = filter.Evaluate(thirtyCharsZh, "zh", isLowEnergy: false);
        Assert.True(zhTokenResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.NgramLoop, zhTokenResult.Reason);
    }

    [Theory]
    [InlineData("Cảm ơn các bạn đã xem video.", "vi", 4)]
    [InlineData("Hãy subscribe cho kênh", "vi", 4)]
    [InlineData("Hãy subscribe cho kênh", "vi", 3)]
    [InlineData("我不知道", "zh", 4)]
    public void Evaluate_LongWholeSegmentNgramLoopsDropAtNormalEnergy(string phrase, string language, int repeats)
    {
        string separator = TextUnits.IsCharacterLanguage(language) ? "" : " ";
        string input = string.Join(separator, Enumerable.Repeat(phrase, repeats));

        var result = filter.Evaluate(input, language, isLowEnergy: false);

        Assert.Equal(HallucinationDropReason.NgramLoop, result.Reason);
        Assert.True(result.IsHallucination);
        Assert.Empty(result.CleanedText);
    }

    [Theory]
    [InlineData("Xin chào các bạn các bạn các bạn các bạn các bạn các bạn các bạn", "vi", "Xin chào các bạn")]
    [InlineData("thank you thank you thank you thank you thank you thank you", "en", "thank you")]
    [InlineData("啊啊啊啊啊啊啊啊啊", "zh", "啊")]
    [InlineData("今天天气很好谢谢谢谢谢谢谢谢谢谢谢谢谢谢谢谢", "zh", "今天天气很好")]
    public void Evaluate_TrimsLoopsBelowWholeDropThresholdOrAfterSpeech(string input, string language, string expected)
    {
        var result = filter.Evaluate(input, language, isLowEnergy: false);

        Assert.True(result.IsKept);
        Assert.Equal(HallucinationDropReason.None, result.Reason);
        Assert.Equal(expected, result.CleanedText);
    }

    [Fact]
    public void Evaluate_TrailingRunawayLoopAfterRealSpeech_CutsLoopKeepingOneOccurrence()
    {
        string enInput = "We reviewed the quarterly figures and agreed on the next milestones. "
            + string.Join(" ", Enumerable.Repeat("thank you", 6));
        var enResult = filter.Evaluate(enInput, "en", isLowEnergy: false);
        Assert.False(enResult.IsHallucination);
        Assert.Equal("We reviewed the quarterly figures and agreed on the next milestones. thank you", enResult.CleanedText);

        string jaInput = "今日はとても天気がいいので公園に散歩に行きましょう。" + new string('あ', 10);
        var jaResult = filter.Evaluate(jaInput, "ja", isLowEnergy: false);
        Assert.False(jaResult.IsHallucination);
        Assert.Equal("今日はとても天気がいいので公園に散歩に行きましょう。あ", jaResult.CleanedText);

        string jaLeadingLoop = string.Concat(Enumerable.Repeat("はい", 6)) + "、わかりました";
        var jaLeadingResult = filter.Evaluate(jaLeadingLoop, "ja", isLowEnergy: false);
        Assert.False(jaLeadingResult.IsHallucination);
        Assert.Equal("はい、わかりました", jaLeadingResult.CleanedText);

        string enAndThen = "I went to the store " + string.Join(" ", Enumerable.Repeat("and then", 9));
        var enAndThenResult = filter.Evaluate(enAndThen, "en", isLowEnergy: false);
        Assert.False(enAndThenResult.IsHallucination);
        Assert.Equal("I went to the store and then", enAndThenResult.CleanedText);
    }

    [Theory]
    [InlineData("Thank you for watching.", "en")]
    [InlineData("Please subscribe!", "en")]
    [InlineData("Cảm ơn các bạn đã theo dõi.", "vi")]
    [InlineData("Cam on cac ban da theo doi", "vi")]
    [InlineData("ご視聴ありがとうございました。", "ja")]
    [InlineData("시청해 주셔서 감사합니다.", "ko")]
    [InlineData("感谢观看。", "zh")]
    public void Evaluate_PerLanguageStockPhrases_DroppedOnlyWhenLowEnergy(string phrase, string language)
    {
        var lowEnergyResult = filter.Evaluate(phrase, language, isLowEnergy: true);
        Assert.True(lowEnergyResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.LowEnergyStockPhrase, lowEnergyResult.Reason);

        var normalEnergyResult = filter.Evaluate(phrase, language, isLowEnergy: false);
        Assert.False(normalEnergyResult.IsHallucination);
        Assert.Equal(HallucinationDropReason.None, normalEnergyResult.Reason);
        Assert.NotEmpty(normalEnergyResult.CleanedText);
    }

    [Fact]
    public void Evaluate_RmsNearNoiseFloor_GatesStockPhraseFilter()
    {
        // Noise floor 0.002 -> low-energy threshold max(0.005, 0.002 * 2.5) = 0.005
        var lowEnergy = filter.Evaluate("Thank you for watching.", "en", segmentRms: 0.003f, noiseFloorRms: 0.002f);
        Assert.True(lowEnergy.IsHallucination);
        Assert.Equal(HallucinationDropReason.LowEnergyStockPhrase, lowEnergy.Reason);

        var speechEnergy = filter.Evaluate("Thank you for watching.", "en", segmentRms: 0.08f, noiseFloorRms: 0.002f);
        Assert.False(speechEnergy.IsHallucination);
        Assert.Equal(HallucinationDropReason.None, speechEnergy.Reason);
    }

    [Fact]
    public void StockPhrasesDataFile_IsEmbeddedWithOriginCommentAndCoversSupportedLanguages()
    {
        Assembly coreAssembly = typeof(HallucinationFilter).Assembly;
        const string resourceName = "SubFloat.Core.Text.Data.stock-phrases.txt";

        using Stream? stream = coreAssembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);

        using var reader = new StreamReader(stream!);
        string content = reader.ReadToEnd();
        Assert.Contains("# Origin:", content, StringComparison.Ordinal);

        foreach (string lang in new[] { "en", "vi", "ja", "ko", "zh" })
        {
            Assert.True(HallucinationFilter.StockPhrasesByLanguage.TryGetValue(lang, out var phrases));
            Assert.NotEmpty(phrases!);
        }
    }
}
