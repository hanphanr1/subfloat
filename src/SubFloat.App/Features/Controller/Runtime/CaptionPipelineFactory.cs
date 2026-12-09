using Microsoft.Extensions.Logging;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>Builds the Core <see cref="CaptionPipeline"/> with history in the app's history folder.</summary>
public sealed class CaptionPipelineFactory : ICaptionPipelineFactory
{
    private readonly TimeProvider time;
    private readonly string historyDirectory;
    private readonly Func<IOnlinePunctuator?>? punctuatorFactory;
    private readonly string? dumpTranscriptPath;
    private readonly ILogger<CaptionPipelineFactory>? logger;

    public CaptionPipelineFactory(
        TimeProvider time,
        string historyDirectory,
        Func<IOnlinePunctuator?>? punctuatorFactory = null,
        string? dumpTranscriptPath = null,
        ILogger<CaptionPipelineFactory>? logger = null)
    {
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.historyDirectory = string.IsNullOrWhiteSpace(historyDirectory)
            ? throw new ArgumentException("A history folder is required.", nameof(historyDirectory))
            : historyDirectory;
        this.punctuatorFactory = punctuatorFactory;
        this.dumpTranscriptPath = string.IsNullOrWhiteSpace(dumpTranscriptPath) ? null : dumpTranscriptPath;
        this.logger = logger;

        if (this.dumpTranscriptPath is not null)
        {
            this.logger?.LogWarning(
                "Diagnostic --dump-transcript is active (capped at 10 min / 1024 segments); finalized transcripts are being written to disk.");
        }
    }

    public ICaptionPipeline Create(
        ITranscriber transcriber,
        CaptionPipelineOptions options,
        ITranslator? localTranslator,
        ITranslator? remoteTranslator,
        HistorySettings history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var store = new HistoryStore(historyDirectory, time, history.Enabled);
        TranscriptDumpWriter? dump = dumpTranscriptPath is null
            ? null
            : new TranscriptDumpWriter(
                dumpTranscriptPath,
                onWarning: logger is null ? null : message => logger.LogWarning("{Message}", message));
        return new Adapter(
            new CaptionPipeline(transcriber, time, options, localTranslator, remoteTranslator, store, punctuatorFactory, dump),
            store);
    }

    private sealed class Adapter(CaptionPipeline pipeline, HistoryStore history) : ICaptionPipeline
    {
        public event Action<CaptionPipelineState>? StateChanged
        {
            add => pipeline.StateChanged += value;
            remove => pipeline.StateChanged -= value;
        }

        public CaptionPipelineState State => pipeline.State;

        public CaptionPresenter? Presenter => pipeline.Presenter;

        public Task StartAsync(IAudioSource source, string? title) => pipeline.StartAsync(source, title);

        public Task StopAsync() => pipeline.StopAsync();

        public Task PauseAsync() => pipeline.PauseAsync();

        public Task ResumeAsync() => pipeline.ResumeAsync();

        public Task SwapSourceAsync(IAudioSource source) => pipeline.SwapSourceAsync(source);

        public Task ApplyOptionsAsync(CaptionPipelineOptions options) => pipeline.ApplyOptionsAsync(options);

        public void ApplyHistory(HistorySettings settings) => history.ApplySettings(settings);

        public Task WhenProviderCallsDrained() => pipeline.WhenProviderCallsDrained();

        public CaptionPipelineMetrics? GetMetrics() => pipeline.GetMetrics();

        public ValueTask DisposeAsync() => pipeline.DisposeAsync();
    }
}
