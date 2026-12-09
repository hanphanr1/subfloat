using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>One entry of a language picker.</summary>
public sealed partial class LanguageOptionViewModel(string code, string label) : ObservableObject
{
    public string Code { get; } = code;

    [ObservableProperty]
    private string _label = label;
}

/// <summary>One selectable MiniMax model option (verified official model ID or custom sentinel).</summary>
public sealed partial class ModelPresetOptionViewModel(string modelId, string label) : ObservableObject
{
    public string ModelId { get; } = modelId;

    [ObservableProperty]
    private string _label = label;
}

/// <summary>One glossary row with an inline edit buffer.</summary>
public sealed partial class GlossaryRowViewModel(string source, string target) : ObservableObject
{
    [ObservableProperty]
    private string _source = source;

    [ObservableProperty]
    private string _target = target;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editSource = source;

    [ObservableProperty]
    private string _editTarget = target;

    [ObservableProperty]
    private string _editError = string.Empty;
}

/// <summary>
/// Translation page: language pair, translator choice (on this PC / OpenAI-compatible API), endpoint with one-time
/// consent for non-loopback hosts, API key status (never the value), "Test connection" and the glossary.
/// </summary>
/// <remarks>
/// <para>
/// Every change is written through <see cref="IShellController.UpdateSettingsAsync"/> as a field-scoped edit applied to
/// the controller's latest settings, so concurrent changes from other surfaces are never overwritten, and the
/// controller applies them live (no restart). Writes happen only on explicit user actions; nothing polls.
/// </para>
/// <para>
/// The API key goes straight from the input to <see cref="ISecretStore"/> on a worker thread. The view model keeps no
/// copy: it exposes only <see cref="IsKeySaved"/>. Store errors show fixed copy, never exception text.
/// </para>
/// <para>
/// "Test connection" is cancellable, bounded by <see cref="TestTimeout"/> on the injected <see cref="TimeProvider"/>,
/// and cancelled on <see cref="Dispose"/>.
/// </para>
/// </remarks>
public sealed partial class TranslationSettingsViewModel : ObservableObject, IDisposable
{
    /// <summary>Upper bound for one connection test (the engine itself stops a single attempt after 8 s).</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private const string Area = TranslationPageCopy.Area;

    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly ISecretStore _secrets;
    private readonly ITranslationConnectionTester _tester;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly HashSet<string> _editingSources = new(StringComparer.Ordinal);

    private TranslationSettings _persisted = new();
    private string _persistedSource = LanguageSettings.AutoDetect;
    private string _persistedTarget = LanguageCatalog.DefaultTargetCode;
    private ConnectionTestRequest? _pendingConsent;
    private CancellationTokenSource? _testCts;
    private long _testGeneration;
    private long _keyStateVersion;
    private long _appliedSettingsVersion = -1;
    private long _appliedCultureVersion;
    private RemoteTranslationPreset _connectionPreset = RemoteTranslationPreset.Custom;
    private MiniMaxRegion _connectionConfiguredRegion = MiniMaxRegion.Auto;
    private MiniMaxRegion _connectionResolvedRegion = MiniMaxRegion.Auto;
    private ConnectionTestState? _connectionInternationalState;
    private ConnectionTestState? _connectionChinaState;
    private bool _remoteSelectionPending;
    private bool _suppressWrites;
    private bool _disposed;

    public TranslationSettingsViewModel(
        IShellController controller,
        Localizer localizer,
        ISecretStore secrets,
        ITranslationConnectionTester tester,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _tester = tester ?? throw new ArgumentNullException(nameof(tester));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _time = timeProvider ?? TimeProvider.System;

        _copy = TranslationPageCopy.Create(_localizer);
        SourceLanguages = new ObservableCollection<LanguageOptionViewModel>(
            LanguageCatalog.SourceLanguages.Select(l => new LanguageOptionViewModel(l.Code, l.GetDisplayName(_localizer))));
        TargetLanguages = new ObservableCollection<LanguageOptionViewModel>(
            LanguageCatalog.TargetLanguages.Select(l => new LanguageOptionViewModel(l.Code, l.GetDisplayName(_localizer))));
        MiniMaxModelOptions = new ObservableCollection<ModelPresetOptionViewModel>(BuildMiniMaxModelOptions(_copy));
        MiniMaxRegionOptions =
        [
            new(nameof(MiniMaxRegion.Auto), _localizer[Area, "MiniMax_RegionAuto"]),
            new(nameof(MiniMaxRegion.International), _localizer[Area, "MiniMax_RegionInternational"]),
            new(nameof(MiniMaxRegion.China), _localizer[Area, "MiniMax_RegionChina"]),
        ];
        OfflineTiers =
        [
            new(nameof(OfflineTranslationTier.Auto), _localizer[Area, "Offline_Auto"]),
            new(nameof(OfflineTranslationTier.Standard), _localizer[Area, "Offline_Standard"]),
            new(nameof(OfflineTranslationTier.Light), _localizer[Area, "Offline_Light"]),
        ];
        RefreshDerivedText();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
    }

    public ObservableCollection<LanguageOptionViewModel> SourceLanguages { get; }

    public ObservableCollection<LanguageOptionViewModel> TargetLanguages { get; }

    public ObservableCollection<ModelPresetOptionViewModel> MiniMaxModelOptions { get; }

    public IReadOnlyList<LanguageOptionViewModel> MiniMaxRegionOptions { get; }

    public IReadOnlyList<LanguageOptionViewModel> OfflineTiers { get; }

    public string OfflineTierLabel => _localizer[Area, "Offline_Quality"];

    [ObservableProperty]
    private string _selectedOfflineTierCode = nameof(OfflineTranslationTier.Auto);

    [ObservableProperty]
    private string _selectedMiniMaxRegionCode = nameof(MiniMaxRegion.Auto);

    public MiniMaxRegion SelectedMiniMaxRegion =>
        Enum.TryParse(SelectedMiniMaxRegionCode, out MiniMaxRegion region) ? region : MiniMaxRegion.Auto;

    public ObservableCollection<GlossaryRowViewModel> GlossaryEntries { get; } = [];

    /// <summary>The newest language write (tests await it; the UI does not need to).</summary>
    public Task PendingWrite { get; private set; } = Task.CompletedTask;

    public string KeySaveLabel => IsKeySaved ? Copy.KeyReplace : Copy.KeySave;

    [ObservableProperty]
    private TranslationPageCopy _copy;

    [ObservableProperty]
    private string _selectedSourceCode = LanguageSettings.AutoDetect;

    [ObservableProperty]
    private string _selectedTargetCode = LanguageCatalog.DefaultTargetCode;

    [ObservableProperty]
    private bool _isSameLanguage;

    [ObservableProperty]
    private bool _isLocalSelected = true;

