using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class AutoLanguageTranscriberTests
{
    private const int Rate = AudioFormat.CaptionSampleRate;

    [Fact]
    public async Task ExplicitLanguagePassesThroughUnchanged()
    {
        var inner = new RecordingTranscriber("vi");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        var options = new TranscriptionOptions("vi", "prompt");

        await sut.TranscribeAsync(Samples(1.0), options, TestContext.Current.CancellationToken);

        Assert.Same(options, Assert.Single(inner.Requests));
    }

    [Fact]
    public async Task ConfidentDetectionPinsLanguageForLaterDecodes()
    {
        var inner = new RecordingTranscriber("en");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        var auto = new TranscriptionOptions(null, "carry");

        var first = await sut.TranscribeAsync(Samples(2.5), auto, TestContext.Current.CancellationToken);
        await sut.TranscribeAsync(Samples(0.8), auto, TestContext.Current.CancellationToken);
        await sut.TranscribeAsync(Samples(3.0), auto, TestContext.Current.CancellationToken);

        Assert.Equal("en", first.Language);
        Assert.Null(inner.Requests[0].Language);
        Assert.Equal("en", inner.Requests[1].Language);
        Assert.Equal("carry", inner.Requests[1].Prompt);
        Assert.Equal("en", inner.Requests[2].Language);
        Assert.Equal("en", sut.PinnedLanguage);
    }

    [Fact]
    public async Task ShortWindowsNeedTwoAgreeingDetectionsBeforePinning()
    {
        var inner = new RecordingTranscriber("en", "vi", "vi", "vi");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        var auto = new TranscriptionOptions();

        await sut.TranscribeAsync(Samples(0.6), auto, TestContext.Current.CancellationToken);
        await sut.TranscribeAsync(Samples(0.8), auto, TestContext.Current.CancellationToken);
        Assert.Null(sut.PinnedLanguage);
        await sut.TranscribeAsync(Samples(1.0), auto, TestContext.Current.CancellationToken);
        await sut.TranscribeAsync(Samples(1.2), auto, TestContext.Current.CancellationToken);

        Assert.Equal("vi", sut.PinnedLanguage);
        Assert.Null(inner.Requests[2].Language);
        Assert.Equal("vi", inner.Requests[3].Language);
    }

    [Fact]
    public async Task EmptyDetectionNeverPins()
    {
        var inner = new RecordingTranscriber(null, "");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());

        await sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), TestContext.Current.CancellationToken);
        await sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), TestContext.Current.CancellationToken);

        Assert.Null(sut.PinnedLanguage);
        Assert.All(inner.Requests, request => Assert.Null(request.Language));
    }

    [Fact]
    public async Task ReprobesOncePerIntervalAndSwitchesOnlyAfterTwoAgreeingProbes()
    {
        var clock = new PipelineClock();
        var inner = new RecordingTranscriber("en", "ja", "ja");
        var sut = new AutoLanguageTranscriber(inner, clock);
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), auto, token);           // detect + pin en
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval - TimeSpan.FromSeconds(1));
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // pinned, no probe
        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.TranscribeAsync(Samples(1.0), auto, token);           // too short to probe
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // probe -> "ja" candidate
        Assert.Equal("en", sut.PinnedLanguage);
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // pinned again until next interval
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval);
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // probe -> "ja" agrees -> switch

        Assert.Equal("ja", sut.PinnedLanguage);
        Assert.Equal(
            [null, "en", "en", null, "en", null],
            inner.Requests.Select(request => request.Language).ToArray());
    }

    [Fact]
    public async Task PinnedRequestsReuseOneOptionsInstancePerSourceOptions()
    {
        var inner = new RecordingTranscriber("en");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), auto, token);
        await sut.TranscribeAsync(Samples(1.0), auto, token);
        await sut.TranscribeAsync(Samples(1.5), auto, token);

        Assert.Same(inner.Requests[1], inner.Requests[2]);
    }

    [Fact]
    public async Task CancellationAndFailuresPropagateWithoutPinning()
    {
        var inner = new RecordingTranscriber("en") { Failure = new InvalidOperationException("decoder") };
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), TestContext.Current.CancellationToken));

        Assert.Null(sut.PinnedLanguage);
    }

    private static ReadOnlyMemory<float> Samples(double seconds) => new float[(int)(seconds * Rate)];

    private sealed class RecordingTranscriber(params string?[] languages) : ITranscriber
    {
        private int index;

        public List<TranscriptionOptions> Requests { get; } = [];

        public Exception? Failure { get; init; }

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            Requests.Add(options);
            if (Failure is not null)
            {
                return Task.FromException<TranscriptionResult>(Failure);
            }

            string? detected = options.Language ?? languages[Math.Min(index, languages.Length - 1)];
            if (options.Language is null)
            {
                index++;
            }

            return Task.FromResult(new TranscriptionResult("text", detected));
        }
    }
}
