using System.Globalization;
using System.IO;
using System.Xml.Linq;
using SubFloat.App.Features.CaptionSettings;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;
using CaptionSettingsModel = SubFloat.Core.Settings.CaptionSettings;

namespace SubFloat.App.Tests.CaptionSettings;

public sealed class CaptionSettingsViewModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class FakeFontCatalogProvider : IFontCatalogProvider
    {
        private static readonly CaptionFontEntry[] Fonts =
        [
            new CaptionFontEntry("Be Vietnam Pro", IsBundledDefault: true, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry("Segoe UI", IsBundledDefault: false, HasVerifiedVietnameseCoverage: true),
            new CaptionFontEntry("Arial", IsBundledDefault: false, HasVerifiedVietnameseCoverage: false),
        ];

        public IReadOnlyList<CaptionFontEntry> GetAvailableFonts() => Fonts;

        public bool HasVerifiedVietnameseCoverage(string familyName) =>
            Fonts.Any(f => string.Equals(f.FamilyName, familyName, StringComparison.OrdinalIgnoreCase) && f.HasVerifiedVietnameseCoverage);
    }

    [Fact]
    public async Task Settings_changes_persist_and_update_controller_and_preview_immediately()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        Assert.Equal(CaptionMode.Dual, vm.Mode);
        Assert.Equal("Be Vietnam Pro", vm.FontFamily);
        Assert.Equal(28.0, vm.FontSize);
        Assert.Equal(0.72, vm.PlateOpacity, precision: 2);
        Assert.True(vm.Outline);
        Assert.Equal(OverlayPreset.BottomCenter, vm.PositionPreset);

        await vm.SetModeAsync(CaptionMode.Translation);
        await vm.SetFontFamilyAsync("Segoe UI");
        await vm.SetFontSizeAsync(36.0);
        await vm.SetPlateOpacityAsync(0.80);
        await vm.SetOutlineAsync(false);
        await vm.SetPositionPresetAsync(OverlayPreset.TopRight);

        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal(CaptionMode.Translation, saved.Captions.Mode);
        Assert.Equal("Segoe UI", saved.Captions.FontFamily);
        Assert.Equal(36.0, saved.Captions.FontSize);
        Assert.Equal(0.80, saved.Captions.PlateOpacity, precision: 2);
        Assert.False(saved.Captions.Outline);
        Assert.Equal(OverlayPreset.TopRight, saved.Overlay.Preset);

        // Controller state (which drives the live overlay) reflects the mode change immediately.
        Assert.Equal(CaptionMode.Translation, controller.State.Mode);

        // Preview render style reflects every change immediately.
        Assert.Equal(CaptionMode.Translation, vm.PreviewStyle.Mode);
        Assert.Equal("Segoe UI", vm.PreviewStyle.FontFamily);
        Assert.Equal(36.0, vm.PreviewStyle.TranslationFontSize);
        Assert.Equal(28.8, vm.PreviewStyle.SourceFontSize, precision: 1);
        Assert.Equal(0.80, vm.PreviewStyle.PlateOpacity, precision: 2);
        Assert.False(vm.PreviewStyle.EffectiveOutline);
    }

    [Theory]
    [InlineData(0.72, false, false, false)]
    [InlineData(0.70, false, false, false)]
    [InlineData(0.69, false, true, true)]
    [InlineData(0.50, false, true, true)]
    [InlineData(0.00, false, true, true)]
    [InlineData(0.50, true, true, true)]
    public async Task Plate_opacity_below_0_70_shows_forced_outline_note_and_forces_effective_outline(
        double plateOpacity,
        bool outlineSetting,
        bool expectedNoticeVisible,
        bool expectedEffectiveOutline)
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        await vm.SetOutlineAsync(outlineSetting);
        await vm.SetPlateOpacityAsync(plateOpacity);

        Assert.Equal(expectedNoticeVisible, vm.IsForcedOutlineNoticeVisible);
        Assert.Equal(expectedEffectiveOutline, vm.EffectiveOutline);
        Assert.Equal(expectedEffectiveOutline, vm.PreviewStyle.EffectiveOutline);
        Assert.Equal(expectedNoticeVisible, vm.PreviewStyle.IsOutlineForced);

        if (expectedNoticeVisible)
        {
            Assert.False(string.IsNullOrWhiteSpace(vm.ForcedOutlineNoticeText));
        }
    }

    [Fact]
    public async Task Preview_uses_core_caption_presenter_and_matches_overlay_slot_contract()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        // Dual mode reserves 2 source + 2 translation = 4 slots.
        Assert.Equal(CaptionMode.Dual, vm.PreviewSnapshot.Mode);
        Assert.Equal(2, vm.PreviewSnapshot.SourceLines.Length);
        Assert.Equal(2, vm.PreviewSnapshot.TranslationLines.Length);
        Assert.Equal(4, vm.PreviewSnapshot.TotalSlotCount);
        Assert.True(vm.PreviewSnapshot.HasVisibleText);

        // Source mode reserves 2 source + 0 translation = 2 slots.
        await vm.SetModeAsync(CaptionMode.Source);
        Assert.Equal(CaptionMode.Source, vm.PreviewSnapshot.Mode);
        Assert.Equal(2, vm.PreviewSnapshot.SourceLines.Length);
        Assert.Empty(vm.PreviewSnapshot.TranslationLines);
        Assert.Equal(2, vm.PreviewSnapshot.TotalSlotCount);

        // Translation mode reserves 0 source + 2 translation = 2 slots.
        await vm.SetModeAsync(CaptionMode.Translation);
        Assert.Equal(CaptionMode.Translation, vm.PreviewSnapshot.Mode);
        Assert.Empty(vm.PreviewSnapshot.SourceLines);
        Assert.Equal(2, vm.PreviewSnapshot.TranslationLines.Length);
        Assert.Equal(2, vm.PreviewSnapshot.TotalSlotCount);

        // Verify the view XAML hosts the shared CaptionPreviewRenderer control.
        string viewXamlPath = Path.Combine(DesignTestPaths.AppRoot, "Features", "CaptionSettings", "CaptionSettingsView.xaml");
        Assert.True(File.Exists(viewXamlPath), $"Expected CaptionSettingsView.xaml at {viewXamlPath}");
        XDocument doc = XDocument.Parse(File.ReadAllText(viewXamlPath));
        Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "CaptionPreviewRenderer");
    }

    [Fact]
    public async Task Rapid_slider_drag_coalesces_writes_and_never_jumps_thumb_back()
    {
        var savedSnapshots = new List<AppSettings>();
        var settingsStore = new RecordingSettingsStore(savedSnapshots);
        var catalog = ModelCatalog.LoadDefault();
        await using var appController = new AppController(
            settingsStore,
            new StubModelInventory(),
            catalog,
            new UnusedTranscriberFactory(),
            new UnusedTranslatorFactory(),
            new UnusedAudioSourceFactory(),
            new UnusedPipelineFactory());
        using var adapter = new AppControllerAdapter(appController);
        await adapter.InitializeAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        int savesBefore = savedSnapshots.Count;

        var localizer = new Localizer();
        var dispatcher = new QueuedUiDispatcher();
        using var vm = new CaptionSettingsViewModel(adapter, localizer, new FakeFontCatalogProvider(), dispatcher, TimeProvider.System);
        dispatcher.Pump();

        var regressions = new List<(double User, double Shown)>();
        double lastUserValue = 0;
        for (double v = 30; v <= 64; v += 2)
        {
            vm.FontSize = v;
            lastUserValue = v;
            await Task.Delay(1, TestContext.Current.CancellationToken);
            dispatcher.Pump(() =>
            {
                if (vm.FontSize < lastUserValue)
                {
                    regressions.Add((lastUserValue, vm.FontSize));
                }
            });
        }

        // Wait past the 25 ms one-shot coalescing window so the final value flushes.
        await Task.Delay(80, TestContext.Current.CancellationToken);
        await adapter.GetSettingsAsync().WaitAsync(Bound, TestContext.Current.CancellationToken);
        dispatcher.Pump(() =>
        {
            if (vm.FontSize < lastUserValue)
            {
                regressions.Add((lastUserValue, vm.FontSize));
            }
        });

        int saves = savedSnapshots.Count - savesBefore;
        Assert.Equal(64.0, (await adapter.GetSettingsAsync()).Captions.FontSize);
        Assert.Equal(64.0, vm.FontSize);
        Assert.Empty(regressions);
        Assert.True(saves <= 2, $"Expected coalesced drag writes (<= 2), got {saves}.");
    }

    [Fact]
    public void Slider_drag_session_updates_preview_live_and_persists_once_on_release()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();
        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);

        vm.BeginSliderDrag();
        for (double v = 30; v <= 64; v += 2)
        {
            vm.FontSize = v;
            Assert.Equal(v, vm.PreviewStyle.TranslationFontSize);
        }

        Assert.Equal(0, controller.UpdateSettingsCount);

        vm.EndSliderDrag();
        Assert.Equal(1, controller.UpdateSettingsCount);
        Assert.Equal(64.0, controller.CurrentSettings.Captions.FontSize);
    }

    [Fact]
    public void Stale_settings_notification_never_overwrites_newer_local_value()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var vm = new CaptionSettingsViewModel(controller, localizer, new FakeFontCatalogProvider(), new InlineUiDispatcher(), TimeProvider.System);

        AppSettings stale = controller.CurrentSettings;
        stale.Captions.FontSize = 30;
        long staleVersion = controller.SettingsVersion;

        vm.FontSize = 40;
        Assert.Equal(40.0, controller.CurrentSettings.Captions.FontSize);

        // Simulate a late/stale snapshot with an older version arriving after the user's write.
        controller.PublishSettingsSnapshot(staleVersion, stale);

        Assert.Equal(40.0, controller.CurrentSettings.Captions.FontSize);
        Assert.Equal(40.0, vm.FontSize);
    }

    [Fact]
    public async Task Reset_defaults_restores_spec_caption_settings()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        await vm.SetModeAsync(CaptionMode.Source);
        await vm.SetFontSizeAsync(48.0);
        await vm.SetPlateOpacityAsync(0.30);
        await vm.SetOutlineAsync(false);
        await vm.SetPositionPresetAsync(OverlayPreset.TopLeft);

        await vm.ResetDefaultsAsync();

        Assert.Equal(CaptionMode.Dual, vm.Mode);
        Assert.Equal("Be Vietnam Pro", vm.FontFamily);
        Assert.Equal(28.0, vm.FontSize);
        Assert.Equal(0.72, vm.PlateOpacity, precision: 2);
        Assert.True(vm.Outline);
        Assert.False(vm.IsForcedOutlineNoticeVisible);
        Assert.Equal(OverlayPreset.BottomCenter, vm.PositionPreset);
    }

    [Fact]
    public async Task Custom_position_preset_sets_notice_until_user_picks_a_named_preset()
    {
        var initial = new AppSettings();
        initial.Overlay.Preset = OverlayPreset.Custom;
        var localizer = new Localizer();
        var controller = new FakeShellController(initial);
        var fonts = new FakeFontCatalogProvider();

        using var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        Assert.True(vm.IsCustomPresetActive);
        Assert.Equal(7, vm.PositionPresets.Count);

        await vm.SetPositionPresetAsync(OverlayPreset.Center);
        Assert.False(vm.IsCustomPresetActive);
        Assert.Equal(OverlayPreset.Center, vm.PositionPreset);
    }

    [Fact]
    public void Render_style_scales_source_font_and_outline_thickness_per_spec()
    {
        var settings = new CaptionSettingsModel
        {
            Mode = CaptionMode.Dual,
            FontFamily = "Be Vietnam Pro",
            FontSize = 28,
            PlateOpacity = 0.72,
            Outline = true,
            MaxLines = 2,
        };

        CaptionRenderStyle style = CaptionRenderStyle.FromSettings(settings);
        Assert.Equal(28.0, style.TranslationFontSize);
        Assert.Equal(22.4, style.SourceFontSize, precision: 1);
        Assert.Equal(2.0, style.OutlineThickness, precision: 2);
        Assert.Equal(0.60, style.UnstableTailOpacity, precision: 2);
        Assert.True(style.EffectiveOutline);
        Assert.False(style.IsOutlineForced);

        settings.FontSize = 56;
        settings.PlateOpacity = 0.40;
        settings.Outline = false;
        CaptionRenderStyle large = CaptionRenderStyle.FromSettings(settings);
        Assert.Equal(56.0, large.TranslationFontSize);
        Assert.Equal(44.8, large.SourceFontSize, precision: 1);
        Assert.Equal(4.0, large.OutlineThickness, precision: 2);
        Assert.True(large.EffectiveOutline);
        Assert.True(large.IsOutlineForced);
    }

    [Fact]
    public async Task Out_of_order_culture_updates_are_ignored_and_dispose_unsubscribes()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var fonts = new FakeFontCatalogProvider();

        var vm = new CaptionSettingsViewModel(controller, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        localizer.SetCulture("en"); // version 1
        Assert.Equal("Captions", vm.PageHeading);

        localizer.SetCulture("vi"); // version 2
        Assert.Equal("Phụ đề", vm.PageHeading);

        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 1));
        Assert.Equal("Phụ đề", vm.PageHeading);

        vm.Dispose();
        await controller.UpdateSettingsAsync(s => s.Captions.FontSize = 44);
        Assert.Equal(28.0, vm.FontSize);
    }

    [Fact]
    public async Task Real_app_controller_adapter_persists_caption_changes_and_updates_state()
    {
        var savedSnapshots = new List<AppSettings>();
        var settingsStore = new RecordingSettingsStore(savedSnapshots);
        var catalog = ModelCatalog.LoadDefault();
        await using var appController = new AppController(
            settingsStore,
            new StubModelInventory(),
            catalog,
            new UnusedTranscriberFactory(),
            new UnusedTranslatorFactory(),
            new UnusedAudioSourceFactory(),
            new UnusedPipelineFactory());
        using var adapter = new AppControllerAdapter(appController);
        await adapter.InitializeAsync();

        var localizer = new Localizer();
        var fonts = new FakeFontCatalogProvider();
        using var vm = new CaptionSettingsViewModel(adapter, localizer, fonts, new InlineUiDispatcher(), TimeProvider.System);
        await vm.LoadAsync();

        await vm.SetModeAsync(CaptionMode.Source);
        await vm.SetPlateOpacityAsync(0.65);

        Assert.NotEmpty(savedSnapshots);
        AppSettings lastSaved = savedSnapshots[^1];
        Assert.Equal(CaptionMode.Source, lastSaved.Captions.Mode);
        Assert.Equal(0.65, lastSaved.Captions.PlateOpacity, precision: 2);
        Assert.Equal(CaptionMode.Source, appController.State.Mode);
        Assert.True(vm.IsForcedOutlineNoticeVisible);
    }

    private sealed class RecordingSettingsStore(List<AppSettings> saved) : IControllerSettings
    {
        private readonly Lock _gate = new();

        public AppSettings Load() => new();

        public void Save(AppSettings settings)
        {
            AppSettings copy = SettingsJson.Deserialize(SettingsJson.Serialize(settings));
            lock (_gate)
            {
                saved.Add(copy);
            }
        }
    }

    private sealed class StubModelInventory : IModelInventory
    {
        public ModelReadiness GetReadiness(string modelId) => ModelReadiness.Ready;

        public Task DownloadAsync(string modelId, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void Delete(string modelId)
        {
        }
    }

    private sealed class UnusedTranscriberFactory : ITranscriberFactory
    {
        public Task<LoadedTranscriber> LoadAsync(string modelId, ComputeSettings compute, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedTranslatorFactory : ITranslatorFactory
    {
        public Task<LoadedTranslator> LoadAsync(TranslatorKind kind, AppSettings settings, string? sourceLanguage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedAudioSourceFactory : IAudioSourceFactory
    {
        public Core.Audio.IAudioSource Create(AudioSettings audio) => throw new NotSupportedException();

        public AppIssueCode Classify(Exception failure) => AppIssueCode.AudioDeviceLost;
    }

    private sealed class UnusedPipelineFactory : ICaptionPipelineFactory
    {
        public ICaptionPipeline Create(
            Core.Transcription.ITranscriber transcriber,
            Core.Pipeline.CaptionPipelineOptions options,
            Core.Translation.Primitives.ITranslator? localTranslator,
            Core.Translation.Primitives.ITranslator? remoteTranslator,
            HistorySettings history) => throw new NotSupportedException();
    }
}
