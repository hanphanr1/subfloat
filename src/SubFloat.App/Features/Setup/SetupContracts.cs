using CommunityToolkit.Mvvm.ComponentModel;
using SubFloat.App.Features.ModelManager;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Setup;

/// <summary>Ordered steps of the first-run Setup flow (PLAN LC-37, SPEC §5.3).</summary>
public enum SetupStep
{
    Language = 0,
    Models = 1,
    Download = 2,
    ListeningTest = 3,
    Done = 4,
}

/// <summary>State of the Setup download step; every state carries localized copy and an explicit action.</summary>
public enum SetupDownloadState
{
    Idle,
    Starting,
    Downloading,
    Verifying,
    Paused,
    Failed,
    SpeechReadyTranslationDownloading,
    Completed,
}

/// <summary>Lazy window service that opens or closes the Setup window without eager creation on normal runs.</summary>
public interface ISetupWindowService
{
    bool IsOpen { get; }

    void Show();

    void Close();
}

/// <summary>Window host seam used by <see cref="SetupCoordinator"/> so lifecycle tests run headlessly.</summary>
public interface ISetupWindowHost
{
    bool IsVisible { get; }

    event EventHandler? Closed;

    void Show();

    void Activate();

    void Close();
}

/// <summary>Language picker item displayed on Setup Step 1.</summary>
public sealed partial class SetupLanguageOptionViewModel(string code, string label) : ObservableObject
{
    public string Code { get; } = code;

    [ObservableProperty]
    private string _label = label;
}

/// <summary>Selectable speech model option on Setup Step 2 with size, licence, and licence link.</summary>
public sealed partial class SetupSpeechOptionViewModel : ObservableObject
{
    public SetupSpeechOptionViewModel(ModelCatalogEntry entry, bool isInstalled, Localizer localizer, bool? isRecommended = null)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _isInstalled = isInstalled;
        _isRecommended = isRecommended ?? entry.IsDefault;
        RefreshLocalizedText(localizer);
    }

    public ModelCatalogEntry Entry { get; }

    public string Id => Entry.Id;

    public string Licence => Entry.Licence;

    public string LicenceUrl => Entry.LicenceUrl;

    public bool HasLicenceUrl => ShellModelLinkOpener.TryValidateHttpsUrl(Entry.LicenceUrl, out _);

    public string Attribution => Entry.Attribution;

    /// <summary>
    /// The model sized for this machine and source language (see <see cref="AsrModelAdvisor"/>), not just the catalog
    /// default. Changes when the source language changes.
    /// </summary>
    [ObservableProperty]
    private bool _isRecommended;

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _sizeText = string.Empty;

    public void RefreshLocalizedText(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        Description = ModelSizeFormatter.GetModelDescription(Entry, localizer);
        SizeText = ModelSizeFormatter.FormatSizeOrUnavailable(Entry, localizer);
    }
}

/// <summary>Required translation pack item displayed on Setup Step 2.</summary>
public sealed partial class SetupTranslationPackViewModel : ObservableObject
{
    public SetupTranslationPackViewModel(ModelCatalogEntry entry, bool isInstalled, Localizer localizer)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _isInstalled = isInstalled;
        RefreshLocalizedText(localizer);
    }

    public ModelCatalogEntry Entry { get; }

    public string Id => Entry.Id;

    public string Licence => Entry.Licence;

    public string LicenceUrl => Entry.LicenceUrl;

    public bool HasLicenceUrl => ShellModelLinkOpener.TryValidateHttpsUrl(Entry.LicenceUrl, out _);

    public string Attribution => Entry.Attribution;

    public bool IsPublished => Entry.IsPublished;

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _sizeText = string.Empty;

    public void RefreshLocalizedText(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        Description = ModelSizeFormatter.GetModelDescription(Entry, localizer);
        SizeText = ModelSizeFormatter.FormatSizeOrUnavailable(Entry, localizer);
    }
}

/// <summary>Licence summary row shown before user confirmation on Setup Step 2.</summary>
public sealed record SetupLicenceItemViewModel(
    string ModelId,
    string Licence,
    string LicenceUrl,
    string Attribution)
{
    public bool HasLicenceUrl => ShellModelLinkOpener.TryValidateHttpsUrl(LicenceUrl, out _);
}
