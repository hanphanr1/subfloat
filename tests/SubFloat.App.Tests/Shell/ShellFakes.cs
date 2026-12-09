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

/// <summary>
/// Thread-affine UI dispatcher for tests: <see cref="CheckAccess"/> returns <see langword="true"/> only on the
/// owning UI thread; off-thread calls are queued and pumped on the UI thread like a real WPF <c>Dispatcher</c>.
/// </summary>
internal sealed class ThreadAffineUiDispatcher : IUiDispatcher
{
    private readonly int _uiThreadId;
    private readonly ConcurrentQueue<Action> _queue = new();

    public ThreadAffineUiDispatcher(int? uiThreadId = null)
    {
        _uiThreadId = uiThreadId ?? Environment.CurrentManagedThreadId;
    }

    public int QueuedCount => _queue.Count;

    public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThreadId;

    public void InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _queue.Enqueue(action);
    }

    public int Pump(Action? afterEach = null)
    {
        if (!CheckAccess())
        {
            throw new InvalidOperationException("Pump must be called on the owning UI thread.");
        }

        int count = 0;
        while (_queue.TryDequeue(out Action? action))
        {
            action();
            afterEach?.Invoke();
            count++;
        }

        return count;
    }
}

/// <summary>Queues all dispatched work without thread affinity for async interleaving tests.</summary>
internal sealed class QueuedUiDispatcher : IUiDispatcher
{
    private readonly ConcurrentQueue<Action> _queue = new();

    public bool CheckAccess() => false;

    public void InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _queue.Enqueue(action);
    }

    public int Pump(Action? afterEach = null)
    {
        int count = 0;
        while (_queue.TryDequeue(out Action? action))
        {
            action();
            afterEach?.Invoke();
            count++;
        }

        return count;
    }
}

/// <summary>
/// Deterministic fake <see cref="TimeProvider"/> supporting one-shot and periodic <see cref="ITimer"/>s
/// with manual <see cref="Advance"/> so coalescer and debounce tests never depend on wall-clock timers.
/// </summary>
internal sealed class FakeTimerTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _utcNow = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(t => !t.Disposed && t.NextFireUtc.HasValue);
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new FakeTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.SetScheduleLocked(dueTime, period, _utcNow);
        }

        return timer;
    }

    public int Advance(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
        DateTimeOffset target;
        lock (_gate)
        {
            target = _utcNow + delta;
        }

        int fired = 0;
        while (true)
        {
            FakeTimer? due = null;
            DateTimeOffset dueAt = default;
            lock (_gate)
            {
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.Disposed || timer.NextFireUtc is not { } next || next > target)
                    {
                        continue;
                    }

                    if (due is null || next < dueAt)
                    {
                        due = timer;
                        dueAt = next;
                    }
                }

                if (due is null)
                {
                    _utcNow = target;
                    break;
                }

                _utcNow = dueAt;
                due.AdvanceScheduleAfterFireLocked(_utcNow);
            }

            due.InvokeCallback();
            fired++;
        }

        return fired;
    }

    private sealed class FakeTimer(FakeTimerTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public bool Disposed { get; private set; }

        public DateTimeOffset? NextFireUtc { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (Disposed)
                {
                    return false;
                }

                SetScheduleLocked(dueTime, period, owner._utcNow);
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                Disposed = true;
                NextFireUtc = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void SetScheduleLocked(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
        {
            _period = period;
            NextFireUtc = dueTime == Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero
                ? null
                : now + dueTime;
        }

        public void AdvanceScheduleAfterFireLocked(DateTimeOffset now)
        {
            NextFireUtc = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                ? null
                : now + _period;
        }

        public void InvokeCallback() => callback(state);
    }
}

internal sealed class FakeAppShutdownHook : IAppShutdownHook
{
    public event EventHandler? Exiting;

    public void RaiseExiting() => Exiting?.Invoke(this, EventArgs.Empty);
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
    public HashSet<string> AvailablePages { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "overview",
        "captions",
        "audio",
        "translation",
        "models",
        "history",
    };

    public List<string> NavigatedPages { get; } = [];

    public List<AppFixAction> NavigatedFixes { get; } = [];

    public bool NavigateResult { get; set; } = true;

    public bool FixNavigateResult { get; set; } = true;

    public bool CanNavigate(string pageId) => AvailablePages.Contains(pageId);

    public bool CanNavigateForFix(AppFixAction fix)
    {
        string? pageId = RemoteEndpointPolicy.PageIdForFix(fix);
        return pageId is not null && AvailablePages.Contains(pageId);
    }

    public bool Navigate(string pageId)
    {
        NavigatedPages.Add(pageId);
        return NavigateResult && AvailablePages.Contains(pageId);
    }

    public bool TryNavigateForFix(AppFixAction fix)
    {
        NavigatedFixes.Add(fix);
        return FixNavigateResult && CanNavigateForFix(fix);
    }
}

internal sealed class FakeAppShell : IAppShell
{
    public event EventHandler? ActivationRequested;

    public int ExitRequests { get; private set; }

    public void RaiseActivation() => ActivationRequested?.Invoke(this, EventArgs.Empty);

    public void RequestExit(int exitCode = ShellExitCodes.Ok) => ExitRequests++;
}

internal sealed class DisposablePageContent(string id, Action? onDispose = null) : IDisposable
{
    public string Id { get; } = id;

    public int DisposeCount { get; private set; }

    public bool IsDisposed => DisposeCount > 0;

    public void Dispose()
    {
        DisposeCount++;
        onDispose?.Invoke();
    }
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
    private long _settingsVersion;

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

    public event Action<SettingsSnapshot>? SettingsChanged;

    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State => _state;

    public AppSettings CurrentSettings => Clone(_settings);

    public long SettingsVersion => _settingsVersion;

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

    public void PublishSettingsSnapshot(long version, AppSettings settings) =>
        SettingsChanged?.Invoke(new SettingsSnapshot(version, Clone(settings)));

    public void PublishPresenter(CaptionPresenter? presenter)
    {
        Presenter = presenter;
        PresenterChanged?.Invoke(presenter);
    }

    public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Clone(_settings));

    public Task<SettingsSnapshot> GetSettingsSnapshotAsync() =>
        Task.FromResult(new SettingsSnapshot(_settingsVersion, Clone(_settings)));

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
        long version = ++_settingsVersion;

        if (_state.Mode != next.Captions.Mode || _state.OverlayLocked != next.Overlay.Locked)
        {
            PublishState(_state with
            {
                Version = _state.Version + 1,
                Mode = next.Captions.Mode,
                OverlayLocked = next.Overlay.Locked,
            });
        }

        SettingsChanged?.Invoke(new SettingsSnapshot(version, Clone(_settings)));
        return Task.CompletedTask;
    }

    public int OnlineKeyChanges => Volatile.Read(ref _onlineKeyChanges);

    public Task OnlineKeyChangedAsync()
    {
        Interlocked.Increment(ref _onlineKeyChanges);
        return Task.CompletedTask;
    }

    private int _onlineKeyChanges;

    public Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        ExecutedFixes.Enqueue(fix);
        bool handled = FixHandler?.Invoke(fix) ?? RemoteEndpointPolicy.IsControllerOwnedFix(fix);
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
