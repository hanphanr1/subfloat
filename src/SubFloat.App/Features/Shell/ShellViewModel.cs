using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>One item in the main window navigation rail backed by an <see cref="INavPage"/>.</summary>
public sealed partial class NavPageItemViewModel : ObservableObject
{
    public NavPageItemViewModel(INavPage page, string title)
    {
        Page = page ?? throw new ArgumentNullException(nameof(page));
        _title = title;
    }

    public INavPage Page { get; }

    public string Id => Page.Id;

    public int Order => Page.Order;

    public string Icon => Page.Icon;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Display option for the shell theme picker.</summary>
public sealed partial class ThemeOptionViewModel(ThemePreference preference, string label) : ObservableObject
{
    public ThemePreference Preference { get; } = preference;

    [ObservableProperty]
    private string _label = label;
}

/// <summary>Display option for the shell UI language picker.</summary>
public sealed partial class LanguageOptionViewModel(string code, string label) : ObservableObject
{
    public string Code { get; } = code;

    [ObservableProperty]
    private string _label = label;
}

/// <summary>
/// View model for the main window shell: ordered navigation discovery from <see cref="NavPageCatalog"/>,
/// lazy page content creation on the UI thread with strict <see cref="IDisposable"/> cleanup on switch/hide/teardown,
/// live theme and language switching, and monotonic version guards for culture and settings updates.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IShellNavigator, IDisposable
{
    public const string ResourceArea = "Shell";

    private readonly NavPageCatalog _catalog;
    private readonly Localizer _localizer;
    private readonly IShellController _controller;
    private readonly IThemeApplier _themeApplier;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<object?> _disposeContent;
    private readonly ShellNavigationRouter? _router;
    private readonly Lock _versionGate = new();

    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private bool _suppressSettingWrites;
    private bool _disposed;

    public ShellViewModel(
        NavPageCatalog catalog,
        Localizer localizer,
        IShellController controller,
        IThemeApplier themeApplier,
        IUiDispatcher dispatcher,
        Action<object?>? disposeContent = null,
        ShellNavigationRouter? router = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _themeApplier = themeApplier ?? throw new ArgumentNullException(nameof(themeApplier));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _disposeContent = disposeContent ?? DisposeContentDefault;
        _router = router;
        _router?.Attach(this);

        NavigationItems = [];
        foreach (INavPage page in _catalog.Pages)
        {
            NavigationItems.Add(new NavPageItemViewModel(page, ResolveTitle(page)));
        }

        ThemeOptions =
        [
            new ThemeOptionViewModel(ThemePreference.Dark, _localizer[ResourceArea, "Theme_Dark"]),
            new ThemeOptionViewModel(ThemePreference.Light, _localizer[ResourceArea, "Theme_Light"]),
            new ThemeOptionViewModel(ThemePreference.System, _localizer[ResourceArea, "Theme_System"]),
        ];

        LanguageOptions =
        [
            new LanguageOptionViewModel("vi", _localizer[ResourceArea, "Language_Vietnamese"]),
            new LanguageOptionViewModel("en", _localizer[ResourceArea, "Language_English"]),
        ];

        _hasPages = NavigationItems.Count > 0;
        _appliedSettingsVersion = _controller.SettingsVersion;
        ApplySettingsSnapshot(_controller.CurrentSettings);
        RefreshLocalizedText();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
    }

    public ObservableCollection<NavPageItemViewModel> NavigationItems { get; }

    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }

    public IReadOnlyList<LanguageOptionViewModel> LanguageOptions { get; }

    public long AppliedCultureVersion
    {
        get
        {
            lock (_versionGate)
            {
                return _appliedCultureVersion;
            }
        }
    }

    [ObservableProperty]
    private bool _hasPages;

    [ObservableProperty]
    private bool _isLoadingPage;

    [ObservableProperty]
    private NavPageItemViewModel? _selectedItem;

    [ObservableProperty]
    private object? _activePageContent;

    [ObservableProperty]
    private ThemePreference _selectedTheme = ThemePreference.Dark;

    [ObservableProperty]
    private string _selectedLanguage = "vi";

    [ObservableProperty]
    private bool _isRemoteEndpointActive;

    [ObservableProperty]
    private string _windowTitle = string.Empty;

    [ObservableProperty]
    private string _navigationLabel = string.Empty;

    [ObservableProperty]
    private string _themeLabel = string.Empty;

