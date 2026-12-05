using SubFloat.App.Infrastructure.Logging;

namespace SubFloat.App.Tests.Infrastructure;

/// <summary>Collects log lines in memory.</summary>
public sealed class ListLogSink : ILogSink
{
    private readonly Lock _gate = new();
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
            {
                return [.. _lines];
            }
        }
    }

    public void Write(string line)
    {
        lock (_gate)
        {
            _lines.Add(line);
        }
    }

    public void Dispose()
    {
    }
}
