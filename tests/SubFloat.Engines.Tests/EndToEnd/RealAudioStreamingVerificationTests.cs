using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SubFloat.Core.Asr;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Fixtures;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Tests.Translation.Remote;
using SubFloat.Engines.Transcription;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.EndToEnd;

/// <summary>
/// Cross-platform (Linux + Windows) real-model verification of the real FLEURS 3-clip human speech WER,
/// WavTapAudioSource dump fidelity, and continuous 4-minute music-bed streaming through the real
/// AudioResampler + SherpaOnnxStreamingRecognizer + CaptionPipeline + CaptionPresenter path.
/// </summary>
[Trait("Category", "ModelBase")]
[Collection(WhisperModelCollection.Name)]
public sealed class RealAudioStreamingVerificationTests(WhisperModelFixture models, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Real_fleurs_three_clips_clean_and_music_bed_meet_wer_and_wav_tap_checks()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = modelDir });
        await recognizer.LoadAsync(cts.Token);

        (float[] rawSpeech16k, string referenceTranscript, TimeSpan rawDuration, string[] clipIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.Fleurs, interClipGapMs: 200);

        ContinuousMusicBedStream cleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream musicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        using var tempDir = new TempDirectory("subfloat-fleurs-verify-");
        string cleanDumpPath = tempDir.Combine("fleurs-clean-tap.wav");
        string musicDumpPath = tempDir.Combine("fleurs-music-tap.wav");

        (double cleanWer, string cleanHyp, TimeSpan cleanTapDuration, float cleanTapPeak) =
            await RunFleursPassAsync(cleanStream, recognizer, cleanDumpPath, cts.Token);
        (double musicWer, string musicHyp, TimeSpan musicTapDuration, float musicTapPeak) =
            await RunFleursPassAsync(musicStream, recognizer, musicDumpPath, cts.Token);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS clean: raw={rawDuration.TotalSeconds:F2}s, WER={cleanWer * 100:F2}%, tap={cleanTapDuration.TotalSeconds:F2}s, peak={cleanTapPeak:F4} | {cleanHyp}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS -16dB music: WER={musicWer * 100:F2}%, tap={musicTapDuration.TotalSeconds:F2}s, peak={musicTapPeak:F4} | {musicHyp}"));

        Assert.True(cleanWer < 0.25, $"Real FLEURS clean WER {cleanWer:P2} exceeded 25%. Hypothesis: {cleanHyp}");
        Assert.True(musicWer < 0.35, $"Real FLEURS -16 dB music-bed WER {musicWer:P2} exceeded 35%. Hypothesis: {musicHyp}");
        Assert.InRange(Math.Abs((cleanTapDuration - cleanStream.TotalDuration).TotalSeconds), 0, 0.25);
        Assert.InRange(Math.Abs((musicTapDuration - musicStream.TotalDuration).TotalSeconds), 0, 0.25);
        Assert.True(cleanTapPeak < 0.999f, $"Clean WAV tap clipped: peak={cleanTapPeak:F4}");
        Assert.True(musicTapPeak < 0.999f, $"Music WAV tap clipped: peak={musicTapPeak:F4}");
    }

    [Fact]
    public async Task Real_narrated_tech_and_ami_stress_suites_meet_p0d_wer_targets()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(6));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = modelDir,
            Hotwords = HotwordList.BuiltInTerms,
        });
        await recognizer.LoadAsync(cts.Token);

        (double fleursCleanWer, double fleursMusicWer, int fleursRef, int fleursCleanEdits, int fleursMusicEdits) =
            await MeasureSuiteWerAsync(RealSpeechSuites.Fleurs, recognizer, stripFillers: false, cts.Token);
        (double techCleanWer, double techMusicWer, int techRef, int techCleanEdits, int techMusicEdits) =
            await MeasureSuiteWerAsync(RealSpeechSuites.NarratedTech, recognizer, stripFillers: false, cts.Token);
        (double amiCleanWer, double amiMusicWer, _, _, _) =
            await MeasureSuiteWerAsync(RealSpeechSuites.AmiConversational, recognizer, stripFillers: true, cts.Token);

        double combinedCleanWer = (double)(fleursCleanEdits + techCleanEdits) / (fleursRef + techRef);
        double combinedMusicWer = (double)(fleursMusicEdits + techMusicEdits) / (fleursRef + techRef);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"P0-D Linux WER: FLEURS={fleursCleanWer * 100:F2}%/{fleursMusicWer * 100:F2}%, NarratedTech={techCleanWer * 100:F2}%/{techMusicWer * 100:F2}%, Combined={combinedCleanWer * 100:F2}%/{combinedMusicWer * 100:F2}%, AMI={amiCleanWer * 100:F2}%/{amiMusicWer * 100:F2}%"));

        Assert.True(fleursCleanWer <= 0.12, $"FLEURS clean WER {fleursCleanWer:P2} > 12%.");
        Assert.True(fleursMusicWer <= 0.18, $"FLEURS music WER {fleursMusicWer:P2} > 18%.");
        Assert.True(techCleanWer <= 0.12, $"NarratedTech clean WER {techCleanWer:P2} > 12%.");
        Assert.True(techMusicWer <= 0.18, $"NarratedTech music WER {techMusicWer:P2} > 18%.");
        Assert.True(combinedCleanWer <= 0.12, $"Combined FLEURS+NarratedTech clean WER {combinedCleanWer:P2} > 12%.");
        Assert.True(combinedMusicWer <= 0.18, $"Combined FLEURS+NarratedTech music WER {combinedMusicWer:P2} > 18%.");
        Assert.True(amiCleanWer <= 0.20, $"AMI conversational clean WER {amiCleanWer:P2} > 20%.");
        Assert.True(amiMusicWer <= 0.24, $"AMI conversational music WER {amiMusicWer:P2} > 24%.");
    }

    [Fact]
    public async Task Pipelined_streaming_remote_mock_meets_p0d_lag_and_in_place_refinement_targets()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = modelDir,
            Hotwords = HotwordList.BuiltInTerms,
        });
        await recognizer.LoadAsync(cts.Token);

        // Warm up the streaming ONNX graph once so cold-start JIT/paging does not skew the first live caption.
        using (IStreamingRecognizerSession warmupSession = recognizer.CreateSession())
        {
            warmupSession.Accept(new float[AudioFormat.CaptionSampleRate / 2]);
            warmupSession.Flush();
        }

        // Build a ~52 s real-human speech stream of 6 DISTINCT clips (zero duplicates) over a -16 dB continuous music bed.
        // Live chunks stream fast (120 ms TTFT, 400 ms completion) while sentence refinements take 1100 ms so
        // refinement + next-segment live prefix deterministically overlap across slots (peakConcurrent >= 2) while
        // other sentence pauses let refinements apply in place on CaptionOverlayViewModel (0 line jumps).
        string[] clipFiles =
        [
            "ami_menus_programme.wav",
            "fleurs_tech_telescopes.wav",
            "fleurs_tech_experimentation.wav",
            "fleurs_tech_scaffolding.wav",
            "fleurs_tech_internet.wav",
        ];
        int[] interClipGapsMs = [1_550, 1_150, 1_550, 1_150];
        RealSpeechFixtureManifest manifest = RealSpeechFixtureAudio.LoadManifest();
        var byFile = manifest.Fixtures.ToDictionary(static f => f.File, StringComparer.Ordinal);
        var clips = new float[clipFiles.Length][];
        var texts = new string[clipFiles.Length];
        var ids = new string[clipFiles.Length];
        int totalSamples = 0;
        for (int i = 0; i < clipFiles.Length; i++)
        {
            RealSpeechFixtureEntry entry = byFile[clipFiles[i]];
            clips[i] = RealSpeechFixtureAudio.ReadSamples(entry.File, out _, out _);
            texts[i] = entry.Text;
            ids[i] = entry.Id;
            if (i > 0)
            {
                totalSamples += interClipGapsMs[i - 1] * AudioFormat.CaptionSampleRate / 1_000;
            }

            totalSamples += clips[i].Length;
        }

        var combined16k = new float[totalSamples];
        int writePos = 0;
        for (int i = 0; i < clips.Length; i++)
        {
            if (i > 0)
            {
                writePos += interClipGapsMs[i - 1] * AudioFormat.CaptionSampleRate / 1_000;
            }

            clips[i].CopyTo(combined16k.AsSpan(writePos));
            writePos += clips[i].Length;
        }

        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            combined16k,
            string.Join(' ', texts),
            ids,
            musicBedRelativeDb: -16.0,
            introDuration: TimeSpan.FromSeconds(2.0),
            trailingDuration: TimeSpan.FromSeconds(1.5));
        float[] resampled16k = stream.RenderDownsampled16kMono();
        float[] padded16k = new float[resampled16k.Length + (AudioFormat.CaptionSampleRate * 3 / 2)];
        resampled16k.CopyTo(padded16k, 0);

        using var tempDir = new TempDirectory("subfloat-remote-sse-");
        string wavPath = tempDir.Combine("music-bed.wav");
        await using (FileStream fs = File.Create(wavPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, padded16k);
        }

        const int ttftMs = 80;
        const int liveTailDelayMs = 320;       // 400 ms live chunk completion (fast TTFT + comfortable headroom under 1500 ms).
        const int refinementTailDelayMs = 1_020; // 1100 ms sentence-level refinement (overlaps with next segment's live prefix).
        string[] vocab = ["hệ", "thống", "âm", "thanh", "phụ", "đề", "trực", "tiếp", "tốc", "độ", "cao", "chính", "xác", "ổn", "định", "ngữ", "cảnh", "câu", "chữ", "từ", "vựng", "kỹ", "thuật", "máy", "tính", "dữ", "liệu", "xử", "lý", "luồng", "nhanh", "gọn", "rõ", "ràng", "tiếng", "việt", "tự", "nhiên"];
        int activeRequests = 0;
        int maxConcurrentRequests = 0;

        await using var sseServer = new LoopbackTestServer(async (req, netStream, ct) =>
        {
            int active = Interlocked.Increment(ref activeRequests);
            int currentMax = Volatile.Read(ref maxConcurrentRequests);
            while (active > currentMax)
            {
                int prev = Interlocked.CompareExchange(ref maxConcurrentRequests, active, currentMax);
                if (prev == currentMax)
                {
                    break;
                }

                currentMax = prev;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(req.Body);
                string userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
                int open = userMsg.IndexOf("<src>", StringComparison.Ordinal);
                int close = open >= 0 ? userMsg.IndexOf("</src>", open + 5, StringComparison.Ordinal) : -1;
                string transcript = open >= 0 ? (close >= 0 ? userMsg[(open + 5)..close] : userMsg[(open + 5)..]) : userMsg;
                string trimmed = transcript.Trim();
                bool isRefinement = req.Target.Contains("/refine/", StringComparison.Ordinal);
                string[] words = Tokenize(trimmed);
                string norm = string.Join(' ', words);

                // Match draft & refinement width identically (5-cell suffix "nháp." vs "mượt.") so in-place refinement never changes line count.
                int targetWords = Math.Clamp((words.Length / 2) + 4, 6, 12);
                var sb = new StringBuilder(targetWords * 6);
                int hash = Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(norm));
                for (int i = 0; i < targetWords - 1; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(' ');
                    }

                    sb.Append(vocab[(hash + (i * 7)) % vocab.Length]);
                }

                sb.Append(' ');
                sb.Append(isRefinement ? "mượt." : "nháp.");

                string vi = sb.ToString();
                int split = Math.Max(1, vi.Length / 2);

                await Task.Delay(ttftMs, ct).ConfigureAwait(false);
                byte[] headers = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                await netStream.WriteAsync(headers, ct).ConfigureAwait(false);
                string chunk1 = $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(vi[..split])}}}}}]}}\n\n";
                await netStream.WriteAsync(Encoding.UTF8.GetBytes(chunk1), ct).ConfigureAwait(false);
                await netStream.FlushAsync(ct).ConfigureAwait(false);

                await Task.Delay(isRefinement ? refinementTailDelayMs : liveTailDelayMs, ct).ConfigureAwait(false);
                string chunk2 = $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(vi[split..])}}}}}]}}\n\n"
                    + "data: [DONE]\n\n";
                await netStream.WriteAsync(Encoding.UTF8.GetBytes(chunk2), ct).ConfigureAwait(false);
                await netStream.FlushAsync(ct).ConfigureAwait(false);
                return null;
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        });

        using var liveTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: $"http://127.0.0.1:{sseServer.Port}/draft/v1", model: "MiniMax-M3.1-Flash", maxRetries: 0, maxConcurrency: 3));
        using var refinementTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: $"http://127.0.0.1:{sseServer.Port}/refine/v1", model: "MiniMax-M3.1-Flash", maxRetries: 0, maxConcurrency: 3));
        var timestampingTranslator = new TimestampingStreamingTranslator(liveTranslator, refinementTranslator);

        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Dual,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Remote,
        };
        await using var source = new FileAudioSource(wavPath, TimeProvider.System, speed: 1.0);
        await using var pipeline = new CaptionPipeline(recognizer, TimeProvider.System, options, remoteTranslator: timestampingTranslator);

        var gate = new Lock();
        long startStamp = 0;
        var frames = new List<(long TimestampTicks, TimeSpan Elapsed, CaptionPresentationSnapshot Snapshot)>(512);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.StateChanged += state =>
        {
            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                ended.TrySetResult();
            }
        };
        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long stamp = Stopwatch.GetTimestamp();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp, stamp);
            lock (gate)
            {
                frames.Add((stamp, elapsed, snapshot));
            }
        };

        startStamp = Stopwatch.GetTimestamp();
        await pipeline.StartAsync(source, title: "remote-sse-verify").WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(2), cts.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(2_500), cts.Token);
        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        await pipeline.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstOverlayTextAt = null;
        var firstSourceBySeg = new Dictionary<long, TimeSpan>();
        var firstCommitBySeg = new Dictionary<long, TimeSpan>();
        var firstTrBySeg = new Dictionary<long, TimeSpan>();
        var committedSegments = new HashSet<long>();
        var translatedSegments = new HashSet<long>();
        int maxSegmentsBehind = 0;
        var draftLineBySeg = new Dictionary<long, (long LineId, int Slot)>();
        var refinedSegs = new HashSet<long>();
        int overlayRefined = 0;
        int refineJumps = 0;
        var normalizedTrByFrame = new string[frames.Count];

        for (int fIdx = 0; fIdx < frames.Count; fIdx++)
        {
            (long _, TimeSpan elapsed, CaptionPresentationSnapshot snapshot) = frames[fIdx];
            string rawTr = JoinNonFallbackLinesSpace(snapshot.TranslationLines);
            normalizedTrByFrame[fIdx] = NormalizeMatchText(rawTr);

            foreach (CaptionLine line in snapshot.SourceLines)
            {
                if (line.IsEmpty || line.SegmentId <= 0 || elapsed < stream.IntroDuration)
                {
                    continue;
                }

                firstOverlayTextAt ??= elapsed;
                firstSourceBySeg.TryAdd(line.SegmentId, elapsed);
                if (!line.CommittedSpan.IsEmpty)
                {
                    committedSegments.Add(line.SegmentId);
                    firstCommitBySeg.TryAdd(line.SegmentId, elapsed);
                }
            }

            for (int slot = 0; slot < snapshot.TranslationLines.Length; slot++)
            {
                CaptionLine line = snapshot.TranslationLines[slot];
                if (line.IsEmpty || line.IsSourceFallback || line.SegmentId <= 0)
                {
                    continue;
                }

                firstTrBySeg.TryAdd(line.SegmentId, elapsed);
                translatedSegments.Add(line.SegmentId);

                if (line.LineId > 0)
                {
                    bool isDraft = line.Text.EndsWith("nháp.", StringComparison.Ordinal) || line.Text.EndsWith("nháp", StringComparison.Ordinal);
                    bool isRefined = line.Text.EndsWith("mượt.", StringComparison.Ordinal) || line.Text.EndsWith("mượt", StringComparison.Ordinal);
                    if (isDraft && !refinedSegs.Contains(line.SegmentId))
                    {
                        draftLineBySeg[line.SegmentId] = (line.LineId, slot);
                    }
                    else if (isRefined && refinedSegs.Add(line.SegmentId))
                    {
                        overlayRefined++;
                        bool preservedExisting = draftLineBySeg.TryGetValue(line.SegmentId, out (long LineId, int Slot) draft)
                            && draft.LineId == line.LineId
                            && draft.Slot == slot;
                        if (!preservedExisting)
                        {
                            refineJumps++;
                        }
                    }
                }
            }

            if (elapsed >= stream.IntroDuration && elapsed <= speechEnd)
            {
                int behind = committedSegments.Count(id => !translatedSegments.Contains(id));
                if (behind > maxSegmentsBehind)
                {
                    maxSegmentsBehind = behind;
                }
            }
        }

        // Honest zero-bias metric 1: ChunkDispatchToOverlayTr (exact TranslationScheduler dispatch -> overlay render).
        IReadOnlyList<TimestampingStreamingTranslator.CallRecord> allCalls = timestampingTranslator.SnapshotCalls();
        var liveCalls = allCalls.Where(static c => !c.IsRefinement && !c.Cancelled && c.Status == TranslationStatus.Success && !string.IsNullOrWhiteSpace(c.TranslatedText)).ToList();
        var chunkDispatchLags = new List<double>(liveCalls.Count);
        var chunkWindows = new List<(long DispatchedStamp, long RenderedStamp, string NormSource)>(liveCalls.Count);
        int unrenderedChunks = 0;

        foreach (TimestampingStreamingTranslator.CallRecord call in liveCalls)
        {
            string normSrc = NormalizeMatchText(call.SourceText);
            long? renderedStamp = FindChunkRenderStamp(frames, normalizedTrByFrame, call);
            if (renderedStamp.HasValue)
            {
                double lagMs = Math.Max(0, Stopwatch.GetElapsedTime(call.DispatchedStamp, renderedStamp.Value).TotalMilliseconds);
                chunkDispatchLags.Add(lagMs);
                chunkWindows.Add((call.DispatchedStamp, renderedStamp.Value, normSrc));
            }
            else if (call.IsPartial && liveCalls.Any(other => other.CallId > call.CallId && other.DispatchedStamp <= call.CompletedStamp))
            {
                // Superseded partial whose newer sibling already took over the overlay.
                chunkWindows.Add((call.DispatchedStamp, call.CompletedStamp, normSrc));
            }
            else
            {
                unrenderedChunks++;
                TimeSpan dispElapsed = Stopwatch.GetElapsedTime(startStamp, call.DispatchedStamp);
                chunkDispatchLags.Add(Math.Max(0, (speechEnd - dispElapsed).TotalMilliseconds));
                chunkWindows.Add((call.DispatchedStamp, long.MaxValue, normSrc));
            }
        }

        int maxChunksInFlightUnrendered = 0;
        foreach ((long stamp, TimeSpan elapsed, _) in frames)
        {
            if (elapsed < stream.IntroDuration || elapsed > speechEnd)
            {
                continue;
            }

            int behind = CountUnrenderedCommittedChunksAt(chunkWindows, stamp);
            if (behind > maxChunksInFlightUnrendered)
            {
                maxChunksInFlightUnrendered = behind;
            }
        }

        foreach ((long dispatchedStamp, _, _) in chunkWindows)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp, dispatchedStamp);
            if (elapsed < stream.IntroDuration || elapsed > speechEnd)
            {
                continue;
            }

            int behind = CountUnrenderedCommittedChunksAt(chunkWindows, dispatchedStamp);
            if (behind > maxChunksInFlightUnrendered)
            {
                maxChunksInFlightUnrendered = behind;
            }
        }

        int maxBehind = Math.Max(maxSegmentsBehind, maxChunksInFlightUnrendered);

        // Honest zero-bias metric 2: FirstCommitToOverlayTr (first committed English word on overlay -> first Vietnamese render for that segment).
        var firstCommitLags = new List<double>(firstCommitBySeg.Count);
        int untranslatedSegments = 0;
        foreach ((long segId, TimeSpan commitAt) in firstCommitBySeg.OrderBy(static kv => kv.Key))
        {
            if (firstTrBySeg.TryGetValue(segId, out TimeSpan trAt))
            {
                double segLagMs = Math.Max(0, (trAt - commitAt).TotalMilliseconds);
                firstCommitLags.Add(segLagMs);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  seg {segId}: firstCommit={commitAt.TotalMilliseconds:F0}ms -> firstTr={trAt.TotalMilliseconds:F0}ms (lag={segLagMs:F0}ms)"));
            }
            else if (commitAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                untranslatedSegments++;
                firstCommitLags.Add(Math.Max(0, (speechEnd - commitAt).TotalMilliseconds));
            }
        }

        Assert.NotNull(firstOverlayTextAt);
        double firstTextMs = (firstOverlayTextAt!.Value - stream.IntroDuration).TotalMilliseconds;

        chunkDispatchLags.Sort();
        double dispatchMin = chunkDispatchLags[0];
        double dispatchP50 = chunkDispatchLags[(int)Math.Ceiling(chunkDispatchLags.Count * 0.50) - 1];
        double dispatchP95 = chunkDispatchLags[Math.Min(chunkDispatchLags.Count - 1, (int)Math.Ceiling(chunkDispatchLags.Count * 0.95) - 1)];
        double dispatchMax = chunkDispatchLags[^1];

        firstCommitLags.Sort();
        double firstCommitP50 = firstCommitLags[(int)Math.Ceiling(firstCommitLags.Count * 0.50) - 1];
        double firstCommitP95 = firstCommitLags[Math.Min(firstCommitLags.Count - 1, (int)Math.Ceiling(firstCommitLags.Count * 0.95) - 1)];
        int peakConcurrent = Volatile.Read(ref maxConcurrentRequests);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Linux pipelined SSE remote: firstText={firstTextMs:F0}ms, segs={firstTrBySeg.Count} (untr={untranslatedSegments}), chunkDispatchToTr(n={chunkDispatchLags.Count},unrendered={unrenderedChunks}) min/p50/p95/max={dispatchMin:F0}/{dispatchP50:F0}/{dispatchP95:F0}/{dispatchMax:F0}ms, firstCommitToTr(n={firstCommitLags.Count}) p50/p95={firstCommitP50:F0}/{firstCommitP95:F0}ms, maxBehind={maxBehind} (seg={maxSegmentsBehind},chunk={maxChunksInFlightUnrendered}), peakConcurrent={peakConcurrent}, completedRefinements={metrics.CompletedRefinements}, overlayRefined={overlayRefined}, refineJumps={refineJumps}"));

        Assert.InRange(firstTextMs, 0, 1_000);
        Assert.True(firstTrBySeg.Count >= 4, $"Expected >= 4 translated segments, got {firstTrBySeg.Count}.");
        Assert.Equal(0, untranslatedSegments);
        Assert.Equal(0, unrenderedChunks);
        Assert.True(chunkDispatchLags.Count >= 8, $"Expected >= 8 dispatched live chunks, got {chunkDispatchLags.Count}.");
        Assert.True(dispatchP95 <= 1_500, $"chunkDispatchToTr p95 {dispatchP95:F0} ms > 1500 ms.");
        Assert.True(firstCommitP95 <= 1_500, $"firstCommitToTr p95 {firstCommitP95:F0} ms > 1500 ms.");
        Assert.True(maxBehind <= 1, $"maxBehind={maxBehind} > 1 (seg={maxSegmentsBehind}, chunk={maxChunksInFlightUnrendered}).");
        Assert.True(peakConcurrent >= 2, $"Expected multi-slot pipelining peakConcurrent >= 2, got {peakConcurrent}.");
        Assert.True(metrics.CompletedRefinements >= 1, $"Expected >= 1 completed refinement, got {metrics.CompletedRefinements}.");
        Assert.True(overlayRefined >= 1, $"Expected >= 1 in-place overlay refinement, got {overlayRefined}.");
        Assert.Equal(0, refineJumps);
    }

    private async Task<(double CleanWer, double MusicWer, int RefWords, int CleanEdits, int MusicEdits)> MeasureSuiteWerAsync(
        string suite,
        SherpaOnnxStreamingRecognizer recognizer,
        bool stripFillers,
        CancellationToken ct)
    {
        (float[] raw16k, string reference, _, string[] clipIds) = RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(suite, interClipGapMs: 200);
        ContinuousMusicBedStream cleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            raw16k, reference, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream musicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            raw16k, reference, clipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        using var tempDir = new TempDirectory($"subfloat-{suite}-verify-");
        (_, string cleanHyp, _, _) = await RunFleursPassAsync(cleanStream, recognizer, tempDir.Combine("clean.wav"), ct);
        (_, string musicHyp, _, _) = await RunFleursPassAsync(musicStream, recognizer, tempDir.Combine("music.wav"), ct);

        (double cleanWer, _, int refWords, int cleanEdits) = ComputeAlignmentWithEdits(reference, cleanHyp, stripFillers);
        (double musicWer, _, _, int musicEdits) = ComputeAlignmentWithEdits(reference, musicHyp, stripFillers);

        output.WriteLine($"[{suite}] clean ({cleanWer * 100:F2}%, edits={cleanEdits}/{refWords}): {cleanHyp}");
        output.WriteLine($"[{suite}] music ({musicWer * 100:F2}%, edits={musicEdits}/{refWords}): {musicHyp}");
        return (cleanWer, musicWer, refWords, cleanEdits, musicEdits);
    }

    [Fact]
    public async Task Continuous_music_bed_real_streaming_updates_presenter_without_holes()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(6));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = modelDir });
        await recognizer.LoadAsync(cts.Token);

        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(60));
        float[] resampled16k = stream.RenderDownsampled16kMono();

        using var tempDir = new TempDirectory("subfloat-music-stream-");
        string wavPath = tempDir.Combine("music-bed.wav");
        await using (FileStream fs = File.Create(wavPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, resampled16k);
        }

        using var historyDir = new TempDirectory("subfloat-music-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);
        var translator = new SimulatedLocalTranslator(TimeSpan.FromMilliseconds(375));
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Dual,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Local,
        };

        await using var source = new FileAudioSource(wavPath, TimeProvider.System, speed: 1.0);
        await using var pipeline = new CaptionPipeline(recognizer, TimeProvider.System, options, localTranslator: translator, history: history);

        var gate = new Lock();
        long startStamp = 0;
        var frames = new List<(TimeSpan Elapsed, CaptionPresentationSnapshot Snapshot)>(512);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.StateChanged += state =>
        {
            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                ended.TrySetResult();
            }
        };

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp);
            lock (gate)
            {
                frames.Add((elapsed, snapshot));
            }
        };

        startStamp = Stopwatch.GetTimestamp();
        await pipeline.StartAsync(source, title: "music-bed-verify").WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(2), cts.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(1_000), cts.Token);
        await pipeline.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstTextAt = null;
        int preOnsetUpdates = 0;
        string lastSource = string.Empty;
        string lastTranslation = string.Empty;
        var sourceUpdates = new List<(TimeSpan At, string Text)>(256);
        var translationUpdateTimes = new List<TimeSpan>(64);
        var firstSourceBySegment = new Dictionary<long, TimeSpan>();
        var firstTranslationBySegment = new Dictionary<long, TimeSpan>();
        var renderedSourceLines = new Dictionary<long, string>();

        foreach ((TimeSpan elapsed, CaptionPresentationSnapshot snapshot) in frames)
        {
            string src = JoinLines(snapshot.SourceLines);
            string tr = JoinNonFallbackLines(snapshot.TranslationLines);

            foreach (CaptionLine line in snapshot.SourceLines)
            {
                if (!line.IsEmpty && line.LineId > 0)
                {
                    renderedSourceLines[line.LineId] = line.Text;
                }

                if (!line.IsEmpty && line.SegmentId > 0 && elapsed >= stream.IntroDuration)
                {
                    firstSourceBySegment.TryAdd(line.SegmentId, elapsed);
                }
            }

            foreach (CaptionLine line in snapshot.TranslationLines)
            {
                if (!line.IsEmpty && !line.IsSourceFallback && line.SegmentId > 0)
                {
                    firstTranslationBySegment.TryAdd(line.SegmentId, elapsed);
                }
            }

            if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
            {
                lastSource = src;
                if (elapsed < stream.IntroDuration)
                {
                    preOnsetUpdates++;
                }
                else
                {
                    firstTextAt ??= elapsed;
                    sourceUpdates.Add((elapsed, src));
                }
            }

            if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTranslation, StringComparison.Ordinal))
            {
                lastTranslation = tr;
                translationUpdateTimes.Add(elapsed);
            }
        }

        Assert.NotNull(firstTextAt);
        Assert.Equal(0, preOnsetUpdates);
        double firstTextAfterSpeechMs = (firstTextAt!.Value - stream.IntroDuration).TotalMilliseconds;

        double maxGapMs = 0;
        int holesOver3s = 0;
        var prevUpdate = sourceUpdates[0];
        foreach (var item in sourceUpdates.Skip(1))
        {
            if (item.At > speechEnd)
            {
                break;
            }

            double gapMs = (item.At - prevUpdate.At).TotalMilliseconds;
            if (gapMs > maxGapMs)
            {
                maxGapMs = gapMs;
            }

            if (gapMs > 3_000)
            {
                holesOver3s++;
            }

            prevUpdate = item;
        }

        double tailGapMs = Math.Max(0, (speechEnd - prevUpdate.At).TotalMilliseconds);
        if (tailGapMs > maxGapMs)
        {
            maxGapMs = tailGapMs;
        }

        if (tailGapMs > 3_000)
        {
            holesOver3s++;
        }

        var sourceToTrLags = new List<double>();
        int untranslatedSegments = 0;
        foreach ((long segId, TimeSpan appearedAt) in firstSourceBySegment)
        {
            if (firstTranslationBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                sourceToTrLags.Add(Math.Max(0, (translatedAt - appearedAt).TotalMilliseconds));
            }
            else if (appearedAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                untranslatedSegments++;
                sourceToTrLags.Add(Math.Max(0, (speechEnd - appearedAt).TotalMilliseconds));
            }
        }

        sourceToTrLags.Sort();
        double lagP50 = sourceToTrLags.Count > 0 ? sourceToTrLags[(int)Math.Ceiling(sourceToTrLags.Count * 0.50) - 1] : 0;
        double lagP95 = sourceToTrLags.Count > 0 ? sourceToTrLags[Math.Min(sourceToTrLags.Count - 1, (int)Math.Ceiling(sourceToTrLags.Count * 0.95) - 1)] : 0;
        double lagMax = sourceToTrLags.Count > 0 ? sourceToTrLags[^1] : 0;

        List<TimeSpan> postOnsetTrTimes = translationUpdateTimes.Where(t => t >= stream.IntroDuration).ToList();
        double maxTrGapMs = double.PositiveInfinity;
        if (postOnsetTrTimes.Count >= 2 && postOnsetTrTimes[0] <= speechEnd)
        {
            maxTrGapMs = 0;
            TimeSpan prevTr = postOnsetTrTimes[0];
            for (int i = 1; i < postOnsetTrTimes.Count; i++)
            {
                TimeSpan ts = postOnsetTrTimes[i];
                if (ts > speechEnd)
                {
                    break;
                }

                double gapMs = (ts - prevTr).TotalMilliseconds;
                if (gapMs > maxTrGapMs)
                {
                    maxTrGapMs = gapMs;
                }

                prevTr = ts;
            }

            double trTailGap = Math.Max(0, (speechEnd - prevTr).TotalMilliseconds);
            if (trTailGap > maxTrGapMs)
            {
                maxTrGapMs = trTailGap;
            }
        }

        string overlayText = string.Join(' ', renderedSourceLines.OrderBy(static kv => kv.Key).Select(static kv => kv.Value));
        (double overlayWer, double overlayWordRecall, int refWords, int matchedWords) = ComputeAlignment(stream.Transcript, overlayText);

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        SpeechSpan[] finalSpans = finals
            .Where(static f => !string.IsNullOrWhiteSpace(f.SourceText) && f.EndOffset > f.StartOffset)
            .Select(static f => new SpeechSpan(f.StartOffset, f.EndOffset))
            .ToArray();
        SpeechCoverageResult coverage = SpeechCoverage.Measure(stream.SpeechSpans, finalSpans, TimeSpan.FromMilliseconds(500));

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"60s music-bed: firstText={firstTextAfterSpeechMs:F0}ms (preOnset={preOnsetUpdates}), maxGap={maxGapMs:F0}ms, maxTrGap={maxTrGapMs:F0}ms, srcToTr(n={sourceToTrLags.Count},untr={untranslatedSegments}) p50/p95/max={lagP50:F0}/{lagP95:F0}/{lagMax:F0}ms, overlayRecall={overlayWordRecall * 100:F2}% ({matchedWords}/{refWords}), overlayWer={overlayWer * 100:F2}%, holes>3s={holesOver3s}, srcUpdates={sourceUpdates.Count}, trUpdates={translationUpdateTimes.Count}, finals={finals.Count}, coverage={coverage.Ratio * 100:F2}%"));

        Assert.True(firstTextAfterSpeechMs <= 1_000, $"First text {firstTextAfterSpeechMs:F0} ms > 1000 ms.");
        Assert.True(maxGapMs <= 1_500, $"Max source update gap {maxGapMs:F0} ms > 1500 ms.");
        Assert.True(maxTrGapMs <= 3_000, $"Max translation update gap {maxTrGapMs:F0} ms > 3000 ms.");
        Assert.Equal(0, holesOver3s);
        Assert.True(coverage.Ratio >= 0.95, $"Coverage {coverage.Ratio:P2} < 95%.");
        Assert.True(overlayWordRecall >= 0.90, $"Overlay word recall {overlayWordRecall:P2} < 90%.");
        Assert.True(overlayWer <= 0.25, $"Overlay WER {overlayWer:P2} > 25%.");
        Assert.Equal(0, untranslatedSegments);
        Assert.True(sourceToTrLags.Count >= 6, $"Expected >= 6 translated segments, got {sourceToTrLags.Count}.");
        Assert.True(lagP95 <= 2_500, $"Source-to-translation lag p95 {lagP95:F0} ms > 2500 ms (max={lagMax:F0} ms).");
        Assert.True(translationUpdateTimes.Count >= 10, $"Expected continuous translations, got only {translationUpdateTimes.Count}.");
    }

    private static async Task<(double Wer, string Hypothesis, TimeSpan TapDuration, float TapPeak)> RunFleursPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        string wavTapPath,
        CancellationToken cancellationToken)
    {
        float[] mono16k = stream.RenderDownsampled16kMono();
        using var tempDir = new TempDirectory("subfloat-fleurs-src-");
        string srcPath = tempDir.Combine("input.wav");
        await using (FileStream fs = File.Create(srcPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, mono16k);
        }

        using var historyDir = new TempDirectory("subfloat-fleurs-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);

        await using var fileSource = new FileAudioSource(srcPath, TimeProvider.System, speed: 4.0);
        await using var tapSource = new WavTapAudioSource(fileSource, wavTapPath);
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            new CaptionPipelineOptions { Mode = CaptionMode.Source, SourceLanguage = "en", TargetLanguage = "vi" },
            history: history);

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StateChanged += state =>
        {
            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                ended.TrySetResult();
            }
        };

        await pipeline.StartAsync(tapSource, "fleurs");
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await tapSource.DisposeAsync();

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        string hypothesis = string.Join(' ', finals.Select(static f => f.SourceText));
        double wer = SpeechFixtureLoader.ComputeWordErrorRate(stream.Transcript, hypothesis);

        Assert.True(File.Exists(tapSource.ActualOutputPath), "WavTapAudioSource did not create output WAV.");
        await using FileStream tapFs = File.OpenRead(tapSource.ActualOutputPath);
        var reader = new WavReader(tapFs);
        Assert.Equal(AudioFormat.Caption, reader.Format);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        var samples = new float[checked((int)reader.FrameCount)];
        int read = reader.ReadFrames(samples);
        Assert.Equal(samples.Length, read);

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return (wer, hypothesis, TimeSpan.FromSeconds((double)samples.Length / AudioFormat.CaptionSampleRate), peak);
    }

    private static string JoinLines(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(" | ", lines.Where(static l => !l.IsEmpty).Select(static l => l.Text));
    }

    private static string JoinNonFallbackLines(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(" | ", lines.Where(static l => !l.IsEmpty && !l.IsSourceFallback).Select(static l => l.Text));
    }

    private static (double Wer, double WordRecall, int RefWords, int MatchedWords) ComputeAlignment(string referenceText, string hypothesisText)
    {
        (double wer, double recall, int refWords, _, int matchedWords) = ComputeAlignmentDetailed(referenceText, hypothesisText, stripFillers: false);
        return (wer, recall, refWords, matchedWords);
    }

    private static (double Wer, double WordRecall, int RefWords, int Edits) ComputeAlignmentWithEdits(
        string referenceText, string hypothesisText, bool stripFillers)
    {
        (double wer, double recall, int refWords, int edits, _) = ComputeAlignmentDetailed(referenceText, hypothesisText, stripFillers);
        return (wer, recall, refWords, edits);
    }

    private static (double Wer, double WordRecall, int RefWords, int Edits, int MatchedWords) ComputeAlignmentDetailed(
        string referenceText, string hypothesisText, bool stripFillers)
    {
        string[] reference = Tokenize(referenceText, stripFillers);
        string[] hypothesis = Tokenize(hypothesisText, stripFillers);
        if (reference.Length == 0)
        {
            return (hypothesis.Length == 0 ? 0.0 : 1.0, 1.0, 0, hypothesis.Length, 0);
        }

        int n = reference.Length;
        int m = hypothesis.Length;
        int[] prevCost = new int[m + 1];
        int[] currCost = new int[m + 1];
        int[] prevMatches = new int[m + 1];
        int[] currMatches = new int[m + 1];

        for (int j = 0; j <= m; j++)
        {
            prevCost[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            currCost[0] = i;
            currMatches[0] = 0;
            for (int j = 1; j <= m; j++)
            {
                bool eq = string.Equals(reference[i - 1], hypothesis[j - 1], StringComparison.Ordinal);
                int subCost = prevCost[j - 1] + (eq ? 0 : 1);
                int subMatches = prevMatches[j - 1] + (eq ? 1 : 0);
                int delCost = prevCost[j] + 1;
                int delMatches = prevMatches[j];
                int insCost = currCost[j - 1] + 1;
                int insMatches = currMatches[j - 1];

                int bestCost = subCost;
                int bestMatches = subMatches;
                if (delCost < bestCost || (delCost == bestCost && delMatches > bestMatches))
                {
                    bestCost = delCost;
                    bestMatches = delMatches;
                }

                if (insCost < bestCost || (insCost == bestCost && insMatches > bestMatches))
                {
                    bestCost = insCost;
                    bestMatches = insMatches;
                }

                currCost[j] = bestCost;
                currMatches[j] = bestMatches;
            }

            (prevCost, currCost) = (currCost, prevCost);
            (prevMatches, currMatches) = (currMatches, prevMatches);
        }

        return ((double)prevCost[m] / n, (double)prevMatches[m] / n, n, prevCost[m], prevMatches[m]);
    }

    private static readonly HashSet<string> DisfluencyFillers = new(StringComparer.Ordinal)
    {
        "uh", "um", "umm", "uhm", "mm", "hmm", "mhm", "ah", "er", "erm", "eh",
    };

    private static string[] Tokenize(string text, bool stripFillers = false)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            char mapped = c is '\u2018' or '\u2019' ? '\'' : c;
            sb.Append(char.IsLetterOrDigit(mapped) || mapped == '\'' ? char.ToLowerInvariant(mapped) : ' ');
        }

        string[] tokens = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!stripFillers)
        {
            return tokens;
        }

        return tokens.Where(static t => !DisfluencyFillers.Contains(t)).ToArray();
    }

    private static int CountUnrenderedCommittedChunksAt(
        List<(long DispatchedStamp, long RenderedStamp, string NormSource)> chunkWindows,
        long stamp)
    {
        // Count live dispatched chunks not yet rendered on the overlay at `stamp`, collapsing cumulative prefix
        // refinements of the exact same utterance (where a later call's source text starts with the earlier call's
        // source text, superseding it) while still counting every distinct unrendered chunk or segment.
        var active = new List<string>(4);
        for (int i = 0; i < chunkWindows.Count; i++)
        {
            (long disp, long rend, string src) = chunkWindows[i];
            if (disp <= stamp && rend > stamp)
            {
                active.Add(src);
            }
        }

        if (active.Count <= 1)
        {
            return active.Count;
        }

        int distinct = 0;
        for (int i = 0; i < active.Count; i++)
        {
            string curr = active[i];
            bool supersededByLater = false;
            for (int j = i + 1; j < active.Count; j++)
            {
                if (active[j].StartsWith(curr, StringComparison.OrdinalIgnoreCase))
                {
                    supersededByLater = true;
                    break;
                }
            }

            if (!supersededByLater)
            {
                distinct++;
            }
        }

        return distinct;
    }

    private static string JoinNonFallbackLinesSpace(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(' ', lines.Where(static l => !l.IsEmpty && !l.IsSourceFallback).Select(static l => l.Text));
    }

    private static string NormalizeMatchText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool OverlayContainsTranslation(string normalizedOverlayTr, string? candidateText)
    {
        if (string.IsNullOrWhiteSpace(normalizedOverlayTr) || string.IsNullOrWhiteSpace(candidateText))
        {
            return false;
        }

        string norm = NormalizeMatchText(candidateText);
        if (norm.Length == 0)
        {
            return false;
        }

        if (normalizedOverlayTr.Contains(norm, StringComparison.Ordinal))
        {
            return true;
        }

        if (norm.Length > 24)
        {
            return normalizedOverlayTr.Contains(norm[..24], StringComparison.Ordinal)
                || normalizedOverlayTr.Contains(norm[^24..], StringComparison.Ordinal);
        }

        return false;
    }

    private static long? FindChunkRenderStamp(
        List<(long TimestampTicks, TimeSpan Elapsed, CaptionPresentationSnapshot Snapshot)> frames,
        string[] normalizedTrByFrame,
        TimestampingStreamingTranslator.CallRecord call)
    {
        long firstDelta = Volatile.Read(ref call.FirstDeltaStamp);
        long completed = Volatile.Read(ref call.CompletedStamp);
        string? preview = call.FirstValidPreviewText;
        long earliestStamp = firstDelta > 0 && !string.IsNullOrWhiteSpace(preview) ? firstDelta : completed;

        string? lastTrBeforeCompleted = null;
        for (int i = 0; i < frames.Count; i++)
        {
            long frameStamp = frames[i].TimestampTicks;
            if (frameStamp < completed)
            {
                lastTrBeforeCompleted = normalizedTrByFrame[i];
            }

            if (frameStamp < earliestStamp)
            {
                continue;
            }

            if (firstDelta > 0 && !string.IsNullOrWhiteSpace(preview) && OverlayContainsTranslation(normalizedTrByFrame[i], preview))
            {
                return frameStamp;
            }

            if (frameStamp >= completed && OverlayContainsTranslation(normalizedTrByFrame[i], call.TranslatedText))
            {
                return frameStamp;
            }
        }

        if (lastTrBeforeCompleted is not null && OverlayContainsTranslation(lastTrBeforeCompleted, call.TranslatedText))
        {
            return completed;
        }

        return null;
    }

    private sealed class TimestampingStreamingTranslator(ITranslator liveInner, ITranslator refinementInner) : IStreamingTranslator
    {
        private readonly Lock _gate = new();
        private readonly List<CallRecord> _calls = [];
        private long _nextCallId;

        public TranslatorCapabilities Capabilities => liveInner.Capabilities;

        public bool SupportsStreaming => liveInner is IStreamingTranslator { SupportsStreaming: true };

        public IReadOnlyList<CallRecord> SnapshotCalls()
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            CallRecord record = RecordDispatch(request);
            ITranslator target = request.IsRefinement ? refinementInner : liveInner;
            try
            {
                TranslationResult result = await target.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
                record.Status = result.Status;
                record.TranslatedText = result.Text;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                return result;
            }
            catch (OperationCanceledException)
            {
                record.Cancelled = true;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                throw;
            }
        }

        public async ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request,
            Action<TranslationStreamChunk>? onDelta,
            CancellationToken cancellationToken = default)
        {
            CallRecord record = RecordDispatch(request);
            ITranslator target = request.IsRefinement ? refinementInner : liveInner;
            Action<TranslationStreamChunk>? wrappedDelta = onDelta is null
                ? null
                : chunk =>
                {
                    if (!chunk.IsCompleted && !chunk.IsRetraction
                        && Volatile.Read(ref record.FirstDeltaStamp) == 0
                        && OutputSanitizer.Default.TrySanitizeStreamingPreview(
                            chunk.AccumulatedText,
                            request.SourceText,
                            request.SourceLanguage,
                            request.TargetLanguage,
                            out string cleaned))
                    {
                        record.FirstValidPreviewText = cleaned;
                        Volatile.Write(ref record.FirstDeltaStamp, Stopwatch.GetTimestamp());
                    }

                    onDelta(chunk);
                };

            try
            {
                TranslationResult result = target is IStreamingTranslator { SupportsStreaming: true } streaming
                    ? await streaming.TranslateStreamingAsync(request, wrappedDelta, cancellationToken).ConfigureAwait(false)
                    : await target.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
                record.Status = result.Status;
                record.TranslatedText = result.Text;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                return result;
            }
            catch (OperationCanceledException)
            {
                record.Cancelled = true;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                throw;
            }
        }

        private CallRecord RecordDispatch(TranslationRequest request)
        {
            var record = new CallRecord
            {
                CallId = Interlocked.Increment(ref _nextCallId),
                DispatchedStamp = Stopwatch.GetTimestamp(),
                IsPartial = request.IsPartial,
                IsRefinement = request.IsRefinement,
                SourceText = request.SourceText,
            };
            lock (_gate)
            {
                _calls.Add(record);
            }

            return record;
        }

        internal sealed class CallRecord
        {
            public long CallId { get; init; }
            public long DispatchedStamp { get; init; }
            public bool IsPartial { get; init; }
            public bool IsRefinement { get; init; }
            public string SourceText { get; init; } = string.Empty;
            public long FirstDeltaStamp;
            public string? FirstValidPreviewText;
            public long CompletedStamp;
            public TranslationStatus Status;
            public string? TranslatedText;
            public bool Cancelled;
        }
    }

    private sealed class SimulatedLocalTranslator(TimeSpan delay) : ITranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return TranslationResult.Succeeded($"Bản dịch: {request.SourceText}");
        }
    }
}
