using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>
/// m-r3-2 punctuation sanitiser, the Vietnamese-calibrated SevereOmission guard, the "C #" repair, and the masking
/// policy of enhanced packs.
/// </summary>
public sealed class OpusMtSentenceGuardTests
{
    [Theory]
    [InlineData("we cancel the request,. then fall back", "we cancel the request, then fall back")]
    [InlineData("we cancel the request., then fall back", "we cancel the request, then fall back")]
    [InlineData("we cancel the request,, then fall back", "we cancel the request, then fall back")]
    [InlineData("first this;. then that", "first this; then that")]
    [InlineData("the reason:. latency", "the reason: latency")]
    [InlineData("it keeps going,.", "it keeps going.")]
    [InlineData("I think... we should ship the standard build", "I think, we should ship the standard build")]
    [InlineData("I think ... we should ship", "I think, we should ship")]
    [InlineData("I think… we should ship", "I think, we should ship")]
    [InlineData("so it is standard...", null)]
    [InlineData("...and then it ships", null)]
    [InlineData("Version 2.5, then 3.0.", null)]
    [InlineData("Visit the U.S., then Canada", null)]
    [InlineData("A plain sentence.", null)]
    public void Asr_punctuation_artifacts_are_collapsed(string input, string? expected) =>
        Assert.Equal(expected, OpusMtText.SanitizePunctuation(input));

    [Fact]
    public void Shaping_feeds_the_sanitised_text_to_the_model()
    {
        OpusMtSegmentShape shape = OpusMtText.ShapeSegment("the standard,. it is the standard... model", "en");

        Assert.Equal("The standard, it is the standard, model.", shape.ShapedText);
    }

    [Theory]
    [InlineData("chuyển sang C #.", "chuyển sang C#.")]
    [InlineData("C # và F#", "C# và F#")]
    [InlineData("kênh C # đầy", "kênh C# đầy")]
    [InlineData("ABC #1", null)]
    [InlineData("C #3", null)]
    [InlineData("không có gì", null)]
    public void Spaced_csharp_is_repaired(string input, string? expected) =>
        Assert.Equal(expected, OpusMtText.RepairKnownNames(input));

    [Theory]
    [InlineData("Use the standard build so that every caption stays readable.", "chuẩn...")]
    [InlineData("Instead of polling on a timer, each worker pushes events over a bounded channel.", "Thay vì polling.")]
    public void Severely_truncated_vietnamese_is_an_omission(string source, string output) =>
        Assert.Equal(OpusMtDegenerationReason.SevereOmission, OpusMtDegenerationGuard.Detect(source, output, "en", "vi"));

    [Theory]
    [InlineData("Before you rebase the Git branch, commit the changes you want to keep.", "Trước khi bạn rebase Git branch, commit những thay đổi bạn muốn giữ.")]
    [InlineData("If the GPU runs out of VRAM, shrink the batch.", "Nếu GPU hết VRAM, hãy thu nhỏ lô.")]
    [InlineData("Hello there.", "Xin chào.")]
    [InlineData("Thank you very much.", "Cảm ơn.")]
    public void Complete_or_short_translations_are_not_omissions(string source, string output) =>
        Assert.NotEqual(OpusMtDegenerationReason.SevereOmission, OpusMtDegenerationGuard.Detect(source, output, "en", "vi"));

    [Fact]
    public void Omission_guard_is_only_for_english_to_vietnamese() =>
        Assert.Equal(
            OpusMtDegenerationReason.None,
            OpusMtDegenerationGuard.Detect("Use the standard build so that every caption stays readable.", "Standard.", "vi", "en"));

    [Theory]
    [InlineData("Instead of polling on a timer, each worker pushes events so idle CPU stays near zero.", true)]
    [InlineData("Switching that parser to spans dropped p95 latency.", true)]
    [InlineData("Each worker and every token in the queue is accounted for.", true)]
    [InlineData("Polling shows the senator ahead by five points.", false)]
    [InlineData("Every worker at the factory went home early.", false)]
    [InlineData("He wants to commit to the team.", false)]
    [InlineData("A quick thanks to everyone who supports the project.", false)]
    public void Developer_words_are_kept_only_in_technical_sentences(string sentence, bool technical) =>
        Assert.Equal(technical, OpusMtEnhancedTerms.IsTechnical(sentence, null));

