using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;

namespace SubFloat.App.Features.Tray;

/// <summary>
/// Hosts the WPF <see cref="TaskbarIcon"/> and token-styled <see cref="ContextMenu"/> on the UI thread.
/// Left-click opens the main window; right-click opens the live menu (SPEC §5.3). Calls
/// <c>ForceCreate(enablesEfficiencyMode: false)</c> so the real-time caption pipeline never gets throttled to
/// Idle priority / EcoQoS. Marshals all WPF creation, updates, and teardown strictly onto the UI
/// <see cref="Dispatcher"/> so <see cref="StartAsync"/> and <see cref="StopAsync"/> are safe when invoked from
/// thread-pool threads by <see cref="IHost"/>. Rebuilds WPF menu items lazily when the menu opens instead of on
/// every speech/silence transition. Cleanly no-ops in headless hosts (<c>--self-test</c>, non-UI tests). Zero polling timers.
/// </summary>
internal sealed class TrayHostService : IHostedService, IDisposable
{
    private readonly TrayController trayController;
    private readonly AppController appController;
    private readonly LocalizedAppState localizedAppState;
    private readonly ITaskbarThemeSource taskbarTheme;
    private readonly ILogger logger;

    private readonly TrayIconRenderer iconRenderer = new();
    private Application? attachedApp;
    private Dispatcher? uiDispatcher;
    private ResourceDictionary? trayHostResources;
    private TaskbarIcon? taskbarIcon;
    private ContextMenu? contextMenu;
    private Style? menuItemStyle;
    private Style? separatorStyle;
    private long renderedMenuVersion = -1;
    private TrayIconKind? renderedIconKind;
    private bool? renderedLightTaskbar;
    private string? renderedTooltip;
    private int iconCreated;
    private int menuStylesLoaded;
    private int updateQueued;
    private int disposed;

