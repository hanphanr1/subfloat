namespace SubFloat.Core.Tests.Metrics;

/// <summary>Deterministic fake <see cref="TimeProvider"/> supporting monotonic timestamp advances without reading the real clock.</summary>
internal sealed class ManualMetricsTimeProvider : TimeProvider
{
    private long _timestampTicks;
    private DateTimeOffset _utcNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _timestampTicks);

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta)
    {
        Interlocked.Add(ref _timestampTicks, delta.Ticks);
        _utcNow += delta;
    }

    public void AdvanceMilliseconds(double milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));
}
