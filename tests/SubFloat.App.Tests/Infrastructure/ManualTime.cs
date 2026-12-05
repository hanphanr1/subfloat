namespace SubFloat.App.Tests.Infrastructure;

/// <summary>A clock the test moves by hand. Timers are not supported.</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
