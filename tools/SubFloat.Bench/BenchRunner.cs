using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Compute;
using SubFloat.Engines.Transcription;
using SubFloat.Engines.Translation.Local;

namespace SubFloat.Bench;

internal static class BenchRunner
{
    private static readonly TimeSpan DrainQuietWindow = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DrainPollStep = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan DrainMaxWait = TimeSpan.FromSeconds(30);

    // Final spans include VAD pre-roll and end silence; this absorbs the remaining boundary differences.
    private static readonly TimeSpan CoverageTolerance = TimeSpan.FromMilliseconds(200);

    public static async Task<BenchReport> RunAsync(BenchCliOptions options, CancellationToken cancellationToken)
    {
        BenchEnvironment env = HardwareAndMemoryProbe.CaptureEnvironment();
        string tempRoot = Path.Combine(Path.GetTempPath(), "subfloat-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            IReadOnlyList<BenchFixtureSpec> fixtures = FixtureDiscovery.LoadFixtures(options, tempRoot);
            (string asrModelId, string asrModelPath) = await FixtureDiscovery.ResolveAsrModelAsync(options, cancellationToken)
                .ConfigureAwait(false);
            (OpusMtTranslatorOptions? translatorOptions, string translatorId) = FixtureDiscovery.ResolveLocalTranslator(options);

            MemorySnapshot baselineMem = HardwareAndMemoryProbe.CaptureMemory(forceGc: true);

            await using LoadedAsr asr = await LoadAsrAsync(asrModelId, asrModelPath, options, cancellationToken).ConfigureAwait(false);
            int asrThreads = asr.Threads;
            string asrRuntime = asr.Runtime;
            MemorySnapshot asrLoadedMem = HardwareAndMemoryProbe.CaptureMemory(forceGc: false);

            OpusMtTranslator? localTranslator = null;
            MemorySnapshot? translatorLoadedMem = null;
            try
            {
                if (translatorOptions is not null)
                {
                    localTranslator = new OpusMtTranslator(translatorOptions);
                    string preloadSource = ResolvePreloadSourceLanguage(fixtures, options.TargetLanguage);
                    if (!string.Equals(preloadSource, options.TargetLanguage, StringComparison.OrdinalIgnoreCase))
                    {
                        await localTranslator.LoadAsync(preloadSource, options.TargetLanguage, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    translatorLoadedMem = HardwareAndMemoryProbe.CaptureMemory(forceGc: false);
                }

                BenchMeteringTranscriber meteredTranscriber = asr.Metered;
                BenchMeteringTranslator? meteredTranslator = localTranslator is null
                    ? null
                    : new BenchMeteringTranslator(localTranslator, TimeProvider.System);

                var fixtureResults = new List<FixtureBenchResult>(fixtures.Count);
                var allFirstPartialAfterScriptMs = new List<double>();
                var allVadOnsetToFirstPartialMs = new List<double>();
                var allEndOfSpeechToFinalMs = new List<double>();
                var allVadOnsetToFinalMs = new List<double>();
                var allFinalToTranslationMs = new List<double>();
                var allVadOnsetToTranslationMs = new List<double>();
                var allTranslationCallMs = new List<double>();
                var allPerDecodeRtf = new List<double>();

                double totalAudioSeconds = 0;
                double totalWallSeconds = 0;
                double totalDecodeSeconds = 0;
                int totalDecodeCalls = 0;
                int totalFinalSegments = 0;
                int totalTranslatedSegments = 0;
                long totalDroppedAudioFrames = 0;
                long totalDroppedFinalSegments = 0;
                long totalDroppedNotices = 0;
                int totalSlowStateCount = 0;
                int totalErrorCount = 0;
                int totalDrainTimeouts = 0;
                double maxObservedPeakRssMb = Math.Max(
                    asrLoadedMem.PeakRssMb,
                    translatorLoadedMem?.PeakRssMb ?? 0);
                double? minCoverage = null;
                double? longestGap = null;
                int referenceWords = 0;
                int wordErrors = 0;

                using CpuContention? contention = options.CpuLoadThreads > 0 ? CpuContention.Start(options.CpuLoadThreads) : null;
                for (int i = 0; i < fixtures.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    BenchFixtureSpec fixture = fixtures[i];
                    string historyDir = Path.Combine(tempRoot, $"hist-{i}");
                    Directory.CreateDirectory(historyDir);

                    FixtureRunAccumulator run = await RunSingleFixtureAsync(
                        fixture,
                        options,
                        meteredTranscriber,
                        meteredTranslator,
                        historyDir,
                        cancellationToken).ConfigureAwait(false);

                    fixtureResults.Add(run.Result);
                    totalAudioSeconds += run.Result.AudioSeconds;
                    totalWallSeconds += run.Result.WallSeconds;
                    totalDecodeSeconds += run.Result.TotalDecodeSeconds;
                    totalDecodeCalls += run.Result.DecodeCalls;
                    totalFinalSegments += run.Result.FinalSegments;
                    totalTranslatedSegments += run.Result.TranslatedSegments;
                    totalDroppedAudioFrames += run.Result.DroppedAudioFrames;
                    totalDroppedFinalSegments += run.Result.DroppedFinalSegments;
                    totalDroppedNotices += run.Result.DroppedNotices;
                    totalSlowStateCount += run.Result.SlowStateCount;
                    totalErrorCount += run.Result.ErrorCount;
                    if (run.Result.DrainTimedOut)
                    {
                        totalDrainTimeouts++;
                    }

                    maxObservedPeakRssMb = Math.Max(maxObservedPeakRssMb, run.Result.PeakRssMb);
                    if (run.Result.SpeechCoverage is { } coverage)
                    {
                        minCoverage = Math.Min(minCoverage ?? 1.0, coverage);
                        longestGap = Math.Max(longestGap ?? 0, run.Result.LongestCoverageGapSeconds ?? 0);
                    }

                    if (run.Result.ReferenceWords is { } fixtureWords && run.Result.WordErrors is { } fixtureErrors)
                    {
                        referenceWords += fixtureWords;
                        wordErrors += fixtureErrors;
                    }

                    if (run.Result.FirstPartialAfterScriptOnsetMs is { } fpScript)
                    {
                        allFirstPartialAfterScriptMs.Add(fpScript);
                    }

                    allVadOnsetToFirstPartialMs.AddRange(run.VadOnsetToFirstPartialMs);
                    allEndOfSpeechToFinalMs.AddRange(run.EndOfSpeechToFinalMs);
                    allVadOnsetToFinalMs.AddRange(run.VadOnsetToFinalMs);
                    allFinalToTranslationMs.AddRange(run.FinalToTranslationMs);
                    allVadOnsetToTranslationMs.AddRange(run.VadOnsetToTranslationMs);
                    allTranslationCallMs.AddRange(run.TranslationCallMs);
                    allPerDecodeRtf.AddRange(run.PerDecodeRtfs);
                }

                contention?.Dispose();
                MemorySnapshot activeEndMem = HardwareAndMemoryProbe.CaptureMemory(forceGc: false);
                maxObservedPeakRssMb = Math.Max(maxObservedPeakRssMb, activeEndMem.PeakRssMb);

                await asr.UnloadAsync(cancellationToken).ConfigureAwait(false);
                if (localTranslator is not null)
                {
                    await localTranslator.UnloadAsync(cancellationToken).ConfigureAwait(false);
                }

                MemorySnapshot postUnloadMem = HardwareAndMemoryProbe.CaptureMemory(forceGc: true);

                double streamingRtf = totalAudioSeconds > 0
                    ? Math.Round(totalDecodeSeconds / totalAudioSeconds, 4, MidpointRounding.AwayFromZero)
                    : 0;

                var config = new BenchConfiguration(
                    AsrModelId: asrModelId,
                    TranslatorId: translatorId,
                    AsrThreads: asrThreads,
                    TranslatorThreads: localTranslator is null ? null : options.TranslatorThreads,
                    PlaybackSpeed: options.Speed,
                    AutoScaleAudioContext: options.AutoScaleAudioContext,
                    MinAudioContextSize: options.MinAudioContextSize,
                    VadEndSilenceMs: options.VadEndSilenceMs,
                    TargetLanguage: options.TargetLanguage,
                    AsrRuntime: asrRuntime,
                    AsrWarmupMs: asr.Warmup is { } warmup ? Math.Round(warmup.TotalMilliseconds, 1, MidpointRounding.AwayFromZero) : null,
                    Loopback: options.Loopback,
                    CpuLoadThreads: options.CpuLoadThreads,
                    MinCoverage: options.MinCoverage,
                    MaxFirstPartialMs: options.MaxFirstPartialMs,
                    MaxRssMb: options.MaxRssMb);

                PercentileStats firstPartialAfterScript = PercentileMath.Compute(allFirstPartialAfterScriptMs, decimals: 1);
                PercentileStats firstPartialAfterVad = PercentileMath.Compute(allVadOnsetToFirstPartialMs, decimals: 1);
                double activePeakRssMb = Math.Round(maxObservedPeakRssMb, 2, MidpointRounding.AwayFromZero);

                var summary = new BenchSummary(
                    FixtureCount: fixtureResults.Count,
                    TotalAudioSeconds: Math.Round(totalAudioSeconds, 2, MidpointRounding.AwayFromZero),
                    TotalWallSeconds: Math.Round(totalWallSeconds, 2, MidpointRounding.AwayFromZero),
                    TotalDecodeSeconds: Math.Round(totalDecodeSeconds, 2, MidpointRounding.AwayFromZero),
                    StreamingRtf: streamingRtf,
                    TotalDecodeCalls: totalDecodeCalls,
                    TotalFinalSegments: totalFinalSegments,
                    TotalTranslatedSegments: totalTranslatedSegments,
                    TotalDroppedAudioFrames: totalDroppedAudioFrames,
                    TotalDroppedFinalSegments: totalDroppedFinalSegments,
                    TotalDroppedNotices: totalDroppedNotices,
                    TotalSlowStateCount: totalSlowStateCount,
                    TotalErrorCount: totalErrorCount,
                    TotalDrainTimeouts: totalDrainTimeouts,
                    FirstPartialAfterScriptOnsetMs: firstPartialAfterScript,
                    VadOnsetToFirstPartialMs: firstPartialAfterVad,
                    EndOfSpeechToFinalMs: PercentileMath.Compute(allEndOfSpeechToFinalMs, decimals: 1),
                    VadOnsetToFinalMs: PercentileMath.Compute(allVadOnsetToFinalMs, decimals: 1),
                    FinalToTranslationMs: PercentileMath.Compute(allFinalToTranslationMs, decimals: 1),
                    VadOnsetToTranslationMs: PercentileMath.Compute(allVadOnsetToTranslationMs, decimals: 1),
                    TranslationCallMs: PercentileMath.Compute(allTranslationCallMs, decimals: 1),
                    PerDecodeRtf: PercentileMath.Compute(allPerDecodeRtf, decimals: 3),
                    MinSpeechCoverage: minCoverage is { } lowest ? Math.Round(lowest, 4, MidpointRounding.AwayFromZero) : null,
                    LongestCoverageGapSeconds: longestGap is { } gap ? Math.Round(gap, 2, MidpointRounding.AwayFromZero) : null,
                    CoverageGatePassed: options.MinCoverage is { } required
                        ? minCoverage is { } measured && measured >= required
                        : null,
                    Wer: referenceWords > 0 ? Math.Round((double)wordErrors / referenceWords, 4, MidpointRounding.AwayFromZero) : null,
                    ReferenceWords: referenceWords > 0 ? referenceWords : null,
                    WordErrors: referenceWords > 0 ? wordErrors : null,
                    FirstPartialGatePassed: options.MaxFirstPartialMs is { } latencyLimit
                        ? FirstPartialWithin(firstPartialAfterScript, firstPartialAfterVad, latencyLimit)
                        : null,
                    MemoryGatePassed: options.MaxRssMb is { } rssLimit ? activePeakRssMb <= rssLimit : null);

                var memoryReport = new BenchMemoryReport(
                    BaselineRssMb: baselineMem.RssMb,
                    AsrLoadedRssMb: asrLoadedMem.RssMb,
                    TranslatorLoadedRssMb: translatorLoadedMem?.RssMb,
                    ActivePeakRssMb: activePeakRssMb,
                    ActiveEndRssMb: activeEndMem.RssMb,
                    PostUnloadRssMb: postUnloadMem.RssMb,
                    BaselineManagedHeapMb: baselineMem.ManagedHeapMb,
                    ActiveManagedHeapMb: activeEndMem.ManagedHeapMb,
                    PostUnloadManagedHeapMb: postUnloadMem.ManagedHeapMb);

                return new BenchReport(
                    SchemaVersion: 1,
                    Environment: env,
                    Configuration: config,
                    Summary: summary,
                    MemoryMb: memoryReport,
                    Fixtures: fixtureResults);
            }
            finally
            {
                if (localTranslator is not null)
                {
                    await localTranslator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The first partial is on time when the script-onset worst case and the VAD-onset p95 (those measured) are within the limit.</summary>
    internal static bool FirstPartialWithin(PercentileStats afterScript, PercentileStats afterVad, double limitMs)
    {
        if (afterScript.Max is null && afterVad.P95 is null)
        {
            return false;
        }

        bool scriptOnTime = afterScript.Max is not { } script || script <= limitMs;
        bool vadOnTime = afterVad.P95 is not { } vad || vad <= limitMs;
        return scriptOnTime && vadOnTime;
    }

    /// <summary>
    /// Loads the speech engine: the streaming recognizer for a streaming pack (one thread with 'auto', like the app),
    /// otherwise Whisper with its warm-up decode.
    /// </summary>
    private static async Task<LoadedAsr> LoadAsrAsync(
        string modelId, string modelPath, BenchCliOptions options, CancellationToken cancellationToken)
    {
        if (AsrModelAdvisor.IsStreaming(modelId))
        {
            int streamingThreads = options.AutoThreads ? SherpaOnnxStreamingOptions.DefaultThreads : options.Threads;
            var recognizer = new SherpaOnnxStreamingRecognizer(
                new SherpaOnnxStreamingOptions { ModelDirectory = modelPath, Threads = streamingThreads });
            try
            {
                await recognizer.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await recognizer.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new LoadedAsr(
                new BenchMeteringStreamingRecognizer(recognizer, recognizer, TimeProvider.System),
                streamingThreads,
                recognizer.Describe(),
                Warmup: null,
                recognizer.UnloadAsync,
                recognizer.DisposeAsync);
        }

        // 'auto' sizes threads the way the app's model loader does (translator budget reserved, CPU decoding).
        int threads = options.AutoThreads
            ? ComputeThreadBudget.ForThisMachine(translatorActive: true, asrUsesGpu: false).AsrThreads
            : options.Threads;
        var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = threads,
            AutoScaleAudioContext = options.AutoScaleAudioContext,
            MinAudioContextSize = options.MinAudioContextSize,
            LazyLoad = false,
        });
        try
        {
            await transcriber.LoadAsync(cancellationToken).ConfigureAwait(false);
            TimeSpan warmup = await transcriber.WarmupAsync(cancellationToken).ConfigureAwait(false);
            return new LoadedAsr(
                new BenchMeteringTranscriber(transcriber, TimeProvider.System),
                threads,
                transcriber.GetRuntimeDiagnostics().ToString(),
                warmup,
                transcriber.UnloadAsync,
                transcriber.DisposeAsync);
        }
        catch
        {
            await transcriber.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed record LoadedAsr(
        BenchMeteringTranscriber Metered,
        int Threads,
        string Runtime,
        TimeSpan? Warmup,
        Func<CancellationToken, Task> UnloadAsync,
        Func<ValueTask> Release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Release();
    }

    private static string ResolvePreloadSourceLanguage(IReadOnlyList<BenchFixtureSpec> fixtures, string targetLanguage)
    {
        for (int i = 0; i < fixtures.Count; i++)
        {
            string lang = fixtures[i].Language;
            if (!string.IsNullOrWhiteSpace(lang)
                && !string.Equals(lang, "auto", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(lang, targetLanguage, StringComparison.OrdinalIgnoreCase))
            {
                return lang;
            }
        }

        return string.Equals(targetLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
    }

    private static async Task<FixtureRunAccumulator> RunSingleFixtureAsync(
        BenchFixtureSpec fixture,
        BenchCliOptions options,
        BenchMeteringTranscriber transcriber,
        BenchMeteringTranslator? translator,
        string historyDir,
        CancellationToken cancellationToken)
    {
        transcriber.ResetFixture();
        translator?.ResetFixture();

        TimeProvider timeProvider = TimeProvider.System;
        var history = new HistoryStore(historyDir, timeProvider, enabled: true);

        bool useTranslation = translator is not null;
        string? sourceLang = string.Equals(fixture.Language, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : fixture.Language;

        var pipelineOptions = new CaptionPipelineOptions
        {
            Mode = useTranslation ? CaptionMode.Dual : CaptionMode.Source,
            CellsPerLine = 42,
            SourceLanguage = sourceLang,
            TargetLanguage = options.TargetLanguage,
            VadEndSilenceMs = options.VadEndSilenceMs,
            Translator = useTranslation ? TranslatorKind.Local : null,
        };

        CaptureReplaySource? replay = options.Loopback ? new CaptureReplaySource(fixture.WavPath, timeProvider) : null;
        await using IAudioSource source = replay ?? (IAudioSource)new FileAudioSource(fixture.WavPath, timeProvider, options.Speed);
        await using var pipeline = new CaptionPipeline(
            transcriber,
            timeProvider,
            pipelineOptions,
            localTranslator: translator,
            history: history);

        var sourceEndedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampleCollector = new LatencySampleCollector();

        long startStamp = 0;
        long firstPartialTicks = -1;
        long lastActivityStamp = timeProvider.GetTimestamp();
        int slowStateCount = 0;
        int errorCount = 0;

        pipeline.StateChanged += state =>
        {
            Interlocked.Exchange(ref lastActivityStamp, timeProvider.GetTimestamp());
            if (state.Status == CaptionPipelineStatus.Slow)
            {
                Interlocked.Increment(ref slowStateCount);
            }
            else if (state.Status == CaptionPipelineStatus.Error)
            {
                Interlocked.Increment(ref errorCount);
                sourceEndedTcs.TrySetResult();
            }
            else if (state.Status == CaptionPipelineStatus.SourceEnded)
            {
                sourceEndedTcs.TrySetResult();
            }
        };

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long now = timeProvider.GetTimestamp();
            Interlocked.Exchange(ref lastActivityStamp, now);

            if (Volatile.Read(ref firstPartialTicks) < 0 && HasSourceText(snapshot))
            {
                TimeSpan elapsed = timeProvider.GetElapsedTime(startStamp, now);
                Interlocked.CompareExchange(ref firstPartialTicks, elapsed.Ticks, -1);
            }

            sampleCollector.Observe(pipeline.GetMetrics().Latency);
        };

        startStamp = timeProvider.GetTimestamp();
        await pipeline.StartAsync(source, title: fixture.Id).ConfigureAwait(false);

        TimeSpan sourceEndTimeout = ComputeFixtureTimeout(fixture.DurationSeconds, options.Speed, options.FixtureTimeoutSeconds);
        try
        {
            await sourceEndedTcs.Task.WaitAsync(sourceEndTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await pipeline.StopAsync().ConfigureAwait(false);
            throw new TimeoutException(
                $"Fixture '{fixture.Id}' timed out waiting for SourceEnded after {sourceEndTimeout.TotalSeconds:F1} s.");
        }

        bool drainTimedOut = await DrainAfterSourceEndedAsync(
            pipeline,
            transcriber,
            translator,
            sampleCollector,
            timeProvider,
            () => Interlocked.Read(ref lastActivityStamp),
            cancellationToken).ConfigureAwait(false);

        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        sampleCollector.Observe(metrics.Latency);
        TimeSpan wallElapsed = timeProvider.GetElapsedTime(startStamp);
        MemorySnapshot memAfterFixture = HardwareAndMemoryProbe.CaptureMemory(forceGc: false);

        await pipeline.StopAsync().ConfigureAwait(false);
        await pipeline.WhenProviderCallsDrained().WaitAsync(cancellationToken).ConfigureAwait(false);

        var finals = new List<HistoryEntry>();
        var captionSpans = new List<SpeechSpan>();
        var endOfSpeechToFinalMs = new List<double>();
        int translatedSegments = 0;

        foreach (HistorySession session in history.ListSessions())
        {
            foreach (HistoryEntry entry in history.ReadEntries(session.Id))
            {
                finals.Add(entry);
                if (!string.IsNullOrWhiteSpace(entry.SourceText))
                {
                    captionSpans.Add(new SpeechSpan(entry.StartOffset, entry.EndOffset));
                }
                if (!string.IsNullOrWhiteSpace(entry.TranslationText))
                {
                    translatedSegments++;
                }

                TimeSpan wallAtFinal = entry.RecordedAt - session.StartedAt;
                TimeSpan expectedEndWall = double.IsPositiveInfinity(options.Speed)
                    ? TimeSpan.Zero
                    : TimeSpan.FromTicks((long)(entry.EndOffset.Ticks / options.Speed));
                double tailMs = Math.Max(0.0, (wallAtFinal - expectedEndWall).TotalMilliseconds);
                endOfSpeechToFinalMs.Add(tailMs);
            }
        }

        var hypothesis = new List<string>();
        foreach (HistoryEntry entry in finals)
        {
            hypothesis.AddRange(WordErrorRate.Words(entry.SourceText));
        }

        int? referenceWords = null;
        int? wordErrors = null;
        if (!string.IsNullOrWhiteSpace(fixture.ReferenceText))
        {
            string[] reference = WordErrorRate.Words(fixture.ReferenceText);
            referenceWords = reference.Length;
            wordErrors = WordErrorRate.Errors(reference, hypothesis);
        }

        double[] vadFirstPartial = sampleCollector.SnapshotFirstPartialMs(metrics.Latency.OnsetToFirstPartial);
        double[] vadFinal = sampleCollector.SnapshotFinalMs(metrics.Latency.OnsetToFinal);
        double[] finalToTrans = sampleCollector.SnapshotFinalToTranslationMs(metrics.Latency.FinalToTranslation);
        double[] vadToTrans = sampleCollector.SnapshotOnsetToTranslationMs(metrics.Latency.OnsetToTranslation);
        double[] perDecodeRtfs = transcriber.SnapshotPerDecodeRtfs();
        double[] transCallMs = translator?.SnapshotCallLatenciesMs() ?? [];

        double? firstPartialAfterScriptMs = null;
        long capturedFpTicks = Volatile.Read(ref firstPartialTicks);
        if (capturedFpTicks >= 0 && fixture.SpeechOnsetMs is { } onsetMs)
        {
            double onsetScaledMs = double.IsPositiveInfinity(options.Speed) ? 0.0 : onsetMs / options.Speed;
            double delta = TimeSpan.FromTicks(capturedFpTicks).TotalMilliseconds - onsetScaledMs;
            firstPartialAfterScriptMs = Math.Round(Math.Max(0.0, delta), 1, MidpointRounding.AwayFromZero);
        }

        double decodeSeconds = transcriber.TotalDecodeTime.TotalSeconds;
        double streamingRtf = fixture.DurationSeconds > 0
            ? Math.Round(decodeSeconds / fixture.DurationSeconds, 4, MidpointRounding.AwayFromZero)
            : 0;

        SpeechCoverageResult? coverage = fixture.SpeechSpans is { } spoken
            ? SpeechCoverage.Measure([.. spoken], captionSpans, CoverageTolerance)
            : null;

        var result = new FixtureBenchResult(
            Id: fixture.Id,
            Language: fixture.Language,
            AudioSeconds: Math.Round(fixture.DurationSeconds, 2, MidpointRounding.AwayFromZero),
            WallSeconds: Math.Round(wallElapsed.TotalSeconds, 2, MidpointRounding.AwayFromZero),
            ExpectedSegments: fixture.ExpectedSegments,
            FinalSegments: finals.Count,
            TranslatedSegments: translatedSegments,
            SpeechOnsetMs: fixture.SpeechOnsetMs,
            FirstPartialAfterScriptOnsetMs: firstPartialAfterScriptMs,
            VadOnsetToFirstPartialMs: PercentileMath.Compute(vadFirstPartial, decimals: 1),
            EndOfSpeechToFinalMs: PercentileMath.Compute(endOfSpeechToFinalMs, decimals: 1),
            VadOnsetToFinalMs: PercentileMath.Compute(vadFinal, decimals: 1),
            FinalToTranslationMs: PercentileMath.Compute(finalToTrans, decimals: 1),
            TranslationCallMs: PercentileMath.Compute(transCallMs, decimals: 1),
            DecodeCalls: transcriber.CallCount,
            TotalDecodeSeconds: Math.Round(decodeSeconds, 2, MidpointRounding.AwayFromZero),
            StreamingRtf: streamingRtf,
            PerDecodeRtf: PercentileMath.Compute(perDecodeRtfs, decimals: 3),
            DroppedAudioFrames: metrics.DroppedAudioFrames,
            DroppedFinalSegments: metrics.DroppedFinalSegments,
            DroppedNotices: metrics.DroppedNotices,
            SlowStateCount: Volatile.Read(ref slowStateCount),
            ErrorCount: Volatile.Read(ref errorCount),
            DrainTimedOut: drainTimedOut,
            PeakRssMb: memAfterFixture.PeakRssMb,
            SpeechCoverage: coverage is { } c ? Math.Round(c.Ratio, 4, MidpointRounding.AwayFromZero) : null,
            LongestCoverageGapSeconds: coverage is { } g ? Math.Round(g.LongestGap.TotalSeconds, 2, MidpointRounding.AwayFromZero) : null,
            LongestCoverageGapStartSeconds: coverage is { } gs ? Math.Round(gs.LongestGapStart.TotalSeconds, 2, MidpointRounding.AwayFromZero) : null,
            LongestCaptureBurstMs: replay is null ? null : Math.Round(replay.LongestBurst.TotalMilliseconds, 1, MidpointRounding.AwayFromZero),
            CaptionWords: hypothesis.Count,
            ReferenceWords: referenceWords,
            WordErrors: wordErrors,
            Wer: referenceWords is > 0 ? Math.Round((double)wordErrors!.Value / referenceWords.Value, 4, MidpointRounding.AwayFromZero) : null);

        return new FixtureRunAccumulator(
            result,
            vadFirstPartial,
            [.. endOfSpeechToFinalMs],
            vadFinal,
            finalToTrans,
            vadToTrans,
            transCallMs,
            perDecodeRtfs);
    }

    private static bool HasSourceText(CaptionPresentationSnapshot snapshot)
    {
        for (int i = 0; i < snapshot.SourceLines.Length; i++)
        {
            if (!snapshot.SourceLines[i].IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private static TimeSpan ComputeFixtureTimeout(double audioSeconds, double speed, double? explicitTimeoutSeconds)
    {
        if (explicitTimeoutSeconds is { } explicitSeconds)
        {
            return TimeSpan.FromSeconds(explicitSeconds);
        }

        double playbackSeconds = double.IsPositiveInfinity(speed)
            ? Math.Max(30.0, audioSeconds * 2.0)
            : audioSeconds / speed;
        return TimeSpan.FromSeconds(Math.Max(30.0, playbackSeconds + 30.0));
    }

    private static async Task<bool> DrainAfterSourceEndedAsync(
        CaptionPipeline pipeline,
        BenchMeteringTranscriber transcriber,
        BenchMeteringTranslator? translator,
        LatencySampleCollector collector,
        TimeProvider timeProvider,
        Func<long> getLastPipelineActivity,
        CancellationToken cancellationToken)
    {
        long drainStart = timeProvider.GetTimestamp();
        long quietStart = 0;
        long previousActivity = 0;
        long previousFinals = -1;
        long previousTranslations = -1;

        while (timeProvider.GetElapsedTime(drainStart) < DrainMaxWait)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await pipeline.WhenProviderCallsDrained().WaitAsync(cancellationToken).ConfigureAwait(false);

            LatencySnapshot latency = pipeline.GetMetrics().Latency;
            collector.Observe(latency);

            long activity = Math.Max(getLastPipelineActivity(), transcriber.LastActivityStamp);
            if (translator is not null)
            {
                activity = Math.Max(activity, translator.LastActivityStamp);
            }

            long finalsCount = latency.OnsetToFinal.TotalSampleCount;
            long transCount = latency.FinalToTranslation.TotalSampleCount;
            bool busy = transcriber.InFlight > 0 || (translator is not null && translator.InFlight > 0);

            if (busy || activity != previousActivity || finalsCount != previousFinals || transCount != previousTranslations)
            {
                previousActivity = activity;
                previousFinals = finalsCount;
                previousTranslations = transCount;
                quietStart = timeProvider.GetTimestamp();
            }
            else if (timeProvider.GetElapsedTime(quietStart) >= DrainQuietWindow)
            {
                return false;
            }

            await Task.Delay(DrainPollStep, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private sealed record FixtureRunAccumulator(
        FixtureBenchResult Result,
        double[] VadOnsetToFirstPartialMs,
        double[] EndOfSpeechToFinalMs,
        double[] VadOnsetToFinalMs,
        double[] FinalToTranslationMs,
        double[] VadOnsetToTranslationMs,
        double[] TranslationCallMs,
        double[] PerDecodeRtfs);

    /// <summary>Captures exact per-segment samples from <see cref="LatencySnapshot"/> as they arrive.</summary>
    private sealed class LatencySampleCollector
    {
        private readonly Lock _gate = new();
        private readonly List<double> _firstPartial = [];
        private readonly List<double> _final = [];
        private readonly List<double> _finalToTranslation = [];
        private readonly List<double> _onsetToTranslation = [];

        private long _seenFirstPartial;
        private long _seenFinal;
        private long _seenFinalToTranslation;
        private long _seenOnsetToTranslation;

        public void Observe(LatencySnapshot snapshot)
        {
            lock (_gate)
            {
                CaptureStage(snapshot.OnsetToFirstPartial, ref _seenFirstPartial, _firstPartial);
                CaptureStage(snapshot.OnsetToFinal, ref _seenFinal, _final);
                CaptureStage(snapshot.FinalToTranslation, ref _seenFinalToTranslation, _finalToTranslation);
                CaptureStage(snapshot.OnsetToTranslation, ref _seenOnsetToTranslation, _onsetToTranslation);
            }
        }

        public double[] SnapshotFirstPartialMs(LatencyStageSnapshot finalSnapshot) =>
            FinalizeStage(_firstPartial, finalSnapshot);

        public double[] SnapshotFinalMs(LatencyStageSnapshot finalSnapshot) =>
            FinalizeStage(_final, finalSnapshot);

        public double[] SnapshotFinalToTranslationMs(LatencyStageSnapshot finalSnapshot) =>
            FinalizeStage(_finalToTranslation, finalSnapshot);

        public double[] SnapshotOnsetToTranslationMs(LatencyStageSnapshot finalSnapshot) =>
            FinalizeStage(_onsetToTranslation, finalSnapshot);

        private static void CaptureStage(LatencyStageSnapshot stage, ref long seenCount, List<double> target)
        {
            if (stage.TotalSampleCount > seenCount && stage.Last is { } last)
            {
                target.Add(last.TotalMilliseconds);
                seenCount = stage.TotalSampleCount;
            }
        }

        private double[] FinalizeStage(List<double> captured, LatencyStageSnapshot stage)
        {
            lock (_gate)
            {
                if (captured.Count == stage.SampleCount)
                {
                    return [.. captured];
                }

                // Exact reconstruction when n <= 3 if two notices coalesced before observation.
                if (stage.SampleCount == 1 && stage.Min is { } single)
                {
                    return [single.TotalMilliseconds];
                }

                if (stage.SampleCount == 2 && stage.Min is { } min2 && stage.Max is { } max2)
                {
                    return [min2.TotalMilliseconds, max2.TotalMilliseconds];
                }

                if (stage.SampleCount == 3 && stage.Min is { } min3 && stage.P50 is { } mid3 && stage.Max is { } max3)
                {
                    return [min3.TotalMilliseconds, mid3.TotalMilliseconds, max3.TotalMilliseconds];
                }

                return [.. captured];
            }
        }
    }
}
