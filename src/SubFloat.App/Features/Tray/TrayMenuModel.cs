using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Hosting;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Languages;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Tray;

/// <summary>Stable identifiers for every system-tray menu item (SPEC §5.3).</summary>
public enum TrayMenuItemId
{
    Separator,
    StartPause,
    ShowOverlay,
    LockPosition,
    Mode,
    ModeSource,
    ModeTranslation,
    ModeDual,
    AudioSource,
    AudioSystem,
    AudioMicrophone,
    AudioApplication,
    SourceLanguage,
    SourceLanguageOption,
    TargetLanguage,
    TargetLanguageOption,
    HotkeyConflict,
    History,
    Settings,
    Quit,
    OfflineHint,
}

/// <summary>Immutable descriptor for a tray context-menu item or separator.</summary>
public sealed record TrayMenuItemModel(
    TrayMenuItemId Id,
    string Header,
    bool IsEnabled,
    bool IsCheckable,
    bool IsChecked,
    string InputGestureText,
    Func<Task>? Action,
    IReadOnlyList<TrayMenuItemModel> Children,
    bool IsSeparator = false,
    string? Tag = null)
{
    public static TrayMenuItemModel Separator { get; } = new(
        TrayMenuItemId.Separator,
        string.Empty,
        IsEnabled: false,
        IsCheckable: false,
        IsChecked: false,
        InputGestureText: string.Empty,
        Action: null,
        Children: [],
        IsSeparator: true);
}

/// <summary>Immutable snapshot of the full tray context menu.</summary>
public sealed record TrayMenuModel(long Version, IReadOnlyList<TrayMenuItemModel> Items);

/// <summary>Reports whether per-application WASAPI process loopback capture is supported on this OS.</summary>
public interface IProcessCaptureAvailability
{
    bool IsSupported { get; }
}

/// <summary>Async command target driven by the tray menu (implemented by <see cref="AppControllerTrayCommandTarget"/>).</summary>
public interface ITrayCommandTarget
{
    Task StartAsync();

    Task PauseAsync();

    Task ResumeAsync();

    Task ToggleOverlayAsync();

    Task ToggleLockAsync();

    Task SetModeAsync(CaptionMode mode);

    Task SetAudioSourceAsync(AudioSourceKind source);

    Task SetSourceLanguageAsync(string languageCode);

    Task SetTargetLanguageAsync(string languageCode);

    Task<AppSettings> GetSettingsAsync();
}

/// <summary>Adapts <see cref="AppController"/> to <see cref="ITrayCommandTarget"/>.</summary>
public sealed class AppControllerTrayCommandTarget(AppController controller) : ITrayCommandTarget
{
    private readonly AppController controller = controller ?? throw new ArgumentNullException(nameof(controller));

    public Task StartAsync() => controller.StartAsync();

    public Task PauseAsync() => controller.PauseAsync();

    public Task ResumeAsync() => controller.ResumeAsync();

    public Task ToggleOverlayAsync() => controller.ToggleOverlayAsync();

    public Task ToggleLockAsync() => controller.ToggleLockAsync();

    public Task SetModeAsync(CaptionMode mode) => controller.SetModeAsync(mode);

    public Task SetAudioSourceAsync(AudioSourceKind source) =>
        controller.UpdateSettingsAsync(s => s.Audio.Source = source);

    public Task SetSourceLanguageAsync(string languageCode) =>
        controller.UpdateSettingsAsync(s => s.Languages.Source = languageCode);

    public Task SetTargetLanguageAsync(string languageCode) =>
        controller.UpdateSettingsAsync(s => s.Languages.Target = languageCode);

    public Task<AppSettings> GetSettingsAsync() => controller.GetSettingsAsync();
}

/// <summary>
/// Maintains the live tray presentation state (icon kind, tooltip, and lazily built SPEC §5.3 menu model) with strict
/// monotonic version ordering across <see cref="AppState.Version"/>, <see cref="CultureChangedEventArgs.Version"/>,
/// and <see cref="HotkeyRegistrationSnapshot.Version"/>. Zero polling timers; coalesces settings refreshes on state
/// transitions; never reports unconfirmed optimistic checked state; raises <see cref="Updated"/> outside locks.
/// </summary>
public sealed class TrayController : IDisposable
{
    public const string Area = "Tray";

