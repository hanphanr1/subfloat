using System.Text.Json;
using System.Windows;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.History;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Overview;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Metrics;
using SubFloat.Core.Settings;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>Dispatcher adapter wired directly to the UiSmoke STA host's real WPF <see cref="System.Windows.Threading.Dispatcher"/>.</summary>
internal sealed class SmokeUiDispatcher(System.Windows.Threading.Dispatcher dispatcher) : IUiDispatcher
{
    public bool CheckAccess() => dispatcher.CheckAccess();

    public void InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }
}

/// <summary>Theme applier wired directly to the UiSmoke STA host's application resources.</summary>
internal sealed class SmokeThemeApplier(Action<ResolvedTheme> apply) : IThemeApplier
{
    public ResolvedTheme CurrentTheme { get; private set; } = ResolvedTheme.Dark;

    public event EventHandler<ResolvedTheme>? ThemeChanged;

    public ResolvedTheme Apply(ThemePreference preference)
    {
        ResolvedTheme resolved = ThemeResolver.Resolve(preference, isSystemHighContrast: false, isSystemLight: false);
        CurrentTheme = resolved;
        apply(resolved);
        ThemeChanged?.Invoke(this, resolved);
        return resolved;
    }
}

internal sealed class SmokeClipboardService : IClipboardService
{
    public bool TrySetText(string text) => !string.IsNullOrEmpty(text);
}

internal sealed class SmokeLinkOpener : IModelLinkOpener
{
    public bool TryOpenLicenceUrl(string? url) => ShellModelLinkOpener.TryValidateHttpsUrl(url, out _);
}

internal sealed class SmokeHistoryExportDialog : IHistoryExportFileDialog
{
    public string? PromptSavePath(HistoryExportFilePrompt prompt) => null;
}

/// <summary>Deterministic <see cref="IShellController"/> allowing UI smoke tests to drive every SPEC §5.3 state.</summary>
internal sealed class SmokeShellController : IShellController
{
    private AppState _state;
    private AppSettings _settings;
    private long _settingsVersion = 1;
    private CaptionPresenter? _presenter;

    public SmokeShellController(AppSettings? initialSettings = null, AppState? initialState = null)
    {
        _settings = initialSettings ?? new AppSettings();
        _state = initialState ?? new AppState(1, AppStatus.Off, null, null, null, _settings.Captions.Mode, true, _settings.Overlay.Locked);
    }

    public event Action<AppState>? StateChanged;

    public event Action<SettingsSnapshot>? SettingsChanged;

    public event Action<CaptionPresenter?>? PresenterChanged;

    public AppState State => _state;

    public AppSettings CurrentSettings => Clone(_settings);

    public long SettingsVersion => _settingsVersion;

    public CaptionPresenter? Presenter => _presenter;

    public void SetState(AppState next)
    {
        _state = next;
        StateChanged?.Invoke(next);
    }

    public void SetPresenter(CaptionPresenter? presenter)
    {
        _presenter = presenter;
        PresenterChanged?.Invoke(presenter);
    }

    public void SetSettings(AppSettings settings)
    {
        _settings = Clone(settings);
        _settingsVersion++;
        SettingsChanged?.Invoke(new SettingsSnapshot(_settingsVersion, Clone(_settings)));
    }

    public Task<AppSettings> GetSettingsAsync() => Task.FromResult(Clone(_settings));

    public Task<SettingsSnapshot> GetSettingsSnapshotAsync() =>
        Task.FromResult(new SettingsSnapshot(_settingsVersion, Clone(_settings)));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task StartAsync() => Task.CompletedTask;

    public Task StopAsync() => Task.CompletedTask;

    public Task PauseAsync() => Task.CompletedTask;

    public Task ResumeAsync() => Task.CompletedTask;

    public Task TogglePauseAsync() => Task.CompletedTask;

    public Task SetModeAsync(CaptionMode mode) => UpdateSettingsAsync(s => s.Captions.Mode = mode);

    public Task SetLockedAsync(bool locked) => UpdateSettingsAsync(s => s.Overlay.Locked = locked);

    public Task SetOverlayVisibleAsync(bool visible)
    {
        SetState(_state with { Version = _state.Version + 1, OverlayVisible = visible });
        return Task.CompletedTask;
    }

    public Task UpdateSettingsAsync(Action<AppSettings> edit)
    {
        AppSettings copy = Clone(_settings);
        edit(copy);
        SetSettings(copy);
        return Task.CompletedTask;
    }

    public Task<bool> ExecuteFixAsync(AppFixAction fix) => Task.FromResult(true);

    private static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s)) ?? new AppSettings();
}

/// <summary>Controllable latency telemetry source for Overview screenshots.</summary>
internal sealed class SmokeLatencySource : ILatencyReadoutSource
{
    public LatencySnapshot Current { get; private set; } = new NullLatencyReadoutSource().Current;

    public event Action<LatencySnapshot>? Changed;

    public void Publish(LatencySnapshot snapshot)
    {
        Current = snapshot;
        Changed?.Invoke(snapshot);
    }
}

/// <summary>Controllable history repository supporting populated, empty, loading-hold, and error states.</summary>
internal sealed class SmokeHistoryRepository : IHistoryRepository
{
    private readonly List<HistorySession> _sessions = [];
    private readonly Dictionary<string, IReadOnlyList<HistoryEntry>> _entries = new(StringComparer.Ordinal);
    private ManualResetEventSlim? _blockListGate;

