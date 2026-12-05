using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Core.History;

/// <summary>
/// Compact single-line JSON Lines serialisation for <see cref="HistorySession"/> headers and
/// <see cref="HistoryEntry"/> records. Source-generated for trimming compatibility; parse errors are caught and
/// never leak transcript content.
/// </summary>
internal static class HistoryJson
{
    public const int CurrentFormatVersion = 1;
    private const string SessionRecordType = "session";
    private const string EntryRecordType = "entry";
    private const string TranslationRecordType = "translation";

    // Local transcript data is never embedded directly in HTML, so relaxed escaping keeps Vietnamese/CJK readable.
    private static readonly JsonSerializerOptions SerializerOptions = new(HistoryJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HistoryJsonContext Context = new(SerializerOptions);

    /// <summary>Generous allowance for one record's property names, quotes, offsets, and timestamps.</summary>
    public const int RecordOverheadBytes = 256;

    // Characters the JSON writer always escapes, to at most 6 bytes each (\uXXXX).
    private static readonly SearchValues<char> AlwaysEscapedChars = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\b\t\n\u000B\f\r\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F\"\\");

    public static JsonWriterOptions WriterOptions { get; } = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Allocation-free estimate of the UTF-8 bytes <paramref name="value"/> takes inside a JSON string: its UTF-8 length
    /// plus 5 extra bytes for each control character, quote, or backslash (escaped as up to 6 bytes). Used to reject
    /// oversized records before serialisation; the post-serialisation size check stays authoritative.
    /// </summary>
    public static long EstimateStringBytes(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        long bytes = Encoding.UTF8.GetByteCount(value);
        ReadOnlySpan<char> remaining = value;
        int index;
        while ((index = remaining.IndexOfAny(AlwaysEscapedChars)) >= 0)
        {
            bytes += 5;
            remaining = remaining[(index + 1)..];
        }

        return bytes;
    }

    public static void WriteSessionHeader(Utf8JsonWriter writer, HistorySession session)
    {
        var dto = new SessionHeaderDto
        {
            Type = SessionRecordType,
            V = CurrentFormatVersion,
            Id = session.Id,
            StartedAt = session.StartedAt,
            Title = session.Title,
            SourceLanguage = session.SourceLanguage,
            TargetLanguage = session.TargetLanguage,
        };
        JsonSerializer.Serialize(writer, dto, Context.SessionHeaderDto);
    }

    public static void WriteEntry(Utf8JsonWriter writer, HistoryEntry entry)
    {
        var dto = new EntryDto
        {
            Type = EntryRecordType,
            StartOffset = entry.StartOffset,
            EndOffset = entry.EndOffset,
            RecordedAt = entry.RecordedAt,
            SourceText = entry.SourceText,
            SourceLanguage = entry.SourceLanguage,
            TranslationText = entry.TranslationText,
            TargetLanguage = entry.TargetLanguage,
            SegmentId = entry.SegmentId,
        };
        JsonSerializer.Serialize(writer, dto, Context.EntryDto);
    }

    public static void WriteTranslationPatch(Utf8JsonWriter writer, HistoryTranslationPatch patch)
    {
        var dto = new TranslationPatchDto
        {
            Type = TranslationRecordType,
            SegmentId = patch.SegmentId,
            RecordedAt = patch.RecordedAt,
            TranslationText = patch.TranslationText,
            TargetLanguage = patch.TargetLanguage,
        };
        JsonSerializer.Serialize(writer, dto, Context.TranslationPatchDto);
    }