    [ObservableProperty]
    private string _languageLabel = string.Empty;

    [ObservableProperty]
    private string _remoteEndpointNotice = string.Empty;

    [ObservableProperty]
    private string _emptyPagesTitle = string.Empty;

    [ObservableProperty]
    private string _emptyPagesDetail = string.Empty;

    [ObservableProperty]
    private string _loadingPageText = string.Empty;

    [ObservableProperty]
    private string _minimizeTooltip = string.Empty;

    [ObservableProperty]
    private string _maximizeTooltip = string.Empty;

    [ObservableProperty]
    private string _restoreTooltip = string.Empty;

    [ObservableProperty]
    private string _closeTooltip = string.Empty;

    /// <summary>Opens the first registered page when none is selected yet, or rebuilds the selected page after hide.</summary>
    public bool EnsureActivePageLoaded()
    {
        if (_disposed || NavigationItems.Count == 0)
        {
            return false;
        }

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    EnsureActivePageLoaded();
                }
            });
            return true;
        }

        if (SelectedItem is not null && ActivePageContent is not null)
        {
            return true;
        }

        NavPageItemViewModel target = SelectedItem ?? NavigationItems[0];
        return ActivateItem(target, forceRecreate: ActivePageContent is null);
    }

    public bool CanNavigate(string pageId) =>
        !_disposed && FindItem(pageId) is not null;

    public bool CanNavigateForFix(AppFixAction fix)
    {
        if (_disposed)
        {
            return false;
        }

        string? targetPageId = RemoteEndpointPolicy.PageIdForFix(fix);
        return targetPageId is not null && FindItem(targetPageId) is not null;
    }

    public bool Navigate(string pageId)
    {
        if (_disposed)
        {
            return false;
        }

        NavPageItemViewModel? match = FindItem(pageId);
        if (match is null)
        {
            return false;
        }

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    ActivateItem(match, forceRecreate: ActivePageContent is null);
                }
            });
            return true;
        }

        return ActivateItem(match, forceRecreate: ActivePageContent is null);
    }

    public bool TryNavigateForFix(AppFixAction fix)
    {
        string? targetPageId = RemoteEndpointPolicy.PageIdForFix(fix);
        return targetPageId is not null && Navigate(targetPageId);
    }

    /// <summary>Releases and disposes the active page view/model when the window hides to tray (RAM-light).</summary>
    public void ClearActiveContent()
    {
        object? previous = ActivePageContent;
        if (previous is null)
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            // Never touch WPF visual elements off the UI thread (e.g. post-shutdown host dispose).
            return;
        }

        ActivePageContent = null;
        _disposeContent(previous);
    }

    public async Task SelectThemeAsync(ThemePreference preference)
    {
        if (_disposed)
        {
            return;
        }

        _suppressSettingWrites = true;
        try
        {
            SelectedTheme = preference;
        }
        finally
        {
            _suppressSettingWrites = false;
        }

        _themeApplier.Apply(preference);
        await _controller.UpdateSettingsAsync(s => s.Ui.Theme = preference).ConfigureAwait(false);
    }

    public async Task SelectLanguageAsync(string languageCode)
    {
        if (_disposed || string.IsNullOrWhiteSpace(languageCode))
        {
            return;
        }

        string normalized = languageCode.Trim();
        _suppressSettingWrites = true;
        try
        {
            SelectedLanguage = normalized;
        }
        finally
        {
            _suppressSettingWrites = false;
        }

        _localizer.SetCulture(normalized);
        await _controller.UpdateSettingsAsync(s => s.Ui.Language = normalized).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a culture change only when <see cref="CultureChangedEventArgs.Version"/> is strictly greater than
    /// the last applied version (PLAN Phase E out-of-order guard).
    /// </summary>
    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed)
        {
            return;
        }

        lock (_versionGate)
        {
            if (e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            lock (_versionGate)
            {
                if (e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedText();
            _suppressSettingWrites = true;
            try
            {
                SelectedLanguage = _localizer.CurrentCulture.TwoLetterISOLanguageName;
            }
            finally
            {
                _suppressSettingWrites = false;
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _router?.Detach(this);
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        ClearActiveContent();
    }

    partial void OnSelectedItemChanged(NavPageItemViewModel? oldValue, NavPageItemViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        if (!_disposed && newValue is not null && !ReferenceEquals(oldValue, newValue))
        {
            LoadPageContent(newValue);
        }
    }

    partial void OnSelectedThemeChanged(ThemePreference value)
    {
        if (_suppressSettingWrites || _disposed)
        {
            return;
        }

        _ = SelectThemeSafeAsync(value);
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        if (_suppressSettingWrites || _disposed || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _ = SelectLanguageSafeAsync(value);
    }

    private NavPageItemViewModel? FindItem(string? pageId)
    {
        if (string.IsNullOrWhiteSpace(pageId))
        {
            return null;
        }

        foreach (NavPageItemViewModel item in NavigationItems)
        {
            if (string.Equals(item.Id, pageId, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private async Task SelectThemeSafeAsync(ThemePreference preference)
    {
        try
        {
            await SelectThemeAsync(preference).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    private async Task SelectLanguageSafeAsync(string code)
    {
        try
        {
            await SelectLanguageAsync(code).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    private bool ActivateItem(NavPageItemViewModel target, bool forceRecreate)
    {
        if (ReferenceEquals(SelectedItem, target))
        {
            if (forceRecreate)
            {
                LoadPageContent(target);
            }

            return true;
        }

        SelectedItem = target;
        return true;
    }

    private void LoadPageContent(NavPageItemViewModel target)
    {
        object? previous = ActivePageContent;
        IsLoadingPage = true;
        try
        {
            object created = target.Page.CreateContent();
            ActivePageContent = created;
        }
        finally
        {
            IsLoadingPage = false;
            if (previous is not null && !ReferenceEquals(previous, ActivePageContent))
            {
                _disposeContent(previous);
            }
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

        lock (_versionGate)
        {
            if (snapshot.Version <= _appliedSettingsVersion)
            {
                return;
            }

            _appliedSettingsVersion = snapshot.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            lock (_versionGate)
            {
                if (snapshot.Version < _appliedSettingsVersion)
                {
                    return;
                }
            }

            ApplySettingsSnapshot(snapshot.Settings);
        });
    }

    private void ApplySettingsSnapshot(AppSettings settings)
    {
        _suppressSettingWrites = true;
        try
        {
            SelectedTheme = settings.Ui.Theme;
            SelectedLanguage = string.IsNullOrWhiteSpace(settings.Ui.Language) ? "vi" : settings.Ui.Language;
            IsRemoteEndpointActive = RemoteEndpointPolicy.IsNonLoopbackRemoteActive(settings.Translation);
        }
        finally
        {
            _suppressSettingWrites = false;
        }
    }

    private void RefreshLocalizedText()
    {
        foreach (NavPageItemViewModel item in NavigationItems)
        {
            item.Title = ResolveTitle(item.Page);
        }

        ThemeOptions[0].Label = _localizer[ResourceArea, "Theme_Dark"];
        ThemeOptions[1].Label = _localizer[ResourceArea, "Theme_Light"];
        ThemeOptions[2].Label = _localizer[ResourceArea, "Theme_System"];

        LanguageOptions[0].Label = _localizer[ResourceArea, "Language_Vietnamese"];
        LanguageOptions[1].Label = _localizer[ResourceArea, "Language_English"];

        WindowTitle = _localizer[ResourceArea, "Window_Title"];
        NavigationLabel = _localizer[ResourceArea, "Nav_Label"];
        ThemeLabel = _localizer[ResourceArea, "Theme_Label"];
        LanguageLabel = _localizer[ResourceArea, "Language_Label"];
        RemoteEndpointNotice = _localizer[ResourceArea, "Notice_RemoteEndpoint"];
        EmptyPagesTitle = _localizer[ResourceArea, "Shell_EmptyPagesTitle"];
        EmptyPagesDetail = _localizer[ResourceArea, "Shell_EmptyPagesDetail"];
        LoadingPageText = _localizer[ResourceArea, "Shell_LoadingPage"];
        MinimizeTooltip = _localizer[ResourceArea, "Window_Minimize"];
        MaximizeTooltip = _localizer[ResourceArea, "Window_Maximize"];
        RestoreTooltip = _localizer[ResourceArea, "Window_Restore"];
        CloseTooltip = _localizer[ResourceArea, "Window_Close"];
    }

    private string ResolveTitle(INavPage page)
    {
        string localized = _localizer[page.TitleArea, page.TitleKey];
        return string.IsNullOrWhiteSpace(localized) ? page.Id : localized;
    }

    private static void DisposeContentDefault(object? content)
    {
        if (content is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
