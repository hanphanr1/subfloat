using SubFloat.App.Features.Controller;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;

namespace SubFloat.App.Tests.ModelManager;

internal sealed class ManualTimeProvider(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _utcNow = start ?? new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public override long GetTimestamp() => _utcNow.UtcTicks;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}

internal sealed class InlineUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;

    public void InvokeAsync(Action action) => action();
}

internal sealed class FakeModelLinkOpener : IModelLinkOpener
{
    public bool ShouldSucceed { get; set; } = true;

    public List<string> OpenedUrls { get; } = [];

    public bool TryOpenLicenceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !ShouldSucceed)
        {
            return false;
        }

        OpenedUrls.Add(url);
        return true;
    }
}

internal sealed class FakeShellController : IShellController
{
    private AppSettings _settings;
    private AppState _state;
    private long _settingsVersion;
    private long _stateVersion;

    public FakeShellController(AppSettings? initialSettings = null, AppStatus initialStatus = AppStatus.SetupRequired)
    {
        _settings = Clone(initialSettings ?? new AppSettings());
        _state = new AppState(
            Version: 1,
            Status: initialStatus,
            Issue: initialStatus == AppStatus.SetupRequired ? AppIssue.For(AppIssueCode.ModelMissing, _settings.Asr.ModelId) : null,
            TranslationIssue: null,
            Download: null,
            Mode: _settings.Captions.Mode,
            OverlayVisible: true,
            OverlayLocked: _settings.Overlay.Locked);
        _stateVersion = 1;
    }

    public event Action<AppState>? StateChanged;

    public event Action<SettingsSnapshot>? SettingsChanged;

    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State => _state;

    public AppSettings CurrentSettings => Clone(_settings);

    public long SettingsVersion => _settingsVersion;

    public CaptionPresenter? Presenter { get; private set; }

    public int StartCallCount { get; private set; }

    public int StopCallCount { get; private set; }

    public List<AppFixAction> ExecutedFixes { get; } = [];

    public List<string> EventLog { get; } = [];

