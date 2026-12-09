using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Setup;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.ModelManager;
using SubFloat.App.Tests.TranslationPreferences;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using FakeTimerTimeProvider = SubFloat.App.Tests.Shell.FakeTimerTimeProvider;

namespace SubFloat.App.Tests.Setup;

public sealed class SetupViewModelTests
{
    private static readonly string SampleCatalogJson = """
        {
          "entries": [
            {
              "id": "whisper-tiny",
              "role": "Asr",
              "fileName": "ggml-tiny.bin",
              "downloadUrl": "https://example.test/ggml-tiny.bin",
              "bytes": 77691713,
              "sha256": "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21",
              "licence": "MIT",
              "licenceUrl": "https://spdx.org/licenses/MIT.html",
              "attribution": "Whisper tiny",
              "isDefault": false
            },
            {
              "id": "whisper-small-q5_1",
              "role": "Asr",
              "fileName": "ggml-small-q5_1.bin",
              "downloadUrl": "https://example.test/ggml-small-q5_1.bin",
              "bytes": 190085487,
              "sha256": "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb",
              "licence": "MIT",
              "licenceUrl": "https://spdx.org/licenses/MIT.html",
              "attribution": "Whisper small q5",
              "isDefault": true
            },
            {
              "id": "opus-mt-en-vi",
              "role": "Translation",
              "publicationState": "Published",
              "files": [
                {
                  "name": "model.bin",
                  "downloadUrl": "https://example.test/en-vi-model.bin",
                  "bytes": 76183416,
                  "sha256": "1d18bc1c4fa11ac7535cf62e9e4cf2fc437666368e9c2e15263fee0dea101b26"
                }
              ],
              "licence": "Apache-2.0",
              "licenceUrl": "https://spdx.org/licenses/Apache-2.0.html",
              "attribution": "OPUS-MT en-vi",
              "isDefault": true
            },
            {
              "id": "opus-mt-ja-en",
              "role": "Translation",
              "publicationState": "Unpublished",
              "files": [],
              "upstreamSource": "Helsinki-NLP/opus-mt-ja-en@0770961a39ba6bd66305b149c3f4110bcafca2e6",
              "conversionNote": "Pending hosting.",
              "licence": "Apache-2.0",
              "licenceUrl": "https://spdx.org/licenses/Apache-2.0.html",
              "attribution": "OPUS-MT ja-en",
              "isDefault": false
            }
          ]
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MiniMax_key_test_and_confirm_store_the_official_endpoint_and_optional_pack(bool downloadFallback)
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var tester = new ScriptedConnectionTester();
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        Assert.False(vm.IsMiniMaxSelected);
        Assert.True(vm.IsOfflineTranslationSelected);
        vm.SelectMiniMaxTranslation();
        Assert.True(vm.IsMiniMaxSelected);
        vm.DownloadOfflineFallback = downloadFallback;

        await vm.TestMiniMaxKeyAsync("setup-test-key");
        ConnectionTestRequest request = Assert.Single(tester.Requests);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, request.BaseUrl);
        Assert.True(request.UseDedicatedMiniMaxAccount);
        Assert.True(secrets.Contains(SecretNames.MiniMaxApiKey));
        Assert.False(secrets.Contains(SecretNames.TranslationApiKey));
        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        TranslationSettings translation = controller.CurrentSettings.Translation;
        Assert.Equal(TranslationProvider.OpenAiCompatible, translation.Provider);
        Assert.Equal(RemoteTranslationPreset.MiniMax, translation.Endpoint.Preset);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, translation.Endpoint.BaseUrl);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultModel, translation.Endpoint.Model);
        Assert.True(translation.ConsentGiven);
        Assert.Equal(SecretNames.MiniMaxApiKey, SecretNames.ForTranslationEndpoint(translation.Endpoint));
        Assert.Equal(downloadFallback, transfer.DownloadCalls.Contains("opus-mt-en-vi"));
    }

    [Fact]
    public async Task MiniMax_China_key_in_Setup_Auto_mode_shows_China_status_and_persists_resolved_region()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var localizer = new Localizer();
        var tester = new ScriptedConnectionTester
        {
            Outcome = ConnectionTestState.Ok,
            ResolvedRegion = MiniMaxRegion.China,
        };
        using var vm = new SetupViewModel(catalog, transfer, controller, localizer, new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();

        Assert.Equal(MiniMaxRegion.Auto, vm.SelectedMiniMaxRegion);
        await vm.TestMiniMaxKeyAsync("setup-china-key");

        ConnectionTestRequest probed = Assert.Single(tester.Requests);
        Assert.Equal(MiniMaxRegion.Auto, probed.Region);
        Assert.Equal("Đã kết nối MiniMax (Trung Quốc)", vm.MiniMaxKeyStatus);

        await vm.SelectUiLanguageAsync("en");
        Assert.Equal("Connected to MiniMax (China)", vm.MiniMaxKeyStatus);

        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        TranslationEndpoint saved = controller.CurrentSettings.Translation.Endpoint;
        Assert.Equal(RemoteTranslationPreset.MiniMax, saved.Preset);
        Assert.Equal(MiniMaxRegion.Auto, saved.Region);
        Assert.Equal(MiniMaxRegion.China, saved.ResolvedRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, saved.BaseUrl);
        Assert.True(secrets.Contains(SecretNames.MiniMaxApiKey));
    }

    [Fact]
    public async Task Setup_explicit_China_region_targets_China_endpoint_directly()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var tester = new ScriptedConnectionTester
        {
            Outcome = ConnectionTestState.Ok,
            ResolvedRegion = MiniMaxRegion.China,
        };
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();

        vm.SelectedMiniMaxRegionCode = nameof(MiniMaxRegion.China);
        await vm.TestMiniMaxKeyAsync("setup-china-key");

        ConnectionTestRequest probed = Assert.Single(tester.Requests);
        Assert.Equal(MiniMaxRegion.China, probed.Region);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, probed.BaseUrl);

        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        TranslationEndpoint saved = controller.CurrentSettings.Translation.Endpoint;
        Assert.Equal(MiniMaxRegion.China, saved.Region);
        Assert.Equal(MiniMaxRegion.China, saved.ResolvedRegion);
        Assert.False(saved.DualRegionConsentGiven);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, saved.BaseUrl);
    }

    [Fact]
    public async Task Setup_confirm_with_fresh_China_key_runs_Auto_probe_without_clicking_Test_first()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var tester = new ScriptedConnectionTester
        {
            Outcome = ConnectionTestState.Ok,
            ResolvedRegion = MiniMaxRegion.China,
        };
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();

        // User pastes a China key and clicks Confirm directly without clicking Test first.
        string? boxKey = "setup-direct-china-key";
        vm.TakeMiniMaxKey = () =>
        {
            string? k = boxKey;
            boxKey = null;
            return k;
        };
        vm.LicencesAccepted = true;

        await vm.ConfirmAndStartDownloadAsync();

        ConnectionTestRequest probed = Assert.Single(tester.Requests);
        Assert.Equal(MiniMaxRegion.Auto, probed.Region);
        Assert.True(probed.DualRegionConsentGiven);
        Assert.Equal("Đã kết nối MiniMax (Trung Quốc)", vm.MiniMaxKeyStatus);

        TranslationEndpoint saved = controller.CurrentSettings.Translation.Endpoint;
        Assert.Equal(RemoteTranslationPreset.MiniMax, saved.Preset);
        Assert.Equal(MiniMaxRegion.Auto, saved.Region);
        Assert.Equal(MiniMaxRegion.China, saved.ResolvedRegion);
        Assert.True(saved.DualRegionConsentGiven);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, saved.BaseUrl);
    }

    [Fact]
    public async Task Setup_confirm_with_fresh_key_still_finishes_when_offline_probe_fails()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var tester = new ScriptedConnectionTester
        {
            Outcome = ConnectionTestState.NetworkError,
        };
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();
        vm.TakeMiniMaxKey = () => "setup-offline-key";
        vm.LicencesAccepted = true;

        await vm.ConfirmAndStartDownloadAsync();

        Assert.Single(tester.Requests);
        Assert.Equal(TranslationProvider.OpenAiCompatible, controller.CurrentSettings.Translation.Provider);
        Assert.Equal(MiniMaxRegion.Auto, controller.CurrentSettings.Translation.Endpoint.Region);
        Assert.True(controller.CurrentSettings.Translation.Endpoint.DualRegionConsentGiven);
    }

    [Fact]
    public async Task Setup_changing_region_while_probe_is_delayed_discards_stale_China_result()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        var releaseDelayed = new TaskCompletionSource<ConnectionTestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tester = new ScriptedConnectionTester
        {
            Handler = (_, _) => releaseDelayed.Task,
        };
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();

        Task probeTask = vm.TestMiniMaxKeyAsync("setup-race-key");
        await tester.Started.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Region selector is disabled while testing.
        Assert.False(vm.CanSelectMiniMaxRegion);

        // Even if the selected region is changed programmatically while the old probe is still in flight,
        // the delayed China 200 result must be discarded and never appear beside International.
        vm.SelectedMiniMaxRegionCode = nameof(MiniMaxRegion.International);
        releaseDelayed.TrySetResult(new ConnectionTestOutcome(ConnectionTestState.Ok, MiniMaxRegion.China));
        await probeTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(vm.CanSelectMiniMaxRegion);
        Assert.Equal(MiniMaxRegion.International, vm.SelectedMiniMaxRegion);
        Assert.DoesNotContain("Trung Quốc", vm.MiniMaxKeyStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("China", vm.MiniMaxKeyStatus, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setup_reopened_with_cached_China_region_preserves_China_route_when_confirmed_offline(bool runOfflineTestFirst)
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var initialSettings = new AppSettings();
        initialSettings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        initialSettings.Translation.ConsentGiven = true;
        initialSettings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        initialSettings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        initialSettings.Translation.Endpoint.ResolvedRegion = MiniMaxRegion.China;
        initialSettings.Translation.Endpoint.DualRegionConsentGiven = true;
        initialSettings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxChinaBaseUrl;
        initialSettings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        initialSettings.Translation.Endpoint.UseDedicatedMiniMaxAccount = true;

        var controller = new FakeShellController(initialSettings);
        var transfer = new FakeModelTransferService();
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.MiniMaxApiKey, new Secret("existing-china-key"));
        var tester = new ScriptedConnectionTester
        {
            Outcome = ConnectionTestState.NetworkError,
        };

        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: secrets, connectionTester: tester);
        vm.ContinueFromLanguage();

        if (runOfflineTestFirst)
        {
            await vm.TestMiniMaxKeyAsync(null);
            Assert.Single(tester.Requests);
        }

        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        if (!runOfflineTestFirst)
        {
            Assert.Empty(tester.Requests);
        }

        TranslationEndpoint saved = controller.CurrentSettings.Translation.Endpoint;
        Assert.Equal(MiniMaxRegion.Auto, saved.Region);
        Assert.Equal(MiniMaxRegion.China, saved.ResolvedRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, saved.BaseUrl);
        Assert.True(saved.DualRegionConsentGiven);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Setup_skips_to_offline_with_or_without_the_skip_button_when_no_key_is_saved(bool skip)
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        using var vm = new SetupViewModel(catalog, transfer, controller, new Localizer(), new FakeModelLinkOpener(),
            new InlineUiDispatcher(), new ManualTimeProvider(), secrets: new InMemorySecretStore());
        vm.ContinueFromLanguage();
        vm.DownloadOfflineFallback = false;
        if (skip)
        {
            vm.SelectOfflineTranslation();
        }

        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        Assert.Contains("opus-mt-en-vi", transfer.DownloadCalls);
        Assert.Equal(TranslationProvider.Local, controller.CurrentSettings.Translation.Provider);
        Assert.Equal(CaptionMode.Dual, controller.CurrentSettings.Captions.Mode);
        Assert.False(controller.CurrentSettings.Translation.ConsentGiven);
    }

    [Fact]
    public async Task Fresh_setup_defaults_to_local_realtime_without_minimax_nudge()
    {
        var localizer = new Localizer();
        var secrets = new InMemorySecretStore();
        using var vm = new SetupViewModel(ModelCatalog.LoadFromJson(SampleCatalogJson), new FakeModelTransferService(),
            new FakeShellController(), localizer, new FakeModelLinkOpener(), new InlineUiDispatcher(), new ManualTimeProvider(),
            secrets: secrets, connectionTester: new ScriptedConnectionTester());
        vm.ContinueFromLanguage();

        Assert.True(vm.IsOfflineTranslationSelected);
        Assert.False(vm.IsMiniMaxSelected);
        Assert.False(vm.ShowOfflineHint);
        Assert.Equal(localizer["Translation", "Badge_RecommendedRealtime"], vm.RecommendedRealtimeBadgeLabel);
        Assert.Equal(localizer["Translation", "Badge_SlowNotRealtime"], vm.MiniMaxSecondaryBadgeLabel);
        Assert.Contains("chậm, không realtime", vm.MiniMaxSecondaryBadgeLabel, StringComparison.OrdinalIgnoreCase);

        await vm.SelectUiLanguageAsync("en");
        Assert.Contains("slow, not realtime", vm.MiniMaxSecondaryBadgeLabel, StringComparison.OrdinalIgnoreCase);
        string expectedStandardSkip = localizer.Format(SetupViewModel.ResourceArea, "Models_SkipMiniMax", localizer["Translation", "Offline_Standard"]);
        string expectedLightSkip = localizer.Format(SetupViewModel.ResourceArea, "Models_SkipMiniMax", localizer["Translation", "Offline_Light"]);
        Assert.True(
            string.Equals(vm.SkipMiniMaxLabel, expectedStandardSkip, StringComparison.Ordinal)
            || string.Equals(vm.SkipMiniMaxLabel, expectedLightSkip, StringComparison.Ordinal),
            $"Unexpected SkipMiniMaxLabel: '{vm.SkipMiniMaxLabel}'.");

        // Even after toggling between MiniMax and Local or saving a key, Local never shows an upgrade nudge.
        vm.SelectMiniMaxTranslation();
        Assert.False(vm.ShowOfflineHint);
        vm.SelectOfflineTranslation();
        Assert.False(vm.ShowOfflineHint);
        Assert.True(await vm.SaveMiniMaxKeyAsync("setup-test-key"));
        Assert.False(vm.ShowOfflineHint);
    }

    [Fact]
    public async Task Setup_key_test_cancels_after_ten_seconds_on_the_injected_clock()
    {
        var clock = new FakeTimerTimeProvider();
        var tester = new ScriptedConnectionTester { Hang = true };
        using var vm = new SetupViewModel(ModelCatalog.LoadFromJson(SampleCatalogJson), new FakeModelTransferService(),
            new FakeShellController(), new Localizer(), new FakeModelLinkOpener(), new InlineUiDispatcher(), clock,
            secrets: new InMemorySecretStore(), connectionTester: tester);
        vm.SelectMiniMaxTranslation();

        Task test = vm.TestMiniMaxKeyAsync("setup-test-key");
        await tester.Started.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(vm.IsTestingMiniMaxKey);
        Assert.Equal(1, clock.ActiveTimerCount);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(tester.LastToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        await test.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(vm.IsTestingMiniMaxKey);
        Assert.True(tester.LastToken.IsCancellationRequested);
    }

    [Fact]
    public async Task First_screen_provides_one_click_language_switch_and_zero_config_defaults()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        Assert.Equal(SetupStep.Language, vm.CurrentStep);
        Assert.True(vm.IsVietnameseUi);
        Assert.False(vm.IsEnglishUi);
        // A first run starts on the realtime path: English, with auto-detect one click away.
        Assert.Equal("en", vm.SelectedSourceLanguage);
        Assert.Contains(vm.SourceLanguages, language => language.Code == LanguageSettings.AutoDetect);
        Assert.Equal("vi", vm.SelectedTargetLanguage);
        Assert.Equal("whisper-small-q5_1", vm.SelectedSpeechModelId);
        Assert.Empty(transfer.DownloadCalls);

        // One-click switch to English on screen 1.
        await vm.SelectUiLanguageAsync("en");

        Assert.True(vm.IsEnglishUi);
        Assert.False(vm.IsVietnameseUi);
        Assert.Equal("en", localizer.CurrentCulture.TwoLetterISOLanguageName);
        Assert.Equal("en", controller.CurrentSettings.Ui.Language);
        Assert.Equal("Choose your languages", vm.LanguageHeading);

        // One-click switch back to Vietnamese.
        await vm.SelectUiLanguageAsync("vi");

        Assert.True(vm.IsVietnameseUi);
        Assert.Equal("vi", localizer.CurrentCulture.TwoLetterISOLanguageName);
        Assert.Equal("vi", controller.CurrentSettings.Ui.Language);
        Assert.Equal("Chọn ngôn ngữ của bạn", vm.LanguageHeading);
    }

    [Fact]
    public async Task Nothing_downloads_before_user_accepts_licences_and_confirms()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService { SharedEventLog = controller.EventLog };
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var time = new ManualTimeProvider();

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        vm.ContinueFromLanguage();

        Assert.Equal(SetupStep.Models, vm.CurrentStep);
        Assert.False(vm.LicencesAccepted);
        Assert.False(vm.CanConfirmDownload);
        Assert.Equal("266.3 MB", vm.TotalDownloadSizeText);
        Assert.Empty(transfer.DownloadCalls);

        // Calling confirm without licence acceptance must NOT download anything.
        await vm.ConfirmAndStartDownloadAsync();
        Assert.Equal(SetupStep.Models, vm.CurrentStep);
        Assert.Empty(transfer.DownloadCalls);
        Assert.Empty(controller.CurrentSettings.LicenceAcceptances);

        // Accept licences and confirm.
        vm.LicencesAccepted = true;
        Assert.True(vm.CanConfirmDownload);

        await vm.ConfirmAndStartDownloadAsync();

        Assert.Equal(["whisper-small-q5_1", "opus-mt-en-vi"], transfer.DownloadCalls);
        Assert.Equal(2, controller.CurrentSettings.LicenceAcceptances.Count);

        int settingsIdx = controller.EventLog.FindIndex(e => e.StartsWith("settings:update:", StringComparison.Ordinal));
        int firstDownloadIdx = controller.EventLog.FindIndex(e => e == "download:whisper-small-q5_1");
        Assert.True(settingsIdx >= 0 && firstDownloadIdx > settingsIdx, "Licence acceptance must be stored before download starts.");
    }

    [Fact]
    public async Task First_captions_wait_for_the_translation_pack_so_they_start_translated()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService { SharedEventLog = controller.EventLog };
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var time = new ManualTimeProvider();

        var translationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTranslation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        transfer.OnDownload("opus-mt-en-vi", async (entry, progress, ct) =>
        {
            long total = entry.TotalBytes;
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Starting, 0, total, 0, null));
            time.Advance(TimeSpan.FromMilliseconds(150));
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, total / 2, total, 8_000_000, TimeSpan.FromSeconds(4)));
            translationStarted.TrySetResult();
            await releaseTranslation.Task.WaitAsync(ct);
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Verifying, total, total, 0, TimeSpan.Zero));
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Completed, total, total, 8_000_000, TimeSpan.Zero));
            transfer.SetState(entry.Id, ModelInstallState.Verified);
        });

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;

        Task downloadFlow = vm.ConfirmAndStartDownloadAsync();
        await translationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // The speech model is ready, but the first captions wait for the pack the chosen languages need.
        Assert.True(vm.IsSpeechReady);
        Assert.False(vm.CaptionsStarted);
        Assert.Equal(0, controller.StartCallCount);
        Assert.Equal(SetupDownloadState.SpeechReadyTranslationDownloading, vm.DownloadState);
        Assert.True(vm.IsBackgroundTranslationDownloading);
        Assert.False(vm.CanContinueToListeningTest);

        releaseTranslation.TrySetResult();
        await downloadFlow.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(SetupDownloadState.Completed, vm.DownloadState);
        Assert.False(vm.IsBackgroundTranslationDownloading);
        Assert.True(vm.CaptionsStarted);
        Assert.True(vm.CanContinueToListeningTest);
        Assert.Equal(1, controller.StartCallCount);

        // Order: speech download, translation download, then the one start.
        int speechIdx = controller.EventLog.IndexOf("download:whisper-small-q5_1");
        int transIdx = controller.EventLog.IndexOf("download:opus-mt-en-vi");
        int startIdx = controller.EventLog.IndexOf("controller:start");
        Assert.True(speechIdx < transIdx && transIdx < startIdx, "Captions start once every model of the default path is installed.");

        // The persisted choice is explicit, so it is never migrated later.
        Assert.True(controller.CurrentSettings.Languages.SourceExplicit);
        Assert.Equal("en", controller.CurrentSettings.Languages.Source);
    }

    [Fact]
    public async Task Pausing_the_translation_pack_starts_source_captions_and_opens_the_listening_test()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var translationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transfer.OnDownload("opus-mt-en-vi", async (entry, progress, ct) =>
        {
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, entry.TotalBytes / 2, entry.TotalBytes, 8_000_000, TimeSpan.FromSeconds(4)));
            translationStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;
        Task flow = vm.ConfirmAndStartDownloadAsync();
        await translationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(vm.CanContinueToListeningTest);

        vm.PauseDownload();
        await flow.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(SetupDownloadState.Paused, vm.DownloadState);
        Assert.True(vm.IsSpeechReady);
        Assert.True(vm.CaptionsStarted);
        Assert.True(vm.CanContinueToListeningTest);
        Assert.Equal(1, controller.StartCallCount);
    }

    [Fact]
    public async Task A_translation_pack_that_fails_to_download_starts_source_captions()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        transfer.OnDownload("opus-mt-en-vi", (entry, _, _) =>
            throw new ModelDownloadException(ModelDownloadErrorKind.NetworkError, entry.Id, "offline"));
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        Assert.Equal(SetupDownloadState.Failed, vm.DownloadState);
        Assert.True(vm.IsSpeechReady);
        Assert.True(vm.CaptionsStarted);
        Assert.True(vm.CanContinueToListeningTest);
        Assert.Equal(1, controller.StartCallCount);
    }

    [Fact]
    public async Task Pause_resume_hash_failure_and_disk_full_each_expose_copy_and_action()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var time = new ManualTimeProvider();

        var pausedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int speechAttempt = 0;

        transfer.OnDownload("whisper-small-q5_1", async (entry, progress, ct) =>
        {
            speechAttempt++;
            long total = entry.TotalBytes;
            if (speechAttempt == 1)
            {
                time.Advance(TimeSpan.FromMilliseconds(150));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 40_000_000, total, 5_000_000, TimeSpan.FromSeconds(30)));
                pausedReady.TrySetResult();
                try
                {
                    await holdDownload.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    transfer.SetState(entry.Id, ModelInstallState.Partial, partialBytes: 40_000_000);
                    throw;
                }
            }
            else if (speechAttempt == 2)
            {
                throw new ModelDownloadException(ModelDownloadErrorKind.HashMismatch, entry.Id, "Bad SHA-256.");
            }
            else if (speechAttempt == 3)
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.DiskFull,
                    entry.Id,
                    "Disk full.",
                    requiredBytes: 206_000_000,
                    availableBytes: 50_000_000);
            }
            else
            {
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Verifying, total, total, 0, TimeSpan.Zero));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Completed, total, total, 10_000_000, TimeSpan.Zero));
                transfer.SetState(entry.Id, ModelInstallState.Verified);
            }
        });

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        vm.IncludeTranslation = false;
        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;

        // 1. Pause state
        Task first = vm.ConfirmAndStartDownloadAsync();
        await pausedReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(vm.CanPauseDownload);

        vm.PauseDownload();
        await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(SetupDownloadState.Paused, vm.DownloadState);
        Assert.True(vm.CanResumeOrRetryDownload);
        Assert.NotEmpty(vm.DownloadStatusLabel);
        Assert.NotEmpty(vm.DownloadDetailText);
        Assert.NotEmpty(vm.ResumeOrRetryLabel);

        // 2. Resume -> Hash failure -> Retry state
        await vm.ResumeOrRetryDownloadAsync();
        Assert.Equal(SetupDownloadState.Failed, vm.DownloadState);
        Assert.Equal(ModelDownloadErrorKind.HashMismatch, vm.LastDownloadErrorKind);
        Assert.True(vm.CanResumeOrRetryDownload);
        Assert.False(vm.ShowChooseSmallerModelAction);
        Assert.Contains("verification", vm.DownloadDetailText, StringComparison.OrdinalIgnoreCase);

        // 3. Retry -> Disk full -> Retry + Choose smaller model
        await vm.ResumeOrRetryDownloadAsync();
        Assert.Equal(SetupDownloadState.Failed, vm.DownloadState);
        Assert.Equal(ModelDownloadErrorKind.DiskFull, vm.LastDownloadErrorKind);
        Assert.True(vm.CanResumeOrRetryDownload);
        Assert.True(vm.ShowChooseSmallerModelAction);
        Assert.Contains("206.0 MB", vm.DownloadDetailText, StringComparison.Ordinal);

        // 4. Retry -> Completes and triggers controller start without restart
        await vm.ResumeOrRetryDownloadAsync();
        Assert.Equal(SetupDownloadState.Completed, vm.DownloadState);
        Assert.True(vm.IsSpeechReady);
        Assert.Equal(1, controller.StartCallCount);
    }

    [Fact]
    public async Task Unpublished_translation_pack_is_skipped_with_clear_copy_without_crashing()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.SelectedSourceLanguage = "ja";
        vm.SelectedTargetLanguage = "vi";
        vm.ContinueFromLanguage();

        // ja -> vi requires opus-mt-ja-en (Unpublished in sample) + opus-mt-en-vi (Published).
        Assert.True(vm.HasUnpublishedTranslationPacks);
        Assert.NotEmpty(vm.TranslationPlanNote);

        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();

        // Must never attempt to download the unpublished pack.
        Assert.DoesNotContain("opus-mt-ja-en", transfer.DownloadCalls);
        Assert.Contains("whisper-small-q5_1", transfer.DownloadCalls);
        Assert.Contains("opus-mt-en-vi", transfer.DownloadCalls);
        Assert.Equal(SetupDownloadState.Completed, vm.DownloadState);
    }

    [Fact]
    public async Task Listening_test_and_done_step_trigger_controller_start_and_display_live_captions()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        transfer.SetState("opus-mt-en-vi", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");

        bool closed = false;
        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider(),
            requestClose: () => closed = true);

        vm.ContinueFromLanguage();
        Assert.False(vm.NeedsDownload);
        Assert.True(vm.CanConfirmDownload);

        // Already installed -> skips download, starts controller immediately, lands on ListeningTest.
        await vm.ConfirmAndStartDownloadAsync();
        Assert.Equal(SetupStep.ListeningTest, vm.CurrentStep);
        Assert.Equal(1, controller.StartCallCount);
        Assert.Empty(transfer.DownloadCalls);

        // Feed a live presenter snapshot and verify listening test updates without polling.
        var presenterTime = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(new CaptionPresenterOptions(), presenterTime);
        controller.SetPresenter(presenter);
        presenter.UpdatePartial(new CaptionPartialUpdate(1, "Hello world", "live", "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(1, "Xin chào thế giới", IsFinal: true));

        Assert.True(vm.HasLivePreviewText);
        Assert.Contains("Hello world", vm.PreviewSourceLine, StringComparison.Ordinal);
        Assert.Contains("Xin chào thế giới", vm.PreviewTranslationLine, StringComparison.Ordinal);

        await vm.ContinueToDoneAsync();
        Assert.Equal(SetupStep.Done, vm.CurrentStep);

        vm.FinishSetup();
        Assert.True(closed);
    }

    [Fact]
    public async Task Setup_coordinator_is_lazy_and_hosted_service_wires_tray_and_first_run_cleanly()
    {
        int hostCreations = 0;
        int vmDisposals = 0;
        FakeSetupWindowHost? currentHost = null;

        using var coordinator = new SetupCoordinator(
            new InlineUiDispatcher(),
            () =>
            {
                hostCreations++;
                currentHost = new FakeSetupWindowHost(() => vmDisposals++);
                return currentHost;
            });

        // Lazy: zero window created on construction.
        Assert.Equal(0, hostCreations);
        Assert.False(coordinator.IsOpen);

        var trayNav = new TrayNavigationService();
        var controllerReady = new FakeShellController(initialStatus: AppStatus.Off);
        var contextNormal = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(Path.GetTempPath(), dataDirOverride: Path.GetTempPath()),
            "0.1.0");

        using var hostedWhenReady = new SetupHostedService(
            controllerReady,
            trayNav,
            coordinator,
            contextNormal,
            isInteractive: () => true);

        await hostedWhenReady.StartAsync(TestContext.Current.CancellationToken);

        // Models already installed -> Setup window is NOT created on startup!
        Assert.Equal(0, hostCreations);
        Assert.True(trayNav.CanNavigate(TrayNavigationTarget.Setup));

        // Clicking Tray Setup opens Setup lazily.
        Assert.True(trayNav.RequestNavigation(TrayNavigationTarget.Setup));
        Assert.Equal(1, hostCreations);
        Assert.True(coordinator.IsOpen);

        // Closing Setup disposes its resources and clears reference.
        currentHost!.SimulateUserClose();
        Assert.False(coordinator.IsOpen);
        Assert.Equal(1, vmDisposals);

        // Stopping unregisters the tray handler cleanly.
        await hostedWhenReady.StopAsync(TestContext.Current.CancellationToken);
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Setup));

        // First run with SetupRequired auto-opens Setup once using a fresh coordinator.
        int firstRunHostCreations = 0;
        FakeSetupWindowHost? firstRunHost = null;
        using var firstRunCoordinator = new SetupCoordinator(
            new InlineUiDispatcher(),
            () =>
            {
                firstRunHostCreations++;
                firstRunHost = new FakeSetupWindowHost(() => { });
                return firstRunHost;
            });

        var controllerFirstRun = new FakeShellController(initialStatus: AppStatus.SetupRequired);
        using var hostedFirstRun = new SetupHostedService(
            controllerFirstRun,
            trayNav,
            firstRunCoordinator,
            contextNormal,
            isInteractive: () => true);

        await hostedFirstRun.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, firstRunHostCreations);
        Assert.True(firstRunCoordinator.IsOpen);

        await hostedFirstRun.StopAsync(TestContext.Current.CancellationToken);
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Setup));
        Assert.False(firstRunCoordinator.IsOpen);
    }

    [Fact]
    public async Task Closing_setup_while_background_translation_downloads_hands_off_to_controller()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var time = new ManualTimeProvider();

        var translationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdTranslation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        transfer.OnDownload("opus-mt-en-vi", async (entry, progress, ct) =>
        {
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 10_000_000, entry.TotalBytes, 5_000_000, TimeSpan.FromSeconds(10)));
            translationStarted.TrySetResult();
            await holdTranslation.Task.WaitAsync(ct);
        });

        bool handedOff = false;
        var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time,
            handoffBackgroundDownload: () => handedOff = true);

        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;

        Task flow = vm.ConfirmAndStartDownloadAsync();
        await translationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // User finishes/closes setup after speech is ready while translation is still downloading.
        vm.Dispose();
        await flow.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(handedOff);
    }

    [Fact]
    public void Disposed_setup_view_models_are_garbage_collected_across_repeated_open_close_cycles()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        var linkOpener = new FakeModelLinkOpener();
        var dispatcher = new InlineUiDispatcher();
        var time = new ManualTimeProvider();
        using var presenter = new CaptionPresenter(new CaptionPresenterOptions(), time);
        controller.SetPresenter(presenter);

        const int cycles = 20;
        var weakRefs = new List<WeakReference<SetupViewModel>>(cycles);
        for (int i = 0; i < cycles; i++)
        {
            weakRefs.Add(CreateAndDisposeSetup(catalog, transfer, controller, localizer, linkOpener, dispatcher, time));
        }

        ForceFullCollection();

        int stillAlive = weakRefs.Count(w => w.TryGetTarget(out _));
        Assert.Equal(0, stillAlive);
    }

    [Fact]
    public async Task Switching_from_installed_models_or_another_model_to_unaccepted_download_resets_licence_checkbox()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        transfer.SetState("opus-mt-en-vi", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        // Scenario 1 (r1 M1 repro): all default models already installed -> NeedsDownload == false.
        vm.ContinueFromLanguage();
        Assert.False(vm.NeedsDownload);
        Assert.True(vm.LicencesAccepted);
        Assert.True(vm.CanConfirmDownload);

        // User switches to uninstalled whisper-tiny -> checkbox MUST reset to unticked until explicit consent.
        vm.SelectSpeechModel("whisper-tiny");
        Assert.True(vm.NeedsDownload);
        Assert.False(vm.LicencesAccepted);
        Assert.False(vm.CanConfirmDownload);

        // Calling ConfirmAndStartDownloadAsync before ticking must do nothing.
        await vm.ConfirmAndStartDownloadAsync();
        Assert.Equal(SetupStep.Models, vm.CurrentStep);
        Assert.Empty(transfer.DownloadCalls);
        Assert.Empty(controller.CurrentSettings.LicenceAcceptances);

        // Scenario 2: tick for whisper-tiny, then switch back to uninstalled whisper-small-q5_1 -> resets again.
        transfer.SetState("whisper-small-q5_1", ModelInstallState.NotInstalled);
        vm.LicencesAccepted = true;
        Assert.True(vm.CanConfirmDownload);

        vm.SelectSpeechModel("whisper-small-q5_1");
        Assert.False(vm.LicencesAccepted);
        Assert.False(vm.CanConfirmDownload);

        // Explicitly tick for whisper-small-q5_1 -> now downloads cleanly and records acceptance ONLY for downloaded model.
        vm.LicencesAccepted = true;
        await vm.ConfirmAndStartDownloadAsync();
        Assert.Single(transfer.DownloadCalls, "whisper-small-q5_1");
        Assert.Single(controller.CurrentSettings.LicenceAcceptances);
        Assert.Equal("whisper-small-q5_1", controller.CurrentSettings.LicenceAcceptances[0].ModelId);
    }

    [Fact]
    public async Task Continuing_with_already_installed_models_does_not_record_unshown_licence_acceptances()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        transfer.SetState("opus-mt-en-vi", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.ContinueFromLanguage();
        Assert.False(vm.NeedsDownload);

        await vm.ConfirmAndStartDownloadAsync();
        Assert.Equal(SetupStep.ListeningTest, vm.CurrentStep);
        Assert.Empty(transfer.DownloadCalls);
        Assert.Empty(controller.CurrentSettings.LicenceAcceptances);
    }

    [Fact]
    public async Task Immediate_retry_inside_failed_state_notification_is_never_inert()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        int attempts = 0;
        transfer.OnDownload("whisper-small-q5_1", (entry, progress, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new ModelDownloadException(ModelDownloadErrorKind.HashMismatch, entry.Id, "Bad hash.");
            }

            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Completed, entry.TotalBytes, entry.TotalBytes, 0, TimeSpan.Zero));
            transfer.SetState(entry.Id, ModelInstallState.Verified);
            return Task.CompletedTask;
        });

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.IncludeTranslation = false;
        vm.ContinueFromLanguage();
        vm.LicencesAccepted = true;

        Task? immediateRetryTask = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SetupViewModel.DownloadState)
                && vm.DownloadState == SetupDownloadState.Failed
                && immediateRetryTask is null)
            {
                immediateRetryTask = vm.ResumeOrRetryDownloadAsync();
            }
        };

        await vm.ConfirmAndStartDownloadAsync();
        Assert.NotNull(immediateRetryTask);
        await immediateRetryTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, attempts);
        Assert.Equal(SetupDownloadState.Completed, vm.DownloadState);
        Assert.True(vm.IsSpeechReady);
    }

    [Fact]
    public async Task Shutdown_skips_background_download_handoff_while_user_close_runs_handoff()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        var translationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdTranslation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transfer.OnDownload("opus-mt-en-vi", async (entry, progress, ct) =>
        {
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 10_000_000, entry.TotalBytes, 5_000_000, TimeSpan.FromSeconds(10)));
            translationStarted.TrySetResult();
            await holdTranslation.Task.WaitAsync(ct);
        });

        int handoffCalls = 0;
        SetupCoordinator? coordinator = null;
        SetupViewModel? activeVm = null;
        coordinator = new SetupCoordinator(
            new InlineUiDispatcher(),
            () =>
            {
                activeVm = new SetupViewModel(
                    catalog,
                    transfer,
                    controller,
                    localizer,
                    new FakeModelLinkOpener(),
                    new InlineUiDispatcher(),
                    new ManualTimeProvider(),
                    handoffBackgroundDownload: () =>
                    {
                        if (coordinator is null || coordinator.IsShuttingDown)
                        {
                            return;
                        }

                        handoffCalls++;
                    });
                return new FakeSetupWindowHost(() => activeVm.Dispose());
            });

        coordinator.Show();
        Assert.NotNull(activeVm);
        activeVm!.ContinueFromLanguage();
        activeVm.LicencesAccepted = true;

        Task flow = activeVm.ConfirmAndStartDownloadAsync();
        await translationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // App exit calls Shutdown(): must NOT hand off a new download to AppController.
        coordinator.Shutdown();
        await flow.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(coordinator.IsShuttingDown);
        Assert.Equal(0, handoffCalls);
        coordinator.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SetupViewModel> CreateAndDisposeSetup(
        ModelCatalog catalog,
        FakeModelTransferService transfer,
        FakeShellController controller,
        Localizer localizer,
        FakeModelLinkOpener linkOpener,
        InlineUiDispatcher dispatcher,
        ManualTimeProvider time)
    {
        var vm = new SetupViewModel(catalog, transfer, controller, localizer, linkOpener, dispatcher, time);
        vm.ContinueFromLanguage();
        var weak = new WeakReference<SetupViewModel>(vm);
        vm.Dispose();
        return weak;
    }

    private static void ForceFullCollection()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    [Fact]
    public void Setup_sizes_update_in_vi_and_en_and_ignore_stale_culture_versions()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJson);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        vm.ContinueFromLanguage();
        Assert.Equal("266.3 MB", vm.TotalDownloadSizeText);

        localizer.SetCulture("vi");
        Assert.Equal("266,3 MB", vm.TotalDownloadSizeText);
        long latest = vm.AppliedCultureVersion;

        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), latest - 1));
        Assert.Equal(latest, vm.AppliedCultureVersion);
        Assert.Equal("266,3 MB", vm.TotalDownloadSizeText);
    }

    private sealed class FakeSetupWindowHost(Action onDisposed) : ISetupWindowHost
    {
        public bool IsVisible { get; private set; }

        public event EventHandler? Closed;

        public void Show() => IsVisible = true;

        public void Activate() => IsVisible = true;

        public void Close()
        {
            if (IsVisible)
            {
                IsVisible = false;
                onDisposed();
                Closed?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SimulateUserClose() => Close();
    }
}
