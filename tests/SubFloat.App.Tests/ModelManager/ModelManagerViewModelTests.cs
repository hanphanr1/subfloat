using System.Globalization;
using System.Runtime.CompilerServices;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.ModelManager;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.ModelManager;

public sealed class ModelManagerViewModelTests
{
    private static readonly string SampleCatalogJsonWithUnpublished = """
        {
          "entries": [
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
              "id": "opus-mt-xx-yy",
              "role": "Translation",
              "publicationState": "Unpublished",
              "files": [],
              "upstreamSource": "Helsinki-NLP/opus-mt-xx-yy@0123456789abcdef0123456789abcdef01234567",
              "conversionNote": "Pending hosting.",
              "licence": "CC-BY-4.0",
              "licenceUrl": "https://spdx.org/licenses/CC-BY-4.0.html",
              "attribution": "OPUS-MT xx-yy",
              "isDefault": false
            }
          ]
        }
        """;

    [Fact]
    public void Size_formatter_formats_culture_aware_tabular_sizes_in_vi_and_en()
    {
        var en = CultureInfo.GetCultureInfo("en");
        var vi = CultureInfo.GetCultureInfo("vi");

        Assert.Equal("190.1 MB", ModelSizeFormatter.FormatBytes(190_085_487, en));
        Assert.Equal("190,1 MB", ModelSizeFormatter.FormatBytes(190_085_487, vi));
        Assert.Equal("1.12 GB", ModelSizeFormatter.FormatBytes(1_117_320_736, en));
        Assert.Equal("1,12 GB", ModelSizeFormatter.FormatBytes(1_117_320_736, vi));
        Assert.Equal("512 KB", ModelSizeFormatter.FormatBytes(512_000, en));
        Assert.Equal("0 B", ModelSizeFormatter.FormatBytes(0, vi));
        Assert.Equal("12.5 MB/s", ModelSizeFormatter.FormatSpeed(12_500_000, en));
        Assert.Equal("12,5 MB/s", ModelSizeFormatter.FormatSpeed(12_500_000, vi));
        Assert.Equal("0%", ModelSizeFormatter.FormatPercent(-0.2, en));
        Assert.Equal("50%", ModelSizeFormatter.FormatPercent(0.5, vi));
        Assert.Equal("100%", ModelSizeFormatter.FormatPercent(1.5, en));
    }

    [Fact]
    public void Lists_installed_and_available_models_and_handles_unpublished_packs_gracefully()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-tiny", ModelInstallState.Installed);
        var controller = new FakeShellController();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        Assert.Equal(2, vm.SpeechModels.Count);
        Assert.Equal(2, vm.TranslationPacks.Count);
        Assert.True(vm.IsActiveSpeechModelMissing);

        ModelItemViewModel tiny = vm.FindModel("whisper-tiny")!;
        Assert.Equal(ModelRowState.Installed, tiny.State);
        Assert.True(tiny.CanVerify);
        Assert.True(tiny.CanDelete);
        Assert.True(tiny.CanSelectAsActive);