    public TrayHostService(
        TrayController trayController,
        AppController appController,
        LocalizedAppState localizedAppState,
        ITaskbarThemeSource taskbarTheme,
        ILogger<TrayHostService>? logger = null)
    {
        this.trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));
        this.appController = appController ?? throw new ArgumentNullException(nameof(appController));
        this.localizedAppState = localizedAppState ?? throw new ArgumentNullException(nameof(localizedAppState));
        this.taskbarTheme = taskbarTheme ?? throw new ArgumentNullException(nameof(taskbarTheme));
        this.logger = logger ?? NullLogger<TrayHostService>.Instance;
    }

    /// <summary>True while the native taskbar icon exists and has not been disposed (safe to read from any thread).</summary>
    internal bool IsIconCreated => Volatile.Read(ref iconCreated) != 0;

    /// <summary>True once <c>TrayMenuResources.xaml</c> has been lazily loaded on first context-menu open.</summary>
    internal bool IsMenuStylesLoaded => Volatile.Read(ref menuStylesLoaded) != 0;

    /// <summary>Current count of materialized WPF items in the tray context menu (0 until first open).</summary>
    internal int MenuItemCount => contextMenu?.Items.Count ?? 0;

    /// <summary>Simulates the first tray context-menu open path on the UI thread for runtime tests.</summary>
    internal void PrepareContextMenuForTesting()
    {
        EnsureTrayMenuLoadedOnUiThread();
        SyncMenuIfDirtyOnUiThread();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Application? app = Application.Current;
        if (app is null)
        {
            // Headless host (--self-test / non-UI tests): create no tray icon or Win32 resources.
            return Task.CompletedTask;
        }

        Dispatcher dispatcher = app.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return Task.CompletedTask;
        }

        return StartCoreAsync(dispatcher, app, hostResourcesOverride: null, cancellationToken);
    }

    /// <summary>
    /// Runs the full production startup path on an explicit STA <see cref="Dispatcher"/> and theme
    /// <see cref="ResourceDictionary"/> without mutating the process-global <see cref="Application.Current"/> singleton.
    /// </summary>
    internal Task StartForTestingAsync(Dispatcher dispatcher, ResourceDictionary? hostResources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return StartCoreAsync(dispatcher, app: null, hostResourcesOverride: hostResources, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Teardown();
        return Task.CompletedTask;
    }

    public void Dispose() => Teardown();

    private async Task StartCoreAsync(
        Dispatcher dispatcher,
        Application? app,
        ResourceDictionary? hostResourcesOverride,
        CancellationToken cancellationToken)
    {
        uiDispatcher = dispatcher;

        // Every WPF object (Application.Exit, ResourceDictionary, ContextMenu, TaskbarIcon) must be touched on the UI dispatcher.
        await RunOnDispatcherAsync(dispatcher, () =>
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            if (app is not null)
            {
                attachedApp = app;
                app.Exit += OnApplicationExit;
            }

            if (taskbarTheme is WindowsTaskbarThemeSource windowsTheme)
            {
                windowsTheme.Start();
            }

            trayHostResources = hostResourcesOverride ?? app?.Resources;
            CreateContextMenuShell();
            CreateTaskbarIcon();

            trayController.Updated += ScheduleUiRefresh;
            taskbarTheme.Changed += OnThemeChanged;
            localizedAppState.Changed += OnLocalizedStateChanged;

            // Populate initial icon and tooltip immediately; defer loading TrayMenuResources.xaml and building
            // WPF MenuItems until the user actually opens the tray context menu (SPEC §4.9 RAM-light idle).
            ApplyLatestOnUiThread(forceMenuSync: false);
        }, cancellationToken).ConfigureAwait(false);

        await appController.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        await trayController.RefreshSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref disposed) == 0 && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            await RunOnDispatcherAsync(dispatcher, () => ApplyLatestOnUiThread(forceMenuSync: false), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private void CreateContextMenuShell()
    {
        contextMenu = new ContextMenu();
        contextMenu.Opened += OnContextMenuOpened;
    }

    private void EnsureTrayMenuLoadedOnUiThread()
    {
        if (contextMenu is null || Volatile.Read(ref disposed) != 0 || Volatile.Read(ref menuStylesLoaded) != 0)
        {
            return;
        }

        var menuResources = new ResourceDictionary
        {
            Source = ThemeManager.GetPackUri("Features/Tray/TrayMenuResources.xaml"),
        };

        Style? contextMenuStyle = menuResources["SubFloat.TrayContextMenu"] as Style;
        menuItemStyle = menuResources["SubFloat.TrayMenuItem"] as Style;
        separatorStyle = Application.Current?.TryFindResource("SubFloat.Separator") as Style
            ?? trayHostResources?["SubFloat.Separator"] as Style
            ?? menuResources["SubFloat.Separator"] as Style;

        contextMenu.Style = contextMenuStyle;
        if (trayHostResources is not null && Application.Current is null)
        {
            contextMenu.Resources.MergedDictionaries.Add(trayHostResources);
        }

        Volatile.Write(ref menuStylesLoaded, 1);
    }

    private void CreateTaskbarIcon()
    {
        taskbarIcon = new TaskbarIcon
        {
            MenuActivation = PopupActivationMode.RightClick,
            NoLeftClickDelay = true,
            LeftClickCommand = new RelayCommand(() => _ = trayController.HandleLeftClick()),
            ContextMenu = contextMenu,
        };
        taskbarIcon.PreviewTrayContextMenuOpen += OnPreviewTrayContextMenuOpen;

        // Disable H.NotifyIcon's default Efficiency Mode so Windows does not throttle the process to Idle priority + EcoQoS.
        taskbarIcon.ForceCreate(enablesEfficiencyMode: false);
        Volatile.Write(ref iconCreated, 1);
    }

    private void OnPreviewTrayContextMenuOpen(object sender, RoutedEventArgs e)
    {
        // Load TrayMenuResources.xaml and materialize menu items BEFORE H.NotifyIcon shows the popup so placement
        // and styling are exact on the very first right-click with zero idle RAM cost beforehand.
        EnsureTrayMenuLoadedOnUiThread();
        SyncMenuIfDirtyOnUiThread();
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        // Belt-and-suspenders guard if opened programmatically or via keyboard without PreviewTrayContextMenuOpen.
        EnsureTrayMenuLoadedOnUiThread();
        SyncMenuIfDirtyOnUiThread();

        // Event-driven settings sync on menu open so edits made in Settings pages reflect without any polling timer.
        _ = RefreshSettingsOnOpenAsync();
    }

    private async Task RefreshSettingsOnOpenAsync()
    {
        await trayController.RefreshSettingsAsync().ConfigureAwait(false);
        ScheduleUiRefresh();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ScheduleUiRefresh();

    private void OnLocalizedStateChanged(StateText _) => ScheduleUiRefresh();

    private void ScheduleUiRefresh()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        Dispatcher? dispatcher = uiDispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Interlocked.Exchange(ref updateQueued, 1) != 0)
        {
            return;
        }

        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                Interlocked.Exchange(ref updateQueued, 0);
                if (Volatile.Read(ref disposed) == 0)
                {
                    ApplyLatestOnUiThread(forceMenuSync: false);
                }
            });
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref updateQueued, 0);
        }
    }

    private void ApplyLatestOnUiThread(bool forceMenuSync)
    {
        if (uiDispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            ScheduleUiRefresh();
            return;
        }

        if (taskbarIcon is null || contextMenu is null || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        TrayIconKind kind = trayController.IconKind;
        bool lightTaskbar = taskbarTheme.IsLightTaskbar;
        if (renderedIconKind != kind || renderedLightTaskbar != lightTaskbar)
        {
            Icon? icon = iconRenderer.GetIcon(kind, lightTaskbar);
            if (icon is not null)
            {
                taskbarIcon.UpdateIcon(icon);
            }

            renderedIconKind = kind;
            renderedLightTaskbar = lightTaskbar;
        }

        string tooltip = trayController.FormatTooltip(localizedAppState.Text);
        if (!string.Equals(renderedTooltip, tooltip, StringComparison.Ordinal))
        {
            taskbarIcon.ToolTipText = tooltip;
            renderedTooltip = tooltip;
        }

        // Only rebuild WPF MenuItems while the menu is actually open (or explicitly forced).
        if (forceMenuSync || contextMenu.IsOpen)
        {
            SyncMenuIfDirtyOnUiThread();
        }
    }

    private void SyncMenuIfDirtyOnUiThread()
    {
        if (contextMenu is null || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        EnsureTrayMenuLoadedOnUiThread();

        long currentVersion = trayController.MenuVersion;
        if (renderedMenuVersion == currentVersion)
        {
            return;
        }

        TrayMenuModel model = trayController.Menu;
        SyncMenuItems(contextMenu.Items, model.Items);
        renderedMenuVersion = model.Version;
    }

    private void SyncMenuItems(ItemCollection target, IReadOnlyList<TrayMenuItemModel> items)
    {
        target.Clear();
        foreach (TrayMenuItemModel item in items)
        {
            target.Add(BuildWpfElement(item));
        }
    }

    private object BuildWpfElement(TrayMenuItemModel model)
    {
        if (model.IsSeparator)
        {
            return new Separator { Style = separatorStyle };
        }

        var menuItem = new MenuItem
        {
            Header = model.Header,
            IsEnabled = model.IsEnabled,
            IsCheckable = model.IsCheckable,
            IsChecked = model.IsChecked,
            InputGestureText = model.InputGestureText,
            Style = menuItemStyle,
        };

        if (model.Children.Count > 0)
        {
            foreach (TrayMenuItemModel child in model.Children)
            {
                menuItem.Items.Add(BuildWpfElement(child));
            }
        }
        else if (model.Action is { } action)
        {
            menuItem.Click += (_, _) =>
            {
                // Keep checked state driven solely by TrayController snapshots so clicking an already-selected
                // radio option (mode, audio source, language) does not visually uncheck itself.
                if (model.IsCheckable)
                {
                    menuItem.IsChecked = model.IsChecked;
                }

                _ = InvokeMenuActionAsync(action, model.Id);
            };
        }

        return menuItem;
    }

    private async Task InvokeMenuActionAsync(Func<Task> action, TrayMenuItemId id)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray menu item {ItemId} action failed.", id);
        }
    }

    private void OnApplicationExit(object sender, ExitEventArgs e) => Teardown();

    private void Teardown()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        trayController.Updated -= ScheduleUiRefresh;
        taskbarTheme.Changed -= OnThemeChanged;
        localizedAppState.Changed -= OnLocalizedStateChanged;

        Dispatcher? dispatcher = uiDispatcher;
        if (dispatcher is not null)
        {
            if (dispatcher.CheckAccess())
            {
                DisposeUiResourcesOnUiThread();
                return;
            }

            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    dispatcher.Invoke(DisposeUiResourcesOnUiThread);
                    return;
                }
                catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
                {
                    // Dispatcher shut down concurrently; fall through to non-WPF cleanup only.
                }
            }

            // Dispatcher is already shutting down or gone: never touch WPF DispatcherObjects off-thread.
            Volatile.Write(ref iconCreated, 0);
            attachedApp = null;
            iconRenderer.Dispose();
            taskbarTheme.Dispose();
            return;
        }

        Volatile.Write(ref iconCreated, 0);
        iconRenderer.Dispose();
        taskbarTheme.Dispose();
    }

    private void DisposeUiResourcesOnUiThread()
    {
        if (attachedApp is { } app)
        {
            app.Exit -= OnApplicationExit;
            attachedApp = null;
        }

        if (contextMenu is not null)
        {
            contextMenu.Opened -= OnContextMenuOpened;
            contextMenu.Items.Clear();
            contextMenu = null;
        }

        trayHostResources = null;
        Volatile.Write(ref menuStylesLoaded, 0);
        Volatile.Write(ref iconCreated, 0);
        if (taskbarIcon is not null)
        {
            taskbarIcon.PreviewTrayContextMenuOpen -= OnPreviewTrayContextMenuOpen;
            try
            {
                taskbarIcon.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "TaskbarIcon disposal failed.");
            }

            taskbarIcon = null;
        }

        iconRenderer.Dispose();
        taskbarTheme.Dispose();
    }

    private static Task RunOnDispatcherAsync(Dispatcher dispatcher, Action action, CancellationToken cancellationToken)
    {
        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).Task;
    }
}
