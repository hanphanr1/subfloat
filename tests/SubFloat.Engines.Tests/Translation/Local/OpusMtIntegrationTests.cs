using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Whisper.net;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalMtCollection
{
    public const string Name = "LocalMt";
}

/// <summary>
/// Real native runs against locally converted int8 light packs (enhanced packs are covered by
/// <see cref="OpusMtTcBigIntegrationTests"/>). Skipped unless <c>SUBFLOAT_CT2_MODEL_DIR</c> points at a pack root and the
/// native library is available (<c>SUBFLOAT_CT2_NATIVE</c> or the application folder).
/// </summary>
[Trait("Category", "LocalMt")]
[Collection(LocalMtCollection.Name)]
public sealed class OpusMtIntegrationTests
{
    private const string PackRootVariable = "SUBFLOAT_CT2_MODEL_DIR";
    private const int PivotCycles = 5;

    private static readonly string[] EnglishSentences =
    [
        "Good morning everyone, welcome back to the live stream.",
        "Please check your microphone level before starting the recording.",
        "The audio quality sounds much clearer after reducing background noise.",
        "If translation is slow, you can switch to a lighter speech model.",
        "All transcripts are saved locally on your computer.",
        "Let us take a short break and continue with the second part.",
        "Can you hear the speaker clearly when the music gets loud?",
        "Thank you for watching and leaving helpful feedback.",
        "The download will resume automatically if the connection drops.",
        "My brother is cooking dinner for the whole family tonight.",
        "The weather today is warm and sunny in the city.",
        "We will meet at the library at three in the afternoon.",
        "This small village is famous for its green tea.",
        "She reads a new book every week before going to bed.",
        "The train to the coast leaves early tomorrow morning.",
        "Our team finished the project two days ahead of schedule.",
        "Please drink more water when the weather is hot.",
        "The children are playing football in the park.",
        "I would like to order a cup of coffee and a sandwich.",
        "The museum opens at nine and closes at five every day.",
    ];

    private static readonly string[] VietnameseSentences =
    [
        "Xin chào mọi người, hôm nay trời rất đẹp.",
        "Tôi muốn mua một cuốn sách mới.",
        "Cảm ơn bạn đã xem video này.",
        "Chúng tôi sẽ gặp nhau vào buổi chiều.",
        "Gia đình tôi sống ở một thành phố nhỏ.",
    ];

    private static readonly string[] JapaneseSentences =
    [
        "おはようございます、今日の配信へようこそ。",
        "音声が小さく聞こえる場合は設定を開いてください。",
        "このツールはインターネットに接続せずに動作します。",
        "少し休憩してから次のセクションに進みましょう。",
        "最後までご視聴いただきありがとうございました。",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task English_to_vietnamese_twenty_sentences_pass_ac7_checks()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        await translator.LoadAsync("en", "vi", Ct);
        await TranslateAsync(translator, EnglishSentences[0], "en", "vi");

        var timings = new List<double>();
        foreach (string sentence in EnglishSentences)
        {
            var stopwatch = Stopwatch.StartNew();
            TranslationResult result = await TranslateAsync(translator, sentence, "en", "vi");
            timings.Add(stopwatch.Elapsed.TotalMilliseconds);

            Assert.True(result.IsSuccess, $"{result} for sentence {Array.IndexOf(EnglishSentences, sentence)}");
            Assert.True(HasVietnameseDiacritics(result.Text), $"No Vietnamese diacritics in sentence {Array.IndexOf(EnglishSentences, sentence)}");
            Assert.False(string.Equals(result.Text, sentence, StringComparison.OrdinalIgnoreCase));
        }

        Report("en->vi", timings);
    }

