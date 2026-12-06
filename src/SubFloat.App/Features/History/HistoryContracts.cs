using System.IO;
using SubFloat.Core.History;

namespace SubFloat.App.Features.History;

/// <summary>Which destructive history confirmation is currently active.</summary>
public enum HistoryConfirmationKind
{
    None,
    DeleteSession,
    DeleteAll,
}

/// <summary>Inputs to the OS save-file dialog when exporting a recorded history session.</summary>
public sealed record HistoryExportFilePrompt(
    string SuggestedFileName,
    HistoryExportFormat Format,
    string FilterLabel);

/// <summary>
/// Platform seam for prompting the user for an export destination path.
/// Returns <see langword="null"/> when the user cancels; never writes files itself.
/// </summary>
public interface IHistoryExportFileDialog
{
    string? PromptSavePath(HistoryExportFilePrompt prompt);
}

/// <summary>
/// Thin repository seam over Core's <see cref="HistoryStore"/> and <see cref="HistoryExporter"/>
/// so history browsing, streaming search, deletion, and export stay testable without duplicating Core logic.
/// </summary>
public interface IHistoryRepository
{
    IReadOnlyList<HistorySession> ListSessions();

    HistorySession? GetSession(string sessionId);

    IEnumerable<HistoryEntry> ReadEntries(string sessionId);

    bool DeleteSession(string sessionId, out IReadOnlyList<string> failedFileNames);

    int DeleteAll(out IReadOnlyList<string> failedFileNames);

    void ExportSessionToFile(
        string sessionId,
        string filePath,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default);
}

/// <summary>Default repository delegating directly to Core <see cref="HistoryStore"/> and <see cref="HistoryExporter"/>.</summary>
public sealed class HistoryStoreRepository(HistoryStore store) : IHistoryRepository
{
    private readonly HistoryStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public IReadOnlyList<HistorySession> ListSessions() => _store.ListSessions();

    public HistorySession? GetSession(string sessionId) => _store.GetSession(sessionId);

    public IEnumerable<HistoryEntry> ReadEntries(string sessionId) => _store.ReadEntries(sessionId);

    public bool DeleteSession(string sessionId, out IReadOnlyList<string> failedFileNames) =>
        _store.DeleteSession(sessionId, out failedFileNames);

    public int DeleteAll(out IReadOnlyList<string> failedFileNames) =>
        _store.DeleteAll(out failedFileNames);

    public void ExportSessionToFile(
        string sessionId,
        string filePath,
        HistoryExportFormat format,
        HistoryExportContent content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (_store.GetSession(sessionId) is null)
        {
            throw new FileNotFoundException("History session does not exist.");
        }

        // Streams directly from disk through Core's O(1)-memory exporter (SPEC §4.9, AC12).
        HistoryExporter.ExportToFile(_store.ReadEntries(sessionId), filePath, format, content, cancellationToken);
    }
}