        ModelItemViewModel unpublished = vm.FindModel("opus-mt-xx-yy")!;
        Assert.Equal(ModelRowState.NotPublished, unpublished.State);
        Assert.False(unpublished.CanRunPrimaryAction);
        Assert.NotEmpty(unpublished.StatusLabel);
        Assert.NotEmpty(unpublished.DetailText);
    }

    [Fact]
    public async Task Nothing_downloads_before_user_accepts_licence_and_acceptance_is_stored_before_download()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService { SharedEventLog = controller.EventLog };
        var localizer = new Localizer();
        localizer.SetCulture("en");
        var time = new ManualTimeProvider();

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        ModelItemViewModel item = vm.FindModel("whisper-small-q5_1")!;

        await vm.RequestDownloadAsync(item);

        // First click must prompt licence confirmation and make ZERO download calls.
        Assert.Equal(ModelRowState.AwaitingLicence, item.State);
        Assert.True(item.IsLicenceConfirmationVisible);
        Assert.Empty(transfer.DownloadCalls);
        Assert.Empty(controller.CurrentSettings.LicenceAcceptances);

        await vm.ConfirmLicenceAndDownloadAsync(item);

        Assert.Single(transfer.DownloadCalls, "whisper-small-q5_1");
        Assert.Equal(ModelRowState.Verified, item.State);
        Assert.Single(controller.CurrentSettings.LicenceAcceptances);
        Assert.Equal("whisper-small-q5_1", controller.CurrentSettings.LicenceAcceptances[0].ModelId);
        Assert.Equal("MIT", controller.CurrentSettings.LicenceAcceptances[0].Licence);
        Assert.Equal(time.GetUtcNow(), controller.CurrentSettings.LicenceAcceptances[0].AcceptedAt);

        // Acceptance settings save must happen strictly BEFORE the download call.
        int settingsIdx = controller.EventLog.FindIndex(e => e.StartsWith("settings:update:", StringComparison.Ordinal));
        int downloadIdx = controller.EventLog.FindIndex(e => e == "download:whisper-small-q5_1");
        Assert.True(settingsIdx >= 0 && downloadIdx > settingsIdx, "Licence acceptance must be persisted before download starts.");
    }

    [Fact]
    public async Task Download_reports_throttled_progress_and_pause_resume_preserves_partial()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var settings = new AppSettings();
        new LicenceAcceptanceStore(settings).RecordAcceptance(catalog.GetRequired("whisper-small-q5_1"));
        var controller = new FakeShellController(settings);
        var transfer = new FakeModelTransferService();
        var time = new ManualTimeProvider();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempt = 0;

        transfer.OnDownload("whisper-small-q5_1", async (entry, progress, ct) =>
        {
            attempt++;
            long total = entry.TotalBytes;
            if (attempt == 1)
            {
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Starting, 0, total, 0, null));
                time.Advance(TimeSpan.FromMilliseconds(150));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 50_000_000, total, 10_000_000, TimeSpan.FromSeconds(14)));
                started.TrySetResult();

                try
                {
                    await releaseFirst.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    transfer.SetState(entry.Id, ModelInstallState.Partial, partialBytes: 50_000_000);
                    throw;
                }
            }
            else
            {
                time.Advance(TimeSpan.FromMilliseconds(150));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 150_000_000, total, 20_000_000, TimeSpan.FromSeconds(2)));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Verifying, total, total, 0, TimeSpan.Zero));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Completed, total, total, 20_000_000, TimeSpan.Zero));
                transfer.SetState(entry.Id, ModelInstallState.Verified);
            }
        });

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        ModelItemViewModel item = vm.FindModel("whisper-small-q5_1")!;

        Task firstRun = vm.RequestDownloadAsync(item);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ModelRowState.Downloading, item.State);
        Assert.True(item.CanPause);
        Assert.Contains("50.0 MB", item.BytesProgressText, StringComparison.Ordinal);
        Assert.Contains("10.0 MB/s", item.SpeedEtaText, StringComparison.Ordinal);

        vm.PauseDownload(item);
        await firstRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ModelRowState.Paused, item.State);
        Assert.True(item.CanRunPrimaryAction);
        Assert.NotEmpty(item.PrimaryActionLabel);
        Assert.NotEmpty(item.DetailText);

        await vm.RequestDownloadAsync(item);

        Assert.Equal(2, attempt);
        Assert.Equal(ModelRowState.Verified, item.State);
        Assert.Equal(1.0, item.ProgressFraction);
    }

    [Fact]
    public async Task Hash_failure_and_disk_full_transition_to_actionable_retry_states()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var settings = new AppSettings();
        new LicenceAcceptanceStore(settings).RecordAcceptance(catalog.GetRequired("whisper-small-q5_1"));
        new LicenceAcceptanceStore(settings).RecordAcceptance(catalog.GetRequired("whisper-tiny"));
        var controller = new FakeShellController(settings);
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        transfer.OnDownload("whisper-small-q5_1", (_, _, _) =>
            throw new ModelDownloadException(ModelDownloadErrorKind.HashMismatch, "whisper-small-q5_1", "SHA-256 mismatch."));

        transfer.OnDownload("whisper-tiny", (_, _, _) =>
            throw new ModelDownloadException(
                ModelDownloadErrorKind.DiskFull,
                "whisper-tiny",
                "Disk full.",
                requiredBytes: 94_000_000,
                availableBytes: 12_000_000));

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel small = vm.FindModel("whisper-small-q5_1")!;
        await vm.RequestDownloadAsync(small);

        Assert.Equal(ModelRowState.Failed, small.State);
        Assert.Equal(ModelDownloadErrorKind.HashMismatch, small.LastErrorKind);
        Assert.Equal(ModelStatusSeverity.Error, small.Severity);
        Assert.True(small.CanRunPrimaryAction);
        Assert.Contains("Retry", small.PrimaryActionLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("verification", small.DetailText, StringComparison.OrdinalIgnoreCase);

        ModelItemViewModel tiny = vm.FindModel("whisper-tiny")!;
        await vm.RequestDownloadAsync(tiny);

        Assert.Equal(ModelRowState.Failed, tiny.State);
        Assert.Equal(ModelDownloadErrorKind.DiskFull, tiny.LastErrorKind);
        Assert.True(tiny.CanRunPrimaryAction);
        Assert.Contains("94.0 MB", tiny.DetailText, StringComparison.Ordinal);
        Assert.Contains("12.0 MB", tiny.DetailText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reverify_and_delete_update_state_and_stop_active_controller_when_deleting_active_model()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController(initialStatus: AppStatus.Listening);
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Installed);
        transfer.OnVerify("whisper-small-q5_1", (_, _) => Task.FromResult(ModelInstallState.Corrupt));
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel small = vm.FindModel("whisper-small-q5_1")!;
        Assert.Equal(ModelRowState.Installed, small.State);

        await vm.VerifyModelAsync(small);
        Assert.Equal(ModelRowState.Corrupt, small.State);
        Assert.True(small.CanRunPrimaryAction);

        vm.RequestDelete(small);
        Assert.Equal(ModelRowState.ConfirmDelete, small.State);
        Assert.True(small.IsDeleteConfirmationVisible);
        Assert.Empty(transfer.DeleteCalls);

        await vm.ConfirmDeleteAsync(small);
        Assert.Equal(1, controller.StopCallCount);
        Assert.Single(transfer.DeleteCalls, "whisper-small-q5_1");
        Assert.Equal(ModelRowState.NotInstalled, small.State);
    }

    [Fact]
    public void Stale_culture_notifications_are_ignored_and_newer_culture_updates_sizes_and_labels()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel small = vm.FindModel("whisper-small-q5_1")!;
        Assert.Equal("190.1 MB", small.SizeText);

        localizer.SetCulture("vi");
        Assert.Equal("190,1 MB", small.SizeText);
        long latestVersion = vm.AppliedCultureVersion;

        // Deliver a stale out-of-order English culture notification with lower version.
        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), latestVersion - 1));

        Assert.Equal(latestVersion, vm.AppliedCultureVersion);
        Assert.Equal("190,1 MB", small.SizeText);
    }

    [Fact]
    public async Task Selecting_installed_speech_model_updates_active_setting_and_badges()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-tiny", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel tiny = vm.FindModel("whisper-tiny")!;
        Assert.False(tiny.IsActive);
        Assert.True(tiny.CanSelectAsActive);

        await vm.SelectAsActiveSpeechModelAsync(tiny);

        Assert.Equal("whisper-tiny", controller.CurrentSettings.Asr.ModelId);
        Assert.True(tiny.IsActive);
        Assert.False(vm.IsActiveSpeechModelMissing);
    }

    [Fact]
    public async Task The_active_badge_follows_the_model_captions_run_on()
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = AsrModelAdvisor.StreamingEnglish;
        settings.Languages.Source = "vi";
        var controller = new FakeShellController(settings);
        var transfer = new FakeModelTransferService();
        transfer.SetState(AsrModelAdvisor.StreamingEnglish, ModelInstallState.Verified);
        transfer.SetState("whisper-tiny", ModelInstallState.Verified);
        transfer.SetState("whisper-small.en-q5_1", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");
        using var vm = new ModelManagerViewModel(
            ModelCatalog.LoadDefault(), transfer, controller, localizer, new FakeModelLinkOpener(), new InlineUiDispatcher(), new ManualTimeProvider());

        // The chosen English pack cannot caption Vietnamese: the installed Whisper model does, and carries the badge.
        Assert.Equal(["whisper-tiny"], vm.SpeechModels.Where(static m => m.IsActive).Select(static m => m.Id));
        Assert.False(vm.IsActiveSpeechModelMissing);

        await controller.UpdateSettingsAsync(static s => s.Languages.Source = "en");
        Assert.Equal([AsrModelAdvisor.StreamingEnglish], vm.SpeechModels.Where(static m => m.IsActive).Select(static m => m.Id));

        // A chosen Whisper model keeps the badge for English even with the pack installed.
        await controller.UpdateSettingsAsync(static s => s.Asr.ModelId = "whisper-small.en-q5_1");
        Assert.Equal(["whisper-small.en-q5_1"], vm.SpeechModels.Where(static m => m.IsActive).Select(static m => m.Id));
    }

    [Fact]
    public void Opening_invalid_or_failing_licence_link_surfaces_localized_error()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var opener = new FakeModelLinkOpener { ShouldSucceed = false };
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            new FakeModelTransferService(),
            new FakeShellController(),
            localizer,
            opener,
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel small = vm.FindModel("whisper-small-q5_1")!;
        vm.OpenLicence(small);

        Assert.True(vm.HasLinkError);
        Assert.NotEmpty(vm.LinkErrorMessage);

        opener.ShouldSucceed = true;
        vm.OpenLicence(small);

        Assert.False(vm.HasLinkError);
        Assert.Single(opener.OpenedUrls, small.LicenceUrl);
    }

    [Fact]
    public async Task Rapid_download_progress_ticks_are_throttled_while_phase_changes_always_deliver()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var settings = new AppSettings();
        new LicenceAcceptanceStore(settings).RecordAcceptance(catalog.GetRequired("whisper-tiny"));
        var controller = new FakeShellController(settings);
        var transfer = new FakeModelTransferService();
        var time = new ManualTimeProvider();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        transfer.OnDownload("whisper-tiny", (entry, progress, _) =>
        {
            long total = entry.TotalBytes;
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Starting, 0, total, 0, null));
            // 20 rapid ticks inside 20 ms -> only first Downloading tick should fire UI updates.
            for (int i = 1; i <= 20; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(1));
                progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, i * 1_000_000L, total, 10_000_000, TimeSpan.FromSeconds(5)));
            }

            // Advance past 100 ms throttle -> should deliver one more update.
            time.Advance(TimeSpan.FromMilliseconds(120));
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, 50_000_000, total, 10_000_000, TimeSpan.FromSeconds(2)));
            // Immediate phase transition to Verifying even with 0 ms elapsed -> must deliver!
            progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Verifying, total, total, 0, TimeSpan.Zero));
            transfer.SetState(entry.Id, ModelInstallState.Verified);
            return Task.CompletedTask;
        });

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            time);

        ModelItemViewModel tiny = vm.FindModel("whisper-tiny")!;
        int downloadingUpdates = 0;
        bool sawVerifying = false;
        tiny.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ModelItemViewModel.BytesProgressText) && tiny.State == ModelRowState.Downloading)
            {
                downloadingUpdates++;
            }

            if (args.PropertyName == nameof(ModelItemViewModel.State) && tiny.State == ModelRowState.Verifying)
            {
                sawVerifying = true;
            }
        };

        await vm.RequestDownloadAsync(tiny);

        Assert.True(downloadingUpdates <= 3, $"Expected throttled UI updates (<=3), got {downloadingUpdates}.");
        Assert.True(sawVerifying, "Phase transition to Verifying must never be dropped by throttling.");
        Assert.Equal(ModelRowState.Verified, tiny.State);
    }

    [Fact]
    public void Disposed_view_models_are_garbage_collected_across_repeated_visits()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController();
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        var linkOpener = new FakeModelLinkOpener();
        var dispatcher = new InlineUiDispatcher();
        var time = new ManualTimeProvider();

        const int visits = 20;
        var weakRefs = new List<WeakReference<ModelManagerViewModel>>(visits);
        for (int i = 0; i < visits; i++)
        {
            weakRefs.Add(CreateAndDisposeVisit(catalog, transfer, controller, localizer, linkOpener, dispatcher, time));
        }

        ForceFullCollection();

        int stillAlive = weakRefs.Count(w => w.TryGetTarget(out _));
        Assert.Equal(0, stillAlive);
    }

    [Fact]
    public async Task Deleting_in_use_translation_pack_warns_and_stops_active_controller_before_delete()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var controller = new FakeShellController(initialStatus: AppStatus.Listening);
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        transfer.SetState("opus-mt-en-vi", ModelInstallState.Verified);
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        ModelItemViewModel pack = vm.FindModel("opus-mt-en-vi")!;
        Assert.True(pack.IsRequiredForCurrentLanguages);

        vm.RequestDelete(pack);
        Assert.Equal(ModelRowState.ConfirmDelete, pack.State);
        Assert.Contains("current languages", pack.DeletePromptText, StringComparison.OrdinalIgnoreCase);

        await vm.ConfirmDeleteAsync(pack);
        Assert.Equal(1, controller.StopCallCount);
        Assert.Single(transfer.DeleteCalls, "opus-mt-en-vi");
        Assert.Equal(ModelRowState.NotInstalled, pack.State);
    }

    [Theory]
    [InlineData(false, OfflineTranslationModelAdvisor.LightPack)]
    [InlineData(true, OfflineTranslationModelAdvisor.StandardPack)]
    public void On_8gb_or_more_the_light_pack_stays_in_use_until_the_standard_pack_is_installed(bool standardInstalled, string inUse)
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var transfer = new FakeModelTransferService();
        transfer.SetState(OfflineTranslationModelAdvisor.LightPack, ModelInstallState.Verified);
        if (standardInstalled)
        {
            transfer.SetState(OfflineTranslationModelAdvisor.StandardPack, ModelInstallState.Verified);
        }

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            new FakeShellController(initialStatus: AppStatus.Listening),
            new Localizer(),
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider(),
            hardware: new HardwareProfile(16L * 1024 * 1024 * 1024, GpuProbeResult.Unknown));

        Assert.True(vm.FindModel(inUse)!.IsRequiredForCurrentLanguages);
        string other = inUse == OfflineTranslationModelAdvisor.LightPack
            ? OfflineTranslationModelAdvisor.StandardPack
            : OfflineTranslationModelAdvisor.LightPack;
        Assert.False(vm.FindModel(other)!.IsRequiredForCurrentLanguages);
    }

    [Fact]
    public async Task Immediate_retry_inside_failed_state_notification_is_never_inert()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var settings = new AppSettings();
        new LicenceAcceptanceStore(settings).RecordAcceptance(catalog.GetRequired("whisper-tiny"));
        var controller = new FakeShellController(settings);
        var transfer = new FakeModelTransferService();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        int attempts = 0;
        transfer.OnDownload("whisper-tiny", (entry, progress, _) =>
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

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        Assert.NotEmpty(vm.ProgressPauseHint);
        localizer.SetCulture("vi");
        Assert.NotEmpty(vm.ProgressPauseHint);

        ModelItemViewModel tiny = vm.FindModel("whisper-tiny")!;
        Task? immediateRetryTask = null;
        tiny.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModelItemViewModel.State) && tiny.State == ModelRowState.Failed && immediateRetryTask is null)
            {
                immediateRetryTask = vm.RequestDownloadAsync(tiny);
            }
        };

        await vm.RequestDownloadAsync(tiny);
        Assert.NotNull(immediateRetryTask);
        await immediateRetryTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, attempts);
        Assert.Equal(ModelRowState.Verified, tiny.State);
    }

    [Fact]
    public async Task Advanced_asr_threads_choices_persist_localize_and_sync_with_settings()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(SampleCatalogJsonWithUnpublished);
        var transfer = new FakeModelTransferService();
        var controller = new FakeShellController();
        var localizer = new Localizer();
        localizer.SetCulture("en");

        using var vm = new ModelManagerViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        Assert.Equal("Advanced", vm.AdvancedSectionTitle);
        Assert.Equal("ASR CPU threads", vm.AsrThreadsLabel);
        Assert.NotEmpty(vm.AsrThreadsHint);
        Assert.Equal([0, 1, 2, 3, 4], vm.AsrThreadChoices.Select(static c => c.Threads).ToArray());
        Assert.Equal("Auto", vm.AsrThreadChoices[0].Label);
        Assert.Equal(0, vm.SelectedAsrThreads);
        Assert.True(vm.AsrThreadChoices[0].IsSelected);

        await vm.SelectAsrThreadsAsync(2);
        Assert.Equal(2, vm.SelectedAsrThreads);
        Assert.Equal(2, controller.CurrentSettings.Asr.Threads);
        Assert.True(vm.AsrThreadChoices[2].IsSelected);
        Assert.False(vm.AsrThreadChoices[0].IsSelected);

        // Invalid values are ignored without mutating settings.
        await vm.SelectAsrThreadsAsync(9);
        Assert.Equal(2, vm.SelectedAsrThreads);
        Assert.Equal(2, controller.CurrentSettings.Asr.Threads);

        // External settings change updates the selection.
        await controller.UpdateSettingsAsync(static s => s.Asr.Threads = 4);
        Assert.Equal(4, vm.SelectedAsrThreads);
        Assert.True(vm.AsrThreadChoices[4].IsSelected);

        // Culture switch updates localized strings (en -> vi).
        localizer.SetCulture("vi");
        Assert.Equal("Nâng cao", vm.AdvancedSectionTitle);
        Assert.Equal("Tự động", vm.AsrThreadChoices[0].Label);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ModelManagerViewModel> CreateAndDisposeVisit(
        ModelCatalog catalog,
        FakeModelTransferService transfer,
        FakeShellController controller,
        Localizer localizer,
        FakeModelLinkOpener linkOpener,
        InlineUiDispatcher dispatcher,
        ManualTimeProvider time)
    {
        var vm = new ModelManagerViewModel(catalog, transfer, controller, localizer, linkOpener, dispatcher, time);
        vm.Refresh();
        var weak = new WeakReference<ModelManagerViewModel>(vm);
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
}
