using System.Runtime.Versioning;

namespace SubFloat.App.Infrastructure.SingleInstance;

/// <summary>
/// Windows single-instance gate: a named mutex in the session namespace (<c>Local\</c>) decides who is primary, and a
/// named auto-reset event carries "activate" from a later instance. The primary waits on the event through
/// <see cref="ThreadPool.RegisterWaitForSingleObject(WaitHandle, WaitOrTimerCallback, object?, int, bool)"/>: no
/// thread, timer or polling while idle.
/// </summary>
/// <remarks>
/// Mutex ownership belongs to the creating thread, so create and dispose the gate on the same thread (the app's main
/// thread). A mutex left behind by a crashed primary is abandoned and is taken over by the next launch.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class NamedInstanceGate : IInstanceGate
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle? _registration;
    private readonly Lock _gate = new();
    private bool _ownsMutex;
    private bool _disposed;

    public NamedInstanceGate(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        _mutex = new Mutex(initiallyOwned: true, $@"Local\{key}.instance", out bool createdNew);
        try
        {
            _ownsMutex = createdNew || TryTake(_mutex);
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{key}.activate");
            try
            {
                if (_ownsMutex)
                {
                    _registration = ThreadPool.RegisterWaitForSingleObject(
                        _activate, static (state, _) => ((NamedInstanceGate)state!).OnActivate(), this, Timeout.Infinite, executeOnlyOnce: false);
                }
            }
            catch
            {
                _activate.Dispose();
                throw;
            }
        }
        catch
        {
            ReleaseMutex();
            _mutex.Dispose();
            throw;
        }
    }

    public event EventHandler? ActivationRequested;

    public bool IsPrimary => _ownsMutex;

    public bool SignalPrimary()
    {
        lock (_gate)
        {
            if (_disposed || _ownsMutex)
            {
                return false;
            }
        }

        try
        {
            return _activate.Set();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // Unregister without waiting for a running callback: Dispose may be called from inside one.
        _registration?.Unregister(null);
        ReleaseMutex();
        _activate.Dispose();
        _mutex.Dispose();
    }

    private static bool TryTake(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // The previous primary died without releasing; we own it now.
            return true;
        }
    }

    private void ReleaseMutex()
    {
        if (!_ownsMutex)
        {
            return;
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released from another thread: closing the handle below abandons it, and the next launch takes it over.
        }

        _ownsMutex = false;
    }

    private void OnActivate()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            ActivationRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // A failing subscriber must not take the process down from a thread-pool thread; the next signal retries.
        }
    }
}
