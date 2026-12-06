using CommunityToolkit.Mvvm.ComponentModel;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.ModelManager;

/// <summary>
/// Presentation model for a single catalog entry in the Model Manager page.
/// Every download, verification, error, pause, confirmation, and unpublished state carries explicit copy and action metadata.
/// </summary>
public sealed partial class ModelItemViewModel : ObservableObject
{
    private const string Area = ModelSizeFormatter.ResourceArea;

    private ModelInstallInfo _diskInfo;
    private ModelDownloadException? _lastError;
    private double _lastSpeedBytesPerSec;
    private TimeSpan? _lastEta;
    private long _lastDownloadedBytes;
    private long _lastTotalBytes;

    public ModelItemViewModel(ModelCatalogEntry entry, ModelInstallInfo initialInfo, Localizer localizer)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _diskInfo = initialInfo ?? throw new ArgumentNullException(nameof(initialInfo));
        _lastTotalBytes = entry.TotalBytes;
        _lastDownloadedBytes = initialInfo.IsInstalled ? entry.TotalBytes : initialInfo.PartialBytes;
        _state = MapDiskState(initialInfo.State);
        RefreshLocalizedText(localizer);
    }

    public ModelCatalogEntry Entry { get; }

    public string Id => Entry.Id;

    public ModelRole Role => Entry.Role;

    public bool IsRecommended => Entry.IsDefault;

    public bool IsPublished => Entry.IsPublished;

    public bool IsOptionalQualityTier =>
        Entry.Role == ModelRole.Translation && !Entry.Id.StartsWith("opus-mt-", StringComparison.OrdinalIgnoreCase);

    public string Licence => Entry.Licence;

    public string LicenceUrl => Entry.LicenceUrl;

    public bool HasLicenceUrl => ShellModelLinkOpener.TryValidateHttpsUrl(Entry.LicenceUrl, out _);

    public string Attribution => Entry.Attribution;

    public ModelDownloadErrorKind? LastErrorKind => _lastError?.Kind;

    public ModelInstallInfo DiskInfo => _diskInfo;

    public bool IsInstalledOnDisk => _diskInfo.IsInstalled;

    public long InstalledBytesOnDisk => _diskInfo.IsInstalled ? _diskInfo.ExistingBytes : 0L;

    public bool IsBusy => State is ModelRowState.Starting or ModelRowState.Downloading or ModelRowState.Verifying;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isRequiredForCurrentLanguages;

    [ObservableProperty]
    private ModelRowState _state;

    [ObservableProperty]
    private ModelStatusSeverity _severity = ModelStatusSeverity.Neutral;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _sizeText = string.Empty;

    [ObservableProperty]
    private string _statusLabel = string.Empty;

    [ObservableProperty]
    private string _detailText = string.Empty;

    [ObservableProperty]
    private double _progressFraction;

    [ObservableProperty]
    private string _percentText = string.Empty;

    [ObservableProperty]
    private string _bytesProgressText = string.Empty;

    [ObservableProperty]
    private string _speedEtaText = string.Empty;

    [ObservableProperty]
    private bool _isTransferProgressVisible;

    [ObservableProperty]
    private bool _isLicenceConfirmationVisible;

    [ObservableProperty]
    private string _licencePromptText = string.Empty;

    [ObservableProperty]
    private bool _isDeleteConfirmationVisible;

    [ObservableProperty]
    private string _deletePromptText = string.Empty;

    [ObservableProperty]
    private bool _isPrimaryActionVisible;

    [ObservableProperty]
    private string _primaryActionLabel = string.Empty;

    [ObservableProperty]
    private bool _canRunPrimaryAction;

    [ObservableProperty]
    private bool _isSecondaryActionVisible;

    [ObservableProperty]
    private string _secondaryActionLabel = string.Empty;

    [ObservableProperty]
    private bool _canRunSecondaryAction;

    [ObservableProperty]
    private bool _canPause;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private bool _canVerify;

    [ObservableProperty]
    private bool _canDelete;

    [ObservableProperty]
    private bool _canSelectAsActive;

    internal void ApplyDiskInfo(ModelInstallInfo info, Localizer localizer, bool preserveBusyOrError = false)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(localizer);

        _diskInfo = info;
        if (preserveBusyOrError && State is ModelRowState.Starting or ModelRowState.Downloading or ModelRowState.Verifying or ModelRowState.Paused or ModelRowState.Failed)
        {
            RefreshLocalizedText(localizer);
            return;
        }

        _lastError = null;
        _lastSpeedBytesPerSec = 0;
        _lastEta = null;
        _lastTotalBytes = info.ExpectedBytes > 0 ? info.ExpectedBytes : Entry.TotalBytes;
        _lastDownloadedBytes = info.IsInstalled ? _lastTotalBytes : info.PartialBytes;
        State = MapDiskState(info.State);
        RefreshLocalizedText(localizer);
    }

    internal void EnterAwaitingLicence(Localizer localizer)
    {
        _lastError = null;
        State = ModelRowState.AwaitingLicence;
        RefreshLocalizedText(localizer);
    }

    internal void EnterConfirmDelete(Localizer localizer)
    {
        State = ModelRowState.ConfirmDelete;
        RefreshLocalizedText(localizer);
    }

    internal void EnterVerifying(Localizer localizer)
    {
        _lastError = null;
        _lastSpeedBytesPerSec = 0;
        _lastEta = null;
        State = ModelRowState.Verifying;
        RefreshLocalizedText(localizer);
    }

    internal void ApplyProgress(ModelDownloadProgress progress, Localizer localizer)
    {
        _lastError = null;
        _lastDownloadedBytes = progress.BytesDownloaded;
        _lastTotalBytes = progress.TotalBytes > 0 ? progress.TotalBytes : Entry.TotalBytes;
        _lastSpeedBytesPerSec = progress.BytesPerSecond;
        _lastEta = progress.EstimatedRemaining;

        ModelRowState nextState = progress.Phase switch
        {
            ModelDownloadPhase.Starting => ModelRowState.Starting,
            ModelDownloadPhase.Downloading => ModelRowState.Downloading,
            ModelDownloadPhase.Verifying => ModelRowState.Verifying,
            ModelDownloadPhase.Completed => ModelRowState.Verified,
            _ => ModelRowState.Downloading,
        };

        // On steady-state Downloading ticks, update only the progress readouts without re-formatting static prompts.
        if (State == nextState && nextState == ModelRowState.Downloading)
        {
            UpdateProgressReadouts(localizer);
            return;
        }

        State = nextState;
        RefreshLocalizedText(localizer);
    }

    internal void ApplyPaused(ModelInstallInfo info, Localizer localizer)
    {
        _diskInfo = info;
        _lastError = null;
        _lastSpeedBytesPerSec = 0;
        _lastEta = null;
        _lastTotalBytes = info.ExpectedBytes > 0 ? info.ExpectedBytes : Entry.TotalBytes;
        if (info.PartialBytes > 0)
        {
            _lastDownloadedBytes = info.PartialBytes;
        }

        State = ModelRowState.Paused;
        RefreshLocalizedText(localizer);
    }

    internal void ApplyDownloadFailure(ModelDownloadException error, ModelInstallInfo info, Localizer localizer)
    {
        _diskInfo = info;
        _lastError = error;
        _lastSpeedBytesPerSec = 0;
        _lastEta = null;
        _lastTotalBytes = info.ExpectedBytes > 0 ? info.ExpectedBytes : Entry.TotalBytes;
        _lastDownloadedBytes = info.PartialBytes;
        State = error.Kind == ModelDownloadErrorKind.NotPublished ? ModelRowState.NotPublished : ModelRowState.Failed;
        RefreshLocalizedText(localizer);
    }

    internal void ApplyDeleteFailure(Localizer localizer)
    {
        State = MapDiskState(_diskInfo.State);
        RefreshLocalizedText(localizer);
        DetailText = localizer[Area, "Error_DeleteFailed"];
        Severity = ModelStatusSeverity.Error;
    }

    internal void RefreshLocalizedText(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        Description = ModelSizeFormatter.GetModelDescription(Entry, localizer);
        SizeText = ModelSizeFormatter.FormatSizeOrUnavailable(Entry, localizer);
        LicencePromptText = localizer.Format(Area, "Licence_Prompt", Entry.Licence);
        DeletePromptText = IsActive && Role == ModelRole.Asr
            ? localizer.Format(Area, "Delete_ActivePrompt", Entry.Id, SizeText)
            : IsRequiredForCurrentLanguages && Role == ModelRole.Translation
                ? localizer.Format(Area, "Delete_ActiveTranslationPrompt", Entry.Id, SizeText)
                : localizer.Format(Area, "Delete_Prompt", Entry.Id, SizeText);

        long total = UpdateProgressReadouts(localizer);

        IsLicenceConfirmationVisible = State == ModelRowState.AwaitingLicence;
        IsDeleteConfirmationVisible = State == ModelRowState.ConfirmDelete;
        IsTransferProgressVisible = State is ModelRowState.Starting or ModelRowState.Downloading or ModelRowState.Verifying or ModelRowState.Paused;

        CanPause = State == ModelRowState.Downloading;
        CanCancel = State is ModelRowState.Starting or ModelRowState.Verifying;
        CanVerify = State is ModelRowState.Installed or ModelRowState.Verified or ModelRowState.Corrupt;
        CanDelete = (State is ModelRowState.Installed or ModelRowState.Verified or ModelRowState.Corrupt or ModelRowState.Partial or ModelRowState.Paused or ModelRowState.Failed)
            && (_diskInfo.IsInstalled || _diskInfo.PartialBytes > 0 || _diskInfo.State == ModelInstallState.Corrupt);
        CanSelectAsActive = Role == ModelRole.Asr && !IsActive && State is ModelRowState.Installed or ModelRowState.Verified;

        UpdateStateCopyAndActions(localizer, total);
    }

    private long UpdateProgressReadouts(Localizer localizer)
    {
        long total = _lastTotalBytes > 0 ? _lastTotalBytes : Entry.TotalBytes;
        double fraction = State is ModelRowState.Installed or ModelRowState.Verified
            ? 1.0
            : total > 0 ? Math.Clamp((double)_lastDownloadedBytes / total, 0.0, 1.0) : 0.0;

        ProgressFraction = fraction;
        PercentText = ModelSizeFormatter.FormatPercent(fraction, localizer.CurrentCulture);
        BytesProgressText = ModelSizeFormatter.FormatBytesProgress(_lastDownloadedBytes, total, localizer.CurrentCulture);
        SpeedEtaText = State == ModelRowState.Downloading
            ? ModelSizeFormatter.FormatSpeedAndEta(_lastSpeedBytesPerSec, _lastEta, localizer)
            : string.Empty;
        return total;
    }

    private void UpdateStateCopyAndActions(Localizer localizer, long total)
    {
        IsPrimaryActionVisible = false;
        PrimaryActionLabel = string.Empty;
        CanRunPrimaryAction = false;
        IsSecondaryActionVisible = false;
        SecondaryActionLabel = string.Empty;
        CanRunSecondaryAction = false;

        switch (State)
        {
            case ModelRowState.NotPublished:
                Severity = ModelStatusSeverity.Neutral;
                StatusLabel = localizer[Area, "State_NotPublished"];
                DetailText = localizer[Area, "Detail_NotPublished"];
                break;

            case ModelRowState.NotInstalled:
                Severity = ModelStatusSeverity.Neutral;
                StatusLabel = localizer[Area, "State_NotInstalled"];
                DetailText = string.Empty;
                IsPrimaryActionVisible = true;
                PrimaryActionLabel = localizer[Area, "Action_Download"];
                CanRunPrimaryAction = true;
                break;

            case ModelRowState.Partial:
                Severity = ModelStatusSeverity.Warning;
                StatusLabel = localizer[Area, "State_Partial"];
                DetailText = localizer.Format(
                    Area,
                    "Detail_PartialSaved",
                    ModelSizeFormatter.FormatBytes(_diskInfo.PartialBytes, localizer.CurrentCulture),
                    ModelSizeFormatter.FormatBytes(total, localizer.CurrentCulture));
                IsPrimaryActionVisible = true;
                PrimaryActionLabel = localizer[Area, "Action_Resume"];
                CanRunPrimaryAction = true;
                break;

            case ModelRowState.AwaitingLicence:
                Severity = ModelStatusSeverity.Active;
                StatusLabel = localizer[Area, "State_AwaitingLicence"];
                DetailText = LicencePromptText;
                break;

            case ModelRowState.Starting:
                Severity = ModelStatusSeverity.Active;
                StatusLabel = localizer[Area, "State_Starting"];
                DetailText = string.Empty;
                IsSecondaryActionVisible = true;
                SecondaryActionLabel = localizer[Area, "Action_Cancel"];
                CanRunSecondaryAction = true;
                break;

            case ModelRowState.Downloading:
                Severity = ModelStatusSeverity.Active;
                StatusLabel = localizer[Area, "State_Downloading"];
                DetailText = string.Empty;
                IsSecondaryActionVisible = true;
                SecondaryActionLabel = localizer[Area, "Action_Pause"];
                CanRunSecondaryAction = true;
                break;

            case ModelRowState.Verifying:
                Severity = ModelStatusSeverity.Active;
                StatusLabel = localizer[Area, "State_Verifying"];
                DetailText = string.Empty;
                IsSecondaryActionVisible = true;
                SecondaryActionLabel = localizer[Area, "Action_Cancel"];
                CanRunSecondaryAction = true;
                break;

            case ModelRowState.Paused:
                Severity = ModelStatusSeverity.Warning;
                StatusLabel = localizer[Area, "State_Paused"];
                DetailText = localizer.Format(
                    Area,
                    "Detail_Paused",
                    ModelSizeFormatter.FormatBytes(_lastDownloadedBytes, localizer.CurrentCulture),
                    ModelSizeFormatter.FormatBytes(total, localizer.CurrentCulture));
                IsPrimaryActionVisible = true;
                PrimaryActionLabel = localizer[Area, "Action_Resume"];
                CanRunPrimaryAction = true;
                break;

            case ModelRowState.Installed:
                Severity = ModelStatusSeverity.Success;
                StatusLabel = localizer[Area, "State_Installed"];
                DetailText = string.Empty;
                break;

            case ModelRowState.Verified:
                Severity = ModelStatusSeverity.Success;
                StatusLabel = localizer[Area, "State_Verified"];
                DetailText = localizer[Area, "Detail_Verified"];
                break;

            case ModelRowState.Corrupt:
                Severity = ModelStatusSeverity.Error;
                StatusLabel = localizer[Area, "State_Corrupt"];
                DetailText = localizer[Area, "Detail_Corrupt"];
                IsPrimaryActionVisible = true;
                PrimaryActionLabel = localizer[Area, "Action_Redownload"];
                CanRunPrimaryAction = true;
                break;

            case ModelRowState.ConfirmDelete:
                Severity = ModelStatusSeverity.Warning;
                StatusLabel = localizer[Area, "State_ConfirmDelete"];
                DetailText = DeletePromptText;
                break;

            case ModelRowState.Failed:
                Severity = ModelStatusSeverity.Error;
                StatusLabel = localizer[Area, "State_Failed"];
                DetailText = _lastError is not null
                    ? ModelSizeFormatter.FormatDownloadError(_lastError, localizer)
                    : localizer[Area, "Error_Network"];
                IsPrimaryActionVisible = true;
                PrimaryActionLabel = localizer[Area, "Action_Retry"];
                CanRunPrimaryAction = true;
                break;
        }
    }

    private static ModelRowState MapDiskState(ModelInstallState installState) => installState switch
    {
        ModelInstallState.NotPublished => ModelRowState.NotPublished,
        ModelInstallState.Installed => ModelRowState.Installed,
        ModelInstallState.Verified => ModelRowState.Verified,
        ModelInstallState.Partial => ModelRowState.Partial,
        ModelInstallState.Corrupt => ModelRowState.Corrupt,
        _ => ModelRowState.NotInstalled,
    };
}