    [Theory]
    [InlineData("Okay.", "So today we test the new speech model on a slow laptop.")]
    [InlineData("Good evening, everyone.", "Tomorrow morning brings clear skies across the northern valley.")]
    public async Task A_short_opening_sentence_and_the_next_sentence_both_survive(string opener, string next)
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        TranslationResult first = await TranslateAsync(translator, opener, "en", "vi");
        TranslationResult second = await TranslateAsync(translator, next, "en", "vi");
        TranslationResult joined = await TranslateAsync(translator, $"{opener} {next}", "en", "vi");

        Assert.True(first.IsSuccess && second.IsSuccess && joined.IsSuccess, $"{first} / {second} / {joined}");
        Assert.StartsWith(first.Text, joined.Text, StringComparison.Ordinal);
        Assert.EndsWith(second.Text, joined.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Vietnamese_to_english_sanity()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        var timings = new List<double>();
        foreach (string sentence in VietnameseSentences)
        {
            var stopwatch = Stopwatch.StartNew();
            TranslationResult result = await TranslateAsync(translator, sentence, "vi", "en");
            timings.Add(stopwatch.Elapsed.TotalMilliseconds);

            Assert.True(result.IsSuccess, result.ToString());
            Assert.False(HasVietnameseDiacritics(result.Text));
            Assert.Contains(result.Text, char.IsAsciiLetter);
        }

        Report("vi->en", timings);
    }

    [Fact]
    public async Task Japanese_pivots_through_english_to_vietnamese()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        var timings = new List<double>();
        foreach (string sentence in JapaneseSentences)
        {
            var stopwatch = Stopwatch.StartNew();
            TranslationResult result = await TranslateAsync(translator, sentence, "ja", "vi");
            timings.Add(stopwatch.Elapsed.TotalMilliseconds);

            Assert.True(result.IsSuccess, result.ToString());
            Assert.True(HasVietnameseDiacritics(result.Text));
        }

