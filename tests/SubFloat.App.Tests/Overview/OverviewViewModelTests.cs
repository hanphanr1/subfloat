using System.Globalization;
using System.IO;
using System.Xml.Linq;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overview;
using SubFloat.App.Features.Shell;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Metrics;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overview;

public sealed class OverviewViewModelTests
{
    private sealed class FakeLatencySource : ILatencyReadoutSource
    {
        public LatencySnapshot Current { get; private set; } = CreateEmptySnapshot();

        public event Action<LatencySnapshot>? Changed;

        public void Publish(LatencySnapshot snapshot)
        {
            Current = snapshot;
            Changed?.Invoke(snapshot);
        }

        public static LatencySnapshot CreateEmptySnapshot() => new(
            WindowSize: 50,
            OnsetToFirstPartial: LatencyStageSnapshot.Empty,
            OnsetToFinal: LatencyStageSnapshot.Empty,
            FinalToTranslation: LatencyStageSnapshot.Empty,
            OnsetToTranslation: LatencyStageSnapshot.Empty,
            TrackedSegmentCount: 0,
            EvictedSegmentCount: 0,
            IgnoredEventCount: 0);
    }

    [Theory]
    [InlineData(AppStatus.Off, TrayIconKind.Idle, OverviewStatusSeverity.Neutral)]
    [InlineData(AppStatus.SetupRequired, TrayIconKind.Warning, OverviewStatusSeverity.Warning)]
    [InlineData(AppStatus.Downloading, TrayIconKind.Loading, OverviewStatusSeverity.Live)]
    [InlineData(AppStatus.Loading, TrayIconKind.Loading, OverviewStatusSeverity.Live)]
    [InlineData(AppStatus.Listening, TrayIconKind.Listening, OverviewStatusSeverity.Live)]
    [InlineData(AppStatus.Silence, TrayIconKind.Idle, OverviewStatusSeverity.Neutral)]
    [InlineData(AppStatus.Paused, TrayIconKind.Paused, OverviewStatusSeverity.Neutral)]
    [InlineData(AppStatus.Slow, TrayIconKind.Warning, OverviewStatusSeverity.Warning)]
    [InlineData(AppStatus.Error, TrayIconKind.Error, OverviewStatusSeverity.Error)]
    public void Status_banner_maps_every_spec_state_to_shape_icon_and_localized_copy(
        AppStatus status,
        TrayIconKind expectedIcon,
        OverviewStatusSeverity expectedSeverity)
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        using var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        AppIssue? issue = status switch
        {
            AppStatus.SetupRequired => AppIssue.For(AppIssueCode.ModelMissing, "whisper-small-q5_1"),
            AppStatus.Slow => AppIssue.For(AppIssueCode.SlowDecoding, "whisper-tiny"),
            AppStatus.Error => AppIssue.For(AppIssueCode.AudioDeviceLost),
            _ => null,
        };

        DownloadStatus? download = status == AppStatus.Downloading
            ? new DownloadStatus("whisper-small-q5_1", 1, 2, ModelDownloadPhase.Downloading, 95_000_000, 190_000_000, 12_500_000, TimeSpan.FromSeconds(8))
            : null;

        var next = new AppState(
            Version: 1,
            Status: status,
            Issue: issue,
            TranslationIssue: null,
            Download: download,
            Mode: CaptionMode.Dual,
            OverlayVisible: true,
            OverlayLocked: true);

        localizedState.Apply(next);
        controller.PublishState(next);

