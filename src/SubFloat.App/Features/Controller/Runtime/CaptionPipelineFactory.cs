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
public sealed class CaptionPipelineFactory(
    TimeProvider time,
    string historyDirectory,
    Func<IOnlinePunctuator?>? punctuatorFactory = null) : ICaptionPipelineFactory
{
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));
    private readonly string historyDirectory = string.IsNullOrWhiteSpace(historyDirectory)
        ? throw new ArgumentException("A history folder is required.", nameof(historyDirectory))
        : historyDirectory;
    private readonly Func<IOnlinePunctuator?>? punctuatorFactory = punctuatorFactory;

    public ICaptionPipeline Create(
        ITranscriber transcriber,
        CaptionPipelineOptions options,
        ITranslator? localTranslator,
        ITranslator? remoteTranslator,
        HistorySettings history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var store = new HistoryStore(historyDirectory, time, history.Enabled);
        return new Adapter(new CaptionPipeline(transcriber, time, options, localTranslator, remoteTranslator, store, punctuatorFactory), store);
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