        Assert.Equal(["opus-mt-ja-en", "opus-mt-en-vi"], translator.LoadedPackIds);
        Report("ja->en->vi", timings);
    }

    [Fact]
    public async Task Long_and_empty_inputs_are_bounded()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        string longText = string.Join(' ', EnglishSentences);

        var stopwatch = Stopwatch.StartNew();
        TranslationResult longResult = await TranslateAsync(translator, longText, "en", "vi");
        stopwatch.Stop();
        TranslationResult empty = await TranslateAsync(translator, "   ", "en", "vi");

        // The light model can drop a whole sentence of a 20-sentence block; when that sentence carries numbers the fact
        // guard rejects the block instead of publishing it without them.
        Assert.True(
            longResult.IsSuccess || (longResult.Status == TranslationStatus.ValidationFailed && longResult.Text is null),
            longResult.ToString());
        if (longResult.IsSuccess)
        {
            Assert.True(HasVietnameseDiacritics(longResult.Text));
        }

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.Equal(TranslationStatus.ValidationFailed, empty.Status);
        Write(string.Create(CultureInfo.InvariantCulture, $"long input: {longText.Length} chars in {stopwatch.Elapsed.TotalMilliseconds:F0} ms"));
    }

    [Theory]
    [InlineData("ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha ha")]
    [InlineData("no no no no no no no no no no no no no no no no")]
    [InlineData("Yes, yes, yes, yes, yes, yes, yes, yes, yes, yes, yes, yes.")]
    [InlineData("Thank you thank you thank you thank you thank you thank you.")]
    public async Task Repetitive_input_does_not_produce_runaway_loops(string text)
    {
        await using OpusMtTranslator translator = CreateOrSkip();

        var stopwatch = Stopwatch.StartNew();
        TranslationResult result = await TranslateAsync(translator, text, "en", "vi");

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.True(
            result.Status is TranslationStatus.Success or TranslationStatus.ValidationFailed,
            result.ToString());
        if (result.IsSuccess)
        {
            // A runaway loop decodes to the token cap; mirroring the input's own repetition stays proportional to it.
            int sourceWords = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            int outputWords = result.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            Assert.InRange(outputWords, 1, (sourceWords * 2) + 8);
        }
    }

    [Fact]
    public async Task A_standalone_technical_name_keeps_its_spelling_and_leading_ellipsis()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        TranslationResult result = await TranslateAsync(translator, "...T3 code", "en", "vi");
        Assert.True(result.IsSuccess, result.ToString());
        Assert.Equal("...T3 Code", result.Text);
    }

    [Theory]
    [InlineData("working with T3 code", true)]
    [InlineData("This is T3 code", true)]
    [InlineData("multi-agent orchestration, and", false)]
    public async Task Technical_fragments_translate_cleanly_without_fallback(string text, bool expectT3Token)
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        await translator.LoadAsync("en", "vi", Ct);
        await TranslateAsync(translator, EnglishSentences[0], "en", "vi");

        var stopwatch = Stopwatch.StartNew();
        TranslationResult result = await TranslateAsync(translator, text, "en", "vi");
        stopwatch.Stop();

        Write(string.Create(
            CultureInfo.InvariantCulture,
            $"fragment {stopwatch.Elapsed.TotalMilliseconds:F0} ms | src='{text}' -> status={result.Status} out='{result.Text}'"));

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.True(result.IsSuccess, result.ToString());
        Assert.False(string.Equals(result.Text, text, StringComparison.OrdinalIgnoreCase), $"Unexpected fallback to source text for '{text}'.");
        Assert.True(HasVietnameseDiacritics(result.Text), $"Expected Vietnamese output for '{text}', got '{result.Text}'.");
        Assert.Equal(OpusMtDegenerationReason.None, OpusMtDegenerationGuard.Detect(text, result.Text));
        if (expectT3Token)
        {
            Assert.Contains("T3", result.Text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("Đa đa chiều", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("T3-3", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("3 3 3", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Til 3", result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Lone_identifier_is_kept_verbatim_or_rejected_cleanly_within_budget()
    {
        OpusMtTranslatorOptions baseOptions = OptionsOrSkip();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<OpusMtLogEntry>();
        var options = new OpusMtTranslatorOptions(baseOptions.PackRootDirectory, log: logs.Enqueue, preferEnhancedPacks: false);
        await using var translator = new OpusMtTranslator(options);
        await translator.LoadAsync("en", "vi", Ct);
        await TranslateAsync(translator, EnglishSentences[0], "en", "vi");

        var stopwatch = Stopwatch.StartNew();
        TranslationResult result = await TranslateAsync(translator, "T3", "en", "vi");
        stopwatch.Stop();

        Write(string.Create(
            CultureInfo.InvariantCulture,
            $"lone identifier {stopwatch.Elapsed.TotalMilliseconds:F0} ms | src='T3' -> status={result.Status} out='{result.Text}'"));

        // Backends differ in int8 numerics: one keeps the identifier, another degenerates and the guard rejects it.
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        if (result.IsSuccess)
        {
            Assert.Equal("T3", result.Text);
        }
        else
        {
            Assert.Equal(TranslationStatus.ValidationFailed, result.Status);
            Assert.Null(result.Text);
            Assert.Contains(logs, e => e.EventName == "degeneration.rejected");
        }
    }

    [Fact]
    public async Task Cancellation_mid_translation_stops_quickly_and_the_translator_recovers()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        await translator.LoadAsync("en", "vi", Ct);
        string longText = string.Join(' ', EnglishSentences);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        ValueTask<TranslationResult> pending = translator.TranslateAsync(new TranslationRequest(longText, "en", "vi"), cts.Token);
        await Task.Delay(150, Ct);
        var stopwatch = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        stopwatch.Stop();

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        TranslationResult next = await TranslateAsync(translator, EnglishSentences[1], "en", "vi");
        Assert.True(next.IsSuccess, next.ToString());
        Write(string.Create(CultureInfo.InvariantCulture, $"cancel latency: {stopwatch.Elapsed.TotalMilliseconds:F0} ms"));
    }

    [Fact]
    public async Task Concurrent_calls_match_sequential_results()
    {
        await using OpusMtTranslator translator = CreateOrSkip();
        string[] inputs = EnglishSentences[..6];
        var sequential = new List<string>();
        foreach (string input in inputs)
        {
            TranslationResult result = await TranslateAsync(translator, input, "en", "vi");
            sequential.Add(result.Text ?? string.Empty);
        }

        TranslationResult[] concurrent = await Task.WhenAll(
                inputs.Select(input => translator.TranslateAsync(new TranslationRequest(input, "en", "vi"), Ct).AsTask()))
            .WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal(sequential, concurrent.Select(r => r.Text ?? string.Empty));
    }

    [Fact]
    public async Task Unload_returns_resident_memory_to_baseline()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        await using (OpusMtTranslator warm = new(options))
        {
            await warm.LoadAsync("en", "vi", Ct);
        }

        double baseline = ProcessMemory.ResidentMegabytes();
        await using var translator = new OpusMtTranslator(options);

        await translator.LoadAsync("en", "vi", Ct);
        double loadedDirect = ProcessMemory.ResidentMegabytes();
        foreach (string sentence in EnglishSentences)
        {
            await TranslateAsync(translator, sentence, "en", "vi");
        }

        double activeDirect = ProcessMemory.ResidentMegabytes();
        await translator.UnloadAsync(Ct);
        double afterDirectUnload = ProcessMemory.ResidentMegabytes();

        var report = new StringBuilder(string.Create(
            CultureInfo.InvariantCulture,
            $"RSS MB: baseline {baseline:F1}; en-vi loaded {loadedDirect:F1} (+{loadedDirect - baseline:F1}), active {activeDirect:F1} (+{activeDirect - baseline:F1}), after unload {afterDirectUnload:F1} (+{afterDirectUnload - baseline:F1})"));

        // Repeated pivot cycles: freed native weights must leave the process, not pile up in allocator arenas.
        var activePivot = new double[PivotCycles];
        var afterPivotUnload = new double[PivotCycles];
        for (int cycle = 0; cycle < PivotCycles; cycle++)
        {
            await translator.LoadAsync("ja", "vi", Ct);
            foreach (string sentence in JapaneseSentences)
            {
                await TranslateAsync(translator, sentence, "ja", "vi");
            }

            activePivot[cycle] = ProcessMemory.ResidentMegabytes() - baseline;
            await translator.UnloadAsync(Ct);
            afterPivotUnload[cycle] = ProcessMemory.ResidentMegabytes() - baseline;
            report.Append(CultureInfo.InvariantCulture, $"; pivot cycle {cycle + 1} active +{activePivot[cycle]:F1}, after unload +{afterPivotUnload[cycle]:F1}");
        }

        Write(report.ToString());
        Assert.InRange(afterDirectUnload - baseline, double.MinValue, 40);
        for (int cycle = 0; cycle < PivotCycles; cycle++)
        {
            Assert.InRange(activePivot[cycle], 0, 250);
            Assert.InRange(afterPivotUnload[cycle], double.MinValue, 40);
        }
    }

    [Fact]
    public void Load_errors_name_the_pack_directory_but_not_the_user_path()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        OpusMtNative native = OpusMtNative.Load(options.NativeLibraryPath);
        string parent = Path.Combine(Path.GetTempPath(), "subfloat-private-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(parent, "opus-mt-no-weights");
        Directory.CreateDirectory(directory);
        try
        {
            // Valid tokenizers but no model.bin: the failure comes from CTranslate2's own model reader.
            foreach (string file in new[] { "source.spm", "target.spm" })
            {
                File.Copy(Path.Combine(options.PackRootDirectory, "opus-mt-en-vi", file), Path.Combine(directory, file));
            }

            var load = new OpusMtNativeLoadOptions { StructSize = Marshal.SizeOf<OpusMtNativeLoadOptions>(), IntraThreads = 1, InterThreads = 1 };
            byte[] error = new byte[512];
            int status = native.Load(Encoding.UTF8.GetBytes(directory + "\0"), ref load, out IntPtr model, error, error.Length);
            int length = Array.IndexOf(error, (byte)0);
            string message = Encoding.UTF8.GetString(error, 0, length < 0 ? error.Length : length);
            Write("load error: " + message.Replace(parent, "<parent>", StringComparison.Ordinal));

            Assert.Equal(OpusMtNativeStatus.LoadFailed, status);
            Assert.Equal(IntPtr.Zero, model);
            Assert.Contains("model.bin", message, StringComparison.Ordinal);
            Assert.Contains("opus-mt-no-weights", message, StringComparison.Ordinal);
            Assert.DoesNotContain(parent, message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task Native_library_coexists_with_whisper_in_one_process()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        string? modelDir = Environment.GetEnvironmentVariable("SUBFLOAT_MODEL_DIR");
        string whisperModel = Path.Combine(modelDir ?? string.Empty, "whisper-tiny", "ggml-tiny.bin");
        if (string.IsNullOrEmpty(modelDir) || !File.Exists(whisperModel))
        {
            Assert.Skip("whisper-tiny is not in SUBFLOAT_MODEL_DIR.");
        }

        await using var translator = new OpusMtTranslator(options);
        TranslationResult before = await TranslateAsync(translator, EnglishSentences[0], "en", "vi");

        using (WhisperFactory factory = WhisperFactory.FromPath(whisperModel))
        await using (WhisperProcessor processor = factory.CreateBuilder().WithLanguage("en").WithThreads(2).Build())
        {
            float[] samples = new float[16_000];
            var rng = new Random(21);
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = (float)((rng.NextDouble() - 0.5) * 0.001);
            }

            await foreach (SegmentData _ in processor.ProcessAsync(samples, Ct))
            {
            }

            TranslationResult during = await TranslateAsync(translator, EnglishSentences[1], "en", "vi");
            Assert.True(during.IsSuccess, during.ToString());
        }

        TranslationResult after = await TranslateAsync(translator, EnglishSentences[2], "en", "vi");
        Assert.True(before.IsSuccess, before.ToString());
        Assert.True(after.IsSuccess, after.ToString());
    }

    internal static OpusMtTranslatorOptions OptionsOrSkip()
    {
        string? root = Environment.GetEnvironmentVariable(PackRootVariable);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "opus-mt-en-vi")))
        {
            Assert.Skip($"{PackRootVariable} does not point at converted Opus-MT packs.");
        }

        string? native = Environment.GetEnvironmentVariable(OpusMtNative.LibraryPathEnvironmentVariable);
        bool nativeAvailable = !string.IsNullOrWhiteSpace(native)
            ? File.Exists(native)
            : File.Exists(Path.Combine(AppContext.BaseDirectory, OpusMtNative.LibraryFileName));
        if (!nativeAvailable)
        {
            Assert.Skip($"Native library {OpusMtNative.LibraryFileName} is not available.");
        }

        return new OpusMtTranslatorOptions(root, preferEnhancedPacks: false);
    }

    private static OpusMtTranslator CreateOrSkip() => new(OptionsOrSkip());

    private static async Task<TranslationResult> TranslateAsync(OpusMtTranslator translator, string text, string source, string target)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await translator.TranslateAsync(new TranslationRequest(text, source, target), timeout.Token);
    }

    internal static bool HasVietnameseDiacritics(string text) =>
        text.Contains('đ', StringComparison.OrdinalIgnoreCase)
        || text.Normalize(NormalizationForm.FormD).Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark);

    private static void Report(string label, List<double> timings)
    {
        double[] sorted = [.. timings.Order()];
        double median = sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
        double p95 = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
        Write(string.Create(CultureInfo.InvariantCulture, $"{label}: {sorted.Length} lines, median {median:F1} ms, p95 {p95:F1} ms, max {sorted[^1]:F1} ms"));
    }

    internal static void Write(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine("[LocalMt] " + line);
    }
}
