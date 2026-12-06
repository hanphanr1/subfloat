using System.IO;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>The controller on the real Core pipeline and file source (no device, no model, no network).</summary>
public sealed class RealPipelineTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "subfloat-controller-tests", Guid.NewGuid().ToString("N"));

    public RealPipelineTests() => Directory.CreateDirectory(root);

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

    [Fact]
    public async Task A_malformed_wave_file_ends_in_the_file_unreadable_state()
    {
        string file = Path.Combine(root, "not-audio.wav");
        await File.WriteAllBytesAsync(file, "this is not a RIFF file"u8.ToArray(), TestContext.Current.CancellationToken);
        var sources = new FileSourceFactory(file);
        var rig = new ControllerRig();
        await using var controller = new AppController(
            rig.Settings, rig.Models, rig.Catalog, rig.Transcribers, rig.Translators, sources,
            new CaptionPipelineFactory(TimeProvider.System, Path.Combine(root, "history")));
        var failed = new TaskCompletionSource<AppState>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.StateChanged += s =>
        {
            if (s.Status == AppStatus.Error)
            {
                failed.TrySetResult(s);
            }
        };

        await controller.StartAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        AppState error = await failed.Task.WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        Assert.Equal(new AppIssue(AppIssueCode.FileUnreadable, AppFixAction.ChooseAudioSource), error.Issue);
        Assert.IsType<WavFormatException>(Assert.Single(sources.Classified));
        Assert.NotNull(controller.Presenter);

        await controller.StopAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        Assert.Equal(AppStatus.Off, controller.State.Status);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Null(controller.Presenter);
    }

    [Fact]
    public async Task A_missing_file_is_unreadable_too()
    {
        var sources = new FileSourceFactory(Path.Combine(root, "missing.wav"));
        var rig = new ControllerRig();
        await using var controller = new AppController(
            rig.Settings, rig.Models, rig.Catalog, rig.Transcribers, rig.Translators, sources,
            new CaptionPipelineFactory(TimeProvider.System, Path.Combine(root, "history")));
        var failed = new TaskCompletionSource<AppState>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.StateChanged += s =>
        {
            if (s.Status == AppStatus.Error)
            {
                failed.TrySetResult(s);
            }
        };

        await controller.StartAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        AppState error = await failed.Task.WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        Assert.Equal(AppIssueCode.FileUnreadable, error.Issue!.Code);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task History_settings_reach_the_real_store_before_the_session_opens(bool createdWith, bool appliedLater)
    {
        string history = Path.Combine(root, "history");
        string file = Path.Combine(root, "not-audio.wav");
        await File.WriteAllBytesAsync(file, "this is not a RIFF file"u8.ToArray(), TestContext.Current.CancellationToken);
        var factory = new CaptionPipelineFactory(TimeProvider.System, history);
        await using ICaptionPipeline pipeline = factory.Create(
            new SilentTranscriber(), new CaptionPipelineOptions(), null, null, new HistorySettings { Enabled = createdWith });

        pipeline.ApplyHistory(new HistorySettings { Enabled = appliedLater });
        await pipeline.StartAsync(new FileAudioSource(file, TimeProvider.System, speed: double.PositiveInfinity), title: null)
            .WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await pipeline.StopAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        // A disabled store never touches the disk; an enabled one creates the folder for the session file at start.
        Assert.Equal(appliedLater, Directory.Exists(history));
    }

    /// <summary>Plays one file through the Core file source and records what the controller asked it to classify.</summary>
    private sealed class FileSourceFactory(string path) : IAudioSourceFactory
    {
        public List<Exception> Classified { get; } = [];

        public IAudioSource Create(AudioSettings audio) => new FileAudioSource(path, TimeProvider.System, speed: double.PositiveInfinity);

        public AppIssueCode Classify(Exception failure)
        {
            lock (Classified)
            {
                Classified.Add(failure);
            }

            return AudioFailures.Classify(failure);
        }
    }
}
