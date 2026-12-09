using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Tests.TranslationPreferences;

/// <summary>Returns a scripted outcome, or waits for cancellation when <see cref="Hang"/> is set.</summary>
internal sealed class ScriptedConnectionTester : ITranslationConnectionTester
{
    private TaskCompletionSource<ConnectionTestRequest> _started = NewStarted();

    public ConnectionTestState Outcome { get; set; } = ConnectionTestState.Ok;

    public MiniMaxRegion ResolvedRegion { get; set; } = MiniMaxRegion.Auto;

    public ConnectionTestState? InternationalState { get; set; }

    public ConnectionTestState? ChinaState { get; set; }

    public Func<ConnectionTestRequest, CancellationToken, Task<ConnectionTestOutcome>>? Handler { get; set; }

    public bool Hang { get; set; }

    public Exception? Throw { get; set; }

    public ConcurrentQueue<ConnectionTestRequest> Requests { get; } = new();

    public CancellationToken LastToken { get; private set; }

    public Task<ConnectionTestRequest> Started => _started.Task;

    public void ResetStarted() => _started = NewStarted();

    public async Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken) =>
        (await TestDetailedAsync(request, cancellationToken)).State;

    public async Task<ConnectionTestOutcome> TestDetailedAsync(ConnectionTestRequest request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        LastToken = cancellationToken;
        _started.TrySetResult(request);
        if (Handler is { } custom)
        {
            return await custom(request, cancellationToken);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        if (Hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return new ConnectionTestOutcome(Outcome, ResolvedRegion, ResolvedModel: null, InternationalState, ChinaState);
    }

    private static TaskCompletionSource<ConnectionTestRequest> NewStarted() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Secret store whose writes fail. The message deliberately carries the value, so tests prove the page never shows an
/// exception message.
/// </summary>
internal sealed class FailingSecretStore : ISecretStore
{
    public bool TryGet(string name, [NotNullWhen(true)] out Secret? secret)
    {
        secret = null;
        return false;
    }

    public void Set(string name, Secret secret) =>
        throw new IOException("Simulated disk failure while writing " + secret.Reveal());

    public bool Remove(string name) => throw new IOException("Simulated disk failure.");

    public bool Contains(string name) => false;
}

/// <summary>
/// In-memory store. With <see cref="HoldFirstContains"/>, the first <see cref="Contains"/> answers from the state at
/// call time, then holds until released, so a slow first read can be overtaken by a later write.
/// <see cref="FailWrites"/> makes <see cref="Set"/> fail.
/// </summary>
internal sealed class GatedSecretStore(InMemorySecretStore? inner = null) : ISecretStore
{
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(10);
    private readonly InMemorySecretStore _inner = inner ?? new InMemorySecretStore();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new();
    private int _containsCalls;

    public bool FailWrites { get; set; }

    public bool HoldFirstContains { get; set; }

    public Task FirstContainsEntered => _entered.Task;

    public void ReleaseFirstContains() => _release.Set();

    public bool TryGet(string name, [NotNullWhen(true)] out Secret? secret) => _inner.TryGet(name, out secret);

    public void Set(string name, Secret secret)
    {
        if (FailWrites)
        {
            throw new IOException("Simulated disk failure.");
        }

        _inner.Set(name, secret);
    }

    public bool Remove(string name) => _inner.Remove(name);

    public bool Contains(string name)
    {
        bool result = _inner.Contains(name);
        if (HoldFirstContains && Interlocked.Increment(ref _containsCalls) == 1)
        {
            _entered.TrySetResult();
            if (!_release.Wait(HoldLimit))
            {
                throw new TimeoutException("The test never released the first read.");
            }
        }

        return result;
    }
}

/// <summary>Controller that has already been disposed: reading settings throws <see cref="ObjectDisposedException"/>.</summary>
internal sealed class DisposedShellController : IShellController
{
    public event Action<AppState>? StateChanged { add { } remove { } }

    public event Action<SettingsSnapshot>? SettingsChanged { add { } remove { } }

    public event Action<CaptionPresenter?>? PresenterChanged { add { } remove { } }

    public AppState State => throw Disposed();

    public AppSettings CurrentSettings => throw Disposed();

    public long SettingsVersion => throw Disposed();

    public CaptionPresenter? Presenter => throw Disposed();

    public Task<AppSettings> GetSettingsAsync() => Task.FromException<AppSettings>(Disposed());

    public Task<SettingsSnapshot> GetSettingsSnapshotAsync() => Task.FromException<SettingsSnapshot>(Disposed());

    public Task InitializeAsync() => Task.FromException(Disposed());

    public Task StartAsync() => Task.FromException(Disposed());

    public Task StopAsync() => Task.FromException(Disposed());

    public Task PauseAsync() => Task.FromException(Disposed());

    public Task ResumeAsync() => Task.FromException(Disposed());

    public Task TogglePauseAsync() => Task.FromException(Disposed());

    public Task SetModeAsync(CaptionMode mode) => Task.FromException(Disposed());

    public Task SetLockedAsync(bool locked) => Task.FromException(Disposed());

    public Task SetOverlayVisibleAsync(bool visible) => Task.FromException(Disposed());

    public Task UpdateSettingsAsync(Action<AppSettings> edit) => Task.FromException(Disposed());

    public Task<bool> ExecuteFixAsync(Features.Controller.AppFixAction fix) => Task.FromException<bool>(Disposed());

    private static ObjectDisposedException Disposed() => new(nameof(IShellController));
}

/// <summary>Records <see cref="IMainWindowService.Show"/> calls for tray navigation tests.</summary>
internal sealed class RecordingMainWindowService : IMainWindowService
{
    public List<string?> Shown { get; } = [];

    public bool IsOpen { get; private set; }

    public string? ActivePageId { get; private set; }

    public void Show(string? pageId = null)
    {
        Shown.Add(pageId);
        IsOpen = true;
        ActivePageId = pageId;
    }

    public void Hide() => IsOpen = false;

    public bool CanNavigate(string pageId) => true;

    public bool CanNavigateForFix(Features.Controller.AppFixAction fix) => true;

    public bool Navigate(string pageId)
    {
        ActivePageId = pageId;
        return true;
    }

    public bool TryNavigateForFix(Features.Controller.AppFixAction fix) => true;
}