    [Fact]
    public void Enhanced_masking_keeps_dev_words_and_identifiers_but_not_names_the_model_preserves()
    {
        Glossary user = Glossary.Create([new GlossaryTerm("TypeScript", "TypeScript"), new GlossaryTerm("frontend", "giao diện")]);
        const string sentence = "Each worker compiles the TypeScript frontend to int8 and sends a pull request from C#.";

        OpusMtPlaceholderMasker mask = OpusMtPlaceholderMasker.Mask(sentence, OpusMtEnhancedTerms.Select(sentence, user));

        Assert.Contains("TypeScript", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("worker", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("frontend", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("int8", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("pull request", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("C#", mask.Input, StringComparison.Ordinal);
        Assert.Equal(
            "Mỗi worker biên dịch TypeScript giao diện sang int8 và gửi pull request từ C#.",
            mask.Restore("Mỗi K1 biên dịch TypeScript K2 sang K3 và gửi K4 từ K5."));
    }

    [Fact]
    public void Enhanced_masking_honours_custom_user_keep_terms_but_leaves_default_tech_names_to_the_model()
    {
        // LC-P0E-1a m6: only identity entries that the default tech glossary already holds are left to the model.
        Glossary user = Glossary.Create(
        [
            new GlossaryTerm("TypeScript", "TypeScript"),
            new GlossaryTerm("Burn Scar Mapper", "Burn Scar Mapper"),
            new GlossaryTerm("orbiter", "orbiter"),
        ]);
        const string sentence = "The Burn Scar Mapper team ported the orbiter tools to TypeScript.";

        OpusMtPlaceholderMasker mask = OpusMtPlaceholderMasker.Mask(sentence, OpusMtEnhancedTerms.Select(sentence, user));

        Assert.Contains("TypeScript", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("Burn Scar Mapper", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("orbiter", mask.Input, StringComparison.Ordinal);
        Assert.Equal(
            "Nhóm Burn Scar Mapper đã chuyển các công cụ orbiter sang TypeScript.",
            mask.Restore("Nhóm K1 đã chuyển các công cụ K2 sang TypeScript."));
    }

    [Theory]
    [InlineData("Let's take a look under the hood at how it schedules jobs.", "Cùng xem K1 cách nó lên lịch.", "Cùng xem bên trong cách nó lên lịch.")]
    [InlineData("First, spin up PostgreSQL and Redis.", "Đầu tiên, K1 PostgreSQL và Redis.", "Đầu tiên, khởi chạy PostgreSQL và Redis.")]
    public void Enhanced_masking_substitutes_eval_proven_idioms(string sentence, string model, string expected)
    {
        OpusMtPlaceholderMasker mask = OpusMtPlaceholderMasker.Mask(sentence, OpusMtEnhancedTerms.Select(sentence, null));

        Assert.Equal(expected, mask.Restore(model));
    }

    [Fact]
    public void Developer_idioms_are_substituted_only_in_technical_sentences_and_never_make_one_technical()
    {
        const string everyday = "The kids spin up the top under the hood of the old car.";

        OpusMtPlaceholderMasker mask = OpusMtPlaceholderMasker.Mask(everyday, OpusMtEnhancedTerms.Select(everyday, null));

        Assert.False(OpusMtEnhancedTerms.IsTechnical(everyday, null));
        Assert.Contains("spin up", mask.Input, StringComparison.Ordinal);
        Assert.DoesNotContain("under the hood", mask.Input, StringComparison.Ordinal);
    }

    [Fact]
    public void Enhanced_masking_leaves_everyday_sentences_alone()
    {
        const string sentence = "Polling shows the vote is close.";

        OpusMtPlaceholderMasker mask = OpusMtPlaceholderMasker.Mask(sentence, OpusMtEnhancedTerms.Select(sentence, null));

        Assert.Equal(sentence, mask.Input);
    }

    [Fact]
    public void Enhanced_term_selection_is_cached_per_user_glossary()
    {
        Glossary user = Glossary.Create([new GlossaryTerm("frontend", "giao diện")]);

        Assert.Same(OpusMtEnhancedTerms.Select("A CPU worker.", user), OpusMtEnhancedTerms.Select("A GPU token.", user));
        Assert.Same(OpusMtEnhancedTerms.Select("Hello there.", null), OpusMtEnhancedTerms.Select("Good morning.", null));
    }
}
