using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.About;

/// <summary>
/// Presentation model for the About &amp; Licences page (LC-39).
/// Lazy-loads <c>THIRD_PARTY_NOTICES.md</c> only when the page is opened, uses zero timers,
/// makes zero network calls, and enforces monotonic <see cref="Localizer.CultureChanged"/> ordering.
/// </summary>
public sealed class AboutViewModel : ObservableObject, IDisposable
{
    public const string Area = "About";
    public const string RepositoryUrl = "https://github.com/hanphanr1/subfloat";
    public const string ReleasesUrl = "https://github.com/hanphanr1/subfloat/releases";
    public const string IssuesUrl = "https://github.com/hanphanr1/subfloat/issues";
    public const string MitLicenceUrl = "https://spdx.org/licenses/MIT.html";

    private readonly ModelCatalog _catalog;
    private readonly IThirdPartyNoticesProvider _noticesProvider;
    private readonly Localizer _localizer;
    private readonly IAboutLinkOpener _linkOpener;
    private readonly Action<Action> _dispatchToUi;
    private readonly Action<string>? _copyText;
    private readonly Lock _cultureGate = new();

    private long _lastAppliedCultureVersion;
    private bool _isAttached;
    private bool _disposed;

    private NoticesLoadState _noticesState = NoticesLoadState.Idle;
    private string? _noticesFilePath;
    private string _fullLicenceText = string.Empty;
    private string _filterText = string.Empty;
    private string? _linkErrorKey;
    private bool _isVersionCopied;
    private bool _isFullLicenceTextExpanded;

    private IReadOnlyList<AboutLinkViewItem> _links = [];
    private IReadOnlyList<string> _privacyPoints = [];
    private IReadOnlyList<AboutModelViewItem> _models = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _packages = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _nativeLibraries = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _fonts = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _datasets = [];

    private IReadOnlyList<AboutModelViewItem> _filteredModels = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _filteredPackages = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _filteredNativeLibraries = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _filteredFonts = [];
    private IReadOnlyList<ThirdPartyNoticeEntry> _filteredDatasets = [];

    public AboutViewModel(
        string version,
        ModelCatalog catalog,
        IThirdPartyNoticesProvider noticesProvider,
        Localizer localizer,
        IAboutLinkOpener linkOpener,
        Action<Action>? dispatchToUi = null,
        Action<string>? copyText = null)
    {
        Version = string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim();
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _noticesProvider = noticesProvider ?? throw new ArgumentNullException(nameof(noticesProvider));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _linkOpener = linkOpener ?? throw new ArgumentNullException(nameof(linkOpener));
        _dispatchToUi = dispatchToUi ?? (static action => action());
        _copyText = copyText;

        OpenLinkCommand = new RelayCommand<string>(OpenLink);
        OpenNoticesFileCommand = new RelayCommand(OpenNoticesFile, () => HasNoticesFile);
        ReloadNoticesCommand = new RelayCommand(LoadNoticesCore);
        CopyVersionCommand = new RelayCommand(CopyVersion);
        ClearFilterCommand = new RelayCommand(ClearFilter);
        ToggleFullLicenceTextsCommand = new RelayCommand(ToggleFullLicenceTexts);

        RebuildLocalizedCollections();
        ApplyFilter();

        _isAttached = true;
        _localizer.CultureChanged += OnCultureChanged;
    }

    public string Version { get; }

    public string AppName => _localizer.GetString("Common", "AppName");

    public string PageTitle => _localizer.GetString(Area, "Page_Title");

    public string PageSubtitle => _localizer.GetString(Area, "Page_Subtitle");

    public string VersionLabel => _localizer.GetString(Area, "Label_Version");

    public string LicenceLabel => _localizer.GetString(Area, "Label_Licence");

    public string AppLicence => _localizer.GetString(Area, "Value_AppLicence");

