using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Features.Demo;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.App.Tests.UiSmoke;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.App.Tests.Demo;

/// <summary>
/// Fast unit tests for LC-40 Demo mode (<c>Features/Demo/**</c>): zero overhead when <c>--demo</c> is not passed,
/// fixture resolution, real-ASR-by-default honesty (never masking Missing/Corrupt/Partial models), explicit scripted
/// fallback opt-in, and non-blocking post-startup hosting. Placed outside <c>.UiSmoke.</c> namespace so
/// <c>build.ps1 -Task Test</c> runs them on every Windows CI push.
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
    public async Task Default_demo_flag_keeps_real_inventory_and_real_transcriber_factory()
    {
        string wavPath = WriteTinySpeechWav(_temp.Combine("sample.wav"));
        var options = new CommandLineOptions(ShellCommand.Run, _temp.Combine("data"), Demo: true, DemoSource: wavPath, Unrecognized: []);
        var context = new AppLaunchContext(options, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.1.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        await using AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));

        IAudioSourceFactory sourceFactory = host.Services.GetRequiredService<IAudioSourceFactory>();
        Assert.IsType<DemoAudioSourceFactory>(sourceFactory);

        // Real ASR is the default: inventory and transcriber factory are NOT wrapped when --demo-scripted-asr is absent.
        Assert.IsType<CatalogModelInventory>(host.Services.GetRequiredService<IModelInventory>());
        Assert.IsType<WhisperTranscriberFactory>(host.Services.GetRequiredService<ITranscriberFactory>());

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
    public void Demo_options_keeps_scripted_fallback_disabled_by_default_and_honours_explicit_opt_in()
    {
        var normal = DemoOptions.FromLaunch(
            CommandLineOptions.Default with { Unrecognized = [DemoOptions.AutoExitFlag, DemoOptions.ScriptedAsrFlag] },
            _ => "1");
        Assert.False(normal.Enabled);
        Assert.False(normal.AutoExitOnComplete);
        Assert.False(normal.AllowScriptedFallback);

        var defaultDemo = DemoOptions.FromLaunch(
            new CommandLineOptions(ShellCommand.Run, null, Demo: true, DemoSource: "clip.wav", Unrecognized: []),
            _ => null);
        Assert.True(defaultDemo.Enabled);
        Assert.False(defaultDemo.AutoExitOnComplete);
        Assert.False(defaultDemo.AllowScriptedFallback);
        Assert.Equal("clip.wav", defaultDemo.SourcePath);

        var optedInFlag = DemoOptions.FromLaunch(
            new CommandLineOptions(ShellCommand.Run, null, Demo: true, DemoSource: "clip.wav", Unrecognized: [DemoOptions.AutoExitFlag, DemoOptions.ScriptedAsrFlag]),
            _ => null);
        Assert.True(optedInFlag.AutoExitOnComplete);
        Assert.True(optedInFlag.AllowScriptedFallback);

        var optedInEnv = DemoOptions.FromLaunch(
            new CommandLineOptions(ShellCommand.Run, null, Demo: true, DemoSource: "clip.wav", Unrecognized: []),
            name => name == DemoOptions.ScriptedAsrEnvVar ? "1" : null);
        Assert.True(optedInEnv.AllowScriptedFallback);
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
    public async Task Demo_fallback_transcriber_emits_marked_synthetic_captions_by_audio_duration()
    {
        await using var transcriber = new DemoFallbackTranscriber();
        float[] shortAudio = new float[16_000]; // 1.0 s
        float[] longerAudio = new float[16_000 * 5]; // 5.0 s

        TranscriptionResult r1 = await transcriber.TranscribeAsync(shortAudio, new TranscriptionOptions(), TestContext.Current.CancellationToken);
        TranscriptionResult r2 = await transcriber.TranscribeAsync(longerAudio, new TranscriptionOptions(), TestContext.Current.CancellationToken);

        Assert.StartsWith(DemoFallbackTranscriber.ScriptedMarker, r1.Text, StringComparison.Ordinal);
        Assert.StartsWith(DemoFallbackTranscriber.ScriptedMarker, r2.Text, StringComparison.Ordinal);
        Assert.True(r2.Text.Length >= r1.Text.Length);
        Assert.Equal("en", r1.Language);
    }

    [Fact]
    public async Task Demo_inventory_and_factory_never_mask_missing_models_when_fallback_not_opted_in()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var innerInventory = new StubModelInventory(_ => ModelReadiness.Missing);
        using var demoInventory = new DemoModelInventory(innerInventory, catalog, allowScriptedFallback: false);
        var innerFactory = new RecordingTranscriberFactory();
        var demoFactory = new DemoTranscriberFactory(innerFactory, demoInventory);

        Assert.False(demoInventory.CanUseScriptedFallback);
        Assert.Equal(ModelReadiness.Missing, demoInventory.GetReadiness("whisper-small-q5_1"));
        Assert.Equal(ModelReadiness.Missing, demoInventory.GetReadiness("whisper-tiny"));

        await Assert.ThrowsAsync<ControllerIssueException>(() =>
            demoFactory.LoadAsync("whisper-small-q5_1", new ComputeSettings(), TestContext.Current.CancellationToken));
        Assert.Equal(["whisper-small-q5_1"], innerFactory.RequestedIds);
    }

    [Fact]
    public async Task Demo_inventory_and_factory_never_mask_corrupt_or_partial_asr_models_even_when_opted_in()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        foreach (ModelReadiness badState in new[] { ModelReadiness.Corrupt, ModelReadiness.Partial })
        {
            var innerInventory = new StubModelInventory(id => id == "whisper-tiny" ? badState : ModelReadiness.Missing);
            using var demoInventory = new DemoModelInventory(innerInventory, catalog, allowScriptedFallback: true);
            var innerFactory = new RecordingTranscriberFactory();
            var demoFactory = new DemoTranscriberFactory(innerFactory, demoInventory);

            Assert.False(demoInventory.CanUseScriptedFallback);
            Assert.Equal(badState, demoInventory.GetReadiness("whisper-tiny"));
            Assert.Equal(ModelReadiness.Missing, demoInventory.GetReadiness("whisper-small-q5_1"));

            await Assert.ThrowsAsync<ControllerIssueException>(() =>
                demoFactory.LoadAsync("whisper-tiny", new ComputeSettings(), TestContext.Current.CancellationToken));
            Assert.Equal(["whisper-tiny"], innerFactory.RequestedIds);
        }
    }

    [Fact]
    public async Task Demo_factory_delegates_to_real_factory_when_another_real_asr_model_is_installed()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var innerInventory = new StubModelInventory(id => id == "whisper-tiny" ? ModelReadiness.Ready : ModelReadiness.Missing);
        using var demoInventory = new DemoModelInventory(innerInventory, catalog, allowScriptedFallback: true);
        var innerFactory = new RecordingTranscriberFactory();
        var demoFactory = new DemoTranscriberFactory(innerFactory, demoInventory);

        Assert.False(demoInventory.CanUseScriptedFallback);
        Assert.Equal(ModelReadiness.Ready, demoInventory.GetReadiness("whisper-tiny"));
        Assert.Equal(ModelReadiness.Missing, demoInventory.GetReadiness("whisper-base"));

        // Loading missing whisper-base while whisper-tiny is installed must delegate to inner factory, NOT return DemoFallbackTranscriber.
        await Assert.ThrowsAsync<ControllerIssueException>(() =>
            demoFactory.LoadAsync("whisper-base", new ComputeSettings(), TestContext.Current.CancellationToken));
        Assert.Equal(["whisper-base"], innerFactory.RequestedIds);
    }

    [Fact]
    public async Task Demo_factory_uses_scripted_fallback_only_when_opted_in_and_zero_asr_models_exist()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var innerInventory = new StubModelInventory(_ => ModelReadiness.Missing);
        using var demoInventory = new DemoModelInventory(innerInventory, catalog, allowScriptedFallback: true);
        var innerFactory = new RecordingTranscriberFactory();
        var demoFactory = new DemoTranscriberFactory(innerFactory, demoInventory);

        Assert.True(demoInventory.CanUseScriptedFallback);
        Assert.Equal(ModelReadiness.Ready, demoInventory.GetReadiness("whisper-small-q5_1"));

        await using LoadedTranscriber loaded = await demoFactory.LoadAsync(
            "whisper-small-q5_1", new ComputeSettings(), TestContext.Current.CancellationToken);
        Assert.IsType<DemoFallbackTranscriber>(loaded.Transcriber);
        Assert.Empty(innerFactory.RequestedIds);
    }

    [Fact]
    public void Measure_line_contrast_flags_unreadable_source_line_in_dual_mode()
    {
        const int w = 200;
        const int h = 100;
        byte[] pixels = CreateSolidBgra(w, h, 0x12, 0x12, 0x14);
        var plate = new PixelRegion(0, 0, w, h);
        var sourceBand = new PixelRegion(20, 18, 160, 24);
        var translationBand = new PixelRegion(20, 52, 160, 28);

        // Source text rendered at unreadable #303032, translation rendered at crisp #FAFAFA.
        FillRect(pixels, w, h, 30, 24, 140, 12, 0x30, 0x30, 0x32);
        FillRect(pixels, w, h, 30, 58, 140, 16, 0xFA, 0xFA, 0xFA);

        ContrastProbeResult wholePlate = UiSmokeManifest.MeasureCaptionContrast(pixels, w, h, plate);
        ContrastProbeResult translation = UiSmokeManifest.MeasureLineContrast(pixels, w, h, plate, translationBand);
        ContrastProbeResult source = UiSmokeManifest.MeasureLineContrast(pixels, w, h, plate, sourceBand);

        Assert.True(wholePlate.WorstCaseRatio >= 4.5, "Whole-plate probe is dominated by the bright translation track.");
        Assert.True(translation.WorstCaseRatio >= 4.5, $"Expected translation >= 4.5:1, got {translation.WorstCaseRatio:F2}:1.");
        Assert.True(source.WorstCaseRatio < 4.5, $"Expected unreadable source line < 4.5:1, got {source.WorstCaseRatio:F2}:1.");
    }

    [Fact]
    public void Measure_outline_ring_contrast_handles_edge_pixels_and_rejects_single_stray_dark_pixel()
    {
        const int w = 100;
        const int h = 40;
        var full = new PixelRegion(0, 0, w, h);

        // Un-outlined #FAFAFA block on #C4C4C5 backdrop with bright pixels on image edges (0,0)/(99,39) and 1 stray black pixel.
        byte[] unOutlined = CreateSolidBgra(w, h, 0xC4, 0xC4, 0xC5);
        FillRect(unOutlined, w, h, 0, 0, 1, 1, 0xFA, 0xFA, 0xFA);
        FillRect(unOutlined, w, h, w - 1, h - 1, 1, 1, 0xFA, 0xFA, 0xFA);
        FillRect(unOutlined, w, h, 10, 14, 40, 12, 0xFA, 0xFA, 0xFA);
        FillRect(unOutlined, w, h, 12, 13, 1, 1, 0x00, 0x00, 0x00);

        double unOutlinedRatio = UiSmokeManifest.MeasureOutlineRingContrast(unOutlined, w, h, full);
        Assert.True(unOutlinedRatio < 4.5, $"Expected un-outlined text with 1 stray dark pixel to fail (< 4.5:1), got {unOutlinedRatio:F2}:1.");

        // Real #0B0B0D forced outline around the #FAFAFA block must pass >= 4.5:1.
        byte[] outlined = CreateSolidBgra(w, h, 0xC4, 0xC4, 0xC5);
        FillRect(outlined, w, h, 8, 12, 44, 16, 0x0B, 0x0B, 0x0D);
        FillRect(outlined, w, h, 10, 14, 40, 12, 0xFA, 0xFA, 0xFA);

        double outlinedRatio = UiSmokeManifest.MeasureOutlineRingContrast(outlined, w, h, full);
        Assert.True(outlinedRatio >= 4.5, $"Expected real #0B0B0D outline to pass (>= 4.5:1), got {outlinedRatio:F2}:1.");
    }

    [Fact]
    public async Task Demo_hosted_service_start_does_not_block_host_startup_while_model_loads()
    {
        string wavPath = WriteTinySpeechWav(_temp.Combine("blocking.wav"));
        var options = new CommandLineOptions(ShellCommand.Run, _temp.Combine("data"), Demo: true, DemoSource: wavPath, Unrecognized: []);
        var context = new AppLaunchContext(options, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.1.0-test");
        var blockingFactory = new BlockingTranscriberFactory();
        var lateHostedService = new RecordingLateHostedService();

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        await using AppHost host = AppHost.Build(context, modules, services =>
        {
            services.AddHeadlessShellServices(context.Version);
            services.AddSingleton<IModelInventory>(new StubModelInventory(id => id == "whisper-tiny" ? ModelReadiness.Ready : ModelReadiness.Missing));
            services.AddSingleton<ITranscriberFactory>(blockingFactory);
            services.AddSingleton<IHostedService>(lateHostedService);
        });

        await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(lateHostedService.Started);

        await blockingFactory.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(await host.StopAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Demo_auto_exit_stops_controller_before_requesting_app_exit()
    {
        string wavPath = WriteTinySpeechWav(_temp.Combine("auto-exit.wav"));
        var options = new CommandLineOptions(
            ShellCommand.Run,
            _temp.Combine("data"),
            Demo: true,
            DemoSource: wavPath,
            Unrecognized: [DemoOptions.AutoExitFlag, DemoOptions.ScriptedAsrFlag]);
        var context = new AppLaunchContext(options, AppPaths.Resolve(_temp.Path, _temp.Combine("data")), "0.1.0-test");
        var shell = new RecordingAppShell();

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        await using AppHost host = AppHost.Build(context, modules, services =>
        {
            services.AddHeadlessShellServices(context.Version);
            services.AddSingleton<IAppShell>(shell);
            services.AddSingleton<TimeProvider>(new FastAutoExitTimeProvider());
            services.AddSingleton<IModelInventory>(sp => new DemoModelInventory(
                new StubModelInventory(_ => ModelReadiness.Missing),
                sp.GetRequiredService<ModelCatalog>(),
                allowScriptedFallback: true));
        });

        AppController controller = host.Services.GetRequiredService<AppController>();
        shell.OnExitRequested = () => controller.State.Status;

        await host.StartAsync(TestContext.Current.CancellationToken);

        (int exitCode, AppStatus? statusAtExit) = await shell.ExitRequested.Task.WaitAsync(
            TimeSpan.FromSeconds(15),
            TestContext.Current.CancellationToken);

        Assert.Equal(ShellExitCodes.Ok, exitCode);
        Assert.Equal(AppStatus.Off, statusAtExit);
        Assert.True(await host.StopAsync(TimeSpan.FromSeconds(5)));
    }

    private static byte[] CreateSolidBgra(int width, int height, byte r, byte g, byte b)
    {
        byte[] pixels = new byte[width * height * 4];
        FillRect(pixels, width, height, 0, 0, width, height, r, g, b);
        return pixels;
    }

    private static void FillRect(byte[] pixels, int width, int height, int x, int y, int rectW, int rectH, byte r, byte g, byte b)
    {
        int x0 = Math.Clamp(x, 0, width);
        int y0 = Math.Clamp(y, 0, height);
        int x1 = Math.Clamp(x + rectW, 0, width);
        int y1 = Math.Clamp(y + rectH, 0, height);
        for (int py = y0; py < y1; py++)
        {
            int row = py * width * 4;
            for (int px = x0; px < x1; px++)
            {
                int i = row + (px * 4);
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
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

    private sealed class StubModelInventory(Func<string, ModelReadiness> readiness) : IModelInventory
    {
        public ModelReadiness GetReadiness(string modelId) => readiness(modelId);

        public Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void Delete(string modelId)
        {
        }
    }

    private sealed class RecordingTranscriberFactory : ITranscriberFactory
    {
        public List<string> RequestedIds { get; } = [];

        public Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken)
        {
            RequestedIds.Add(modelId);
            throw new ControllerIssueException(AppIssueCode.ModelMissing, $"Simulated missing model '{modelId}'.");
        }
    }

    private sealed class BlockingTranscriberFactory : ITranscriberFactory
    {
        public TaskCompletionSource LoadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken)
        {
            LoadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class RecordingLateHostedService : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingAppShell : IAppShell
    {
        public event EventHandler? ActivationRequested
        {
            add { }
            remove { }
        }

        public Func<AppStatus>? OnExitRequested { get; set; }

        public TaskCompletionSource<(int ExitCode, AppStatus? StatusAtExit)> ExitRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RequestExit(int exitCode = ShellExitCodes.Ok)
        {
            AppStatus? status = OnExitRequested?.Invoke();
            ExitRequested.TrySetResult((exitCode, status));
        }
    }

    private sealed class FastAutoExitTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimeSpan effectiveDue = period == Timeout.InfiniteTimeSpan && dueTime == TimeSpan.FromMilliseconds(1_500)
                ? TimeSpan.FromMilliseconds(20)
                : dueTime;
            return System.CreateTimer(callback, state, effectiveDue, period);
        }
    }
}
