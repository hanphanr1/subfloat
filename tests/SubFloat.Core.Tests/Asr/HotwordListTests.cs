using System.Text;
using SubFloat.Core.Asr;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Asr;

public sealed class HotwordListTests
{
    [Fact]
    public void BuiltIn_list_has_45_normalised_unique_terms_within_buffer_limit()
    {
        Assert.Equal(45, HotwordList.BuiltInTerms.Count);
        IReadOnlyList<string> list = HotwordList.Build(glossary: null);
        Assert.Equal(45, list.Count);
        Assert.Equal(list.Distinct(StringComparer.Ordinal).Count(), list.Count);
        Assert.True(Encoding.UTF8.GetByteCount(HotwordList.FormatBuffer(list)) <= HotwordList.MaxBufferBytes);
    }

    [Theory]
    [InlineData("kubernetes", "KUBERNETES")]
    [InlineData("Node.js", "NODE JS")]
    [InlineData("VS-Code", "VS CODE")]
    [InlineData("  open   source  ", "OPEN SOURCE")]
    [InlineData("it's ok", "IT'S OK")]
    [InlineData("a", null)]
    [InlineData("one two three four five", null)]
    [InlineData("tiếng việt", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Normalizes_and_filters_terms_deterministically(string raw, string? expected)
    {
        Assert.Equal(expected, HotwordList.NormalizeTerm(raw));
    }

    [Fact]
    public void Merges_glossary_sources_deduplicates_and_caps_at_200()
    {
        var terms = new List<GlossaryTerm>
        {
            new("Docker", "Docker"),          // duplicate of built-in
            new("SubFloat", "SubFloat"),      // new
            new("FastAPI", "FastAPI"),        // new
            new("GraphQL API", "GraphQL"),    // new multi-word
        };

        for (int i = 0; i < 300; i++)
        {
            terms.Add(new GlossaryTerm($"CustomTerm{i:D3}", $"Target{i:D3}"));
        }

        Glossary glossary = Glossary.Create(terms);
        IReadOnlyList<string> first = HotwordList.Build(glossary);
        IReadOnlyList<string> second = HotwordList.Build(glossary);

        Assert.Equal(HotwordList.MaxHotwords, first.Count);
        Assert.Equal(first, second); // deterministic ordering
        Assert.Equal(1, first.Count(static t => t == "DOCKER"));
        Assert.Contains("SUBFLOAT", first);
        Assert.Contains("FASTAPI", first);
        Assert.Contains("GRAPHQL API", first);
        Assert.True(Encoding.UTF8.GetByteCount(HotwordList.FormatBuffer(first)) <= HotwordList.MaxBufferBytes);
    }

    [Fact]
    public void Empty_glossary_returns_built_in_terms_only()
    {
        IReadOnlyList<string> list = HotwordList.Build(Glossary.Empty);
        Assert.Equal(HotwordList.BuiltInTerms, list);
    }
}