    public string CopyVersionButtonText => IsVersionCopied
        ? _localizer.GetString(Area, "Action_VersionCopied")
        : _localizer.GetString(Area, "Action_CopyVersion");

    public string LinksSectionTitle => _localizer.GetString(Area, "Section_Links");

    public string PrivacySectionTitle => _localizer.GetString(Area, "Section_Privacy");

    public string ModelsSectionTitle => _localizer.GetString(Area, "Section_Models");

    public string ModelsSectionHint => _localizer.GetString(Area, "Section_ModelsHint");

    public string DefaultBadgeText => _localizer.GetString(Area, "Badge_Default");

    public string OpenLicenceText => _localizer.GetString(Area, "Action_OpenLicence");

    public string OpenSourceText => _localizer.GetString(Area, "Action_OpenSource");

    public string FontsSectionTitle => _localizer.GetString(Area, "Section_Fonts");

    public string PackagesSectionTitle => _localizer.GetString(Area, "Section_Packages");

    public string NativeLibsSectionTitle => _localizer.GetString(Area, "Section_NativeLibs");

    public string DatasetsSectionTitle => _localizer.GetString(Area, "Section_TestDatasets");

    public string FilterLabel => _localizer.GetString(Area, "Filter_Label");

    public string ClearFilterText => _localizer.GetString(Area, "Filter_Clear");

    public string NoticesMissingTitle => _localizer.GetString(Area, "Notices_MissingTitle");

    public string NoticesMissingHint => _localizer.GetString(Area, "Notices_MissingHint");

    public string ReloadNoticesText => _localizer.GetString(Area, "Notices_Retry");

    public string OpenNoticesFileText => _localizer.GetString(Area, "Notices_OpenFile");

    public string FullLicenceToggleText => IsFullLicenceTextExpanded
        ? _localizer.GetString(Area, "Action_HideFullNotices")
        : _localizer.GetString(Area, "Action_ViewFullNotices");

    public string ModelsCountLabel => _localizer.Format(Area, "Count_Items", FilteredModels.Count);

    public string FontsCountLabel => _localizer.Format(Area, "Count_Items", FilteredFonts.Count);

    public string DatasetsCountLabel => _localizer.Format(Area, "Count_Items", FilteredDatasets.Count);

    public string NativeLibsCountLabel => _localizer.Format(Area, "Count_Items", FilteredNativeLibraries.Count);

    public string PackagesCountLabel => _localizer.Format(Area, "Count_Items", FilteredPackages.Count);

    public string NoMatchesMessage => string.IsNullOrWhiteSpace(FilterText)
        ? string.Empty
        : _localizer.Format(Area, "Empty_NoMatches", FilterText.Trim());

    public string NoticesErrorMessage => IsNoticesError
        ? _localizer.GetString(Area, "Notices_LoadError")
        : string.Empty;

    public NoticesLoadState NoticesState
    {
        get => _noticesState;
        private set
        {
            if (SetProperty(ref _noticesState, value))
            {
                OnPropertyChanged(nameof(IsNoticesLoaded));
                OnPropertyChanged(nameof(IsNoticesMissing));
                OnPropertyChanged(nameof(IsNoticesError));
                OnPropertyChanged(nameof(NoticesErrorMessage));
                OnPropertyChanged(nameof(HasFullLicenceTexts));
            }
        }
    }

    public bool IsNoticesLoaded => NoticesState == NoticesLoadState.Loaded;

    public bool IsNoticesMissing => NoticesState == NoticesLoadState.Missing;

    public bool IsNoticesError => NoticesState == NoticesLoadState.Error;

    public bool HasNoticesFile => !string.IsNullOrWhiteSpace(_noticesFilePath);

    public bool HasFullLicenceTexts => IsNoticesLoaded && !string.IsNullOrWhiteSpace(FullLicenceText);

    public string FullLicenceText
    {
        get => _fullLicenceText;
        private set
        {
            if (SetProperty(ref _fullLicenceText, value))
            {
                OnPropertyChanged(nameof(HasFullLicenceTexts));
            }
        }
    }

