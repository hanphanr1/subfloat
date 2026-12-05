namespace SubFloat.Core.Translation.Primitives;

/// <summary>Reason why <see cref="OutputSanitizer"/> rejected a raw translator output.</summary>
public enum SanitizeFailureReason
{
    None,
    EmptySource,
    EmptyOutput,
    SourceEcho,
    LengthRatioTooLow,
    LengthRatioTooHigh,
}

/// <summary>Bounds for <see cref="OutputSanitizer"/>.</summary>
public sealed record OutputSanitizerOptions
{
    public const double DefaultMinLengthRatio = 0.2;
    public const double DefaultMaxLengthRatio = 4.0;
    public const int DefaultMaxOutputChars = 4_096;

    public OutputSanitizerOptions(
        double minLengthRatio = DefaultMinLengthRatio,
        double maxLengthRatio = DefaultMaxLengthRatio,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        if (double.IsNaN(minLengthRatio) || double.IsInfinity(minLengthRatio) || minLengthRatio <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minLengthRatio), minLengthRatio, "Must be finite and greater than 0.");
        }

        if (double.IsNaN(maxLengthRatio) || double.IsInfinity(maxLengthRatio) || maxLengthRatio < minLengthRatio)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLengthRatio), maxLengthRatio, "Must be finite and >= MinLengthRatio.");
        }

        if (maxOutputChars < 16 || maxOutputChars > 65_536)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputChars), maxOutputChars, "Must be between 16 and 65536.");
        }

        MinLengthRatio = minLengthRatio;
        MaxLengthRatio = maxLengthRatio;
        MaxOutputChars = maxOutputChars;
    }

    public double MinLengthRatio { get; }

    public double MaxLengthRatio { get; }

    public int MaxOutputChars { get; }
}

/// <summary>
/// Validation outcome produced by <see cref="OutputSanitizer"/>.
/// <see cref="ToString"/> omits translated text so logs never leak content.
/// </summary>
public readonly record struct SanitizeResult(
    bool IsValid,
    string? Text,
    SanitizeFailureReason FailureReason,
    double LengthRatio)
{
    public TranslationResult ToTranslationResult() => throw new NotImplementedException();

    public override string ToString() =>
        $"SanitizeResult(IsValid={IsValid}, FailureReason={FailureReason}, LengthRatio={LengthRatio:F2}, TextChars={Text?.Length ?? 0})";
}

/// <summary>
/// Strips reasoning blocks, labels, outer quotes, and extra lines from raw translator output,
/// and validates single-line output against source-echo and cell-width ratio bounds (0.2–4×).
/// </summary>
public sealed class OutputSanitizer
{
    public static OutputSanitizer Default { get; } = new();

    public OutputSanitizer(OutputSanitizerOptions? options = null)
    {
        Options = options ?? new OutputSanitizerOptions();
    }

    public OutputSanitizerOptions Options { get; }

    public SanitizeResult Sanitize(
        string? rawOutput,
        string sourceText,
        string sourceLanguage,
        string targetLanguage) => throw new NotImplementedException();
}