    public bool ThrowOnList { get; set; }

    public void SetBlockingGate(ManualResetEventSlim? gate) => _blockListGate = gate;

    public void SeedSyntheticSessions()
    {
        _sessions.Clear();
        _entries.Clear();

        var baseTime = new DateTimeOffset(2026, 12, 6, 9, 30, 0, TimeSpan.Zero);

        var session1 = new HistorySession(
            "20261206-093000-weather",
            baseTime,
            Title: "Bản tin thời tiết buổi sáng",
            SourceLanguage: "en",
            TargetLanguage: "vi");
        _sessions.Add(session1);
        _entries[session1.Id] =
        [
            new HistoryEntry(
                TimeSpan.FromSeconds(1.2),
                TimeSpan.FromSeconds(4.8),
                baseTime.AddSeconds(5),
                "Good evening everyone. Tomorrow morning brings clear skies across the northern valley.",
                "en",
                "Chào buổi tối mọi người. Sáng mai trời quang đãng khắp vùng thung lũng phía bắc.",
                "vi",
                "seg-1"),
            new HistoryEntry(
                TimeSpan.FromSeconds(5.1),
                TimeSpan.FromSeconds(9.6),
                baseTime.AddSeconds(10),
                "Followed by light afternoon rain near the coast and mild winds by sunset.",
                "en",
                "Sau đó có mưa nhẹ buổi chiều gần vùng biển và gió dịu mát khi hoàng hôn xuống.",
                "vi",
                "seg-2"),
            new HistoryEntry(
                TimeSpan.FromSeconds(10.5),
                TimeSpan.FromSeconds(15.2),
                baseTime.AddSeconds(16),
                "Before starting the soup, rinse the fresh carrots and slice the ginger into thin strips.",
                "en",
                "Trước khi nấu súp, rửa sạch cà rốt tươi và thái gừng thành từng sợi mỏng đều nhau.",
                "vi",
                "seg-3"),
        ];

        var session2 = new HistorySession(
            "20261205-194500-library",
            baseTime.AddHours(-14),
            Title: "Lịch đọc sách thư viện cộng đồng",
            SourceLanguage: "en",
            TargetLanguage: "vi");
        _sessions.Add(session2);
        _entries[session2.Id] =
        [
            new HistoryEntry(
                TimeSpan.FromSeconds(0.8),
                TimeSpan.FromSeconds(5.4),
                baseTime.AddHours(-14).AddSeconds(6),
                "The community reading room opens at nine every weekday and stays quiet until eight.",
                "en",
                "Phòng đọc cộng đồng mở cửa lúc chín giờ mỗi ngày trong tuần và giữ yên tĩnh đến tám giờ tối.",
                "vi",
                "seg-1"),
        ];
    }

    public void Clear()
    {
        _sessions.Clear();
        _entries.Clear();
    }

    public IReadOnlyList<HistorySession> ListSessions()
    {
        _blockListGate?.Wait(TimeSpan.FromSeconds(10));
        if (ThrowOnList)
        {
            throw new System.IO.IOException("Simulated history directory read failure for UI smoke screenshot.");
        }

        return [.. _sessions];
    }

    public HistorySession? GetSession(string sessionId) =>
        _sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));

    public IEnumerable<HistoryEntry> ReadEntries(string sessionId) =>
        _entries.TryGetValue(sessionId, out IReadOnlyList<HistoryEntry>? list) ? list : [];

    public bool DeleteSession(string sessionId, out IReadOnlyList<string> failedFileNames)
    {
        failedFileNames = [];
        return _sessions.RemoveAll(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal)) > 0;
    }

    public int DeleteAll(out IReadOnlyList<string> failedFileNames)
    {
        failedFileNames = [];
        int count = _sessions.Count;
        Clear();
        return count;
    }

    public void ExportSessionToFile(
        string sessionId,
        string filePath,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        HistoryExporter.ExportToFile(ReadEntries(sessionId), filePath, format, content, cancellationToken);
    }
}

/// <summary>Controllable model transfer service for Setup &amp; Model Manager screenshots (zero network).</summary>
internal sealed class SmokeModelTransferService : IModelTransferService
{
    private readonly HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase);

    public Func<ModelCatalogEntry, IProgress<ModelDownloadProgress>, CancellationToken, Task>? OnDownloadAsync { get; set; }

    public void MarkInstalled(params string[] ids)
    {
        foreach (string id in ids)
        {
            _installed.Add(id);
        }
    }

    public void ClearInstalled() => _installed.Clear();

    public ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry)
    {
        bool installed = _installed.Contains(entry.Id);
        return new ModelInstallInfo(
            entry.Id,
            installed ? ModelInstallState.Verified : ModelInstallState.NotInstalled,
            string.Empty,
            string.Empty,
            entry.TotalBytes,
            installed ? entry.TotalBytes : 0L,
            0L);
    }

    public Task<ModelInstallInfo> VerifyAsync(ModelCatalogEntry entry, CancellationToken cancellationToken) =>
        Task.FromResult(GetInstallInfo(entry));

    public Task DownloadAsync(ModelCatalogEntry entry, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
    {
        if (OnDownloadAsync is not null)
        {
            return OnDownloadAsync(entry, progress, cancellationToken);
        }

        _installed.Add(entry.Id);
        return Task.CompletedTask;
    }

    public bool Delete(ModelCatalogEntry entry) => _installed.Remove(entry.Id);
}