    public bool IsFullLicenceTextExpanded
    {
        get => _isFullLicenceTextExpanded;
        private set
        {
            if (SetProperty(ref _isFullLicenceTextExpanded, value))
            {
                OnPropertyChanged(nameof(FullLicenceToggleText));
            }
        }
    }

    public bool IsVersionCopied
    {
        get => _isVersionCopied;
        private set
        {
            if (SetProperty(ref _isVersionCopied, value))
            {
                OnPropertyChanged(nameof(CopyVersionButtonText));
            }
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _filterText, normalized))
            {
                IsVersionCopied = false;
                ApplyFilter();
                OnPropertyChanged(nameof(HasFilterText));
                OnPropertyChanged(nameof(NoMatchesMessage));
            }
        }
    }

    public bool HasFilterText => !string.IsNullOrWhiteSpace(FilterText);

    public bool HasNoFilterMatches => HasFilterText
        && FilteredModels.Count == 0
        && FilteredPackages.Count == 0
        && FilteredNativeLibraries.Count == 0
        && FilteredFonts.Count == 0
        && FilteredDatasets.Count == 0;

    public bool HasFilteredModels => FilteredModels.Count > 0;

    public bool HasFilteredFonts => FilteredFonts.Count > 0;

    public bool HasFilteredDatasets => FilteredDatasets.Count > 0;

    public bool HasFilteredNativeLibraries => FilteredNativeLibraries.Count > 0;

    public bool HasFilteredPackages => FilteredPackages.Count > 0;

    public string LinkErrorMessage => string.IsNullOrEmpty(_linkErrorKey)
        ? string.Empty
        : _localizer.GetString(Area, _linkErrorKey);

    public bool HasLinkError => !string.IsNullOrEmpty(_linkErrorKey);

    public IReadOnlyList<AboutLinkViewItem> Links
    {
        get => _links;
        private set => SetProperty(ref _links, value);
    }

    public IReadOnlyList<string> PrivacyPoints
    {
        get => _privacyPoints;
        private set => SetProperty(ref _privacyPoints, value);
    }

    public IReadOnlyList<AboutModelViewItem> Models
    {
        get => _models;
        private set => SetProperty(ref _models, value);
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> Packages
    {
        get => _packages;
        private set => SetProperty(ref _packages, value);
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> NativeLibraries
    {
        get => _nativeLibraries;
        private set => SetProperty(ref _nativeLibraries, value);
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> Fonts
    {
        get => _fonts;
        private set => SetProperty(ref _fonts, value);
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> Datasets
    {
        get => _datasets;
        private set => SetProperty(ref _datasets, value);
    }

    public IReadOnlyList<AboutModelViewItem> FilteredModels
    {
        get => _filteredModels;
        private set
        {
            if (SetProperty(ref _filteredModels, value))
            {
                OnPropertyChanged(nameof(HasFilteredModels));
                OnPropertyChanged(nameof(ModelsCountLabel));
            }
        }
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> FilteredPackages
    {
        get => _filteredPackages;
        private set
        {
            if (SetProperty(ref _filteredPackages, value))
            {
                OnPropertyChanged(nameof(HasFilteredPackages));
                OnPropertyChanged(nameof(PackagesCountLabel));
            }
        }
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> FilteredNativeLibraries
    {
        get => _filteredNativeLibraries;
        private set
        {
            if (SetProperty(ref _filteredNativeLibraries, value))
            {
                OnPropertyChanged(nameof(HasFilteredNativeLibraries));
                OnPropertyChanged(nameof(NativeLibsCountLabel));
            }
        }
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> FilteredFonts
    {
        get => _filteredFonts;
        private set
        {
            if (SetProperty(ref _filteredFonts, value))
            {
                OnPropertyChanged(nameof(HasFilteredFonts));
                OnPropertyChanged(nameof(FontsCountLabel));
            }
        }
    }

    public IReadOnlyList<ThirdPartyNoticeEntry> FilteredDatasets
    {
        get => _filteredDatasets;
        private set
        {
            if (SetProperty(ref _filteredDatasets, value))
            {
                OnPropertyChanged(nameof(HasFilteredDatasets));
                OnPropertyChanged(nameof(DatasetsCountLabel));
            }
        }
    }

    public IRelayCommand<string> OpenLinkCommand { get; }

    public IRelayCommand OpenNoticesFileCommand { get; }

    public IRelayCommand ReloadNoticesCommand { get; }

    public IRelayCommand CopyVersionCommand { get; }

    public IRelayCommand ClearFilterCommand { get; }

    public IRelayCommand ToggleFullLicenceTextsCommand { get; }

    /// <summary>Loads <c>THIRD_PARTY_NOTICES.md</c> once on demand when the About page is opened.</summary>
    public void EnsureNoticesLoaded()
    {
        if (NoticesState != NoticesLoadState.Idle)
        {
            return;
        }

        LoadNoticesCore();
    }

    /// <summary>
    /// Handles page activation: re-attaches localisation notifications, resets transient copy state,
    /// and lazy-loads third-party notices on first visit.
    /// </summary>
    public void OnPageLoaded()
    {
        Attach();
        IsVersionCopied = false;
        EnsureNoticesLoaded();
    }

    /// <summary>Re-subscribes to <see cref="Localizer.CultureChanged"/> and synchronises copy after a prior <see cref="Detach"/>.</summary>
    public void Attach()
    {
        bool shouldSubscribe;
        lock (_cultureGate)
        {
            if (_disposed || _isAttached)
            {
                return;
            }

            _isAttached = true;
            shouldSubscribe = true;
        }

        if (shouldSubscribe)
        {
            _localizer.CultureChanged += OnCultureChanged;
            RebuildLocalizedCollections();
            ApplyFilter();
            RaiseAllLocalizedPropertiesChanged();
        }
    }

    /// <summary>Unsubscribes from <see cref="Localizer.CultureChanged"/> so an unloaded page never leaks.</summary>
    public void Detach()
    {
        bool shouldUnsubscribe;
        lock (_cultureGate)
        {
            if (!_isAttached)
            {
                return;
            }

            _isAttached = false;
            shouldUnsubscribe = true;
        }

        if (shouldUnsubscribe)
        {
            _localizer.CultureChanged -= OnCultureChanged;
        }
    }

    public void Dispose()
    {
        bool shouldUnsubscribe;
        lock (_cultureGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldUnsubscribe = _isAttached;
            _isAttached = false;
        }

        if (shouldUnsubscribe)
        {
            _localizer.CultureChanged -= OnCultureChanged;
        }
    }

    private void LoadNoticesCore()
    {
        NoticesLoadResult result = _noticesProvider.Load();
        _noticesFilePath = result.FilePath;

        if (result.State == NoticesLoadState.Loaded && result.Document is not null)
        {
            Packages = result.Document.Packages;
            NativeLibraries = result.Document.NativeLibraries;
            Fonts = result.Document.Fonts;
            Datasets = result.Document.Datasets;
            FullLicenceText = result.Document.FullLicenceTexts;
        }
        else
        {
            Packages = [];
            NativeLibraries = [];
            Fonts = [];
            Datasets = [];
            FullLicenceText = string.Empty;
        }

        NoticesState = result.State;
        OnPropertyChanged(nameof(HasNoticesFile));
        OnPropertyChanged(nameof(NoticesErrorMessage));
        OpenNoticesFileCommand.NotifyCanExecuteChanged();
        ApplyFilter();
    }

    private void OnCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        long version = e.Version;
        _dispatchToUi(() =>
        {
            lock (_cultureGate)
            {
                if (_disposed || !_isAttached || version <= _lastAppliedCultureVersion)
                {
                    return;
                }

                _lastAppliedCultureVersion = version;
            }

            RebuildLocalizedCollections();
            ApplyFilter();
            RaiseAllLocalizedPropertiesChanged();
        });
    }

    private void RebuildLocalizedCollections()
    {
        Links =
        [
            new AboutLinkViewItem("repo", _localizer.GetString(Area, "Link_Repository"), RepositoryUrl),
            new AboutLinkViewItem("releases", _localizer.GetString(Area, "Link_Releases"), ReleasesUrl),
            new AboutLinkViewItem("issues", _localizer.GetString(Area, "Link_Issues"), IssuesUrl),
            new AboutLinkViewItem("licence", _localizer.GetString(Area, "Link_Licence"), MitLicenceUrl),
        ];

        PrivacyPoints =
        [
            _localizer.GetString(Area, "Privacy_OnDevice"),
            _localizer.GetString(Area, "Privacy_NoTelemetry"),
            _localizer.GetString(Area, "Privacy_OptionalRemote"),
            _localizer.GetString(Area, "Privacy_LocalData"),
        ];

        var modelItems = new List<AboutModelViewItem>(_catalog.Entries.Count);
        for (int i = 0; i < _catalog.Entries.Count; i++)
        {
            ModelCatalogEntry entry = _catalog.Entries[i];
            string roleLabel = entry.Role switch
            {
                ModelRole.Asr => _localizer.GetString(Area, "Role_Asr"),
                ModelRole.Punctuation => _localizer.GetString(Area, "Role_Punctuation"),
                _ => _localizer.GetString(Area, "Role_Translation"),
            };
            modelItems.Add(new AboutModelViewItem(
                Id: entry.Id,
                Role: entry.Role,
                RoleLabel: roleLabel,
                Licence: entry.Licence,
                LicenceUrl: entry.LicenceUrl,
                Attribution: entry.Attribution,
                IsDefault: entry.IsDefault,
                SizeLabel: FormatByteSize(entry.TotalBytes)));
        }

        Models = modelItems;
    }

    private void RaiseAllLocalizedPropertiesChanged()
    {
        OnPropertyChanged(nameof(AppName));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(VersionLabel));
        OnPropertyChanged(nameof(LicenceLabel));
        OnPropertyChanged(nameof(AppLicence));
        OnPropertyChanged(nameof(CopyVersionButtonText));
        OnPropertyChanged(nameof(LinksSectionTitle));
        OnPropertyChanged(nameof(PrivacySectionTitle));
        OnPropertyChanged(nameof(ModelsSectionTitle));
        OnPropertyChanged(nameof(ModelsSectionHint));
        OnPropertyChanged(nameof(DefaultBadgeText));
        OnPropertyChanged(nameof(OpenLicenceText));
        OnPropertyChanged(nameof(OpenSourceText));
        OnPropertyChanged(nameof(FontsSectionTitle));
        OnPropertyChanged(nameof(PackagesSectionTitle));
        OnPropertyChanged(nameof(NativeLibsSectionTitle));
        OnPropertyChanged(nameof(DatasetsSectionTitle));
        OnPropertyChanged(nameof(FilterLabel));
        OnPropertyChanged(nameof(ClearFilterText));
        OnPropertyChanged(nameof(NoticesMissingTitle));
        OnPropertyChanged(nameof(NoticesMissingHint));
        OnPropertyChanged(nameof(ReloadNoticesText));
        OnPropertyChanged(nameof(OpenNoticesFileText));
        OnPropertyChanged(nameof(FullLicenceToggleText));
        OnPropertyChanged(nameof(ModelsCountLabel));
        OnPropertyChanged(nameof(FontsCountLabel));
        OnPropertyChanged(nameof(DatasetsCountLabel));
        OnPropertyChanged(nameof(NativeLibsCountLabel));
        OnPropertyChanged(nameof(PackagesCountLabel));
        OnPropertyChanged(nameof(NoMatchesMessage));
        OnPropertyChanged(nameof(NoticesErrorMessage));
        OnPropertyChanged(nameof(LinkErrorMessage));
    }

    private void ApplyFilter()
    {
        string query = FilterText.Trim();
        if (query.Length == 0)
        {
            FilteredModels = Models;
            FilteredPackages = Packages;
            FilteredNativeLibraries = NativeLibraries;
            FilteredFonts = Fonts;
            FilteredDatasets = Datasets;
        }
        else
        {
            FilteredModels = FilterModels(Models, query);
            FilteredPackages = FilterEntries(Packages, query);
            FilteredNativeLibraries = FilterEntries(NativeLibraries, query);
            FilteredFonts = FilterEntries(Fonts, query);
            FilteredDatasets = FilterEntries(Datasets, query);
        }

        OnPropertyChanged(nameof(HasNoFilterMatches));
    }

    private static IReadOnlyList<AboutModelViewItem> FilterModels(IReadOnlyList<AboutModelViewItem> source, string query)
    {
        var matches = new List<AboutModelViewItem>();
        for (int i = 0; i < source.Count; i++)
        {
            AboutModelViewItem item = source[i];
            if (item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Licence.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Attribution.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.RoleLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(item);
            }
        }

        return matches;
    }

    private static IReadOnlyList<ThirdPartyNoticeEntry> FilterEntries(IReadOnlyList<ThirdPartyNoticeEntry> source, string query)
    {
        var matches = new List<ThirdPartyNoticeEntry>();
        for (int i = 0; i < source.Count; i++)
        {
            ThirdPartyNoticeEntry item = source[i];
            if (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Licence.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Attribution.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Version.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(item);
            }
        }

        return matches;
    }

    private void SetLinkErrorKey(string? key)
    {
        if (string.Equals(_linkErrorKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _linkErrorKey = key;
        OnPropertyChanged(nameof(LinkErrorMessage));
        OnPropertyChanged(nameof(HasLinkError));
    }

    private void OpenLink(string? url)
    {
        SetLinkErrorKey(null);
        if (!AboutShellLinkOpener.TryGetAllowedExternalUri(url, out Uri? uri) || uri is null)
        {
            SetLinkErrorKey("Link_NotHttps");
            return;
        }

        try
        {
            _linkOpener.OpenExternalUrl(uri.AbsoluteUri);
        }
        catch (Exception)
        {
            SetLinkErrorKey("Link_OpenError");
        }
    }

    private void OpenNoticesFile()
    {
        SetLinkErrorKey(null);
        if (string.IsNullOrWhiteSpace(_noticesFilePath))
        {
            return;
        }

        try
        {
            _linkOpener.OpenLocalNoticesFile(_noticesFilePath);
        }
        catch (Exception)
        {
            SetLinkErrorKey("Notices_OpenFileError");
        }
    }

    private void CopyVersion()
    {
        SetLinkErrorKey(null);
        try
        {
            _copyText?.Invoke(Version);
            IsVersionCopied = true;
        }
        catch (Exception)
        {
            IsVersionCopied = false;
            SetLinkErrorKey("Copy_Failed");
        }
    }

    private void ClearFilter() => FilterText = string.Empty;

    private void ToggleFullLicenceTexts() => IsFullLicenceTextExpanded = !IsFullLicenceTextExpanded;

    private static string FormatByteSize(long bytes)
    {
        if (bytes <= 0)
        {
            return string.Empty;
        }

        const double gigabyte = 1_000_000_000.0;
        const double megabyte = 1_000_000.0;
        const double kilobyte = 1_000.0;

        if (bytes >= gigabyte)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / gigabyte:0.00} GB");
        }

        if (bytes >= megabyte)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / megabyte:0.0} MB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / kilobyte:0.#} KB");
    }
}
