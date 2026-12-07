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
    public async Task ReprobesOncePerIntervalAndADisagreementIsConfirmedOnTheNextLongWindow()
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
        await sut.TranscribeAsync(Samples(1.0), auto, token);           // short: stays pinned
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // confirming probe -> "ja" agrees -> switch

        Assert.Equal("ja", sut.PinnedLanguage);
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // pinned to ja until the next interval
        Assert.Equal(
            [null, "en", "en", null, "en", null, "ja"],
            inner.Requests.Select(request => request.Language).ToArray());
    }

    [Fact]
    public async Task A_single_glitch_is_ignored_and_the_confirmation_is_spent_once()
    {
        var clock = new PipelineClock();
        var inner = new RecordingTranscriber("en", "ja", "en", "vi", "en");
        var sut = new AutoLanguageTranscriber(inner, clock);
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), auto, token);           // pin en
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval);
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // probe -> "ja" (glitch)
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // confirming probe -> "en": stays en
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // no more probes this interval
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval);
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // probe -> "vi"
        await sut.TranscribeAsync(Samples(3.0), auto, token);           // confirming probe -> "en"

        Assert.Equal("en", sut.PinnedLanguage);
        Assert.Equal(
            [null, null, null, "en", null, null],
            inner.Requests.Select(request => request.Language).ToArray());
    }

    [Fact]
    public async Task Decodes_without_speech_text_never_pin_or_seed_a_candidate()
    {
        var inner = new RecordingTranscriber("cy", "cy", "ja", "ja", "en")
        {
            Texts = ["", "  ", "", "words", "words"],
        };
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), token);   // intro music, long window
        await sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), token);
        Assert.Null(sut.PinnedLanguage);

        await sut.TranscribeAsync(Samples(0.6), new TranscriptionOptions(), token);   // empty "ja": no candidate
        await sut.TranscribeAsync(Samples(0.6), new TranscriptionOptions(), token);   // first real "ja": candidate only
        Assert.Null(sut.PinnedLanguage);

        await sut.TranscribeAsync(Samples(3.0), new TranscriptionOptions(), token);
        Assert.Equal("en", sut.PinnedLanguage);
    }

    [Fact]
    public async Task A_cancelled_failed_or_empty_reprobe_does_not_spend_the_interval()
    {
        var clock = new PipelineClock();
        var inner = new RecordingTranscriber("en", "ja", "ja", "ja", "ja")
        {
            Texts = ["text", "text", "", "text", "text"],
            FailAt = { [1] = new OperationCanceledException(), [3] = new InvalidOperationException("decoder") },
        };
        var sut = new AutoLanguageTranscriber(inner, clock);
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), auto, token);                                       // pin en
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval);
        await Assert.ThrowsAsync<OperationCanceledException>(() => sut.TranscribeAsync(Samples(3.0), auto, token));
        await sut.TranscribeAsync(Samples(3.0), auto, token);                                       // empty probe
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.TranscribeAsync(Samples(3.0), auto, token));
        await sut.TranscribeAsync(Samples(3.0), auto, token);                                       // real probe: "ja"

        Assert.Equal("en", sut.PinnedLanguage);
        Assert.All(inner.Requests.Skip(1), request => Assert.Null(request.Language));
        Assert.Equal(5, inner.Requests.Count);
    }

    [Fact]
    public async Task Only_one_reprobe_runs_at_a_time()
    {
        var clock = new PipelineClock();
        var inner = new RecordingTranscriber("en", "en");
        var sut = new AutoLanguageTranscriber(inner, clock);
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(3.0), auto, token);
        clock.Advance(AutoLanguageTranscriber.ReprobeInterval);
        inner.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<TranscriptionResult> probe = sut.TranscribeAsync(Samples(3.0), auto, token);
        inner.Hold = null;
        await sut.TranscribeAsync(Samples(3.0), auto, token);                                       // probe in flight: pinned

        Assert.Equal([null, null, "en"], inner.Requests.Select(request => request.Language).ToArray());
        inner.Release();
        await probe.WaitAsync(TimeSpan.FromSeconds(10), token);
        await sut.TranscribeAsync(Samples(3.0), auto, token);                                       // probe agreed: interval restarts
        Assert.Equal("en", inner.Requests[^1].Language);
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

    [Fact]
    public async Task A_pin_from_speech_is_reported_once_outside_the_decode()
    {
        var inner = new RecordingTranscriber("en");
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock());
        var pinned = new List<string>();
        sut.LanguagePinned += pinned.Add;
        sut.LanguagePinned += _ => throw new InvalidOperationException("subscriber");
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        await sut.TranscribeAsync(Samples(2.0), auto, token);
        await sut.TranscribeAsync(Samples(3.0), auto, token);
        await sut.TranscribeAsync(Samples(4.0), auto, token);

        Assert.Equal(["en"], pinned);
    }

    [Fact]
    public async Task Music_stops_detecting_after_three_empty_windows_and_speech_probes_once_then_pins()
    {
        // Detection hears nothing three times (a music intro), then the provisional English decodes run cheaply.
        var inner = new RecordingTranscriber("en", "en", "en", "en", "ja") { Texts = ["", "", "", "", "konnichiwa"], FixedText = "" };
        var clock = new PipelineClock();
        var sut = new AutoLanguageTranscriber(inner, clock, AutoLanguageTranscriber.FallbackFor("vi"));
        var pinned = new List<string>();
        sut.LanguagePinned += pinned.Add;
        var auto = new TranscriptionOptions();
        CancellationToken token = TestContext.Current.CancellationToken;

        for (int i = 0; i < 3; i++)
        {
            await sut.TranscribeAsync(Samples(1.0), auto, token);
        }

        Assert.True(sut.IsProvisional);
        for (int i = 0; i < 10; i++)
        {
            await sut.TranscribeAsync(Samples(1.0), auto, token);
        }

        // Ten more music windows: no detection pass at all, only provisional English decodes.
        Assert.All(inner.Requests.Skip(3), static request => Assert.Equal("en", request.Language));
        Assert.Empty(pinned);

        // The first speech heard provisionally is probed on the very next window, on a clock that just started.
        inner.FixedText = "words";
        await sut.TranscribeAsync(Samples(2.0), auto, token);
        await sut.TranscribeAsync(Samples(2.0), auto, token);
        Assert.Null(inner.Requests[^1].Language);
        Assert.True(sut.IsProvisional);

        // That probe heard nothing to judge by: the next one waits for the probe interval.
        await sut.TranscribeAsync(Samples(2.0), auto, token);
        await sut.TranscribeAsync(Samples(2.0), auto, token);
        Assert.Equal("en", inner.Requests[^1].Language);

        clock.Advance(AutoLanguageTranscriber.ProvisionalProbeInterval);
        await sut.TranscribeAsync(Samples(2.0), auto, token);

        Assert.Null(inner.Requests[^1].Language);
        Assert.Equal("ja", sut.PinnedLanguage);
        Assert.Equal(["ja"], pinned);
        Assert.False(sut.IsProvisional);
    }

    [Theory]
    [InlineData("vi", "en")]
    [InlineData("ja", "en")]
    [InlineData("en", null)]
    [InlineData("en-GB", null)]
    [InlineData(" ", "en")]
    public void Fallback_language_is_english_unless_english_is_the_target(string target, string? expected) =>
        Assert.Equal(expected, AutoLanguageTranscriber.FallbackFor(target));

    [Fact]
    public async Task Without_a_fallback_music_keeps_detecting()
    {
        var inner = new RecordingTranscriber("en") { Texts = ["", "", "", "", ""] };
        var sut = new AutoLanguageTranscriber(inner, new PipelineClock(), fallbackLanguage: null);
        for (int i = 0; i < 5; i++)
        {
            await sut.TranscribeAsync(Samples(1.0), new TranscriptionOptions(), TestContext.Current.CancellationToken);
        }

        Assert.False(sut.IsProvisional);
        Assert.All(inner.Requests, static request => Assert.Null(request.Language));
    }

    private static ReadOnlyMemory<float> Samples(double seconds) => new float[(int)(seconds * Rate)];

    private sealed class RecordingTranscriber(params string?[] languages) : ITranscriber
    {
        private TaskCompletionSource? held;
        private int index;

        public List<TranscriptionOptions> Requests { get; } = [];

        public Exception? Failure { get; init; }

        /// <summary>Text returned by each detecting call, by index; "text" when absent.</summary>
        public string[] Texts { get; init; } = [];

        /// <summary>Failures thrown by detecting calls, by index.</summary>
        public Dictionary<int, Exception> FailAt { get; } = [];

        /// <summary>When set, the next detecting call waits until <see cref="Release"/>.</summary>
        public TaskCompletionSource? Hold { get; set; }

        /// <summary>Text returned by decodes with a fixed language.</summary>
        public string FixedText { get; set; } = "text";

        public void Release() => held?.TrySetResult();

        public async Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            Requests.Add(options);
            if (Failure is not null)
            {
                throw Failure;
            }

            if (options.Language is not null)
            {
                return new TranscriptionResult(FixedText, options.Language);
            }

            int call = index++;
            if (Hold is { } hold)
            {
                held = hold;
                await hold.Task.WaitAsync(cancellationToken);
            }

            if (FailAt.TryGetValue(call, out Exception? failure))
            {
                throw failure;
            }

            string? detected = languages[Math.Min(call, languages.Length - 1)];
            string text = call < Texts.Length ? Texts[call] : "text";
            return new TranscriptionResult(text, detected);
        }
    }
}
