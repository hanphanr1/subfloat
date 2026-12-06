using System.Collections.Concurrent;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Tests.Shell;

internal sealed class InlineUiDispatcher : IUiDispatcher
{
    public int DispatchCount { get; private set; }

    public bool CheckAccess() => true;

    public void InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        DispatchCount++;
        action();
    }
}

internal sealed class FakeThemeApplier : IThemeApplier
{
    public List<ThemePreference> AppliedPreferences { get; } = [];

    public bool IsHighContrast { get; set; }

    public bool IsSystemLight { get; set; }

    public ResolvedTheme CurrentTheme { get; private set; } = ResolvedTheme.Dark;

    public event EventHandler<ResolvedTheme>? ThemeChanged;

    public ResolvedTheme Apply(ThemePreference preference)
    {
        AppliedPreferences.Add(preference);
        ResolvedTheme resolved = ThemeResolver.Resolve(preference, IsHighContrast, IsSystemLight);
        CurrentTheme = resolved;
        ThemeChanged?.Invoke(this, resolved);
        return resolved;
    }
}

internal sealed class FakeClipboardService : IClipboardService
{
    public string? LastText { get; private set; }

    public bool Succeeds { get; set; } = true;

    public bool TrySetText(string text)
    {
        if (!Succeeds)
        {
            return false;
        }

        LastText = text;
        return true;
    }
}

internal sealed class RecordingShellNavigator : IShellNavigator
{
    public List<string> NavigatedPages { get; } = [];

    public List<AppFixAction> NavigatedFixes { get; } = [];

    public bool NavigateResult { get; set; } = true;

    public bool FixNavigateResult { get; set; } = true;

    public bool Navigate(string pageId)
    {
        NavigatedPages.Add(pageId);
        return NavigateResult;
    }

    public bool TryNavigateForFix(AppFixAction fix)
    {
        NavigatedFixes.Add(fix);
        return FixNavigateResult;
    }
}

internal sealed class FakeAppShell : IAppShell
{
    public event EventHandler? ActivationRequested;

    public int ExitRequests { get; private set; }

    public void RaiseActivation() => ActivationRequested?.Invoke(this, EventArgs.Empty);

    public void RequestExit(int exitCode = ShellExitCodes.Ok) => ExitRequests++;
}

internal sealed class DisposablePageContent(string id) : IDisposable
{
    public string Id { get; } = id;

    public int DisposeCount { get; private set; }

    public bool IsDisposed => DisposeCount > 0;

    public void Dispose() => DisposeCount++;
}

internal sealed class FakeNavPage(
    string id,
    int order,
    string titleArea = "Shell",
    string titleKey = "Nav_Overview",
    string icon = "overview") : INavPage
{
    public string Id { get; } = id;

    public int Order { get; } = order;

    public string TitleArea { get; } = titleArea;

    public string TitleKey { get; } = titleKey;

    public string Icon { get; } = icon;

    public int CreateCount { get; private set; }

    public List<DisposablePageContent> CreatedContents { get; } = [];

    public object CreateContent()
    {
        CreateCount++;
        var content = new DisposablePageContent($"{Id}#{CreateCount}");
        CreatedContents.Add(content);
        return content;
    }
}

internal sealed class FakeShellController : IShellController
{
    private AppSettings _settings = new();
    private AppState _state = new(0, AppStatus.Off, null, null, null, CaptionMode.Dual, OverlayVisible: true, OverlayLocked: true);

    public FakeShellController(AppSettings? initialSettings = null, AppState? initialState = null)
    {
        if (initialSettings is not null)
        {
            _settings = Clone(initialSettings);
        }

        if (initialState is not null)
        {
            _state = initialState;
        }
    }

    public event Action<AppState>? StateChanged;

    public event Action<AppSettings>? SettingsChanged;

    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State => _state;

    public AppSettings CurrentSettings => Clone(_settings);

    public CaptionPresenter? Presenter { get; private set; }

