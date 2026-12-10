using System.Collections.Concurrent;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Translation.Remote;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtTranslatorTests : IDisposable
{
    private const string TranscriptCanary = "CONFIDENTIAL_TRANSCRIPT_PHRASE_42";

    private readonly FakePackRoot _packs = FakePackRoot.All();
    private readonly FakeOpusMtNative _native = new();
    private readonly ConcurrentQueue<OpusMtLogEntry> _logs = new();

    public void Dispose() => _packs.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private OpusMtTranslator Create(
        int intraThreads = 2,
        int maxSourceChars = OpusMtTranslatorOptions.DefaultMaxSourceChars,
        Func<IOpusMtNative>? factory = null,
        TimeProvider? timeProvider = null) =>
        new(
            new OpusMtTranslatorOptions(_packs.Root, intraThreads: intraThreads, maxSourceChars: maxSourceChars, log: _logs.Enqueue),
            factory ?? (() => _native),
            timeProvider);

    private static TranslationRequest Request(string text, string source = "en", string target = "vi") => new(text, source, target);

    [Fact]
    public void Capabilities_are_local_with_concurrency_one_and_partials_allowed()
    {
        using OpusMtTranslator translator = Create();
        Assert.Equal(TranslatorKind.Local, translator.Capabilities.Kind);
        Assert.Equal(1, translator.Capabilities.MaxConcurrency);
        Assert.True(translator.Capabilities.CanAffordPartials);
    }

    [Fact]
    public void Construction_loads_nothing()
    {
        int created = 0;
        using OpusMtTranslator translator = Create(factory: () =>
        {
            created++;
            return _native;
        });

        Assert.Equal(0, created);
        Assert.Empty(translator.LoadedPackIds);
    }

    [Fact]
    public async Task Direct_translation_loads_only_the_needed_pack_with_lc50_settings()
    {
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello world."), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(FakeOpusMtNative.Mangle("Hello world."), result.Text);
        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
        Assert.Equal([Path.Combine(_packs.Root, "opus-mt-en-vi")], _native.LoadedDirectories);

        OpusMtNativeLoadOptions load = _native.LastLoadOptions!.Value;
        Assert.Equal(2, load.IntraThreads);
        Assert.Equal(1, load.InterThreads);
        OpusMtNativeTranslateOptions decode = _native.LastTranslateOptions!.Value;
        Assert.Equal(1, decode.BeamSize);
        Assert.Equal(3, decode.NoRepeatNgramSize);
        Assert.Equal(1.2f, decode.RepetitionPenalty);
        Assert.InRange(decode.MaxDecodingLength, 16, 512);
    }

    [Fact]
    public async Task Intra_threads_are_configurable()
    {
        using OpusMtTranslator translator = Create(intraThreads: 3);
        await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.Equal(3, _native.LastLoadOptions!.Value.IntraThreads);
    }

    [Fact]
    public async Task Pivot_feeds_the_english_leg_into_english_to_vietnamese()
    {
        _native.Transform = static (pack, line) => pack == "opus-mt-ja-en" ? "Good morning." : "Chào buổi sáng.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("おはようございます。", "ja", "vi"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Chào buổi sáng.", result.Text);
        Assert.Equal(["opus-mt-ja-en", "opus-mt-en-vi"], translator.LoadedPackIds);
        var batches = _native.Batches.ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal("opus-mt-ja-en", batches[0].Pack);
        Assert.Equal(["おはようございます。"], batches[0].Lines);
        Assert.Equal("opus-mt-en-vi", batches[1].Pack);
        Assert.Equal(["Good morning."], batches[1].Lines);
    }

    [Fact]
    public async Task Changing_route_releases_packs_that_are_no_longer_needed()
    {
        _native.Transform = static (pack, line) => pack == "opus-mt-ja-en" ? "Hello there." : "Xin chào bạn.";
        using OpusMtTranslator translator = Create();

        await translator.TranslateAsync(Request("こんにちは。", "ja", "vi"), Ct);
        await translator.TranslateAsync(Request("Hello there.", "en", "vi"), Ct);

        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
        Assert.Equal(["opus-mt-ja-en"], _native.UnloadedDirectories);
        Assert.Equal(1, _native.LiveModels);
        Assert.Equal(2, _native.LoadedDirectories.Count);
    }

    [Fact]
    public async Task Same_language_is_skipped_without_loading()
    {
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello.", "en", "EN"), Ct);
        Assert.Equal(TranslationStatus.SkippedSameLanguage, result.Status);
        Assert.Empty(_native.LoadedDirectories);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \t\r\n")]
    [InlineData("\0\0")]
    public async Task Empty_input_fails_validation_without_native_calls(string text)
    {
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request(text), Ct);
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Equal(0, _native.TranslateCalls);
        Assert.Empty(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Unsupported_pair_is_unavailable_without_loading()
    {
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello.", "en", "ja"), Ct);
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains("en->ja", result.Reason);
        Assert.Empty(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Missing_pack_is_unavailable_and_names_the_pack()
    {
        Directory.Delete(Path.Combine(_packs.Root, "opus-mt-ko-en"), recursive: true);
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("안녕하세요 " + TranscriptCanary, "ko", "vi"), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains("opus-mt-ko-en", result.Reason);
        Assert.DoesNotContain(TranscriptCanary, result.Reason);
        Assert.Empty(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Pack_without_model_file_is_unavailable()
    {
        File.Delete(Path.Combine(_packs.Root, "opus-mt-en-vi", "model.bin"));
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains("opus-mt-en-vi", result.Reason);
    }

    [Fact]
    public async Task Missing_native_library_is_unavailable_and_retried_later()
    {
        int attempts = 0;
        using OpusMtTranslator translator = Create(factory: () =>
        {
            if (++attempts == 1)
            {
                throw new OpusMtException(OpusMtErrorKind.NativeLibraryUnavailable, "Local translation engine is not installed.");
            }

            return _native;
        });

        TranslationResult first = await translator.TranslateAsync(Request("Hello."), Ct);
        TranslationResult second = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal(TranslationStatus.Unavailable, first.Status);
        Assert.Contains("not installed", first.Reason);
        Assert.True(second.IsSuccess);
    }

    [Fact]
    public async Task Abi_version_mismatch_is_unavailable()
    {
        _native.AbiVersionValue = 99;
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains("version", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_native.LoadedDirectories);
    }

    [Theory]
    [InlineData(2, "unsupported model spec", OpusMtErrorKind.LoadFailed)]
    [InlineData(6, "out of memory while loading the model", OpusMtErrorKind.OutOfMemory)]
    [InlineData(7, "unknown native error while loading the model", OpusMtErrorKind.Internal)]
    [InlineData(42, "", OpusMtErrorKind.Internal)]
    public async Task Native_load_errors_map_to_typed_unavailable_results(int status, string message, OpusMtErrorKind kind)
    {
        _native.LoadFailure = _ => (status, message);
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains(kind.ToString(), result.Reason);
        if (message.Length > 0)
        {
            Assert.Contains(message, result.Reason);
        }

        Assert.Empty(translator.LoadedPackIds);
        Assert.Contains(_logs, e => e.EventName == "load.failed" && e.Message.Contains(kind.ToString(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, OpusMtErrorKind.InvalidArgument)]
    [InlineData(3, OpusMtErrorKind.TranslateFailed)]
    [InlineData(6, OpusMtErrorKind.OutOfMemory)]
    [InlineData(7, OpusMtErrorKind.Internal)]
    [InlineData(-1, OpusMtErrorKind.Internal)]
    public async Task Native_translate_errors_are_unavailable_and_the_next_call_recovers(int status, OpusMtErrorKind kind)
    {
        _native.TranslateFailures.Enqueue((status, "native translation failed"));
        using OpusMtTranslator translator = Create();

        TranslationResult failed = await translator.TranslateAsync(Request("Hello " + TranscriptCanary), Ct);
        TranslationResult recovered = await translator.TranslateAsync(Request("Hello again."), Ct);

        Assert.Equal(TranslationStatus.Unavailable, failed.Status);
        Assert.Contains(kind.ToString(), failed.Reason);
        Assert.DoesNotContain(TranscriptCanary, failed.Reason);
        Assert.True(recovered.IsSuccess);
        Assert.Single(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Buffer_too_small_is_retried_with_the_reported_size()
    {
        _native.BufferTooSmallOnce = 1;
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(2, _native.TranslateCalls);
    }

    [Fact]
    public async Task Repeated_buffer_too_small_is_unavailable_instead_of_looping()
    {
        _native.BufferTooSmallOnce = 10;
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Equal(2, _native.TranslateCalls);
    }

    [Theory]
    [InlineData("Chào bạn, hôm nay trời đẹp quá!", "vi", "en")]
    [InlineData("今日は良い天気です。", "ja", "en")]
    [InlineData("오늘 날씨가 좋네요.", "ko", "en")]
    [InlineData("今天天气很好。", "zh", "en")]
    [InlineData("Party time 😀🎉 with friends.", "en", "vi")]
    public async Task Utf8_text_round_trips_through_the_native_boundary(string text, string source, string target)
    {
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(text, source, target), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(text, _native.Batches.First().Lines.Single());
        Assert.Equal(FakeOpusMtNative.Mangle(text), result.Text);
    }

    [Fact]
    public async Task Unpunctuated_utf8_emoji_fragment_round_trips_with_shaping_and_restoration()
    {
        _native.Transform = static (_, _) => "Đến giờ tiệc 😀🎉 cùng bạn bè.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("Party time 😀🎉 with friends", "en", "vi"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Party time 😀🎉 with friends.", _native.Batches.First().Lines.Single());
        Assert.Equal("Đến giờ tiệc 😀🎉 cùng bạn bè", result.Text);
    }

    [Fact]
    public async Task Embedded_nul_does_not_split_the_batch()
    {
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Hello\0world."), Ct);
        Assert.True(result.IsSuccess);
        Assert.Equal(["Hello world."], _native.Batches.Single().Lines);
    }

    [Fact]
    public async Task Long_input_is_segmented_into_bounded_batches_and_rejoined()
    {
        string sentence = "This sentence is part of a long monologue that keeps going.";
        string text = string.Join(' ', Enumerable.Repeat(sentence, 30));
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(text), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        string[] lines = _native.Batches.SelectMany(b => b.Lines).ToArray();
        Assert.True(lines.Length > 1);
        Assert.All(lines, l => Assert.InRange(l.Length, 1, OpusMtTranslatorOptions.DefaultMaxSegmentChars));
        Assert.All(_native.Batches, b => Assert.InRange(b.Lines.Length, 1, OpusMtTranslatorOptions.MaxBatchSize));
        Assert.Equal(string.Join(' ', lines.Select(l => FakeOpusMtNative.Mangle(l))), result.Text);
    }

    [Fact]
    public async Task Long_forced_single_clause_over_threshold_pre_splits_into_one_bounded_batch_and_rejoins()
    {
        const string longForced = "But if you go back to the eighties and nineties, we had expert systems where you hand coded all of the rules by hand, and let's say the machine or software went outside of those controls";
        Assert.InRange(longForced.Length, OpusMtText.LongClauseSplitThresholdChars + 1, OpusMtTranslatorOptions.DefaultMaxSegmentChars);

        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request(longForced, "en", "vi"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(1, _native.TranslateCalls);
        string[] batchLines = _native.Batches.Single().Lines;
        Assert.Equal(2, batchLines.Length);
        Assert.All(batchLines, static l => Assert.True(l.Length <= OpusMtText.LongClauseMaxChars + 20));
    }

    [Fact]
    public async Task Input_over_the_source_limit_fails_validation_without_native_calls()
    {
        using OpusMtTranslator translator = Create(maxSourceChars: 100);
        TranslationResult result = await translator.TranslateAsync(Request(new string('a', 101)), Ct);
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Equal(0, _native.TranslateCalls);
    }

    [Fact]
    public async Task Output_echoing_the_source_fails_sanitiser_validation()
    {
        _native.Transform = static (_, line) => line;
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("Please check your microphone level."), Ct);
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
    }

    [Fact]
    public async Task Cancelled_token_throws_before_any_work()
    {
        using OpusMtTranslator translator = Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await translator.TranslateAsync(Request("Hello."), cts.Token));
        Assert.Empty(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Cancellation_mid_translation_raises_the_native_flag_and_the_translator_stays_usable()
    {
        _native.BlockUntilCancelled = true;
        _native.TranslateEntered = new SemaphoreSlim(0);
        using OpusMtTranslator translator = Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request("Hello " + TranscriptCanary), cts.Token);
        Assert.True(await _native.TranslateEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));

        _native.BlockUntilCancelled = false;
        TranslationResult next = await translator.TranslateAsync(Request("Hello again."), Ct);
        Assert.True(next.IsSuccess);
        Assert.DoesNotContain(_logs, e => e.Message.Contains(TranscriptCanary, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_calls_are_serialised_and_all_complete()
    {
        _native.TranslateDelay = TimeSpan.FromMilliseconds(5);
        using OpusMtTranslator translator = Create();

        Task<TranslationResult>[] calls = Enumerable.Range(0, 12)
            .Select(i => translator.TranslateAsync(Request($"Line number {i}."), Ct).AsTask())
            .ToArray();
        TranslationResult[] results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.All(results, r => Assert.True(r.IsSuccess));
        Assert.Equal(1, _native.MaxConcurrentTranslations);
        Assert.Single(_native.LoadedDirectories);
        for (int i = 0; i < results.Length; i++)
        {
            Assert.Equal(FakeOpusMtNative.Mangle($"Line number {i}."), results[i].Text);
        }
    }

    [Fact]
    public async Task Load_and_unload_are_on_demand_and_idempotent()
    {
        using OpusMtTranslator translator = Create();

        await translator.LoadAsync("ja", "vi", Ct);
        Assert.Equal(["opus-mt-ja-en", "opus-mt-en-vi"], translator.LoadedPackIds);
        await translator.LoadAsync("ja", "vi", Ct);
        Assert.Equal(2, _native.LoadedDirectories.Count);

        await translator.UnloadAsync(Ct);
        await translator.UnloadAsync(Ct);
        Assert.Empty(translator.LoadedPackIds);
        Assert.Equal(0, _native.LiveModels);
        Assert.Equal(2, _native.UnloadedDirectories.Count);

        TranslationResult again = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(again.IsSuccess);
        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
    }

    [Fact]
    public async Task Load_of_an_unsupported_pair_throws_a_typed_error()
    {
        using OpusMtTranslator translator = Create();
        var ex = await Assert.ThrowsAsync<OpusMtException>(async () => await translator.LoadAsync("en", "ja", Ct));
        Assert.Equal(OpusMtErrorKind.UnsupportedLanguagePair, ex.Kind);
    }

    [Fact]
    public async Task Unload_during_translation_cancels_it_and_releases_native_memory()
    {
        _native.BlockUntilCancelled = true;
        _native.TranslateEntered = new SemaphoreSlim(0);
        using OpusMtTranslator translator = Create();

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(await _native.TranslateEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await translator.UnloadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        TranslationResult result = await pending;
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Equal(0, _native.LiveModels);
        Assert.Empty(translator.LoadedPackIds);
    }

    [Fact]
    public async Task Dispose_is_idempotent_releases_models_and_rejects_new_calls()
    {
        OpusMtTranslator translator = Create();
        await translator.TranslateAsync(Request("Hello."), Ct);

        translator.Dispose();
        translator.Dispose();
        await translator.DisposeAsync();

        Assert.Equal(0, _native.LiveModels);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await translator.TranslateAsync(Request("Hello."), Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await translator.LoadAsync("en", "vi", Ct));
    }

    [Fact]
    public async Task Dispose_during_translation_does_not_deadlock_and_frees_the_model()
    {
        _native.BlockUntilCancelled = true;
        _native.TranslateEntered = new SemaphoreSlim(0);
        OpusMtTranslator translator = Create();

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(await _native.TranslateEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await translator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await Assert.ThrowsAnyAsync<Exception>(async () => await pending);
        Assert.Equal(0, _native.LiveModels);
    }

    [Fact]
    public async Task Logs_results_and_strings_never_contain_transcript_text()
    {
        _native.Transform = static (_, _) => "Xin chào bạn";
        using OpusMtTranslator translator = Create();
        TranslationRequest request = Request("Hello " + TranscriptCanary + ".");

        TranslationResult ok = await translator.TranslateAsync(request, Ct);
        _native.TranslateFailures.Enqueue((3, "native translation failed"));
        TranslationResult failed = await translator.TranslateAsync(request, Ct);
        await translator.UnloadAsync(Ct);

        Assert.True(ok.IsSuccess);
        Assert.Equal(TranslationStatus.Unavailable, failed.Status);
        Assert.NotEmpty(_logs);
        Assert.All(_logs, e => Assert.DoesNotContain(TranscriptCanary, e.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(TranscriptCanary, translator.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TranscriptCanary, failed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Throwing_log_sink_never_breaks_translation()
    {
        using var translator = new OpusMtTranslator(
            new OpusMtTranslatorOptions(_packs.Root, log: _ => throw new InvalidOperationException("sink")),
            () => _native);
        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Pivot_with_a_missing_second_leg_loads_nothing()
    {
        Directory.Delete(Path.Combine(_packs.Root, "opus-mt-en-vi"), recursive: true);
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("こんにちは。", "ja", "vi"), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Contains("opus-mt-en-vi", result.Reason);
        Assert.Empty(_native.LoadedDirectories);
        Assert.Equal(0, _native.LiveModels);
        Assert.Empty(translator.LoadedPackIds);
    }

    [Fact]
    public async Task Pivot_second_leg_load_failure_rolls_back_the_first_leg()
    {
        _native.LoadFailure = dir => Path.GetFileName(dir) == "opus-mt-en-vi" ? (2, "unsupported model spec") : null;
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("こんにちは。", "ja", "vi"), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Equal(0, _native.LiveModels);
        Assert.Equal(["opus-mt-ja-en"], _native.UnloadedDirectories);
        Assert.Empty(translator.LoadedPackIds);
    }

    [Fact]
    public async Task Cancellation_between_pivot_legs_rolls_back_the_first_leg()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _native.LoadFailure = dir =>
        {
            if (Path.GetFileName(dir) == "opus-mt-ja-en")
            {
                cts.Cancel();
            }

            return null;
        };
        using OpusMtTranslator translator = Create();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await translator.LoadAsync("ja", "vi", cts.Token));

        Assert.Equal(["opus-mt-ja-en"], _native.LoadedDirectories.Select(Path.GetFileName));
        Assert.Equal(0, _native.LiveModels);
        Assert.Equal(["opus-mt-ja-en"], _native.UnloadedDirectories);
        Assert.Empty(translator.LoadedPackIds);
    }

    [Fact]
    public async Task Switching_to_a_route_with_a_missing_pack_keeps_the_active_route()
    {
        using OpusMtTranslator translator = Create();
        TranslationResult first = await translator.TranslateAsync(Request("Hello."), Ct);
        Directory.Delete(Path.Combine(_packs.Root, "opus-mt-vi-en"), recursive: true);

        TranslationResult missing = await translator.TranslateAsync(Request("Xin chào.", "vi", "en"), Ct);

        Assert.True(first.IsSuccess);
        Assert.Equal(TranslationStatus.Unavailable, missing.Status);
        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
        Assert.Equal(1, _native.LiveModels);
        Assert.Empty(_native.UnloadedDirectories);

        TranslationResult again = await translator.TranslateAsync(Request("Hello again."), Ct);
        Assert.True(again.IsSuccess);
        Assert.Single(_native.LoadedDirectories);
    }

    [Fact]
    public async Task Failed_route_switch_reports_exactly_the_packs_still_resident()
    {
        using OpusMtTranslator translator = Create();
        await translator.LoadAsync("ja", "vi", Ct);
        _native.LoadFailure = dir => Path.GetFileName(dir) == "opus-mt-ko-en" ? (6, "out of memory while loading the model") : null;

        TranslationResult result = await translator.TranslateAsync(Request("안녕하세요.", "ko", "vi"), Ct);

        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
        Assert.Equal(1, _native.LiveModels);
        Assert.Equal(["opus-mt-ja-en"], _native.UnloadedDirectories);
    }

    [Fact]
    public async Task Slow_calls_never_switch_partial_translation_off()
    {
        // The caption scheduler paces committed prefixes itself; the translator's capabilities stay constant.
        _native.LoadDelay = TimeSpan.FromMilliseconds(20);
        _native.TranslateDelay = TimeSpan.FromMilliseconds(20);
        using OpusMtTranslator translator = Create();
        TranslatorCapabilities before = translator.Capabilities;

        TranslationResult result = await translator.TranslateAsync(Request("Hello."), Ct);
        await translator.TranslateAsync(Request("Xin chào.", "vi", "en"), Ct);
        await translator.UnloadAsync(Ct);

        Assert.True(result.IsSuccess);
        Assert.Same(before, translator.Capabilities);
        Assert.Equal(TranslatorKind.Local, translator.Capabilities.Kind);
        Assert.True(translator.Capabilities.CanAffordPartials);
        Assert.Equal(1, translator.Capabilities.MaxConcurrency);
    }

    [Fact]
    public async Task Unload_with_an_already_cancelled_token_leaves_the_running_translation_alone()
    {
        _native.TranslateDelay = TimeSpan.FromMilliseconds(300);
        _native.TranslateEntered = new SemaphoreSlim(0);
        using OpusMtTranslator translator = Create();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request("Hello."), Ct);
        Assert.True(await _native.TranslateEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await translator.UnloadAsync(cancelled.Token));

        TranslationResult result = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal(["opus-mt-en-vi"], translator.LoadedPackIds);
    }

    [Theory]
    [InlineData(0, 1, 3, 1.2f)]
    [InlineData(17, 1, 3, 1.2f)]
    [InlineData(2, 0, 3, 1.2f)]
    [InlineData(2, 9, 3, 1.2f)]
    [InlineData(2, 1, -1, 1.2f)]
    [InlineData(2, 1, 3, 0.5f)]
    [InlineData(2, 1, 3, float.NaN)]
    public void Options_reject_out_of_range_values(int intraThreads, int beamSize, int noRepeatNgramSize, float repetitionPenalty)
    {
        Assert.ThrowsAny<ArgumentException>(() => new OpusMtTranslatorOptions(
            "packs",
            intraThreads: intraThreads,
            beamSize: beamSize,
            noRepeatNgramSize: noRepeatNgramSize,
            repetitionPenalty: repetitionPenalty));
    }

    [Fact]
    public void Options_defaults_match_the_light_profile()
    {
        var options = new OpusMtTranslatorOptions("packs");
        Assert.Equal(2, options.IntraThreads);
        Assert.Equal(1, OpusMtTranslatorOptions.InterThreads);
        Assert.Equal(1, options.BeamSize);
        Assert.Equal(3, options.NoRepeatNgramSize);
        Assert.Equal(1.2f, options.RepetitionPenalty);
    }

    [Fact]
    public async Task Decode_length_budget_scales_tightly_with_input_size_and_stays_greedy()
    {
        using OpusMtTranslator translator = Create();

        TranslationResult shortRes = await translator.TranslateAsync(Request("Check the audio level now."), Ct);
        Assert.True(shortRes.IsSuccess, shortRes.ToString());
        OpusMtNativeTranslateOptions shortOpt = _native.LastTranslateOptions!.Value;
        Assert.Equal(1, shortOpt.BeamSize);
        // 5 words / 26 chars -> tightly bounded well below the old 2*chars+24 (~76) and far below 256.
        Assert.InRange(shortOpt.MaxDecodingLength, 24, 56);

        TranslationResult medRes = await translator.TranslateAsync(
            Request("You can practice your listening skills and also your pronunciation skills."), Ct);
        Assert.True(medRes.IsSuccess, medRes.ToString());
        OpusMtNativeTranslateOptions medOpt = _native.LastTranslateOptions!.Value;
        Assert.Equal(1, medOpt.BeamSize);
        Assert.InRange(medOpt.MaxDecodingLength, shortOpt.MaxDecodingLength, 110);
    }

    [Fact]
    public async Task Degenerated_output_retries_once_greedy_with_stricter_penalty_and_returns_clean_retry()
    {
        int calls = 0;
        _native.Transform = (_, _) => ++calls == 1
            ? "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và."
            : "Điều phối đa tác nhân, và.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("multi-agent orchestration, and"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Điều phối đa tác nhân, và", result.Text);
        Assert.Equal(2, _native.TranslateCalls);

        OpusMtNativeTranslateOptions[] history = _native.TranslateOptionsHistory.ToArray();
        Assert.Equal(2, history.Length);
        Assert.Equal(1, history[0].BeamSize);
        Assert.Equal(3, history[0].NoRepeatNgramSize);
        Assert.Equal(1.2f, history[0].RepetitionPenalty);

        Assert.Equal(1, history[1].BeamSize);
        Assert.Equal(3, history[1].NoRepeatNgramSize);
        Assert.True(history[1].RepetitionPenalty >= 1.4f, $"Expected retry penalty >= 1.4, got {history[1].RepetitionPenalty}");
        Assert.InRange(history[1].MaxDecodingLength, 16, history[0].MaxDecodingLength);

        Assert.Contains(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.recovered");
        Assert.All(_logs, e => Assert.DoesNotContain("orchestration", e.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.All(_logs, e => Assert.DoesNotContain("tổ hợp", e.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Slow_first_pass_exceeding_retry_budget_skips_retry_and_returns_structured_failure_without_source_passthrough()
    {
        var time = new FakeTimeProvider();
        _native.Transform = (_, _) =>
        {
            time.Advance(OpusMtTranslator.MinRetryFirstPassBudget + TimeSpan.FromMilliseconds(50));
            return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và.";
        };
        using OpusMtTranslator translator = Create(timeProvider: time);
        const string source = "multi-agent orchestration, and";

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.NotNull(result.Reason);
        Assert.Equal(1, _native.TranslateCalls);
        Assert.DoesNotContain(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected");
        Assert.True(translator.Capabilities.CanAffordPartials);
    }

    [Fact]
    public async Task Long_input_with_700ms_first_pass_and_650ms_retry_recovers_under_scaled_thresholds()
    {
        var time = new FakeTimeProvider();
        int calls = 0;
        _native.Transform = (_, _) =>
        {
            if (++calls == 1)
            {
                time.Advance(TimeSpan.FromMilliseconds(700));
                return "Âm thanh âm thanh âm lượng nghe rõ ràng hơn nhiều sau khi làm âm thanh cho âm thanh.";
            }

            time.Advance(TimeSpan.FromMilliseconds(650));
            return "Âm thanh âm thanh nghe rõ ràng hơn nhiều sau khi làm nền cho âm thanh.";
        };
        using OpusMtTranslator translator = Create(timeProvider: time);
        const string source = "The audio quality sounds much clearer after reducing background noise.";

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Âm thanh âm thanh nghe rõ ràng hơn nhiều sau khi làm nền cho âm thanh.", result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.recovered");
    }

    [Fact]
    public async Task English_to_Vietnamese_masks_terms_and_restores_case_insensitive_echoes()
    {
        _native.Transform = static (_, _) => "Dùng k1 với K2S, K3 và K4. K1";
        using OpusMtTranslator translator = Create();
        var glossary = Glossary.Create([new GlossaryTerm("Docker Compose", "Docker Compose CLI")]);
        var request = new TranslationRequest("Use Docker Compose with FFmpeg, int8 and 1080p.", "en", "vi", glossary: glossary);

        TranslationResult result = await translator.TranslateAsync(request, Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("Dùng Docker Compose CLI với FFmpeg, int8 và 1080p.", result.Text);
    }

    [Fact]
    public async Task A_dropped_leading_technical_question_is_restored()
    {
        _native.Transform = static (_, _) => "Tôi đã dùng công cụ này cả tuần.";
        using OpusMtTranslator translator = Create();
        TranslationResult result = await translator.TranslateAsync(Request("T3 Code? I've used this tool for a week."), Ct);
        Assert.True(result.IsSuccess, result.ToString());
        Assert.StartsWith("T3 Code? Tôi", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_source_token_skips_retry_and_returns_structured_failure_without_source_passthrough()
    {
        _native.Transform = static (_, _) => "Tải về 10 ltp video.";
        using OpusMtTranslator translator = Create();
        const string source = "Download the 1080p video.";

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(1, _native.TranslateCalls);
        Assert.DoesNotContain(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected" && e.Message.Contains("missing protected source token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Runaway_output_approaching_decoding_cap_skips_retry_and_returns_structured_failure_without_source_passthrough()
    {
        _native.Transform = static (_, _) => string.Join(' ', Enumerable.Repeat("cục", 45));
        using OpusMtTranslator translator = Create();
        const string source = "working with T3 code";

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(1, _native.TranslateCalls);
        Assert.DoesNotContain(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected");
    }

    [Fact]
    public async Task Stalled_retry_is_cancelled_by_deadline_and_returns_unavailable_without_source_passthrough()
    {
        var time = new FakeTimeProvider();
        var retryEntered = new SemaphoreSlim(0);
        int calls = 0;
        _native.TransformWithOptions = (_, _, _) =>
        {
            if (++calls == 1)
            {
                _native.BlockUntilCancelled = true;
                _native.TranslateEntered = retryEntered;
                return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và.";
            }

            return "Điều phối đa tác nhân, và.";
        };
        using OpusMtTranslator translator = Create(timeProvider: time);
        const string source = "multi-agent orchestration, and";

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request(source), Ct);
        Assert.True(await retryEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(1, time.ActiveTimerCount);

        time.Advance(OpusMtTranslator.MinRetryAttemptTimeout + TimeSpan.FromMilliseconds(50));
        TranslationResult result = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected" && e.Message.Contains("deadline", StringComparison.Ordinal));

        _native.BlockUntilCancelled = false;
        _native.TranslateEntered = null;
        _native.TransformWithOptions = null;
        _native.Transform = static (_, line) => FakeOpusMtNative.Mangle(line);

        TranslationResult next = await translator.TranslateAsync(Request("Hello again."), Ct);
        Assert.True(next.IsSuccess, next.ToString());
    }

    [Fact]
    public async Task Multi_segment_unrelated_sanitiser_failure_stays_validation_failed_even_if_another_segment_retried()
    {
        string firstSegment = string.Join(' ', Enumerable.Range(1, 18).Select(i => $"Normal sentence number {i}."));
        string secondSegment = "multi-agent orchestration, and";
        string text = firstSegment + " " + secondSegment;

        int secondCalls = 0;
        _native.Transform = (_, line) =>
        {
            if (line.Contains("multi-agent", StringComparison.OrdinalIgnoreCase))
            {
                return ++secondCalls == 1
                    ? "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và."
                    : "Điều phối đa tác nhân, và.";
            }

            // Extremely short output for a 400-char segment trips OutputSanitizer LengthRatioTooLow.
            return "Ok.";
        };
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(text), Ct);

        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
    }

    [Fact]
    public async Task Double_degeneration_returns_structured_failure_after_one_retry_without_source_passthrough()
    {
        _native.Transform = static (_, _) => "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và";
        using OpusMtTranslator translator = Create();
        const string source = "multi-agent orchestration, and";

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected");
        Assert.All(_logs, e => Assert.DoesNotContain(source, e.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.All(_logs, e => Assert.DoesNotContain("tổ hợp", e.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Degeneration_retry_native_failure_returns_unavailable_without_source_passthrough()
    {
        int calls = 0;
        _native.Transform = (_, _) =>
        {
            if (++calls == 1)
            {
                _native.TranslateFailures.Enqueue((OpusMtNativeStatus.TranslateFailed, "native translation failed"));
                return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và";
            }

            return "unused";
        };
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("multi-agent orchestration, and"), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.Unavailable, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected");
    }

    [Fact]
    public async Task Cancellation_before_retry_stops_without_invoking_second_native_call()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _native.Transform = (_, _) =>
        {
            cts.Cancel();
            return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và";
        };
        using OpusMtTranslator translator = Create();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await translator.TranslateAsync(Request("multi-agent orchestration, and"), cts.Token));

        Assert.Equal(1, _native.TranslateCalls);
    }

    [Fact]
    public async Task Cancellation_during_retry_throws_and_translator_recovers()
    {
        var retryEntered = new SemaphoreSlim(0);
        int calls = 0;
        _native.TransformWithOptions = (_, _, _) =>
        {
            if (++calls == 1)
            {
                _native.BlockUntilCancelled = true;
                _native.TranslateEntered = retryEntered;
                return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và";
            }

            return "Điều phối đa tác nhân, và";
        };

        // Fake time: the retry deadline can never beat the caller's cancellation on a loaded machine.
        using OpusMtTranslator translator = Create(timeProvider: new FakeTimeProvider());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        ValueTask<TranslationResult> pending = translator.TranslateAsync(Request("multi-agent orchestration, and"), cts.Token);
        Assert.True(await retryEntered.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(2, _native.TranslateCalls);

        _native.BlockUntilCancelled = false;
        _native.TranslateEntered = null;
        _native.TransformWithOptions = null;
        _native.Transform = static (_, line) => FakeOpusMtNative.Mangle(line);

        TranslationResult next = await translator.TranslateAsync(Request("Hello again."), Ct);
        Assert.True(next.IsSuccess, next.ToString());
    }

    [Fact]
    public async Task Pivot_degeneration_on_first_leg_returns_structured_failure_without_feeding_second_leg()
    {
        _native.Transform = static (pack, _) => pack == "opus-mt-ja-en"
            ? "repeat repeat repeat repeat repeat repeat"
            : "should not run";
        using OpusMtTranslator translator = Create();
        const string source = "おはようございます。";

        TranslationResult result = await translator.TranslateAsync(Request(source, "ja", "vi"), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.All(_native.Batches, b => Assert.Equal("opus-mt-ja-en", b.Pack));
    }

    [Fact]
    public async Task Untranslated_english_passthrough_retries_once_and_recovers_when_retry_translates()
    {
        int calls = 0;
        _native.Transform = (_, _) => ++calls == 1
            ? "what people are owed."
            : "những gì mọi người xứng đáng được nhận.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request("what people are owed"), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("những gì mọi người xứng đáng được nhận", result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.recovered");
    }

    [Fact]
    public async Task Untranslated_english_passthrough_persisting_after_retry_never_returns_source_text()
    {
        const string source = "T3 code? It's a free open source software.";
        _native.Transform = static (_, line) => line;
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(source), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
        Assert.Equal(2, _native.TranslateCalls);
        Assert.Contains(_logs, e => e.EventName == "degeneration.retry");
        Assert.Contains(_logs, e => e.EventName == "degeneration.rejected");
    }

    [Fact]
    public async Task Multi_segment_with_unrecovered_segment_never_leaks_english_into_vietnamese_output()
    {
        string firstSegment = string.Join(' ', Enumerable.Range(1, 18).Select(i => $"Normal sentence number {i}."));
        string secondSegment = "what people are owed";
        string text = firstSegment + " " + secondSegment;

        _native.Transform = (_, line) =>
        {
            if (line.Contains("what people are owed", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }

            return "Câu tiếng Việt hợp lệ cho đoạn đầu tiên.";
        };
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(text), Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Post_retry_sanitizer_failure_never_falls_back_to_source_text()
    {
        int calls = 0;
        _native.Transform = (_, _) => ++calls == 1
            ? "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp."
            : "Ok.";
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(
            Request("This is a much longer sentence that requires a proportional Vietnamese translation."),
            Ct);

        Assert.False(result.IsSuccess, result.ToString());
        Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Multi_segment_degeneration_retries_only_the_degenerated_segment()
    {
        string firstSegment = string.Join(' ', Enumerable.Range(1, 18).Select(i => $"Normal sentence number {i}."));
        string secondSegment = "multi-agent orchestration, and";
        string text = firstSegment + " " + secondSegment;

        int secondCalls = 0;
        _native.Transform = (_, line) =>
        {
            int fragment = line.IndexOf("multi-agent", StringComparison.OrdinalIgnoreCase);
            if (fragment >= 0)
            {
                // The first pass drops the segment's leading sentences and loops on the fragment; the retry is faithful.
                return ++secondCalls == 1
                    ? "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp, và."
                    : FakeOpusMtNative.Mangle(line[..fragment]) + "Điều phối đa tác nhân, và.";
            }

            return FakeOpusMtNative.Mangle(line);
        };
        using OpusMtTranslator translator = Create();

        TranslationResult result = await translator.TranslateAsync(Request(text), Ct);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.EndsWith("Điều phối đa tác nhân, và", result.Text, StringComparison.Ordinal);
        var batches = _native.Batches.ToArray();
        Assert.Equal(2, batches.Length);
        Assert.True(batches[0].Lines.Length >= 2);
        Assert.Equal([batches[0].Lines[^1]], batches[1].Lines);
        Assert.Contains("multi-agent", batches[1].Lines[0], StringComparison.OrdinalIgnoreCase);
    }
}
