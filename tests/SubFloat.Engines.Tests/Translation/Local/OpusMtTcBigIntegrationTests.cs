using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>
/// Real native runs of the enhanced <c>opus-mt-tc-big-en-vi</c> pack (multilingual tc-bible-big, <c>&gt;&gt;vie&lt;&lt;</c>
/// token, ABI 2). Skipped unless <c>SUBFLOAT_CT2_MODEL_DIR</c> holds both <c>opus-mt-en-vi</c> and
/// <c>opus-mt-tc-big-en-vi</c> and the native library is available.
/// </summary>
[Trait("Category", "LocalMt")]
[Collection(LocalMtCollection.Name)]
public sealed class OpusMtTcBigIntegrationTests
{
    private const string Enhanced = "opus-mt-tc-big-en-vi";
    private const string Light = "opus-mt-en-vi";

    private static readonly string[] Sentences =
    [
        "Once the container image is under fifty megabytes, deploying it to Kubernetes takes only a few seconds.",
        "After the Windows 24H2 update, check your 1080p scaling settings in VS Code so crisp fonts don't look blurry.",
        "Before you rebase the Git branch, commit the changes you want to keep.",
        "Good morning everyone, welcome back to the live stream.",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Enhanced_pack_translates_english_to_vietnamese()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        var logs = new ConcurrentQueue<OpusMtLogEntry>();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(options.PackRootDirectory, log: logs.Enqueue));

        await translator.LoadAsync("en", "vi", Ct);
        Assert.Equal([Enhanced], translator.LoadedPackIds);
        foreach (string sentence in Sentences)
        {
            var stopwatch = Stopwatch.StartNew();
            TranslationResult result = await TranslateAsync(translator, sentence);
            OpusMtIntegrationTests.Write(string.Create(
                CultureInfo.InvariantCulture, $"tc-big {stopwatch.Elapsed.TotalMilliseconds:F0} ms | {result.Status} | {result.Text}"));

            Assert.True(result.IsSuccess, result.ToString());
            Assert.True(OpusMtIntegrationTests.HasVietnameseDiacritics(result.Text), result.Text);
            Assert.DoesNotContain(">>", result.Text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(logs, e => e.EventName == "load.fallback");
    }

    [Fact]
    public async Task Streaming_pronunciation_and_truncated_mid_clause_sequences_never_emit_mistranslated_fragments()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(options.PackRootDirectory));
        await translator.LoadAsync("en", "vi", Ct);
        Assert.Equal([Enhanced], translator.LoadedPackIds);

        // 1. Exact real-hardware Dell bug: progressive streaming of
        //    "you can practice your listening skills and also your pronunciation skills"
        //    (including mid-word "pronoun" and dangling tails "and also your").
        string[] pronunciationPartials =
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
        var emitted = new List<(string Source, string Vi)>();
        foreach (string partial in pronunciationPartials)
        {
            foreach (bool dwell in new[] { false, true })
            {
                SubFloat.Core.Translation.Scheduling.PrefixCommitDecision decision =
                    SubFloat.Core.Translation.Scheduling.SimultaneousPrefixPolicy.Evaluate(
                        partial.AsSpan(),
                        lastPrefix.AsSpan(),
                        lastUnits,
                        sourceLanguage: "en",
                        dwellElapsed: dwell);
                if (!decision.ShouldCommit)
                {
                    continue;
                }

                string committed = SubFloat.Core.Translation.Scheduling.SimultaneousPrefixPolicy.SlicePrefix(partial, decision);
                lastPrefix = committed;
                lastUnits = decision.PrefixUnits;

                TranslationResult partialResult = await translator.TranslateAsync(
                    new TranslationRequest(committed, "en", "vi", isPartial: true), Ct);
                Assert.True(partialResult.IsSuccess, $"Partial '{committed}' failed: {partialResult}");
                emitted.Add((committed, partialResult.Text));
                OpusMtIntegrationTests.Write($"partial '{committed}' -> '{partialResult.Text}'");
            }
        }

