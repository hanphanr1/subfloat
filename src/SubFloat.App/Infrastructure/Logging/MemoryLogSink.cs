namespace SubFloat.App.Infrastructure.Logging;

/// <summary>Keeps the last <see cref="Capacity"/> lines in memory (self-test and diagnostics).</summary>
public sealed class MemoryLogSink(int capacity = 64) : ILogSink
{
    private readonly Queue<string> _lines = new();
    private readonly Lock _gate = new();

    public int Capacity { get; } = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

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
            if (_lines.Count == Capacity)
            {
                _lines.Dequeue();
            }

            _lines.Enqueue(line);
        }
    }

    public void Dispose()
    {
    }
}
