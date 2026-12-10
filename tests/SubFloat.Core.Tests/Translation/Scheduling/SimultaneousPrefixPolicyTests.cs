using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

public sealed class SimultaneousPrefixPolicyTests
{
    [Theory]
    [InlineData("Let's check this out, and", "Let's check this out,", 4)]
    [InlineData("Check your microphone level.", "Check your microphone level.", 4)]
    [InlineData("Does it run locally? Yes", "Does it run locally?", 4)]
    [InlineData("Watch out for leaks! Next", "Watch out for leaks!", 4)]
    [InlineData("First step done; now", "First step done;", 3)]
    [InlineData("Here is the catch: when", "Here is the catch:", 4)]
    [InlineData("Wait a second—let's check", "Wait a second—", 3)]
    public void Punctuation_boundary_commits_clean_clause_without_trailing_words(
        string input,
        string expectedPrefix,
        int expectedUnits)
    {
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.True(decision.ShouldCommit);
        Assert.False(decision.ShouldArmDwell);
        Assert.Equal(PrefixCommitReason.Punctuation, decision.Reason);
        Assert.Equal(expectedPrefix, SimultaneousPrefixPolicy.SlicePrefix(input, decision));
        Assert.Equal(expectedUnits, decision.PrefixUnits);
    }

    [Theory]
    [InlineData("Wait,")]
    [InlineData("So, ")]
    [InlineData("OK.")]
    [InlineData("Hello world,")]
    [InlineData("and also your,")]
    [InlineData("although your,")]
    [InlineData("to the of.")]
    public void Short_filler_punctuation_does_not_commit_prematurely(string input)
    {
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.False(decision.ShouldCommit);
    }

    [Fact]
    public void Long_compound_clause_with_punctuation_meets_char_threshold_and_commits()
    {
        const string input = "Kubernetes deployment, next";
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.True(decision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.Punctuation, decision.Reason);
        Assert.Equal("Kubernetes deployment,", SimultaneousPrefixPolicy.SlicePrefix(input, decision));
    }

    [Theory]
    [InlineData("We upgraded Node.js to v2.5")]
    [InlineData("It handles 1,000 requests at 10:30")]
    public void Mid_token_dots_commas_and_colons_are_not_treated_as_clause_boundaries(string input)
    {
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.False(decision.ShouldCommit);
        Assert.True(decision.ShouldArmDwell);
    }

    [Fact]
    public void Word_cadence_commits_at_six_default_and_eight_local_stable_words_excluding_unstable_trailing_word()
    {
        const string firstPartial = "We are building a fast real-time live translation pipel";
        PrefixCommitDecision first = SimultaneousPrefixPolicy.Evaluate(
            firstPartial.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false,
            wordCadenceUnits: SimultaneousPrefixPolicy.LocalWordCadenceUnits);

        Assert.True(first.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, first.Reason);
        string firstPrefix = SimultaneousPrefixPolicy.SlicePrefix(firstPartial, first);
        Assert.Equal("We are building a fast real-time live translation", firstPrefix);
        Assert.Equal(8, first.PrefixUnits);

        // Editing the trailing unstable word ("pipel" -> "pipeline") must NOT re-commit the same prefix!
        const string tailEdit = "We are building a fast real-time live translation pipeline";
        PrefixCommitDecision duplicateCheck = SimultaneousPrefixPolicy.Evaluate(
            tailEdit.AsSpan(),
            firstPrefix.AsSpan(),
            first.PrefixUnits,
            sourceLanguage: "en",
            dwellElapsed: false,
            wordCadenceUnits: SimultaneousPrefixPolicy.LocalWordCadenceUnits);

        Assert.False(duplicateCheck.ShouldCommit);
        Assert.False(duplicateCheck.ShouldArmDwell);

        // Subsequent local commit fires once 8 more stable words accumulate (total 16 stable words before trailing token).
        const string nextPartial = "We are building a fast real-time live translation pipeline that streams clean Vietnamese subtitles right now scre";
        PrefixCommitDecision second = SimultaneousPrefixPolicy.Evaluate(
            nextPartial.AsSpan(),
            firstPrefix.AsSpan(),
            first.PrefixUnits,
            sourceLanguage: "en",
            dwellElapsed: false,
            wordCadenceUnits: SimultaneousPrefixPolicy.LocalWordCadenceUnits);

        Assert.True(second.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, second.Reason);
        Assert.Equal(
            "We are building a fast real-time live translation pipeline that streams clean Vietnamese subtitles right now",
            SimultaneousPrefixPolicy.SlicePrefix(nextPartial, second));
        Assert.Equal(16, second.PrefixUnits);

        // Default (remote) cadence commits at 6 stable words excluding trailing partial token.
        const string sixWordPartial = "We are building a fast real-time pipel";
        PrefixCommitDecision remoteCommit = SimultaneousPrefixPolicy.Evaluate(
            sixWordPartial.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);
        Assert.True(remoteCommit.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, remoteCommit.Reason);
        Assert.Equal("We are building a fast real-time", SimultaneousPrefixPolicy.SlicePrefix(sixWordPartial, remoteCommit));
    }

