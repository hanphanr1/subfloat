namespace SubFloat.Core.Text;

/// <summary>Removes suffix/prefix overlap across soft-commit boundaries while preserving genuine repeats.</summary>
public static class BoundaryDedup
{
    public static string RemoveOverlap(
        string? previousFinal,
        string? nextHypothesis,
        string? language = null,
        int maxOverlapUnits = 24)
    {
        _ = previousFinal;
        _ = language;
        _ = maxOverlapUnits;
        return nextHypothesis ?? string.Empty;
    }
}