    private readonly Localizer localizer;
    private readonly ITrayCommandTarget commands;
    private readonly IAppShell shell;
    private readonly ITrayNavigationService navigation;
    private readonly IProcessCaptureAvailability processCapture;
    private readonly AppController? appController;
    private readonly IGlobalHotkeyService? hotkeyService;
    private readonly ILogger logger;

    private readonly Lock gate = new();
    private readonly Lock refreshGate = new();
    private AppState appState;
    private long appliedStateVersion;
    private long appliedCultureVersion;
    private long appliedHotkeyVersion;
    private HotkeyRegistrationSnapshot hotkeys = HotkeyRegistrationSnapshot.Empty;
    private AudioSourceKind audioSource;
    private bool hasConfiguredProcess;
    private string sourceLanguage;
    private string targetLanguage;
    private bool remoteEndpointActive;
    private long audioSelectionSeq;
    private long sourceLangSelectionSeq;
    private long targetLangSelectionSeq;
    private long menuVersion;
    private bool menuDirty = true;
    private TrayIconKind iconKind;
    private string tooltipText = string.Empty;
    private TrayMenuModel menu = new(0, []);
    private bool disposed;

    // Coalesced settings refresh state (at most one GetSettingsAsync in flight at a time).
    private Task? refreshTask;
    private bool refreshRequestedAgain;

    public TrayController(
        Localizer localizer,
        ITrayCommandTarget commands,
        IAppShell shell,
        ITrayNavigationService navigation,
        IProcessCaptureAvailability processCapture,
        AppController? appController = null,
        IGlobalHotkeyService? hotkeyService = null,
        AppSettings? initialSettings = null,
        ILogger<TrayController>? logger = null)
    {
        this.localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        this.commands = commands ?? throw new ArgumentNullException(nameof(commands));
        this.shell = shell ?? throw new ArgumentNullException(nameof(shell));
        this.navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
        this.processCapture = processCapture ?? throw new ArgumentNullException(nameof(processCapture));
        this.appController = appController;
        this.hotkeyService = hotkeyService;
        this.logger = logger ?? NullLogger<TrayController>.Instance;

        AppSettings seed = initialSettings ?? new AppSettings();
        audioSource = seed.Audio.Source;
        hasConfiguredProcess = seed.Audio.ProcessId is > 0;
        sourceLanguage = seed.Languages.Source;
        targetLanguage = seed.Languages.Target;
        remoteEndpointActive = RemoteEndpointIndicator.IsNonLoopbackActive(seed.Translation);
        appState = appController?.State ?? new AppState(0, AppStatus.Off, null, null, null, seed.Captions.Mode, OverlayVisible: true, OverlayLocked: seed.Overlay.Locked);
        appliedStateVersion = appState.Version;

        if (hotkeyService is not null)
        {
            hotkeys = hotkeyService.Snapshot;
            appliedHotkeyVersion = hotkeys.Version;
        }

        UpdateStatusLocked();

        this.localizer.CultureChanged += OnCultureChanged;
        this.navigation.AvailabilityChanged += OnNavigationAvailabilityChanged;
        if (this.appController is not null)
        {
            this.appController.StateChanged += ApplyState;
            ApplyState(this.appController.State);
        }

        if (this.hotkeyService is not null)
        {
            this.hotkeyService.SnapshotChanged += ApplyHotkeys;
            ApplyHotkeys(this.hotkeyService.Snapshot);
        }
    }

    /// <summary>Raised outside internal locks whenever icon, tooltip or menu changes.</summary>
    public event Action? Updated;

    public TrayIconKind IconKind
    {
        get
        {
            lock (gate)
            {
                return iconKind;
            }
        }
    }

    public string TooltipText
    {
        get
        {
            lock (gate)
            {
                return tooltipText;
            }
        }
    }

    /// <summary>
    /// Lazily materialized immutable menu snapshot. Avoids allocating menu items and closures on frequent
    /// <see cref="AppStatus.Silence"/> / <see cref="AppStatus.Listening"/> flips while the tray menu is closed.
    /// </summary>
    public TrayMenuModel Menu
    {
        get
        {
            lock (gate)
            {
                if (menuDirty)
                {
                    menu = BuildMenuLocked();
                    menuDirty = false;
                }

                return menu;
            }
        }
    }

    /// <summary>Monotonic version incremented whenever menu content changes (even before <see cref="Menu"/> is materialized).</summary>
    public long MenuVersion
    {
        get
        {
            lock (gate)
            {
                return menuVersion;
            }
        }
    }