        Assert.Equal(status, vm.Status);
        Assert.Equal(expectedIcon, vm.StatusIcon);
        Assert.Equal(expectedSeverity, vm.StatusSeverity);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusTitle));
        Assert.Equal(issue is not null, vm.HasIssue);
        Assert.Equal(status == AppStatus.Downloading, vm.IsDownloading);
        Assert.Equal(status == AppStatus.Loading, vm.IsLoading);
        Assert.Equal(status == AppStatus.Error, vm.CanCopyDiagnostics);
    }

    [Fact]
    public async Task Primary_fix_runs_controller_fix_or_falls_back_to_shell_navigation()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        using var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        // Controller-owned fix (UseSmallerModel -> returns true, no navigation needed).
        var slowState = new AppState(1, AppStatus.Slow, AppIssue.For(AppIssueCode.SlowDecoding, "whisper-tiny"), null, null, CaptionMode.Dual, true, true);
        localizedState.Apply(slowState);
        controller.PublishState(slowState);

        await vm.ExecutePrimaryFixAsync();
        Assert.True(controller.ExecutedFixes.TryDequeue(out AppFixAction firstFix));
        Assert.Equal(AppFixAction.UseSmallerModel, firstFix);
        Assert.Empty(navigator.NavigatedFixes);

        // Navigation-owned fix (ChooseAudioSource -> controller returns false, delegates to shell navigator).
        var audioError = new AppState(2, AppStatus.Error, AppIssue.For(AppIssueCode.AudioDeviceLost), null, null, CaptionMode.Dual, true, true);
        localizedState.Apply(audioError);
        controller.PublishState(audioError);

        await vm.ExecutePrimaryFixAsync();
        Assert.True(controller.ExecutedFixes.TryDequeue(out AppFixAction secondFix));
        Assert.Equal(AppFixAction.ChooseAudioSource, secondFix);
        Assert.Equal([AppFixAction.ChooseAudioSource], navigator.NavigatedFixes);
    }

    [Fact]
    public async Task Quick_controls_drive_controller_commands_and_reflect_state()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        using var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        await vm.StartOrResumeAsync();
        Assert.Equal(1, controller.StartCount);
        Assert.Equal(AppStatus.Listening, vm.Status);

        await vm.PauseAsync();
        Assert.Equal(1, controller.PauseCount);
        Assert.Equal(AppStatus.Paused, vm.Status);

        await vm.StartOrResumeAsync();
        Assert.Equal(1, controller.ResumeCount);
        Assert.Equal(AppStatus.Listening, vm.Status);

        await vm.SelectModeAsync(CaptionMode.Source);
        Assert.Equal(CaptionMode.Source, vm.SelectedMode);

        await vm.ToggleOverlayVisibleAsync();
        Assert.False(vm.IsOverlayVisible);

        await vm.ToggleOverlayLockedAsync();
        Assert.False(vm.IsOverlayLocked);

        await vm.StopAsync();
        Assert.Equal(1, controller.StopCount);
        Assert.Equal(AppStatus.Off, vm.Status);
    }

    [Fact]
    public void Latency_readout_formats_tabular_values_and_updates_reactively_from_empty_to_measured()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        using var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        Assert.False(vm.HasLatencySamples);
        Assert.Equal(4, vm.LatencyRows.Count);
        Assert.All(vm.LatencyRows, row =>
        {
            Assert.Equal(LatencyReadoutFormatter.EmptyPlaceholder, row.P50Text);
            Assert.Equal(LatencyReadoutFormatter.EmptyPlaceholder, row.P95Text);
            Assert.Equal(LatencyReadoutFormatter.EmptyPlaceholder, row.LastText);
        });

        var measured = new LatencySnapshot(
            WindowSize: 50,
            OnsetToFirstPartial: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(740), TimeSpan.FromMilliseconds(1180), TimeSpan.FromMilliseconds(520), TimeSpan.FromMilliseconds(1250), TimeSpan.FromMilliseconds(690)),
            OnsetToFinal: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(1320), TimeSpan.FromMilliseconds(1950), TimeSpan.FromMilliseconds(980), TimeSpan.FromMilliseconds(2100), TimeSpan.FromMilliseconds(1280)),
            FinalToTranslation: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(245), TimeSpan.FromMilliseconds(410), TimeSpan.FromMilliseconds(180), TimeSpan.FromMilliseconds(450), TimeSpan.FromMilliseconds(260)),
            OnsetToTranslation: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(1565), TimeSpan.FromMilliseconds(2360), TimeSpan.FromMilliseconds(1160), TimeSpan.FromMilliseconds(2550), TimeSpan.FromMilliseconds(1540)),
            TrackedSegmentCount: 12,
            EvictedSegmentCount: 0,
            IgnoredEventCount: 0);

        latency.Publish(measured);

        Assert.True(vm.HasLatencySamples);
        Assert.Equal("740 ms", vm.LatencyRows[0].P50Text);
        Assert.Equal("1.18 s", vm.LatencyRows[0].P95Text);
        Assert.Equal("690 ms", vm.LatencyRows[0].LastText);
        Assert.Equal("245 ms", vm.LatencyRows[2].P50Text);
        Assert.Equal("1.57 s", vm.LatencyRows[3].P50Text);
    }

    [Fact]
    public void Overview_xaml_uses_tabular_figures_and_fixed_width_containers_for_latency_values()
    {
        string overviewXamlPath = Path.Combine(DesignTestPaths.AppRoot, "Features", "Overview", "OverviewView.xaml");
        Assert.True(File.Exists(overviewXamlPath), $"Expected OverviewView.xaml at {overviewXamlPath}");

        string xaml = File.ReadAllText(overviewXamlPath);
        XDocument doc = XDocument.Parse(xaml);

        // Verify fixed-width column definitions for the latency table numeric columns (p50, p95, last).
        XElement? latencyGrid = doc.Descendants()
            .FirstOrDefault(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "LatencyTableHeader"));
        Assert.NotNull(latencyGrid);

        List<string> colWidths = latencyGrid!.Descendants()
            .Where(e => e.Name.LocalName == "ColumnDefinition")
            .Select(e => e.Attribute("Width")?.Value ?? string.Empty)
            .ToList();

        Assert.True(colWidths.Count >= 4, "Latency table should have Stage + p50 + p95 + Last columns.");
        Assert.All(colWidths.Skip(1), w => Assert.True(
            double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) && px >= 80,
            $"Latency numeric column width '{w}' must be a fixed numeric width (>= 80 px) to prevent layout shift."));

        // Verify tabular numeral Text.Tabular style is applied to latency values.
        List<XElement> latencyTexts = doc.Descendants()
            .Where(e => e.Name.LocalName == "TextBlock"
                && (e.Attribute("Text")?.Value.Contains("P50Text", StringComparison.Ordinal) == true
                    || e.Attribute("Text")?.Value.Contains("P95Text", StringComparison.Ordinal) == true
                    || e.Attribute("Text")?.Value.Contains("LastText", StringComparison.Ordinal) == true))
            .ToList();

        Assert.Equal(3, latencyTexts.Count);
        Assert.All(latencyTexts, tb =>
            Assert.Contains("Text.Tabular", tb.Attribute("Style")?.Value ?? string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Out_of_order_state_and_culture_versions_are_ignored_and_dispose_unsubscribes()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        controller.PublishState(new AppState(5, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));
        Assert.Equal(AppStatus.Listening, vm.Status);

        // Stale state version 3 must be ignored.
        controller.PublishState(new AppState(3, AppStatus.Error, AppIssue.For(AppIssueCode.AudioDeviceLost), null, null, CaptionMode.Dual, true, true));
        Assert.Equal(AppStatus.Listening, vm.Status);

        localizer.SetCulture("en"); // version 1
        localizer.SetCulture("vi"); // version 2
        Assert.Equal("Tổng quan", vm.PageHeading);
        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 1));
        Assert.Equal("Tổng quan", vm.PageHeading);

        // Dispose must unsubscribe cleanly.
        vm.Dispose();
        controller.PublishState(new AppState(6, AppStatus.Paused, null, null, null, CaptionMode.Source, false, false));
        Assert.Equal(AppStatus.Listening, vm.Status);
    }

    [Fact]
    public void Copy_diagnostics_writes_non_transcript_status_summary_to_clipboard()
    {
        var localizer = new Localizer();
        var controller = new FakeShellController();
        using var localizedState = new LocalizedAppState(localizer);
        var latency = new FakeLatencySource();
        var navigator = new RecordingShellNavigator();
        var clipboard = new FakeClipboardService();

        using var vm = new OverviewViewModel(controller, localizedState, localizer, latency, navigator, clipboard, new InlineUiDispatcher());

        var errorState = new AppState(2, AppStatus.Error, AppIssue.For(AppIssueCode.AudioDeviceLost), null, null, CaptionMode.Dual, true, true);
        localizedState.Apply(errorState);
        controller.PublishState(errorState);

        vm.CopyDiagnostics();

        Assert.NotNull(clipboard.LastText);
        Assert.Contains("Status: Error", clipboard.LastText, StringComparison.Ordinal);
        Assert.Contains("Issue: AudioDeviceLost", clipboard.LastText, StringComparison.Ordinal);
        Assert.True(vm.DiagnosticsCopied);
    }
}
