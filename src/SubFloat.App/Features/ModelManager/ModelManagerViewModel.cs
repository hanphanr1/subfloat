using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.ModelManager;

/// <summary>Selectable option for the Advanced ASR CPU threads row (0 = Auto, 1–4 = explicit override).</summary>
public sealed partial class AsrThreadOptionViewModel(int threads, string label, bool isSelected) : ObservableObject
{
    public int Threads { get; } = threads;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}

/// <summary>
/// View model for the Model Manager settings page: lists installed and available speech/translation models,
/// enforces explicit licence acceptance before any download starts, throttles progress callbacks via
/// <see cref="TimeProvider"/> (zero polling timers), and supports pause/resume, re-verify, delete, and active-model selection.
/// </summary>
public sealed partial class ModelManagerViewModel : ObservableObject, IDisposable
{
    public const string ResourceArea = ModelSizeFormatter.ResourceArea;

    private static readonly TimeSpan ProgressThrottleInterval = TimeSpan.FromMilliseconds(100);

    private readonly ModelCatalog _catalog;
    private readonly IModelTransferService _transferService;
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IModelLinkOpener _linkOpener;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Action? _openSetup;
    private HardwareProfile? _hardware;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ModelItemViewModel> _itemsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _activeOperations = new(StringComparer.OrdinalIgnoreCase);

