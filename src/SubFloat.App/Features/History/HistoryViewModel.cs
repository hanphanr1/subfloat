using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Shell;
using SubFloat.Core.History;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.History;

/// <summary>Lightweight row item for a recorded session in the virtualised session list.</summary>
public sealed class HistorySessionItemViewModel
{
    public HistorySessionItemViewModel(HistorySession session, Localizer localizer, TimeZoneInfo? timeZone = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentNullException.ThrowIfNull(localizer);

        Title = HistoryFormatting.ResolveSessionTitle(session, localizer);
        ShortDateText = HistoryFormatting.FormatSessionShortDate(session.StartedAt, timeZone);
        FullDateText = HistoryFormatting.FormatSessionFullDate(session.StartedAt, timeZone);
        LanguagePairText = HistoryFormatting.FormatLanguagePair(session.SourceLanguage, session.TargetLanguage, localizer);
        HasLanguagePair = LanguagePairText.Length > 0;
        ToolTipText = HasLanguagePair
            ? $"{Title} — {FullDateText} ({LanguagePairText})"
            : $"{Title} — {FullDateText}";
    }

    public HistorySession Session { get; }

    public string Id => Session.Id;

    public string Title { get; }

    public string ShortDateText { get; }

    public string FullDateText { get; }

    public string LanguagePairText { get; }

    public bool HasLanguagePair { get; }

    public string ToolTipText { get; }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"HistorySessionItem {{ Id = {Id}, StartedAt = {Session.StartedAt:O} }}");
}

/// <summary>
/// Lightweight row item for one caption line in the virtualised transcript list.
/// <see cref="ToString"/> omits transcript text so spoken lines never leak into logs or diagnostics.
/// </summary>
public sealed class HistoryEntryItemViewModel
{
    public HistoryEntryItemViewModel(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        StartOffset = entry.StartOffset;
        TimestampText = HistoryFormatting.FormatOffsetTimestamp(entry.StartOffset);
        SourceText = entry.SourceText ?? string.Empty;
        TranslationText = entry.TranslationText ?? string.Empty;
        HasTranslation = TranslationText.Length > 0;
    }

    public TimeSpan StartOffset { get; }

    public string TimestampText { get; }

    public string SourceText { get; }

    public string TranslationText { get; }

    public bool HasTranslation { get; }

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"HistoryEntryItem {{ Offset = {TimestampText}, SourceLength = {SourceText.Length}, HasTranslation = {HasTranslation} }}");
}

/// <summary>Selectable retention-period choice in the History header.</summary>
public sealed record HistoryRetentionOption(int Days, string Label);

/// <summary>Selectable export format option in the Export dialog.</summary>
public sealed partial class HistoryExportFormatOption(HistoryExportFormat format, string label, bool isSelected) : ObservableObject
{
    public HistoryExportFormat Format { get; } = format;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}

/// <summary>Selectable export content variant in the Export dialog.</summary>
public sealed partial class HistoryExportContentOption(HistoryExportContent content, string label, bool isSelected) : ObservableObject
{
    public HistoryExportContent Content { get; } = content;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}

/// <summary>
/// History page view model (PLAN LC-38, SPEC §4.8, §4.9, §5, AC12):
/// browses recorded sessions sorted newest-first, lazily loads only the selected session within a strict memory
/// bound, filters via a cancellable debounced search (<see cref="TimeProvider"/>, zero polling), exports via Core's
/// <see cref="HistoryExporter"/>, and gates destructive actions behind explicit confirmation dialogs.
/// </summary>
/// <remarks>
/// Memory &amp; CPU bounds:
/// <list type="bullet">
/// <item><description>At most <see cref="DefaultMaxListedSessions"/> session headers are listed and at most <see cref="DefaultMaxLoadedEntries"/> transcript rows are held in memory for the single active session; switching sessions cancels any in-flight load and releases the previous list.</description></item>
/// <item><description>Search debounce uses a single lazy one-shot <see cref="ITimer"/> on <see cref="TimeProvider"/> that disarms immediately after firing (zero idle timers, zero polling).</description></item>
/// <item><description>Export streams directly from disk via <see cref="HistoryStore.ReadEntries(string)"/> and <see cref="HistoryExporter.ExportToFile"/> in O(1) memory, even when the on-screen preview is truncated.</description></item>
/// <item><description><see cref="Dispose"/> cancels all in-flight operations, disposes timers, unsubscribes events, and clears all session/entry references.</description></item>
/// </list>
/// </remarks>
public sealed partial class HistoryViewModel : ObservableObject, IDisposable
{
    public const int DefaultMaxLoadedEntries = 5_000;
    public const int DefaultMaxListedSessions = 2_000;
    public static readonly TimeSpan SearchDebounceDelay = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan LoadingIndicatorDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan LoadingIndicatorMinVisible = TimeSpan.FromMilliseconds(400);
    public static readonly int[] StandardRetentionPresets = [7, 14, 30, 90, 365];

    private const string Area = HistoryPageCopy.Area;

    private enum SessionsLoadingTimerMode
    {
        None,
        ShowDelay,
        MinVisibleHold,
    }

    private readonly IHistoryRepository _repository;
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IHistoryExportFileDialog _exportDialog;
    private readonly IShellNavigator _navigator;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly int _maxLoadedEntries;
    private readonly int _maxListedSessions;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private ITimer? _searchTimer;
    private ITimer? _sessionsLoadingTimer;
    private SessionsLoadingTimerMode _sessionsLoadingTimerMode;
    private long _sessionsLoadingShownTimestamp;
    private CancellationTokenSource? _entryLoadCts;
    private CancellationTokenSource? _exportCts;
    private IReadOnlyList<HistoryEntry> _loadedSessionEntries = [];
    private string? _loadedSessionId;
    private bool _loadedSessionWasTruncated;
    private int _loadedSessionTotalCount;
    private int? _exactSearchSessionTotal;
    private long _sessionLoadGeneration;
    private long _entryLoadGeneration;
    private long _appliedSettingsVersion = -1;
    private long _appliedCultureVersion;
    private bool _suppressSettingsWrites;
    private bool _suppressSelectionReload;
    private bool _disposed;

