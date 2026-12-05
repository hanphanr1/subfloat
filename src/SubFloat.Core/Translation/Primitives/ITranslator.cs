using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>Execution location of an <see cref="ITranslator"/>.</summary>
public enum TranslatorKind
{
    Local,
    Remote,
}

/// <summary>Outcome of a translation call.</summary>
public enum TranslationStatus
{
    /// <summary>A valid translation was produced.</summary>
    Success,

    /// <summary>Translation was skipped because source and target languages match.</summary>
    SkippedSameLanguage,

    /// <summary>The translator output failed sanitisation or validation checks.</summary>
    ValidationFailed,

    /// <summary>The translator could not fulfil the request (not loaded, unreachable, or error).</summary>
    Unavailable,

    /// <summary>
    /// The translation request was cancelled. Reserved for non-throwing state and diagnostic records
    /// (e.g. scheduler state or <see cref="FakeTranslatorCall"/>); <see cref="ITranslator.TranslateAsync"/>
    /// itself signals cancellation by throwing <see cref="OperationCanceledException"/>.
    /// </summary>
    Cancelled,
}

/// <summary>
/// Runtime capabilities reported by an <see cref="ITranslator"/> to guide scheduling and partial translation gating.
/// </summary>
public sealed record TranslatorCapabilities
{
    /// <summary>Maximum allowed concurrency value to prevent unbounded parallel translation requests.</summary>
    public const int MaxSupportedConcurrency = 64;

    public TranslatorCapabilities(
        TranslatorKind kind,
        bool canAffordPartials,
        int maxConcurrency,
        double? measuredTokensPerSecond = null)
    {
        if (maxConcurrency < 1 || maxConcurrency > MaxSupportedConcurrency)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrency),
                maxConcurrency,
                $"MaxConcurrency must be between 1 and {MaxSupportedConcurrency}.");
        }

        if (measuredTokensPerSecond is double tps && (double.IsNaN(tps) || double.IsInfinity(tps) || tps < 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(measuredTokensPerSecond),
                measuredTokensPerSecond,
                "MeasuredTokensPerSecond must be a finite non-negative number.");
        }

        Kind = kind;
        CanAffordPartials = canAffordPartials;
        MaxConcurrency = maxConcurrency;
        MeasuredTokensPerSecond = measuredTokensPerSecond;
    }

    public TranslatorKind Kind { get; }

    public bool CanAffordPartials { get; }

    public int MaxConcurrency { get; }

    public double? MeasuredTokensPerSecond { get; }
}

/// <summary>
/// Input to an <see cref="ITranslator"/>. <see cref="ToString"/> omits transcript and context text so logs never leak spoken content.
/// </summary>
public sealed record TranslationRequest
{
    public TranslationRequest(
        string sourceText,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextFinals = null,
        Glossary? glossary = null,
        bool isPartial = false)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        SourceText = sourceText;
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        ContextFinals = contextFinals ?? Array.Empty<string>();
        Glossary = glossary;
        IsPartial = isPartial;
    }

    public string SourceText { get; }

    public string SourceLanguage { get; }

    public string TargetLanguage { get; }

    public IReadOnlyList<string> ContextFinals { get; }

    public Glossary? Glossary { get; }

    public bool IsPartial { get; }

    public override string ToString() =>
        $"TranslationRequest({SourceLanguage}->{TargetLanguage}, SourceChars={SourceText.Length}, ContextCount={ContextFinals.Count}, IsPartial={IsPartial})";
}

/// <summary>
/// Result returned by an <see cref="ITranslator"/>. <see cref="ToString"/> omits translated text so logs never leak content.
/// </summary>
public sealed record TranslationResult
{
    public TranslationResult(
        TranslationStatus status,
        string? text = null,
        string? reason = null,
        IReadOnlyList<GlossaryMatch>? matchedGlossaryEntries = null,
        bool fromCache = false)
    {
        Status = status;
        Text = text;
        Reason = reason;
        MatchedGlossaryEntries = matchedGlossaryEntries ?? Array.Empty<GlossaryMatch>();
        FromCache = fromCache;
    }

    public TranslationStatus Status { get; }

    public string? Text { get; }

    public string? Reason { get; }

    public IReadOnlyList<GlossaryMatch> MatchedGlossaryEntries { get; }

    public bool FromCache { get; }

    [MemberNotNullWhen(true, nameof(Text))]
    public bool IsSuccess => Status == TranslationStatus.Success && !string.IsNullOrEmpty(Text);

    public static TranslationResult Succeeded(
        string text,
        IReadOnlyList<GlossaryMatch>? matchedGlossaryEntries = null,
        bool fromCache = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return new TranslationResult(
            TranslationStatus.Success,
            text: text,
            reason: null,
            matchedGlossaryEntries: matchedGlossaryEntries,
            fromCache: fromCache);
    }

    public static TranslationResult Skipped(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.SkippedSameLanguage, text: null, reason: reason);
    }

    public static TranslationResult FailedValidation(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.ValidationFailed, text: null, reason: reason);
    }

    public static TranslationResult Unavailable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.Unavailable, text: null, reason: reason);
    }

    public static TranslationResult Cancelled(string? reason = null) =>
        new(TranslationStatus.Cancelled, text: null, reason: string.IsNullOrWhiteSpace(reason) ? "Translation cancelled." : reason);

    public override string ToString() =>
        $"TranslationResult(Status={Status}, TextChars={Text?.Length ?? 0}, FromCache={FromCache}, Reason={Reason ?? "none"})";
}

/// <summary>
/// Asynchronous, cancellable translation contract implemented by local and remote translators.
/// </summary>
public interface ITranslator
{
    TranslatorCapabilities Capabilities { get; }

    /// <summary>
    /// Translates the request asynchronously. Implementations must signal cancellation by throwing
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled,
    /// rather than returning <see cref="TranslationStatus.Cancelled"/> (which is reserved for diagnostic/state records).
    /// </summary>
    ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default);
}
