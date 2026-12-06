using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.Core.Settings;

namespace SubFloat.App.Tests.TranslationPreferences;

/// <summary>Returns a scripted outcome, or waits for cancellation when <see cref="Hang"/> is set.</summary>
internal sealed class ScriptedConnectionTester : ITranslationConnectionTester
{
    private TaskCompletionSource<ConnectionTestRequest> _started = NewStarted();

    public ConnectionTestState Outcome { get; set; } = ConnectionTestState.Ok;

    public bool Hang { get; set; }

    public Exception? Throw { get; set; }

    public ConcurrentQueue<ConnectionTestRequest> Requests { get; } = new();

    public CancellationToken LastToken { get; private set; }

    public Task<ConnectionTestRequest> Started => _started.Task;

    public void ResetStarted() => _started = NewStarted();

    public async Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        LastToken = cancellationToken;
        _started.TrySetResult(request);
        if (Throw is not null)
        {
            throw Throw;
        }

        if (Hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return Outcome;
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