    public bool IsRemoteEndpointActive
    {
        get
        {
            lock (gate)
            {
                return remoteEndpointActive;
            }
        }
    }

    public bool CanHandleLeftClick => navigation.CanNavigate(TrayNavigationTarget.MainWindow);

    public long AppliedStateVersion
    {
        get
        {
            lock (gate)
            {
                return appliedStateVersion;
            }
        }
    }

    public long AppliedCultureVersion
    {
        get
        {
            lock (gate)
            {
                return appliedCultureVersion;
            }
        }
    }

    /// <summary>
    /// Left-click on the tray icon opens the main window when a handler is registered (SPEC §5.3).
    /// Returns <see langword="true"/> if handled.
    /// </summary>
    public bool HandleLeftClick() =>
        navigation.CanNavigate(TrayNavigationTarget.MainWindow)
        && navigation.RequestNavigation(TrayNavigationTarget.MainWindow);

    /// <summary>Formats the tooltip using an externally rendered <see cref="StateText"/> (e.g. <see cref="LocalizedAppState.Text"/> read on UI dispatch).</summary>
    public string FormatTooltip(StateText stateText)
    {
        ArgumentNullException.ThrowIfNull(stateText);
        HotkeyRegistrationSnapshot currentHotkeys;
        bool isRemote;
        lock (gate)
        {
            currentHotkeys = hotkeys;
            isRemote = remoteEndpointActive;
        }

        return TrayTooltipFormatter.Format(stateText, currentHotkeys, isRemote, localizer);
    }

    /// <summary>Refreshes settings-derived menu and remote-indicator state from the controller (event-driven, coalesced, zero polling).</summary>
    public Task RefreshSettingsAsync(CancellationToken cancellationToken = default)
    {
        Task active = ScheduleSettingsRefresh();
        return cancellationToken.CanBeCanceled ? active.WaitAsync(cancellationToken) : active;
    }

