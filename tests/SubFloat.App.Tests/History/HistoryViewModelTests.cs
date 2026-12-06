using System.IO;
using System.Xml.Linq;
using SubFloat.App.Features.History;
using SubFloat.App.Tests.Design;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.History;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.History;

public sealed class HistoryViewModelTests : IDisposable
{
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Sessions_are_sorted_newest_first_and_only_selected_session_entries_are_loaded_lazily()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);

        string olderId = SeedSession(store, clock, "Earlier lecture", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Older source line", "Dòng cũ"));
        clock.Advance(TimeSpan.FromMinutes(15));
        string newerId = SeedSession(store, clock, "Recent stream", "en", "vi",
            (TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), "Newer source line", "Dòng mới"),
            (TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(9), "Second line", "Dòng thứ hai"));

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);

        await vm.LoadAsync();

        Assert.Equal([newerId, olderId], vm.Sessions.Select(s => s.Id).ToArray());
        Assert.Equal(newerId, vm.SelectedSession?.Id);

        // Only the selected (newest) session was read from disk — never eagerly loaded older sessions.
        Assert.Equal([newerId], spy.ReadSessionIds);
        Assert.Equal(2, vm.Entries.Count);
        Assert.Equal("00:00:02", vm.Entries[0].TimestampText);
        Assert.Equal("Newer source line", vm.Entries[0].SourceText);
        Assert.Equal("Dòng mới", vm.Entries[0].TranslationText);

        // Selecting the older session loads it lazily and replaces the displayed entries.
        vm.SelectedSession = vm.Sessions[1];
        await vm.PendingLoadTask;

        Assert.Equal([newerId, olderId], spy.ReadSessionIds);
        Assert.Single(vm.Entries);
        Assert.Equal("Older source line", vm.Entries[0].SourceText);
    }

    [Fact]
    public async Task Empty_state_has_one_working_action_that_opens_overview()
    {
        var store = new HistoryStore(_temp.Combine("history"));
        var navigator = new RecordingHistoryNavigator(canNavigateOverview: true);
        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), navigator: navigator);

        await vm.LoadAsync();

        Assert.True(vm.IsHistoryEnabled);
        Assert.False(vm.HasSessions);
        Assert.True(vm.IsEmptyState);
        Assert.False(vm.IsHistoryOffEmpty);
        Assert.False(vm.IsHistoryOffBannerVisible);
        Assert.False(vm.OpenExportDialogCommand.CanExecute(null));
        Assert.False(vm.RequestDeleteSessionCommand.CanExecute(null));
        Assert.False(vm.RequestDeleteAllCommand.CanExecute(null));

        vm.OpenOverviewCommand.Execute(null);
        Assert.Equal(["overview"], navigator.NavigatedPages);
    }

    [Fact]
    public async Task History_off_state_explains_itself_and_enable_action_persists_setting()
    {
        var settings = new AppSettings { History = new HistorySettings { Enabled = false, RetentionDays = 14 } };
        var controller = new FakeShellController(settings);
        var store = new HistoryStore(_temp.Combine("history"));
        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), controller: controller);

        await vm.LoadAsync();

        Assert.False(vm.IsHistoryEnabled);
        Assert.True(vm.IsHistoryOffEmpty);
        Assert.False(vm.IsEmptyState);
        Assert.False(vm.IsHistoryOffBannerVisible);
        Assert.False(string.IsNullOrWhiteSpace(vm.Copy.HistoryOffTitle));
        Assert.False(string.IsNullOrWhiteSpace(vm.Copy.HistoryOffDescription));
        Assert.Equal(14, vm.SelectedRetentionDays);

        await vm.EnableHistoryCommand.ExecuteAsync(null);

        Assert.True(vm.IsHistoryEnabled);
        Assert.True(controller.CurrentSettings.History.Enabled);
        Assert.False(vm.IsHistoryOffEmpty);
        Assert.True(vm.IsEmptyState);
    }

    [Fact]
    public async Task History_off_with_existing_sessions_shows_banner_while_keeping_sessions_accessible()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Saved earlier", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Hello", "Xin chào"));

        var settings = new AppSettings { History = new HistorySettings { Enabled = false } };
        var controller = new FakeShellController(settings);
        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), controller: controller, clock: clock);

        await vm.LoadAsync();

        Assert.False(vm.IsHistoryEnabled);
        Assert.True(vm.HasSessions);
        Assert.False(vm.IsHistoryOffEmpty);
        Assert.True(vm.IsHistoryOffBannerVisible);
        Assert.Single(vm.Entries);
    }

    [Fact]
    public async Task Search_is_debounced_via_time_provider_filters_source_and_translation_and_has_zero_idle_timers()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Talk", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Good morning everyone", "Chào buổi sáng mọi người"),
            (TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7), "Let us review captions", "Hãy xem lại phụ đề"),
            (TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(11), "Thank you for watching", "Cảm ơn đã theo dõi"));

        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), clock: clock);
        await vm.LoadAsync();

        Assert.Equal(3, vm.Entries.Count);
        Assert.Equal(0, clock.ActiveTimerCount);

        // Rapid keystrokes coalesce into a single debounced pass.
        vm.SearchQuery = "p";
        Assert.Equal(1, clock.ActiveTimerCount);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        vm.SearchQuery = "phu de"; // Diacritic-insensitive Vietnamese match for "phụ đề"!
        Assert.Equal(3, vm.Entries.Count); // Not applied yet before debounce elapses.

        clock.Advance(HistoryViewModel.SearchDebounceDelay);
        await vm.PendingLoadTask;

        Assert.Equal(0, clock.ActiveTimerCount);
        HistoryEntryItemViewModel match = Assert.Single(vm.Entries);
        Assert.Equal("Hãy xem lại phụ đề", match.TranslationText);

        // Non-matching query displays empty search state; clearing restores all entries immediately.
        vm.SearchQuery = "nonexistent-term-xyz";
        clock.Advance(HistoryViewModel.SearchDebounceDelay);
        await vm.PendingLoadTask;

        Assert.Empty(vm.Entries);
        Assert.True(vm.ShowNoSearchMatches);

        vm.ClearSearchCommand.Execute(null);
        await vm.PendingLoadTask;

        Assert.Equal(3, vm.Entries.Count);
        Assert.False(vm.ShowNoSearchMatches);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Theory]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Bilingual, ".srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Source, ".srt")]
    [InlineData(HistoryExportFormat.Srt, HistoryExportContent.Translation, ".srt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Bilingual, ".vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Source, ".vtt")]
    [InlineData(HistoryExportFormat.Vtt, HistoryExportContent.Translation, ".vtt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Bilingual, ".txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Source, ".txt")]
    [InlineData(HistoryExportFormat.Txt, HistoryExportContent.Translation, ".txt")]
    public async Task Export_dialog_supports_every_format_by_content_variant_and_writes_via_core_exporter(
        HistoryExportFormat format,
        HistoryExportContent content,
        string expectedExtension)
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        string sessionId = SeedSession(store, clock, "Demo Session", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Hello world", "Xin chào thế giới"),
            (TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "Second cue", "Câu thứ hai"));

        var dialog = new ScriptedExportFileDialog();
        string outPath = _temp.Combine("exports", $"out_{format}_{content}{expectedExtension}");
        dialog.EnqueueResponse(outPath);

        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), exportDialog: dialog, clock: clock);
        await vm.LoadAsync();

        vm.OpenExportDialogCommand.Execute(null);
        Assert.True(vm.IsExportDialogOpen);
        Assert.Equal(3, vm.ExportFormatOptions.Count);
        Assert.Equal(3, vm.ExportContentOptions.Count);

        vm.SelectExportFormatCommand.Execute(format);
        vm.SelectExportContentCommand.Execute(content);

        string expectedSuggested = HistoryFileName.SuggestExportFileName(vm.SelectedSession!.Session, format, content);
        Assert.Equal(expectedSuggested, vm.SuggestedExportFileName);
        Assert.EndsWith(expectedExtension, vm.SuggestedExportFileName, StringComparison.Ordinal);

        await vm.ConfirmExportCommand.ExecuteAsync(null);

        Assert.False(vm.IsExportDialogOpen);
        Assert.True(File.Exists(outPath));
        Assert.True(vm.HasFeedback);
        Assert.False(vm.IsFeedbackError);

        // Output must match Core's HistoryExporter byte-for-byte.
        using var expectedWriter = new StringWriter { NewLine = "\n" };
        HistoryExporter.Export(store.ReadEntries(sessionId), expectedWriter, format, content, TestContext.Current.CancellationToken);
        string actual = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
        Assert.Equal(expectedWriter.ToString(), actual);
    }

    [Fact]
    public async Task Export_cancel_writes_nothing_and_io_error_surfaces_localized_message_without_transcript()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        const string secretLine = "Confidential spoken phrase alpha";
        SeedSession(store, clock, "Private", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), secretLine, "Nội dung riêng tư"));

        var dialog = new ScriptedExportFileDialog();
        dialog.EnqueueResponse(null); // User cancels SaveFileDialog.
        string failPath = _temp.Combine("exports", "fail.srt");
        dialog.EnqueueResponse(failPath);

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, exportDialog: dialog, clock: clock);
        await vm.LoadAsync();

        vm.OpenExportDialogCommand.Execute(null);
        await vm.ConfirmExportCommand.ExecuteAsync(null);

        Assert.True(vm.IsExportDialogOpen); // Cancelled save dialog leaves export dialog open.
        Assert.Empty(spy.ExportCalls);

        // Now fail with an I/O exception and verify localized error without leaking transcript text.
        spy.ExportException = new IOException("Simulated disk full");
        await vm.ConfirmExportCommand.ExecuteAsync(null);

        Assert.True(vm.IsExportDialogOpen);
        Assert.False(string.IsNullOrWhiteSpace(vm.ExportErrorText));
        Assert.DoesNotContain(secretLine, vm.ExportErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain(secretLine, vm.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretLine, vm.Entries[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_session_requires_confirmation_and_cancel_leaves_session_intact()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        string firstId = SeedSession(store, clock, "First", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "A", "A-vi"));
        clock.Advance(TimeSpan.FromMinutes(1));
        string secondId = SeedSession(store, clock, "Second", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "B", "B-vi"));

        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), clock: clock);
        await vm.LoadAsync();
        Assert.Equal(secondId, vm.SelectedSession?.Id);

        // Requesting delete opens confirmation; nothing is deleted yet.
        vm.RequestDeleteSessionCommand.Execute(null);
        Assert.True(vm.IsConfirmationDialogOpen);
        Assert.Equal(HistoryConfirmationKind.DeleteSession, vm.ConfirmationKind);
        Assert.Equal(2, store.ListSessions().Count);

        // Cancelling closes dialog and leaves files untouched.
        vm.CancelConfirmationCommand.Execute(null);
        Assert.False(vm.IsConfirmationDialogOpen);
        Assert.Equal(2, store.ListSessions().Count);

        // Confirming deletes the selected session and selects the remaining one.
        vm.RequestDeleteSessionCommand.Execute(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.False(vm.IsConfirmationDialogOpen);
        HistorySession remaining = Assert.Single(store.ListSessions());
        Assert.Equal(firstId, remaining.Id);
        Assert.Equal(firstId, vm.SelectedSession?.Id);
        Assert.Single(vm.Entries);
        Assert.Equal("A", vm.Entries[0].SourceText);
    }

    [Fact]
    public async Task Delete_all_requires_confirmation_and_clears_all_sessions()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "One", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "One", "Một"));
        clock.Advance(TimeSpan.FromMinutes(1));
        SeedSession(store, clock, "Two", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Two", "Hai"));

        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), clock: clock);
        await vm.LoadAsync();
        Assert.Equal(2, vm.Sessions.Count);

        vm.RequestDeleteAllCommand.Execute(null);
        Assert.True(vm.IsConfirmationDialogOpen);
        Assert.Equal(HistoryConfirmationKind.DeleteAll, vm.ConfirmationKind);
        Assert.Equal(2, store.ListSessions().Count);

        vm.CancelConfirmationCommand.Execute(null);
        Assert.Equal(2, store.ListSessions().Count);

        vm.RequestDeleteAllCommand.Execute(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.False(vm.IsConfirmationDialogOpen);
        Assert.Empty(store.ListSessions());
        Assert.Empty(vm.Sessions);
        Assert.Empty(vm.Entries);
        Assert.Null(vm.SelectedSession);
        Assert.True(vm.IsEmptyState);
    }

    [Fact]
    public async Task Bounded_entry_loading_caps_in_memory_rows_while_export_still_streams_full_session()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);

        using (HistorySessionWriter writer = store.StartSession("Long meeting", "en", "vi"))
        {
            for (int i = 0; i < 25; i++)
            {
                writer.Append(
                    TimeSpan.FromSeconds(i * 2),
                    TimeSpan.FromSeconds((i * 2) + 1),
                    $"Line number {i}",
                    "en",
                    $"Dòng số {i}",
                    "vi");
            }
        }

        var dialog = new ScriptedExportFileDialog();
        string exportPath = _temp.Combine("exports", "full.txt");
        dialog.EnqueueResponse(exportPath);

        using HistoryViewModel vm = CreateViewModel(
            new HistoryStoreRepository(store),
            exportDialog: dialog,
            clock: clock,
            maxLoadedEntries: 10);

        await vm.LoadAsync();

        // Memory bound enforced for display.
        Assert.Equal(10, vm.Entries.Count);
        Assert.True(vm.IsEntryListTruncated);
        Assert.False(string.IsNullOrWhiteSpace(vm.EntryTruncationNotice));

        // Search streams disk so entries beyond the display cap are still findable.
        vm.SearchQuery = "Line number 23";
        clock.Advance(HistoryViewModel.SearchDebounceDelay);
        await vm.PendingLoadTask;

        HistoryEntryItemViewModel found = Assert.Single(vm.Entries);
        Assert.Equal("Line number 23", found.SourceText);

        // Export streams the full 25 entries via Core HistoryExporter.
        vm.OpenExportDialogCommand.Execute(null);
        vm.SelectExportFormatCommand.Execute(HistoryExportFormat.Txt);
        vm.SelectExportContentCommand.Execute(HistoryExportContent.Source);
        await vm.ConfirmExportCommand.ExecuteAsync(null);

        string exported = await File.ReadAllTextAsync(exportPath, TestContext.Current.CancellationToken);
        Assert.Contains("Line number 0", exported, StringComparison.Ordinal);
        Assert.Contains("Line number 24", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Culture_switch_updates_copy_and_ignores_stale_out_of_order_culture_events()
    {
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        var queued = new QueuedUiDispatcher();
        var store = new HistoryStore(_temp.Combine("history"));

        using var vm = new HistoryViewModel(
            new HistoryStoreRepository(store),
            new FakeShellController(),
            localizer,
            new ScriptedExportFileDialog(),
            new RecordingHistoryNavigator(),
            queued,
            new FakeTimerTimeProvider());

        Assert.Equal("Lịch sử", vm.Copy.PageHeading);

        // Fire two culture changes; queued dispatcher holds both callbacks.
        localizer.SetCulture("en");
        localizer.SetCulture("vi");

        // Drain them: final state must reflect latest version (vi).
        queued.Pump();
        Assert.Equal("Lịch sử", vm.Copy.PageHeading);

        // Switch cleanly to en and verify.
        localizer.SetCulture("en");
        queued.Pump();
        Assert.Equal("History", vm.Copy.PageHeading);

        // Simulate out-of-order stale version arrival via internal helper / monotonic guard.
        vm.ApplyCultureVersionForTest(1, "vi");
        Assert.Equal("History", vm.Copy.PageHeading);

        await Task.CompletedTask;
    }

    [Fact]
    public async Task Retention_days_change_persists_clamped_value_to_settings()
    {
        var controller = new FakeShellController(new AppSettings
        {
            History = new HistorySettings { Enabled = true, RetentionDays = 30 },
        });
        var store = new HistoryStore(_temp.Combine("history"));
        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), controller: controller);

        await vm.LoadAsync();
        Assert.Equal(30, vm.SelectedRetentionDays);

        vm.SelectedRetentionDays = 90;
        await vm.PendingWriteTask;

        Assert.Equal(90, controller.CurrentSettings.History.RetentionDays);
    }

    [Fact]
    public void FormatOffsetTimestamp_uses_fixed_width_invariant_hh_mm_ss()
    {
        Assert.Equal("00:00:00", HistoryFormatting.FormatOffsetTimestamp(TimeSpan.Zero));
        Assert.Equal("00:00:00", HistoryFormatting.FormatOffsetTimestamp(TimeSpan.FromSeconds(-5)));
        Assert.Equal("00:05:09", HistoryFormatting.FormatOffsetTimestamp(new TimeSpan(0, 5, 9)));
        Assert.Equal("01:23:45", HistoryFormatting.FormatOffsetTimestamp(new TimeSpan(1, 23, 45)));
        Assert.Equal("26:01:02", HistoryFormatting.FormatOffsetTimestamp(new TimeSpan(1, 2, 1, 2)));
    }

    [Fact]
    public async Task Locked_file_on_delete_session_and_partial_delete_all_surface_localized_errors()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Locked session", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Text", "Văn bản"));

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store))
        {
            DeleteSessionOverride = _ => (false, ["locked.jsonl"]),
            DeleteAllOverride = () => (2, ["still-open.jsonl"]),
        };

        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        await vm.LoadAsync();

        vm.RequestDeleteSessionCommand.Execute(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.True(vm.HasFeedback);
        Assert.True(vm.IsFeedbackError);
        Assert.DoesNotContain("Text", vm.FeedbackText, StringComparison.Ordinal);

        vm.RequestDeleteAllCommand.Execute(null);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.True(vm.HasFeedback);
        Assert.True(vm.IsFeedbackError);
        Assert.Contains("2", vm.FeedbackText, StringComparison.Ordinal);
        Assert.Contains("1", vm.FeedbackText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_load_error_shows_exactly_one_visible_refresh_button()
    {
        // SPEC §5.4 gate 6: during the load error the error card's primary action is the only refresh control.
        XDocument view = XamlVisibilityGuards.Load("Features", "History", "HistoryView.xaml");
        IReadOnlyList<XElement> refreshButtons = XamlVisibilityGuards.ButtonsBoundTo(view, "RefreshSessionsCommand");
        Assert.Equal(2, refreshButtons.Count);

        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history-refresh"), clock);
        SeedSession(store, clock, "Session", "en", "vi", (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line", "Dòng"));
        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store))
        {
            ListSessionsException = new IOException("Folder unavailable"),
        };

        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        await vm.LoadAsync();

        IReadOnlyList<string> VisibleNow() => XamlVisibilityGuards.VisibleNames(
            refreshButtons,
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [nameof(HistoryViewModel.IsSessionsLoadErrorState)] = vm.IsSessionsLoadErrorState,
            });

        Assert.True(vm.IsSessionsLoadErrorState);
        Assert.Equal("SessionsLoadErrorRefreshButton", Assert.Single(VisibleNow()));

        spy.ListSessionsException = null;
        await vm.RefreshSessionsCommand.ExecuteAsync(null);

        Assert.False(vm.IsSessionsLoadErrorState);
        Assert.Equal("HeaderRefreshButton", Assert.Single(VisibleNow()));
    }

    [Fact]
    public async Task Repository_io_errors_and_missing_export_session_surface_clean_localized_state()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        string sessionId = SeedSession(store, clock, "Session", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line", "Dòng"));

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store))
        {
            ListSessionsException = new IOException("Folder unavailable"),
        };

        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        await vm.LoadAsync();

        Assert.True(vm.SessionsLoadFailed);
        Assert.True(vm.IsSessionsLoadErrorState);
        Assert.False(vm.IsEmptyState);
        Assert.False(vm.IsHistoryOffEmpty);
        Assert.Empty(vm.Sessions);

        // Recover listing, inject read error.
        spy.ListSessionsException = null;
        spy.ReadEntriesException = new UnauthorizedAccessException("Locked");
        await vm.RefreshSessionsCommand.ExecuteAsync(null);

        Assert.False(vm.SessionsLoadFailed);
        Assert.False(vm.IsSessionsLoadErrorState);
        Assert.Single(vm.Sessions);
        Assert.Empty(vm.Entries);
        Assert.True(vm.IsFeedbackError);

        // Recover read, then delete file directly from disk before confirming export -> Export_SessionMissing.
        spy.ReadEntriesException = null;
        var dialog = new ScriptedExportFileDialog();
        dialog.EnqueueResponse(_temp.Combine("exports", "vanished.srt"));
        using HistoryViewModel vm2 = CreateViewModel(new HistoryStoreRepository(store), exportDialog: dialog, clock: clock);
        await vm2.LoadAsync();
        Assert.True(store.DeleteSession(sessionId));

        vm2.OpenExportDialogCommand.Execute(null);
        await vm2.ConfirmExportCommand.ExecuteAsync(null);

        Assert.True(vm2.IsExportDialogOpen);
        Assert.True(vm2.HasExportError);
    }

    [Fact]
    public async Task Settings_changed_ignores_stale_versions_and_syncs_newer_versions_without_write_loop()
    {
        var controller = new FakeShellController(new AppSettings
        {
            History = new HistorySettings { Enabled = true, RetentionDays = 30 },
        });
        var store = new HistoryStore(_temp.Combine("history"));
        using HistoryViewModel vm = CreateViewModel(new HistoryStoreRepository(store), controller: controller);

        await vm.LoadAsync();
        int writesBefore = controller.UpdateSettingsCount;

        // Simulate external settings change from another surface (e.g. tray or settings file reload).
        await controller.UpdateSettingsAsync(s =>
        {
            s.History.Enabled = false;
            s.History.RetentionDays = 7;
        });

        Assert.False(vm.IsHistoryEnabled);
        Assert.Equal(7, vm.SelectedRetentionDays);
        // Only the 1 external UpdateSettingsAsync occurred — VM did not bounce a redundant write back.
        Assert.Equal(writesBefore + 1, controller.UpdateSettingsCount);
    }

    [Fact]
    public async Task Rapid_session_switching_cancels_or_discards_stale_load_results()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "First session", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "First line", "Dòng một"));
        clock.Advance(TimeSpan.FromMinutes(1));
        SeedSession(store, clock, "Second session", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Second line", "Dòng hai"));

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        await vm.LoadAsync();

        // Gate the next read (switching to older session), then immediately switch back to newest.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spy.ReadGate = gate;
        vm.SelectedSession = vm.Sessions[1];
        Task staleTask = vm.PendingLoadTask;

        spy.ReadGate = null;
        vm.SelectedSession = vm.Sessions[0];
        Task newestTask = vm.PendingLoadTask;

        gate.TrySetResult(true);
        await Task.WhenAll(staleTask, newestTask);

        // Display must show the newest selection, never overwritten by the delayed stale load.
        Assert.Equal(vm.Sessions[0].Id, vm.SelectedSession?.Id);
        HistoryEntryItemViewModel entry = Assert.Single(vm.Entries);
        Assert.Equal("Second line", entry.SourceText);
    }

    [Fact]
    public async Task Dispose_cancels_pending_debounce_timer_and_clears_collections()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Active", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Hello", "Xin chào"));

        var vm = CreateViewModel(new HistoryStoreRepository(store), clock: clock);
        await vm.LoadAsync();
        vm.SearchQuery = "Hel";
        Assert.Equal(1, clock.ActiveTimerCount);

        vm.Dispose();

        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Empty(vm.Sessions);
        Assert.Empty(vm.Entries);
        Assert.Null(vm.SelectedSession);
    }

    [Fact]
    public void Formatting_helpers_handle_untitled_language_pairs_and_multilingual_search()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        var untitled = new HistorySession("s1", DateTimeOffset.UtcNow, Title: "   ", SourceLanguage: "en", TargetLanguage: "vi");
        Assert.Equal("Caption session", HistoryFormatting.ResolveSessionTitle(untitled, localizer));
        Assert.Equal("English to Vietnamese", HistoryFormatting.FormatLanguagePair("en", "vi", localizer));
        Assert.Equal("Vietnamese", HistoryFormatting.FormatLanguagePair("vi", "vi", localizer));
        Assert.Equal(string.Empty, HistoryFormatting.FormatLanguagePair(null, null, localizer));

        localizer.SetCulture("vi");
        Assert.Equal("Phiên phụ đề", HistoryFormatting.ResolveSessionTitle(untitled, localizer));
        Assert.Contains("sang", HistoryFormatting.FormatLanguagePair("en", "vi", localizer), StringComparison.Ordinal);

        var entry = new HistoryEntry(TimeSpan.Zero, TimeSpan.FromSeconds(2), DateTimeOffset.UtcNow, "日本語の字幕", "ja", "Phụ đề tiếng Nhật", "vi");
        Assert.True(HistoryFormatting.MatchesSearch(entry, "phu de tieng nhat"));
        Assert.True(HistoryFormatting.MatchesSearch(entry, "字幕"));
        Assert.False(HistoryFormatting.MatchesSearch(entry, "unrelated"));
    }

    [Fact]
    public async Task Before_initial_load_empty_and_history_off_cards_stay_hidden_and_delayed_loading_honours_spec_timing()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);

        // History ON before load: neither empty card nor loading card flashes prematurely.
        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);

        Assert.False(vm.HasLoadedSessions);
        Assert.False(vm.IsEmptyState);
        Assert.False(vm.IsHistoryOffEmpty);
        Assert.False(vm.ShowSessionsLoadingCard);

        // History OFF before load: history-off empty card also stays hidden until load finishes.
        var offController = new FakeShellController(new AppSettings { History = new HistorySettings { Enabled = false } });
        using HistoryViewModel vmOff = CreateViewModel(new HistoryStoreRepository(store), controller: offController, clock: clock);
        Assert.False(vmOff.HasLoadedSessions);
        Assert.False(vmOff.IsHistoryOffEmpty);
        Assert.False(vmOff.IsEmptyState);

        // Gate initial load to verify 200 ms delay and 400 ms minimum visible duration (SPEC §5.3).
        var listGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spy.ListGate = listGate;

        Task loadTask = vm.LoadAsync();
        Assert.True(vm.IsLoadingSessions);
        Assert.False(vm.IsEmptyState);
        Assert.False(vm.ShowSessionsLoadingCard);

        clock.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(vm.ShowSessionsLoadingCard);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(vm.ShowSessionsLoadingCard);
        Assert.False(vm.IsEmptyState);

        // Finish empty load 50 ms after indicator appeared -> stays visible for remaining 350 ms.
        clock.Advance(TimeSpan.FromMilliseconds(50));
        listGate.TrySetResult(true);
        await loadTask;

        Assert.True(vm.HasLoadedSessions);
        Assert.True(vm.ShowSessionsLoadingCard);
        Assert.False(vm.IsEmptyState);

        clock.Advance(TimeSpan.FromMilliseconds(349));
        Assert.True(vm.ShowSessionsLoadingCard);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(vm.ShowSessionsLoadingCard);
        Assert.True(vm.IsEmptyState);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task Session_cap_tracks_total_on_disk_count_for_header_and_delete_all_confirmation()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        for (int i = 0; i < 7; i++)
        {
            SeedSession(store, clock, $"Session {i}", "en", "vi",
                (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), $"Line {i}", $"Dòng {i}"));
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        using HistoryViewModel vm = CreateViewModel(
            new HistoryStoreRepository(store),
            clock: clock,
            maxListedSessions: 5);

        await vm.LoadAsync();

        Assert.Equal(5, vm.Sessions.Count);
        Assert.Equal(7, vm.TotalSessionCount);
        Assert.Contains("5", vm.SessionsCountText, StringComparison.Ordinal);
        Assert.Contains("7", vm.SessionsCountText, StringComparison.Ordinal);

        vm.RequestDeleteAllCommand.Execute(null);
        Assert.True(vm.IsConfirmationDialogOpen);
        Assert.Contains("7", vm.ConfirmationBody, StringComparison.Ordinal);

        await vm.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Empty(store.ListSessions());
        Assert.Equal(0, vm.TotalSessionCount);
    }

    [Fact]
    public async Task Export_confirm_button_displays_exporting_state_while_export_is_running()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Long talk", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Hello", "Xin chào"));

        var dialog = new ScriptedExportFileDialog();
        string outPath = _temp.Combine("exports", "gated.srt");
        dialog.EnqueueResponse(outPath);

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, exportDialog: dialog, clock: clock);
        await vm.LoadAsync();

        vm.OpenExportDialogCommand.Execute(null);
        Assert.Equal(vm.Copy.ExportConfirm, vm.ExportConfirmButtonText);

        var exportStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exportGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spy.ExportStarted = exportStarted;
        spy.ExportGate = exportGate;

        Task exportTask = vm.ConfirmExportCommand.ExecuteAsync(null);
        await exportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(vm.IsExporting);
        Assert.Equal(vm.Copy.ExportExporting, vm.ExportConfirmButtonText);
        Assert.False(vm.ConfirmExportCommand.CanExecute(null));

        exportGate.TrySetResult(true);
        await exportTask;

        Assert.False(vm.IsExporting);
        Assert.Equal(vm.Copy.ExportConfirm, vm.ExportConfirmButtonText);
        Assert.False(vm.IsExportDialogOpen);
        Assert.True(File.Exists(outPath));
    }

    [Fact]
    public async Task Switching_sessions_hides_entry_list_and_clears_previous_entries_while_loading()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        SeedSession(store, clock, "Session A", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line A", "Dòng A"));
        clock.Advance(TimeSpan.FromMinutes(1));
        SeedSession(store, clock, "Session B", "en", "vi",
            (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line B", "Dòng B"));

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        await vm.LoadAsync();

        Assert.True(vm.ShowEntriesList);
        Assert.Equal("Line B", Assert.Single(vm.Entries).SourceText);

        // Gate loading Session A: previous Session B lines must clear and list must hide while loading.
        var readGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spy.ReadGate = readGate;

        vm.SelectedSession = vm.Sessions[1];
        Assert.True(vm.IsLoadingEntries);
        Assert.False(vm.ShowEntriesList);
        Assert.Empty(vm.Entries);

        readGate.TrySetResult(true);
        await vm.PendingLoadTask;

        Assert.False(vm.IsLoadingEntries);
        Assert.True(vm.ShowEntriesList);
        Assert.Equal("Line A", Assert.Single(vm.Entries).SourceText);
    }

    [Fact]
    public async Task Search_started_during_initial_session_load_reports_filtered_of_total_count()
    {
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        using (HistorySessionWriter writer = store.StartSession("Busy talk", "en", "vi"))
        {
            for (int i = 0; i < 30; i++)
            {
                string source = i < 11 ? $"Target match {i}" : $"Other line {i}";
                writer.Append(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 1), source, "en", $"Dịch {i}", "vi");
            }
        }

        var spy = new SpyHistoryRepository(new HistoryStoreRepository(store));
        var initialGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        spy.ReadGate = initialGate;

        using HistoryViewModel vm = CreateViewModel(spy, clock: clock);
        Task initialLoad = vm.LoadAsync();

        // Interrupt initial entry load with a debounced search before initial load finishes caching entries.
        spy.ReadGate = null;
        vm.SearchQuery = "Target match";
        clock.Advance(HistoryViewModel.SearchDebounceDelay);
        Task searchTask = vm.PendingLoadTask;

        initialGate.TrySetResult(true);
        await Task.WhenAll(initialLoad, searchTask);

        Assert.Equal(11, vm.Entries.Count);
        Assert.Contains("11", vm.EntriesCountText, StringComparison.Ordinal);
        Assert.Contains("30", vm.EntriesCountText, StringComparison.Ordinal);
    }

    private static HistoryViewModel CreateViewModel(
        IHistoryRepository repository,
        FakeShellController? controller = null,
        Localizer? localizer = null,
        IHistoryExportFileDialog? exportDialog = null,
        RecordingHistoryNavigator? navigator = null,
        FakeTimerTimeProvider? clock = null,
        int maxLoadedEntries = HistoryViewModel.DefaultMaxLoadedEntries,
        int maxListedSessions = HistoryViewModel.DefaultMaxListedSessions)
    {
        return new HistoryViewModel(
            repository,
            controller ?? new FakeShellController(),
            localizer ?? new Localizer(),
            exportDialog ?? new ScriptedExportFileDialog(),
            navigator ?? new RecordingHistoryNavigator(),
            new InlineUiDispatcher(),
            clock ?? new FakeTimerTimeProvider(),
            maxLoadedEntries,
            maxListedSessions);
    }

    private static string SeedSession(
        HistoryStore store,
        FakeTimerTimeProvider clock,
        string title,
        string sourceLang,
        string targetLang,
        params (TimeSpan Start, TimeSpan End, string Source, string Translation)[] entries)
    {
        using HistorySessionWriter writer = store.StartSession(title, sourceLang, targetLang);
        foreach ((TimeSpan start, TimeSpan end, string source, string translation) in entries)
        {
            writer.Append(start, end, source, sourceLang, translation, targetLang);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        return writer.Session.Id;
    }
}