    public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Clone(_settings));

    public Task<SettingsSnapshot> GetSettingsSnapshotAsync() =>
        Task.FromResult(new SettingsSnapshot(_settingsVersion, Clone(_settings)));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task StartAsync()
    {
        StartCallCount++;
        EventLog.Add("controller:start");
        PublishState(_state with
        {
            Status = AppStatus.Listening,
            Issue = null,
        });
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        StopCallCount++;
        EventLog.Add("controller:stop");
        PublishState(_state with
        {
            Status = AppStatus.Off,
            Issue = null,
        });
        return Task.CompletedTask;
    }

    public Task PauseAsync()
    {
        PublishState(_state with { Status = AppStatus.Paused });
        return Task.CompletedTask;
    }

    public Task ResumeAsync()
    {
        PublishState(_state with { Status = AppStatus.Listening });
        return Task.CompletedTask;
    }

    public Task TogglePauseAsync() => _state.Status == AppStatus.Paused ? ResumeAsync() : PauseAsync();

    public Task SetModeAsync(CaptionMode mode) => UpdateSettingsAsync(s => s.Captions.Mode = mode);

    public Task SetLockedAsync(bool locked) => UpdateSettingsAsync(s => s.Overlay.Locked = locked);

    public Task SetOverlayVisibleAsync(bool visible)
    {
        PublishState(_state with { OverlayVisible = visible });
        return Task.CompletedTask;
    }

    public Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        AppSettings next = Clone(_settings);
        edit(next);
        _settings = next;
        _settingsVersion++;
        EventLog.Add($"settings:update:{_settingsVersion}");
        SettingsChanged?.Invoke(new SettingsSnapshot(_settingsVersion, Clone(_settings)));
        return Task.CompletedTask;
    }

    public Task<bool> ExecuteFixAsync(AppFixAction fix)
    {
        ExecutedFixes.Add(fix);
        EventLog.Add($"fix:{fix}");
        if (fix == AppFixAction.Retry)
        {
            PublishState(_state with { TranslationIssue = null });
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    public void PublishState(AppState next)
    {
        _stateVersion = Math.Max(_stateVersion + 1, next.Version);
        _state = next with { Version = _stateVersion };
        StateChanged?.Invoke(_state);
    }

    public void SetPresenter(CaptionPresenter? presenter)
    {
        Presenter = presenter;
        PresenterChanged?.Invoke(presenter);
    }

    private static AppSettings Clone(AppSettings source) =>
        SettingsJson.Deserialize(SettingsJson.Serialize(source));
}

internal sealed class FakeModelTransferService : IModelTransferService
{
    private readonly Dictionary<string, ModelInstallState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _partialBytes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<ModelCatalogEntry, IProgress<ModelDownloadProgress>, CancellationToken, Task>> _downloadHandlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<ModelCatalogEntry, CancellationToken, Task<ModelInstallState>>> _verifyHandlers =
        new(StringComparer.OrdinalIgnoreCase);

    public List<string> DownloadCalls { get; } = [];

    public List<string> VerifyCalls { get; } = [];

    public List<string> DeleteCalls { get; } = [];

    public List<string>? SharedEventLog { get; set; }

    public bool DeleteResult { get; set; } = true;

    public void SetState(string modelId, ModelInstallState state, long partialBytes = 0)
    {
        _states[modelId] = state;
        _partialBytes[modelId] = partialBytes;
    }

    public void OnDownload(string modelId, Func<ModelCatalogEntry, IProgress<ModelDownloadProgress>, CancellationToken, Task> handler) =>
        _downloadHandlers[modelId] = handler;

    public void OnVerify(string modelId, Func<ModelCatalogEntry, CancellationToken, Task<ModelInstallState>> handler) =>
        _verifyHandlers[modelId] = handler;

    public ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry)
    {
        if (!entry.IsPublished)
        {
            return new ModelInstallInfo(entry.Id, ModelInstallState.NotPublished, $"/models/{entry.Id}", $"/models/.{entry.Id}.staging", 0, 0, 0);
        }

        ModelInstallState state = _states.TryGetValue(entry.Id, out ModelInstallState found)
            ? found
            : ModelInstallState.NotInstalled;
        long expected = entry.TotalBytes;
        long existing = state is ModelInstallState.Installed or ModelInstallState.Verified ? expected : 0;
        long partial = _partialBytes.TryGetValue(entry.Id, out long part) ? part : 0;
        return new ModelInstallInfo(entry.Id, state, $"/models/{entry.Id}", $"/models/{entry.Id}.part", expected, existing, partial);
    }

    public async Task<ModelInstallInfo> VerifyAsync(ModelCatalogEntry entry, CancellationToken cancellationToken)
    {
        VerifyCalls.Add(entry.Id);
        SharedEventLog?.Add($"verify:{entry.Id}");
        ModelInstallState result;
        if (_verifyHandlers.TryGetValue(entry.Id, out var handler))
        {
            result = await handler(entry, cancellationToken);
        }
        else
        {
            ModelInstallInfo info = GetInstallInfo(entry);
            result = info.IsInstalled ? ModelInstallState.Verified : info.State;
        }

        _states[entry.Id] = result;
        return GetInstallInfo(entry);
    }

    public async Task DownloadAsync(ModelCatalogEntry entry, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
    {
        DownloadCalls.Add(entry.Id);
        SharedEventLog?.Add($"download:{entry.Id}");

        if (!entry.IsPublished)
        {
            throw new ModelDownloadException(ModelDownloadErrorKind.NotPublished, entry.Id, "Unpublished.");
        }

        if (_downloadHandlers.TryGetValue(entry.Id, out var handler))
        {
            await handler(entry, progress, cancellationToken);
            return;
        }

        long total = entry.TotalBytes;
        progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Starting, 0, total, 0, null));
        progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Downloading, total / 2, total, 10_000_000, TimeSpan.FromSeconds(5)));
        progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Verifying, total, total, 0, TimeSpan.Zero));
        progress.Report(new ModelDownloadProgress(entry.Id, ModelDownloadPhase.Completed, total, total, 10_000_000, TimeSpan.Zero));
        _states[entry.Id] = ModelInstallState.Verified;
        _partialBytes[entry.Id] = 0;
    }

    public bool Delete(ModelCatalogEntry entry)
    {
        DeleteCalls.Add(entry.Id);
        SharedEventLog?.Add($"delete:{entry.Id}");
        if (!DeleteResult)
        {
            return false;
        }

        _states[entry.Id] = entry.IsPublished ? ModelInstallState.NotInstalled : ModelInstallState.NotPublished;
        _partialBytes[entry.Id] = 0;
        return true;
    }
}