    /// <summary>Awaits any currently coalesced settings refresh (for deterministic tests).</summary>
    internal Task WhenSettingsRefreshedAsync()
    {
        lock (refreshGate)
        {
            return refreshTask ?? Task.CompletedTask;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool changed = false;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            AudioSourceKind nextAudio = settings.Audio.Source;
            bool nextHasProcess = settings.Audio.ProcessId is > 0;
            string nextSourceLang = settings.Languages.Source;
            string nextTargetLang = settings.Languages.Target;
            bool nextRemote = RemoteEndpointIndicator.IsNonLoopbackActive(settings.Translation);

            if (nextAudio != audioSource
                || nextHasProcess != hasConfiguredProcess
                || !string.Equals(nextSourceLang, sourceLanguage, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(nextTargetLang, targetLanguage, StringComparison.OrdinalIgnoreCase)
                || nextRemote != remoteEndpointActive)
            {
                audioSource = nextAudio;
                hasConfiguredProcess = nextHasProcess;
                sourceLanguage = nextSourceLang;
                targetLanguage = nextTargetLang;
                remoteEndpointActive = nextRemote;
                UpdateStatusLocked();
                changed = true;
            }
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    public void ApplyState(AppState next)
    {
        ArgumentNullException.ThrowIfNull(next);

        bool changed = false;
        lock (gate)
        {
            if (disposed || next.Version <= appliedStateVersion)
            {
                return;
            }

            appliedStateVersion = next.Version;
            appState = next;
            UpdateStatusLocked();
            changed = true;
        }

        if (changed)
        {
            NotifyUpdated();
            if (appController is not null)
            {
                // Keep AC11 remote-endpoint indicator and settings-derived menu state fresh across state transitions
                // (e.g. user enables an OpenAI-compatible endpoint in Settings and starts captions).
                _ = ScheduleSettingsRefresh();
            }
        }
    }

    public void ApplyHotkeys(HotkeyRegistrationSnapshot next)
    {
        ArgumentNullException.ThrowIfNull(next);

        bool changed = false;
        lock (gate)
        {
            if (disposed || next.Version <= appliedHotkeyVersion)
            {
                return;
            }

            appliedHotkeyVersion = next.Version;
            hotkeys = next;
            UpdateStatusLocked();
            changed = true;
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    /// <summary>
    /// Handles <see cref="Localizer.CultureChanged"/> with strict monotonic <see cref="CultureChangedEventArgs.Version"/>
    /// checking (PLAN Phase E rule). Internal for direct out-of-order testing.
    /// </summary>
    internal void OnCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        bool changed = false;
        lock (gate)
        {
            if (disposed || e.Version <= appliedCultureVersion)
            {
                return;
            }

            appliedCultureVersion = e.Version;
            UpdateStatusLocked();
            // Materialize the menu immediately while localizer.CurrentCulture matches e.Culture so a later stale
            // culture notification cannot alter a lazily-built menu.
            menu = BuildMenuLocked();
            menuDirty = false;
            changed = true;
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        localizer.CultureChanged -= OnCultureChanged;
        navigation.AvailabilityChanged -= OnNavigationAvailabilityChanged;
        if (appController is not null)
        {
            appController.StateChanged -= ApplyState;
        }

        if (hotkeyService is not null)
        {
            hotkeyService.SnapshotChanged -= ApplyHotkeys;
        }
    }

    private void OnNavigationAvailabilityChanged(object? sender, EventArgs e)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            MarkMenuDirtyLocked();
        }

        NotifyUpdated();
    }

    private Task ScheduleSettingsRefresh()
    {
        lock (refreshGate)
        {
            if (Volatile.Read(ref disposed))
            {
                return Task.CompletedTask;
            }

            if (refreshTask is not null)
            {
                refreshRequestedAgain = true;
                return refreshTask;
            }

            refreshTask = Task.Run(RunCoalescedRefreshLoopAsync);
            return refreshTask;
        }
    }

    private async Task RunCoalescedRefreshLoopAsync()
    {
        while (true)
        {
            if (Volatile.Read(ref disposed))
            {
                break;
            }

            try
            {
                AppSettings latest = await commands.GetSettingsAsync().ConfigureAwait(false);
                ApplySettings(latest);
            }
            catch (OperationCanceledException)
            {
                // Shutdown or superseded refresh.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tray failed to refresh settings snapshot.");
            }

            lock (refreshGate)
            {
                if (refreshRequestedAgain && !Volatile.Read(ref disposed))
                {
                    refreshRequestedAgain = false;
                    continue;
                }

                refreshTask = null;
                break;
            }
        }
    }

    private void UpdateStatusLocked()
    {
        StateText stateText = StateCopy.Render(appState, localizer);
        iconKind = TrayIconResolver.ResolveKind(appState, hotkeys.HasConflicts);
        tooltipText = TrayTooltipFormatter.Format(stateText, hotkeys, remoteEndpointActive, localizer);
        MarkMenuDirtyLocked();
    }

    private void MarkMenuDirtyLocked()
    {
        menuVersion++;
        menuDirty = true;
    }

    private TrayMenuModel BuildMenuLocked()
    {
        List<TrayMenuItemModel> items =
        [
            BuildStartPauseItemLocked(),
            BuildShowOverlayItemLocked(),
            BuildLockPositionItemLocked(),
            BuildModeSubmenuLocked(),
            TrayMenuItemModel.Separator,
            BuildAudioSourceSubmenuLocked(),
            BuildSourceLanguageSubmenuLocked(),
            BuildTargetLanguageSubmenuLocked(),
        ];

        if (appState.ShowsOfflineHint)
        {
            items.Add(TrayMenuItemModel.Separator);
            items.Add(BuildOfflineHintItemLocked());
        }

        if (hotkeys.HasConflicts)
        {
            items.Add(TrayMenuItemModel.Separator);
            items.Add(BuildHotkeyConflictItemLocked());
        }

        items.Add(TrayMenuItemModel.Separator);
        items.Add(new TrayMenuItemModel(
            TrayMenuItemId.History,
            localizer[Area, "Menu_History"],
            IsEnabled: navigation.CanNavigate(TrayNavigationTarget.History),
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: () =>
            {
                navigation.RequestNavigation(TrayNavigationTarget.History);
                return Task.CompletedTask;
            },
            Children: []));

        items.Add(new TrayMenuItemModel(
            TrayMenuItemId.Settings,
            localizer[Area, "Menu_Settings"],
            IsEnabled: navigation.CanNavigate(TrayNavigationTarget.Settings),
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: () =>
            {
                navigation.RequestNavigation(TrayNavigationTarget.Settings);
                return Task.CompletedTask;
            },
            Children: []));

        items.Add(TrayMenuItemModel.Separator);
        items.Add(new TrayMenuItemModel(
            TrayMenuItemId.Quit,
            localizer[Area, "Menu_Quit"],
            IsEnabled: true,
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: () =>
            {
                shell.RequestExit();
                return Task.CompletedTask;
            },
            Children: []));

        return new TrayMenuModel(menuVersion, items.ToImmutableArray());
    }

    private TrayMenuItemModel BuildStartPauseItemLocked()
    {
        string gestureHint = GetRegisteredGestureTextLocked(HotkeyAction.PauseResume);

        return appState.Status switch
        {
            AppStatus.Listening or AppStatus.Silence or AppStatus.Slow => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_Pause"],
                IsEnabled: true,
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: gestureHint,
                Action: () => RunCommandAsync(commands.PauseAsync),
                Children: []),

            AppStatus.Paused => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_Resume"],
                IsEnabled: true,
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: gestureHint,
                Action: () => RunCommandAsync(commands.ResumeAsync),
                Children: []),

            AppStatus.SetupRequired => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_StartSetup"],
                IsEnabled: navigation.CanNavigate(TrayNavigationTarget.Setup),
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: string.Empty,
                Action: () =>
                {
                    navigation.RequestNavigation(TrayNavigationTarget.Setup);
                    return Task.CompletedTask;
                },
                Children: []),

            AppStatus.Loading => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_Loading"],
                IsEnabled: false,
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: string.Empty,
                Action: () => RunCommandAsync(commands.StartAsync),
                Children: []),

            AppStatus.Downloading => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_Downloading"],
                IsEnabled: false,
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: string.Empty,
                Action: () => RunCommandAsync(commands.StartAsync),
                Children: []),

