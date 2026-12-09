using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.App.Tests.TranslationPreferences;

public sealed class EngineTranslatorFactoryTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Remote_load_without_installed_local_pack_returns_direct_remote_translator()
    {
        using var dir = new TestTempDirectory();
        var store = new ModelStore(dir.Path);
        var factory = new EngineTranslatorFactory(store, new InMemorySecretStore(), TimeProvider.System);
        AppSettings settings = MiniMaxSettings();

        await using LoadedTranslator loaded = await factory
            .LoadAsync(TranslatorKind.Remote, settings, "en", TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.IsType<OpenAiCompatibleTranslator>(loaded.Translator);
    }

    [Fact]
    public async Task Remote_load_preserves_MiniMax_region_and_resolved_region()
    {
        using var dir = new TestTempDirectory();
        var store = new ModelStore(dir.Path);
        var factory = new EngineTranslatorFactory(store, new InMemorySecretStore(), TimeProvider.System);
        AppSettings settings = MiniMaxSettings();
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.ResolvedRegion = MiniMaxRegion.China;
        settings.Translation.Endpoint.DualRegionConsentGiven = true;

        await using LoadedTranslator loaded = await factory
            .LoadAsync(TranslatorKind.Remote, settings, "en", _ => { }, TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        OpenAiCompatibleTranslator remote = Assert.IsType<OpenAiCompatibleTranslator>(loaded.Translator);
        Assert.Equal(MiniMaxRegion.China, remote.ActiveRegion);
    }

    [Fact]
    public async Task Remote_load_single_host_grant_keeps_saved_origin_and_ignores_alternate_resolved_region()
    {
        using var dir = new TestTempDirectory();
        var store = new ModelStore(dir.Path);
        var factory = new EngineTranslatorFactory(store, new InMemorySecretStore(), TimeProvider.System);
        AppSettings settings = MiniMaxSettings();
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.ResolvedRegion = MiniMaxRegion.China;
        settings.Translation.Endpoint.DualRegionConsentGiven = false;

        await using LoadedTranslator loaded = await factory
            .LoadAsync(TranslatorKind.Remote, settings, "en", _ => { }, TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        OpenAiCompatibleTranslator remote = Assert.IsType<OpenAiCompatibleTranslator>(loaded.Translator);
        Assert.Equal(MiniMaxRegion.International, remote.ActiveRegion);
    }

    [Fact]
    public async Task Remote_load_with_installed_opus_mt_pack_wraps_in_lazy_FallbackTranslator_with_zero_retries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var dir = new TestTempDirectory();
        string packDir = dir.Combine("opus-mt-en-vi");
        Directory.CreateDirectory(packDir);
        File.WriteAllBytes(Path.Combine(packDir, "model.bin"), [1, 2, 3, 4]);

        // Minimal loopback responder returning HTTP 503 to verify remote makes exactly 1 attempt (maxRetries: 0).
        int remoteAttempts = 0;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task serverLoop = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref remoteAttempts);
                    using NetworkStream stream = client.GetStream();
                    byte[] buf = new byte[4096];
                    _ = await stream.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);
                    byte[] response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response, serverCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }, CancellationToken.None);

        try
        {
            var store = new ModelStore(dir.Path);
            var factory = new EngineTranslatorFactory(store, new InMemorySecretStore(), TimeProvider.System);
            var settings = new AppSettings();
            settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
            settings.Translation.ConsentGiven = true;
            settings.Translation.Endpoint.Preset = RemoteTranslationPreset.Custom;
            settings.Translation.Endpoint.BaseUrl = $"http://127.0.0.1:{port}/v1";
            settings.Translation.Endpoint.Model = "local-model";

            // Must succeed immediately without eagerly loading native CTranslate2 libraries or weights.
            await using LoadedTranslator loaded = await factory
                .LoadAsync(TranslatorKind.Remote, settings, "en", ct)
                .WaitAsync(Bound, ct);

            FallbackTranslator fallback = Assert.IsType<FallbackTranslator>(loaded.Translator);
            Assert.Equal(FallbackTranslator.DefaultPrimaryTimeout, fallback.PrimaryTimeout);
            Assert.False(fallback.IsUsingFallback);

            // Triggering translation against HTTP 503 must fail over after 1 attempt (maxRetries: 0), not 3 attempts.
            _ = await fallback.TranslateAsync(new TranslationRequest("Hello world.", "en", "vi"), ct).AsTask().WaitAsync(Bound, ct);
            Assert.Equal(1, Volatile.Read(ref remoteAttempts));
            Assert.True(fallback.IsUsingFallback);
        }
        finally
        {
            await serverCts.CancelAsync();
            listener.Stop();
            await serverLoop;
        }
    }

    [Fact]
    public async Task Remote_load_with_invalid_endpoint_throws_controller_issue_exception()
    {
        using var dir = new TestTempDirectory();
        var store = new ModelStore(dir.Path);
        var factory = new EngineTranslatorFactory(store, new InMemorySecretStore(), TimeProvider.System);
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.Endpoint.BaseUrl = "ftp://invalid.example.test/v1";
        settings.Translation.Endpoint.Model = "m";

        ControllerIssueException ex = await Assert.ThrowsAsync<ControllerIssueException>(() =>
            factory.LoadAsync(TranslatorKind.Remote, settings, "en", TestContext.Current.CancellationToken));

        Assert.Equal(AppIssueCode.EndpointUnreachable, ex.Code);
    }

    [Fact]
    public void HasAnyInstalledPack_handles_missing_empty_incomplete_file_and_installed_paths_cleanly()
    {
        using var dir = new TestTempDirectory();

        Assert.False(TranslationPacks.HasAnyInstalledPack(null));
        Assert.False(TranslationPacks.HasAnyInstalledPack(string.Empty));
        Assert.False(TranslationPacks.HasAnyInstalledPack(dir.Combine("missing")));
        Assert.False(TranslationPacks.HasAnyInstalledPack(dir.Path));

        // A path pointing to a regular file (not a directory) must return false without throwing.
        string filePath = dir.Combine("not-a-directory");
        File.WriteAllText(filePath, "data");
        Assert.False(TranslationPacks.HasAnyInstalledPack(filePath));

        // Pack directory without model.bin is incomplete.
        string packDir = dir.Combine("opus-mt-en-vi");
        Directory.CreateDirectory(packDir);
        Assert.False(TranslationPacks.HasAnyInstalledPack(dir.Path));

        // Adding model.bin marks the pack present.
        File.WriteAllBytes(Path.Combine(packDir, "model.bin"), [0]);
        Assert.True(TranslationPacks.HasAnyInstalledPack(dir.Path));
    }

    private static AppSettings MiniMaxSettings()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        return settings;
    }
}
