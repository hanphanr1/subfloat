namespace SubFloat.App.Infrastructure.SingleInstance;

/// <summary>
/// Single-instance guard (SPEC §4.8): the first process for a data folder is primary; a later one signals it (so it can
/// bring its main window forward) and exits. No sockets or pipes are opened.
/// </summary>
public interface IInstanceGate : IDisposable
{
    bool IsPrimary { get; }

    /// <summary>
    /// Raised in the primary on a thread-pool thread each time another instance calls <see cref="SignalPrimary"/>.
    /// Subscribers marshal to the UI thread themselves.
    /// </summary>
    event EventHandler? ActivationRequested;

    /// <summary>From a non-primary instance: wakes the primary.</summary>
    /// <returns><c>false</c> when called on the primary, or when the signal could not be delivered.</returns>
    bool SignalPrimary();
}
