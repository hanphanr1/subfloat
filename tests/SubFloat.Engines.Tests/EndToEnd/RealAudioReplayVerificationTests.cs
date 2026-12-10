using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SubFloat.Core.Asr;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Text;
using SubFloat.Engines.Transcription;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.EndToEnd;

/// <summary>
/// Cross-platform (Linux + Windows) verification of the continuous NASA Ep. 424 + -15 dB music-bed replay fixture
/// through the real <see cref="FileAudioSource"/>, <see cref="SherpaOnnxStreamingRecognizer"/>,
/// <see cref="SherpaOnnxPunctuator"/> (when installed), <see cref="OpusMtTranslator"/> (when native library is
/// present), <see cref="CaptionPipeline"/>, <see cref="CaptionSessionSummary"/>, and <see cref="TranscriptDumpWriter"/>.
/// </summary>
[Trait("Category", "ModelBase")]
[Trait("Category", "ReplayGate")]
[Collection(WhisperModelCollection.Name)]
public sealed class RealAudioReplayVerificationTests(WhisperModelFixture models, ITestOutputHelper output)
{
    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh", "um", "mm", "hmm", "er", "ah",
    };

    [Fact]
    public async Task Continuous_nasa_music_fixture_replays_cleanly_with_bounded_summary_and_dump()
    {
        string? wavPath = ResolveReplayWav();
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            Assert.Skip("SUBFLOAT_REPLAY_WAV / nasa424_music_48k.wav not available; run tools/fixtures/fetch-replay-fixture.sh --verify.");
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(6));

        string zipformerDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        string? punctDir = TryResolveInstalledModel(AsrModelAdvisor.OnlinePunctuationEnglish);
        Func<IOnlinePunctuator?>? punctFactory = punctDir is null ? null : () => new SherpaOnnxPunctuator(punctDir);

        int asrThreads = ResolvePositiveIntEnv(
            "SUBFLOAT_REPLAY_ASR_THREADS",
            fallback: SherpaOnnxStreamingOptions.ResolveAutoThreads(Environment.ProcessorCount / 2));
        int mtThreads = ResolvePositiveIntEnv(
            "SUBFLOAT_REPLAY_MT_THREADS",
            fallback: OpusMtTranslatorOptions.DefaultIntraThreads);

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = zipformerDir,
            Threads = asrThreads,
            DisableSpinning = true,
            DecodingMethod = SherpaDecodingMethod.Beam,
            MaxActivePaths = SherpaOnnxStreamingOptions.DefaultMaxActivePaths,
            Hotwords = HotwordList.BuiltInTerms,
            HotwordsScore = HotwordList.ResolveScore(HotwordList.BuiltInTerms.Count),
        });
        await recognizer.LoadAsync(cts.Token);

        bool requireLocalMt = string.Equals(
            Environment.GetEnvironmentVariable("SUBFLOAT_REQUIRE_LOCAL_MT"),
            "1",
            StringComparison.Ordinal);

        OpusMtTranslator? translator = null;
        string? modelDir = Environment.GetEnvironmentVariable(ModelStore.ModelDirEnvironmentVariable);
        string? ct2Native = Environment.GetEnvironmentVariable("SUBFLOAT_CT2_NATIVE");
        if (!string.IsNullOrWhiteSpace(ct2Native))
        {
            Assert.True(
                File.Exists(ct2Native),
                $"SUBFLOAT_CT2_NATIVE was set but the file does not exist: '{ct2Native}'.");
            Assert.True(
                !string.IsNullOrWhiteSpace(modelDir) && Directory.Exists(modelDir),
                $"{ModelStore.ModelDirEnvironmentVariable} must be set and exist when SUBFLOAT_CT2_NATIVE is configured.");

            translator = new OpusMtTranslator(new OpusMtTranslatorOptions(modelDir!, intraThreads: mtThreads, preferEnhancedPacks: true));
            try
            {
                await translator.LoadAsync("en", "vi", cts.Token);
            }
            catch (OpusMtException ex)
            {
                await translator.DisposeAsync();
                translator = null;
                Assert.Fail(
                    $"Failed to load local Opus-MT translator using SUBFLOAT_CT2_NATIVE='{ct2Native}': {ex.Message}. " +
                    "Refusing to silently downgrade to ASR-only mode.");
            }
        }
        else if (requireLocalMt)
        {
            Assert.Fail("SUBFLOAT_REQUIRE_LOCAL_MT=1 is set, but SUBFLOAT_CT2_NATIVE is not configured.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-linux-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dumpPath = Path.Combine(tempDir, "nasa424-dump.jsonl");

        try
        {
            // Always replay at real-time 1.0x so bounded AudioQueueCapacity (100 frames) never overflows and ASR/MT
            // run at realistic continuous pace in both ASR-only and Dual modes.
            const double replaySpeed = 1.0;
            await using var source = new FileAudioSource(wavPath, TimeProvider.System, replaySpeed);
            using var dump = new TranscriptDumpWriter(dumpPath);

            var options = new CaptionPipelineOptions
            {
                Mode = translator is not null ? CaptionMode.Dual : CaptionMode.Source,
                SourceLanguage = "en",
                TargetLanguage = "vi",
                Translator = translator is not null ? TranslatorKind.Local : null,
            };

            await using var pipeline = new CaptionPipeline(
                recognizer,
                TimeProvider.System,
                options,
                localTranslator: translator,
                punctuatorFactory: punctFactory,
                transcriptDump: dump);

            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipeline.StateChanged += st =>
            {
                if (st.Status == CaptionPipelineStatus.SourceEnded)
                {
                    ended.TrySetResult();
                }
            };

            var sw = Stopwatch.StartNew();
            await pipeline.StartAsync(source, "nasa424-replay").WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            await ended.Task.WaitAsync(cts.Token);
            if (translator is not null)
            {
                // Allow the final segment's local translation to settle before StopAsync (unpunctuated 200-char
                // segments on 2-core Linux can take up to ~3.2 s).
                await Task.Delay(TimeSpan.FromMilliseconds(4_000), cts.Token);
            }

            await pipeline.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            sw.Stop();

            CaptionPipelineMetrics metrics = pipeline.GetMetrics();
            CaptionSessionSummary summary = metrics.SessionSummary ?? CaptionSessionSummary.Empty;

            string refPath = Path.Combine(FindRepoRoot(), "tests", "fixtures", "replay", "nasa424_ref.txt");
            string reference = await File.ReadAllTextAsync(refPath, cts.Token);

            Assert.True(File.Exists(dumpPath), "Expected transcript dump JSONL to be flushed on stop.");

            // Opt-in: keep the dump for before/after segment review (the temp directory is deleted below).
            if (Environment.GetEnvironmentVariable("SUBFLOAT_REPLAY_DUMP_OUT") is { Length: > 0 } dumpOut)
            {
                File.Copy(dumpPath, dumpOut, overwrite: true);
            }
            List<TranscriptDumpRecord> records = [];
            foreach (string line in await File.ReadAllLinesAsync(dumpPath, cts.Token))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    TranscriptDumpRecord? rec = JsonSerializer.Deserialize<TranscriptDumpRecord>(line);
                    if (rec is not null)
                    {
                        records.Add(rec);
                    }
                }
            }

            string hypothesis = string.Join(' ', records.Select(static r => r.SourceText));
            (double wer, int edits, int refWords, int hypWords) = ComputeFillerStrippedWer(reference, hypothesis);
            int translatedCount = records.Count(static r => r.HasFinalTranslation);
            int refinedCount = records.Count(static r => r.Refined);

            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Linux NASA+music replay (speed=1.0x, asrT={asrThreads}, mtT={mtThreads}, punct={(punctDir is not null ? "on" : "off")}, mt={(translator is not null ? string.Join(',', translator.LoadedPackIds) : "off")}): wall={sw.Elapsed.TotalSeconds:F1}s, droppedFrames={metrics.DroppedAudioFrames}, finals={summary.Finals} (forced={summary.ForcedFinals}), dumped={records.Count} (translated={translatedCount}, refined={refinedCount}, tr={metrics.CompletedTranslations} [prefix={metrics.CompletedPrefixes}, final={metrics.CompletedFinals}, refine={metrics.CompletedRefinements}], trFail={metrics.TranslationFailures}, untr={summary.UntranslatedFinals}), WER={wer * 100:F2}% ({edits}/{refWords}, hyp={hypWords}), chunkMs p50/p95/max={metrics.Decodes.SessionChunkMsP50:F1}/{metrics.Decodes.SessionChunkMsP95:F1}/{metrics.Decodes.SessionChunkMsMax:F1}, asrRtf p50/p95={metrics.Decodes.SessionRtfP50:F3}/{metrics.Decodes.SessionRtfP95:F3}, flushes={metrics.Decodes.Flushes}, rewrites={summary.CommittedRewrites}, maxChunksBehind={summary.MaxChunksBehind}, commitToTr p50/p95/max={metrics.Latency.CommitToTranslation.P50?.TotalMilliseconds ?? -1:F0}/{metrics.Latency.CommitToTranslation.P95?.TotalMilliseconds ?? -1:F0}/{metrics.Latency.CommitToTranslation.Max?.TotalMilliseconds ?? -1:F0}ms (n={metrics.Latency.CommitToTranslation.TotalSampleCount}), finalToTr p50/p95/max={summary.FinalToTranslation.P50?.TotalMilliseconds ?? -1:F0}/{summary.FinalToTranslation.P95?.TotalMilliseconds ?? -1:F0}/{summary.FinalToTranslation.Max?.TotalMilliseconds ?? -1:F0}ms (n={summary.FinalToTranslation.TotalSampleCount})"));

            Assert.Equal(0, metrics.DroppedAudioFrames);
            Assert.True(summary.Finals >= 15, $"Expected >= 15 finals on 224.3 s NASA clip, got {summary.Finals}.");
            Assert.Equal(0, summary.CommittedRewrites);
            Assert.True(metrics.Decodes.SessionRtfP95 <= 0.50, $"Whole-session ASR RTF p95 {metrics.Decodes.SessionRtfP95:F3} exceeded 0.50.");
            Assert.True(wer <= 0.12, $"Continuous EN WER {wer:P2} exceeded 12% sanity bound.");
            if (translator is not null)
            {
                Assert.True(summary.MaxChunksBehind <= 1, $"maxChunksBehind={summary.MaxChunksBehind} > 1.");
                Assert.True(translatedCount >= 15, $"Expected >= 15 translated finals, got {translatedCount}.");
                Assert.True(records.Count - translatedCount <= 1, $"dumpedUntranslated={records.Count - translatedCount} > 1.");
                Assert.True(metrics.TranslationFailures <= 1, $"translationFailures={metrics.TranslationFailures} > 1.");
                Assert.True(summary.UntranslatedFinals <= 1, $"untranslatedFinals={summary.UntranslatedFinals} > 1.");

                // Prefix-only Vietnamese is flagged in the dump, so both untranslated counters agree in every mode.
                Assert.Equal(summary.UntranslatedFinals, records.Count - translatedCount);
            }
        }
        finally
        {
            if (translator is not null)
            {
                await translator.DisposeAsync();
            }

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static int ResolvePositiveIntEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;

    private static string? ResolveReplayWav()
    {
        string? explicitWav = Environment.GetEnvironmentVariable("SUBFLOAT_REPLAY_WAV");
        if (!string.IsNullOrWhiteSpace(explicitWav))
        {
            return explicitWav;
        }

        string? fixtureDir = Environment.GetEnvironmentVariable("SUBFLOAT_FIXTURE_DIR");
        if (!string.IsNullOrWhiteSpace(fixtureDir))
        {
            string candidate = Path.Combine(fixtureDir, "replay", "nasa424_music_48k.wav");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? TryResolveInstalledModel(string modelId)
    {
        string? modelDir = Environment.GetEnvironmentVariable(ModelStore.ModelDirEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(modelDir))
        {
            return null;
        }

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        ModelCatalogEntry? entry = catalog.FindById(modelId);
        if (entry is null)
        {
            return null;
        }

        var store = new ModelStore(modelDir);
        return store.GetInstallInfo(entry).IsInstalled ? store.GetModelPath(entry) : null;
    }

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "SubFloat.slnx")))
            {
                return dir;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate SubFloat.slnx walking up from {AppContext.BaseDirectory}.");
    }

    private static (double Wer, int Edits, int RefWords, int HypWords) ComputeFillerStrippedWer(string reference, string hypothesis)
    {
        string[] r = Tokenize(reference);
        string[] h = Tokenize(hypothesis);
        int[] prev = new int[h.Length + 1];
        int[] curr = new int[h.Length + 1];
        for (int j = 0; j <= h.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= r.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= h.Length; j++)
            {
                int cost = string.Equals(r[i - 1], h[j - 1], StringComparison.Ordinal) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        int edits = prev[h.Length];
        return (r.Length > 0 ? (double)edits / r.Length : 0.0, edits, r.Length, h.Length);
    }

    private static string[] Tokenize(string text)
    {
        List<string> tokens = [];
        var sb = new StringBuilder(32);

        void Flush()
        {
            if (sb.Length == 0)
            {
                return;
            }

            int s = 0;
            int e = sb.Length;
            while (s < e && sb[s] == '\'')
            {
                s++;
            }

            while (e > s && sb[e - 1] == '\'')
            {
                e--;
            }

            if (e > s)
            {
                string w = sb.ToString(s, e - s);
                if (!Fillers.Contains(w))
                {
                    tokens.Add(w);
                }
            }

            sb.Clear();
        }

        foreach (char raw in text)
        {
            char ch = raw is '\u2019' or '\u2018' ? '\'' : char.ToLowerInvariant(raw);
            if (char.IsLetterOrDigit(ch) || ch == '\'')
            {
                sb.Append(ch);
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return [.. tokens];
    }
}
