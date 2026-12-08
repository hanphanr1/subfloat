using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SubFloat.Core.Text;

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
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxConcurrency, MaxSupportedConcurrency);
        if (measuredTokensPerSecond is double tps && (double.IsNaN(tps) || double.IsInfinity(tps) || tps < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(measuredTokensPerSecond), measuredTokensPerSecond, "Must be finite and non-negative.");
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

/// <summary>A previously completed source caption and its translation.</summary>
public readonly record struct TranslationContextPair(string Source, string Target);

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
        bool isPartial = false,
        IReadOnlyList<TranslationContextPair>? contextPairs = null,
        bool isRefinement = false)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        SourceText = sourceText;
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        ContextFinals = contextFinals ?? Array.Empty<string>();
        ContextPairs = contextPairs ?? Array.Empty<TranslationContextPair>();
        Glossary = glossary;
        IsPartial = isPartial;
        IsRefinement = isRefinement;
    }

    public string SourceText { get; }
    public string SourceLanguage { get; }
    public string TargetLanguage { get; }
    public IReadOnlyList<string> ContextFinals { get; }
    public IReadOnlyList<TranslationContextPair> ContextPairs { get; }
    public Glossary? Glossary { get; }
    public bool IsPartial { get; }
    public bool IsRefinement { get; }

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
        return new TranslationResult(TranslationStatus.Success, text, null, matchedGlossaryEntries, fromCache);
    }

    public static TranslationResult Skipped(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.SkippedSameLanguage, null, reason);
    }

    public static TranslationResult FailedValidation(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.ValidationFailed, null, reason);
    }

    public static TranslationResult Unavailable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new TranslationResult(TranslationStatus.Unavailable, null, reason);
    }

    public static TranslationResult Cancelled(string? reason = null) =>
        new(TranslationStatus.Cancelled, null, string.IsNullOrWhiteSpace(reason) ? "Translation cancelled." : reason);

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

/// <summary>
/// Shared NFC + inline whitespace collapse + invisible-character stripping helpers for translation primitives.
/// </summary>
internal static class TranslationText
{
    internal static string NormalizeInline(ReadOnlySpan<char> raw, bool escapeMarkup = false) =>
        raw.IsEmpty ? string.Empty : NormalizeInline(raw.ToString(), escapeMarkup);

    internal static string NormalizeInline(string? raw, bool escapeMarkup = false)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string nfc = TextUnits.NormalizeNfc(raw);
        if (nfc.Length == 0 || IsCleanInlineAscii(nfc, escapeMarkup))
        {
            return nfc;
        }

        var sb = new StringBuilder(nfc.Length);
        bool pendingSpace = false;
        bool hasContent = false;

        foreach (Rune rune in nfc.EnumerateRunes())
        {
            int v = rune.Value;
            if (v is '\r' or '\n' or '\t' or 0x0085 or 0x2028 or 0x2029 || Rune.IsWhiteSpace(rune))
            {
                pendingSpace |= hasContent;
                continue;
            }

            if (IsStrippedInvisible(rune))
            {
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            if (escapeMarkup && v is '&' or '<' or '>')
            {
                sb.Append(v == '&' ? "&amp;" : v == '<' ? "&lt;" : "&gt;");
            }
            else
            {
                AppendRune(sb, rune);
            }

            hasContent = true;
        }

        return sb.ToString();
    }

    internal static void AppendRune(StringBuilder sb, Rune rune)
    {
        if (rune.IsBmp)
        {
            sb.Append((char)rune.Value);
            return;
        }

        Span<char> pair = stackalloc char[2];
        rune.EncodeToUtf16(pair);
        sb.Append(pair);
    }

    private static bool IsStrippedInvisible(Rune rune) =>
        rune.Value is not (0x200C or 0x200D) // Preserve ZWNJ/ZWJ for Arabic/Indic shaping and emoji sequences.
        && ((rune.Value is >= 0xE0000 and <= 0xE007F)
            || Rune.IsControl(rune)
            || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format);

    private static bool IsCleanInlineAscii(string text, bool escapeMarkup)
    {
        bool prevWasSpace = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ')
            {
                if (prevWasSpace)
                {
                    return false;
                }

                prevWasSpace = true;
            }
            else if (c < 0x20 || c >= 0x7F || (escapeMarkup && c is '&' or '<' or '>'))
            {
                return false;
            }
            else
            {
                prevWasSpace = false;
            }
        }

        return !prevWasSpace;
    }
}