    public HistoryViewModel(
        IHistoryRepository repository,
        IShellController controller,
        Localizer localizer,
        IHistoryExportFileDialog exportDialog,
        IShellNavigator navigator,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null,
        int maxLoadedEntries = DefaultMaxLoadedEntries,
        int maxListedSessions = DefaultMaxListedSessions)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _exportDialog = exportDialog ?? throw new ArgumentNullException(nameof(exportDialog));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _time = timeProvider ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLoadedEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxListedSessions, 1);
        _maxLoadedEntries = maxLoadedEntries;
        _maxListedSessions = maxListedSessions;

        _copy = HistoryPageCopy.Create(_localizer);
        _exportFormatOptions = BuildExportFormatOptions(_copy, _selectedExportFormat);
        _exportContentOptions = BuildExportContentOptions(_copy, _selectedExportContent);
        _retentionOptions = BuildRetentionOptions(_selectedRetentionDays, _localizer);

        ApplySettingsSnapshot(new SettingsSnapshot(_controller.SettingsVersion, _controller.CurrentSettings));
        RefreshDerivedLabels();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
    }

    /// <summary>Tracks the newest session/entry load or search pass (awaited deterministically in tests).</summary>
    public Task PendingLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>Tracks the newest settings persistence call (awaited deterministically in tests).</summary>
    public Task PendingWriteTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportConfirmButtonText))]
    private HistoryPageCopy _copy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSessions))]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffEmpty))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffBannerVisible))]
    [NotifyPropertyChangedFor(nameof(IsSessionsLoadErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowSessionsLoadingCard))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteAllCommand))]
    private IReadOnlyList<HistorySessionItemViewModel> _sessions = [];

    [ObservableProperty]
    private int _totalSessionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffEmpty))]
    private bool _hasLoadedSessions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffEmpty))]
    [NotifyPropertyChangedFor(nameof(IsSessionsLoadErrorState))]
    [NotifyPropertyChangedFor(nameof(ShowSessionsLoadingCard))]
    private bool _sessionsLoadFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowSessionsLoadingCard))]
    private bool _isSessionsLoadingVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSession))]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchMatches))]
    [NotifyPropertyChangedFor(nameof(ShowSessionEmpty))]
    [NotifyCanExecuteChangedFor(nameof(OpenExportDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteSessionCommand))]
    private HistorySessionItemViewModel? _selectedSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEntries))]
    [NotifyPropertyChangedFor(nameof(ShowEntriesList))]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchMatches))]
    [NotifyPropertyChangedFor(nameof(ShowSessionEmpty))]
    private IReadOnlyList<HistoryEntryItemViewModel> _entries = [];

    [ObservableProperty]
    private IReadOnlyList<HistoryRetentionOption> _retentionOptions = [];

    [ObservableProperty]
    private IReadOnlyList<HistoryExportFormatOption> _exportFormatOptions = [];

    [ObservableProperty]
    private IReadOnlyList<HistoryExportContentOption> _exportContentOptions = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffEmpty))]
    [NotifyPropertyChangedFor(nameof(IsHistoryOffBannerVisible))]
    private bool _isHistoryEnabled = true;

    [ObservableProperty]
    private int _selectedRetentionDays = 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchMatches))]
    [NotifyPropertyChangedFor(nameof(ShowSessionEmpty))]
    [NotifyCanExecuteChangedFor(nameof(ClearSearchCommand))]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _isLoadingSessions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEntriesList))]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchMatches))]
    [NotifyPropertyChangedFor(nameof(ShowSessionEmpty))]
    private bool _isLoadingEntries;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportConfirmButtonText))]
    [NotifyCanExecuteChangedFor(nameof(OpenExportDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmExportCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteAllCommand))]
    private bool _isExporting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenExportDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteCommand))]
    private bool _isDeleting;

    [ObservableProperty]
    private bool _isEntryListTruncated;

    [ObservableProperty]
    private string _entryTruncationNotice = string.Empty;

    [ObservableProperty]
    private string _sessionsCountText = string.Empty;

    [ObservableProperty]
    private string _entriesCountText = string.Empty;

    [ObservableProperty]
    private string _noMatchesMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    private bool _isExportDialogOpen;

    [ObservableProperty]
    private HistoryExportFormat _selectedExportFormat = HistoryExportFormat.Srt;

    [ObservableProperty]
    private HistoryExportContent _selectedExportContent = HistoryExportContent.Bilingual;

    [ObservableProperty]
    private string _suggestedExportFileName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExportError))]
    private string _exportErrorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmationDialogOpen))]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteCommand))]
    private HistoryConfirmationKind _confirmationKind;

    [ObservableProperty]
    private string _confirmationTitle = string.Empty;

    [ObservableProperty]
    private string _confirmationBody = string.Empty;

    [ObservableProperty]
    private string _confirmationConfirmLabel = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    private string _feedbackText = string.Empty;

    [ObservableProperty]
    private bool _isFeedbackError;

    public bool HasSessions => Sessions.Count > 0;

    public bool HasSelectedSession => SelectedSession is not null;

    public bool HasEntries => Entries.Count > 0;

    public bool ShowEntriesList => HasEntries && !IsLoadingEntries;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool IsHistoryOffEmpty =>
        !IsHistoryEnabled && HasLoadedSessions && !SessionsLoadFailed && !HasSessions && !IsSessionsLoadingVisible;

    public bool IsHistoryOffBannerVisible => !IsHistoryEnabled && HasSessions;

    public bool IsEmptyState =>
        IsHistoryEnabled && HasLoadedSessions && !SessionsLoadFailed && !HasSessions && !IsSessionsLoadingVisible;

    public bool IsSessionsLoadErrorState => SessionsLoadFailed && !HasSessions;

    public bool ShowSessionsLoadingCard => IsSessionsLoadingVisible && !HasSessions && !SessionsLoadFailed;

    public string ExportConfirmButtonText => IsExporting ? Copy.ExportExporting : Copy.ExportConfirm;

    public bool ShowNoSearchMatches => HasSelectedSession && !IsLoadingEntries && !HasEntries && HasSearchQuery;

    public bool ShowSessionEmpty => HasSelectedSession && !IsLoadingEntries && !HasEntries && !HasSearchQuery;

    public bool IsConfirmationDialogOpen => ConfirmationKind != HistoryConfirmationKind.None;

    public bool IsAnyModalOpen => IsExportDialogOpen || IsConfirmationDialogOpen;

    public bool HasExportError => !string.IsNullOrEmpty(ExportErrorText);

    public bool HasFeedback => !string.IsNullOrEmpty(FeedbackText);

    /// <summary>Loads the latest settings snapshot and recorded sessions (then lazily loads the newest session).</summary>
    public async Task LoadAsync()
    {
        if (IsDisposed())
        {
            return;
        }

        try
        {
            SettingsSnapshot snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
            await DispatchAsync(() => ApplySettingsSnapshot(snapshot)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Keep initial settings snapshot already read from CurrentSettings.
        }

        await RefreshSessionsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RefreshSessionsAsync()
    {
        if (IsDisposed())
        {
            return;
        }

        long generation = Interlocked.Increment(ref _sessionLoadGeneration);
        string? previousSelectedId = SelectedSession?.Id;
        await DispatchAsync(() =>
        {
            if (IsDisposed() || generation != Volatile.Read(ref _sessionLoadGeneration))
            {
                return;
            }

            SessionsLoadFailed = false;
            IsLoadingSessions = true;
            BeginSessionsLoadingIndicator();
        }).ConfigureAwait(false);

        IReadOnlyList<HistorySession> loaded;
        int totalCount;
        try
        {
            (loaded, totalCount) = await Task.Run(() =>
            {
                IReadOnlyList<HistorySession> all = _repository.ListSessions();
                if (all.Count <= _maxListedSessions)
                {
                    return (all, all.Count);
                }

                var capped = new HistorySession[_maxListedSessions];
                for (int i = 0; i < _maxListedSessions; i++)
                {
                    capped[i] = all[i];
                }

                return ((IReadOnlyList<HistorySession>)capped, all.Count);
            }, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (IsDisposed() || generation != Volatile.Read(ref _sessionLoadGeneration))
                {
                    return;
                }

                IsLoadingSessions = false;
                SessionsLoadFailed = true;
                CompleteSessionsLoadingIndicator(hasSessionsOrError: true);

                if (HasSessions)
                {
                    SetFeedback(_localizer[Area, "Error_LoadSessions"], isError: true);
                }
                else
                {
                    FeedbackText = string.Empty;
                    IsFeedbackError = false;
                }
            }).ConfigureAwait(false);
            return;
        }

        Task entryTask = Task.CompletedTask;
        await DispatchAsync(() =>
        {
            if (IsDisposed() || generation != Volatile.Read(ref _sessionLoadGeneration))
            {
                return;
            }

            IsLoadingSessions = false;
            HasLoadedSessions = true;
            SessionsLoadFailed = false;
            TotalSessionCount = totalCount;

            var items = new HistorySessionItemViewModel[loaded.Count];
            for (int i = 0; i < loaded.Count; i++)
            {
                items[i] = new HistorySessionItemViewModel(loaded[i], _localizer);
            }

            Sessions = items;
            CompleteSessionsLoadingIndicator(hasSessionsOrError: items.Length > 0);
            HistorySessionItemViewModel? nextSelection = null;
            if (previousSelectedId is not null)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    if (string.Equals(items[i].Id, previousSelectedId, StringComparison.Ordinal))
                    {
                        nextSelection = items[i];
                        break;
                    }
                }
            }

            nextSelection ??= items.Length > 0 ? items[0] : null;
            bool selectionChanged = !ReferenceEquals(SelectedSession, nextSelection);
            if (selectionChanged)
            {
                SelectedSession = nextSelection;
                entryTask = PendingLoadTask;
            }
            else if (nextSelection is not null)
            {
                // Same session stayed selected across an explicit refresh: reload its entries from disk.
                entryTask = StartLoadSelectedSession(nextSelection);
            }
            else
            {
                ClearLoadedEntries();
            }

            RefreshDerivedLabels();
        }).ConfigureAwait(false);

        await entryTask.ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task EnableHistoryAsync()
    {
        if (IsDisposed())
        {
            return;
        }

        await PersistHistorySettingsAsync(enabled: true, retentionDays: SelectedRetentionDays).ConfigureAwait(false);
        await RefreshSessionsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenOverview()
    {
        if (IsDisposed())
        {
            return;
        }

        if (_navigator.CanNavigate("overview"))
        {
            _navigator.Navigate("overview");
            return;
        }

        _ = RefreshSessionsAsync();
    }

    [RelayCommand(CanExecute = nameof(CanClearSearch))]
    private void ClearSearch()
    {
        if (IsDisposed())
        {
            return;
        }

        DisarmSearchTimer();
        SearchQuery = string.Empty;
        PendingLoadTask = RunSearchFilterAsync(string.Empty);
    }

    private bool CanClearSearch() => HasSearchQuery;

    [RelayCommand(CanExecute = nameof(CanOpenExportDialog))]
    private void OpenExportDialog()
    {
        if (IsDisposed() || SelectedSession is null)
        {
            return;
        }

        ExportErrorText = string.Empty;
        ConfirmationKind = HistoryConfirmationKind.None;
        UpdateSuggestedExportFileName();
        IsExportDialogOpen = true;
    }

    private bool CanOpenExportDialog() => HasSelectedSession && !IsExporting && !IsDeleting;

    [RelayCommand]
    private void SelectExportFormat(HistoryExportFormat format)
    {
        if (IsDisposed() || !Enum.IsDefined(format))
        {
            return;
        }

        SelectedExportFormat = format;
        foreach (HistoryExportFormatOption option in ExportFormatOptions)
        {
            option.IsSelected = option.Format == format;
        }

        ExportErrorText = string.Empty;
        UpdateSuggestedExportFileName();
    }

    [RelayCommand]
    private void SelectExportContent(HistoryExportContent content)
    {
        if (IsDisposed() || !Enum.IsDefined(content))
        {
            return;
        }

        SelectedExportContent = content;
        foreach (HistoryExportContentOption option in ExportContentOptions)
        {
            option.IsSelected = option.Content == content;
        }

        ExportErrorText = string.Empty;
        UpdateSuggestedExportFileName();
    }

    [RelayCommand]
    private void CancelExportDialog()
    {
        if (IsDisposed())
        {
            return;
        }

        CancelInFlightExport();
        ExportErrorText = string.Empty;
        IsExportDialogOpen = false;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmExport))]
    private async Task ConfirmExportAsync()
    {
        if (IsDisposed() || SelectedSession is not { } selected || IsExporting)
        {
            return;
        }

        HistoryExportFormat format = SelectedExportFormat;
        HistoryExportContent content = SelectedExportContent;
        string suggestedName = HistoryFileName.SuggestExportFileName(selected.Session, format, content);
        string filterLabel = format switch
        {
            HistoryExportFormat.Srt => Copy.ExportFormatSrt,
            HistoryExportFormat.Vtt => Copy.ExportFormatVtt,
            HistoryExportFormat.Txt => Copy.ExportFormatTxt,
            _ => Copy.ExportFormatSrt,
        };

        string? destinationPath;
        try
        {
            destinationPath = _exportDialog.PromptSavePath(new HistoryExportFilePrompt(suggestedName, format, filterLabel));
        }
        catch (Exception)
        {
            ExportErrorText = _localizer[Area, "Export_Failed"];
            return;
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            // User cancelled the save dialog: keep options open and touch nothing on disk.
            return;
        }

        ExportErrorText = string.Empty;
        IsExporting = true;

        CancellationTokenSource exportCts = ResetExportCts();
        try
        {
            await Task.Run(
                () => _repository.ExportSessionToFile(selected.Id, destinationPath, format, content, exportCts.Token),
                exportCts.Token).ConfigureAwait(false);

            string fileNameOnly = Path.GetFileName(destinationPath);
            await DispatchAsync(() =>
            {
                if (IsDisposed())
                {
                    return;
                }

                IsExporting = false;
                IsExportDialogOpen = false;
                ExportErrorText = string.Empty;
                SetFeedback(_localizer.Format(Area, "Export_Success", fileNameOnly), isError: false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DispatchAsync(() =>
            {
                if (!IsDisposed())
                {
                    IsExporting = false;
                }
            }).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            await DispatchAsync(() =>
            {
                if (!IsDisposed())
                {
                    IsExporting = false;
                    ExportErrorText = _localizer[Area, "Export_SessionMissing"];
                }
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (!IsDisposed())
                {
                    IsExporting = false;
                    ExportErrorText = _localizer[Area, "Export_Failed"];
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            ReleaseExportCts(exportCts);
        }
    }

    private bool CanConfirmExport() => HasSelectedSession && !IsExporting;

    [RelayCommand(CanExecute = nameof(CanRequestDeleteSession))]
    private void RequestDeleteSession()
    {
        if (IsDisposed() || SelectedSession is not { } selected)
        {
            return;
        }

        IsExportDialogOpen = false;
        ConfirmationTitle = _localizer[Area, "ConfirmDeleteSession_Title"];
        ConfirmationBody = _localizer.Format(Area, "ConfirmDeleteSession_Body", selected.Title);
        ConfirmationConfirmLabel = _localizer[Area, "ConfirmDeleteSession_Confirm"];
        ConfirmationKind = HistoryConfirmationKind.DeleteSession;
    }

    private bool CanRequestDeleteSession() => HasSelectedSession && !IsExporting && !IsDeleting;

    [RelayCommand(CanExecute = nameof(CanRequestDeleteAll))]
    private void RequestDeleteAll()
    {
        if (IsDisposed() || !HasSessions)
        {
            return;
        }

        IsExportDialogOpen = false;
        int deleteCount = TotalSessionCount > 0 ? TotalSessionCount : Sessions.Count;
        ConfirmationTitle = _localizer[Area, "ConfirmDeleteAll_Title"];
        ConfirmationBody = _localizer.Format(Area, "ConfirmDeleteAll_Body", deleteCount);
        ConfirmationConfirmLabel = _localizer[Area, "ConfirmDeleteAll_Confirm"];
        ConfirmationKind = HistoryConfirmationKind.DeleteAll;
    }

    private bool CanRequestDeleteAll() => HasSessions && !IsExporting && !IsDeleting;

    [RelayCommand]
    private void CancelConfirmation()
    {
        if (!IsDisposed())
        {
            ConfirmationKind = HistoryConfirmationKind.None;
        }
    }

    [RelayCommand(CanExecute = nameof(CanConfirmDelete))]
    private async Task ConfirmDeleteAsync()
    {
        if (IsDisposed() || ConfirmationKind == HistoryConfirmationKind.None || IsDeleting)
        {
            return;
        }

        HistoryConfirmationKind kind = ConfirmationKind;
        string? targetSessionId = SelectedSession?.Id;
        ConfirmationKind = HistoryConfirmationKind.None;
        IsDeleting = true;

        try
        {
            if (kind == HistoryConfirmationKind.DeleteSession && targetSessionId is not null)
            {
                (bool deleted, IReadOnlyList<string> failed) = await Task.Run(() =>
                {
                    bool ok = _repository.DeleteSession(targetSessionId, out IReadOnlyList<string> failedFiles);
                    return (ok, failedFiles);
                }, _disposeCts.Token).ConfigureAwait(false);

                await DispatchAsync(() =>
                {
                    if (IsDisposed())
                    {
                        return;
                    }

                    IsDeleting = false;
                    if (failed.Count > 0)
                    {
                        SetFeedback(_localizer[Area, "Error_DeleteSession"], isError: true);
                    }
                    else if (deleted)
                    {
                        SetFeedback(_localizer[Area, "Feedback_SessionDeleted"], isError: false);
                    }
                }).ConfigureAwait(false);
            }
            else if (kind == HistoryConfirmationKind.DeleteAll)
            {
                (int deletedCount, IReadOnlyList<string> failed) = await Task.Run(() =>
                {
                    int removed = _repository.DeleteAll(out IReadOnlyList<string> failedFiles);
                    return (removed, failedFiles);
                }, _disposeCts.Token).ConfigureAwait(false);

                await DispatchAsync(() =>
                {
                    if (IsDisposed())
                    {
                        return;
                    }

                    IsDeleting = false;
                    if (failed.Count > 0)
                    {
                        SetFeedback(_localizer.Format(Area, "Error_DeleteAllPartial", deletedCount, failed.Count), isError: true);
                    }
                    else
                    {
                        SetFeedback(_localizer[Area, "Feedback_AllDeleted"], isError: false);
                    }
                }).ConfigureAwait(false);
            }
            else
            {
                await DispatchAsync(() =>
                {
                    if (!IsDisposed())
                    {
                        IsDeleting = false;
                    }
                }).ConfigureAwait(false);
            }

            await RefreshSessionsAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DispatchAsync(() =>
            {
                if (!IsDisposed())
                {
                    IsDeleting = false;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (!IsDisposed())
                {
                    IsDeleting = false;
                    SetFeedback(_localizer[Area, "Error_DeleteSession"], isError: true);
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanConfirmDelete() => ConfirmationKind != HistoryConfirmationKind.None && !IsDeleting;

    [RelayCommand]
    private void DismissFeedback()
    {
        FeedbackText = string.Empty;
        IsFeedbackError = false;
    }

    /// <summary>Returns metadata only — never includes transcript text or user search queries.</summary>
    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"HistoryViewModel {{ Enabled = {IsHistoryEnabled}, Sessions = {Sessions.Count}, DisplayedEntries = {Entries.Count}, ModalOpen = {IsAnyModalOpen} }}");

    public void Dispose()
    {
        ITimer? searchTimer;
        ITimer? loadingTimer;
        CancellationTokenSource? loadCts;
        CancellationTokenSource? exportCts;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            searchTimer = _searchTimer;
            _searchTimer = null;
            loadingTimer = _sessionsLoadingTimer;
            _sessionsLoadingTimer = null;
            _sessionsLoadingTimerMode = SessionsLoadingTimerMode.None;
            loadCts = _entryLoadCts;
            _entryLoadCts = null;
            exportCts = _exportCts;
            _exportCts = null;
        }

        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;

        searchTimer?.Dispose();
        loadingTimer?.Dispose();
        CancelAndDispose(loadCts);
        CancelAndDispose(exportCts);
        CancelAndDispose(_disposeCts);

        _loadedSessionEntries = [];
        _loadedSessionId = null;
        _exactSearchSessionTotal = null;
        TotalSessionCount = 0;
        Sessions = [];
        Entries = [];
        SelectedSession = null;
    }

    /// <summary>Test hook verifying monotonic culture-version rejection on out-of-order notifications.</summary>
    internal void ApplyCultureVersionForTest(long version, string cultureName)
    {
        ApplyCultureIfNewer(version, CultureInfo.GetCultureInfo(cultureName));
    }

    partial void OnSelectedSessionChanged(HistorySessionItemViewModel? value)
    {
        if (IsDisposed() || _suppressSelectionReload)
        {
            return;
        }

        DisarmSearchTimer();
        UpdateSuggestedExportFileName();

        if (value is null)
        {
            ClearLoadedEntries();
            RefreshDerivedLabels();
            return;
        }

        PendingLoadTask = StartLoadSelectedSession(value);
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (IsDisposed())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            DisarmSearchTimer();
            PendingLoadTask = RunSearchFilterAsync(string.Empty);
            return;
        }

        ArmSearchDebounceTimer();
    }

    partial void OnIsHistoryEnabledChanged(bool value)
    {
        if (_suppressSettingsWrites || IsDisposed())
        {
            return;
        }

        PendingWriteTask = PersistHistorySettingsAsync(enabled: value, retentionDays: SelectedRetentionDays);
    }

    partial void OnSelectedRetentionDaysChanged(int value)
    {
        if (_suppressSettingsWrites || IsDisposed())
        {
            return;
        }

        int clamped = Math.Clamp(value, SettingsLimits.MinRetentionDays, SettingsLimits.MaxRetentionDays);
        PendingWriteTask = PersistHistorySettingsAsync(enabled: IsHistoryEnabled, retentionDays: clamped);
    }

    private Task StartLoadSelectedSession(HistorySessionItemViewModel sessionItem)
    {
        long generation = Interlocked.Increment(ref _entryLoadGeneration);
        CancellationTokenSource cts = ResetEntryLoadCts();
        string sessionId = sessionItem.Id;
        string currentQuery = SearchQuery.Trim();

        if (!string.Equals(_loadedSessionId, sessionId, StringComparison.Ordinal))
        {
            ClearLoadedEntries();
        }

        IsLoadingEntries = true;

        return LoadSelectedSessionCoreAsync(sessionId, currentQuery, generation, cts.Token);
    }

    private async Task LoadSelectedSessionCoreAsync(
        string sessionId,
        string trimmedQuery,
        long generation,
        CancellationToken cancellationToken)
    {
        List<HistoryEntry> loaded = [];
        bool truncated = false;
        int totalSeen = 0;

        try
        {
            await Task.Run(() =>
            {
                foreach (HistoryEntry entry in _repository.ReadEntries(sessionId))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalSeen++;
                    if (loaded.Count < _maxLoadedEntries)
                    {
                        loaded.Add(entry);
                    }
                    else
                    {
                        truncated = true;
                        // Cap in-memory rows at _maxLoadedEntries; search and export stream the full file from disk on demand.
                        break;
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (IsDisposed() || generation != Volatile.Read(ref _entryLoadGeneration))
                {
                    return;
                }

                ClearLoadedEntries();
                IsLoadingEntries = false;
                SetFeedback(_localizer[Area, "Error_LoadEntries"], isError: true);
                RefreshDerivedLabels();
            }).ConfigureAwait(false);
            return;
        }

        if (trimmedQuery.Length > 0)
        {
            await DispatchAsync(() =>
            {
                if (IsDisposed() || generation != Volatile.Read(ref _entryLoadGeneration))
                {
                    return;
                }

                _loadedSessionId = sessionId;
                _loadedSessionEntries = loaded;
                _loadedSessionWasTruncated = truncated;
                _loadedSessionTotalCount = totalSeen;
            }).ConfigureAwait(false);

            await RunSearchFilterCoreAsync(sessionId, trimmedQuery, generation, cancellationToken).ConfigureAwait(false);
            return;
        }

        HistoryEntryItemViewModel[] rows = BuildEntryRows(loaded);
        await DispatchAsync(() =>
        {
            if (IsDisposed() || generation != Volatile.Read(ref _entryLoadGeneration))
            {
                return;
            }

            _loadedSessionId = sessionId;
            _loadedSessionEntries = loaded;
            _loadedSessionWasTruncated = truncated;
            _loadedSessionTotalCount = totalSeen;

            Entries = rows;
            IsEntryListTruncated = truncated;
            IsLoadingEntries = false;
            RefreshDerivedLabels();
        }).ConfigureAwait(false);
    }

    private Task RunSearchFilterAsync(string rawQuery)
    {
        if (IsDisposed() || SelectedSession is not { } selected)
        {
            return Task.CompletedTask;
        }

        long generation = Interlocked.Increment(ref _entryLoadGeneration);
        CancellationTokenSource cts = ResetEntryLoadCts();
        string trimmed = rawQuery.Trim();
        return RunSearchFilterCoreAsync(selected.Id, trimmed, generation, cts.Token);
    }

    private async Task RunSearchFilterCoreAsync(
        string sessionId,
        string trimmedQuery,
        long generation,
        CancellationToken cancellationToken)
    {
        bool useDiskStream = _loadedSessionWasTruncated || !string.Equals(_loadedSessionId, sessionId, StringComparison.Ordinal);
        IReadOnlyList<HistoryEntry> cached = _loadedSessionEntries;

        List<HistoryEntryItemViewModel> matched = [];
        bool truncated = false;
        int scannedCount = 0;

        try
        {
            await Task.Run(() =>
            {
                IEnumerable<HistoryEntry> source = useDiskStream
                    ? _repository.ReadEntries(sessionId)
                    : cached;

                foreach (HistoryEntry entry in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scannedCount++;
                    if (trimmedQuery.Length > 0 && !HistoryFormatting.MatchesSearch(entry, trimmedQuery))
                    {
                        continue;
                    }

                    if (matched.Count < _maxLoadedEntries)
                    {
                        matched.Add(new HistoryEntryItemViewModel(entry));
                    }
                    else
                    {
                        truncated = true;
                        break;
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (IsDisposed() || generation != Volatile.Read(ref _entryLoadGeneration))
                {
                    return;
                }

                IsLoadingEntries = false;
                SetFeedback(_localizer[Area, "Error_LoadEntries"], isError: true);
            }).ConfigureAwait(false);
            return;
        }

        await DispatchAsync(() =>
        {
            if (IsDisposed() || generation != Volatile.Read(ref _entryLoadGeneration))
            {
                return;
            }

            if (useDiskStream && !truncated)
            {
                _exactSearchSessionTotal = scannedCount;
            }

            Entries = matched;
            IsEntryListTruncated = truncated || (trimmedQuery.Length == 0 && _loadedSessionWasTruncated);
            IsLoadingEntries = false;
            RefreshDerivedLabels();
        }).ConfigureAwait(false);
    }

    private async Task PersistHistorySettingsAsync(bool enabled, int retentionDays)
    {
        try
        {
            await _controller.UpdateSettingsAsync(settings =>
            {
                settings.History.Enabled = enabled;
                settings.History.RetentionDays = Math.Clamp(
                    retentionDays,
                    SettingsLimits.MinRetentionDays,
                    SettingsLimits.MaxRetentionDays);
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await DispatchAsync(() =>
            {
                if (IsDisposed())
                {
                    return;
                }

                ApplySettingsSnapshot(new SettingsSnapshot(_controller.SettingsVersion, _controller.CurrentSettings));
                SetFeedback(_localizer[Area, "Error_SaveSettings"], isError: true);
            }).ConfigureAwait(false);
        }
    }

    private void ArmSearchDebounceTimer()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _searchTimer ??= _time.CreateTimer(OnSearchDebounceElapsed, state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _searchTimer.Change(SearchDebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void DisarmSearchTimer()
    {
        lock (_gate)
        {
            if (!_disposed && _searchTimer is not null)
            {
                _searchTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnSearchDebounceElapsed(object? state)
    {
        if (IsDisposed())
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!IsDisposed())
            {
                PendingLoadTask = RunSearchFilterAsync(SearchQuery);
            }
        });
    }

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        if (IsDisposed())
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!IsDisposed())
            {
                ApplySettingsSnapshot(snapshot);
            }
        });
    }

    private void ApplySettingsSnapshot(SettingsSnapshot snapshot)
    {
        if (snapshot.Version < _appliedSettingsVersion)
        {
            return;
        }

        _appliedSettingsVersion = snapshot.Version;
        HistorySettings history = snapshot.Settings.History ?? new HistorySettings();
        int clampedRetention = Math.Clamp(history.RetentionDays, SettingsLimits.MinRetentionDays, SettingsLimits.MaxRetentionDays);

        _suppressSettingsWrites = true;
        try
        {
            IsHistoryEnabled = history.Enabled;
            RetentionOptions = BuildRetentionOptions(clampedRetention, _localizer);
            SelectedRetentionDays = clampedRetention;
        }
        finally
        {
            _suppressSettingsWrites = false;
        }
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        if (IsDisposed())
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!IsDisposed())
            {
                ApplyCultureIfNewer(e.Version, e.Culture);
            }
        });
    }

    private void ApplyCultureIfNewer(long version, CultureInfo _)
    {
        if (version <= _appliedCultureVersion)
        {
            return;
        }

        _appliedCultureVersion = version;
        Copy = HistoryPageCopy.Create(_localizer);
        ExportFormatOptions = BuildExportFormatOptions(Copy, SelectedExportFormat);
        ExportContentOptions = BuildExportContentOptions(Copy, SelectedExportContent);
        RetentionOptions = BuildRetentionOptions(SelectedRetentionDays, _localizer);

        // Rebuild session row items so untitled fallbacks and language pair names switch culture cleanly.
        if (Sessions.Count > 0)
        {
            string? selectedId = SelectedSession?.Id;
            var rebuilt = new HistorySessionItemViewModel[Sessions.Count];
            HistorySessionItemViewModel? nextSelected = null;
            for (int i = 0; i < Sessions.Count; i++)
            {
                rebuilt[i] = new HistorySessionItemViewModel(Sessions[i].Session, _localizer);
                if (selectedId is not null && string.Equals(rebuilt[i].Id, selectedId, StringComparison.Ordinal))
                {
                    nextSelected = rebuilt[i];
                }
            }

            Sessions = rebuilt;
            if (nextSelected is not null)
            {
                _suppressSelectionReload = true;
                try
                {
                    SelectedSession = nextSelected;
                }
                finally
                {
                    _suppressSelectionReload = false;
                }
            }
        }

        if (ConfirmationKind == HistoryConfirmationKind.DeleteSession && SelectedSession is { } sel)
        {
            ConfirmationTitle = _localizer[Area, "ConfirmDeleteSession_Title"];
            ConfirmationBody = _localizer.Format(Area, "ConfirmDeleteSession_Body", sel.Title);
            ConfirmationConfirmLabel = _localizer[Area, "ConfirmDeleteSession_Confirm"];
        }
        else if (ConfirmationKind == HistoryConfirmationKind.DeleteAll)
        {
            int deleteCount = TotalSessionCount > 0 ? TotalSessionCount : Sessions.Count;
            ConfirmationTitle = _localizer[Area, "ConfirmDeleteAll_Title"];
            ConfirmationBody = _localizer.Format(Area, "ConfirmDeleteAll_Body", deleteCount);
            ConfirmationConfirmLabel = _localizer[Area, "ConfirmDeleteAll_Confirm"];
        }

        RefreshDerivedLabels();
    }

    private void RefreshDerivedLabels()
    {
        if (TotalSessionCount > Sessions.Count)
        {
            SessionsCountText = _localizer.Format(Area, "Sessions_CountTruncated", Sessions.Count, TotalSessionCount);
        }
        else
        {
            SessionsCountText = Sessions.Count == 1
                ? _localizer[Area, "Sessions_CountSingle"]
                : _localizer.Format(Area, "Sessions_Count", Sessions.Count);
        }

        string trimmedQuery = SearchQuery.Trim();
        int? knownTotal = _exactSearchSessionTotal
            ?? (!_loadedSessionWasTruncated && _loadedSessionTotalCount > 0 ? _loadedSessionTotalCount : null);
        if (trimmedQuery.Length > 0 && knownTotal is int total && total > 0 && !IsEntryListTruncated)
        {
            EntriesCountText = _localizer.Format(Area, "Entries_FilteredCount", Entries.Count, total);
        }
        else
        {
            EntriesCountText = Entries.Count == 1
                ? _localizer[Area, "Entries_CountSingle"]
                : _localizer.Format(Area, "Entries_Count", Entries.Count);
        }

        EntryTruncationNotice = IsEntryListTruncated
            ? _localizer.Format(Area, "Entries_TruncatedNotice", _maxLoadedEntries)
            : string.Empty;

        NoMatchesMessage = trimmedQuery.Length > 0
            ? _localizer.Format(Area, "Entries_NoMatches", trimmedQuery)
            : string.Empty;
    }

    private void UpdateSuggestedExportFileName()
    {
        SuggestedExportFileName = SelectedSession is { } selected
            ? HistoryFileName.SuggestExportFileName(selected.Session, SelectedExportFormat, SelectedExportContent)
            : string.Empty;
    }

    private void ClearLoadedEntries()
    {
        _loadedSessionEntries = [];
        _loadedSessionId = null;
        _loadedSessionWasTruncated = false;
        _loadedSessionTotalCount = 0;
        _exactSearchSessionTotal = null;
        Entries = [];
        IsEntryListTruncated = false;
    }

    private void SetFeedback(string message, bool isError)
    {
        FeedbackText = message;
        IsFeedbackError = isError;
    }

    private CancellationTokenSource ResetEntryLoadCts()
    {
        var next = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _entryLoadCts;
            _entryLoadCts = next;
        }

        CancelAndDispose(previous);
        return next;
    }

    private CancellationTokenSource ResetExportCts()
    {
        var next = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _exportCts;
            _exportCts = next;
        }

        CancelAndDispose(previous);
        return next;
    }

    private void CancelInFlightExport()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _exportCts;
            _exportCts = null;
        }

        CancelAndDispose(previous);
    }

    private void ReleaseExportCts(CancellationTokenSource completed)
    {
        bool shouldDispose = false;
        lock (_gate)
        {
            if (ReferenceEquals(_exportCts, completed))
            {
                _exportCts = null;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            completed.Dispose();
        }
    }

    private void BeginSessionsLoadingIndicator()
    {
        if (HasSessions || IsSessionsLoadingVisible)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _sessionsLoadingTimerMode = SessionsLoadingTimerMode.ShowDelay;
            _sessionsLoadingTimer ??= _time.CreateTimer(
                OnSessionsLoadingTimerElapsed,
                state: null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _sessionsLoadingTimer.Change(LoadingIndicatorDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void CompleteSessionsLoadingIndicator(bool hasSessionsOrError)
    {
        if (hasSessionsOrError || !IsSessionsLoadingVisible)
        {
            lock (_gate)
            {
                _sessionsLoadingTimerMode = SessionsLoadingTimerMode.None;
                if (!_disposed && _sessionsLoadingTimer is not null)
                {
                    _sessionsLoadingTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }

            IsSessionsLoadingVisible = false;
            return;
        }

        TimeSpan elapsed = _time.GetElapsedTime(_sessionsLoadingShownTimestamp);
        TimeSpan remaining = LoadingIndicatorMinVisible - elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            lock (_gate)
            {
                _sessionsLoadingTimerMode = SessionsLoadingTimerMode.None;
                if (!_disposed && _sessionsLoadingTimer is not null)
                {
                    _sessionsLoadingTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }

            IsSessionsLoadingVisible = false;
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _sessionsLoadingTimerMode = SessionsLoadingTimerMode.MinVisibleHold;
            _sessionsLoadingTimer ??= _time.CreateTimer(
                OnSessionsLoadingTimerElapsed,
                state: null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _sessionsLoadingTimer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnSessionsLoadingTimerElapsed(object? state)
    {
        SessionsLoadingTimerMode mode;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            mode = _sessionsLoadingTimerMode;
            _sessionsLoadingTimerMode = SessionsLoadingTimerMode.None;
        }

        if (mode == SessionsLoadingTimerMode.None)
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (mode == SessionsLoadingTimerMode.ShowDelay)
            {
                if (IsLoadingSessions && !HasSessions && !SessionsLoadFailed)
                {
                    _sessionsLoadingShownTimestamp = _time.GetTimestamp();
                    IsSessionsLoadingVisible = true;
                }
            }
            else if (mode == SessionsLoadingTimerMode.MinVisibleHold)
            {
                if (!IsLoadingSessions)
                {
                    IsSessionsLoadingVisible = false;
                }
            }
        });
    }

    private bool IsDisposed()
    {
        lock (_gate)
        {
            return _disposed;
        }
    }

    private Task DispatchAsync(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.InvokeAsync(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private static HistoryEntryItemViewModel[] BuildEntryRows(IReadOnlyList<HistoryEntry> entries)
    {
        if (entries.Count == 0)
        {
            return [];
        }

        var rows = new HistoryEntryItemViewModel[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            rows[i] = new HistoryEntryItemViewModel(entries[i]);
        }

        return rows;
    }

    private static IReadOnlyList<HistoryRetentionOption> BuildRetentionOptions(int currentDays, Localizer localizer)
    {
        var daysList = new List<int>(StandardRetentionPresets.Length + 1);
        daysList.AddRange(StandardRetentionPresets);
        if (!daysList.Contains(currentDays))
        {
            daysList.Add(currentDays);
            daysList.Sort();
        }

        var result = new HistoryRetentionOption[daysList.Count];
        for (int i = 0; i < daysList.Count; i++)
        {
            int d = daysList[i];
            result[i] = new HistoryRetentionOption(d, HistoryFormatting.FormatRetentionDays(d, localizer));
        }

        return result;
    }

    private static IReadOnlyList<HistoryExportFormatOption> BuildExportFormatOptions(HistoryPageCopy copy, HistoryExportFormat selected) =>
    [
        new HistoryExportFormatOption(HistoryExportFormat.Srt, copy.ExportFormatSrt, selected == HistoryExportFormat.Srt),
        new HistoryExportFormatOption(HistoryExportFormat.Vtt, copy.ExportFormatVtt, selected == HistoryExportFormat.Vtt),
        new HistoryExportFormatOption(HistoryExportFormat.Txt, copy.ExportFormatTxt, selected == HistoryExportFormat.Txt),
    ];

    private static IReadOnlyList<HistoryExportContentOption> BuildExportContentOptions(HistoryPageCopy copy, HistoryExportContent selected) =>
    [
        new HistoryExportContentOption(HistoryExportContent.Bilingual, copy.ExportContentBilingual, selected == HistoryExportContent.Bilingual),
        new HistoryExportContentOption(HistoryExportContent.Translation, copy.ExportContentTranslation, selected == HistoryExportContent.Translation),
        new HistoryExportContentOption(HistoryExportContent.Source, copy.ExportContentSource, selected == HistoryExportContent.Source),
    ];

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }
}