    [Fact]
    public void Trailing_whitespace_marks_final_word_as_stable_for_cadence_commit()
    {
        const string input = "We are building a fast real-time live translation ";
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.True(decision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, decision.Reason);
        Assert.Equal("We are building a fast real-time live translation", SimultaneousPrefixPolicy.SlicePrefix(input, decision));
    }

    [Fact]
    public void Dwell_boundary_arms_timer_at_three_words_and_commits_once_elapsed_without_duplicates()
    {
        const string input = "Check your microphone level ";
        PrefixCommitDecision beforeDwell = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: false);

        Assert.False(beforeDwell.ShouldCommit);
        Assert.True(beforeDwell.ShouldArmDwell);

        PrefixCommitDecision afterDwell = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: true);

        Assert.True(afterDwell.ShouldCommit);
        Assert.Equal(PrefixCommitReason.Dwell, afterDwell.Reason);
        string committed = SimultaneousPrefixPolicy.SlicePrefix(input, afterDwell);
        Assert.Equal("Check your microphone level", committed);

        // Re-evaluating the identical prefix never re-commits.
        PrefixCommitDecision repeat = SimultaneousPrefixPolicy.Evaluate(
            input.AsSpan(),
            committed.AsSpan(),
            afterDwell.PrefixUnits,
            sourceLanguage: "en",
            dwellElapsed: true);

        Assert.False(repeat.ShouldCommit);
        Assert.False(repeat.ShouldArmDwell);
    }

    [Fact]
    public void Handles_vietnamese_diacritics_and_cjk_boundaries_accurately()
    {
        // Vietnamese punctuation commit
        const string vi = "Xin chào mọi người, hôm nay";
        PrefixCommitDecision viDecision = SimultaneousPrefixPolicy.Evaluate(
            vi.AsSpan(), ReadOnlySpan<char>.Empty, 0, "vi", dwellElapsed: false);
        Assert.True(viDecision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.Punctuation, viDecision.Reason);
        Assert.Equal("Xin chào mọi người,", SimultaneousPrefixPolicy.SlicePrefix(vi, viDecision));

        // Japanese punctuation commit
        const string jaPunct = "今日は天気がいい、散歩";
        PrefixCommitDecision jaDecision = SimultaneousPrefixPolicy.Evaluate(
            jaPunct.AsSpan(), ReadOnlySpan<char>.Empty, 0, "ja", dwellElapsed: false);
        Assert.True(jaDecision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.Punctuation, jaDecision.Reason);
        Assert.Equal("今日は天気がいい、", SimultaneousPrefixPolicy.SlicePrefix(jaPunct, jaDecision));

        // Chinese character cadence commit (>= 8 chars)
        const string zhCadence = "我们正在构建实时字幕翻译";
        PrefixCommitDecision zhDecision = SimultaneousPrefixPolicy.Evaluate(
            zhCadence.AsSpan(), ReadOnlySpan<char>.Empty, 0, "zh", dwellElapsed: false);
        Assert.True(zhDecision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, zhDecision.Reason);
        Assert.Equal(zhCadence, SimultaneousPrefixPolicy.SlicePrefix(zhCadence, zhDecision));

        // CJK with trailing unstable ASCII word trims the unstable ASCII token and commits the 8 stable CJK chars
        const string jaMixed = "今日はとても良い TypeScri";
        PrefixCommitDecision jaMixedDecision = SimultaneousPrefixPolicy.Evaluate(
            jaMixed.AsSpan(), ReadOnlySpan<char>.Empty, 0, "ja", dwellElapsed: false);
        Assert.True(jaMixedDecision.ShouldCommit);
        Assert.Equal(PrefixCommitReason.WordCadence, jaMixedDecision.Reason);
        Assert.Equal("今日はとても良い", SimultaneousPrefixPolicy.SlicePrefix(jaMixed, jaMixedDecision));

        // Shorter CJK (< 8 chars) with trailing unstable ASCII arms dwell without committing prematurely
        const string jaMixedShort = "今日は良い TypeScri";
        PrefixCommitDecision jaMixedShortDecision = SimultaneousPrefixPolicy.Evaluate(
            jaMixedShort.AsSpan(), ReadOnlySpan<char>.Empty, 0, "ja", dwellElapsed: false);
        Assert.False(jaMixedShortDecision.ShouldCommit);
        Assert.True(jaMixedShortDecision.ShouldArmDwell);
    }

    [Fact]
    public void Evaluate_allocates_zero_bytes_on_hot_path()
    {
        const string partial = "First, spin up PostgreSQL and Redis in Docker Compose so your local test environment matches staging";
        const string previous = "First, spin up PostgreSQL";

        // Warm up JIT / static init before measuring thread allocations.
        _ = SimultaneousPrefixPolicy.Evaluate(partial.AsSpan(), previous.AsSpan(), 4, "en", dwellElapsed: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int commitCount = 0;
        for (int i = 0; i < 1_000; i++)
        {
            PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
                partial.AsSpan(),
                previous.AsSpan(),
                lastCommittedUnits: 4,
                sourceLanguage: "en",
                dwellElapsed: false);
            if (decision.ShouldCommit)
            {
                commitCount++;
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1_000, commitCount);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Streaming_listening_and_pronunciation_sequence_never_commits_half_word_or_dangling_tail()
    {
        string[] partials =
        [
            "you",
            "you can",
            "you can practice",
            "you can practice your",
            "you can practice your listening",
            "you can practice your listening skills",
            "you can practice your listening skills and",
            "you can practice your listening skills and also",
            "you can practice your listening skills and also your",
            "you can practice your listening skills and also your pronoun",
            "you can practice your listening skills and also your pronunciation",
            "you can practice your listening skills and also your pronunciation skills",
        ];

        string lastPrefix = string.Empty;
        int lastUnits = 0;
        var committed = new List<string>();

        foreach (string partial in partials)
        {
            foreach (bool dwell in new[] { false, true })
            {
                PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
                    partial.AsSpan(),
                    lastPrefix.AsSpan(),
                    lastUnits,
                    sourceLanguage: "en",
                    dwellElapsed: dwell);
                if (decision.ShouldCommit)
                {
                    string prefix = SimultaneousPrefixPolicy.SlicePrefix(partial, decision);
                    committed.Add(prefix);
                    lastPrefix = prefix;
                    lastUnits = decision.PrefixUnits;
                }
            }
        }

        Assert.NotEmpty(committed);
        Assert.All(committed, static prefix =>
        {
            Assert.DoesNotContain("pronoun ", prefix + " ", StringComparison.OrdinalIgnoreCase);
            Assert.False(prefix.EndsWith(" pronoun", StringComparison.OrdinalIgnoreCase), $"Half-word leaked: '{prefix}'");
            Assert.False(prefix.EndsWith(" your", StringComparison.OrdinalIgnoreCase), $"Dangling possessive leaked: '{prefix}'");
            Assert.False(prefix.EndsWith(" and", StringComparison.OrdinalIgnoreCase), $"Dangling conjunction leaked: '{prefix}'");
            Assert.False(prefix.EndsWith(" also", StringComparison.OrdinalIgnoreCase), $"Dangling adverb leaked: '{prefix}'");
            int words = prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            Assert.True(words >= SimultaneousPrefixPolicy.MinStandalonePartialUnits, $"Fragment too short ({words} words): '{prefix}'");
        });
    }

    [Theory]
    [InlineData("your")]
    [InlineData("and also")]
    [InlineData("you can")]
    [InlineData("pronunciation skills")]
    [InlineData("in the")]
    [InlineData("we should")]
    public void Isolated_short_one_or_two_word_partials_never_commit_even_when_dwell_elapses(string input)
    {
        foreach (string candidate in new[] { input, input + " " })
        {
            foreach (bool dwell in new[] { false, true })
            {
                PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
                    candidate.AsSpan(),
                    ReadOnlySpan<char>.Empty,
                    lastCommittedUnits: 0,
                    sourceLanguage: "en",
                    dwellElapsed: dwell,
                    dwellMinUnits: 2);

                Assert.False(decision.ShouldCommit, $"Unexpectedly committed short fragment '{candidate}' (dwell={dwell}).");
            }
        }
    }

    [Theory]
    [InlineData("Before you open a pull request to ", "Before you open a pull request")]
    [InlineData("Look at the profiler trace inside the ", "Look at the profiler trace")]
    [InlineData("We cancel the stale request and also ", "We cancel the stale request")]
    [InlineData("You can practice your listening skills and also your ", "You can practice your listening skills")]
    [InlineData("You can practice your listening skills and not ", "You can practice your listening skills")]
    [InlineData("Deploy the new container image with our ", "Deploy the new container image")]
    [InlineData("Check your microphone level before you start the ", "Check your microphone level before you start")]
    [InlineData("Scaffolding is not ", "Scaffolding is not")]
    [InlineData("Scaffolding is not a ", "Scaffolding is not")]
    public void Dangling_function_words_are_trimmed_before_committing_unpunctuated_prefixes(string partial, string expectedPrefix)
    {
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            partial.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: true);

        Assert.True(decision.ShouldCommit, $"Expected clean trimmed commit for '{partial}'.");
        Assert.Equal(expectedPrefix, SimultaneousPrefixPolicy.SlicePrefix(partial, decision));
    }

    [Fact]
    public void Dwell_commit_without_trailing_space_holds_back_unstable_trailing_word_and_dangling_tail()
    {
        const string halfWord = "You can practice your listening skills and also your pronoun";
        PrefixCommitDecision decision = SimultaneousPrefixPolicy.Evaluate(
            halfWord.AsSpan(),
            ReadOnlySpan<char>.Empty,
            lastCommittedUnits: 0,
            sourceLanguage: "en",
            dwellElapsed: true);

        Assert.True(decision.ShouldCommit);
        Assert.Equal("You can practice your listening skills", SimultaneousPrefixPolicy.SlicePrefix(halfWord, decision));
    }

    [Theory]
    [InlineData("and also your", false)]
    [InlineData("and also your,", false)]
    [InlineData("and also not", false)]
    [InlineData("and also not,", false)]
    [InlineData("we do not", false)]
    [InlineData("although your,", false)]
    [InlineData("to the of", false)]
    [InlineData("to the of.", false)]
    [InlineData("listening and also your", false)]
    [InlineData("also got", false)]
    [InlineData("pronoun", false)]
    [InlineData("Scaffolding is not", true)]
    [InlineData("Check your microphone level", true)]
    [InlineData("Kubernetes deployment,", true)]
    public void MeetsMinimumPartialLength_rejects_short_and_pure_function_word_fragments_without_allocating(
        string candidate,
        bool expected)
    {
        // Warm up JIT before measuring allocations.
        bool actual = SimultaneousPrefixPolicy.MeetsMinimumPartialLength(candidate.AsSpan(), "en");
        Assert.Equal(expected, actual);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            _ = SimultaneousPrefixPolicy.MeetsMinimumPartialLength(candidate.AsSpan(), "en");
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
