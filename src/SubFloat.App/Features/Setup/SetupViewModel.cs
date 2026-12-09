using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Setup;

/// <summary>
/// View model for the 5-step first-run Setup window:
/// Language (one-click vi/en) -> Models (size + licence + link, explicit confirmation before any download) ->
/// Download (progress/pause/verify; captions start as soon as speech model is ready while translation downloads) ->
/// Listening test (live controller state + presenter preview) -> Done (triggers controller start without restart, AC17).
/// Zero polling timers; throttled progress updates via <see cref="TimeProvider"/>; monotonic version guards.
/// </summary>
public sealed partial class SetupViewModel : ObservableObject, IDisposable
{
    public const string ResourceArea = "Setup";
    public const int TotalSteps = 5;

    private static readonly TimeSpan ProgressThrottleInterval = TimeSpan.FromMilliseconds(100);

    private readonly ModelCatalog _catalog;
    private readonly IModelTransferService _transferService;
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IModelLinkOpener _linkOpener;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Action? _requestClose;
    private readonly Action? _openMainWindow;
    private readonly Action? _handoffBackgroundDownload;
    private readonly Lock _gate = new();
    private readonly HardwareProfile? _hardware;
    private bool _followRecommendation;

    private readonly List<ModelCatalogEntry> _downloadQueue = [];
    private int _currentQueueIndex;
    private string _lastUnacceptedLicenceSignature = string.Empty;
    private CancellationTokenSource? _downloadCts;
    private CaptionPresenter? _attachedPresenter;
    private long _appliedCultureVersion;
    private long _appliedStateVersion = -1;
    private long _appliedPresenterSeq = -1;
    private AppState _latestState;
    private ModelDownloadException? _lastDownloadError;
    private long _lastDownloadedBytes;
    private long _lastTotalBytes;
    private double _lastSpeedBytesPerSec;
    private TimeSpan? _lastEta;
    private bool _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed);

    public SetupViewModel(
        ModelCatalog catalog,
        IModelTransferService transferService,
        IShellController controller,
        Localizer localizer,
        IModelLinkOpener linkOpener,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null,
        Action? requestClose = null,
        Action? openMainWindow = null,
        Action? handoffBackgroundDownload = null,
        HardwareProfile? hardware = null,
        ISecretStore? secrets = null,
        ITranslationConnectionTester? connectionTester = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _transferService = transferService ?? throw new ArgumentNullException(nameof(transferService));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _linkOpener = linkOpener ?? throw new ArgumentNullException(nameof(linkOpener));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requestClose = requestClose;
        _openMainWindow = openMainWindow;
        _handoffBackgroundDownload = handoffBackgroundDownload;
        _secrets = secrets;
        _connectionTester = connectionTester;
        _useDedicatedMiniMaxKey = HasDedicatedMiniMaxKey();

        AppSettings initial = _controller.CurrentSettings;
        _latestState = _controller.State;
        InitializeMiniMaxRegion(initial.Translation.Endpoint);
        _isMiniMaxSelected = initial.Translation.Provider == TranslationProvider.OpenAiCompatible
            && initial.Translation.Endpoint.Preset == RemoteTranslationPreset.MiniMax
            && HasMiniMaxKey();

        SourceLanguages = [];
        foreach (LanguageInfo lang in LanguageCatalog.SourceLanguages)
        {
            SourceLanguages.Add(new SetupLanguageOptionViewModel(lang.Code, ResolveLanguageDisplay(lang)));
        }

        TargetLanguages = [];
        foreach (LanguageInfo lang in LanguageCatalog.TargetLanguages)
        {
            TargetLanguages.Add(new SetupLanguageOptionViewModel(lang.Code, ResolveLanguageDisplay(lang)));
        }

        // A first run starts on the realtime path (English on the streaming model); auto-detect stays one click away.
        _selectedSourceLanguage = FirstRunDefaults.SetupSource(initial.Languages);
        _selectedTargetLanguage = string.IsNullOrWhiteSpace(initial.Languages.Target)
            ? LanguageCatalog.DefaultTargetCode
            : initial.Languages.Target;

        // A budget CPU-only or 8 GiB machine cannot run the accurate default in real time: recommend what it can.
        // The GPU only counts once its probe has passed, so a first run (probe not run yet) is sized for the CPU.
        _hardware = hardware;
        _includeTranslation = true;
        string? recommendedSpeechId = RecommendSpeechModel(_selectedSourceLanguage);
        SpeechOptions = [];
        foreach (ModelCatalogEntry entry in _catalog.GetByRole(ModelRole.Asr))
        {
            if (!entry.IsPublished)
            {
                continue;
            }

            bool installed = _transferService.GetInstallInfo(entry).IsInstalled;
            bool recommended = string.Equals(entry.Id, recommendedSpeechId, StringComparison.Ordinal);
            SpeechOptions.Add(new SetupSpeechOptionViewModel(entry, installed, _localizer, recommended));
        }

        RequiredTranslationPacks = [];
        LicenceEntries = [];

        string defaultSpeechId = initial.Asr.ModelId;
        SetupSpeechOptionViewModel? configured = SpeechOptions.FirstOrDefault(o => string.Equals(o.Id, defaultSpeechId, StringComparison.OrdinalIgnoreCase));
        bool untouchedDefault = configured is { IsInstalled: false } &&
            string.Equals(defaultSpeechId, new AppSettings().Asr.ModelId, StringComparison.OrdinalIgnoreCase);
        if ((configured is null || untouchedDefault) && recommendedSpeechId is not null &&
            SpeechOptions.Any(o => string.Equals(o.Id, recommendedSpeechId, StringComparison.Ordinal)))
        {
            // First run (or the factory model never installed): start from the model sized for this machine and keep
            // following the recommendation (for example to the English-only model) until the user picks a model.
            defaultSpeechId = recommendedSpeechId;
            _followRecommendation = true;
        }
        else if (configured is null)
        {
            defaultSpeechId = _catalog.GetDefault(ModelRole.Asr)?.Id ?? SpeechOptions.FirstOrDefault()?.Id ?? string.Empty;
        }

        _selectedSpeechModelId = defaultSpeechId;

        SelectVietnameseCommand = new AsyncRelayCommand(() => SelectUiLanguageAsync("vi"));
        SelectEnglishCommand = new AsyncRelayCommand(() => SelectUiLanguageAsync("en"));
        ContinueFromLanguageCommand = new RelayCommand(ContinueFromLanguage);
        BackToLanguageCommand = new RelayCommand(BackToLanguage);
        SelectSpeechModelCommand = new RelayCommand<string>(SelectSpeechModel);
        ConfirmAndStartDownloadCommand = new AsyncRelayCommand(ConfirmAndStartDownloadAsync, () => CanConfirmDownload);
        PauseDownloadCommand = new RelayCommand(PauseDownload, () => CanPauseDownload);
        ResumeOrRetryDownloadCommand = new AsyncRelayCommand(ResumeOrRetryDownloadAsync, () => CanResumeOrRetryDownload);
        BackToModelsCommand = new RelayCommand(BackToModels);
        ContinueToListeningTestCommand = new RelayCommand(ContinueToListeningTest, () => CanContinueToListeningTest);
        StartOrRetryListeningCommand = new AsyncRelayCommand(StartOrRetryListeningAsync);
        ContinueToDoneCommand = new AsyncRelayCommand(ContinueToDoneAsync);
        FinishSetupCommand = new RelayCommand(FinishSetup);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        OpenLicenceUrlCommand = new RelayCommand<string>(OpenLicenceUrl);
        OpenActiveLicenceCommand = new RelayCommand(() => OpenLicenceUrl(ActiveLicenceUrl));

        SyncUiLanguageFlags();
        RebuildModelPlan();
        RefreshLocalizedText();
        ApplyControllerState(_controller.State, force: true);
        AttachPresenter(_controller.Presenter);

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.StateChanged += OnControllerStateChanged;
        _controller.PresenterChanged += OnControllerPresenterChanged;
    }

    public ObservableCollection<SetupLanguageOptionViewModel> SourceLanguages { get; }

    public ObservableCollection<SetupLanguageOptionViewModel> TargetLanguages { get; }

    public ObservableCollection<SetupSpeechOptionViewModel> SpeechOptions { get; }

    public ObservableCollection<SetupTranslationPackViewModel> RequiredTranslationPacks { get; }

    private string PreferredOfflinePack => OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(
        _controller.CurrentSettings.Translation.OfflineTier,
        (_hardware ?? HardwareProfile.Detect(_controller.CurrentSettings.Compute)).TotalMemoryBytes,
        _catalog.FindById(OfflineTranslationModelAdvisor.StandardPack) is { IsPublished: true });

    public ObservableCollection<SetupLicenceItemViewModel> LicenceEntries { get; }

    public IAsyncRelayCommand SelectVietnameseCommand { get; }

    public IAsyncRelayCommand SelectEnglishCommand { get; }

    public IRelayCommand ContinueFromLanguageCommand { get; }

    public IRelayCommand BackToLanguageCommand { get; }

    public IRelayCommand<string> SelectSpeechModelCommand { get; }

    public IAsyncRelayCommand ConfirmAndStartDownloadCommand { get; }

    public IRelayCommand PauseDownloadCommand { get; }

    public IAsyncRelayCommand ResumeOrRetryDownloadCommand { get; }

    public IRelayCommand BackToModelsCommand { get; }

    public IRelayCommand ContinueToListeningTestCommand { get; }

    public IAsyncRelayCommand StartOrRetryListeningCommand { get; }

    public IAsyncRelayCommand ContinueToDoneCommand { get; }

    public IRelayCommand FinishSetupCommand { get; }

    public IRelayCommand OpenSettingsCommand { get; }

    public IRelayCommand<string> OpenLicenceUrlCommand { get; }

    public IRelayCommand OpenActiveLicenceCommand { get; }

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

    public ModelDownloadErrorKind? LastDownloadErrorKind => _lastDownloadError?.Kind;

    public bool IsDownloadActive => DownloadState is SetupDownloadState.Starting
        or SetupDownloadState.Downloading
        or SetupDownloadState.Verifying
        or SetupDownloadState.SpeechReadyTranslationDownloading;

    [ObservableProperty]
    private SetupStep _currentStep = SetupStep.Language;

    [ObservableProperty]
    private bool _isStepLanguage = true;

    [ObservableProperty]
    private bool _isStepModels;

    [ObservableProperty]
    private bool _isStepDownload;

    [ObservableProperty]
    private bool _isStepListeningTest;

    [ObservableProperty]
    private bool _isStepDone;

    [ObservableProperty]
    private bool _isVietnameseUi = true;

    [ObservableProperty]
    private bool _isEnglishUi;

    [ObservableProperty]
    private string _selectedSourceLanguage = LanguageSettings.AutoDetect;

    [ObservableProperty]
    private string _selectedTargetLanguage = LanguageCatalog.DefaultTargetCode;

    [ObservableProperty]
    private string _selectedSpeechModelId = string.Empty;

    [ObservableProperty]
    private bool _includeTranslation = true;

    [ObservableProperty]
    private bool _canToggleTranslation = true;

    [ObservableProperty]
    private bool _hasRequiredTranslationPacks;

    [ObservableProperty]
    private bool _hasUnpublishedTranslationPacks;

    [ObservableProperty]
    private string _translationPlanNote = string.Empty;

    [ObservableProperty]
    private long _totalDownloadBytes;

    [ObservableProperty]
    private string _totalDownloadSizeText = string.Empty;

    [ObservableProperty]
    private bool _needsDownload;

    [ObservableProperty]
    private bool _licencesAccepted;

    [ObservableProperty]
    private bool _canConfirmDownload;

    [ObservableProperty]
    private string _confirmModelsActionLabel = string.Empty;

    [ObservableProperty]
    private SetupDownloadState _downloadState = SetupDownloadState.Idle;

    [ObservableProperty]
    private ModelStatusSeverity _downloadSeverity = ModelStatusSeverity.Neutral;

    [ObservableProperty]
    private bool _isSpeechReady;

    [ObservableProperty]
    private bool _captionsStarted;

    [ObservableProperty]
    private bool _isBackgroundTranslationDownloading;

    [ObservableProperty]
    private string _backgroundTranslationText = string.Empty;

    [ObservableProperty]
    private string _currentModelLabel = string.Empty;

    [ObservableProperty]
    private string _downloadStatusLabel = string.Empty;

    [ObservableProperty]
    private string _downloadDetailText = string.Empty;

    [ObservableProperty]
    private double _progressFraction;

    [ObservableProperty]
    private string _percentText = string.Empty;

    [ObservableProperty]
    private string _bytesProgressText = string.Empty;

    [ObservableProperty]
    private string _speedEtaText = string.Empty;

    [ObservableProperty]
    private string _activeLicenceLabel = string.Empty;

    [ObservableProperty]
    private string _activeLicenceUrl = string.Empty;

    [ObservableProperty]
    private bool _hasActiveLicenceUrl;

    [ObservableProperty]
    private bool _canPauseDownload;

    [ObservableProperty]
    private bool _canResumeOrRetryDownload;

    [ObservableProperty]
    private string _resumeOrRetryLabel = string.Empty;

    [ObservableProperty]
    private bool _showChooseSmallerModelAction;

    [ObservableProperty]
    private bool _canContinueToListeningTest;

    [ObservableProperty]
    private bool _canReturnToModelsFromDownload;

    [ObservableProperty]
    private string _liveStatusText = string.Empty;

    [ObservableProperty]
    private string _liveIssueDetailText = string.Empty;

    [ObservableProperty]
    private bool _hasLiveIssue;

    [ObservableProperty]
    private bool _showStartOrRetryListeningAction;

    [ObservableProperty]
    private string _startOrRetryListeningLabel = string.Empty;

    [ObservableProperty]
    private bool _hasLivePreviewText;

    [ObservableProperty]
    private string _previewSourceLine = string.Empty;

    [ObservableProperty]
    private string _previewTranslationLine = string.Empty;

    [ObservableProperty]
    private string _doneSummarySpeechValue = string.Empty;

    [ObservableProperty]
    private string _doneSummaryLanguagesValue = string.Empty;

    [ObservableProperty]
    private bool _hasLinkError;

    [ObservableProperty]
    private string _linkErrorMessage = string.Empty;

    // Localized chrome strings
    [ObservableProperty]
    private string _windowTitle = string.Empty;

    [ObservableProperty]
    private string _stepCounterText = string.Empty;

    [ObservableProperty]
    private string _stepLanguageLabel = string.Empty;

    [ObservableProperty]
    private string _stepModelsLabel = string.Empty;

    [ObservableProperty]
    private string _stepDownloadLabel = string.Empty;

    [ObservableProperty]
    private string _stepTestLabel = string.Empty;

    [ObservableProperty]
    private string _stepDoneLabel = string.Empty;

    [ObservableProperty]
    private string _languageHeading = string.Empty;

    [ObservableProperty]
    private string _languageSubtitle = string.Empty;

    [ObservableProperty]
    private string _interfaceLanguageLabel = string.Empty;

    [ObservableProperty]
    private string _vietnameseOptionLabel = string.Empty;

    [ObservableProperty]
    private string _englishOptionLabel = string.Empty;

    [ObservableProperty]
    private string _sourceLanguageLabel = string.Empty;

    [ObservableProperty]
    private string _targetLanguageLabel = string.Empty;

    [ObservableProperty]
    private string _languageDefaultNote = string.Empty;

    [ObservableProperty]
    private string _modelsHeading = string.Empty;

    [ObservableProperty]
    private string _modelsSubtitle = string.Empty;

    [ObservableProperty]
    private string _speechSectionLabel = string.Empty;

    [ObservableProperty]
    private string _translationSectionLabel = string.Empty;

    [ObservableProperty]
    private string _includeTranslationLabel = string.Empty;

    [ObservableProperty]
    private string _alreadyInstalledBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _recommendedBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _totalDownloadLabel = string.Empty;

    [ObservableProperty]
    private string _licenceSectionLabel = string.Empty;

    [ObservableProperty]
    private string _licenceCheckboxLabel = string.Empty;

    [ObservableProperty]
    private string _licenceRequiredHint = string.Empty;

    [ObservableProperty]
    private string _openLicenceLabel = string.Empty;

    [ObservableProperty]
    private string _downloadHeading = string.Empty;

    [ObservableProperty]
    private string _downloadSubtitle = string.Empty;

    [ObservableProperty]
    private string _pauseDownloadLabel = string.Empty;

    [ObservableProperty]
    private string _chooseSmallerModelLabel = string.Empty;

    [ObservableProperty]
    private string _continueToTestLabel = string.Empty;

    [ObservableProperty]
    private string _testHeading = string.Empty;

    [ObservableProperty]
    private string _testSubtitle = string.Empty;

    [ObservableProperty]
    private string _testStatusLabel = string.Empty;

    [ObservableProperty]
    private string _testPreviewWaitingText = string.Empty;

    [ObservableProperty]
    private string _doneHeading = string.Empty;

    [ObservableProperty]
    private string _doneSubtitle = string.Empty;

    [ObservableProperty]
    private string _doneSummarySpeechLabel = string.Empty;

    [ObservableProperty]
    private string _doneSummaryLanguagesLabel = string.Empty;

    [ObservableProperty]
    private string _doneHotkeysHeading = string.Empty;

    [ObservableProperty]
    private string _doneHotkeyShowHide = string.Empty;

    [ObservableProperty]
    private string _doneHotkeyLock = string.Empty;

    [ObservableProperty]
    private string _doneHotkeyMode = string.Empty;

    [ObservableProperty]
    private string _doneHotkeyPause = string.Empty;

    [ObservableProperty]
    private string _backActionLabel = string.Empty;

    [ObservableProperty]
    private string _continueActionLabel = string.Empty;

    [ObservableProperty]
    private string _finishActionLabel = string.Empty;

    [ObservableProperty]
    private string _openSettingsActionLabel = string.Empty;

    public async Task SelectUiLanguageAsync(string cultureCode)
    {
        if (_disposed || string.IsNullOrWhiteSpace(cultureCode))
        {
            return;
        }

        string normalized = cultureCode.Trim().ToLowerInvariant();
        if (normalized is not ("vi" or "en"))
        {
            return;
        }

        _localizer.SetCulture(normalized);
        SyncUiLanguageFlags();
        RefreshLocalizedText();

        try
        {
            await _controller.UpdateSettingsAsync(s => s.Ui.Language = normalized).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    public void ContinueFromLanguage()
    {
        if (_disposed)
        {
            return;
        }

        RebuildModelPlan();
        SetStep(SetupStep.Models);
    }

    public void BackToLanguage()
    {
        if (_disposed || IsDownloadActive)
        {
            return;
        }

        SetStep(SetupStep.Language);
    }

    public void SelectSpeechModel(string? modelId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(modelId))
        {
            return;
        }

        if (SpeechOptions.Any(o => string.Equals(o.Id, modelId, StringComparison.OrdinalIgnoreCase)))
        {
            // An explicit pick is kept when the source language changes later.
            _followRecommendation = false;
            SelectedSpeechModelId = modelId;
        }
    }

    /// <summary>The model the advisor sizes for this machine and <paramref name="sourceLanguage"/> (catalog default without a hardware profile).</summary>
    private string? RecommendSpeechModel(string? sourceLanguage)
        => _hardware is { } profile
            ? AsrModelAdvisor.Recommend(_catalog, profile, sourceLanguage, IsLocalTranslationActive(sourceLanguage))
            : _catalog.GetDefault(ModelRole.Asr)?.Id;

    private bool IsLocalTranslationActive(string? sourceLanguage)
    {
        if (!IncludeTranslation || string.Equals(sourceLanguage, SelectedTargetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Offline Opus-MT is active when MiniMax is not selected or no MiniMax key is configured yet.
        bool willUseMiniMax = IsMiniMaxSelected && HasMiniMaxKey();
        return !willUseMiniMax || DownloadOfflineFallback;
    }

    /// <summary>Moves the badge (and, until the user picks a model, the selection) to the model for the new source language.</summary>
    private void RefreshSpeechRecommendation()
    {
        if (_hardware is null)
        {
            return;
        }

        string? recommended = RecommendSpeechModel(SelectedSourceLanguage);
        foreach (SetupSpeechOptionViewModel option in SpeechOptions)
        {
            option.IsRecommended = string.Equals(option.Id, recommended, StringComparison.Ordinal);
        }

        if (_followRecommendation && recommended is not null &&
            SpeechOptions.Any(o => string.Equals(o.Id, recommended, StringComparison.Ordinal)))
        {
            SelectedSpeechModelId = recommended;
        }
    }

    public async Task ConfirmAndStartDownloadAsync()
    {
        if (IsDisposed || IsDownloadActive || IsTestingMiniMaxKey)
        {
            return;
        }

        if (IsMiniMaxSelected && IsTranslationChoiceAvailable && TakeMiniMaxKey?.Invoke() is { Length: > 0 } raw &&
            !await SaveMiniMaxKeyAsync(raw))
        {
            return;
        }

        if (IsDisposed)
        {
            return;
        }

        RebuildModelPlan();
        if (NeedsDownload && !LicencesAccepted)
        {
            return;
        }

        // If the user pasted a fresh MiniMax key in Auto mode and clicked Confirm directly without clicking Test,
        // run the bounded Auto-region probe now so China/International is resolved immediately (without blocking
        // offline completion if the probe fails).
        if (UseMiniMaxTranslation && SelectedMiniMaxRegion == MiniMaxRegion.Auto && !_miniMaxProbeCompleted)
        {
            await ProbeMiniMaxKeyForConfirmAsync();
            if (IsDisposed)
            {
                return;
            }
        }

        ModelCatalogEntry? speechEntry = _catalog.FindById(SelectedSpeechModelId);
        if (speechEntry is null || !speechEntry.IsPublished)
        {
            return;
        }

        bool useMiniMax = UseMiniMaxTranslation;
        bool useMiniMaxKey = _useDedicatedMiniMaxKey;
        bool useLocalTranslation = PlansOfflinePack && CanToggleTranslation;
        bool speechAlreadyInstalled = _transferService.GetInstallInfo(speechEntry).IsInstalled;

        // Build the exact download queue on the UI thread BEFORE persisting settings or starting transfers.
        List<ModelCatalogEntry> toDownload = [];
        if (!speechAlreadyInstalled)
        {
            toDownload.Add(speechEntry);
        }

        if (AsrModelAdvisor.IsStreaming(speechEntry.Id)
            && _catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish) is { IsPublished: true } punctEntry
            && !_transferService.GetInstallInfo(punctEntry).IsInstalled)
        {
            toDownload.Add(punctEntry);
        }

        if (useLocalTranslation)
        {
            foreach (SetupTranslationPackViewModel pack in RequiredTranslationPacks)
            {
                if (pack.IsPublished && !_transferService.GetInstallInfo(pack.Entry).IsInstalled)
                {
                    toDownload.Add(pack.Entry);
                }
            }
        }

        string uiLanguage = _localizer.CurrentCulture.TwoLetterISOLanguageName;
        string sourceLanguage = SelectedSourceLanguage;
        string targetLanguage = SelectedTargetLanguage;

        _downloadQueue.Clear();
        _downloadQueue.AddRange(toDownload);
        Volatile.Write(ref _currentQueueIndex, 0);
        _lastDownloadError = null;
        IsSpeechReady = speechAlreadyInstalled;
        CaptionsStarted = false;

        // Persist language, model selections, AND licence acceptances ONLY for models actually queued for download.
        try
        {
            await _controller.UpdateSettingsAsync(s =>
            {
                s.Ui.Language = uiLanguage;
                s.Languages.Source = sourceLanguage;
                s.Languages.SourceExplicit = true;
                s.Languages.Target = targetLanguage;
                s.Asr.ModelId = speechEntry.Id;
                s.Translation.Provider = useMiniMax ? TranslationProvider.OpenAiCompatible : TranslationProvider.Local;
                s.Translation.ModelId = Controller.TranslationPacks.FamilyId;
                s.Translation.DownloadOfflineFallback = useMiniMax && useLocalTranslation;
                if (useMiniMax)
                {
                    MiniMaxRegion configuredRegion = SelectedMiniMaxRegion;
                    MiniMaxRegion resolvedRegion = configuredRegion is MiniMaxRegion.International or MiniMaxRegion.China
                        ? configuredRegion
                        : _resolvedMiniMaxRegion;
                    MiniMaxRegion effectiveRegion = resolvedRegion is MiniMaxRegion.International or MiniMaxRegion.China
                        ? resolvedRegion
                        : MiniMaxRegion.International;
                    s.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
                    s.Translation.Endpoint.Region = configuredRegion;
                    s.Translation.Endpoint.ResolvedRegion = resolvedRegion;
                    s.Translation.Endpoint.DualRegionConsentGiven = configuredRegion == MiniMaxRegion.Auto;
                    s.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.GetMiniMaxBaseUrl(effectiveRegion);
                    s.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
                    s.Translation.Endpoint.UseDedicatedMiniMaxAccount = useMiniMaxKey;
                    s.Translation.ConsentGiven = true;
                }

                s.Captions.Mode = useMiniMax || useLocalTranslation ? CaptionMode.Dual : CaptionMode.Source;

                var acceptanceStore = new LicenceAcceptanceStore(s, _timeProvider);
                foreach (ModelCatalogEntry entry in toDownload)
                {
                    if (!acceptanceStore.HasAccepted(entry))
                    {
                        acceptanceStore.RecordAcceptance(entry);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (toDownload.Count == 0)
        {
            await StartCaptionsOnceAsync().ConfigureAwait(false);
            DispatchToUi(() =>
            {
                DownloadState = SetupDownloadState.Completed;
                IsBackgroundTranslationDownloading = false;
                CanContinueToListeningTest = true;
                UpdateDownloadCopyAndActions();
                SetStep(SetupStep.ListeningTest);
            });
            return;
        }

        // Captions start once the queue (the translation packs, here) is installed; see RunDownloadQueueAsync.
        DispatchToUi(() => SetStep(SetupStep.Download));
        await RunDownloadQueueAsync(toDownload).ConfigureAwait(false);
    }

    public void PauseDownload()
    {
        if (IsDisposed)
        {
            return;
        }

        CancelActiveDownloadCts();
    }

    public Task ResumeOrRetryDownloadAsync()
    {
        if (IsDisposed || IsDownloadActive || _downloadQueue.Count == 0 || Volatile.Read(ref _currentQueueIndex) >= _downloadQueue.Count)
        {
            return Task.CompletedTask;
        }

        ModelCatalogEntry[] snapshot = [.. _downloadQueue];
        return RunDownloadQueueAsync(snapshot);
    }

    public void BackToModels()
    {
        if (_disposed || IsDownloadActive)
        {
            return;
        }

        RebuildModelPlan();
        SetStep(SetupStep.Models);
    }

    public void ContinueToListeningTest()
    {
        if (_disposed || !CanContinueToListeningTest)
        {
            return;
        }

        SetStep(SetupStep.ListeningTest);
    }

    public async Task StartOrRetryListeningAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _controller.StartAsync().ConfigureAwait(false);
            DispatchToUi(() => CaptionsStarted = true);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    public async Task ContinueToDoneAsync()
    {
        if (_disposed)
        {
            return;
        }

        // AC17: completion ensures controller starts without restart if speech model is ready.
        if (IsSpeechReady && !CaptionsStarted && !_controller.State.IsActive)
        {
            await StartCaptionsOnceAsync().ConfigureAwait(false);
        }

        DispatchToUi(() =>
        {
            UpdateDoneSummary();
            SetStep(SetupStep.Done);
        });
    }

    public void FinishSetup()
    {
        if (_disposed)
        {
            return;
        }

        _requestClose?.Invoke();
    }

    public void OpenSettings()
    {
        if (_disposed)
        {
            return;
        }

        _openMainWindow?.Invoke();
        _requestClose?.Invoke();
    }

    public void OpenLicenceUrl(string? url)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (_linkOpener.TryOpenLicenceUrl(url))
        {
            HasLinkError = false;
            LinkErrorMessage = string.Empty;
        }
        else
        {
            HasLinkError = true;
            LinkErrorMessage = _localizer[ModelSizeFormatter.ResourceArea, "Error_LinkOpenFailed"];
        }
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

            SyncUiLanguageFlags();
            RefreshLocalizedText();
            ApplyControllerState(_latestState, force: true);
        });
    }

    public void Dispose()
    {
        bool shouldHandoffBackgroundTranslation = false;
        CancellationTokenSource? cts;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            cts = _downloadCts;
            _downloadCts = null;
            shouldHandoffBackgroundTranslation = IsSpeechReady && IsBackgroundTranslationDownloading;
        }

        TakeMiniMaxKey = null;
        CancelMiniMaxKeyTest();
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.StateChanged -= OnControllerStateChanged;
        _controller.PresenterChanged -= OnControllerPresenterChanged;
        DetachPresenter();

        if (cts is not null)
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

        if (shouldHandoffBackgroundTranslation)
        {
            try
            {
                _handoffBackgroundDownload?.Invoke();
            }
            catch (Exception)
            {
                // Best-effort handoff during window close.
            }
        }
    }

    partial void OnSelectedSourceLanguageChanged(string value)
    {
        if (!_disposed)
        {
            RefreshSpeechRecommendation();
            RebuildModelPlan();
            UpdateDoneSummary();
        }
    }

    partial void OnSelectedTargetLanguageChanged(string value)
    {
        if (!_disposed)
        {
            RefreshSpeechRecommendation();
            RebuildModelPlan();
            UpdateDoneSummary();
        }
    }

    partial void OnSelectedSpeechModelIdChanged(string value)
    {
        if (!_disposed)
        {
            RebuildModelPlan();
            UpdateDoneSummary();
        }
    }

    partial void OnIncludeTranslationChanged(bool value)
    {
        if (!_disposed)
        {
            OnPropertyChanged(nameof(ShowOfflineHint));
            RefreshSpeechRecommendation();
            RebuildModelPlan();
        }
    }

    partial void OnLicencesAcceptedChanged(bool value)
    {
        if (!_disposed)
        {
            UpdateConfirmState();
        }
    }

    private async Task RunDownloadQueueAsync(IReadOnlyList<ModelCatalogEntry> queue)
    {
        CancellationTokenSource? cts = TryCreateDownloadCts();
        if (cts is null)
        {
            return;
        }

        try
        {
            while (Volatile.Read(ref _currentQueueIndex) < queue.Count)
            {
                int currentIdx = Volatile.Read(ref _currentQueueIndex);
                ModelCatalogEntry entry = queue[currentIdx];
                int displayIndex = currentIdx + 1;
                int totalCount = queue.Count;
                bool isSpeech = entry.Role == ModelRole.Asr;

                ModelInstallInfo existing = _transferService.GetInstallInfo(entry);
                long initialPartial = existing.PartialBytes;
                long expectedTotal = entry.TotalBytes;

                DispatchToUi(() =>
                {
                    _lastDownloadError = null;
                    _lastDownloadedBytes = initialPartial;
                    _lastTotalBytes = expectedTotal;
                    _lastSpeedBytesPerSec = 0;
                    _lastEta = null;
                    DownloadState = isSpeech
                        ? SetupDownloadState.Starting
                        : IsSpeechReady
                            ? SetupDownloadState.SpeechReadyTranslationDownloading
                            : SetupDownloadState.Starting;
                    IsBackgroundTranslationDownloading = !isSpeech && IsSpeechReady;
                    ActiveLicenceLabel = entry.Licence;
                    ActiveLicenceUrl = entry.LicenceUrl;
                    HasActiveLicenceUrl = ShellModelLinkOpener.TryValidateHttpsUrl(entry.LicenceUrl, out _);
                    CurrentModelLabel = _localizer.Format(ResourceArea, "Download_CurrentModel", displayIndex, totalCount, entry.Id);
                    UpdateDownloadCopyAndActions();
                });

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
                    DispatchToUi(() => ApplyDownloadProgress(entry, snapshot, isSpeech));
                });

                await _transferService.DownloadAsync(entry, progress, cts.Token).ConfigureAwait(false);
                int nextIdx = Interlocked.Increment(ref _currentQueueIndex);

                if (isSpeech)
                {
                    bool more = nextIdx < queue.Count;
                    DispatchToUi(() => IsSpeechReady = true);

                    if (more)
                    {
                        // The translation pack the chosen languages need follows: the first captions wait for it, so the
                        // first run never starts untranslated. A pack that fails or is paused starts source captions.
                        DispatchToUi(() =>
                        {
                            DownloadState = SetupDownloadState.SpeechReadyTranslationDownloading;
                            IsBackgroundTranslationDownloading = true;
                            UpdateDownloadCopyAndActions();
                        });
                    }
                    else
                    {
                        await StartCaptionsOnceAsync().ConfigureAwait(false);
                    }
                }
            }

            // All queued models completed and verified: captions start with everything the default path needs.
            await StartCaptionsOnceAsync().ConfigureAwait(false);
            if (CaptionsStarted && _controller.State.TranslationIssue?.Code == AppIssueCode.TranslationModelMissing)
            {
                try
                {
                    await _controller.ExecuteFixAsync(AppFixAction.Retry).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }

            // Release CTS before publishing terminal state so follow-up commands never see an in-flight CTS (m3).
            ReleaseDownloadCts(cts);
            DispatchToUi(() =>
            {
                _lastDownloadError = null;
                _lastDownloadedBytes = _lastTotalBytes;
                DownloadState = SetupDownloadState.Completed;
                IsBackgroundTranslationDownloading = false;
                CanContinueToListeningTest = true;
                UpdateDownloadCopyAndActions();
            });
        }
        catch (OperationCanceledException)
        {
            long? savedPartial = null;
            int idx = Volatile.Read(ref _currentQueueIndex);
            if (idx < queue.Count)
            {
                ModelInstallInfo partial = _transferService.GetInstallInfo(queue[idx]);
                if (partial.PartialBytes > 0)
                {
                    savedPartial = partial.PartialBytes;
                }
            }

            ReleaseDownloadCts(cts);
            await StartSourceCaptionsIfSpeechReadyAsync().ConfigureAwait(false);
            DispatchToUi(() =>
            {
                if (savedPartial.HasValue)
                {
                    _lastDownloadedBytes = savedPartial.Value;
                }

                _lastSpeedBytesPerSec = 0;
                _lastEta = null;
                DownloadState = SetupDownloadState.Paused;
                IsBackgroundTranslationDownloading = false;
                UpdateDownloadCopyAndActions();
            });
        }
        catch (ModelDownloadException ex)
        {
            long? partialBytes = null;
            int idx = Volatile.Read(ref _currentQueueIndex);
            if (idx < queue.Count)
            {
                partialBytes = _transferService.GetInstallInfo(queue[idx]).PartialBytes;
            }

            ReleaseDownloadCts(cts);
            await StartSourceCaptionsIfSpeechReadyAsync().ConfigureAwait(false);
            DispatchToUi(() =>
            {
                if (partialBytes.HasValue)
                {
                    _lastDownloadedBytes = partialBytes.Value;
                }

                _lastDownloadError = ex;
                _lastSpeedBytesPerSec = 0;
                _lastEta = null;
                DownloadState = SetupDownloadState.Failed;
                IsBackgroundTranslationDownloading = false;
                UpdateDownloadCopyAndActions();
            });
        }
        catch (Exception ex)
        {
            int idx = Volatile.Read(ref _currentQueueIndex);
            string modelId = idx < queue.Count ? queue[idx].Id : SelectedSpeechModelId;
            var wrapped = new ModelDownloadException(ModelDownloadErrorKind.NetworkError, modelId, ex.Message, innerException: ex);
            ReleaseDownloadCts(cts);
            await StartSourceCaptionsIfSpeechReadyAsync().ConfigureAwait(false);
            DispatchToUi(() =>
            {
                _lastDownloadError = wrapped;
                _lastSpeedBytesPerSec = 0;
                _lastEta = null;
                DownloadState = SetupDownloadState.Failed;
                IsBackgroundTranslationDownloading = false;
                UpdateDownloadCopyAndActions();
            });
        }
        finally
        {
            ReleaseDownloadCts(cts);
        }
    }

    /// <summary>
    /// A translation pack that could not finish (paused, failed) must not hold captions back once the speech model is
    /// on disk: source captions start, and the controller translates as soon as the pack is installed.
    /// </summary>
    private async Task StartSourceCaptionsIfSpeechReadyAsync()
    {
        if (_disposed || !IsSpeechReady)
        {
            return;
        }

        await StartCaptionsOnceAsync().ConfigureAwait(false);
    }

    private async Task StartCaptionsOnceAsync()
    {
        if (_disposed || CaptionsStarted)
        {
            return;
        }

        try
        {
            await _controller.StartAsync().ConfigureAwait(false);
            DispatchToUi(() =>
            {
                CaptionsStarted = true;
                CanContinueToListeningTest = ListeningTestReady();
            });
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    /// <summary>
    /// The listening test needs captions running: they started, the whole queue is installed, or the speech model is
    /// ready and the translation pack stopped (paused or failed), so source captions run while it is retried.
    /// </summary>
    private bool ListeningTestReady() =>
        CaptionsStarted
        || DownloadState == SetupDownloadState.Completed
        || (IsSpeechReady && DownloadState is SetupDownloadState.Paused or SetupDownloadState.Failed);

    private void ApplyDownloadProgress(ModelCatalogEntry entry, ModelDownloadProgress snapshot, bool isSpeech)
    {
        _lastDownloadedBytes = snapshot.BytesDownloaded;
        _lastTotalBytes = snapshot.TotalBytes > 0 ? snapshot.TotalBytes : entry.TotalBytes;
        _lastSpeedBytesPerSec = snapshot.BytesPerSecond;
        _lastEta = snapshot.EstimatedRemaining;

        if (!isSpeech && IsSpeechReady)
        {
            DownloadState = snapshot.Phase == ModelDownloadPhase.Verifying
                ? SetupDownloadState.Verifying
                : SetupDownloadState.SpeechReadyTranslationDownloading;
            IsBackgroundTranslationDownloading = true;
        }
        else
        {
            DownloadState = snapshot.Phase switch
            {
                ModelDownloadPhase.Starting => SetupDownloadState.Starting,
                ModelDownloadPhase.Downloading => SetupDownloadState.Downloading,
                ModelDownloadPhase.Verifying => SetupDownloadState.Verifying,
                ModelDownloadPhase.Completed => SetupDownloadState.Completed,
                _ => SetupDownloadState.Downloading,
            };
        }

        UpdateDownloadCopyAndActions();
    }

    private void RebuildModelPlan()
    {
        foreach (SetupSpeechOptionViewModel option in SpeechOptions)
        {
            option.IsInstalled = _transferService.GetInstallInfo(option.Entry).IsInstalled;
            option.IsSelected = string.Equals(option.Id, SelectedSpeechModelId, StringComparison.OrdinalIgnoreCase);
            option.RefreshLocalizedText(_localizer);
        }

        RequiredTranslationPacks.Clear();
        HasUnpublishedTranslationPacks = false;

        bool isSameLanguage = !string.Equals(SelectedSourceLanguage, LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase)
            && string.Equals(SelectedSourceLanguage, SelectedTargetLanguage, StringComparison.OrdinalIgnoreCase);

        IsTranslationChoiceAvailable = !isSameLanguage;
        PlansOfflinePack = IncludeTranslation && !isSameLanguage && (!UseMiniMaxTranslation || DownloadOfflineFallback);

        if (isSameLanguage)
        {
            CanToggleTranslation = false;
            HasRequiredTranslationPacks = false;
            TranslationPlanNote = _localizer[ResourceArea, "Models_SameLanguageNote"];
        }
        else
        {
            string? effectiveSource = string.Equals(SelectedSourceLanguage, LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase)
                ? null
                : SelectedSourceLanguage;

            IReadOnlyList<string> packIds = Controller.TranslationPacks.Required(
                Controller.TranslationPacks.FamilyId,
                effectiveSource,
                SelectedTargetLanguage,
                _catalog,
                PreferredOfflinePack);

            foreach (string packId in packIds)
            {
                if (_catalog.FindById(packId) is not { } packEntry)
                {
                    continue;
                }

                if (!packEntry.IsPublished)
                {
                    HasUnpublishedTranslationPacks = true;
                }

                bool installed = _transferService.GetInstallInfo(packEntry).IsInstalled;
                RequiredTranslationPacks.Add(new SetupTranslationPackViewModel(packEntry, installed, _localizer));
            }

            bool anyPublishedPack = RequiredTranslationPacks.Any(p => p.IsPublished);
            CanToggleTranslation = anyPublishedPack;
            HasRequiredTranslationPacks = RequiredTranslationPacks.Count > 0;

            if (!IncludeTranslation && anyPublishedPack)
            {
                TranslationPlanNote = _localizer[ResourceArea, "Models_SourceOnlyNote"];
            }
            else if (HasUnpublishedTranslationPacks)
            {
                TranslationPlanNote = _localizer[ResourceArea, "Models_UnpublishedNote"];
            }
            else if (!anyPublishedPack)
            {
                TranslationPlanNote = _localizer[ResourceArea, "Models_NoPackNote"];
            }
            else
            {
                TranslationPlanNote = string.Empty;
            }
        }

        LicenceEntries.Clear();
        long downloadBytes = 0;
        var acceptanceStore = new LicenceAcceptanceStore(_controller.CurrentSettings, _timeProvider);
        List<string> unacceptedKeys = [];

        if (_catalog.FindById(SelectedSpeechModelId) is { IsPublished: true } speechEntry)
        {
            LicenceEntries.Add(new SetupLicenceItemViewModel(
                speechEntry.Id,
                speechEntry.Licence,
                speechEntry.LicenceUrl,
                speechEntry.Attribution));

            if (!_transferService.GetInstallInfo(speechEntry).IsInstalled)
            {
                downloadBytes += speechEntry.TotalBytes;
                if (!acceptanceStore.HasAccepted(speechEntry))
                {
                    unacceptedKeys.Add($"{speechEntry.Id}|{speechEntry.Licence}|{speechEntry.LicenceUrl}");
                }
            }

            if (AsrModelAdvisor.IsStreaming(speechEntry.Id)
                && _catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish) is { IsPublished: true } punctEntry)
            {
                LicenceEntries.Add(new SetupLicenceItemViewModel(
                    punctEntry.Id,
                    punctEntry.Licence,
                    punctEntry.LicenceUrl,
                    punctEntry.Attribution));

                if (!_transferService.GetInstallInfo(punctEntry).IsInstalled)
                {
                    downloadBytes += punctEntry.TotalBytes;
                    if (!acceptanceStore.HasAccepted(punctEntry))
                    {
                        unacceptedKeys.Add($"{punctEntry.Id}|{punctEntry.Licence}|{punctEntry.LicenceUrl}");
                    }
                }
            }
        }

        if (PlansOfflinePack)
        {
            foreach (SetupTranslationPackViewModel pack in RequiredTranslationPacks)
            {
                if (!pack.IsPublished)
                {
                    continue;
                }

                LicenceEntries.Add(new SetupLicenceItemViewModel(
                    pack.Id,
                    pack.Licence,
                    pack.LicenceUrl,
                    pack.Attribution));

                if (!pack.IsInstalled)
                {
                    downloadBytes += pack.Entry.TotalBytes;
                    if (!acceptanceStore.HasAccepted(pack.Entry))
                    {
                        unacceptedKeys.Add($"{pack.Id}|{pack.Licence}|{pack.LicenceUrl}");
                    }
                }
            }
        }

        TotalDownloadBytes = downloadBytes;
        NeedsDownload = downloadBytes > 0;
        TotalDownloadSizeText = downloadBytes > 0
            ? ModelSizeFormatter.FormatBytes(downloadBytes, _localizer.CurrentCulture)
            : _localizer[ResourceArea, "Models_ZeroDownload"];

        bool allNeededAlreadyAccepted = unacceptedKeys.Count == 0;
        if (!NeedsDownload || allNeededAlreadyAccepted)
        {
            _lastUnacceptedLicenceSignature = string.Empty;
            LicencesAccepted = true;
        }
        else
        {
            unacceptedKeys.Sort(StringComparer.OrdinalIgnoreCase);
            string signature = string.Join('\n', unacceptedKeys);
            if (!string.Equals(signature, _lastUnacceptedLicenceSignature, StringComparison.Ordinal))
            {
                _lastUnacceptedLicenceSignature = signature;
                LicencesAccepted = false;
            }
        }

        UpdateConfirmState();
    }

    private void UpdateConfirmState()
    {
        CanConfirmDownload = !IsDownloadActive && !IsTestingMiniMaxKey && (!NeedsDownload || LicencesAccepted);
        ConfirmModelsActionLabel = NeedsDownload
            ? _localizer[ResourceArea, "Models_ActionDownload"]
            : _localizer[ResourceArea, "Models_ActionContinueInstalled"];
        ConfirmAndStartDownloadCommand.NotifyCanExecuteChanged();
    }

    private void UpdateDownloadCopyAndActions()
    {
        long total = _lastTotalBytes > 0 ? _lastTotalBytes : 0L;
        double fraction = DownloadState == SetupDownloadState.Completed
            ? 1.0
            : total > 0 ? Math.Clamp((double)_lastDownloadedBytes / total, 0.0, 1.0) : 0.0;

        ProgressFraction = fraction;
        PercentText = ModelSizeFormatter.FormatPercent(fraction, _localizer.CurrentCulture);
        BytesProgressText = ModelSizeFormatter.FormatBytesProgress(_lastDownloadedBytes, total, _localizer.CurrentCulture);
        SpeedEtaText = DownloadState is SetupDownloadState.Downloading or SetupDownloadState.SpeechReadyTranslationDownloading
            ? ModelSizeFormatter.FormatSpeedAndEta(_lastSpeedBytesPerSec, _lastEta, _localizer)
            : string.Empty;

        BackgroundTranslationText = IsBackgroundTranslationDownloading
            ? _localizer.Format(ResourceArea, "Test_BackgroundTranslation", PercentText)
            : string.Empty;

        CanPauseDownload = DownloadState is SetupDownloadState.Starting
            or SetupDownloadState.Downloading
            or SetupDownloadState.Verifying
            or SetupDownloadState.SpeechReadyTranslationDownloading;
        CanResumeOrRetryDownload = DownloadState is SetupDownloadState.Paused or SetupDownloadState.Failed;
        CanReturnToModelsFromDownload = !IsDownloadActive && !IsSpeechReady;
        ShowChooseSmallerModelAction = DownloadState == SetupDownloadState.Failed
            && _lastDownloadError?.Kind is ModelDownloadErrorKind.DiskFull or ModelDownloadErrorKind.InsufficientDiskSpace
            && !IsSpeechReady;
        CanContinueToListeningTest = ListeningTestReady();

        switch (DownloadState)
        {
            case SetupDownloadState.Starting:
                DownloadSeverity = ModelStatusSeverity.Active;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Starting"];
                DownloadDetailText = string.Empty;
                break;

            case SetupDownloadState.Downloading:
                DownloadSeverity = ModelStatusSeverity.Active;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Downloading"];
                DownloadDetailText = string.Empty;
                break;

            case SetupDownloadState.Verifying:
                DownloadSeverity = ModelStatusSeverity.Active;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Verifying"];
                DownloadDetailText = IsSpeechReady
                    ? _localizer[ResourceArea, "Download_SpeechReadyNotice"]
                    : string.Empty;
                break;

            case SetupDownloadState.SpeechReadyTranslationDownloading:
                DownloadSeverity = ModelStatusSeverity.Success;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Downloading"];
                DownloadDetailText = _localizer[ResourceArea, "Download_SpeechReadyNotice"];
                break;

            case SetupDownloadState.Paused:
                DownloadSeverity = ModelStatusSeverity.Warning;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Paused"];
                DownloadDetailText = _localizer[ResourceArea, "Download_PausedNotice"];
                ResumeOrRetryLabel = _localizer[ResourceArea, "Download_ActionResume"];
                break;

            case SetupDownloadState.Failed:
                DownloadSeverity = ModelStatusSeverity.Error;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Failed"];
                DownloadDetailText = _lastDownloadError is not null
                    ? ModelSizeFormatter.FormatDownloadError(_lastDownloadError, _localizer)
                    : _localizer[ModelSizeFormatter.ResourceArea, "Error_Network"];
                ResumeOrRetryLabel = _localizer[ResourceArea, "Download_ActionRetry"];
                break;

            case SetupDownloadState.Completed:
                DownloadSeverity = ModelStatusSeverity.Success;
                DownloadStatusLabel = _localizer[ModelSizeFormatter.ResourceArea, "State_Verified"];
                DownloadDetailText = _localizer[ResourceArea, "Download_AllComplete"];
                break;

            default:
                DownloadSeverity = ModelStatusSeverity.Neutral;
                DownloadStatusLabel = string.Empty;
                DownloadDetailText = string.Empty;
                break;
        }

        PauseDownloadCommand.NotifyCanExecuteChanged();
        ResumeOrRetryDownloadCommand.NotifyCanExecuteChanged();
        ContinueToListeningTestCommand.NotifyCanExecuteChanged();
        UpdateConfirmState();
    }

    private void SetStep(SetupStep step)
    {
        CurrentStep = step;
        IsStepLanguage = step == SetupStep.Language;
        IsStepModels = step == SetupStep.Models;
        IsStepDownload = step == SetupStep.Download;
        IsStepListeningTest = step == SetupStep.ListeningTest;
        IsStepDone = step == SetupStep.Done;
        StepCounterText = _localizer.Format(ResourceArea, "StepCounter", (int)step + 1, TotalSteps);
    }

    private void SyncUiLanguageFlags()
    {
        string lang = _localizer.CurrentCulture.TwoLetterISOLanguageName;
        IsVietnameseUi = string.Equals(lang, "vi", StringComparison.OrdinalIgnoreCase);
        IsEnglishUi = !IsVietnameseUi;
    }

    private void RefreshLocalizedText()
    {
        WindowTitle = _localizer[ResourceArea, "Window_Title"];
        StepCounterText = _localizer.Format(ResourceArea, "StepCounter", (int)CurrentStep + 1, TotalSteps);
        StepLanguageLabel = _localizer[ResourceArea, "Step_Language"];
        StepModelsLabel = _localizer[ResourceArea, "Step_Models"];
        StepDownloadLabel = _localizer[ResourceArea, "Step_Download"];
        StepTestLabel = _localizer[ResourceArea, "Step_ListeningTest"];
        StepDoneLabel = _localizer[ResourceArea, "Step_Done"];

        LanguageHeading = _localizer[ResourceArea, "Language_Heading"];
        LanguageSubtitle = _localizer[ResourceArea, "Language_Subtitle"];
        InterfaceLanguageLabel = _localizer[ResourceArea, "Language_InterfaceLabel"];
        VietnameseOptionLabel = _localizer[ResourceArea, "Language_OptionVietnamese"];
        EnglishOptionLabel = _localizer[ResourceArea, "Language_OptionEnglish"];
        SourceLanguageLabel = _localizer[ResourceArea, "Language_SourceLabel"];
        TargetLanguageLabel = _localizer[ResourceArea, "Language_TargetLabel"];
        LanguageDefaultNote = _localizer[ResourceArea, "Language_DefaultNote"];

        ModelsHeading = _localizer[ResourceArea, "Models_Heading"];
        ModelsSubtitle = _localizer[ResourceArea, "Models_Subtitle"];
        SpeechSectionLabel = _localizer[ResourceArea, "Models_SpeechSection"];
        TranslationSectionLabel = _localizer[ResourceArea, "Models_TranslationSection"];
        IncludeTranslationLabel = _localizer[ResourceArea, "Models_IncludeTranslation"];
        AlreadyInstalledBadgeLabel = _localizer[ResourceArea, "Models_AlreadyInstalled"];
        RefreshTranslationSetupCopy();
        RecommendedBadgeLabel = _localizer[ModelSizeFormatter.ResourceArea, "Badge_Recommended"];
        TotalDownloadLabel = _localizer[ResourceArea, "Models_TotalDownloadLabel"];
        LicenceSectionLabel = _localizer[ResourceArea, "Models_LicenceSection"];
        LicenceCheckboxLabel = _localizer[ResourceArea, "Models_LicenceCheckbox"];
        LicenceRequiredHint = _localizer[ResourceArea, "Models_LicenceRequiredHint"];
        OpenLicenceLabel = _localizer[ModelSizeFormatter.ResourceArea, "Action_OpenLicence"];

        DownloadHeading = _localizer[ResourceArea, "Download_Heading"];
        DownloadSubtitle = _localizer[ResourceArea, "Download_Subtitle"];
        PauseDownloadLabel = _localizer[ResourceArea, "Download_ActionPause"];
        ChooseSmallerModelLabel = _localizer[ResourceArea, "Download_ActionChooseSmaller"];
        ContinueToTestLabel = _localizer[ResourceArea, "Download_ActionContinueToTest"];

        TestHeading = _localizer[ResourceArea, "Test_Heading"];
        TestSubtitle = _localizer[ResourceArea, "Test_Subtitle"];
        TestStatusLabel = _localizer[ResourceArea, "Test_StatusLabel"];
        TestPreviewWaitingText = _localizer[ResourceArea, "Test_PreviewWaiting"];

        DoneHeading = _localizer[ResourceArea, "Done_Heading"];
        DoneSubtitle = _localizer[ResourceArea, "Done_Subtitle"];
        DoneSummarySpeechLabel = _localizer[ResourceArea, "Done_SummarySpeech"];
        DoneSummaryLanguagesLabel = _localizer[ResourceArea, "Done_SummaryLanguages"];
        DoneHotkeysHeading = _localizer[ResourceArea, "Done_HotkeysHeading"];
        DoneHotkeyShowHide = _localizer[ResourceArea, "Done_HotkeyShowHide"];
        DoneHotkeyLock = _localizer[ResourceArea, "Done_HotkeyLock"];
        DoneHotkeyMode = _localizer[ResourceArea, "Done_HotkeyMode"];
        DoneHotkeyPause = _localizer[ResourceArea, "Done_HotkeyPause"];

        BackActionLabel = _localizer[ResourceArea, "Action_Back"];
        ContinueActionLabel = _localizer[ResourceArea, "Action_Continue"];
        FinishActionLabel = _localizer[ResourceArea, "Action_Finish"];
        OpenSettingsActionLabel = _localizer[ResourceArea, "Action_OpenSettings"];

        foreach (SetupLanguageOptionViewModel option in SourceLanguages)
        {
            if (LanguageCatalog.FindByCode(option.Code) is { } info)
            {
                option.Label = ResolveLanguageDisplay(info);
            }
        }

        foreach (SetupLanguageOptionViewModel option in TargetLanguages)
        {
            if (LanguageCatalog.FindByCode(option.Code) is { } info)
            {
                option.Label = ResolveLanguageDisplay(info);
            }
        }

        RebuildModelPlan();
        UpdateDownloadCopyAndActions();
        UpdateDoneSummary();

        if (HasLinkError)
        {
            LinkErrorMessage = _localizer[ModelSizeFormatter.ResourceArea, "Error_LinkOpenFailed"];
        }
    }

    private void UpdateDoneSummary()
    {
        DoneSummarySpeechValue = SelectedSpeechModelId;
        string sourceDisplay = LanguageCatalog.FindByCode(SelectedSourceLanguage) is { } srcInfo
            ? ResolveLanguageDisplay(srcInfo)
            : SelectedSourceLanguage;
        string targetDisplay = LanguageCatalog.FindByCode(SelectedTargetLanguage) is { } tgtInfo
            ? ResolveLanguageDisplay(tgtInfo)
            : SelectedTargetLanguage;
        DoneSummaryLanguagesValue = $"{sourceDisplay} → {targetDisplay}";
    }

    private string ResolveLanguageDisplay(LanguageInfo info)
    {
        bool isVi = string.Equals(_localizer.CurrentCulture.TwoLetterISOLanguageName, "vi", StringComparison.OrdinalIgnoreCase);
        return isVi ? info.VietnameseName : info.EnglishName;
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnControllerStateChanged(AppState state)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() => ApplyControllerState(state, force: false));
    }

    private void ApplyControllerState(AppState state, bool force)
    {
        lock (_gate)
        {
            if (!force && state.Version <= _appliedStateVersion)
            {
                return;
            }

            _appliedStateVersion = state.Version;
            _latestState = state;
        }

        StateText copy = StateCopy.Render(state, _localizer);
        LiveStatusText = copy.Status;
        HasLiveIssue = state.Issue is not null && state.Status == AppStatus.Error;
        LiveIssueDetailText = HasLiveIssue ? (copy.IssueDetail ?? copy.IssueTitle ?? string.Empty) : string.Empty;
        ShowStartOrRetryListeningAction = state.Status is AppStatus.Off or AppStatus.Error or AppStatus.Paused;
        StartOrRetryListeningLabel = state.Status == AppStatus.Error
            ? _localizer[ResourceArea, "Test_ActionRetryListening"]
            : _localizer[ResourceArea, "Test_ActionStartListening"];
    }

    private void OnControllerPresenterChanged(CaptionPresenter? presenter)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() => AttachPresenter(presenter));
    }

    private void AttachPresenter(CaptionPresenter? presenter)
    {
        DetachPresenter();
        if (presenter is null || _disposed)
        {
            return;
        }

        _attachedPresenter = presenter;
        _appliedPresenterSeq = -1;
        presenter.SnapshotChanged += OnPresenterSnapshotChanged;
        ApplyPresenterSnapshot(presenter.CurrentSnapshot);
    }

    private void DetachPresenter()
    {
        if (_attachedPresenter is not null)
        {
            _attachedPresenter.SnapshotChanged -= OnPresenterSnapshotChanged;
            _attachedPresenter = null;
        }
    }

    private void OnPresenterSnapshotChanged(object? sender, CaptionPresentationSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() => ApplyPresenterSnapshot(snapshot));
    }

    private void ApplyPresenterSnapshot(CaptionPresentationSnapshot snapshot)
    {
        lock (_gate)
        {
            if (snapshot.SequenceNumber <= _appliedPresenterSeq)
            {
                return;
            }

            _appliedPresenterSeq = snapshot.SequenceNumber;
        }

        string source = JoinLines(snapshot.SourceLines);
        string translation = JoinLines(snapshot.TranslationLines);

        PreviewSourceLine = source;
        PreviewTranslationLine = translation;
        HasLivePreviewText = source.Length > 0 || translation.Length > 0;
    }

    private static string JoinLines(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            string text = lines[i].Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(text.Trim());
        }

        return sb.ToString();
    }

    private CancellationTokenSource? TryCreateDownloadCts()
    {
        lock (_gate)
        {
            if (_disposed || _downloadCts is not null)
            {
                return null;
            }

            _downloadCts = new CancellationTokenSource();
            return _downloadCts;
        }
    }

    private void CancelActiveDownloadCts()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _downloadCts;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Completed concurrently.
            }
        }
    }

    private void ReleaseDownloadCts(CancellationTokenSource cts)
    {
        bool owned = false;
        lock (_gate)
        {
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
                owned = true;
            }
        }

        if (owned)
        {
            cts.Dispose();
        }
    }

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

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
