using SubFloat.Core.Text;
using SubFloat.Engines.Tests.EndToEnd;
using SubFloat.Engines.Text;
using Xunit;

namespace SubFloat.Engines.Tests.Text;

public sealed class SherpaOnnxPunctuatorTests
{
    [Fact]
    public void Native_config_marshals_utf8_paths_and_provider_cleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), "tiếng-việt-Nguyễn", "punct");
        string provider = "cpu:" + Path.Combine(root, SherpaOnnxSessionConfig.NoSpinFileName);
        var files = new SherpaOnnxPunctuationFiles(
            Path.Combine(root, "model.int8.onnx"),
            Path.Combine(root, "bpe.vocab"),
            provider);

        using var config = new SherpaOnnxPunctuationNative.PunctuationConfig(files, threads: 1);

        Assert.Equal(files.CnnBiLstmModel, config.ReadUtf8(SherpaOnnxPunctuationNative.PunctuationConfig.CnnBiLstmOffset));
        Assert.Equal(files.BpeVocab, config.ReadUtf8(SherpaOnnxPunctuationNative.PunctuationConfig.BpeVocabOffset));
        Assert.Equal(provider, config.ReadUtf8(SherpaOnnxPunctuationNative.PunctuationConfig.ProviderOffset));
    }

    [Fact]
    public void Lazy_loads_applies_context_guard_and_disposes_cleanly()
    {
        using var dir = CreatePunctPack();
        var native = new FakePunctNative(input => input switch
        {
            "hello world how are you" => "Hello, world! How are you?",
            "hello world how are you and we run docker" => "Hello, world! How are you? And we run docker.",
            "we use and intelligent systems" => "We use, And intelligent systems.",
            _ => input,
        });

        using var punctuator = new SherpaOnnxPunctuator(dir.Path, threads: 1, native);
        Assert.False(punctuator.IsAvailable);
        Assert.Equal(0, native.Creates);

        string first = punctuator.Restore("HELLO WORLD HOW ARE YOU", leftContext: null, sentenceStart: true);
        Assert.True(punctuator.IsAvailable);
        Assert.False(punctuator.HasFailed);
        Assert.Equal(1, native.Creates);
        Assert.Equal(1, native.LastThreads);
        Assert.Equal("Hello, world! How are you?", first);

        // Subsequent call with terminal left context keeps capital and rewrites canonical tech casing.
        string second = punctuator.Restore("AND WE RUN DOCKER", leftContext: first, sentenceStart: true);
        Assert.Equal("And we run Docker.", second);

        // Non-terminal left context lowers spurious capital on continuation word.
        string cont = punctuator.Restore("AND INTELLIGENT SYSTEMS", leftContext: "We use,", sentenceStart: false);
        Assert.Equal("and intelligent systems.", cont);

        punctuator.Dispose();
        punctuator.Dispose(); // idempotent
        Assert.False(punctuator.IsAvailable);
        Assert.Equal(1, native.Destroys);
    }

    [Fact]
    public void Discards_corrupted_word_sequence_and_degrades_gracefully_on_missing_or_failing_model()
    {
        // Missing pack -> graceful fallback, never throws.
        using var emptyDir = new TempDirectory("subfloat-punct-empty-");
        using var missing = new SherpaOnnxPunctuator(emptyDir.Path, threads: 1, new FakePunctNative(_ => "unused"));
        Assert.False(missing.TryLoad());
        Assert.True(missing.HasFailed);
        Assert.Equal("We use GitHub and ONNX", missing.Restore("WE USE GITHUB AND O N N X", sentenceStart: true));

        // Model alters word sequence -> output discarded, rule-based fallback returned.
        using var packDir = CreatePunctPack();
        using var hallucinating = new SherpaOnnxPunctuator(packDir.Path, threads: 1, new FakePunctNative(_ => "Totally different words."));
        Assert.Equal("Hello world", hallucinating.Restore("HELLO WORLD", sentenceStart: true));

        // Native throws -> sets HasFailed and returns fallback cleanly.
        using var throwing = new SherpaOnnxPunctuator(packDir.Path, threads: 1, new FakePunctNative(_ => throw new InvalidOperationException("boom")));
        Assert.Equal("Hello Docker", throwing.Restore("HELLO DOCKER", sentenceStart: true));
        Assert.True(throwing.HasFailed);
    }

    [Fact]
    public void Non_ascii_path_without_ascii_short_path_degrades_to_fallback_without_calling_native_create()
    {
        using var packDir = CreatePunctPack();
        var blockedNative = new FakePunctNative(_ => "Should never be called.");
        using var blocked = new SherpaOnnxPunctuator(
            packDir.Path,
            threads: 1,
            blockedNative,
            resolveNativePath: static _ => null);

        Assert.False(blocked.TryLoad());
        Assert.True(blocked.HasFailed);
        Assert.False(blocked.IsAvailable);
        Assert.Equal(0, blockedNative.Creates);
        Assert.Equal("We use Docker and GitHub", blocked.Restore("WE USE DOCKER AND GITHUB", sentenceStart: true));

        // When resolved to ASCII-safe short paths, native Create receives the resolved short paths.
        const string shortModel = @"Z:\Profiles\NGUYEN~1\punct\model.int8.onnx";
        const string shortVocab = @"Z:\Profiles\NGUYEN~1\punct\bpe.vocab";
        const string shortConfig = @"Z:\Profiles\NGUYEN~1\punct\subfloat-ort-nospin.cfg";
        var shortNative = new FakePunctNative(static _ => "Hello, Docker.");
        using var resolved = new SherpaOnnxPunctuator(
            packDir.Path,
            threads: 1,
            shortNative,
            resolveNativePath: static p => p.EndsWith("bpe.vocab", StringComparison.OrdinalIgnoreCase)
                ? shortVocab
                : p.EndsWith(SherpaOnnxSessionConfig.NoSpinFileName, StringComparison.OrdinalIgnoreCase)
                    ? shortConfig
                    : shortModel);

        Assert.True(resolved.TryLoad());
        Assert.True(resolved.IsAvailable);
        Assert.Equal(1, shortNative.Creates);
        Assert.Equal(shortModel, shortNative.LastFiles?.CnnBiLstmModel);
        Assert.Equal(shortVocab, shortNative.LastFiles?.BpeVocab);
        Assert.Equal("cpu:" + shortConfig, shortNative.LastFiles?.Provider);
        Assert.Equal("Hello, Docker.", resolved.Restore("HELLO DOCKER", sentenceStart: true));

        // If config file has no ASCII-safe path, model still loads cleanly with plain "cpu" provider.
        var fallbackNative = new FakePunctNative(static _ => "Hello, Docker.");
        using var configFallback = new SherpaOnnxPunctuator(
            packDir.Path,
            threads: 1,
            fallbackNative,
            resolveNativePath: static p => p.EndsWith(SherpaOnnxSessionConfig.NoSpinFileName, StringComparison.OrdinalIgnoreCase)
                ? null
                : p.EndsWith("bpe.vocab", StringComparison.OrdinalIgnoreCase)
                    ? shortVocab
                    : shortModel);
        Assert.True(configFallback.TryLoad());
        Assert.Equal("cpu", fallbackNative.LastFiles?.Provider);
    }

    [Fact]
    public void Restore_strips_input_punctuation_and_is_idempotent_across_50_seeded_sentences()
    {
        using var packDir = CreatePunctPack();
        List<string> seenInputs = [];
        // Fake native appends punctuation to bare words (simulating CNN-BiLSTM that would stack on punctuated inputs).
        var native = new FakePunctNative(input =>
        {
            seenInputs.Add(input);
            string[] words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
            {
                string w = words[i];
                if (i == 0)
                {
                    w = char.ToUpperInvariant(w[0]) + w[1..];
                }

                if (i == 0 && words.Length >= 3)
                {
                    w += ".";
                }
                else if (i == words.Length - 1)
                {
                    w += ".";
                }
                else if (i % 3 == 1)
                {
                    w += ",";
                }

                words[i] = w;
            }

            return string.Join(' ', words);
        });

        using var punctuator = new SherpaOnnxPunctuator(packDir.Path, threads: 1, native);

        // Feeding already-punctuated text must never stack punctuation ("sure..").
        string once = punctuator.Restore("sure. um artificial", leftContext: "previous, sentence!", sentenceStart: true);
        Assert.DoesNotContain("..", once, StringComparison.Ordinal);
        Assert.DoesNotContain(",,", once, StringComparison.Ordinal);
        Assert.Equal("previous sentence sure um artificial", seenInputs[^1]);

        // Fixed-seed idempotence over 50 random sentences: Restore(Restore(x)) == Restore(x).
        string[] vocab = ["sure", "artificial", "intelligence", "works", "well", "for", "us", "today", "in", "science", "models", "help"];
        var rng = new Random(20261208);
        for (int s = 0; s < 50; s++)
        {
            int len = rng.Next(3, 10);
            string[] words = new string[len];
            for (int i = 0; i < len; i++)
            {
                words[i] = vocab[rng.Next(vocab.Length)];
            }

            string raw = string.Join(' ', words);
            string firstPass = punctuator.Restore(raw, sentenceStart: true);
            string secondPass = punctuator.Restore(firstPass, sentenceStart: true);
            Assert.Equal(firstPass, secondPass);
            Assert.DoesNotContain("..", secondPass, StringComparison.Ordinal);
            Assert.DoesNotContain(",,", secondPass, StringComparison.Ordinal);
        }
    }

    private static TempDirectory CreatePunctPack()
    {
        var dir = new TempDirectory("subfloat-punct-");
        File.WriteAllText(dir.Combine("model.int8.onnx"), "x");
        File.WriteAllText(dir.Combine("bpe.vocab"), "<unk>\t0\n");
        return dir;
    }

    private sealed class FakePunctNative(Func<string, string?> handler) : ISherpaOnnxPunctuationNative
    {
        public int Creates { get; private set; }
        public int Destroys { get; private set; }
        public int LastThreads { get; private set; }
        public SherpaOnnxPunctuationFiles? LastFiles { get; private set; }

        public IntPtr Create(SherpaOnnxPunctuationFiles files, int threads)
        {
            Creates++;
            LastThreads = threads;
            LastFiles = files;
            return new IntPtr(0x2000 + Creates);
        }

        public string? AddPunct(IntPtr handle, string text) => handler(text);

        public void Destroy(IntPtr handle) => Destroys++;
    }
}
