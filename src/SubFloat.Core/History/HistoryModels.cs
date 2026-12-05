using System.Diagnostics;
using System.Globalization;

namespace SubFloat.Core.History;

/// <summary>Supported transcript export file formats (SPEC AC12).</summary>
public enum HistoryExportFormat
{
    /// <summary>SubRip subtitle format (<c>HH:MM:SS,mmm</c>, 1-based numbering, UTF-8 without BOM, LF).</summary>
    Srt,

    /// <summary>WebVTT subtitle format (<c>WEBVTT</c> header, <c>HH:MM:SS.mmm</c>, escaped cue text, UTF-8 without BOM, LF).</summary>
    Vtt,

    /// <summary>Plain text transcript (<c>[HH:MM:SS]</c>, UTF-8 without BOM, LF).</summary>
    Txt,
}

/// <summary>Which transcript text tracks to include in an export.</summary>
public enum HistoryExportContent
{
    Source,
    Translation,
    Bilingual,
}

/// <summary>Metadata for a recorded caption history session.</summary>
/// <param name="Id">Sanitised filename-safe session identifier.</param>
/// <param name="StartedAt">UTC wall time when the session started.</param>
/// <param name="Title">Optional display label for the session (e.g. source or window title).</param>
/// <param name="SourceLanguage">Optional source language code.</param>
/// <param name="TargetLanguage">Optional target language code.</param>
public sealed record HistorySession(
    string Id,
    DateTimeOffset StartedAt,
    string? Title = null,
    string? SourceLanguage = null,
    string? TargetLanguage = null);

/// <summary>
/// A single persisted transcript entry inside a <see cref="HistorySession"/>.
/// <see cref="ToString"/> omits transcript text so entries cannot leak spoken content into logs or diagnostics.
/// </summary>
/// <param name="StartOffset">Cue start offset relative to the session start.</param>
/// <param name="EndOffset">Cue end offset relative to the session start.</param>
/// <param name="RecordedAt">UTC wall time when the entry was recorded.</param>
/// <param name="SourceText">Transcribed source text.</param>
/// <param name="SourceLanguage">Optional detected or configured source language code.</param>
/// <param name="TranslationText">Optional translated text.</param>
/// <param name="TargetLanguage">Optional target language code.</param>
/// <param name="SegmentId">
/// Optional caller-defined caption segment id (at most <see cref="HistoryStore.MaxSegmentIdLength"/> characters). A
/// later translation patch (<see cref="HistorySessionWriter.AppendTranslation"/>) with the same id is merged into this
/// entry when the session is read. Entries written before segment ids existed read back with <c>null</c>.
/// </param>
[DebuggerDisplay("HistoryEntry ({StartOffset}..{EndOffset}, SourceLength={SourceLength}, HasTranslation={HasTranslation})")]
public sealed record HistoryEntry(
    TimeSpan StartOffset,
    TimeSpan EndOffset,
    DateTimeOffset RecordedAt,
    string SourceText,
    string? SourceLanguage = null,
    string? TranslationText = null,
    string? TargetLanguage = null,
    string? SegmentId = null)
{
    private int SourceLength => SourceText?.Length ?? 0;

    private bool HasTranslation => !string.IsNullOrEmpty(TranslationText);

    /// <summary>Returns metadata only; never includes <see cref="SourceText"/> or <see cref="TranslationText"/>.</summary>
    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"HistoryEntry {{ StartOffset = {StartOffset:c}, EndOffset = {EndOffset:c}, RecordedAt = {RecordedAt:O}, SourceLanguage = {SourceLanguage ?? string.Empty}, TargetLanguage = {TargetLanguage ?? string.Empty}, SegmentId = {SegmentId ?? string.Empty}, SourceLength = {SourceLength}, HasTranslation = {HasTranslation} }}");
}

/// <summary>
/// Counters filled while a sequence returned by <see cref="HistoryStore.ReadEntries(string, HistoryReadStatistics)"/>
/// is enumerated; read them after enumeration completes. Contains no transcript text.
/// </summary>
public sealed class HistoryReadStatistics
{
    /// <summary>
    /// Translation patches that were not applied: no entry with that segment id is in the bounded read window (unknown
    /// id, patch written before its entry, or entry already returned) or the patch record is malformed.
    /// </summary>
    public int IgnoredTranslationPatches { get; internal set; }
}
