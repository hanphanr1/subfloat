using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Tests.Controller;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// LC-P0-1 end to end without WPF: <see cref="AppController"/> on the real Core pipeline (audio → VAD → caption engine
/// → translation scheduler → presenter) feeding the overlay view model the way <see cref="CaptionOverlayHost"/> does.
/// The real Windows report (<c>captions.mode = Translation</c>, <c>en → vi</c>) had the translation in history but not
/// in the overlay. Time is frozen (timers never fire), so no caption expires while the test looks at it.
/// </summary>
public sealed class TranslationModeOverlayIntegrationTests : IDisposable
{
    private const string English = "Getting started is simple.";
    private const string Vietnamese = "Sự khởi đầu đơn giản.";
    private const string SpeechModel = "whisper-small.en-q5_1";

    private readonly string root = Path.Combine(Path.GetTempPath(), "subfloat-overlay-it", Guid.NewGuid().ToString("N"));

    public TranslationModeOverlayIntegrationTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public async Task The_overlay_view_model_shows_the_vietnamese_translation(CaptionMode mode)
    {
        await using Session session = await StartAsync(mode);

        await session.WaitForAsync(vm => TranslationText(vm) == Vietnamese);

        session.Inspect(vm =>
        {
            Assert.Equal(mode, vm.Mode);
            Assert.Equal(Vietnamese, TranslationText(vm));
            Assert.All(new[] { vm.TranslationLine(0), vm.TranslationLine(1) }, line => Assert.False(line.IsSourceFallback));
            Assert.Equal(CaptionMetrics.LinesPerTrack, vm.Block.TranslationSlots);
            Assert.True(vm.Block.TranslationLineHeight > 0);
            Assert.True(vm.IsPlateVisible);
            Assert.True(vm.PlateOpacity > 0);
            Assert.False(vm.IsBadgeVisible);
            if (mode == CaptionMode.Translation)
            {
                Assert.Equal(0, vm.Block.SourceSlots);
                Assert.Equal(string.Empty, SourceText(vm));
            }
            else
            {
                Assert.Equal(CaptionMetrics.LinesPerTrack, vm.Block.SourceSlots);
                Assert.Equal(English, SourceText(vm));
            }
        });

        // English never sat in a translation slot on the way there.
        Assert.DoesNotContain(session.TranslationTexts(), text => text.Contains("Getting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Source_mode_shows_the_english_source_only_and_a_live_switch_shows_the_translation()
    {
        await using Session session = await StartAsync(CaptionMode.Source);

        await session.WaitForAsync(vm => SourceText(vm) == English && vm.SourceLine(0).TailSpan.IsEmpty);
        await session.Translated.Task.WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        session.Inspect(vm =>
        {
            Assert.Equal(CaptionMode.Source, vm.Mode);
            Assert.Equal(0, vm.Block.TranslationSlots);
            Assert.Equal(string.Empty, TranslationText(vm));
            Assert.True(vm.IsPlateVisible);
        });

        // The mode hotkey/settings change reaches the presenter and the overlay view model of the running session.
        await session.Controller.SetModeAsync(CaptionMode.Translation).WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await session.WaitForAsync(vm => vm.Mode == CaptionMode.Translation && TranslationText(vm) == Vietnamese);

        await session.Controller.SetModeAsync(CaptionMode.Dual).WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await session.WaitForAsync(vm => vm.Mode == CaptionMode.Dual && TranslationText(vm) == Vietnamese && SourceText(vm) == English);
    }

    /// <summary>
    /// LC-P0-1 (Bug #5): a whole session through the app's log provider at its default level writes the lifecycle at
    /// Information and never the spoken English or its Vietnamese translation (<c>LogTranscripts</c> is off).
    /// </summary>
    [Fact]
    public async Task A_session_logs_its_lifecycle_at_information_and_never_the_transcript()
    {
        var sink = new ListLogSink();
        using var provider = new RedactingLoggerProvider(
            sink, new LogPrivacy(), new LogRedactor(), RedactingLoggerProvider.AppMinimumLevel, TimeProvider.System);
        using var factory = new LoggerFactory([provider]);
        CancellationToken token = TestContext.Current.CancellationToken;

        await using (Session session = await StartAsync(CaptionMode.Translation, factory.CreateLogger<AppController>()))
        {
            await session.WaitForAsync(vm => TranslationText(vm) == Vietnamese);
            await session.Controller.SetModeAsync(CaptionMode.Dual).WaitAsync(ControllerRig.Bound, token);
            await session.WaitForAsync(vm => vm.Mode == CaptionMode.Dual && SourceText(vm) == English);
            await session.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, token);
            await session.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, token);
            await session.Controller.StopAsync().WaitAsync(ControllerRig.Bound, token);
        }

        IReadOnlyList<string> lines = sink.Lines;
        string[] lifecycle =
        [
            $"Speech model loaded: {SpeechModel} on ",
            "Translator loaded: Local ",
            "Captions starting: source System, mode Translation, en to vi, translator Local",
            "Capture started: System, 16000 Hz, 1 channel(s).",
            "Caption mode changed to Dual.",
            "Captions health (",
            "Captions paused.",
            "Captions resumed.",
            "Captions stopped; speech model and translator released.",
        ];
        foreach (string expected in lifecycle)
        {
            string[] matching = [.. lines.Where(l => l.Contains(expected, StringComparison.Ordinal))];
            Assert.True(matching.Length > 0, $"logged: {expected}");
            Assert.All(matching, line => Assert.Contains(" INF SubFloat.App.Features.Controller.AppController: ", line, StringComparison.Ordinal));
        }

        foreach (string spoken in new[] { English, Vietnamese, "Getting started", "khởi đầu", "đơn giản" })
        {
            Assert.DoesNotContain(lines, line => line.Contains(spoken, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task<Session> StartAsync(CaptionMode mode, ILogger<AppController>? logger = null)
    {
        var settings = new AppSettings();
        settings.Captions.Mode = mode;

        // A chosen Whisper model: English stays on it even though the rig has the streaming pack installed.
        settings.Asr.ModelId = SpeechModel;
        settings.Languages.Source = "en";
        settings.Languages.Target = "vi";
        settings.Translation.Provider = TranslationProvider.Local;
        var rig = new ControllerRig(settings);
        var translated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new AppController(
            rig.Settings, rig.Models, rig.Catalog,
            new OneLineTranscriberFactory(), new OneLineTranslatorFactory(translated), new SpeechOnceSourceFactory(),
            new CaptionPipelineFactory(new FrozenClock(), Path.Combine(root, "history")),
            logger);
        var session = new Session(rig, controller, translated);
        await controller.StartAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        return session;
    }

    private static string SourceText(CaptionOverlayViewModel vm) => Join(vm.SourceLine(0), vm.SourceLine(1));

    private static string TranslationText(CaptionOverlayViewModel vm) => Join(vm.TranslationLine(0), vm.TranslationLine(1));

    private static string Join(CaptionLine first, CaptionLine second) =>
        string.Join(" ", new[] { first, second }.Where(line => !line.IsEmpty).Select(line => line.Text));

    /// <summary>
    /// Mirrors <see cref="CaptionOverlayHost"/>: attach on presenter change, then apply each snapshot in order. The host
    /// marshals to the UI thread; here one lock stands in for that thread.
    /// </summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly Lock gate = new();
        private readonly CaptionOverlayViewModel vm = new(new Localizer());
        private readonly List<string> translationTexts = [];
        private readonly List<(Func<CaptionOverlayViewModel, bool> Condition, TaskCompletionSource Done)> waiters = [];
        private readonly ControllerRig rig;
        private CaptionPresenter? presenter;

        public Session(ControllerRig rig, AppController controller, TaskCompletionSource translated)
        {
            this.rig = rig;
            Controller = controller;
            Translated = translated;
            // These sessions assert a visible plate. Minimal (the fresh default) draws none.
            vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom, Mode = CaptionMode.Dual });
            controller.PresenterChanged += OnPresenterChanged;
            OnPresenterChanged(controller.Presenter);
        }

        public AppController Controller { get; }

        public TaskCompletionSource Translated { get; }

        public IReadOnlyList<string> TranslationTexts()
        {
            lock (gate)
            {
                return [.. translationTexts];
            }
        }

        public void Inspect(Action<CaptionOverlayViewModel> inspect)
        {
            lock (gate)
            {
                inspect(vm);
            }
        }

        public Task WaitForAsync(Func<CaptionOverlayViewModel, bool> condition)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (condition(vm))
                {
                    return Task.CompletedTask;
                }

                waiters.Add((condition, done));
            }

            return done.Task.WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await Controller.DisposeAsync();
            await rig.DisposeAsync();
        }

        private void OnPresenterChanged(CaptionPresenter? next)
        {
            lock (gate)
            {
                if (ReferenceEquals(next, presenter))
                {
                    return;
                }

                if (presenter is not null)
                {
                    presenter.SnapshotChanged -= OnSnapshot;
                }

                presenter = next;
                vm.DetachPresenter(vm.Mode);
                if (next is null)
                {
                    return;
                }

                vm.AttachPresenter();
                next.SnapshotChanged += OnSnapshot;
                Apply(next.CurrentSnapshot);
            }
        }

        private void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
        {
            lock (gate)
            {
                if (ReferenceEquals(sender, presenter))
                {
                    Apply(snapshot);
                }
            }
        }

        private void Apply(CaptionPresentationSnapshot snapshot)
        {
            vm.ApplySnapshot(snapshot);
            translationTexts.Add(TranslationText(vm));
            for (int i = waiters.Count - 1; i >= 0; i--)
            {
                if (waiters[i].Condition(vm))
                {
                    waiters[i].Done.TrySetResult();
                    waiters.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>Time stands still: the pipeline is driven by audio samples, and no caption expires while asserted.</summary>
    private sealed class FrozenClock : TimeProvider
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new InertTimer();

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>One utterance (1 s tone, then silence for the endpoint), then an open, silent capture.</summary>
    private sealed class SpeechOnceSourceFactory : IAudioSourceFactory
    {
        public IAudioSource Create(AudioSettings audio) => new SpeechOnceSource();

        public AppIssueCode Classify(Exception failure) => AudioFailures.Classify(failure);
    }

    private sealed class SpeechOnceSource : IAudioSource
    {
        public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            const int sampleRate = AudioFormat.CaptionSampleRate;
            int speech = sampleRate;
            int total = sampleRate * 2;
            var samples = new float[total];
            for (int i = 0; i < speech; i++)
            {
                samples[i] = 0.3f * (float)Math.Sin(Math.Tau * 440 * i / sampleRate);
            }

            for (int start = 0; start < total; start += AudioFormat.CaptionFrameSize)
            {
                yield return new AudioFrame(AudioFormat.Caption, samples.AsMemory(start, AudioFormat.CaptionFrameSize), start);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OneLineTranscriber : ITranscriber
    {
        public Task<TranscriptionResult> TranscribeAsync(ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new TranscriptionResult(English, "en"));
    }

    private sealed class OneLineTranscriberFactory : ITranscriberFactory
    {
        public Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken) =>
            Task.FromResult(new LoadedTranscriber(new OneLineTranscriber(), static () => ValueTask.CompletedTask));
    }

    private sealed class OneLineTranslator(TaskCompletionSource translated) : ITranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1);

        public ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            translated.TrySetResult();
            return ValueTask.FromResult(TranslationResult.Succeeded(Vietnamese));
        }
    }

    private sealed class OneLineTranslatorFactory(TaskCompletionSource translated) : ITranslatorFactory
    {
        public Task<LoadedTranslator> LoadAsync(TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken) =>
            Task.FromResult(new LoadedTranslator(new OneLineTranslator(translated), static () => ValueTask.CompletedTask));
    }
}