    private AppSettings _currentSettings;
    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private bool _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed);

    public ModelManagerViewModel(
        ModelCatalog catalog,
        IModelTransferService transferService,
        IShellController controller,
        Localizer localizer,
        IModelLinkOpener linkOpener,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null,
        Action? openSetup = null,
        HardwareProfile? hardware = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _transferService = transferService ?? throw new ArgumentNullException(nameof(transferService));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _linkOpener = linkOpener ?? throw new ArgumentNullException(nameof(linkOpener));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _openSetup = openSetup;
        _hardware = hardware;

        _currentSettings = _controller.CurrentSettings;
        _appliedSettingsVersion = _controller.SettingsVersion;

        SpeechModels = [];
        TranslationPacks = [];
        OptionalTranslationModels = [];

        foreach (ModelCatalogEntry entry in _catalog.Entries)
        {
            ModelInstallInfo info = _transferService.GetInstallInfo(entry);
            var item = new ModelItemViewModel(entry, info, _localizer);
            _itemsById[entry.Id] = item;

            if (entry.Role is ModelRole.Asr or ModelRole.Punctuation)
            {
                SpeechModels.Add(item);
            }
            else if (item.IsOptionalQualityTier)
            {
                OptionalTranslationModels.Add(item);
            }
            else
            {
                TranslationPacks.Add(item);
            }
        }

        HasSpeechModels = SpeechModels.Count > 0;
        HasTranslationPacks = TranslationPacks.Count > 0;
        HasOptionalTranslationModels = OptionalTranslationModels.Count > 0;
        HasAnyModels = _itemsById.Count > 0;
        CanOpenSetup = _openSetup is not null;

        RefreshCommand = new RelayCommand(Refresh);
        OpenSetupCommand = new RelayCommand(OpenSetup, () => CanOpenSetup);
        PrimaryActionCommand = new AsyncRelayCommand<ModelItemViewModel>(RunPrimaryActionAsync);
        SecondaryActionCommand = new RelayCommand<ModelItemViewModel>(RunSecondaryAction);
        ConfirmLicenceCommand = new AsyncRelayCommand<ModelItemViewModel>(ConfirmLicenceAndDownloadAsync);
        CancelLicenceCommand = new RelayCommand<ModelItemViewModel>(CancelLicenceConfirmation);
        VerifyCommand = new AsyncRelayCommand<ModelItemViewModel>(VerifyModelAsync);
        RequestDeleteCommand = new RelayCommand<ModelItemViewModel>(RequestDelete);
        ConfirmDeleteCommand = new AsyncRelayCommand<ModelItemViewModel>(ConfirmDeleteAsync);
        CancelDeleteCommand = new RelayCommand<ModelItemViewModel>(CancelDelete);
        SelectActiveSpeechCommand = new AsyncRelayCommand<ModelItemViewModel>(SelectAsActiveSpeechModelAsync);
        OpenLicenceCommand = new RelayCommand<ModelItemViewModel>(OpenLicence);
        SelectAsrThreadsCommand = new AsyncRelayCommand<int>(SelectAsrThreadsAsync);

        int initialThreads = NormalizeAsrThreads(_currentSettings.Asr.Threads);
        AsrThreadChoices =
        [
            new AsrThreadOptionViewModel(0, _localizer[ResourceArea, "Advanced_AsrThreadsAuto"], initialThreads == 0),
            new AsrThreadOptionViewModel(1, "1", initialThreads == 1),
            new AsrThreadOptionViewModel(2, "2", initialThreads == 2),
            new AsrThreadOptionViewModel(3, "3", initialThreads == 3),
            new AsrThreadOptionViewModel(4, "4", initialThreads == 4),
        ];
        _selectedAsrThreads = initialThreads;

        ApplyActiveBadges();
        RefreshLocalizedLabels();
        UpdateSummary();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
    }

    public ObservableCollection<ModelItemViewModel> SpeechModels { get; }

    public ObservableCollection<ModelItemViewModel> TranslationPacks { get; }

    public ObservableCollection<ModelItemViewModel> OptionalTranslationModels { get; }

    public IRelayCommand RefreshCommand { get; }

    public IRelayCommand OpenSetupCommand { get; }

    public IAsyncRelayCommand<ModelItemViewModel> PrimaryActionCommand { get; }

    public IRelayCommand<ModelItemViewModel> SecondaryActionCommand { get; }

    public IAsyncRelayCommand<ModelItemViewModel> ConfirmLicenceCommand { get; }

    public IRelayCommand<ModelItemViewModel> CancelLicenceCommand { get; }

    public IAsyncRelayCommand<ModelItemViewModel> VerifyCommand { get; }

    public IRelayCommand<ModelItemViewModel> RequestDeleteCommand { get; }

    public IAsyncRelayCommand<ModelItemViewModel> ConfirmDeleteCommand { get; }

    public IRelayCommand<ModelItemViewModel> CancelDeleteCommand { get; }

    public IAsyncRelayCommand<ModelItemViewModel> SelectActiveSpeechCommand { get; }

    public IRelayCommand<ModelItemViewModel> OpenLicenceCommand { get; }

    public IReadOnlyList<AsrThreadOptionViewModel> AsrThreadChoices { get; }

    public IAsyncRelayCommand<int> SelectAsrThreadsCommand { get; }

    public long AppliedCultureVersion
    {
        get
        {
            lock (_gate)
            {
                return _appliedCultureVersion;
            }
        }
    }

    [ObservableProperty]
    private bool _hasSpeechModels;

    [ObservableProperty]
    private bool _hasTranslationPacks;

    [ObservableProperty]
    private bool _hasOptionalTranslationModels;

    [ObservableProperty]
    private bool _hasAnyModels;

    [ObservableProperty]
    private bool _canOpenSetup;

    [ObservableProperty]
    private bool _isActiveSpeechModelMissing;

    [ObservableProperty]
    private string _pageHeading = string.Empty;

    [ObservableProperty]
    private string _pageSubtitle = string.Empty;

    [ObservableProperty]
    private string _installedCountText = string.Empty;

    [ObservableProperty]
    private string _diskUsageText = string.Empty;

    [ObservableProperty]
    private string _openSetupLabel = string.Empty;

    [ObservableProperty]
    private string _refreshLabel = string.Empty;

    [ObservableProperty]
    private string _missingSpeechTitle = string.Empty;

    [ObservableProperty]
    private string _missingSpeechDetail = string.Empty;

    [ObservableProperty]
    private string _speechSectionTitle = string.Empty;

    [ObservableProperty]
    private string _speechSectionHint = string.Empty;

    [ObservableProperty]
    private string _translationSectionTitle = string.Empty;

    [ObservableProperty]
    private string _translationSectionHint = string.Empty;

    [ObservableProperty]
    private string _optionalTranslationSectionTitle = string.Empty;

    [ObservableProperty]
    private string _optionalTranslationSectionHint = string.Empty;

    [ObservableProperty]
    private string _recommendedBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _activeBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _requiredForPairBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _openLicenceLabel = string.Empty;

    [ObservableProperty]
    private string _acceptAndDownloadLabel = string.Empty;

    [ObservableProperty]
    private string _cancelLabel = string.Empty;

    [ObservableProperty]
    private string _verifyLabel = string.Empty;

    [ObservableProperty]
    private string _deleteLabel = string.Empty;

    [ObservableProperty]
    private string _confirmDeleteLabel = string.Empty;

    [ObservableProperty]
    private string _useModelLabel = string.Empty;

    [ObservableProperty]
    private string _emptyCatalogText = string.Empty;

    [ObservableProperty]
    private string _progressPauseHint = string.Empty;

    [ObservableProperty]
    private bool _hasLinkError;

    [ObservableProperty]
    private string _linkErrorMessage = string.Empty;

    [ObservableProperty]
    private int _selectedAsrThreads;

    [ObservableProperty]
    private string _advancedSectionTitle = string.Empty;

    [ObservableProperty]
    private string _asrThreadsLabel = string.Empty;

    [ObservableProperty]
    private string _asrThreadsHint = string.Empty;

    public ModelItemViewModel? FindModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return _itemsById.TryGetValue(modelId.Trim(), out ModelItemViewModel? item) ? item : null;
    }

    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        HasLinkError = false;
        LinkErrorMessage = string.Empty;

        foreach (ModelItemViewModel item in _itemsById.Values)
        {
            ModelInstallInfo info = _transferService.GetInstallInfo(item.Entry);
            item.ApplyDiskInfo(info, _localizer, preserveBusyOrError: true);
        }

        ApplyActiveBadges();
        UpdateSummary();
    }

    public void OpenSetup()
    {
        if (!_disposed)
        {
            _openSetup?.Invoke();
        }
    }

    public Task RequestDownloadAsync(ModelItemViewModel? item)
    {
        if (_disposed || item is null || !item.IsPublished || item.IsBusy)
        {
            return Task.CompletedTask;
        }

        var licences = new LicenceAcceptanceStore(_currentSettings, _timeProvider);
        if (!licences.HasAccepted(item.Entry))
        {
            item.EnterAwaitingLicence(_localizer);
            return Task.CompletedTask;
        }

        return DownloadInternalAsync(item);
    }

    public async Task ConfirmLicenceAndDownloadAsync(ModelItemViewModel? item)
    {
        if (_disposed || item is null || !item.IsPublished || item.IsBusy)
        {
            return;
        }

        try
        {
            await _controller.UpdateSettingsAsync(s =>
            {
                var store = new LicenceAcceptanceStore(s, _timeProvider);
                if (!store.HasAccepted(item.Entry))
                {
                    store.RecordAcceptance(item.Entry);
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _currentSettings = _controller.CurrentSettings;
        await DownloadInternalAsync(item).ConfigureAwait(false);
    }

    public void CancelLicenceConfirmation(ModelItemViewModel? item)
    {
        if (_disposed || item is null || item.State != ModelRowState.AwaitingLicence)
        {
            return;
        }

        item.ApplyDiskInfo(_transferService.GetInstallInfo(item.Entry), _localizer);
    }

    public void PauseDownload(ModelItemViewModel? item)
    {
        if (_disposed || item is null)
        {
            return;
        }

        CancelOperationFor(item.Id);
    }

    public void CancelDownload(ModelItemViewModel? item) => PauseDownload(item);

    public async Task VerifyModelAsync(ModelItemViewModel? item)
    {
        if (_disposed || item is null || !item.IsPublished || item.IsBusy)
        {
            return;
        }

        CancellationTokenSource? cts = TryBeginOperation(item.Id);
        if (cts is null)
        {
            return;
        }

        DispatchToUi(() => item.EnterVerifying(_localizer));

        try
        {
            ModelInstallInfo verified = await _transferService.VerifyAsync(item.Entry, cts.Token).ConfigureAwait(false);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDiskInfo(verified, _localizer);
                UpdateSummary();
            });
        }
        catch (OperationCanceledException)
        {
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDiskInfo(latest, _localizer);
                UpdateSummary();
            });
        }
        catch (Exception)
        {
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDiskInfo(latest with { State = ModelInstallState.Corrupt }, _localizer);
                UpdateSummary();
            });
        }
        finally
        {
            EndOperation(item.Id, cts);
        }
    }

    public void RequestDelete(ModelItemViewModel? item)
    {
        if (_disposed || item is null || item.IsBusy || !item.CanDelete)
        {
            return;
        }

        item.EnterConfirmDelete(_localizer);
    }

    public void CancelDelete(ModelItemViewModel? item)
    {
        if (_disposed || item is null || item.State != ModelRowState.ConfirmDelete)
        {
            return;
        }

        item.ApplyDiskInfo(_transferService.GetInstallInfo(item.Entry), _localizer);
    }

    public async Task ConfirmDeleteAsync(ModelItemViewModel? item)
    {
        if (_disposed || item is null || item.IsBusy)
        {
            return;
        }

        // Release active ASR or translation weights before deleting an in-use model so files are not locked (m4).
        bool isInUseSpeech = item.Role == ModelRole.Asr && item.IsActive;
        bool isInUseTranslation = item.Role == ModelRole.Translation && item.IsRequiredForCurrentLanguages;
        if ((isInUseSpeech || isInUseTranslation) && _controller.State.IsActive)
        {
            try
            {
                await _controller.StopAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }

        bool deleted;
        try
        {
            deleted = _transferService.Delete(item.Entry);
        }
        catch (Exception)
        {
            deleted = false;
        }

        ModelInstallInfo updated = _transferService.GetInstallInfo(item.Entry);
        DispatchToUi(() =>
        {
            if (deleted)
            {
                item.ApplyDiskInfo(updated, _localizer);
            }
            else
            {
                item.ApplyDeleteFailure(_localizer);
            }

            UpdateSummary();
        });
    }

    public async Task SelectAsActiveSpeechModelAsync(ModelItemViewModel? item)
    {
        if (_disposed || item is null || item.Role != ModelRole.Asr || !item.IsInstalledOnDisk || item.IsActive)
        {
            return;
        }

        try
        {
            await _controller.UpdateSettingsAsync(s => s.Asr.ModelId = item.Id).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _currentSettings = _controller.CurrentSettings;
        DispatchToUi(() =>
        {
            ApplyActiveBadges();
            UpdateSummary();
        });
    }

    public void OpenLicence(ModelItemViewModel? item)
    {
        if (_disposed || item is null || !item.HasLicenceUrl)
        {
            return;
        }

        if (_linkOpener.TryOpenLicenceUrl(item.LicenceUrl))
        {
            HasLinkError = false;
            LinkErrorMessage = string.Empty;
        }
        else
        {
            HasLinkError = true;
            LinkErrorMessage = _localizer[ResourceArea, "Error_LinkOpenFailed"];
        }
    }

    public async Task SelectAsrThreadsAsync(int threads)
    {
        if (_disposed || threads is < SettingsLimits.MinAsrThreads or > SettingsLimits.MaxAsrThreads)
        {
            return;
        }

        if (SelectedAsrThreads == threads && _currentSettings.Asr.Threads == threads)
        {
            return;
        }

        ApplySelectedAsrThreads(threads);

        try
        {
            await _controller.UpdateSettingsAsync(s => s.Asr.Threads = threads).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _currentSettings = _controller.CurrentSettings;
    }

    /// <summary>Applies culture updates strictly in monotonic <see cref="CultureChangedEventArgs.Version"/> order.</summary>
    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        DispatchToUi(() =>
        {
            lock (_gate)
            {
                if (e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedLabels();
            foreach (ModelItemViewModel item in _itemsById.Values)
            {
                item.RefreshLocalizedText(_localizer);
            }

            UpdateSummary();
        });
    }

    public void Dispose()
    {
        CancellationTokenSource[] toCancel;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            toCancel = [.. _activeOperations.Values];
            _activeOperations.Clear();
        }

        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;

        foreach (CancellationTokenSource cts in toCancel)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            cts.Dispose();
        }
    }

    private Task RunPrimaryActionAsync(ModelItemViewModel? item) =>
        item is null ? Task.CompletedTask : RequestDownloadAsync(item);

    private void RunSecondaryAction(ModelItemViewModel? item)
    {
        if (item is not null)
        {
            PauseDownload(item);
        }
    }

    private async Task DownloadInternalAsync(ModelItemViewModel item)
    {
        CancellationTokenSource? cts = TryBeginOperation(item.Id);
        if (cts is null)
        {
            return;
        }

        var initialProgress = new ModelDownloadProgress(
            item.Id,
            ModelDownloadPhase.Starting,
            item.DiskInfo.PartialBytes,
            item.Entry.TotalBytes,
            0,
            null);
        DispatchToUi(() => item.ApplyProgress(initialProgress, _localizer));

        long lastReportTicks = 0;
        ModelDownloadPhase? lastReportedPhase = null;
        var progress = new SyncProgress<ModelDownloadProgress>(snapshot =>
        {
            if (IsDisposed)
            {
                return;
            }

            long nowTicks = _timeProvider.GetTimestamp();
            bool phaseChanged = lastReportedPhase != snapshot.Phase;
            bool throttleElapsed = lastReportTicks == 0
                || _timeProvider.GetElapsedTime(lastReportTicks, nowTicks) >= ProgressThrottleInterval;

            if (!phaseChanged && snapshot.Phase == ModelDownloadPhase.Downloading && !throttleElapsed)
            {
                return;
            }

            lastReportTicks = nowTicks;
            lastReportedPhase = snapshot.Phase;
            DispatchToUi(() => item.ApplyProgress(snapshot, _localizer));
        });

        try
        {
            await _transferService.DownloadAsync(item.Entry, progress, cts.Token).ConfigureAwait(false);
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDiskInfo(latest with { State = ModelInstallState.Verified }, _localizer);
                ApplyActiveBadges();
                UpdateSummary();
            });
        }
        catch (OperationCanceledException)
        {
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            // Release in-flight CTS before publishing Paused so an immediate Resume click is never inert (m3).
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyPaused(latest, _localizer);
                UpdateSummary();
            });
        }
        catch (ModelDownloadException ex)
        {
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDownloadFailure(ex, latest, _localizer);
                UpdateSummary();
            });
        }
        catch (Exception ex)
        {
            ModelInstallInfo latest = _transferService.GetInstallInfo(item.Entry);
            var wrapped = new ModelDownloadException(ModelDownloadErrorKind.NetworkError, item.Id, ex.Message, innerException: ex);
            EndOperation(item.Id, cts);
            DispatchToUi(() =>
            {
                item.ApplyDownloadFailure(wrapped, latest, _localizer);
                UpdateSummary();
            });
        }
        finally
        {
            EndOperation(item.Id, cts);
        }
    }

    private CancellationTokenSource? TryBeginOperation(string modelId)
    {
        lock (_gate)
        {
            if (_disposed || _activeOperations.ContainsKey(modelId))
            {
                return null;
            }

            var cts = new CancellationTokenSource();
            _activeOperations[modelId] = cts;
            return cts;
        }
    }

    private void CancelOperationFor(string modelId)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _activeOperations.TryGetValue(modelId, out cts);
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Operation completed concurrently.
            }
        }
    }

    private void EndOperation(string modelId, CancellationTokenSource cts)
    {
        bool removed = false;
        lock (_gate)
        {
            if (_activeOperations.TryGetValue(modelId, out CancellationTokenSource? current) && ReferenceEquals(current, cts))
            {
                _activeOperations.Remove(modelId);
                removed = true;
            }
        }

        if (removed)
        {
            cts.Dispose();
        }
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (snapshot.Version <= _appliedSettingsVersion)
            {
                return;
            }

            _appliedSettingsVersion = snapshot.Version;
        }

        DispatchToUi(() =>
        {
            lock (_gate)
            {
                if (snapshot.Version < _appliedSettingsVersion)
                {
                    return;
                }
            }

            _currentSettings = snapshot.Settings;
            ApplySelectedAsrThreads(NormalizeAsrThreads(_currentSettings.Asr.Threads));
            ApplyActiveBadges();
            UpdateSummary();
        });
    }

    /// <summary>
    /// The speech model captions run on, by the controller's rule (<see cref="AsrModelAdvisor.ForSource"/>): the chosen
    /// model, except that a chosen streaming English model gives way to Whisper for other source languages.
    /// </summary>
    private string ActiveSpeechModelId() => AsrModelAdvisor.ForSource(
        _catalog, _currentSettings.Asr.ModelId, _currentSettings.Languages.Source, id => FindModel(id)?.IsInstalledOnDisk == true);

    private void ApplyActiveBadges()
    {
        string activeAsr = ActiveSpeechModelId();
        string? source = string.Equals(_currentSettings.Languages.Source, LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase)
            ? null
            : _currentSettings.Languages.Source;
        IReadOnlyList<string> requiredPacks = Controller.TranslationPacks.Required(
            _currentSettings.Translation.ModelId,
            source,
            _currentSettings.Languages.Target,
            _catalog,
            OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(
                _currentSettings.Translation.OfflineTier,
                (_hardware ??= HardwareProfile.Detect(_currentSettings.Compute)).TotalMemoryBytes,
                FindModel(OfflineTranslationModelAdvisor.StandardPack)?.IsInstalledOnDisk == true));
        var requiredSet = new HashSet<string>(requiredPacks, StringComparer.OrdinalIgnoreCase);

        foreach (ModelItemViewModel item in _itemsById.Values)
        {
            bool nextActive = item.Role == ModelRole.Asr
                && string.Equals(item.Id, activeAsr, StringComparison.OrdinalIgnoreCase);
            bool nextRequired = item.Role == ModelRole.Translation && requiredSet.Contains(item.Id);

            if (item.IsActive != nextActive || item.IsRequiredForCurrentLanguages != nextRequired)
            {
                item.IsActive = nextActive;
                item.IsRequiredForCurrentLanguages = nextRequired;
                item.RefreshLocalizedText(_localizer);
            }
        }
    }

    private void UpdateSummary()
    {
        int installedCount = 0;
        int publishedCount = 0;
        long totalInstalledBytes = 0;

        foreach (ModelItemViewModel item in _itemsById.Values)
        {
            if (item.IsPublished)
            {
                publishedCount++;
            }

            if (item.IsInstalledOnDisk)
            {
                installedCount++;
                totalInstalledBytes += item.InstalledBytesOnDisk;
            }
        }

        InstalledCountText = _localizer.Format(ResourceArea, "Summary_InstalledCount", installedCount, publishedCount);
        DiskUsageText = _localizer.Format(
            ResourceArea,
            "Summary_DiskUsage",
            ModelSizeFormatter.FormatBytes(totalInstalledBytes, _localizer.CurrentCulture));

        ModelItemViewModel? activeSpeech = FindModel(ActiveSpeechModelId());
        IsActiveSpeechModelMissing = activeSpeech is null || !activeSpeech.IsInstalledOnDisk;
    }

    private void RefreshLocalizedLabels()
    {
        PageHeading = _localizer[ResourceArea, "Page_Heading"];
        PageSubtitle = _localizer[ResourceArea, "Page_Subtitle"];
        OpenSetupLabel = _localizer[ResourceArea, "Summary_ActionOpenSetup"];
        RefreshLabel = _localizer[ResourceArea, "Summary_ActionRefresh"];
        MissingSpeechTitle = _localizer[ResourceArea, "Banner_MissingSpeechTitle"];
        MissingSpeechDetail = _localizer[ResourceArea, "Banner_MissingSpeechDetail"];
        SpeechSectionTitle = _localizer[ResourceArea, "Section_SpeechTitle"];
        SpeechSectionHint = _localizer[ResourceArea, "Section_SpeechHint"];
        TranslationSectionTitle = _localizer[ResourceArea, "Section_TranslationTitle"];
        TranslationSectionHint = _localizer[ResourceArea, "Section_TranslationHint"];
        OptionalTranslationSectionTitle = _localizer[ResourceArea, "Section_OptionalTranslationTitle"];
        OptionalTranslationSectionHint = _localizer[ResourceArea, "Section_OptionalTranslationHint"];
        RecommendedBadgeLabel = _localizer[ResourceArea, "Badge_Recommended"];
        ActiveBadgeLabel = _localizer[ResourceArea, "Badge_Active"];
        RequiredForPairBadgeLabel = _localizer[ResourceArea, "Badge_RequiredForPair"];
        OpenLicenceLabel = _localizer[ResourceArea, "Action_OpenLicence"];
        AcceptAndDownloadLabel = _localizer[ResourceArea, "Action_AcceptAndDownload"];
        CancelLabel = _localizer[ResourceArea, "Action_Cancel"];
        VerifyLabel = _localizer[ResourceArea, "Action_Verify"];
        DeleteLabel = _localizer[ResourceArea, "Action_Delete"];
        ConfirmDeleteLabel = _localizer[ResourceArea, "Action_ConfirmDelete"];
        UseModelLabel = _localizer[ResourceArea, "Action_UseModel"];
        EmptyCatalogText = _localizer[ResourceArea, "Empty_Catalog"];
        ProgressPauseHint = _localizer[ResourceArea, "Progress_PauseOnNavigateHint"];
        AdvancedSectionTitle = _localizer[ResourceArea, "Section_AdvancedTitle"];
        AsrThreadsLabel = _localizer[ResourceArea, "Advanced_AsrThreadsLabel"];
        AsrThreadsHint = _localizer[ResourceArea, "Advanced_AsrThreadsHint"];
        AsrThreadChoices[0].Label = _localizer[ResourceArea, "Advanced_AsrThreadsAuto"];

        if (HasLinkError)
        {
            LinkErrorMessage = _localizer[ResourceArea, "Error_LinkOpenFailed"];
        }
    }

    private void ApplySelectedAsrThreads(int threads)
    {
        SelectedAsrThreads = threads;
        for (int i = 0; i < AsrThreadChoices.Count; i++)
        {
            AsrThreadChoices[i].IsSelected = AsrThreadChoices[i].Threads == threads;
        }
    }

    private static int NormalizeAsrThreads(int threads) =>
        threads is >= SettingsLimits.MinAsrThreads and <= SettingsLimits.MaxAsrThreads ? threads : 0;

    private void DispatchToUi(Action action)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!IsDisposed)
            {
                action();
            }
        });
    }

    /// <summary>Synchronous <see cref="IProgress{T}"/> adapter without <see cref="SynchronizationContext"/> capture.</summary>
    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