    public int InitializeCount { get; private set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public int PauseCount { get; private set; }

    public int ResumeCount { get; private set; }

    public int UpdateSettingsCount { get; private set; }

    public ConcurrentQueue<AppFixAction> ExecutedFixes { get; } = new();

    public Func<AppFixAction, bool>? FixHandler { get; set; }

    public void PublishState(AppState state)
    {
        _state = state;
        StateChanged?.Invoke(state);
    }

    public void PublishPresenter(CaptionPresenter? presenter)
    {
        Presenter = presenter;
        PresenterChanged?.Invoke(presenter);
    }

    public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Clone(_settings));

    public Task InitializeAsync()
    {
        InitializeCount++;
        return Task.CompletedTask;
    }

    public Task StartAsync()
    {
        StartCount++;
        PublishState(_state with { Version = _state.Version + 1, Status = AppStatus.Listening, Issue = null });
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        StopCount++;
        PublishState(_state with { Version = _state.Version + 1, Status = AppStatus.Off, Issue = null });
        return Task.CompletedTask;
    }

    public Task PauseAsync()
    {
        PauseCount++;
        PublishState(_state with { Version = _state.Version + 1, Status = AppStatus.Paused });
        return Task.CompletedTask;
    }

    public Task ResumeAsync()
    {
        ResumeCount++;
        PublishState(_state with { Version = _state.Version + 1, Status = AppStatus.Listening });
        return Task.CompletedTask;
    }

    public Task TogglePauseAsync() => _state.Status switch
    {
        AppStatus.Off or AppStatus.Error => StartAsync(),
        AppStatus.Paused => ResumeAsync(),
        _ => PauseAsync(),
    };

    public Task SetModeAsync(CaptionMode mode) => UpdateSettingsAsync(s => s.Captions.Mode = mode);

    public Task SetLockedAsync(bool locked) => UpdateSettingsAsync(s => s.Overlay.Locked = locked);

    public Task SetOverlayVisibleAsync(bool visible)
    {
        PublishState(_state with { Version = _state.Version + 1, OverlayVisible = visible });
        return Task.CompletedTask;
    }

    public Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        AppSettings next = Clone(_settings);
        edit(next);
        SettingsValidator.Validate(next);
        _settings = next;
        UpdateSettingsCount++;

        if (_state.Mode != next.Captions.Mode || _state.OverlayLocked != next.Overlay.Locked)
        {
            PublishState(_state with
            {
                Version = _state.Version + 1,
                Mode = next.Captions.Mode,
                OverlayLocked = next.Overlay.Locked,
            });
        }

        SettingsChanged?.Invoke(Clone(_settings));
        return Task.CompletedTask;
    }

    public Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        ExecutedFixes.Enqueue(fix);
        bool handled = FixHandler?.Invoke(fix) ?? fix is AppFixAction.Retry or AppFixAction.DownloadModel or AppFixAction.RedownloadModel or AppFixAction.RetryDownload or AppFixAction.UseSmallerModel;
        return Task.FromResult(handled);
    }

    private static AppSettings Clone(AppSettings source) =>
        SettingsJson.Deserialize(SettingsJson.Serialize(source));
}

internal sealed class FakeMainWindowHost : IMainWindowHost
{
    public bool IsVisible { get; private set; }

    public bool IsClosed { get; private set; }

    public int ShowCalls { get; private set; }

    public int ActivateCalls { get; private set; }

    public int HideCalls { get; private set; }

    public int ShutdownCloseCalls { get; private set; }

    public event EventHandler<WindowClosingRequest>? ClosingRequested;

    public void Show()
    {
        ShowCalls++;
        IsVisible = true;
    }

    public void Activate() => ActivateCalls++;

    public void Hide()
    {
        HideCalls++;
        IsVisible = false;
    }

    public void CloseForShutdown()
    {
        ShutdownCloseCalls++;
        IsVisible = false;
        IsClosed = true;
    }

    public WindowClosingRequest SimulateUserClose()
    {
        var req = new WindowClosingRequest();
        ClosingRequested?.Invoke(this, req);
        return req;
    }
}
