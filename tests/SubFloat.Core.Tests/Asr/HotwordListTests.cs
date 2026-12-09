using System.Diagnostics;
using System.Text;
using SubFloat.Core.Asr;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Asr;

public sealed class HotwordListTests
{
    [Fact]
    public void BuiltIn_list_has_55_normalised_unique_terms_within_buffer_limit()
    {
        Assert.Equal(55, HotwordList.BuiltInTerms.Count);
        Assert.True(HotwordList.BuiltInTerms.Count <= HotwordList.HighScoreMaxHotwords);
        IReadOnlyList<string> list = HotwordList.Build(glossary: null);
        Assert.Equal(55, list.Count);
        Assert.Equal(list.Distinct(StringComparer.Ordinal).Count(), list.Count);

        string buffer = HotwordList.FormatBuffer(list);
        Assert.True(Encoding.UTF8.GetByteCount(buffer) <= HotwordList.MaxBufferBytes);
        Assert.Equal(list.Count, buffer.Split('\n').Length);
        Assert.False(buffer.StartsWith('\n'));
        Assert.False(buffer.EndsWith('\n'));

        foreach (string term in HotwordList.BuiltInTerms)
        {
            Assert.Equal(term, HotwordList.NormalizeTerm(term));
            Assert.InRange(term.Length, HotwordList.MinTermLength, HotwordList.MaxTermLength);
            Assert.InRange(term.Split(' ').Length, 1, HotwordList.MaxWordsPerTerm);
            Assert.All(term, static ch => Assert.True(
                ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '\'' or ' ',
                $"Built-in hotword contains invalid BPE character '{ch}'."));
        }
    }

