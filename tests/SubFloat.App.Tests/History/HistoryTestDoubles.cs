using SubFloat.App.Features.History;
using SubFloat.App.Features.Shell;
using SubFloat.Core.History;

namespace SubFloat.App.Tests.History;

internal sealed class ScriptedExportFileDialog : IHistoryExportFileDialog
{
    private readonly Queue<string?> _responses = new();

    public List<HistoryExportFilePrompt> Prompts { get; } = [];

    public void EnqueueResponse(string? path) => _responses.Enqueue(path);

    public string? PromptSavePath(HistoryExportFilePrompt prompt)
    {
        Prompts.Add(prompt);
        return _responses.Count > 0 ? _responses.Dequeue() : null;
    }
}

internal sealed class RecordingHistoryNavigator(bool canNavigateOverview = true) : IShellNavigator
{
    public List<string> NavigatedPages { get; } = [];

    public bool CanNavigate(string pageId) =>
        canNavigateOverview && string.Equals(pageId, "overview", StringComparison.OrdinalIgnoreCase);

    public bool CanNavigateForFix(Features.Controller.AppFixAction fix) => false;

    public bool Navigate(string pageId)
    {
        if (!CanNavigate(pageId))
        {
            return false;
        }

        NavigatedPages.Add(pageId);
        return true;
    }

    public bool TryNavigateForFix(Features.Controller.AppFixAction fix) => false;
}

internal sealed class RecordingHistoryMainWindowService : IMainWindowService
{
    public List<string?> Shown { get; } = [];

    public bool IsOpen { get; private set; }

    public string? ActivePageId { get; private set; }

    public bool CanNavigate(string pageId) => true;

    public bool CanNavigateForFix(Features.Controller.AppFixAction fix) => false;

    public bool Navigate(string pageId)
    {
        ActivePageId = pageId;
        return true;
    }

    public bool TryNavigateForFix(Features.Controller.AppFixAction fix) => false;

    public void Show(string? pageId = null)
    {
        IsOpen = true;
        ActivePageId = pageId;
        Shown.Add(pageId);
    }

    public void Hide() => IsOpen = false;
}

/// <summary>
/// Wraps a real <see cref="HistoryStoreRepository"/> to record calls and inject deterministic faults or delays
/// without duplicating storage or export logic.
/// </summary>
internal sealed class SpyHistoryRepository(IHistoryRepository inner) : IHistoryRepository
{
    public int ListSessionsCalls { get; private set; }

    public List<string> ReadSessionIds { get; } = [];

    public List<(string SessionId, string FilePath, HistoryExportFormat Format, HistoryExportContent Content)> ExportCalls { get; } = [];

    public List<string> DeletedSessionIds { get; } = [];

    public int DeleteAllCalls { get; private set; }

    public Exception? ListSessionsException { get; set; }

    public Exception? ReadEntriesException { get; set; }

    public Exception? ExportException { get; set; }

    public Func<string, (bool Deleted, IReadOnlyList<string> Failed)>? DeleteSessionOverride { get; set; }

    public Func<(int Deleted, IReadOnlyList<string> Failed)>? DeleteAllOverride { get; set; }

    public TaskCompletionSource<bool>? ListGate { get; set; }

    public TaskCompletionSource<bool>? ReadGate { get; set; }

    public TaskCompletionSource<bool>? ExportGate { get; set; }

    public TaskCompletionSource<bool>? ExportStarted { get; set; }

    public IReadOnlyList<HistorySession> ListSessions()
    {
        ListSessionsCalls++;
        if (ListGate is { } gate)
        {
            gate.Task.GetAwaiter().GetResult();
        }

        if (ListSessionsException is not null)
        {
            throw ListSessionsException;
        }

        return inner.ListSessions();
    }

    public HistorySession? GetSession(string sessionId) => inner.GetSession(sessionId);

    public IEnumerable<HistoryEntry> ReadEntries(string sessionId)
    {
        ReadSessionIds.Add(sessionId);
        if (ReadGate is { } gate)
        {
            gate.Task.GetAwaiter().GetResult();
        }

        if (ReadEntriesException is not null)
        {
            throw ReadEntriesException;
        }

        return inner.ReadEntries(sessionId);
    }

    public bool DeleteSession(string sessionId, out IReadOnlyList<string> failedFileNames)
    {
        DeletedSessionIds.Add(sessionId);
        if (DeleteSessionOverride is not null)
        {
            (bool deleted, IReadOnlyList<string> failed) = DeleteSessionOverride(sessionId);
            failedFileNames = failed;
            return deleted;
        }

        return inner.DeleteSession(sessionId, out failedFileNames);
    }

    public int DeleteAll(out IReadOnlyList<string> failedFileNames)
    {
        DeleteAllCalls++;
        if (DeleteAllOverride is not null)
        {
            (int deleted, IReadOnlyList<string> failed) = DeleteAllOverride();
            failedFileNames = failed;
            return deleted;
        }

        return inner.DeleteAll(out failedFileNames);
    }

    public void ExportSessionToFile(
        string sessionId,
        string filePath,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        ExportCalls.Add((sessionId, filePath, format, content));
        ExportStarted?.TrySetResult(true);
        if (ExportGate is { } gate)
        {
            gate.Task.Wait(cancellationToken);
        }

        if (ExportException is not null)
        {
            throw ExportException;
        }

        inner.ExportSessionToFile(sessionId, filePath, format, content, cancellationToken);
    }
}
