namespace SubFloat.App.Infrastructure.Logging;

/// <summary>Destination for finished, already redacted log lines. Implementations must be thread-safe.</summary>
public interface ILogSink : IDisposable
{
    void Write(string line);
}
