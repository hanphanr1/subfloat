using System.Globalization;
using SubFloat.Engines.Compute;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// What the ASR actually runs on, for the startup log: the Whisper native runtime that loaded, decode threads, physical
/// and logical cores, CPU SIMD features, whether the model is English-only and how long the warmup decode took.
/// Carries no paths, audio or transcript text.
/// </summary>
public sealed record WhisperRuntimeDiagnostics(
    string NativeRuntime,
    int DecodeThreads,
    int PhysicalCores,
    int LogicalCores,
    string SimdFeatures,
    bool EnglishOnlyModel,
    TimeSpan? Warmup)
{
    /// <summary>Reads the process-wide runtime state for a transcriber configured with <paramref name="decodeThreads"/>.</summary>
    public static WhisperRuntimeDiagnostics Capture(int decodeThreads, bool englishOnlyModel, TimeSpan? warmup)
        => new(
            WhisperRuntimeConfigurator.LoadedLibrary?.ToString() ?? "none",
            decodeThreads,
            CpuTopology.PhysicalCoreCount,
            CpuTopology.LogicalProcessorCount,
            CpuTopology.DescribeSimdFeatures(),
            englishOnlyModel,
            warmup);

    /// <summary>One log-friendly line, for example <c>runtime=Cpu threads=4 cores=4/8 simd=AVX2,AVX,FMA,SSE4.2 model=multilingual warmup=180ms</c>.</summary>
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"runtime={NativeRuntime} threads={DecodeThreads} cores={PhysicalCores}/{LogicalCores} simd={SimdFeatures} " +
            $"model={(EnglishOnlyModel ? "english-only" : "multilingual")} " +
            $"warmup={(Warmup is { } w ? ((long)w.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + "ms" : "skipped")}");
}
