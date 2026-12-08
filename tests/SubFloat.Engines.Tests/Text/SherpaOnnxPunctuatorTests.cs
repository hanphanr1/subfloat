using SubFloat.Core.Text;
using SubFloat.Engines.Tests.EndToEnd;
using SubFloat.Engines.Text;
using Xunit;

namespace SubFloat.Engines.Tests.Text;

public sealed class SherpaOnnxPunctuatorTests
{
    [Fact]
    public void Native_config_marshals_utf8_paths_cleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), "tiếng-việt-Nguyễn", "punct");
        var files = new SherpaOnnxPunctuationFiles(
            Path.Combine(root, "model.int8.onnx"),
            Path.Combine(root, "bpe.vocab"));

        using var config = new SherpaOnnxPunctuationNative.PunctuationConfig(files, threads: 1);

        Assert.Equal(files.CnnBiLstmModel, config.ReadUtf8(SherpaOnnxPunctuationNative.PunctuationConfig.CnnBiLstmOffset));
        Assert.Equal(files.BpeVocab, config.ReadUtf8(SherpaOnnxPunctuationNative.PunctuationConfig.BpeVocabOffset));
    }

    [Fact]
    public void Lazy_loads_applies_context_guard_and_disposes_cleanly()
    {
        using var dir = CreatePunctPack();
        var native = new FakePunctNative(input => input switch
        {
            "hello world how are you" => "Hello, world! How are you?",
            "hello, world! how are you? and we run docker" => "Hello, world! How are you? And we run docker.",
            "we use, and intelligent systems" => "We use, And intelligent systems.",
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

        public IntPtr Create(SherpaOnnxPunctuationFiles files, int threads)
        {
            Creates++;
            LastThreads = threads;
            return new IntPtr(0x2000 + Creates);
        }

        public string? AddPunct(IntPtr handle, string text) => handler(text);

        public void Destroy(IntPtr handle) => Destroys++;
    }
}
