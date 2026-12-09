using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Setup;

public sealed partial class SetupViewModel
{
    private static readonly TimeSpan MiniMaxTestTimeout = TimeSpan.FromSeconds(10);
    private readonly ISecretStore? _secrets;
    private readonly ITranslationConnectionTester? _connectionTester;
    private CancellationTokenSource? _keyTestCancellation;
    private bool _useDedicatedMiniMaxKey;
    private ConnectionTestState _miniMaxConnectionState;
    private MiniMaxRegion _resolvedMiniMaxRegion = MiniMaxRegion.Auto;
    private ConnectionTestState? _miniMaxInternationalState;
    private ConnectionTestState? _miniMaxChinaState;
    private long _miniMaxTestGeneration;
    private bool _miniMaxProbeCompleted;

    internal Func<string?>? TakeMiniMaxKey { get; set; }

    public IReadOnlyList<LanguageOptionViewModel> MiniMaxRegionOptions { get; private set; } = [];

    [ObservableProperty]
    private string _selectedMiniMaxRegionCode = nameof(MiniMaxRegion.Auto);

    public MiniMaxRegion SelectedMiniMaxRegion =>
        Enum.TryParse(SelectedMiniMaxRegionCode, out MiniMaxRegion region) ? region : MiniMaxRegion.Auto;

    private void InitializeMiniMaxRegion(TranslationEndpoint? endpoint)
    {
        MiniMaxRegionOptions =
        [
            new(nameof(MiniMaxRegion.Auto), _localizer["Translation", "MiniMax_RegionAuto"]),
            new(nameof(MiniMaxRegion.International), _localizer["Translation", "MiniMax_RegionInternational"]),
            new(nameof(MiniMaxRegion.China), _localizer["Translation", "MiniMax_RegionChina"]),
        ];
        MiniMaxRegion initialRegion = endpoint?.Preset == RemoteTranslationPreset.MiniMax
            ? endpoint.Region
            : MiniMaxRegion.Auto;
        SelectedMiniMaxRegionCode = initialRegion.ToString();
        _resolvedMiniMaxRegion = endpoint?.Preset == RemoteTranslationPreset.MiniMax
            ? endpoint.ResolvedRegion
            : MiniMaxRegion.Auto;
        // Preserve a previously resolved region for an unchanged key so reopening Setup while offline
        // does not force a failing probe or revert a working China route to International.
        _miniMaxProbeCompleted = _resolvedMiniMaxRegion is MiniMaxRegion.International or MiniMaxRegion.China
            && HasMiniMaxKey();
    }

