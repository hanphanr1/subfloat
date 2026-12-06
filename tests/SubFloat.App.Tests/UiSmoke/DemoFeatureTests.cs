using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Features.Demo;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Unit tests for LC-40 Demo mode (<c>Features/Demo/**</c>): zero overhead when <c>--demo</c> is not passed,
/// fixture resolution, demo audio source wiring, automatic model selection / offline fallback, and procedural backdrop geometry.
/// </summary>
public sealed class DemoFeatureTests : IDisposable
{
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Demo_module_registers_nothing_when_demo_flag_is_not_passed()
    {
        var services = new ServiceCollection();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.1.0-test");

        var module = new DemoFeatureModule();
        module.ConfigureServices(services, context);

        Assert.Empty(services);
    }

    [Fact]
    public async Task Normal_app_host_keeps_windows_audio_source_factory_and_no_demo_hosted_service()
    {
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.1.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        Assert.Contains(modules, m => m is DemoFeatureModule);

        await using AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));

        IAudioSourceFactory sourceFactory = host.Services.GetRequiredService<IAudioSourceFactory>();
        Assert.IsType<WindowsAudioSourceFactory>(sourceFactory);

        IEnumerable<IHostedService> hosted = host.Services.GetServices<IHostedService>();
        Assert.DoesNotContain(hosted, h => h is DemoHostedService);
    }

    [Fact]
    public async Task Demo_flag_wires_demo_audio_source_factory_and_demo_hosted_service()
    {
        string wavPath = WriteTinySpeechWav(_temp.Combine("sample.wav"));
        var options = new CommandLineOptions(ShellCommand.Run, _temp.Combine("data"), Demo: true, DemoSource: wavPath, Unrecognized: []);
        var context = new AppLaunchContext(options, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.1.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        await using AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));

        IAudioSourceFactory sourceFactory = host.Services.GetRequiredService<IAudioSourceFactory>();
        Assert.IsType<DemoAudioSourceFactory>(sourceFactory);

        IEnumerable<IHostedService> hosted = host.Services.GetServices<IHostedService>();
        Assert.Contains(hosted, h => h is DemoHostedService);

        IAudioSource source = sourceFactory.Create(new AudioSettings { Source = AudioSourceKind.System });
        Assert.IsType<FileAudioSource>(source);
        await source.DisposeAsync();
    }

    [Fact]
    public void Demo_source_resolver_prefers_explicit_path_and_falls_back_to_fixture_search()
    {
        string explicitWav = WriteTinySpeechWav(_temp.Combine("explicit.wav"));
        string resolvedExplicit = DemoSourceResolver.Resolve(explicitWav, _temp.Path, _temp.Path);
        Assert.Equal(Path.GetFullPath(explicitWav), resolvedExplicit);

        string fakeBase = _temp.Combine("app");
        string bundled = Path.Combine(fakeBase, "Fixtures", "Speech", "en_weather_forecast.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        WriteTinySpeechWav(bundled);

        string resolvedFallback = DemoSourceResolver.Resolve(null, fakeBase, _temp.Path);
        Assert.Equal(Path.GetFullPath(bundled), resolvedFallback);
    }

    [Fact]
    public void Demo_options_parses_auto_exit_and_real_asr_requirement_only_in_demo_mode()
    {
        var normal = DemoOptions.FromLaunch(CommandLineOptions.Default with { Unrecognized = ["--demo-auto-exit"] });
        Assert.False(normal.Enabled);
        Assert.False(normal.AutoExitOnComplete);

        var demo = DemoOptions.FromLaunch(new CommandLineOptions(
            ShellCommand.Run,
            null,
            Demo: true,
            DemoSource: "clip.wav",
            Unrecognized: ["--demo-auto-exit", "--demo-require-real-asr"]));
        Assert.True(demo.Enabled);
        Assert.True(demo.AutoExitOnComplete);
        Assert.True(demo.RequireRealAsr);
        Assert.Equal("clip.wav", demo.SourcePath);
    }

    [Fact]
    public void Demo_model_selector_prefers_configured_model_then_installed_asr_model()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        string? selectedReady = DemoModelSelector.SelectBestInstalledAsrModel(
            catalog,
            configuredModelId: "whisper-small-q5_1",
            getReadiness: id => id == "whisper-tiny" ? ModelReadiness.Ready : ModelReadiness.Missing);

        Assert.Equal("whisper-tiny", selectedReady);

        string? selectedConfigured = DemoModelSelector.SelectBestInstalledAsrModel(
            catalog,
            configuredModelId: "whisper-base",
            getReadiness: id => id is "whisper-base" or "whisper-tiny" ? ModelReadiness.Ready : ModelReadiness.Missing);

        Assert.Equal("whisper-base", selectedConfigured);

        string? selectedNone = DemoModelSelector.SelectBestInstalledAsrModel(
            catalog,
            configuredModelId: "whisper-small-q5_1",
            getReadiness: _ => ModelReadiness.Missing);

        Assert.Null(selectedNone);
    }

    [Fact]
    public async Task Demo_fallback_transcriber_emits_deterministic_synthetic_captions_by_audio_duration()
    {
        await using var transcriber = new DemoFallbackTranscriber();
        float[] shortAudio = new float[16_000]; // 1.0 s
        float[] longerAudio = new float[16_000 * 5]; // 5.0 s

        TranscriptionResult r1 = await transcriber.TranscribeAsync(shortAudio, new TranscriptionOptions(), TestContext.Current.CancellationToken);
        TranscriptionResult r2 = await transcriber.TranscribeAsync(longerAudio, new TranscriptionOptions(), TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(r1.Text));
        Assert.False(string.IsNullOrWhiteSpace(r2.Text));
        Assert.True(r2.Text.Length >= r1.Text.Length);
        Assert.Equal("en", r1.Language);
    }

    private static string WriteTinySpeechWav(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var format = new AudioFormat(16_000, 1);
        float[] samples = new float[16_000];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 16_000f);
        }

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        WavWriter.Write(stream, format, WavEncoding.Pcm16, samples);
        return path;
    }
}
