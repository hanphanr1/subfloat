using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtSentenceTests
{
    [Theory]
    [InlineData("Okay. So today", 5)]
    [InlineData("Really?! Yes we can", 8)]
    [InlineData("He said \"go.\" Then left", 13)]
    [InlineData("Wait... so we go", 16)]
    [InlineData("It costs 3.5 dollars", 20)]
    [InlineData("No inner boundary.", 18)]
    [InlineData("Dr. Smith said hello", 20)]
    [InlineData("Mrs. Jones agreed. Then we left", 18)]
    [InlineData("The U.S. economy grew", 21)]
    [InlineData("Use a cache, e.g. Redis", 23)]
    [InlineData("J. Smith wrote it", 17)]
    [InlineData("We shipped 2.0. Then we rested", 15)]
    public void Inner_sentence_end_splits_only_before_a_following_word(string text, int expected) =>
        Assert.Equal(expected, OpusMtText.FindInnerSentenceEnd(text, 0));

    [Theory]
    [InlineData("Okay.", "So today we test", "So today we test the new model")]
    [InlineData("Good evening, everyone.", "Tomorrow brings clear skies", "Tomorrow brings clear skies to the valley")]
    public async Task Inner_sentence_survives_and_the_completed_sentence_is_not_decoded_again(
        string first, string trailing, string longer)
    {
        using var packs = FakePackRoot.All();
        var native = new FakeOpusMtNative
        {
            Transform = (_, input) => input.StartsWith(first, StringComparison.Ordinal)
                ? "Xin chào mọi người."
                : "Chúng tôi sẽ thử mô hình mới vào ngày mai.",
        };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);
        CancellationToken ct = TestContext.Current.CancellationToken;
        TranslationRequest Prefix(string tail) => new($"{first} {tail}", "en", "vi", isPartial: true);

        TranslationResult result = await translator.TranslateAsync(Prefix(trailing), ct);
        Assert.True(result.IsSuccess);
        Assert.StartsWith("Xin chào mọi người.", result.Text, StringComparison.Ordinal);
        Assert.Contains("mô hình mới", result.Text, StringComparison.Ordinal);
        Assert.Equal(1, native.TranslateCalls);
        Assert.Equal(2, native.Batches.Last().Lines.Length);

        result = await translator.TranslateAsync(Prefix(longer), ct);
        Assert.True(result.IsSuccess);
        Assert.StartsWith("Xin chào mọi người.", result.Text, StringComparison.Ordinal);
        Assert.Equal(2, native.TranslateCalls);
        Assert.StartsWith(longer, Assert.Single(native.Batches.Last().Lines), StringComparison.Ordinal);
        Assert.Single(native.Batches.SelectMany(batch => batch.Lines), input => input.StartsWith(first, StringComparison.Ordinal));

        await translator.UnloadAsync(ct);
        Assert.Equal(0, native.LiveModels);
        Assert.Empty(translator.LoadedPackIds);
        Assert.True((await translator.TranslateAsync(Prefix(longer), ct)).IsSuccess);
        Assert.Equal(3, native.TranslateCalls);
        Assert.Equal(2, native.Batches.Last().Lines.Length);
    }

    [Fact]
    public async Task Cache_evicts_its_oldest_sentence_after_many_distinct_prefixes()
    {
        using var packs = FakePackRoot.All();
        var native = new FakeOpusMtNative { Transform = static (_, _) => "Chúng tôi có thể thử lại vào ngày mai." };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string tail = " We will test the new model tomorrow";
        var first = new TranslationRequest("Hello, team." + tail, "en", "vi", isPartial: true);
        Assert.True((await translator.TranslateAsync(first, ct)).IsSuccess);

        for (int i = 0; i < 64; i++)
        {
            string name = new string((char)('a' + (i / 8)), 1) + (char)('a' + (i % 8));
            Assert.True((await translator.TranslateAsync(new($"Welcome, team {name}." + tail, "en", "vi", isPartial: true), ct)).IsSuccess);
        }

        int priorCalls = native.TranslateCalls;
        Assert.True((await translator.TranslateAsync(first, ct)).IsSuccess);
        Assert.Equal(priorCalls + 1, native.TranslateCalls);
        Assert.Equal(2, native.Batches.Last().Lines.Length);
    }

    [Fact]
    public async Task Long_multi_sentence_input_keeps_the_packed_segment_path()
    {
        using var packs = FakePackRoot.All();
        var native = new FakeOpusMtNative();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);
        string text = string.Join(' ', Enumerable.Repeat("This sentence is part of a long monologue.", 12));
        Assert.True(text.Length > OpusMtTranslatorOptions.DefaultMaxSegmentChars);

        Assert.True((await translator.TranslateAsync(new(text, "en", "vi"), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(1, native.TranslateCalls);
        Assert.True(native.Batches.Last().Lines.Length < 12, "short sentences stay packed into bounded segments");
    }
}