    [Fact]
    public void FormatBuffer_handles_null_empty_and_multi_term_lists_deterministically()
    {
        Assert.Equal(string.Empty, HotwordList.FormatBuffer(null));
        Assert.Equal(string.Empty, HotwordList.FormatBuffer([]));
        Assert.Equal("PYTORCH", HotwordList.FormatBuffer(["PYTORCH"]));
        Assert.Equal("PYTORCH\nFASTAPI\nGRPC", HotwordList.FormatBuffer(["PYTORCH", "FASTAPI", "GRPC"]));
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
            terms.Add(new GlossaryTerm($"ZqxTerm{i:D3}", $"Target{i:D3}"));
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

    [Theory]
    [InlineData("TRANSFORMER", false)]
    [InlineData("DATASET", false)]
    [InlineData("DATASETS", false)]
    [InlineData("NEXT JS", false)]
    [InlineData("KUBERNETES", true)]
    [InlineData("POSTGRESQL", true)]
    [InlineData("SUBFLOAT", true)]
    [InlineData("FASTAPI", true)]
    public void Prefix_collision_guard_rejects_common_english_collisions_and_accepts_distinctive_terms(
        string term,
        bool expectedAccepted)
    {
        Assert.Equal(expectedAccepted, HotwordList.PassesPrefixCollisionGuard(term));
    }

    [Fact]
    public void Build_filters_colliding_glossary_terms_while_keeping_distinctive_ones()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("Transformer", "Transformer"),
            new GlossaryTerm("Dataset", "Dataset"),
            new GlossaryTerm("Datasets", "Datasets"),
            new GlossaryTerm("Next.js", "Next.js"),
            new GlossaryTerm("SubFloat", "SubFloat"),
            new GlossaryTerm("PyTorch", "PyTorch"),
        ]);

        IReadOnlyList<string> list = HotwordList.Build(glossary, includeBuiltIn: false);
        Assert.DoesNotContain("TRANSFORMER", list);
        Assert.DoesNotContain("DATASET", list);
        Assert.DoesNotContain("DATASETS", list);
        Assert.DoesNotContain("NEXT JS", list);
        Assert.Contains("SUBFLOAT", list);
        Assert.Contains("PYTORCH", list);
    }

    [Fact]
    public void BuiltIn_terms_pass_prefix_collision_guard_except_documented_empirically_vetted_set()
    {
        // Shipped 45 built-in terms are frozen by spec (0 false positives on the 650 s benchmark);
        // any future built-in addition must pass the common-English prefix-collision guard strictly.
        var grandfatheredVettedBuiltIns = new HashSet<string>(StringComparer.Ordinal)
        {
            "GRAPHQL",
            "PYTHON",
            "REACT",
            "RUST",
            "WINDOWS",
            "WHISPER",
            "MINIMAX",
            "MACHINE LEARNING",
            "OPEN SOURCE",
            "NODE JS",
            "TERRAFORM",
            "INTERNET",
            "DATABASE",
        };

        foreach (string term in HotwordList.BuiltInTerms)
        {
            bool passes = HotwordList.PassesPrefixCollisionGuard(term);
            if (!passes)
            {
                Assert.Contains(term, grandfatheredVettedBuiltIns);
            }
        }
    }

    [Theory]
    [InlineData(0, 1.5f)]
    [InlineData(45, 1.5f)]
    [InlineData(55, 1.5f)]
    [InlineData(60, 1.5f)]
    [InlineData(61, 1.25f)]
    [InlineData(200, 1.25f)]
    public void ResolveScore_keeps_1_5_up_to_60_terms_and_scales_to_1_25_above(int count, float expected)
    {
        Assert.Equal(expected, HotwordList.ResolveScore(count));
    }

    [Fact]
    public void Prefix_guard_embedded_resource_is_bounded_within_budget()
    {
        Assert.InRange(HotwordList.PrefixGuardResourceBytes, 1_024, 25 * 1024);
    }

    [Fact]
    public void LoadPrefixGuardTable_rejects_truncated_and_corrupt_streams()
    {
        // Header shorter than 8 bytes.
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream([1, 2, 3, 4])));

        // Truncated payload (declares 10 prefix5 entries = 38 bytes, provides 20 bytes).
        byte[] truncated = new byte[20];
        truncated[0] = 10;
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(truncated)));

        // Extra trailing bytes (declares 1 prefix5 entry = 11 bytes, provides 15 bytes).
        byte[] trailing = new byte[15];
        trailing[0] = 1;
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(trailing)));

        // Overflowing uint.MaxValue counts must fail cleanly with InvalidDataException.
        byte[] huge = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(huge)));

        // Unsorted prefix5 entries ([20, 10]) must fail loudly instead of breaking BinarySearch.
        byte[] unsortedP5 = [2, 0, 0, 0, 0, 0, 0, 0, 20, 0, 0, 10, 0, 0];
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(unsortedP5)));

        // Duplicate prefix5 entries ([10, 10]) must also fail.
        byte[] duplicateP5 = [2, 0, 0, 0, 0, 0, 0, 0, 10, 0, 0, 10, 0, 0];
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(duplicateP5)));

        // Unsorted and duplicate short34 entries must also fail.
        byte[] unsortedS34 = [0, 0, 0, 0, 2, 0, 0, 0, 30, 0, 0, 5, 0, 0];
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(unsortedS34)));

        byte[] duplicateS34 = [0, 0, 0, 0, 2, 0, 0, 0, 5, 0, 0, 5, 0, 0];
        Assert.Throws<InvalidDataException>(() => HotwordList.LoadPrefixGuardTable(new MemoryStream(duplicateS34)));
    }

    [Fact]
    public void Build_logs_only_rejection_count_without_term_text_when_glossary_terms_collide()
    {
        Glossary glossary = Glossary.Create(
        [
            new GlossaryTerm("Transformer", "Transformer"),
            new GlossaryTerm("Dataset", "Dataset"),
            new GlossaryTerm("Datasets", "Datasets"),
            new GlossaryTerm("Next.js", "Next.js"),
            new GlossaryTerm("SubFloat", "SubFloat"),
        ]);

        var messages = new List<string>();
        var listener = new CapturingTraceListener(messages);
        Trace.Listeners.Add(listener);
        try
        {
            _ = HotwordList.Build(glossary, includeBuiltIn: false);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        string? log = messages.FirstOrDefault(static m => m.Contains("HotwordList: skipped", StringComparison.Ordinal));
        Assert.NotNull(log);
        Assert.Contains("skipped 4 glossary term(s)", log, StringComparison.Ordinal);
        Assert.DoesNotContain("Transformer", log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Dataset", log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Next", log, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CapturingTraceListener(List<string> messages) : TraceListener
    {
        public override void Write(string? message)
        {
            if (message is not null)
            {
                messages.Add(message);
            }
        }

        public override void WriteLine(string? message)
        {
            if (message is not null)
            {
                messages.Add(message);
            }
        }
    }
}