    [ObservableProperty]
    private bool _isRemoteSelected;

    [ObservableProperty]
    private RemoteTranslationPreset _selectedPreset = RemoteTranslationPreset.Custom;

    [ObservableProperty]
    private bool _isMiniMaxPresetSelected;

    [ObservableProperty]
    private bool _isCustomPresetSelected = true;

    [ObservableProperty]
    private string _selectedMiniMaxModelChoice = RemoteTranslationPresets.MiniMaxDefaultModel;

    [ObservableProperty]
    private string _endpointUrl = string.Empty;

    [ObservableProperty]
    private string _endpointModel = string.Empty;

    [ObservableProperty]
    private string _endpointError = string.Empty;

    [ObservableProperty]
    private string _endpointHint = string.Empty;

    [ObservableProperty]
    private string _endpointStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasUnsavedEndpointChanges;

    [ObservableProperty]
    private string _saveErrorText = string.Empty;

    [ObservableProperty]
    private bool _isConsentDialogOpen;

    [ObservableProperty]
    private string _consentTitle = string.Empty;

    [ObservableProperty]
    private string _consentBody = string.Empty;

    [ObservableProperty]
    private bool _isRemoteIndicatorVisible;

    [ObservableProperty]
    private string _remoteIndicatorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeySaveLabel))]
    [NotifyCanExecuteChangedFor(nameof(RemoveKeyCommand))]
    private bool _isKeySaved;

    [ObservableProperty]
    private string _keyStatusText = string.Empty;

    [ObservableProperty]
    private string _keyError = string.Empty;

    [ObservableProperty]
    private ConnectionTestState _connectionState;

    [ObservableProperty]
    private string _connectionStatusText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelTestCommand))]
    private bool _isTesting;

    /// <summary>
    /// Only the saved (and, for a non-loopback host, consented) endpoint is ever probed, so the stored key is never
    /// sent to an address the user typed but has not agreed to.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    private bool _canTestConnection;

    [ObservableProperty]
    private string _testBlockedHint = string.Empty;

    [ObservableProperty]
    private bool _isConnectionOk;

    [ObservableProperty]
    private bool _isConnectionProblem;

    [ObservableProperty]
    private string _newGlossarySource = string.Empty;

    [ObservableProperty]
    private string _newGlossaryTarget = string.Empty;

    [ObservableProperty]
    private string _glossaryError = string.Empty;

    [ObservableProperty]
    private string _glossaryCountText = string.Empty;

    [ObservableProperty]
    private bool _isGlossaryEmpty = true;

    /// <summary>Copy for a connection state in the current culture (empty for <see cref="ConnectionTestState.Idle"/>).</summary>
    public static string DescribeConnectionState(Localizer localizer, ConnectionTestState state)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string? key = state switch
        {
            ConnectionTestState.Testing => "Test_Testing",
            ConnectionTestState.Ok => "Test_Ok",
            ConnectionTestState.Timeout => "Test_Timeout",
            ConnectionTestState.KeyRejected => "Test_KeyRejected",
            ConnectionTestState.HttpRefused => "Test_HttpRefused",
            ConnectionTestState.NetworkError => "Test_NetworkError",
            ConnectionTestState.InvalidEndpoint => "Test_InvalidEndpoint",
            ConnectionTestState.EndpointError => "Test_EndpointError",
            ConnectionTestState.Cancelled => "Test_Cancelled",
            ConnectionTestState.ModelNotFound => "Test_ModelNotFound",
            ConnectionTestState.InsufficientBalance => "Test_InsufficientBalance",
            ConnectionTestState.RateLimited => "Test_RateLimited",
            _ => null,
        };

        return key is null ? string.Empty : localizer.Format(Area, key, (int)TestTimeout.TotalSeconds);
    }

    /// <summary>
    /// Region-aware connection status copy: shows the concrete MiniMax region on success
    /// (for example "Đã kết nối MiniMax (Trung Quốc)" / "Connected to MiniMax (China)"), preserves mixed
    /// Auto-probe outcomes (never claiming both hosts rejected a key when one timed out or was unreachable),
    /// and shows distinct billing/rate-limit/region guidance.
    /// </summary>
    public static string DescribeConnectionState(
        Localizer localizer,
        ConnectionTestState state,
        RemoteTranslationPreset preset,
        MiniMaxRegion configuredRegion,
        MiniMaxRegion resolvedRegion,
        ConnectionTestState? internationalState = null,
        ConnectionTestState? chinaState = null)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        if (preset == RemoteTranslationPreset.MiniMax)
        {
            if (state == ConnectionTestState.Ok)
            {
                if (resolvedRegion == MiniMaxRegion.China)
                {
                    return localizer[Area, "Test_OkMiniMaxChina"];
                }

                if (resolvedRegion == MiniMaxRegion.International)
                {
                    return localizer[Area, "Test_OkMiniMaxInternational"];
                }
            }

            if (configuredRegion == MiniMaxRegion.Auto)
            {
                if (internationalState == ConnectionTestState.KeyRejected
                    && chinaState is ConnectionTestState.Timeout or ConnectionTestState.NetworkError)
                {
                    string mixedKey = chinaState == ConnectionTestState.Timeout
                        ? "Test_MiniMaxMixedTimeout"
                        : "Test_MiniMaxMixedNetwork";
                    return localizer.Format(
                        Area,
                        mixedKey,
                        localizer[Area, "MiniMax_RegionInternational"],
                        localizer[Area, "MiniMax_RegionChina"]);
                }

                if (chinaState == ConnectionTestState.KeyRejected
                    && internationalState is ConnectionTestState.Timeout or ConnectionTestState.NetworkError)
                {
                    string mixedKey = internationalState == ConnectionTestState.Timeout
                        ? "Test_MiniMaxMixedTimeout"
                        : "Test_MiniMaxMixedNetwork";
                    return localizer.Format(
                        Area,
                        mixedKey,
                        localizer[Area, "MiniMax_RegionChina"],
                        localizer[Area, "MiniMax_RegionInternational"]);
                }
            }

            if (state == ConnectionTestState.InsufficientBalance)
            {
                return localizer[Area, "Test_InsufficientBalanceMiniMax"];
            }

            if (state == ConnectionTestState.KeyRejected)
            {
                if (configuredRegion == MiniMaxRegion.Auto)
                {
                    // Reserve "both regions rejected" strictly for two confirmed regional auth rejections.
                    bool bothConfirmedRejected = internationalState == ConnectionTestState.KeyRejected
                        && chinaState == ConnectionTestState.KeyRejected;
                    return bothConfirmedRejected
                        ? localizer[Area, "Test_MiniMaxKeyRejectedBoth"]
                        : localizer[Area, "Test_KeyRejected"];
                }

                return configuredRegion switch
                {
                    MiniMaxRegion.China => localizer.Format(Area, "Test_MiniMaxKeyRejectedRegion", localizer[Area, "MiniMax_RegionChina"]),
                    MiniMaxRegion.International => localizer.Format(Area, "Test_MiniMaxKeyRejectedRegion", localizer[Area, "MiniMax_RegionInternational"]),
                    _ => localizer[Area, "Test_KeyRejected"],
                };
            }
        }

        return DescribeConnectionState(localizer, state);
    }

    public async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }

        long keyVersion = Volatile.Read(ref _keyStateVersion);
        SettingsSnapshot snapshot;
        string keyName;
        bool keySaved;
        try
        {
            snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
            keyName = SecretNames.ForTranslationEndpoint(snapshot.Settings.Translation.Endpoint);
            keySaved = await Task.Run(() => ReadKeySaved(keyName)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The host shut down while the page was opening.
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (TryClaimSnapshot(snapshot.Version))
            {
                ApplySnapshot(snapshot.Settings, keySlotRead: true);
            }

            // A newer snapshot may have moved the page to another key slot; this read only answers for its own slot.
            if (SecretNames.ForTranslationEndpoint(_persisted.Endpoint) == keyName)
            {
                ApplyKeySaved(keyVersion, keySaved);
            }

            RefreshKeyText();
        });
    }

    /// <summary>
    /// Stores the key typed into the password box. The caller clears the box afterwards; the value is not kept here.
    /// </summary>
    /// <returns><c>true</c> when the key was stored.</returns>
    public async Task<bool> SaveApiKeyAsync(string? raw)
    {
        KeyProblem problem = TranslationInputRules.ValidateKey(raw, out string trimmed);
        if (problem != KeyProblem.None)
        {
            RunOnUi(() => KeyError = _localizer[Area, problem switch
            {
                KeyProblem.Empty => "Key_ErrorEmpty",
                KeyProblem.TooLong => "Key_ErrorTooLong",
                _ => "Key_ErrorInvalid",
            }]);
            return false;
        }

        var secret = new Secret(trimmed);
        string keyName = SecretNames.ForTranslationEndpoint(_persisted.Endpoint);
        long version = Interlocked.Increment(ref _keyStateVersion);
        (bool stored, bool saved) = await Task.Run(() =>
        {
            bool ok = TryStore(keyName, secret);
            return (ok, ok || ReadKeySaved(keyName));
        }).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ApplyKeySaved(version, saved);
            if (stored)
            {
                KeyError = string.Empty;
                ResetConnectionState();
            }
            else
            {
                KeyError = _localizer[Area, "Key_SaveFailed"];
            }

            RefreshKeyText();
        });

        if (stored)
        {
            await NotifyOnlineKeyChangedAsync().ConfigureAwait(false);

            // MiniMax key saved against an already-saved, consented MiniMax endpoint: probe automatically so Auto
            // discovers International vs China immediately and displays the resolved region status.
            if (!_disposed
                && _persisted.Endpoint.Preset == RemoteTranslationPreset.MiniMax
                && CanTestConnection)
            {
                await TestConnectionCoreAsync(ignoreCachedRegion: true).ConfigureAwait(false);
            }
        }

        return stored;
    }

    private async Task NotifyOnlineKeyChangedAsync()
    {
        try
        {
            await _controller.OnlineKeyChangedAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The hint refreshes again on the next settings change or captions start.
        }
    }

    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_gate)
        {
            if (_disposed || e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        RunOnUi(() =>
        {
            lock (_gate)
            {
                if (_disposed || e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            Copy = TranslationPageCopy.Create(_localizer);
            OnPropertyChanged(nameof(KeySaveLabel));
            RefreshLanguageLabels();
            foreach (LanguageOptionViewModel tier in OfflineTiers)
            {
                tier.Label = _localizer[Area, "Offline_" + tier.Code];
            }

            foreach (LanguageOptionViewModel regionOption in MiniMaxRegionOptions)
            {
                regionOption.Label = _localizer[Area, "MiniMax_Region" + regionOption.Code];
            }

            OnPropertyChanged(nameof(OfflineTierLabel));
            RefreshMiniMaxModelOptionLabels();
            RefreshDerivedText();
            RefreshKeyText();
            ConnectionStatusText = DescribeConnectionState(
                _localizer,
                ConnectionState,
                _connectionPreset,
                _connectionConfiguredRegion,
                _connectionResolvedRegion,
                _connectionInternationalState,
                _connectionChinaState);
        });
    }

    public override string ToString() => nameof(TranslationSettingsViewModel);

    public void Dispose()
    {
        CancellationTokenSource? test;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            test = _testCts;
            _testCts = null;
            _pendingConsent = null;
        }

        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        try
        {
            _disposeCts.Cancel();
            test?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _disposeCts.Dispose();
    }

    // ------------------------------------------------------------------ provider and endpoint

    [RelayCommand]
    private async Task SelectLocalAsync()
    {
        SetProviderSelection(remote: false);
        CloseConsentDialog();
        if (_persisted.Provider != TranslationProvider.Local)
        {
            await WriteAsync(s => s.Translation.Provider = TranslationProvider.Local).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SelectRemoteAsync()
    {
        SetProviderSelection(remote: true);
        if (_persisted.Provider == TranslationProvider.OpenAiCompatible && _persisted.ConsentGiven)
        {
            return;
        }

        string url = _persisted.Endpoint.BaseUrl;
        string model = _persisted.Endpoint.Model;
        if (HasUnsavedEndpointChanges || TranslationInputRules.ValidateEndpoint(url, model) != EndpointProblem.None)
        {
            // Nothing usable is saved yet: show the form and wait for "Save and use".
            return;
        }

        await ActivateAsync(new ConnectionTestRequest(
            url,
            model,
            _persisted.Endpoint.Preset,
            _persisted.Endpoint.UseDedicatedMiniMaxAccount,
            _persisted.Endpoint.Region,
            _persisted.Endpoint.ResolvedRegion)).ConfigureAwait(false);
    }

    [RelayCommand]
    private void SelectMiniMaxPreset()
    {
        ApplyPresetSelection(RemoteTranslationPreset.MiniMax, fillDefaults: true);
    }

    [RelayCommand]
    private void SelectCustomPreset()
    {
        ApplyPresetSelection(RemoteTranslationPreset.Custom, fillDefaults: false);
    }

    [RelayCommand]
    private async Task SaveEndpointAsync()
    {
        EndpointStatusText = string.Empty;
        string url = EndpointUrl.Trim();
        string model = EndpointModel.Trim();
        EndpointProblem problem = TranslationInputRules.ValidateEndpoint(url, model);
        EndpointError = problem switch
        {
            EndpointProblem.Required => _localizer[Area, "Endpoint_ErrorRequired"],
            EndpointProblem.Invalid => _localizer[Area, "Endpoint_ErrorInvalid"],
            EndpointProblem.ModelRequired => _localizer[Area, "Endpoint_ErrorModel"],
            _ => string.Empty,
        };

        if (problem != EndpointProblem.None)
        {
            return;
        }

        SetProviderSelection(remote: true);
        await ActivateAsync(new ConnectionTestRequest(
            url,
            model,
            SelectedPreset,
            _persisted.Endpoint.UseDedicatedMiniMaxAccount,
            SelectedMiniMaxRegion,
            _persisted.Endpoint.ResolvedRegion)).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task AcceptConsentAsync()
    {
        ConnectionTestRequest? pending;
        lock (_gate)
        {
            pending = _pendingConsent;
            _pendingConsent = null;
        }

        IsConsentDialogOpen = false;
        if (pending is not null)
        {
            await WriteActivationAsync(pending).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void DeclineConsent()
    {
        CloseConsentDialog();
        EndpointStatusText = _localizer[Area, "Endpoint_NotSavedConsent"];
    }

    private async Task ActivateAsync(ConnectionTestRequest target)
    {
        bool isMiniMaxAuto = IsDualRegionMiniMaxTarget(target);
        bool alreadyConsented = isMiniMaxAuto
            ? _persisted.ConsentGiven && _persisted.Endpoint.DualRegionConsentGiven
            : _persisted.ConsentGiven && TranslationInputRules.IsSameOrigin(_persisted.Endpoint.BaseUrl, target.BaseUrl);
        bool needsDialog = TranslationInputRules.RequiresConsent(target.BaseUrl) && !alreadyConsented;
        if (!needsDialog)
        {
            await WriteActivationAsync(target).ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pendingConsent = target;
        }

        UpdateConsentCopy(target);
        IsConsentDialogOpen = true;
    }

    private static bool IsDualRegionMiniMaxTarget(ConnectionTestRequest target) =>
        target.Preset == RemoteTranslationPreset.MiniMax
        && target.Region == MiniMaxRegion.Auto
        && RemoteTranslationPresets.IsMiniMaxHost(target.BaseUrl);

    private void UpdateConsentCopy(ConnectionTestRequest target)
    {
        if (IsDualRegionMiniMaxTarget(target))
        {
            ConsentTitle = _localizer[Area, "Consent_TitleMiniMaxAuto"];
            ConsentBody = _localizer[Area, "Consent_BodyMiniMaxAuto"];
        }
        else
        {
            ConsentTitle = _localizer.Format(Area, "Consent_Title", TranslationInputRules.HostOf(target.BaseUrl));
            ConsentBody = _localizer[Area, "Consent_Body"];
        }
    }

    private async Task WriteActivationAsync(ConnectionTestRequest target)
    {
        bool grantDualRegionConsent = IsDualRegionMiniMaxTarget(target);

        // ConsentGiven is also set for loopback hosts: the pipeline only uses a remote translator with it, and saving
        // an address on this PC is the user's explicit choice (no dialog, no remote indicator for loopback).
        bool ok = await WriteAsync(s =>
        {
            MiniMaxRegion previousRegion = s.Translation.Endpoint.Region;
            s.Translation.Provider = TranslationProvider.OpenAiCompatible;
            s.Translation.Endpoint.Preset = target.Preset;
            s.Translation.Endpoint.Region = target.Preset == RemoteTranslationPreset.MiniMax
                ? target.Region
                : MiniMaxRegion.Auto;
            s.Translation.Endpoint.ResolvedRegion = target.Preset != RemoteTranslationPreset.MiniMax
                ? MiniMaxRegion.Auto
                : target.Region is MiniMaxRegion.International or MiniMaxRegion.China
                    ? target.Region
                    : previousRegion == MiniMaxRegion.Auto
                        ? s.Translation.Endpoint.ResolvedRegion
                        : MiniMaxRegion.Auto;
            s.Translation.Endpoint.DualRegionConsentGiven = grantDualRegionConsent;
            s.Translation.Endpoint.BaseUrl = target.BaseUrl;
            s.Translation.Endpoint.Model = target.Model;
            s.Translation.ConsentGiven = true;
        }).ConfigureAwait(false);

        if (ok)
        {
            RunOnUi(() => EndpointStatusText = _localizer[Area, "Endpoint_Saved"]);
        }
    }

    private void CloseConsentDialog()
    {
        lock (_gate)
        {
            _pendingConsent = null;
        }

        IsConsentDialogOpen = false;
    }

    private void SetProviderSelection(bool remote)
    {
        _remoteSelectionPending = remote && _persisted.Provider != TranslationProvider.OpenAiCompatible;
        IsRemoteSelected = remote;
        IsLocalSelected = !remote;
    }

    partial void OnSelectedOfflineTierCodeChanged(string value)
    {
        if (!_suppressWrites && Enum.TryParse(value, out OfflineTranslationTier tier) && tier != _persisted.OfflineTier)
        {
            PendingWrite = WriteAsync(s => s.Translation.OfflineTier = tier);
        }
    }

    partial void OnSelectedMiniMaxRegionCodeChanged(string value)
    {
        if (_suppressWrites || !Enum.TryParse(value, out MiniMaxRegion region))
        {
            return;
        }

        if (SelectedPreset == RemoteTranslationPreset.MiniMax)
        {
            if (region == MiniMaxRegion.China
                && (string.IsNullOrWhiteSpace(EndpointUrl) || RemoteTranslationPresets.IsMiniMaxHost(EndpointUrl)))
            {
                EndpointUrl = RemoteTranslationPresets.MiniMaxChinaBaseUrl;
            }
            else if (region == MiniMaxRegion.International
                && (string.IsNullOrWhiteSpace(EndpointUrl) || RemoteTranslationPresets.IsMiniMaxHost(EndpointUrl)))
            {
                EndpointUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
            }
            else if (region == MiniMaxRegion.Auto && string.IsNullOrWhiteSpace(EndpointUrl))
            {
                EndpointUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
            }
        }

        RefreshUnsaved();
    }

    partial void OnEndpointUrlChanged(string value)
    {
        EndpointError = string.Empty;
        EndpointHint = TranslationInputRules.IsPlainHttpBeyondThisNetwork(value) ? _localizer[Area, "Endpoint_HttpNote"] : string.Empty;
        RefreshUnsaved();
    }

    partial void OnEndpointModelChanged(string value)
    {
        EndpointError = string.Empty;
        SyncMiniMaxModelChoiceFromText(value);
        RefreshUnsaved();
    }

    partial void OnSelectedMiniMaxModelChoiceChanged(string value)
    {
        if (_suppressWrites || string.IsNullOrEmpty(value))
        {
            return;
        }

        if (IsKnownMiniMaxModel(value) && !string.Equals(EndpointModel.Trim(), value, StringComparison.Ordinal))
        {
            EndpointModel = value;
        }
    }

    private void ApplyPresetSelection(RemoteTranslationPreset preset, bool fillDefaults)
    {
        SelectedPreset = preset;
        IsMiniMaxPresetSelected = preset == RemoteTranslationPreset.MiniMax;
        IsCustomPresetSelected = preset != RemoteTranslationPreset.MiniMax;

        if (fillDefaults && preset == RemoteTranslationPreset.MiniMax)
        {
            if (string.IsNullOrWhiteSpace(EndpointUrl) || !RemoteTranslationPresets.IsMiniMaxHost(EndpointUrl))
            {
                EndpointUrl = RemoteTranslationPresets.GetMiniMaxBaseUrl(SelectedMiniMaxRegion);
            }

            if (string.IsNullOrWhiteSpace(EndpointModel) || !RemoteTranslationPresets.IsMiniMaxModel(EndpointModel))
            {
                EndpointModel = RemoteTranslationPresets.MiniMaxDefaultModel;
            }
        }

        SyncMiniMaxModelChoiceFromText(EndpointModel);
        EndpointError = string.Empty;
        RefreshUnsaved();
    }

    private void SyncMiniMaxModelChoiceFromText(string? modelText)
    {
        string trimmed = (modelText ?? string.Empty).Trim();
        string matched = IsKnownMiniMaxModel(trimmed) ? trimmed : string.Empty;
        if (!string.Equals(SelectedMiniMaxModelChoice, matched, StringComparison.Ordinal))
        {
            bool previousSuppress = _suppressWrites;
            _suppressWrites = true;
            try
            {
                SelectedMiniMaxModelChoice = matched;
            }
            finally
            {
                _suppressWrites = previousSuppress;
            }
        }
    }

    private static bool IsKnownMiniMaxModel(string model)
    {
        for (int i = 0; i < RemoteTranslationPresets.MiniMaxModels.Count; i++)
        {
            if (string.Equals(RemoteTranslationPresets.MiniMaxModels[i], model, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static List<ModelPresetOptionViewModel> BuildMiniMaxModelOptions(TranslationPageCopy copy)
    {
        var list = new List<ModelPresetOptionViewModel>(RemoteTranslationPresets.MiniMaxModels.Count + 1);
        for (int i = 0; i < RemoteTranslationPresets.MiniMaxModels.Count; i++)
        {
            string id = RemoteTranslationPresets.MiniMaxModels[i];
            list.Add(new ModelPresetOptionViewModel(id, id));
        }

        list.Add(new ModelPresetOptionViewModel(string.Empty, copy.MiniMaxModelCustomOption));
        return list;
    }

    private void RefreshMiniMaxModelOptionLabels()
    {
        foreach (ModelPresetOptionViewModel option in MiniMaxModelOptions)
        {
            if (option.ModelId.Length == 0)
            {
                option.Label = Copy.MiniMaxModelCustomOption;
            }
        }
    }

    private void RefreshUnsaved()
    {
        HasUnsavedEndpointChanges = SelectedPreset != _persisted.Endpoint.Preset
            || (SelectedPreset == RemoteTranslationPreset.MiniMax && SelectedMiniMaxRegion != _persisted.Endpoint.Region)
            || !string.Equals(EndpointUrl.Trim(), _persisted.Endpoint.BaseUrl, StringComparison.Ordinal)
            || !string.Equals(EndpointModel.Trim(), _persisted.Endpoint.Model, StringComparison.Ordinal);
        RefreshCanTest();
    }

    private void RefreshCanTest()
    {
        string url = _persisted.Endpoint.BaseUrl;
        bool saved = TranslationInputRules.ValidateEndpoint(url, _persisted.Endpoint.Model) == EndpointProblem.None;
        CanTestConnection = !HasUnsavedEndpointChanges
            && saved
            && (!TranslationInputRules.RequiresConsent(url) || _persisted.ConsentGiven);
        TestBlockedHint = CanTestConnection ? string.Empty : _localizer[Area, "Test_SaveFirst"];
    }

    // ------------------------------------------------------------------ API key

    [RelayCommand(CanExecute = nameof(IsKeySaved))]
    private async Task RemoveKeyAsync()
    {
        string keyName = SecretNames.ForTranslationEndpoint(_persisted.Endpoint);
        long version = Interlocked.Increment(ref _keyStateVersion);
        (bool removed, bool saved) = await Task.Run(() =>
        {
            bool ok = TryRemoveKey(keyName);
            return (ok, !ok && ReadKeySaved(keyName));
        }).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ApplyKeySaved(version, saved);
            if (removed)
            {
                KeyError = string.Empty;
                ResetConnectionState();
            }
            else
            {
                KeyError = _localizer[Area, "Key_RemoveFailed"];
            }

            RefreshKeyText();
        });

        if (removed)
        {
            await NotifyOnlineKeyChangedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Applies a key status read for <paramref name="version"/> unless a newer save or remove has started.</summary>
    private void ApplyKeySaved(long version, bool saved)
    {
        if (version == Volatile.Read(ref _keyStateVersion))
        {
            IsKeySaved = saved;
        }
    }

    private async Task RefreshKeySavedAsync(string keyName)
    {
        long version = Interlocked.Increment(ref _keyStateVersion);
        bool saved = await Task.Run(() => ReadKeySaved(keyName)).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ApplyKeySaved(version, saved);
            RefreshKeyText();
        });
    }

    private bool ReadKeySaved(string? keyName = null)
    {
        try
        {
            return _secrets.Contains(keyName ?? SecretNames.ForTranslationEndpoint(_persisted.Endpoint));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private bool TryStore(string keyName, Secret secret)
    {
        try
        {
            _secrets.Set(keyName, secret);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately not logged or shown: a store's message is outside the no-secret guarantee.
            return false;
        }
    }

    private bool TryRemoveKey(string keyName)
    {
        try
        {
            _secrets.Remove(keyName);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void RefreshKeyText() =>
        KeyStatusText = _localizer[Area, IsKeySaved ? "Key_StatusSaved" : "Key_StatusNotSet"];

    // ------------------------------------------------------------------ test connection

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private Task TestConnectionAsync() => TestConnectionCoreAsync(ignoreCachedRegion: false);

    private async Task TestConnectionCoreAsync(bool ignoreCachedRegion)
    {
        if (!CanTestConnection)
        {
            return;
        }

        string url = _persisted.Endpoint.BaseUrl;
        string model = _persisted.Endpoint.Model;
        RemoteTranslationPreset preset = _persisted.Endpoint.Preset;
        MiniMaxRegion region = _persisted.Endpoint.Region;
        MiniMaxRegion cachedResolved = ignoreCachedRegion ? MiniMaxRegion.Auto : _persisted.Endpoint.ResolvedRegion;
        bool dualRegionConsent = _persisted.Endpoint.DualRegionConsentGiven;
        bool useMiniMaxKey = _persisted.Endpoint.UseDedicatedMiniMaxAccount;

        CancellationTokenSource run;
        CancellationTokenSource? previous;
        long generation;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            previous = _testCts;
            run = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _testCts = run;
            generation = ++_testGeneration;
        }

        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The previous probe already finished and released its token source.
        }

        SetConnectionState(ConnectionTestState.Testing, preset, region, MiniMaxRegion.Auto);

        ConnectionTestOutcome outcome;
        using (var timeout = new CancellationTokenSource(TestTimeout, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Token, timeout.Token))
        {
            try
            {
                outcome = await _tester
                    .TestDetailedAsync(
                        new ConnectionTestRequest(url, model, preset, useMiniMaxKey, region, cachedResolved, dualRegionConsent),
                        linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !run.IsCancellationRequested)
            {
                outcome = new ConnectionTestOutcome(ConnectionTestState.Timeout);
            }
            catch (OperationCanceledException)
            {
                outcome = new ConnectionTestOutcome(ConnectionTestState.Cancelled);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                outcome = new ConnectionTestOutcome(ConnectionTestState.EndpointError);
            }
        }

        lock (_gate)
        {
            if (ReferenceEquals(_testCts, run))
            {
                _testCts = null;
            }
        }

        run.Dispose();

        MiniMaxRegion resolvedRegion = outcome.State == ConnectionTestState.Ok && preset == RemoteTranslationPreset.MiniMax
            ? (outcome.ResolvedRegion is MiniMaxRegion.International or MiniMaxRegion.China
                ? outcome.ResolvedRegion
                : (region is MiniMaxRegion.International or MiniMaxRegion.China ? region : MiniMaxRegion.Auto))
            : MiniMaxRegion.Auto;

        bool isCurrentGeneration;
        lock (_gate)
        {
            isCurrentGeneration = !_disposed && generation == _testGeneration;
        }

        if (!isCurrentGeneration)
        {
            return;
        }

        RunOnUi(() =>
        {
            lock (_gate)
            {
                if (_disposed || generation != _testGeneration)
                {
                    return;
                }
            }

            SetConnectionState(
                outcome.State,
                preset,
                region,
                resolvedRegion,
                outcome.InternationalState,
                outcome.ChinaState);
        });

        if (outcome.State == ConnectionTestState.Ok
            && preset == RemoteTranslationPreset.MiniMax
            && resolvedRegion is MiniMaxRegion.International or MiniMaxRegion.China)
        {
            string expectedBaseUrl = RemoteTranslationPresets.GetMiniMaxBaseUrl(resolvedRegion);
            bool needsRegionCacheUpdate = _persisted.Endpoint.ResolvedRegion != resolvedRegion
                || (RemoteTranslationPresets.IsMiniMaxHost(_persisted.Endpoint.BaseUrl)
                    && !string.Equals(_persisted.Endpoint.BaseUrl, expectedBaseUrl, StringComparison.OrdinalIgnoreCase));
            if (needsRegionCacheUpdate)
            {
                await WriteAsync(s =>
                {
                    if (s.Translation.Endpoint.Preset == RemoteTranslationPreset.MiniMax)
                    {
                        s.Translation.Endpoint.ResolvedRegion = resolvedRegion;
                        if (RemoteTranslationPresets.IsMiniMaxHost(s.Translation.Endpoint.BaseUrl))
                        {
                            s.Translation.Endpoint.BaseUrl = expectedBaseUrl;
                        }
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsTesting))]
    private void CancelTest()
    {
        CancellationTokenSource? run;
        lock (_gate)
        {
            run = _testCts;
        }

        try
        {
            run?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SetConnectionState(
        ConnectionTestState state,
        RemoteTranslationPreset preset = RemoteTranslationPreset.Custom,
        MiniMaxRegion configuredRegion = MiniMaxRegion.Auto,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        ConnectionTestState? internationalState = null,
        ConnectionTestState? chinaState = null)
    {
        _connectionPreset = preset;
        _connectionConfiguredRegion = configuredRegion;
        _connectionResolvedRegion = resolvedRegion;
        _connectionInternationalState = internationalState;
        _connectionChinaState = chinaState;
        ConnectionState = state;
        IsTesting = state == ConnectionTestState.Testing;
        IsConnectionOk = state == ConnectionTestState.Ok;
        IsConnectionProblem = state is not (ConnectionTestState.Idle or ConnectionTestState.Testing or ConnectionTestState.Ok);
        ConnectionStatusText = DescribeConnectionState(
            _localizer,
            state,
            preset,
            configuredRegion,
            resolvedRegion,
            internationalState,
            chinaState);
    }

    private void ResetConnectionState()
    {
        if (!IsTesting)
        {
            SetConnectionState(ConnectionTestState.Idle);
        }
    }

    /// <summary>
    /// The saved provider, address or model changed: the last result no longer applies, and a probe still running was
    /// for the old target, so it is cancelled and its result is dropped.
    /// </summary>
    private void DropConnectionTest()
    {
        CancellationTokenSource? run;
        lock (_gate)
        {
            run = _testCts;
            _testCts = null;
            _testGeneration++;
        }

        try
        {
            run?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        SetConnectionState(ConnectionTestState.Idle);
    }

    // ------------------------------------------------------------------ glossary

    [RelayCommand]
    private async Task AddGlossaryEntryAsync()
    {
        string source = NewGlossarySource.Trim();
        string target = NewGlossaryTarget.Trim();
        GlossaryProblem problem = TranslationInputRules.ValidateGlossary(source, target, _persisted.Glossary);
        GlossaryError = DescribeGlossaryProblem(problem);
        if (problem != GlossaryProblem.None)
        {
            return;
        }

        bool ok = await WriteAsync(s =>
        {
            List<GlossaryEntry> list = s.Translation.Glossary;
            if (TranslationInputRules.ValidateGlossary(source, target, list) == GlossaryProblem.None)
            {
                list.Add(new GlossaryEntry { Source = source, Target = target });
            }
        }).ConfigureAwait(false);

        if (ok)
        {
            RunOnUi(() =>
            {
                NewGlossarySource = string.Empty;
                NewGlossaryTarget = string.Empty;
            });
        }
    }

    [RelayCommand]
    private void BeginEditGlossary(GlossaryRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        row.EditSource = row.Source;
        row.EditTarget = row.Target;
        row.EditError = string.Empty;
        row.IsEditing = true;
        _editingSources.Add(row.Source);
    }

    [RelayCommand]
    private void CancelGlossaryEdit(GlossaryRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        _editingSources.Remove(row.Source);
        row.IsEditing = false;
        row.EditSource = row.Source;
        row.EditTarget = row.Target;
        row.EditError = string.Empty;
    }

    [RelayCommand]
    private async Task SaveGlossaryEditAsync(GlossaryRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        string original = row.Source;
        string source = row.EditSource.Trim();
        string target = row.EditTarget.Trim();
        GlossaryProblem problem = TranslationInputRules.ValidateGlossary(source, target, _persisted.Glossary, original);
        row.EditError = DescribeGlossaryProblem(problem);
        if (problem != GlossaryProblem.None)
        {
            return;
        }

        int occurrence = OccurrenceOf(row);
        _editingSources.Remove(original);
        bool ok = await WriteAsync(s =>
        {
            List<GlossaryEntry> list = s.Translation.Glossary;
            int index = IndexOfOccurrence(list, original, occurrence);
            if (index >= 0
                && TranslationInputRules.ValidateGlossary(source, target, list, original) == GlossaryProblem.None)
            {
                list[index].Source = source;
                list[index].Target = target;
            }
        }).ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (!ok)
            {
                _editingSources.Add(original);
                return;
            }

            row.IsEditing = false;
            foreach (GlossaryRowViewModel candidate in GlossaryEntries)
            {
                if (string.Equals(candidate.Source, source, StringComparison.Ordinal) && !_editingSources.Contains(source))
                {
                    candidate.IsEditing = false;
                }
            }
        });
    }

    [RelayCommand]
    private async Task RemoveGlossaryEntryAsync(GlossaryRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        string source = row.Source;
        int occurrence = OccurrenceOf(row);
        _editingSources.Remove(source);
        await WriteAsync(s =>
        {
            int index = IndexOfOccurrence(s.Translation.Glossary, source, occurrence);
            if (index >= 0)
            {
                s.Translation.Glossary.RemoveAt(index);
            }
        }).ConfigureAwait(false);
    }

    private string DescribeGlossaryProblem(GlossaryProblem problem) => problem switch
    {
        GlossaryProblem.Required => _localizer[Area, "Glossary_ErrorRequired"],
        GlossaryProblem.TooLong => _localizer.Format(Area, "Glossary_ErrorTooLong", TranslationInputRules.MaxGlossaryTermChars),
        GlossaryProblem.Duplicate => _localizer[Area, "Glossary_ErrorDuplicate"],
        GlossaryProblem.Full => _localizer.Format(Area, "Glossary_ErrorFull", TranslationInputRules.MaxGlossaryEntries),
        _ => string.Empty,
    };

    /// <summary>
    /// Which of the rows sharing <paramref name="row"/>'s term it is (0 for the first). A hand-edited settings file may
    /// repeat a term, so rows are matched to saved entries by term and occurrence, never by term alone.
    /// </summary>
    private int OccurrenceOf(GlossaryRowViewModel row)
    {
        int occurrence = 0;
        foreach (GlossaryRowViewModel candidate in GlossaryEntries)
        {
            if (ReferenceEquals(candidate, row))
            {
                return occurrence;
            }

            if (string.Equals(candidate.Source, row.Source, StringComparison.Ordinal))
            {
                occurrence++;
            }
        }

        return 0;
    }

    /// <summary>Index of the <paramref name="occurrence"/>-th entry for <paramref name="source"/>, else the first, else -1.</summary>
    private static int IndexOfOccurrence(List<GlossaryEntry> entries, string source, int occurrence)
    {
        int first = -1;
        int seen = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            if (!string.Equals(entries[i].Source, source, StringComparison.Ordinal))
            {
                continue;
            }

            if (seen++ == occurrence)
            {
                return i;
            }

            if (first < 0)
            {
                first = i;
            }
        }

        return first;
    }

    private static int NextOccurrence(Dictionary<string, int> seen, string source)
    {
        seen.TryGetValue(source, out int count);
        seen[source] = count + 1;
        return count;
    }

    private void RebuildGlossaryRows()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var previous = new Dictionary<(string Source, int Occurrence), GlossaryRowViewModel>();
        foreach (GlossaryRowViewModel old in GlossaryEntries)
        {
            previous.TryAdd((old.Source, NextOccurrence(seen, old.Source)), old);
        }

        seen.Clear();
        GlossaryEntries.Clear();
        foreach (GlossaryEntry entry in _persisted.Glossary)
        {
            var row = new GlossaryRowViewModel(entry.Source, entry.Target ?? string.Empty);
            int occurrence = NextOccurrence(seen, entry.Source);
            if (_editingSources.Contains(entry.Source)
                && previous.TryGetValue((entry.Source, occurrence), out GlossaryRowViewModel? old)
                && old.IsEditing)
            {
                row.EditSource = old.EditSource;
                row.EditTarget = old.EditTarget;
                row.IsEditing = true;
            }

            GlossaryEntries.Add(row);
        }

        _editingSources.IntersectWith(_persisted.Glossary.Select(e => e.Source));
        IsGlossaryEmpty = GlossaryEntries.Count == 0;
        GlossaryCountText = _localizer.Format(Area, "Glossary_Count", GlossaryEntries.Count, TranslationInputRules.MaxGlossaryEntries);
    }

    // ------------------------------------------------------------------ languages

    partial void OnSelectedSourceCodeChanged(string value)
    {
        if (_suppressWrites)
        {
            return;
        }

        LanguageInfo? language = LanguageCatalog.FindByCode(value);
        if (language is null || !LanguageCatalog.SourceLanguages.Contains(language))
        {
            RevertLanguageSelection();
            return;
        }

        string code = language.Code;
        RefreshSameLanguage();
        PendingWrite = WriteAsync(s => s.Languages.Source = code);
    }

    partial void OnSelectedTargetCodeChanged(string value)
    {
        if (_suppressWrites)
        {
            return;
        }

        LanguageInfo? language = LanguageCatalog.FindByCode(value);
        if (language is null || !LanguageCatalog.TargetLanguages.Contains(language))
        {
            RevertLanguageSelection();
            return;
        }

        string code = language.Code;
        RefreshSameLanguage();
        PendingWrite = WriteAsync(s => s.Languages.Target = code);
    }

    private void RevertLanguageSelection()
    {
        _suppressWrites = true;
        try
        {
            SelectedSourceCode = _persistedSource;
            SelectedTargetCode = _persistedTarget;
            SelectedOfflineTierCode = _persisted.OfflineTier.ToString();
        }
        finally
        {
            _suppressWrites = false;
        }

        RefreshSameLanguage();
    }

    private void RefreshSameLanguage() =>
        IsSameLanguage = !string.Equals(SelectedSourceCode, LanguageSettings.AutoDetect, StringComparison.OrdinalIgnoreCase)
            && string.Equals(SelectedSourceCode, SelectedTargetCode, StringComparison.OrdinalIgnoreCase);

    private void RefreshLanguageLabels()
    {
        foreach (LanguageOptionViewModel option in SourceLanguages.Concat(TargetLanguages))
        {
            option.Label = LanguageCatalog.FindByCode(option.Code)?.GetDisplayName(_localizer) ?? option.Code;
        }
    }

    // ------------------------------------------------------------------ settings snapshots and plumbing

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) => ApplyCultureChanged(e);

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        if (!TryClaimSnapshot(snapshot.Version))
        {
            return;
        }

        RunOnUi(() =>
        {
            lock (_gate)
            {
                if (_disposed || snapshot.Version < _appliedSettingsVersion)
                {
                    return;
                }
            }

            ApplySnapshot(snapshot.Settings);
        });
    }

    private bool TryClaimSnapshot(long version)
    {
        lock (_gate)
        {
            if (_disposed || version <= _appliedSettingsVersion)
            {
                return false;
            }

            _appliedSettingsVersion = version;
            return true;
        }
    }

    private void ApplySnapshot(AppSettings settings, bool keySlotRead = false)
    {
        bool formWasClean = !HasUnsavedEndpointChanges;
        TranslationSettings previous = _persisted;
        TranslationSettings translation = settings.Translation;
        _persisted = new TranslationSettings
        {
            Provider = translation.Provider,
            ModelId = translation.ModelId,
            OfflineTier = translation.OfflineTier,
            ConsentGiven = translation.ConsentGiven,
            Endpoint = new TranslationEndpoint
            {
                Preset = translation.Endpoint?.Preset ?? RemoteTranslationPreset.Custom,
                Region = translation.Endpoint?.Region ?? MiniMaxRegion.Auto,
                ResolvedRegion = translation.Endpoint?.ResolvedRegion ?? MiniMaxRegion.Auto,
                DualRegionConsentGiven = translation.Endpoint?.DualRegionConsentGiven ?? false,
                BaseUrl = translation.Endpoint?.BaseUrl ?? string.Empty,
                Model = translation.Endpoint?.Model ?? string.Empty,
                UseDedicatedMiniMaxAccount = translation.Endpoint?.UseDedicatedMiniMaxAccount ?? false,
            },
            Glossary = (translation.Glossary ?? [])
                .Select(e => new GlossaryEntry { Source = e.Source ?? string.Empty, Target = e.Target ?? string.Empty })
                .ToList(),
        };
        _persistedSource = settings.Languages.Source;
        _persistedTarget = settings.Languages.Target;

        _suppressWrites = true;
        try
        {
            SelectedSourceCode = _persistedSource;
            SelectedTargetCode = _persistedTarget;
            SelectedOfflineTierCode = _persisted.OfflineTier.ToString();
            if (formWasClean)
            {
                SelectedPreset = _persisted.Endpoint.Preset;
                IsMiniMaxPresetSelected = SelectedPreset == RemoteTranslationPreset.MiniMax;
                IsCustomPresetSelected = SelectedPreset != RemoteTranslationPreset.MiniMax;
                SelectedMiniMaxRegionCode = _persisted.Endpoint.Region.ToString();
                EndpointUrl = _persisted.Endpoint.BaseUrl;
                EndpointModel = _persisted.Endpoint.Model;
                SyncMiniMaxModelChoiceFromText(EndpointModel);
            }
        }
        finally
        {
            _suppressWrites = false;
        }

        bool isAutoResolvedRegionSync = previous.Endpoint.Preset == RemoteTranslationPreset.MiniMax
            && _persisted.Endpoint.Preset == RemoteTranslationPreset.MiniMax
            && previous.Endpoint.Region == MiniMaxRegion.Auto
            && _persisted.Endpoint.Region == MiniMaxRegion.Auto
            && RemoteTranslationPresets.IsMiniMaxHost(previous.Endpoint.BaseUrl)
            && RemoteTranslationPresets.IsMiniMaxHost(_persisted.Endpoint.BaseUrl)
            && ConnectionState == ConnectionTestState.Ok
            && _connectionResolvedRegion == _persisted.Endpoint.ResolvedRegion;

        if (previous.Provider != _persisted.Provider
            || previous.Endpoint.Preset != _persisted.Endpoint.Preset
            || previous.Endpoint.Region != _persisted.Endpoint.Region
            || (!isAutoResolvedRegionSync && !string.Equals(previous.Endpoint.BaseUrl, _persisted.Endpoint.BaseUrl, StringComparison.Ordinal))
            || !string.Equals(previous.Endpoint.Model, _persisted.Endpoint.Model, StringComparison.Ordinal))
        {
            DropConnectionTest();
        }

        if (!keySlotRead &&
            SecretNames.ForTranslationEndpoint(previous.Endpoint) != SecretNames.ForTranslationEndpoint(_persisted.Endpoint))
        {
            // The previous slot's state says nothing about the new one until the store has been read.
            IsKeySaved = false;
            RefreshKeyText();
            _ = RefreshKeySavedAsync(SecretNames.ForTranslationEndpoint(_persisted.Endpoint));
        }

        RefreshSameLanguage();
        RefreshUnsaved();
        if (_persisted.Provider == TranslationProvider.OpenAiCompatible)
        {
            _remoteSelectionPending = false;
            SetProviderSelection(remote: true);
        }
        else
        {
            // Keep a remote choice the user is still filling in; otherwise mirror the saved provider.
            SetProviderSelection(remote: _remoteSelectionPending);
        }

        RebuildGlossaryRows();
        RefreshDerivedText();
    }

    private void RefreshDerivedText()
    {
        RefreshCanTest();
        IsRemoteIndicatorVisible = RemoteEndpointPolicy.IsNonLoopbackRemoteActive(_persisted);
        RemoteIndicatorText = IsRemoteIndicatorVisible
            ? _localizer.Format(Area, "Remote_Indicator", TranslationInputRules.HostOf(_persisted.Endpoint.BaseUrl))
            : string.Empty;
        EndpointHint = TranslationInputRules.IsPlainHttpBeyondThisNetwork(EndpointUrl) ? _localizer[Area, "Endpoint_HttpNote"] : string.Empty;
        GlossaryCountText = _localizer.Format(Area, "Glossary_Count", GlossaryEntries.Count, TranslationInputRules.MaxGlossaryEntries);
        ConnectionTestRequest? pending;
        lock (_gate)
        {
            pending = _pendingConsent;
        }

        if (pending is not null)
        {
            UpdateConsentCopy(pending);
        }
    }

    private async Task<bool> WriteAsync(Action<AppSettings> edit)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            await _controller.UpdateSettingsAsync(edit).ConfigureAwait(false);
            RunOnUi(() => SaveErrorText = string.Empty);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RunOnUi(() => SaveErrorText = _localizer[Area, "Save_Failed"]);
            return false;
        }
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.InvokeAsync(action);
        }
    }
}