    partial void OnSelectedMiniMaxRegionCodeChanged(string value)
    {
        lock (_gate)
        {
            _miniMaxTestGeneration++;
        }

        CancelMiniMaxKeyTest();
        _resolvedMiniMaxRegion = MiniMaxRegion.Auto;
        _miniMaxProbeCompleted = false;
        _miniMaxInternationalState = null;
        _miniMaxChinaState = null;
        if (_miniMaxConnectionState != ConnectionTestState.Idle)
        {
            _miniMaxConnectionState = ConnectionTestState.Idle;
            MiniMaxKeyStatus = HasMiniMaxKey() ? _localizer["Translation", "Key_StatusSaved"] : string.Empty;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOfflineTranslationSelected))]
    [NotifyPropertyChangedFor(nameof(ShowOfflineHint))]
    private bool _isMiniMaxSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOfflinePackPlan))]
    [NotifyPropertyChangedFor(nameof(ShowOfflineHint))]
    private bool _isTranslationChoiceAvailable;

    [ObservableProperty]
    private bool _downloadOfflineFallback = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOfflinePackPlan))]
    private bool _plansOfflinePack;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTestMiniMaxKey))]
    [NotifyPropertyChangedFor(nameof(CanSelectMiniMaxRegion))]
    private bool _isTestingMiniMaxKey;

    [ObservableProperty]
    private string _miniMaxKeyStatus = string.Empty;

    public bool IsOfflineTranslationSelected => !IsMiniMaxSelected;
    public bool CanTestMiniMaxKey => !IsTestingMiniMaxKey && _connectionTester is not null;
    public bool CanSelectMiniMaxRegion => !IsTestingMiniMaxKey;
    public bool ShowOfflinePackPlan => PlansOfflinePack || !IsTranslationChoiceAvailable;

    /// <summary>Local translation is the default realtime path; do not nudge offline users toward MiniMax.</summary>
    public bool ShowOfflineHint => false;

    private bool UseMiniMaxTranslation => IncludeTranslation && IsTranslationChoiceAvailable &&
        IsMiniMaxSelected && HasMiniMaxKey();

    private bool HasMiniMaxKey()
    {
        string slot = _useDedicatedMiniMaxKey ? SecretNames.MiniMaxApiKey : SecretNames.TranslationApiKey;
        try
        {
            return _secrets is not null &&
                (_useDedicatedMiniMaxKey || SecretNames.IsOfficialMiniMaxEndpoint(_controller.CurrentSettings.Translation.Endpoint)) &&
                _secrets.Contains(slot);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private bool HasDedicatedMiniMaxKey()
    {
        try
        {
            return _secrets?.Contains(SecretNames.MiniMaxApiKey) == true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    [RelayCommand]
    public void SelectMiniMaxTranslation() => IsMiniMaxSelected = true;

    [RelayCommand]
    public void SelectOfflineTranslation() => IsMiniMaxSelected = false;

    [RelayCommand]
    private void OpenMiniMaxKeyPage() =>
        _linkOpener.TryOpenLicenceUrl("https://platform.minimax.io/user-center/basic-information/interface-key");

    partial void OnIsMiniMaxSelectedChanged(bool value)
    {
        RefreshSpeechRecommendation();
        RebuildModelPlan();
    }

    partial void OnDownloadOfflineFallbackChanged(bool value)
    {
        RefreshSpeechRecommendation();
        RebuildModelPlan();
    }

    partial void OnIsTestingMiniMaxKeyChanged(bool value) => UpdateConfirmState();

    public async Task<bool> SaveMiniMaxKeyAsync(string raw)
    {
        if (IsDisposed)
        {
            return false;
        }

        KeyProblem problem = TranslationInputRules.ValidateKey(raw, out string trimmed);
        if (problem != KeyProblem.None)
        {
            MiniMaxKeyStatus = _localizer["Translation", problem switch
            {
                KeyProblem.Empty => "Key_ErrorEmpty",
                KeyProblem.TooLong => "Key_ErrorTooLong",
                _ => "Key_ErrorInvalid",
            }];
            return false;
        }

        var secret = new Secret(trimmed);
        bool stored = await Task.Run(() => TryStoreMiniMaxKey(secret));
        if (IsDisposed)
        {
            return false;
        }

        MiniMaxKeyStatus = _localizer["Translation", stored ? "Key_StatusSaved" : "Key_SaveFailed"];
        if (stored)
        {
            bool licencesAccepted = LicencesAccepted;
            _useDedicatedMiniMaxKey = true;
            _miniMaxConnectionState = ConnectionTestState.Idle;
            _resolvedMiniMaxRegion = MiniMaxRegion.Auto;
            _miniMaxProbeCompleted = false;
            _miniMaxInternationalState = null;
            _miniMaxChinaState = null;
            OnPropertyChanged(nameof(ShowOfflineHint));
            RebuildModelPlan();
            if (licencesAccepted)
            {
                // Saving a key can remove the offline pack from the plan. It adds no licence requirements.
                LicencesAccepted = true;
            }
        }

        return stored;
    }

    private bool TryStoreMiniMaxKey(Secret secret)
    {
        try
        {
            if (_secrets is null)
            {
                return false;
            }

            _secrets.Set(SecretNames.MiniMaxApiKey, secret);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public async Task TestMiniMaxKeyAsync(string? raw)
    {
        if (IsDisposed || IsTestingMiniMaxKey || _connectionTester is null || !IsMiniMaxSelected)
        {
            return;
        }

        IsTestingMiniMaxKey = true;
        try
        {
            if ((!string.IsNullOrWhiteSpace(raw) && !await SaveMiniMaxKeyAsync(raw)) || IsDisposed)
            {
                return;
            }

            if (!HasMiniMaxKey())
            {
                MiniMaxKeyStatus = _localizer["Translation", "Key_ErrorEmpty"];
                return;
            }

            await ProbeMiniMaxKeyCoreAsync();
        }
        finally
        {
            if (!IsDisposed)
            {
                IsTestingMiniMaxKey = false;
            }
        }
    }

    private async Task ProbeMiniMaxKeyForConfirmAsync()
    {
        if (IsDisposed || IsTestingMiniMaxKey || _connectionTester is null || !UseMiniMaxTranslation
            || SelectedMiniMaxRegion != MiniMaxRegion.Auto || _miniMaxProbeCompleted)
        {
            return;
        }

        IsTestingMiniMaxKey = true;
        try
        {
            await ProbeMiniMaxKeyCoreAsync();
        }
        finally
        {
            if (!IsDisposed)
            {
                IsTestingMiniMaxKey = false;
            }
        }
    }

    private async Task ProbeMiniMaxKeyCoreAsync()
    {
        if (_connectionTester is null)
        {
            return;
        }

        MiniMaxRegion configuredRegion = SelectedMiniMaxRegion;
        long generation;
        using var timeout = new CancellationTokenSource(MiniMaxTestTimeout, _timeProvider);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            generation = ++_miniMaxTestGeneration;
            _keyTestCancellation = timeout;
        }

        SetMiniMaxConnectionState(ConnectionTestState.Testing, MiniMaxRegion.Auto);
        try
        {
            var request = new ConnectionTestRequest(
                RemoteTranslationPresets.GetMiniMaxBaseUrl(configuredRegion),
                RemoteTranslationPresets.MiniMaxDefaultModel,
                RemoteTranslationPreset.MiniMax,
                _useDedicatedMiniMaxKey,
                configuredRegion,
                MiniMaxRegion.Auto,
                DualRegionConsentGiven: configuredRegion == MiniMaxRegion.Auto);
            ConnectionTestOutcome outcome = await _connectionTester.TestDetailedAsync(request, timeout.Token).WaitAsync(timeout.Token);

            if (!IsMiniMaxProbeStillCurrent(generation, configuredRegion))
            {
                return;
            }

            if (outcome.State == ConnectionTestState.Ok)
            {
                MiniMaxRegion resolved = outcome.ResolvedRegion is MiniMaxRegion.International or MiniMaxRegion.China
                    ? outcome.ResolvedRegion
                    : (configuredRegion is MiniMaxRegion.International or MiniMaxRegion.China ? configuredRegion : MiniMaxRegion.Auto);
                _resolvedMiniMaxRegion = resolved;
                _miniMaxProbeCompleted = true;
                SetMiniMaxConnectionState(outcome.State, resolved, outcome.InternationalState, outcome.ChinaState);
            }
            else
            {
                // Only clear a cached working region on a confirmed auth rejection; transient offline/timeout
                // failures preserve the last known working route.
                if (outcome.State == ConnectionTestState.KeyRejected)
                {
                    _resolvedMiniMaxRegion = MiniMaxRegion.Auto;
                }

                _miniMaxProbeCompleted = true;
                SetMiniMaxConnectionState(outcome.State, _resolvedMiniMaxRegion, outcome.InternationalState, outcome.ChinaState);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsMiniMaxProbeStillCurrent(generation, configuredRegion))
            {
                SetMiniMaxConnectionState(ConnectionTestState.Timeout, _resolvedMiniMaxRegion);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsMiniMaxProbeStillCurrent(generation, configuredRegion))
            {
                SetMiniMaxConnectionState(ConnectionTestState.EndpointError, _resolvedMiniMaxRegion);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_keyTestCancellation, timeout))
                {
                    _keyTestCancellation = null;
                }
            }
        }
    }

    private bool IsMiniMaxProbeStillCurrent(long generation, MiniMaxRegion expectedRegion)
    {
        lock (_gate)
        {
            return !_disposed && generation == _miniMaxTestGeneration && SelectedMiniMaxRegion == expectedRegion;
        }
    }

    private void SetMiniMaxConnectionState(
        ConnectionTestState state,
        MiniMaxRegion resolvedRegion,
        ConnectionTestState? internationalState = null,
        ConnectionTestState? chinaState = null)
    {
        _miniMaxConnectionState = state;
        _miniMaxInternationalState = internationalState;
        _miniMaxChinaState = chinaState;
        MiniMaxKeyStatus = TranslationSettingsViewModel.DescribeConnectionState(
            _localizer,
            state,
            RemoteTranslationPreset.MiniMax,
            SelectedMiniMaxRegion,
            resolvedRegion,
            internationalState,
            chinaState);
    }

    private void CancelMiniMaxKeyTest()
    {
        CancellationTokenSource? test;
        lock (_gate)
        {
            test = _keyTestCancellation;
        }

        try
        {
            test?.Cancel();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
        {
            // Closing the window still releases all other resources.
        }
    }

    public string RecommendedRealtimeBadgeLabel => _localizer["Translation", "Badge_RecommendedRealtime"];
    public string MiniMaxSecondaryBadgeLabel => _localizer["Translation", "Badge_SlowNotRealtime"];
    public string MiniMaxCloudLabel => _localizer[ResourceArea, "Models_MiniMaxCloud"];
    public string MiniMaxDescription => _localizer[ResourceArea, "Models_MiniMaxDescription"];
    public string MiniMaxPrivacy => _localizer[ResourceArea, "Models_MiniMaxPrivacy"];
    public string MiniMaxTestLabel => _localizer[ResourceArea, "Models_MiniMaxTest"];
    public string MiniMaxKeyLabel => _localizer[ResourceArea, "Models_MiniMaxKey"];
    public string MiniMaxRegionLabel => _localizer["Translation", "MiniMax_RegionLabel"];
    public string MiniMaxGetKeyLabel => _localizer[ResourceArea, "Models_MiniMaxGetKey"];
    public string OfflineTranslationLabel => _localizer["Translation", "Provider_Local"];
    public string OfflineDescription => _localizer[ResourceArea, "Models_OfflineDescription"];
    public string OfflineFallbackLabel => _localizer.Format(ResourceArea, "Models_OfflineFallback",
        _localizer["Translation", PreferredOfflinePack == OfflineTranslationModelAdvisor.StandardPack ? "Offline_Standard" : "Offline_Light"]);
    public string SkipMiniMaxLabel => _localizer.Format(ResourceArea, "Models_SkipMiniMax",
        _localizer["Translation", PreferredOfflinePack == OfflineTranslationModelAdvisor.StandardPack ? "Offline_Standard" : "Offline_Light"]);

    public string OfflineHintText => _localizer["Translation", "Hint_OfflineBasic"];

    private void RefreshTranslationSetupCopy()
    {
        OnPropertyChanged(nameof(RecommendedRealtimeBadgeLabel));
        OnPropertyChanged(nameof(MiniMaxSecondaryBadgeLabel));
        OnPropertyChanged(nameof(MiniMaxCloudLabel));
        OnPropertyChanged(nameof(MiniMaxDescription));
        OnPropertyChanged(nameof(MiniMaxPrivacy));
        OnPropertyChanged(nameof(MiniMaxTestLabel));
        OnPropertyChanged(nameof(MiniMaxKeyLabel));
        OnPropertyChanged(nameof(MiniMaxRegionLabel));
        OnPropertyChanged(nameof(MiniMaxGetKeyLabel));
        foreach (LanguageOptionViewModel regionOption in MiniMaxRegionOptions)
        {
            regionOption.Label = _localizer["Translation", "MiniMax_Region" + regionOption.Code];
        }

        OnPropertyChanged(nameof(OfflineTranslationLabel));
        OnPropertyChanged(nameof(OfflineDescription));
        OnPropertyChanged(nameof(OfflineFallbackLabel));
        OnPropertyChanged(nameof(SkipMiniMaxLabel));
        OnPropertyChanged(nameof(OfflineHintText));
        OnPropertyChanged(nameof(ShowOfflineHint));
        MiniMaxKeyStatus = _miniMaxConnectionState == ConnectionTestState.Idle
            ? (HasMiniMaxKey() ? _localizer["Translation", "Key_StatusSaved"] : string.Empty)
            : TranslationSettingsViewModel.DescribeConnectionState(
                _localizer,
                _miniMaxConnectionState,
                RemoteTranslationPreset.MiniMax,
                SelectedMiniMaxRegion,
                _resolvedMiniMaxRegion,
                _miniMaxInternationalState,
                _miniMaxChinaState);
    }
}