    public static bool TryReadSessionHeader(ReadOnlySpan<byte> utf8Line, string canonicalSessionId, out HistorySession? session)
    {
        session = null;
        try
        {
            SessionHeaderDto? dto = JsonSerializer.Deserialize(utf8Line, Context.SessionHeaderDto);
            if (dto is null || !string.Equals(dto.Type, SessionRecordType, StringComparison.Ordinal) || dto.StartedAt == default)
            {
                return false;
            }

            // Always bind the session Id from the validated filename stem, never from untrusted file contents.
            session = new HistorySession(
                Id: canonicalSessionId,
                StartedAt: dto.StartedAt,
                Title: dto.Title,
                SourceLanguage: dto.SourceLanguage,
                TargetLanguage: dto.TargetLanguage);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or NotSupportedException or DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses one record line. Returns <see cref="HistoryRecordKind.Entry"/> with <paramref name="entry"/>,
    /// <see cref="HistoryRecordKind.TranslationPatch"/> with <paramref name="patch"/> (whose fields may be missing when
    /// malformed), or <see cref="HistoryRecordKind.Other"/> for headers, unknown record types, and unparsable lines.
    /// </summary>
    public static HistoryRecordKind TryReadRecord(ReadOnlySpan<byte> utf8Line, out HistoryEntry? entry, out HistoryTranslationPatch patch)
    {
        entry = null;
        patch = default;
        try
        {
            EntryDto? dto = JsonSerializer.Deserialize(utf8Line, Context.EntryDto);
            if (dto is null)
            {
                return HistoryRecordKind.Other;
            }

            if (string.Equals(dto.Type, EntryRecordType, StringComparison.Ordinal))
            {
                if (dto.SourceText is null)
                {
                    return HistoryRecordKind.Other;
                }

                entry = new HistoryEntry(
                    StartOffset: dto.StartOffset,
                    EndOffset: dto.EndOffset,
                    RecordedAt: dto.RecordedAt,
                    SourceText: dto.SourceText,
                    SourceLanguage: dto.SourceLanguage,
                    TranslationText: dto.TranslationText,
                    TargetLanguage: dto.TargetLanguage,
                    SegmentId: dto.SegmentId);
                return HistoryRecordKind.Entry;
            }

            if (string.Equals(dto.Type, TranslationRecordType, StringComparison.Ordinal))
            {
                patch = new HistoryTranslationPatch(dto.SegmentId, dto.RecordedAt, dto.TranslationText, dto.TargetLanguage);
                return HistoryRecordKind.TranslationPatch;
            }

            return HistoryRecordKind.Other;
        }
        catch (Exception error) when (error is JsonException or FormatException or NotSupportedException or DecoderFallbackException)
        {
            return HistoryRecordKind.Other;
        }
    }

    internal sealed class SessionHeaderDto
    {
        public string? Type { get; set; }

        public int V { get; set; }

        public string? Id { get; set; }

        public DateTimeOffset StartedAt { get; set; }

        public string? Title { get; set; }

        public string? SourceLanguage { get; set; }

        public string? TargetLanguage { get; set; }
    }

    internal sealed class EntryDto
    {
        public string? Type { get; set; }

        public TimeSpan StartOffset { get; set; }

        public TimeSpan EndOffset { get; set; }

        public DateTimeOffset RecordedAt { get; set; }

        public string? SourceText { get; set; }

        public string? SourceLanguage { get; set; }

        public string? TranslationText { get; set; }

        public string? TargetLanguage { get; set; }

        public string? SegmentId { get; set; }
    }

    internal sealed class TranslationPatchDto
    {
        public string? Type { get; set; }

        public string? SegmentId { get; set; }

        public DateTimeOffset RecordedAt { get; set; }

        public string? TranslationText { get; set; }

        public string? TargetLanguage { get; set; }
    }
}

internal enum HistoryRecordKind
{
    Other,
    Entry,
    TranslationPatch,
}

/// <summary>An append-only <c>"translation"</c> record that attaches a late translation to an entry by segment id.</summary>
internal readonly record struct HistoryTranslationPatch(
    string? SegmentId,
    DateTimeOffset RecordedAt,
    string? TranslationText,
    string? TargetLanguage)
{
    public bool IsWellFormed => !string.IsNullOrWhiteSpace(SegmentId) && TranslationText is not null;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(HistoryJson.SessionHeaderDto))]
[JsonSerializable(typeof(HistoryJson.EntryDto))]
[JsonSerializable(typeof(HistoryJson.TranslationPatchDto))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
