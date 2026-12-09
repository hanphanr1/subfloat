using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Tests.EndToEnd;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

/// <summary>Lifecycle, error recovery and hot-path behaviour of the streaming recognizer over a fake native API.</summary>
public sealed class SherpaOnnxStreamingRecognizerTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly TempDirectory pack = CreatePack();

    public void Dispose() => pack.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Construction_loads_nothing_and_load_is_idempotent()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);

        Assert.False(recognizer.IsLoaded);
        Assert.Equal(0, native.CreatedRecognizers);

        await recognizer.LoadAsync(Ct).WaitAsync(Bound, Ct);
        await recognizer.LoadAsync(Ct).WaitAsync(Bound, Ct);

        Assert.True(recognizer.IsLoaded);
        Assert.Equal(1, native.CreatedRecognizers);
        Assert.Equal(1, native.LastThreads);
        Assert.EndsWith("tokens.txt", native.LastFiles!.Tokens, StringComparison.Ordinal);
        Assert.Contains("encoder-epoch-99", native.LastFiles.Encoder, StringComparison.Ordinal);
        Assert.Equal("en", recognizer.Language);
    }

    [Fact]
    public async Task Unload_frees_the_model_and_a_later_load_brings_it_back()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);

        await recognizer.UnloadAsync(Ct);
        Assert.False(recognizer.IsLoaded);
        Assert.Equal(0, native.LiveRecognizers);
        await recognizer.UnloadAsync(Ct);

        await recognizer.LoadAsync(Ct);
        Assert.True(recognizer.IsLoaded);
        Assert.Equal(2, native.CreatedRecognizers);
        Assert.Equal(1, native.DestroyedRecognizers);
        Assert.Equal(0, native.Violations);
    }

    [Fact]
    public async Task Sessions_need_a_loaded_model()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);

        var error = Assert.Throws<StreamingRecognizerException>(recognizer.CreateSession);
        Assert.Equal(StreamingRecognizerErrorKind.ModelNotLoaded, error.ErrorKind);
    }

    [Fact]
    public async Task Release_waits_for_the_last_open_session()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        IStreamingRecognizerSession session = recognizer.CreateSession();

        await recognizer.UnloadAsync(Ct);

        // The model stays while the session can still decode, but no new session opens on it.
        Assert.False(recognizer.IsLoaded);
        Assert.Equal(1, native.LiveRecognizers);
        Assert.True(session.Accept(new float[FakeSherpaOnnxNative.ChunkSamples]));
        Assert.Throws<StreamingRecognizerException>(recognizer.CreateSession);

        session.Dispose();
        session.Dispose();
        Assert.Equal(0, native.LiveRecognizers);
        Assert.Equal(0, native.LiveStreams);
        Assert.Equal(0, native.Violations);
    }

    [Fact]
    public async Task Loading_again_before_the_last_session_closes_keeps_the_model()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        IStreamingRecognizerSession session = recognizer.CreateSession();
        await recognizer.UnloadAsync(Ct);

        await recognizer.LoadAsync(Ct);
        session.Dispose();

        Assert.True(recognizer.IsLoaded);
        Assert.Equal(1, native.CreatedRecognizers);
        Assert.Equal(0, native.DestroyedRecognizers);
        using IStreamingRecognizerSession next = recognizer.CreateSession();
        Assert.Equal(0, native.Violations);
    }

    [Fact]
    public async Task Dispose_frees_everything_once_and_rejects_later_use()
    {
        var native = new FakeSherpaOnnxNative();
        var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        IStreamingRecognizerSession session = recognizer.CreateSession();

        await recognizer.DisposeAsync().AsTask().WaitAsync(Bound, Ct);
        Assert.Equal(1, native.LiveRecognizers);
        session.Dispose();
        await recognizer.DisposeAsync();

        Assert.Equal(1, native.DestroyedRecognizers);
        Assert.Equal(0, native.LiveRecognizers);
        Assert.Equal(0, native.Violations);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => recognizer.LoadAsync(Ct));
        Assert.Throws<ObjectDisposedException>(recognizer.CreateSession);
    }

    [Fact]
    public async Task Missing_or_ambiguous_files_are_typed_failures_and_the_recognizer_recovers()
    {
        var native = new FakeSherpaOnnxNative();
        File.Delete(pack.Combine("tokens.txt"));
        await using var recognizer = Create(native);

        var missing = await Assert.ThrowsAsync<StreamingRecognizerException>(() => recognizer.LoadAsync(Ct));
        Assert.Equal(StreamingRecognizerErrorKind.ModelNotFound, missing.ErrorKind);
        Assert.Equal(0, native.CreatedRecognizers);

        File.WriteAllText(pack.Combine("tokens.txt"), "<blk> 0\n");
        File.WriteAllText(pack.Combine("encoder-other.onnx"), "x");
        var ambiguous = await Assert.ThrowsAsync<StreamingRecognizerException>(() => recognizer.LoadAsync(Ct));
        Assert.Equal(StreamingRecognizerErrorKind.ModelLoadFailed, ambiguous.ErrorKind);

        File.Delete(pack.Combine("encoder-other.onnx"));
        await recognizer.LoadAsync(Ct);
        Assert.True(recognizer.IsLoaded);

        await using var absent = new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = pack.Combine("absent") }, native);
        var noDirectory = await Assert.ThrowsAsync<StreamingRecognizerException>(() => absent.LoadAsync(Ct));
        Assert.Equal(StreamingRecognizerErrorKind.ModelNotFound, noDirectory.ErrorKind);
    }

    [Fact]
    public async Task Native_failures_are_typed_and_leave_nothing_loaded()
    {
        var native = new FakeSherpaOnnxNative { RejectModel = true };
        await using var recognizer = Create(native);

        var rejected = await Assert.ThrowsAsync<StreamingRecognizerException>(() => recognizer.LoadAsync(Ct));
        Assert.Equal(StreamingRecognizerErrorKind.ModelLoadFailed, rejected.ErrorKind);

        native.RejectModel = false;
        native.CreateFailure = new DllNotFoundException("sherpa-onnx-c-api");
        var noLibrary = await Assert.ThrowsAsync<StreamingRecognizerException>(() => recognizer.LoadAsync(Ct));
        Assert.Equal(StreamingRecognizerErrorKind.NativeLibraryUnavailable, noLibrary.ErrorKind);
        Assert.IsType<DllNotFoundException>(noLibrary.InnerException);
        Assert.False(recognizer.IsLoaded);

        native.CreateFailure = null;
        await recognizer.LoadAsync(Ct);
        Assert.True(recognizer.IsLoaded);
    }

    [Fact]
    public async Task Cancelling_during_the_native_load_frees_the_model_when_it_returns()
    {
        using var release = new ManualResetEventSlim();
        var native = new FakeSherpaOnnxNative { CreateGate = release };
        await using var recognizer = Create(native);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task load = recognizer.LoadAsync(cts.Token);
        Assert.True(await native.CreateEntered.WaitAsync(Bound, Ct));
        cts.Cancel();
        release.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(Bound, Ct));
        Assert.False(recognizer.IsLoaded);
        Assert.Equal(1, native.DestroyedRecognizers);
        Assert.Equal(0, native.LiveRecognizers);
    }

    [Fact]
    public async Task Disposing_during_a_load_waits_for_it_and_frees_its_model()
    {
        using var release = new ManualResetEventSlim();
        var native = new FakeSherpaOnnxNative { CreateGate = release };
        var recognizer = Create(native);

        Task load = recognizer.LoadAsync(Ct);
        Assert.True(await native.CreateEntered.WaitAsync(Bound, Ct));
        Task dispose = recognizer.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        release.Set();

        await dispose.WaitAsync(Bound, Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => load.WaitAsync(Bound, Ct));
        Assert.Equal(0, native.LiveRecognizers);
        Assert.Equal(0, native.Violations);
    }

    [Fact]
    public async Task Accept_decodes_whole_chunks_and_text_is_read_only_after_a_decode()
    {
        var native = new FakeSherpaOnnxNative("HELLO", "THERE");
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        using IStreamingRecognizerSession session = recognizer.CreateSession();

        Assert.False(session.Accept(new float[FakeSherpaOnnxNative.ChunkSamples - 1]));
        Assert.Equal(string.Empty, session.ReadText());
        Assert.Equal(0, native.TextReads);

        Assert.True(session.Accept(new float[1]));
        Assert.Equal("HELLO", session.ReadText());
        Assert.Equal("HELLO", session.ReadText());
        Assert.Equal(1, native.TextReads);

        // 0.66 s of padding completes two more 320 ms chunks.
        session.Flush();
        Assert.Equal(SherpaOnnxStreamingRecognizer.TailPaddingSamples, native.LastAccepted);
        Assert.Equal("HELLO THERE HELLO", session.ReadText());

        session.Reset();
        Assert.Equal(string.Empty, session.ReadText());
        Assert.True(session.Accept(new float[FakeSherpaOnnxNative.ChunkSamples]));
        Assert.Equal("HELLO", session.ReadText());
    }

    [Fact]
    public async Task Accept_does_not_allocate()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        using IStreamingRecognizerSession session = recognizer.CreateSession();
        float[] chunk = new float[320];
        for (int i = 0; i < 64; i++)
        {
            session.Accept(chunk);
            session.Flush();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            session.Accept(chunk);
        }

        session.Flush();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task A_closed_session_rejects_use()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);
        IStreamingRecognizerSession session = recognizer.CreateSession();
        session.Dispose();

        Assert.Throws<ObjectDisposedException>(() => session.Accept(new float[1]));
        Assert.Throws<ObjectDisposedException>(session.ReadText);
        Assert.Throws<ObjectDisposedException>(session.Reset);
        Assert.Equal(0, recognizer.OpenSessions);
    }

    [Fact]
    public async Task Transcribe_decodes_a_snapshot_through_its_own_session()
    {
        var native = new FakeSherpaOnnxNative("I", "THINK", "SO", "TOO");
        await using var recognizer = Create(native);
        await recognizer.LoadAsync(Ct);

        TranscriptionResult result = await recognizer.TranscribeAsync(
            new float[FakeSherpaOnnxNative.ChunkSamples * 2], new TranscriptionOptions("en"), Ct).WaitAsync(Bound, Ct);

        // Two audio chunks and two padding chunks, formatted as a sentence.
        Assert.Equal("I think so too.", result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal(TimeSpan.FromMilliseconds(640), result.Duration);
        Assert.Equal(0, recognizer.OpenSessions);
        Assert.Equal(0, native.LiveStreams);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => recognizer.TranscribeAsync(new float[16_000], new TranscriptionOptions("en"), cancelled.Token));
        Assert.Equal(0, recognizer.OpenSessions);
    }

    [Fact]
    public async Task Concurrent_session_close_and_release_free_each_model_exactly_once()
    {
        var native = new FakeSherpaOnnxNative();
        var random = new Random(4242);
        for (int round = 0; round < 200; round++)
        {
            var recognizer = Create(native);
            await recognizer.LoadAsync(Ct);
            var sessions = new IStreamingRecognizerSession[1 + random.Next(3)];
            for (int i = 0; i < sessions.Length; i++)
            {
                sessions[i] = recognizer.CreateSession();
            }

            Task[] closing = [.. sessions.Select(session => Task.Run(session.Dispose, Ct))];
            Task release = round % 2 == 0 ? recognizer.UnloadAsync(Ct) : recognizer.DisposeAsync().AsTask();
            await Task.WhenAll([.. closing, release]).WaitAsync(Bound, Ct);
            await recognizer.DisposeAsync();
        }

        Assert.Equal(200, native.CreatedRecognizers);
        Assert.Equal(200, native.DestroyedRecognizers);
        Assert.Equal(0, native.LiveStreams);
        Assert.Equal(0, native.Violations);
    }

    [Fact]
    public void Model_paths_reach_the_native_config_as_utf8()
    {
        string root = Path.Combine(Path.GetTempPath(), "tiếng-việt-Nguyễn", "模型");
        var files = new SherpaOnnxModelFiles(
            Path.Combine(root, "encoder.onnx"), Path.Combine(root, "decoder.onnx"), Path.Combine(root, "joiner.onnx"), Path.Combine(root, "tokens.txt"));

        using var config = new SherpaOnnxNative.RecognizerConfig(files, threads: 1);

        Assert.Equal(files.Encoder, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.EncoderOffset));
        Assert.Equal(files.Decoder, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.DecoderOffset));
        Assert.Equal(files.Joiner, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.JoinerOffset));
        Assert.Equal(files.Tokens, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.TokensOffset));
        int[] offsets =
        [
            SherpaOnnxNative.RecognizerConfig.EncoderOffset, SherpaOnnxNative.RecognizerConfig.DecoderOffset,
            SherpaOnnxNative.RecognizerConfig.JoinerOffset, SherpaOnnxNative.RecognizerConfig.TokensOffset,
        ];
        Assert.Equal(offsets.Length, offsets.Distinct().Count());
        Assert.All(offsets, static offset => Assert.Equal(0, offset % IntPtr.Size));
    }

    [Fact]
    public void Beam_hotwords_and_bpe_vocab_reach_the_native_config_as_utf8()
    {
        string root = Path.Combine(Path.GetTempPath(), "tiếng-việt-Nguyễn", "模型");
        var files = new SherpaOnnxModelFiles(
            Path.Combine(root, "encoder.onnx"), Path.Combine(root, "decoder.onnx"), Path.Combine(root, "joiner.onnx"), Path.Combine(root, "tokens.txt"));
        string vocabPath = Path.Combine(root, "bpe.vocab");
        string hotwordsBuf = "KUBERNETES\nDOCKER\nGITHUB";
        var decoding = new SherpaOnnxDecodingConfig(
            UseBeamSearch: true,
            MaxActivePaths: 4,
            HotwordsScore: 2.5f,
            BpeVocabPath: vocabPath,
            HotwordsBuffer: hotwordsBuf);

        using var config = new SherpaOnnxNative.RecognizerConfig(files, threads: 1, decoding);

        Assert.Equal("modified_beam_search", config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.DecodingMethodOffset));
        Assert.Equal("bpe", config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.ModelingUnitOffset));
        Assert.Equal(vocabPath, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.BpeVocabOffset));
        Assert.Equal(hotwordsBuf, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.HotwordsBufOffset));
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(hotwordsBuf), config.ReadInt32(SherpaOnnxNative.RecognizerConfig.HotwordsBufSizeOffset));
    }

    [Fact]
    public async Task Missing_bpe_vocab_degrades_gracefully_to_greedy_without_stopping_captions()
    {
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions
            {
                ModelDirectory = pack.Path,
                DecodingMethod = SherpaDecodingMethod.Beam,
                Hotwords = ["DOCKER", "KUBERNETES"],
            },
            native);

        await recognizer.LoadAsync(Ct).WaitAsync(Bound, Ct);

        Assert.True(recognizer.IsLoaded);
        Assert.True(recognizer.UsedVocabFallback);
        Assert.NotNull(native.LastDecoding);
        Assert.False(native.LastDecoding.UseBeamSearch);
        Assert.Contains("decoding=greedy", recognizer.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Present_bpe_vocab_enables_modified_beam_search_with_hotwords()
    {
        string vocabPath = pack.Combine("bpe.vocab");
        File.WriteAllText(vocabPath, "<unk>\t0.0\n\u2581DOCKER\t-1.5\n");
        var native = new FakeSherpaOnnxNative();
        await using var recognizer = new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions
            {
                ModelDirectory = pack.Path,
                DecodingMethod = SherpaDecodingMethod.Beam,
                MaxActivePaths = 4,
                HotwordsScore = 2.5f,
                Hotwords = ["DOCKER", "KUBERNETES"],
            },
            native);

        await recognizer.LoadAsync(Ct).WaitAsync(Bound, Ct);

        Assert.True(recognizer.IsLoaded);
        Assert.False(recognizer.UsedVocabFallback);
        Assert.NotNull(native.LastDecoding);
        Assert.True(native.LastDecoding.UseBeamSearch);
        Assert.Equal(4, native.LastDecoding.MaxActivePaths);
        Assert.Equal(2.5f, native.LastDecoding.HotwordsScore);
        Assert.Equal(Path.GetFullPath(vocabPath), native.LastDecoding.BpeVocabPath);
        Assert.Equal("DOCKER\nKUBERNETES", native.LastDecoding.HotwordsBuffer);
        Assert.Contains("decoding=beam(4) hotwords=2", recognizer.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Default_beam_options_keep_four_paths_and_calibrated_hotwords_score()
    {
        string vocabPath = pack.Combine("bpe.vocab");
        File.WriteAllText(vocabPath, "<unk>\t0.0\n\u2581PYTORCH\t-1.5\n");
        var native = new FakeSherpaOnnxNative();
        var options = new SherpaOnnxStreamingOptions
        {
            ModelDirectory = pack.Path,
            Hotwords = SubFloat.Core.Asr.HotwordList.BuiltInTerms,
        };

        Assert.Equal(4, SherpaOnnxStreamingOptions.DefaultMaxActivePaths);
        Assert.Equal(SubFloat.Core.Asr.HotwordList.DefaultHotwordsScore, SherpaOnnxStreamingOptions.DefaultHotwordsScore);
        Assert.Equal(1.5f, options.HotwordsScore);

        await using var recognizer = new SherpaOnnxStreamingRecognizer(options, native);
        await recognizer.LoadAsync(Ct).WaitAsync(Bound, Ct);

        Assert.NotNull(native.LastDecoding);
        Assert.True(native.LastDecoding.UseBeamSearch);
        Assert.Equal(4, native.LastDecoding.MaxActivePaths);
        Assert.Equal(1.5f, native.LastDecoding.HotwordsScore);
        Assert.Contains("decoding=beam(4) hotwords=55", recognizer.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Native_path_helper_protects_windows_narrow_open_and_allows_ascii_or_short_paths()
    {
        const string nonAscii = @"Z:\Profiles\Nguyễn\AppData\Local\SubFloat\bpe.vocab";
        const string ascii = @"Z:\Profiles\runner\AppData\Local\SubFloat\bpe.vocab";
        const string shortAscii = @"Z:\Profiles\NGUYEN~1\AppData\Local\SubFloat\bpe.vocab";

        // Non-Windows: UTF-8 path works directly.
        Assert.Equal(nonAscii, SherpaOnnxNativePath.ResolveAsciiSafePath(nonAscii, isWindows: false, _ => null, _ => false));

        // Windows pure-ASCII: passes through without consulting GetShortPathNameW.
        bool shortPathCalled = false;
        string? resolvedAscii = SherpaOnnxNativePath.ResolveAsciiSafePath(
            ascii,
            isWindows: true,
            _ =>
            {
                shortPathCalled = true;
                return null;
            },
            _ => false);
        Assert.Equal(ascii, resolvedAscii);
        Assert.False(shortPathCalled);

        // Windows non-ASCII with an existing ASCII 8.3 short path: returns the short path.
        Assert.Equal(
            shortAscii,
            SherpaOnnxNativePath.ResolveAsciiSafePath(nonAscii, isWindows: true, _ => shortAscii, p => p == shortAscii));

        // Windows non-ASCII when 8.3 short names are disabled (returns original non-ASCII path), null, or missing on disk: returns null.
        Assert.Null(SherpaOnnxNativePath.ResolveAsciiSafePath(nonAscii, isWindows: true, _ => nonAscii, _ => true));
        Assert.Null(SherpaOnnxNativePath.ResolveAsciiSafePath(nonAscii, isWindows: true, _ => null, _ => true));
        Assert.Null(SherpaOnnxNativePath.ResolveAsciiSafePath(nonAscii, isWindows: true, _ => shortAscii, _ => false));
    }

    [Fact]
    public void Non_ascii_bpe_vocab_without_ascii_short_path_degrades_beam_to_greedy_cleanly()
    {
        string vocabPath = pack.Combine("bpe.vocab");
        File.WriteAllText(vocabPath, "<unk>\t0.0\n\u2581DOCKER\t-1.5\n");
        var options = new SherpaOnnxStreamingOptions
        {
            ModelDirectory = pack.Path,
            DecodingMethod = SherpaDecodingMethod.Beam,
            MaxActivePaths = 4,
            HotwordsScore = 2.5f,
            Hotwords = ["DOCKER"],
        };

        // No ASCII-safe path available on Windows -> degrades cleanly to greedy with UsedVocabFallback = true.
        (SherpaOnnxDecodingConfig fallbackConfig, bool usedFallback) = SherpaOnnxStreamingRecognizer.ResolveDecoding(
            options,
            resolveNativePath: static _ => null);
        Assert.True(usedFallback);
        Assert.False(fallbackConfig.UseBeamSearch);
        Assert.Null(fallbackConfig.BpeVocabPath);

        // ASCII 8.3 short path available -> keeps beam + hotwords with the safe short path.
        const string shortPath = @"C:\PROGRA~1\SubFloat\bpe.vocab";
        (SherpaOnnxDecodingConfig shortConfig, bool shortFallback) = SherpaOnnxStreamingRecognizer.ResolveDecoding(
            options,
            resolveNativePath: static _ => shortPath);
        Assert.False(shortFallback);
        Assert.True(shortConfig.UseBeamSearch);
        Assert.Equal(shortPath, shortConfig.BpeVocabPath);
        Assert.Equal("DOCKER", shortConfig.HotwordsBuffer);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void Invalid_options_are_rejected(int threads)
    {
        var error = Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", Threads = threads }, new FakeSherpaOnnxNative()));
        Assert.Equal(StreamingRecognizerErrorKind.InvalidConfiguration, error.ErrorKind);
    }

    [Fact]
    public void Invalid_beam_and_hotword_options_are_rejected()
    {
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", HotwordsScore = -0.1f }, new FakeSherpaOnnxNative()));
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", HotwordsScore = 10.1f }, new FakeSherpaOnnxNative()));
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", MaxActivePaths = 0 }, new FakeSherpaOnnxNative()));
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", MaxActivePaths = 9 }, new FakeSherpaOnnxNative()));

        string[] tooMany = Enumerable.Range(0, 201).Select(static i => $"TERM{i:D3}").ToArray();
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", Hotwords = tooMany }, new FakeSherpaOnnxNative()));

        string[] hugeBuf = Enumerable.Range(0, 100).Select(static i => new string('A', 100) + i).ToArray();
        Assert.Throws<StreamingRecognizerException>(() => new SherpaOnnxStreamingRecognizer(
            new SherpaOnnxStreamingOptions { ModelDirectory = "x", Hotwords = hugeBuf }, new FakeSherpaOnnxNative()));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 2)]
    [InlineData(8, 2)]
    [InlineData(16, 2)]
    [InlineData(32, 2)]
    public void ResolveAutoThreads_maps_physical_cores_to_one_or_two(int physicalCores, int expectedThreads)
    {
        Assert.Equal(expectedThreads, SherpaOnnxStreamingOptions.ResolveAutoThreads(physicalCores));
    }

    [Fact]
    public void Spin_off_config_file_is_byte_exact_and_provider_round_trips_through_native_config()
    {
        string configPath = SherpaOnnxSessionConfig.EnsureNoSpinConfigFile(pack.Path);
        byte[] firstBytes = File.ReadAllBytes(configPath);
        Assert.Equal(
            "SessionConfig.session.intra_op.allow_spinning=0\nSessionConfig.session.inter_op.allow_spinning=0\n",
            System.Text.Encoding.UTF8.GetString(firstBytes));
        DateTime firstWriteUtc = File.GetLastWriteTimeUtc(configPath);

        // Second call reuses the exact file without rewriting.
        string secondPath = SherpaOnnxSessionConfig.EnsureNoSpinConfigFile(pack.Path);
        Assert.Equal(configPath, secondPath);
        Assert.Equal(firstWriteUtc, File.GetLastWriteTimeUtc(configPath));

        string provider = "cpu:" + configPath;
        var files = new SherpaOnnxModelFiles(
            pack.Combine("encoder.onnx"), pack.Combine("decoder.onnx"), pack.Combine("joiner.onnx"), pack.Combine("tokens.txt"));
        var decoding = new SherpaOnnxDecodingConfig(UseBeamSearch: false, Provider: provider);

        using var config = new SherpaOnnxNative.RecognizerConfig(files, threads: 2, decoding);
        Assert.Equal(provider, config.ReadUtf8(SherpaOnnxNative.RecognizerConfig.ProviderOffset));
    }

    [Fact]
    public void Non_ascii_spin_off_config_falls_back_to_plain_cpu_provider()
    {
        string fallback = SherpaOnnxSessionConfig.ResolveProvider(
            pack.Path,
            disableSpinning: true,
            resolveNativePath: static _ => null);
        Assert.Equal("cpu", fallback);

        string disabled = SherpaOnnxSessionConfig.ResolveProvider(
            pack.Path,
            disableSpinning: false,
            resolveNativePath: static p => p);
        Assert.Equal("cpu", disabled);

        var options = new SherpaOnnxStreamingOptions
        {
            ModelDirectory = pack.Path,
            DecodingMethod = SherpaDecodingMethod.Greedy,
            DisableSpinning = true,
        };
        (SherpaOnnxDecodingConfig decoding, _) = SherpaOnnxStreamingRecognizer.ResolveDecoding(
            options,
            resolveNativePath: static _ => null);
        Assert.Equal("cpu", decoding.Provider);

        // Defense-in-depth sanitizer also degrades unsafe cpu:<path> to plain "cpu".
        Assert.Equal("cpu", SherpaOnnxSessionConfig.SanitizeProviderForNative(@"cpu:Z:\Nguyễn\nospin.cfg", static _ => null));
    }

    private SherpaOnnxStreamingRecognizer Create(FakeSherpaOnnxNative native) =>
        new(new SherpaOnnxStreamingOptions { ModelDirectory = pack.Path }, native);

    private static TempDirectory CreatePack()
    {
        var directory = new TempDirectory("subfloat-sherpa-");
        foreach (string name in new[]
        {
            "encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
            "decoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
            "joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
            "tokens.txt",
        })
        {
            File.WriteAllText(directory.Combine(name), "x");
        }

        return directory;
    }
}
