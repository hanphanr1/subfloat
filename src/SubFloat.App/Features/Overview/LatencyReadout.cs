using System.Globalization;
using SubFloat.Core.Metrics;

namespace SubFloat.App.Features.Overview;

/// <summary>Event-driven source of rolling pipeline latency snapshots (zero polling timers).</summary>
public interface ILatencyReadoutSource
{
    LatencySnapshot Current { get; }

    event Action<LatencySnapshot>? Changed;
}

/// <summary>Default idle latency source when no live pipeline telemetry bridge is registered.</summary>
public sealed class NullLatencyReadoutSource : ILatencyReadoutSource
{
    private static readonly LatencySnapshot EmptySnapshot = new(
        WindowSize: 0,
        OnsetToFirstPartial: LatencyStageSnapshot.Empty,
        OnsetToFinal: LatencyStageSnapshot.Empty,
        FinalToTranslation: LatencyStageSnapshot.Empty,
        OnsetToTranslation: LatencyStageSnapshot.Empty,
        TrackedSegmentCount: 0,
        EvictedSegmentCount: 0,
        IgnoredEventCount: 0);

    public LatencySnapshot Current => EmptySnapshot;

    public event Action<LatencySnapshot>? Changed
    {
        add { }
        remove { }
    }
}

/// <summary>Culture-invariant, fixed-width-safe tabular formatters for Overview telemetry.</summary>
public static class LatencyReadoutFormatter
{
    public const string EmptyPlaceholder = "—";

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is null)
        {
            return EmptyPlaceholder;
        }

        double ms = Math.Max(0.0, duration.Value.TotalMilliseconds);
        if (ms < 1000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ms):0} ms");
        }

        double seconds = ms / 1000.0;
        return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.00} s");
    }

    public static string FormatBytes(long bytes)
    {
        double clamped = Math.Max(0, bytes);
        if (clamped >= 1_000_000_000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / 1_000_000_000.0:0.00} GB");
        }

        if (clamped >= 1_000_000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / 1_000_000.0:0.0} MB");
        }

        if (clamped >= 1_000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / 1_000.0:0} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{clamped:0} B");
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return string.Empty;
        }

        return FormatBytes((long)Math.Round(bytesPerSecond)) + "/s";
    }
}
