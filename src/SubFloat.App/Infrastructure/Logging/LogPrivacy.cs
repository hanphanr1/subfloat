namespace SubFloat.App.Infrastructure.Logging;

/// <summary>
/// Transcript policy for logs (SPEC §4.8): transcript text is omitted unless the user turned on "include transcripts in
/// logs" for a bug report. Secrets are masked either way.
/// </summary>
/// <remarks>
/// A log field is transcript-tagged when its name starts with <c>Transcript</c> (any case, e.g. <c>{TranscriptText}</c>)
/// or when its value is a <see cref="TranscriptText"/>.
/// </remarks>
public sealed class LogPrivacy
{
    public const string TranscriptOmitted = "[transcript omitted]";

    private volatile bool _includeTranscripts;

    /// <summary>Mirrors <c>Privacy.LogTranscripts</c> from settings; off by default. Safe to change at any time.</summary>
    public bool IncludeTranscripts
    {
        get => _includeTranscripts;
        set => _includeTranscripts = value;
    }

    public static bool IsTranscriptFieldName(string? name) =>
        name is not null && name.TrimStart('@', '$').StartsWith("transcript", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Wraps caption or translation text passed to a logger so it is omitted from logs and crash reports by default.
/// <see cref="ToString"/> never returns the text.
/// </summary>
public readonly struct TranscriptText(string value)
{
    public string Value { get; } = value ?? string.Empty;

    public override string ToString() => LogPrivacy.TranscriptOmitted;
}
