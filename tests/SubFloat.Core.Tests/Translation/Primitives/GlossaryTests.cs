using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class GlossaryTests
{
    [Fact]
    public void Apply_MatchesCaseInsensitivelyAndReportsMatchedEntries()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("SubFloat", "SubFloat"),
            new GlossaryTerm("caption overlay", "lớp phụ đề nổi"),
            new GlossaryTerm("unused term", "không dùng"),
        ]);

        GlossaryApplyResult result = glossary.Apply("Use SUBFLOAT for a crisp Caption Overlay in subfloat.");

        Assert.True(result.HasMatches);
        Assert.Equal("Use SubFloat for a crisp lớp phụ đề nổi in SubFloat.", result.Text);
        Assert.Equal(2, result.Matches.Count);

        Assert.Equal("SubFloat", result.Matches[0].Term.Source);
        Assert.Equal(2, result.Matches[0].Count);

        Assert.Equal("caption overlay", result.Matches[1].Term.Source);
        Assert.Equal(1, result.Matches[1].Count);
    }

    [Fact]
    public void Apply_RespectsWordBoundariesForLatinAndAllowsCjkSubstrings()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("cat", "mèo"),
            new GlossaryTerm("東京", "Tokyo"),
        ]);

        GlossaryApplyResult latin = glossary.Apply("The Cat sat near a caterpillar and scatter.");
        Assert.Equal("The mèo sat near a caterpillar and scatter.", latin.Text);
        Assert.Single(latin.Matches);
        Assert.Equal(1, latin.Matches[0].Count);

        GlossaryApplyResult cjk = glossary.Apply("私は東京に行きます");
        Assert.Equal("私はTokyoに行きます", cjk.Text);
        Assert.Single(cjk.Matches);
        Assert.Equal("東京", cjk.Matches[0].Term.Source);
    }

    [Fact]
    public void Apply_RespectsVietnameseDiacriticsAndNfcNormalization()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("Tiếng Việt", "Vietnamese"),
            new GlossaryTerm("bàn", "table"),
        ]);

        // NFD decomposed "Tiếng Việt" plus distinct diacritic word "bạn" (friend) vs "Bàn" (table).
        string input = "Học Tie\u0302\u0301ng Vie\u0323\u0302t cùng bạn ở Bàn.";
        GlossaryApplyResult result = glossary.Apply(input);

        Assert.Equal("Học Vietnamese cùng bạn ở table.", result.Text);
        Assert.Equal(2, result.Matches.Count);

        // Non-ASCII initial letter case-folding (Đ / đ)
        Glossary nonAsciiStart = Glossary.Create([new GlossaryTerm("Đà Nẵng", "Da Nang")]);
        GlossaryApplyResult nonAsciiResult = nonAsciiStart.Apply("Chuyến đi đà nẵng rất đẹp.");
        Assert.Equal("Chuyến đi Da Nang rất đẹp.", nonAsciiResult.Text);
        Assert.Single(nonAsciiResult.Matches);
    }

    [Fact]
    public void Apply_PrefersLongestMatchAtSamePosition()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("New York", "New York"),
            new GlossaryTerm("New York City", "Thành phố New York"),
        ]);

        GlossaryApplyResult result = glossary.Apply("Welcome to new york city and new york.");

        Assert.Equal("Welcome to Thành phố New York and New York.", result.Text);
        Assert.Equal(2, result.Matches.Count);
    }

    [Fact]
    public void Hash_IsStableAcrossOrderCaseAndUnicodeNormalization_AndChangesOnMutation()
    {
        Glossary first = Glossary.Create(
        [
            new GlossaryTerm("Beta", "B"),
            new GlossaryTerm("Alpha", "A"),
        ]);

        Glossary reorderedAndRecased = Glossary.Create(
        [
            new GlossaryTerm("ALPHA", "A"),
            new GlossaryTerm("beta", "B"),
        ]);

        Assert.Equal(64, first.Hash.Length);
        Assert.Equal(first.Hash, reorderedAndRecased.Hash);

        // NFD vs NFC source produces identical hash
        Glossary nfd = Glossary.Create([new GlossaryTerm("Tie\u0302\u0301ng", "VN")]);
        Glossary nfc = Glossary.Create([new GlossaryTerm("Tiếng", "VN")]);
        Assert.Equal(nfc.Hash, nfd.Hash);

        // Length-prefixed framing prevents ("a","bc") colliding with ("ab","c")
        Glossary pair1 = Glossary.Create([new GlossaryTerm("a", "bc")]);
        Glossary pair2 = Glossary.Create([new GlossaryTerm("ab", "c")]);
        Assert.NotEqual(pair1.Hash, pair2.Hash);

        Assert.NotEqual(Glossary.Empty.Hash, first.Hash);
    }

    [Fact]
    public void Create_FromSettingsGlossaryEntries_SkipsBlankAndDeduplicates()
    {
        var entries = new[]
        {
            new GlossaryEntry { Source = "  ", Target = "ignored" },
            new GlossaryEntry { Source = "missingTarget", Target = "  " },
            new GlossaryEntry { Source = "API", Target = "API" },
            new GlossaryEntry { Source = "api", Target = "giao diện lập trình" },
        };

        Glossary glossary = Glossary.Create(entries);

        Assert.Equal(1, glossary.Count);
        Assert.Equal("API", glossary.Entries[0].Target);
    }

    [Fact]
    public void Pathological_TenThousandGlossaryEntriesAnd100KbText_AreBoundedAndFast()
    {
        var terms = new List<GlossaryTerm>(10_000);
        for (int i = 0; i < 10_000; i++)
        {
            terms.Add(new GlossaryTerm($"term{i:D5}", $"dich{i:D5}"));
        }

        Glossary glossary = Glossary.Create(terms);

        Assert.Equal(Glossary.MaxEntries, glossary.Count);
        Assert.True(glossary.Truncated);
        Assert.Equal(10_000 - Glossary.MaxEntries, glossary.DroppedEntries);

        // Build ~100 kB text containing a few early terms and mostly non-matching words
        string chunk = "The quick brown fox jumps over term00001 and term00042 every morning. ";
        int repeatCount = (100_000 / chunk.Length) + 1;
        string largeText = string.Concat(Enumerable.Repeat(chunk, repeatCount));

        GlossaryApplyResult applied = glossary.Apply(largeText);

        Assert.True(applied.HasMatches);
        Assert.Equal(2, applied.Matches.Count);
        Assert.Equal(repeatCount, applied.Matches[0].Count);
        Assert.Equal(repeatCount, applied.Matches[1].Count);
        Assert.Contains("dich00001", applied.Text, StringComparison.Ordinal);
        Assert.Contains("dich00042", applied.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ExposesTruncatedAndDroppedEntriesIndicator()
    {
        Assert.True(Glossary.Empty.IsEmpty);
        Assert.False(Glossary.Empty.Truncated);
        Assert.Equal(0, Glossary.Empty.DroppedEntries);

        // Exact cap + trailing blanks must not report truncation
        var atCap = new List<GlossaryTerm>(Glossary.MaxEntries + 2);
        for (int i = 0; i < Glossary.MaxEntries; i++)
        {
            atCap.Add(new GlossaryTerm($"t{i:D4}", $"d{i:D4}"));
        }

        atCap.Add(new GlossaryTerm("   ", "ignored"));
        atCap.Add(new GlossaryTerm("ignored", "   "));

        Glossary exact = Glossary.Create(atCap);
        Assert.Equal(Glossary.MaxEntries, exact.Count);
        Assert.False(exact.Truncated);
        Assert.Equal(0, exact.DroppedEntries);

        // 1,100 distinct entries -> 76 dropped and Truncated == true
        var overCap = new List<GlossaryTerm>(1_100);
        for (int i = 0; i < 1_100; i++)
        {
            overCap.Add(new GlossaryTerm($"t{i:D4}", $"d{i:D4}"));
        }

        Glossary truncated = Glossary.Create(overCap);
        Assert.Equal(Glossary.MaxEntries, truncated.Count);
        Assert.True(truncated.Truncated);
        Assert.Equal(1_100 - Glossary.MaxEntries, truncated.DroppedEntries);
        Assert.False(truncated.Apply("t1050").HasMatches);
    }

    [Fact]
    public void Create_DroppedEntriesCountsOnlyDistinctValidEntriesAfterCap()
    {
        var duplicatesAndOverlong = new List<GlossaryTerm>(Glossary.MaxEntries + 30);
        for (int i = 0; i < Glossary.MaxEntries; i++)
        {
            duplicatesAndOverlong.Add(new GlossaryTerm($"t{i:D4}", $"d{i:D4}"));
        }

        // Duplicates of retained entries and over-long terms must not increment DroppedEntries
        for (int i = 0; i < 20; i++)
        {
            duplicatesAndOverlong.Add(new GlossaryTerm($"T{i:D4}", "dup"));
        }

        string overlong = new string('x', Glossary.MaxTermLength + 10);
        for (int i = 0; i < 10; i++)
        {
            duplicatesAndOverlong.Add(new GlossaryTerm(overlong + i, "val"));
            duplicatesAndOverlong.Add(new GlossaryTerm($"longVal{i}", overlong));
        }

        Glossary noDistinctDrops = Glossary.Create(duplicatesAndOverlong);
        Assert.Equal(Glossary.MaxEntries, noDistinctDrops.Count);
        Assert.False(noDistinctDrops.Truncated);
        Assert.Equal(0, noDistinctDrops.DroppedEntries);

        // Distinct dropped entries are counted once each regardless of case duplicates
        duplicatesAndOverlong.Add(new GlossaryTerm("OverflowOne", "a"));
        duplicatesAndOverlong.Add(new GlossaryTerm("overflowone", "b"));
        duplicatesAndOverlong.Add(new GlossaryTerm("OVERFLOWONE", "c"));
        duplicatesAndOverlong.Add(new GlossaryTerm("OverflowTwo", "d"));

        Glossary withDistinctDrops = Glossary.Create(duplicatesAndOverlong);
        Assert.Equal(Glossary.MaxEntries, withDistinctDrops.Count);
        Assert.True(withDistinctDrops.Truncated);
        Assert.Equal(2, withDistinctDrops.DroppedEntries);
    }
}
