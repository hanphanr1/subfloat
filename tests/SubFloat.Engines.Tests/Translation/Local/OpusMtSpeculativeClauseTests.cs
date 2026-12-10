using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtSpeculativeClauseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Clause_cache_enforces_lru_eviction_at_capacity_and_clears_on_scope_change()
    {
        var cache = new OpusMtClauseCache();
        cache.EnsureScope("en", "vi", glossary: null);

        for (int i = 0; i < OpusMtClauseCache.Capacity; i++)
        {
            cache.Remember($"clause-{i},", $"mệnh đề-{i},");
        }

        Assert.Equal(OpusMtClauseCache.Capacity, cache.Count);

        // Touch clause-0 so clause-1 becomes the least-recently-used entry.
        Assert.True(cache.TryGet("clause-0,", out string hit0));
        Assert.Equal("mệnh đề-0,", hit0);

        cache.Remember("clause-overflow,", "mệnh đề-tràn,");
        Assert.Equal(OpusMtClauseCache.Capacity, cache.Count);
        Assert.True(cache.TryGet("clause-0,", out _));
        Assert.False(cache.TryGet("clause-1,", out _));
        Assert.True(cache.TryGet("clause-overflow,", out _));

        // Oversized entries are ignored without evicting valid entries.
        cache.Remember(new string('a', OpusMtClauseCache.MaxSourceChars + 1), "ok");
        cache.Remember("small,", new string('b', OpusMtClauseCache.MaxTargetChars + 1));
        Assert.False(cache.TryGet("small,", out _));
        Assert.True(cache.TryGet("clause-0,", out _));

        // Scope change (glossary or language pair) clears the cache immediately.
        var glossary = Glossary.Create([new GlossaryTerm("SubFloat", "SubFloat")]);
        cache.EnsureScope("en", "vi", glossary);
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("clause-0,", out _));

        cache.Remember("clause-g,", "mệnh đề-g,");
        Assert.Equal(1, cache.Count);
        cache.EnsureScope("vi", "en", glossary);
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("clause-g,", out _));
    }

    [Fact]
    public void Clause_cache_isolates_technical_and_non_technical_contexts()
    {
        var cache = new OpusMtClauseCache();
        cache.EnsureScope("en", "vi", glossary: null);
        cache.Remember("let the producer wait instead of allocating another buffer.", "hãy để nhà sản xuất chờ.", technicalContext: false);

        Assert.True(cache.TryGet("let the producer wait instead of allocating another buffer.", out string generalHit, technicalContext: false));
        Assert.Equal("hãy để nhà sản xuất chờ.", generalHit);
        Assert.False(cache.TryGet("let the producer wait instead of allocating another buffer.", out _, technicalContext: true));

        cache.Remember("let the producer wait instead of allocating another buffer.", "hãy để producer chờ.", technicalContext: true);
        Assert.True(cache.TryGet("let the producer wait instead of allocating another buffer.", out string techHit, technicalContext: true));
        Assert.Equal("hãy để producer chờ.", techHit);
        Assert.True(cache.TryGet("let the producer wait instead of allocating another buffer.", out string stillGeneral, technicalContext: false));
        Assert.Equal("hãy để nhà sản xuất chờ.", stillGeneral);
    }

    [Fact]
    public async Task Cold_multi_clause_final_above_threshold_batch_decodes_in_one_native_call()
    {
        using var packs = FakePackRoot.All();
        var native = new FakeOpusMtNative
        {
            Transform = static (_, input) => input.StartsWith("When the upstream", StringComparison.Ordinal)
                ? "Khi máy chủ phía trên trả về HTTP 429,"
                : "hãy tôn trọng tiêu đề Retry-After thay vì gửi yêu cầu dồn dập.",
        };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);

        const string longSentence =
            "When the upstream endpoint returns HTTP 429, respect the Retry-After header instead of hammering it in a tight loop.";
        Assert.InRange(longSentence.Length, OpusMtTranslator.ColdClauseBatchMinChars, OpusMtText.LongClauseSplitThresholdChars);

        TranslationResult result = await translator.TranslateAsync(new(longSentence, "en", "vi", isPartial: false), Ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(1, native.TranslateCalls);
        Assert.Equal(2, native.Batches.Single().Lines.Length);
    }

    [Theory]
    [InlineData("When you deploy a new service,", true)]
    [InlineData("Look at the profiler trace:", true)]
    [InlineData("First,", false)]
    [InlineData("Short one,", false)]
    [InlineData("When you deploy a new service", false)]
    public void EndsWithCompletedClause_matches_only_substantial_punctuated_clauses(string text, bool expected) =>
        Assert.Equal(expected, OpusMtText.EndsWithCompletedClause(text));

    [Fact]
    public void TrySplitSpeculativeClauses_splits_natural_punctuation_and_long_conjunctions_without_splitting_short_phrases()
    {
        // Natural comma clause boundary.
        string[]? comma = OpusMtText.TrySplitSpeculativeClauses(
            "When you deploy a new service, the health check runs every five seconds.");
        Assert.NotNull(comma);
        Assert.Equal(["When you deploy a new service,", "the health check runs every five seconds."], comma);

        // Colon boundary.
        string[]? colon = OpusMtText.TrySplitSpeculativeClauses(
            "Look at the profiler trace: ninety percent of the latency spike came from temporary strings.");
        Assert.NotNull(colon);
        Assert.Equal(["Look at the profiler trace:", "ninety percent of the latency spike came from temporary strings."], colon);

        // Short opener ("First,") and short conjunction ("PostgreSQL and Redis") must NOT split.
        Assert.Null(OpusMtText.TrySplitSpeculativeClauses("First, spin up PostgreSQL and Redis in Docker."));

        // Numeric commas and times must NOT split.
        Assert.Null(OpusMtText.TrySplitSpeculativeClauses("We processed 1,000 requests at 10:30 sharp today."));

        // Long unpunctuated sentence splits at a safe English clause conjunction.
        string[]? conj = OpusMtText.TrySplitSpeculativeClauses(
            "You can export the checkpoint from PyTorch to ONNX and run it directly on Linux or Windows with Vulkan.");
        Assert.NotNull(conj);
        Assert.Equal(
            ["You can export the checkpoint from PyTorch to ONNX", "and run it directly on Linux or Windows with Vulkan."],
            conj);

        // Coordinated object phrases sharing the preceding verb ("and also your...") must NOT split into verbless fragments.
        Assert.Null(OpusMtText.TrySplitSpeculativeClauses(
            "Today here you can practice your listening skills and also your pronunciation skills."));
    }

    [Fact]
    public async Task Streaming_completed_leading_clause_is_cached_and_reused_when_final_commits()
    {
        using var packs = FakePackRoot.All();
        var native = new FakeOpusMtNative
        {
            Transform = static (_, input) => input.StartsWith("When you open", StringComparison.Ordinal)
                ? "Khi bạn mở cửa sổ mới."
                : "Biểu đồ cập nhật rất mượt mà.",
        };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);

        const string clause0 = "When you open the new window,";
        const string partial2 = "When you open the new window, the chart updates very quickly";
        const string finalText = "When you open the new window, the chart updates very smoothly today.";

        // 1. Partial ends right at the comma -> translated and cached.
        TranslationResult r1 = await translator.TranslateAsync(new(clause0, "en", "vi", isPartial: true), Ct);
        Assert.True(r1.IsSuccess, r1.ToString());
        Assert.Equal(1, native.TranslateCalls);
        Assert.Single(native.Batches.Last().Lines);

        // 2. Growing partial -> clause 0 is a cache hit; only the trailing clause hits native.
        // Also verifies leading clause punctuation restores ',' from Marian's '.' and lowercases continuation.
        TranslationResult r2 = await translator.TranslateAsync(new(partial2, "en", "vi", isPartial: true), Ct);
        Assert.True(r2.IsSuccess, r2.ToString());
        Assert.StartsWith("Khi bạn mở cửa sổ mới, biểu đồ", r2.Text, StringComparison.Ordinal);
        Assert.Equal(2, native.TranslateCalls);
        Assert.StartsWith("The chart updates very quickly", Assert.Single(native.Batches.Last().Lines), StringComparison.Ordinal);

        // 3. Final commits -> clause 0 is STILL a cache hit; only the short trailing clause hits native.
        TranslationResult r3 = await translator.TranslateAsync(new(finalText, "en", "vi", isPartial: false), Ct);
        Assert.True(r3.IsSuccess, r3.ToString());
        Assert.StartsWith("Khi bạn mở cửa sổ mới, biểu đồ", r3.Text, StringComparison.Ordinal);
        Assert.Equal(3, native.TranslateCalls);
        Assert.StartsWith("The chart updates very smoothly today.", Assert.Single(native.Batches.Last().Lines), StringComparison.Ordinal);

        // 4. Unload clears the clause cache.
        await translator.UnloadAsync(Ct);
        TranslationResult r4 = await translator.TranslateAsync(new(finalText, "en", "vi", isPartial: false), Ct);
        Assert.True(r4.IsSuccess, r4.ToString());
        Assert.Equal(4, native.TranslateCalls);
        Assert.Equal(finalText, Assert.Single(native.Batches.Last().Lines));
    }

    [Fact]
    public async Task Multi_clause_partial_caches_leading_clause_for_final_and_propagates_technical_context()
    {
        using var packs = new FakePackRoot("opus-mt-en-vi", "opus-mt-tc-big-en-vi");
        var native = new FakeOpusMtNative
        {
            Transform = static (_, input) => input.StartsWith("Before you ", StringComparison.Ordinal)
                ? input.Replace("Before you", "Trước khi bạn", StringComparison.Ordinal)
                    .Replace("the Git", "nhánh Git", StringComparison.Ordinal)
                : input.Replace("the changes you want", "những thay đổi bạn muốn", StringComparison.OrdinalIgnoreCase)
                    .Replace("to keep", "giữ lại", StringComparison.OrdinalIgnoreCase),
        };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);

        const string partial = "Before you rebase the Git branch, commit the changes you want";
        const string finalText = "Before you rebase the Git branch, commit the changes you want to keep.";

        // Partial spans two clauses -> decoded in one 2-line batch, and clause 0 is cached.
        TranslationResult r1 = await translator.TranslateAsync(new(partial, "en", "vi", isPartial: true), Ct);
        Assert.True(r1.IsSuccess, r1.ToString());
        Assert.Equal(1, native.TranslateCalls);
        string[] firstBatchLines = native.Batches.Last().Lines;
        Assert.Equal(2, firstBatchLines.Length);
        // "commit" in clause 1 is masked to a K# placeholder even though "Git" was in clause 0.
        Assert.Contains("K1", firstBatchLines[1], StringComparison.Ordinal);

        // Final reuses clause 0 from cache and sends ONLY clause 1 to native, still with technical context!
        TranslationResult r2 = await translator.TranslateAsync(new(finalText, "en", "vi", isPartial: false), Ct);
        Assert.True(r2.IsSuccess, r2.ToString());
        Assert.Equal(2, native.TranslateCalls);
        string trailingBatchLine = Assert.Single(native.Batches.Last().Lines);
        Assert.Contains("K1", trailingBatchLine, StringComparison.Ordinal);
        Assert.Contains("commit", r2.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancelled_speculative_clause_translation_throws_without_caching_partial_output()
    {
        using var packs = FakePackRoot.All();
        using var entered = new SemaphoreSlim(0, 1);
        var native = new FakeOpusMtNative
        {
            BlockUntilCancelled = true,
            TranslateEntered = entered,
        };
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => native);

        const string sentence = "When you open the new window, the chart updates very smoothly today.";
        using var cts = new CancellationTokenSource();
        Task<TranslationResult> inFlight = translator.TranslateAsync(new(sentence, "en", "vi", isPartial: true), cts.Token).AsTask();
        await entered.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // Subsequent non-cancelled call must decode cleanly with zero cached residue.
        native.BlockUntilCancelled = false;
        native.TranslateEntered = null;
        TranslationResult recovered = await translator.TranslateAsync(new(sentence, "en", "vi", isPartial: true), Ct);
        Assert.True(recovered.IsSuccess, recovered.ToString());
        Assert.Equal(2, native.Batches.Last().Lines.Length);
    }

    [Theory]
    [InlineData(
        "Before you open a pull request, it runs the whole test suite locally.",
        "Trước khi bạn mở pull request, nó chạy toàn bộ test suite tại địa phương.",
        "Trước khi bạn mở pull request, nó chạy toàn bộ test suite cục bộ.")]
    [InlineData(
        "We cancel the stale request and fall back gracefully.",
        "Chúng ta hủy yêu cầu cũ và quay lại một cách duyên dáng.",
        "Chúng ta hủy yêu cầu cũ và chuyển dự phòng mượt mà.")]
    [InlineData(
        "If you don't unload the weights when captions pause, your tray app eats RAM.",
        "Nếu bạn không dỡ trọng lượng khi tạm dừng chú thích, ứng dụng khay của bạn ăn RAM.",
        "Nếu bạn không giải phóng trọng số khi tạm dừng phụ đề, ứng dụng khay hệ thống của bạn ăn RAM.")]
    [InlineData(
        "Look at the profiler trace inside the hot loop.",
        "Nhìn vào dấu vết của hồ sơ bên trong vòng nóng.",
        "Nhìn vào dấu vết của profiler bên trong vòng lặp nóng.")]
    [InlineData(
        "Respect Retry-After instead of hammering it in a tight loop.",
        "Tôn trọng Retry-After thay vì búa nó trong một vòng lặp chặt chẽ.",
        "Tôn trọng Retry-After thay vì gửi yêu cầu dồn dập trong một vòng lặp kín.")]
    [InlineData(
        "This unrelated sentence talks about local weather.",
        "Câu này nói về thời tiết tại địa phương.",
        "Câu này nói về thời tiết tại địa phương.")]
    public void RepairLiteralCalques_fixes_verified_tech_calques_and_leaves_unrelated_sentences_intact(
        string source, string rawVi, string expectedVi) =>
        Assert.Equal(expectedVi, OpusMtText.RepairLiteralCalques(source, rawVi));
}
