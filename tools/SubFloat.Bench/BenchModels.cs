using System.Buffers;

namespace SubFloat.Bench;

internal sealed record PercentileStats(
    int SampleCount,
    double? P50,
    double? P95,
    double? Min,
    double? Max)
{
    public static PercentileStats Empty => new(0, null, null, null, null);
}

internal sealed record BenchEnvironment(
    string TimestampUtc,
    string CpuModel,
    int LogicalCores,
    int? PhysicalCores,
    string OsDescription,
    string Architecture,
    string Runtime);

internal sealed record BenchConfiguration(
    string AsrModelId,
    string TranslatorId,
    int AsrThreads,
    int? TranslatorThreads,
    double PlaybackSpeed,
    bool AutoScaleAudioContext,
    int MinAudioContextSize,
    int VadEndSilenceMs,
    string TargetLanguage);

internal sealed record BenchMemoryReport(
    double BaselineRssMb,
    double AsrLoadedRssMb,
    double? TranslatorLoadedRssMb,
    double ActivePeakRssMb,
    double ActiveEndRssMb,
    double PostUnloadRssMb,
    double BaselineManagedHeapMb,
    double ActiveManagedHeapMb,
    double PostUnloadManagedHeapMb);

internal sealed record BenchSummary(
    int FixtureCount,
    double TotalAudioSeconds,
    double TotalWallSeconds,
    double TotalDecodeSeconds,
    double StreamingRtf,
    int TotalDecodeCalls,
    int TotalFinalSegments,
    int TotalTranslatedSegments,
    long TotalDroppedAudioFrames,
    long TotalDroppedFinalSegments,
    long TotalDroppedNotices,
    int TotalSlowStateCount,
    int TotalErrorCount,
    int TotalDrainTimeouts,
    PercentileStats FirstPartialAfterScriptOnsetMs,
    PercentileStats VadOnsetToFirstPartialMs,
    PercentileStats EndOfSpeechToFinalMs,
    PercentileStats VadOnsetToFinalMs,
    PercentileStats FinalToTranslationMs,
    PercentileStats VadOnsetToTranslationMs,
    PercentileStats TranslationCallMs,
    PercentileStats PerDecodeRtf);

internal sealed record FixtureBenchResult(
    string Id,
    string Language,
    double AudioSeconds,
    double WallSeconds,
    int? ExpectedSegments,
    int FinalSegments,
    int TranslatedSegments,
    int? SpeechOnsetMs,
    double? FirstPartialAfterScriptOnsetMs,
    PercentileStats VadOnsetToFirstPartialMs,
    PercentileStats EndOfSpeechToFinalMs,
    PercentileStats VadOnsetToFinalMs,
    PercentileStats FinalToTranslationMs,
    PercentileStats TranslationCallMs,
    int DecodeCalls,
    double TotalDecodeSeconds,
    double StreamingRtf,
    PercentileStats PerDecodeRtf,
    long DroppedAudioFrames,
    long DroppedFinalSegments,
    long DroppedNotices,
    int SlowStateCount,
    int ErrorCount,
    bool DrainTimedOut,
    double PeakRssMb);

internal sealed record BenchReport(
    int SchemaVersion,
    BenchEnvironment Environment,
    BenchConfiguration Configuration,
    BenchSummary Summary,
    BenchMemoryReport MemoryMb,
    IReadOnlyList<FixtureBenchResult> Fixtures);

internal static class PercentileMath
{
    public static PercentileStats Compute(ReadOnlySpan<double> samples, int decimals = 1)
    {
        if (samples.IsEmpty)
        {
            return PercentileStats.Empty;
        }

        double[] rented = ArrayPool<double>.Shared.Rent(samples.Length);
        try
        {
            Span<double> sorted = rented.AsSpan(0, samples.Length);
            samples.CopyTo(sorted);
            sorted.Sort();

            return new PercentileStats(
                SampleCount: samples.Length,
                P50: Round(Quantile(sorted, 0.50), decimals),
                P95: Round(Quantile(sorted, 0.95), decimals),
                Min: Round(sorted[0], decimals),
                Max: Round(sorted[^1], decimals));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    public static PercentileStats Compute(IReadOnlyList<double> samples, int decimals = 1)
    {
        if (samples.Count == 0)
        {
            return PercentileStats.Empty;
        }

        double[] rented = ArrayPool<double>.Shared.Rent(samples.Count);
        try
        {
            Span<double> sorted = rented.AsSpan(0, samples.Count);
            for (int i = 0; i < samples.Count; i++)
            {
                sorted[i] = samples[i];
            }

            sorted.Sort();

            return new PercentileStats(
                SampleCount: samples.Count,
                P50: Round(Quantile(sorted, 0.50), decimals),
                P95: Round(Quantile(sorted, 0.95), decimals),
                Min: Round(sorted[0], decimals),
                Max: Round(sorted[^1], decimals));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    private static double Quantile(ReadOnlySpan<double> sorted, double p)
    {
        int lastIndex = sorted.Length - 1;
        if (lastIndex == 0)
        {
            return sorted[0];
        }

        double position = p * lastIndex;
        int lower = (int)position;
        int upper = lower < lastIndex ? lower + 1 : lastIndex;
        double fraction = position - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * fraction);
    }

    private static double Round(double value, int decimals) =>
        Math.Round(value, decimals, MidpointRounding.AwayFromZero);
}