        const string finalPronunciation = "you can practice your listening skills and also your pronunciation skills.";
        TranslationResult finalResult = await translator.TranslateAsync(
            new TranslationRequest(finalPronunciation, "en", "vi", isPartial: false), Ct);
        Assert.True(finalResult.IsSuccess, finalResult.ToString());
        emitted.Add((finalPronunciation, finalResult.Text));
        OpusMtIntegrationTests.Write($"final '{finalPronunciation}' -> '{finalResult.Text}'");

        // MUST NEVER emit "đại từ" or "mình và cũng là đại từ" on any partial or final update.
        foreach ((string source, string vi) in emitted)
        {
            Assert.DoesNotContain("đại từ", vi, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mình và cũng là đại từ", vi, StringComparison.OrdinalIgnoreCase);
            Assert.True(OpusMtIntegrationTests.HasVietnameseDiacritics(vi), $"Missing Vietnamese diacritics for '{source}': '{vi}'");
        }

        // Final Vietnamese must accurately convey listening + pronunciation skills ("nghe" and "phát âm").
        Assert.Contains("nghe", finalResult.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("phát âm", finalResult.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kỹ năng", finalResult.Text, StringComparison.OrdinalIgnoreCase);

        // 2. Additional truncated mid-clause / mid-word streaming sequences.
        (string[] Partials, string Final, string[] ExpectedViSubstrings)[] additionalSequences =
        [
            (
                [
                    "before",
                    "before you",
                    "before you open a",
                    "before you open a pull",
                    "before you open a pull request to",
                    "before you open a pull request to merge",
                    "before you open a pull request to merge into the",
                ],
                "Before you open a pull request, run the test suite locally.",
                ["pull request", "cục bộ"]
            ),
            (
                [
                    "we",
                    "we can",
                    "we can check the",
                    "we can check the micro",
                    "we can check the microphone level and",
                    "we can check the microphone level and also your",
                ],
                "We can check the microphone level and also your speaker volume.",
                ["micro", "loa"]
            ),
            (
                [
                    "when",
                    "when the",
                    "when the server is",
                    "when the server is under heavy",
                    "when the server is under heavy load and",
                    "when the server is under heavy load and the",
                ],
                "When the server is under heavy load, we queue the background jobs.",
                ["máy chủ", "tải"]
            ),
            (
                [
                    "this",
                    "this tool",
                    "this tool translates",
                    "this tool translates live",
                    "this tool translates live captions without",
                    "this tool translates live captions without sending your",
                ],
                "This tool translates live captions without sending your audio to the cloud.",
                ["phụ đề", "âm thanh"]
            ),
            (
                [
                    "please",
                    "please update",
                    "please update your",
                    "please update your graphics",
                    "please update your graphics driver before",
                    "please update your graphics driver before running the",
                ],
                "Please update your graphics driver before running the benchmark.",
                ["đồ họa"]
            ),
        ];

        foreach ((string[] seqPartials, string seqFinal, string[] expectedVi) in additionalSequences)
        {
            string seqLast = string.Empty;
            int seqUnits = 0;
            foreach (string p in seqPartials)
            {
                SubFloat.Core.Translation.Scheduling.PrefixCommitDecision d =
                    SubFloat.Core.Translation.Scheduling.SimultaneousPrefixPolicy.Evaluate(
                        p.AsSpan(), seqLast.AsSpan(), seqUnits, "en", dwellElapsed: true);
                if (!d.ShouldCommit)
                {
                    continue;
                }

                string committed = SubFloat.Core.Translation.Scheduling.SimultaneousPrefixPolicy.SlicePrefix(p, d);
                seqLast = committed;
                seqUnits = d.PrefixUnits;

                int words = committed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                Assert.True(words >= SubFloat.Core.Translation.Scheduling.SimultaneousPrefixPolicy.MinStandalonePartialUnits,
                    $"Premature short partial committed: '{committed}'");
                TranslationResult pr = await translator.TranslateAsync(new TranslationRequest(committed, "en", "vi", isPartial: true), Ct);
                Assert.True(pr.IsSuccess, $"Partial '{committed}' failed: {pr}");
                Assert.DoesNotContain("đại từ", pr.Text, StringComparison.OrdinalIgnoreCase);
            }

            TranslationResult fr = await translator.TranslateAsync(new TranslationRequest(seqFinal, "en", "vi", isPartial: false), Ct);
            Assert.True(fr.IsSuccess, $"Final '{seqFinal}' failed: {fr}");
            Assert.True(OpusMtIntegrationTests.HasVietnameseDiacritics(fr.Text), fr.Text);
            OpusMtIntegrationTests.Write($"seq final '{seqFinal}' -> '{fr.Text}'");
            foreach (string expected in expectedVi)
            {
                Assert.Contains(expected, fr.Text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void Native_rejects_unknown_and_malformed_language_tokens_with_typed_errors()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        OpusMtNative native = OpusMtNative.Load(options.NativeLibraryPath);
        IntPtr model = LoadModel(native, Path.Combine(options.PackRootDirectory, Enhanced));
        try
        {
            Assert.Equal(OpusMtNativeStatus.Ok, Translate(native, model, ">>vie<<", out string vietnamese));
            Assert.True(OpusMtIntegrationTests.HasVietnameseDiacritics(vietnamese), vietnamese);

            Assert.Equal(OpusMtNativeStatus.InvalidArgument, Translate(native, model, ">>xyz<<", out string unknown));
            Assert.Contains("vocabulary", unknown, StringComparison.Ordinal);
            Assert.Equal(OpusMtNativeStatus.InvalidArgument, Translate(native, model, ">>vie <<", out _));
            Assert.Equal(OpusMtNativeStatus.InvalidArgument, Translate(native, model, new string('x', 40), out _));
        }
        finally
        {
            native.Unload(model);
        }
    }

    [Fact]
    public void Native_accepts_abi_1_sized_translate_options()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        OpusMtNative native = OpusMtNative.Load(options.NativeLibraryPath);
        Assert.Equal(OpusMtNative.ExpectedAbiVersion, native.AbiVersion());
        IntPtr model = LoadModel(native, Path.Combine(options.PackRootDirectory, Light));
        try
        {
            int v1Size = (int)Marshal.OffsetOf<OpusMtNativeTranslateOptions>(nameof(OpusMtNativeTranslateOptions.TargetLangToken));

            // A v1 caller's struct ends before the token, so whatever follows it must be ignored.
            Assert.Equal(OpusMtNativeStatus.Ok, Translate(native, model, ">>never-read<<", out string text, structSize: v1Size));
            Assert.True(OpusMtIntegrationTests.HasVietnameseDiacritics(text), text);
            Assert.Equal(OpusMtNativeStatus.InvalidArgument, Translate(native, model, null, out _, structSize: v1Size - 4));
        }
        finally
        {
            native.Unload(model);
        }
    }

    [Fact]
    public async Task Unload_releases_at_least_150_megabytes()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(options.PackRootDirectory));

        double baseline = ProcessMemory.ResidentMegabytes();
        await translator.LoadAsync("en", "vi", Ct);
        foreach (string sentence in Sentences)
        {
            Assert.True((await TranslateAsync(translator, sentence)).IsSuccess);
        }

        double active = ProcessMemory.ResidentMegabytes();
        await translator.UnloadAsync(Ct);
        double after = ProcessMemory.ResidentMegabytes();
        OpusMtIntegrationTests.Write(string.Create(
            CultureInfo.InvariantCulture,
            $"tc-big RSS MB: baseline {baseline:F1}, active +{active - baseline:F1}, after unload +{after - baseline:F1}, released {active - after:F1}"));

        Assert.InRange(active - after, 150, double.MaxValue);
        Assert.InRange(after - baseline, double.MinValue, 40);
    }

    [Fact]
    public async Task Corrupt_enhanced_pack_falls_back_to_the_light_pack()
    {
        OpusMtTranslatorOptions options = OptionsOrSkip();
        string root = Path.Combine(Path.GetTempPath(), "subfloat-tcbig-fallback-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, Enhanced));
            Directory.CreateDirectory(Path.Combine(root, Light));
            foreach (string file in Directory.EnumerateFiles(Path.Combine(options.PackRootDirectory, Light)))
            {
                File.Copy(file, Path.Combine(root, Light, Path.GetFileName(file)));
            }

            foreach (string file in new[] { "model.bin", "config.json", "shared_vocabulary.json", "source.spm", "target.spm" })
            {
                File.WriteAllBytes(Path.Combine(root, Enhanced, file), [0x00, 0xFF, 0x13, 0x37]);
            }

            var logs = new ConcurrentQueue<OpusMtLogEntry>();
            await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(root, log: logs.Enqueue));
            TranslationResult result = await TranslateAsync(translator, Sentences[3]);

            Assert.True(result.IsSuccess, result.ToString());
            Assert.Equal([Light], translator.LoadedPackIds);
            Assert.Contains(logs, e => e.EventName == "load.fallback");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static OpusMtTranslatorOptions OptionsOrSkip()
    {
        OpusMtTranslatorOptions options = OpusMtIntegrationTests.OptionsOrSkip();
        if (!File.Exists(Path.Combine(options.PackRootDirectory, Enhanced, "model.bin")))
        {
            Assert.Skip($"{Enhanced} is not in the pack root.");
        }

        return options;
    }

    private static async Task<TranslationResult> TranslateAsync(OpusMtTranslator translator, string text)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await translator.TranslateAsync(new TranslationRequest(text, "en", "vi"), timeout.Token);
    }

    private static IntPtr LoadModel(OpusMtNative native, string directory)
    {
        var load = new OpusMtNativeLoadOptions { StructSize = Marshal.SizeOf<OpusMtNativeLoadOptions>(), IntraThreads = 1, InterThreads = 1 };
        byte[] error = new byte[512];
        int status = native.Load(Encoding.UTF8.GetBytes(directory + "\0"), ref load, out IntPtr model, error, error.Length);
        Assert.Equal(OpusMtNativeStatus.Ok, status);
        return model;
    }

    private static int Translate(OpusMtNative native, IntPtr model, string? token, out string text, int? structSize = null)
    {
        byte[]? tokenBytes = token is null ? null : Encoding.UTF8.GetBytes(token + "\0");
        GCHandle pin = tokenBytes is null ? default : GCHandle.Alloc(tokenBytes, GCHandleType.Pinned);
        try
        {
            var options = new OpusMtNativeTranslateOptions
            {
                StructSize = structSize ?? Marshal.SizeOf<OpusMtNativeTranslateOptions>(),
                BeamSize = 1,
                NoRepeatNgramSize = 3,
                RepetitionPenalty = 1.2f,
                MaxInputTokens = 256,
                MaxDecodingLength = 128,
                TargetLangToken = tokenBytes is null ? IntPtr.Zero : pin.AddrOfPinnedObject(),
            };
            byte[] input = Encoding.UTF8.GetBytes("Good morning everyone, welcome back to the live stream.\0");
            byte[] output = new byte[4096];
            byte[] error = new byte[512];
            int status = native.TranslateBatch(
                model, input, input.Length, 1, ref options, IntPtr.Zero, output, output.Length, out int length, error, error.Length);
            text = status == OpusMtNativeStatus.Ok
                ? Encoding.UTF8.GetString(output, 0, Math.Max(0, length - 1))
                : Encoding.UTF8.GetString(error, 0, Math.Max(0, Array.IndexOf(error, (byte)0)));
            return status;
        }
        finally
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }
        }
    }
}