            _ => new TrayMenuItemModel(
                TrayMenuItemId.StartPause,
                localizer[Area, "Menu_StartCaptions"],
                IsEnabled: true,
                IsCheckable: false,
                IsChecked: false,
                InputGestureText: gestureHint,
                Action: () => RunCommandAsync(commands.StartAsync),
                Children: []),
        };
    }

    private TrayMenuItemModel BuildShowOverlayItemLocked()
    {
        bool canShowOverlay = appState.Status is not (AppStatus.Off or AppStatus.SetupRequired or AppStatus.Downloading);
        return new TrayMenuItemModel(
            TrayMenuItemId.ShowOverlay,
            localizer[Area, "Menu_ShowOverlay"],
            IsEnabled: canShowOverlay,
            IsCheckable: true,
            IsChecked: appState.OverlayVisible,
            InputGestureText: GetRegisteredGestureTextLocked(HotkeyAction.ShowHideCaptions),
            Action: () => RunCommandAsync(commands.ToggleOverlayAsync),
            Children: []);
    }

    private TrayMenuItemModel BuildLockPositionItemLocked() => new(
        TrayMenuItemId.LockPosition,
        localizer[Area, "Menu_LockPosition"],
        IsEnabled: true,
        IsCheckable: true,
        IsChecked: appState.OverlayLocked,
        InputGestureText: GetRegisteredGestureTextLocked(HotkeyAction.ToggleLock),
        Action: () => RunCommandAsync(commands.ToggleLockAsync),
        Children: []);

    private TrayMenuItemModel BuildModeSubmenuLocked()
    {
        TrayMenuItemModel[] children =
        [
            new(
                TrayMenuItemId.ModeSource,
                localizer[Area, "Menu_Mode_Source"],
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: appState.Mode == CaptionMode.Source,
                InputGestureText: string.Empty,
                Action: () => RunCommandAsync(() => commands.SetModeAsync(CaptionMode.Source)),
                Children: []),
            new(
                TrayMenuItemId.ModeTranslation,
                localizer[Area, "Menu_Mode_Translation"],
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: appState.Mode == CaptionMode.Translation,
                InputGestureText: string.Empty,
                Action: () => RunCommandAsync(() => commands.SetModeAsync(CaptionMode.Translation)),
                Children: []),
            new(
                TrayMenuItemId.ModeDual,
                localizer[Area, "Menu_Mode_Dual"],
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: appState.Mode == CaptionMode.Dual,
                InputGestureText: string.Empty,
                Action: () => RunCommandAsync(() => commands.SetModeAsync(CaptionMode.Dual)),
                Children: []),
        ];

        return new TrayMenuItemModel(
            TrayMenuItemId.Mode,
            localizer[Area, "Menu_Mode"],
            IsEnabled: true,
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: GetRegisteredGestureTextLocked(HotkeyAction.CycleMode),
            Action: null,
            Children: children);
    }

    private TrayMenuItemModel BuildAudioSourceSubmenuLocked()
    {
        bool hasProcessSnapshot = hasConfiguredProcess;
        List<TrayMenuItemModel> children =
        [
            new(
                TrayMenuItemId.AudioSystem,
                localizer[Area, "Menu_Audio_System"],
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: audioSource == AudioSourceKind.System,
                InputGestureText: string.Empty,
                Action: () => SelectAudioSourceAsync(AudioSourceKind.System),
                Children: []),
            new(
                TrayMenuItemId.AudioMicrophone,
                localizer[Area, "Menu_Audio_Microphone"],
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: audioSource == AudioSourceKind.Microphone,
                InputGestureText: string.Empty,
                Action: () => SelectAudioSourceAsync(AudioSourceKind.Microphone),
                Children: []),
        ];

        if (processCapture.IsSupported)
        {
            children.Add(new TrayMenuItemModel(
                TrayMenuItemId.AudioApplication,
                localizer[Area, "Menu_Audio_Application"],
                IsEnabled: hasProcessSnapshot || navigation.CanNavigate(TrayNavigationTarget.Audio),
                IsCheckable: true,
                IsChecked: audioSource == AudioSourceKind.Application,
                InputGestureText: string.Empty,
                Action: () => SelectApplicationSourceAsync(hasProcessSnapshot),
                Children: []));
        }

        return new TrayMenuItemModel(
            TrayMenuItemId.AudioSource,
            localizer[Area, "Menu_AudioSource"],
            IsEnabled: true,
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: null,
            Children: children.ToImmutableArray());
    }

    private TrayMenuItemModel BuildSourceLanguageSubmenuLocked()
    {
        bool isVietnamese = IsVietnameseCulture(localizer.CurrentCulture);
        List<TrayMenuItemModel> children = new(LanguageCatalog.SourceLanguages.Count);
        foreach (LanguageInfo lang in LanguageCatalog.SourceLanguages)
        {
            string code = lang.Code;
            string label = isVietnamese ? lang.VietnameseName : lang.EnglishName;
            children.Add(new TrayMenuItemModel(
                TrayMenuItemId.SourceLanguageOption,
                label,
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: string.Equals(sourceLanguage, code, StringComparison.OrdinalIgnoreCase),
                InputGestureText: string.Empty,
                Action: () => SelectSourceLanguageAsync(code),
                Children: [],
                Tag: code));
        }

        return new TrayMenuItemModel(
            TrayMenuItemId.SourceLanguage,
            localizer[Area, "Menu_SourceLanguage"],
            IsEnabled: true,
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: null,
            Children: children.ToImmutableArray());
    }

    private TrayMenuItemModel BuildTargetLanguageSubmenuLocked()
    {
        bool isVietnamese = IsVietnameseCulture(localizer.CurrentCulture);
        List<TrayMenuItemModel> children = new(LanguageCatalog.TargetLanguages.Count);
        foreach (LanguageInfo lang in LanguageCatalog.TargetLanguages)
        {
            string code = lang.Code;
            string label = isVietnamese ? lang.VietnameseName : lang.EnglishName;
            children.Add(new TrayMenuItemModel(
                TrayMenuItemId.TargetLanguageOption,
                label,
                IsEnabled: true,
                IsCheckable: true,
                IsChecked: string.Equals(targetLanguage, code, StringComparison.OrdinalIgnoreCase),
                InputGestureText: string.Empty,
                Action: () => SelectTargetLanguageAsync(code),
                Children: [],
                Tag: code));
        }

        return new TrayMenuItemModel(
            TrayMenuItemId.TargetLanguage,
            localizer[Area, "Menu_TargetLanguage"],
            IsEnabled: true,
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: null,
            Children: children.ToImmutableArray());
    }

    /// <summary>Opens the Translation page, where a MiniMax key can be pasted.</summary>
    private TrayMenuItemModel BuildOfflineHintItemLocked() => new(
        TrayMenuItemId.OfflineHint,
        localizer["Translation", "Hint_OfflineBasic"],
        IsEnabled: navigation.CanNavigate(TrayNavigationTarget.Settings),
        IsCheckable: false,
        IsChecked: false,
        InputGestureText: string.Empty,
        Action: () =>
        {
            navigation.RequestNavigation(TrayNavigationTarget.Settings);
            return Task.CompletedTask;
        },
        Children: []);

    private TrayMenuItemModel BuildHotkeyConflictItemLocked()
    {
        ImmutableArray<HotkeyRegistrationEntry> conflicts = hotkeys.Conflicts;
        string header = conflicts.Length == 1
            ? localizer.Format(Area, "Menu_HotkeyConflict_Single", conflicts[0].DisplayGesture)
            : localizer.Format(Area, "Menu_HotkeyConflict_Multiple", conflicts.Length);

        return new TrayMenuItemModel(
            TrayMenuItemId.HotkeyConflict,
            header,
            IsEnabled: navigation.CanNavigate(TrayNavigationTarget.Hotkeys),
            IsCheckable: false,
            IsChecked: false,
            InputGestureText: string.Empty,
            Action: () =>
            {
                navigation.RequestNavigation(TrayNavigationTarget.Hotkeys);
                return Task.CompletedTask;
            },
            Children: []);
    }

    private string GetRegisteredGestureTextLocked(HotkeyAction action)
    {
        HotkeyRegistrationEntry entry = hotkeys.GetEntry(action);
        if (entry.Status == HotkeyRegistrationStatus.Registered)
        {
            return entry.DisplayGesture;
        }

        return entry.RestoredGesture is { IsEmpty: false } restored ? restored.ToString() : string.Empty;
    }

    private async Task SelectAudioSourceAsync(AudioSourceKind nextSource)
    {
        long seq;
        lock (gate)
        {
            seq = ++audioSelectionSeq;
        }

        bool succeeded = await RunCommandAsync(() => commands.SetAudioSourceAsync(nextSource)).ConfigureAwait(false);
        if (!succeeded)
        {
            if (appController is not null)
            {
                _ = ScheduleSettingsRefresh();
            }

            return;
        }

        bool changed = false;
        lock (gate)
        {
            if (!disposed && seq == audioSelectionSeq && audioSource != nextSource)
            {
                audioSource = nextSource;
                MarkMenuDirtyLocked();
                changed = true;
            }
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    private Task SelectApplicationSourceAsync(bool hasProcess)
    {
        if (!hasProcess)
        {
            navigation.RequestNavigation(TrayNavigationTarget.Audio);
            return Task.CompletedTask;
        }

        return SelectAudioSourceAsync(AudioSourceKind.Application);
    }

    private async Task SelectSourceLanguageAsync(string code)
    {
        long seq;
        lock (gate)
        {
            seq = ++sourceLangSelectionSeq;
        }

        bool succeeded = await RunCommandAsync(() => commands.SetSourceLanguageAsync(code)).ConfigureAwait(false);
        if (!succeeded)
        {
            if (appController is not null)
            {
                _ = ScheduleSettingsRefresh();
            }

            return;
        }

        bool changed = false;
        lock (gate)
        {
            if (!disposed && seq == sourceLangSelectionSeq && !string.Equals(sourceLanguage, code, StringComparison.OrdinalIgnoreCase))
            {
                sourceLanguage = code;
                MarkMenuDirtyLocked();
                changed = true;
            }
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    private async Task SelectTargetLanguageAsync(string code)
    {
        long seq;
        lock (gate)
        {
            seq = ++targetLangSelectionSeq;
        }

        bool succeeded = await RunCommandAsync(() => commands.SetTargetLanguageAsync(code)).ConfigureAwait(false);
        if (!succeeded)
        {
            if (appController is not null)
            {
                _ = ScheduleSettingsRefresh();
            }

            return;
        }

        bool changed = false;
        lock (gate)
        {
            if (!disposed && seq == targetLangSelectionSeq && !string.Equals(targetLanguage, code, StringComparison.OrdinalIgnoreCase))
            {
                targetLanguage = code;
                MarkMenuDirtyLocked();
                changed = true;
            }
        }

        if (changed)
        {
            NotifyUpdated();
        }
    }

    private async Task<bool> RunCommandAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Shutdown or superseded command.
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray menu command failed.");
            return false;
        }
    }

    private void NotifyUpdated()
    {
        try
        {
            Updated?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray subscriber failed.");
        }
    }

    private static bool IsVietnameseCulture(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName.Equals("vi", StringComparison.OrdinalIgnoreCase);
}
