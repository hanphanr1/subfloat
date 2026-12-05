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

    // Local transcript data is never embedded directly in HTML, so relaxed escaping keeps Vietnamese/CJK readable.
    private static readonly JsonSerializerOptions SerializerOptions = new(HistoryJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HistoryJsonContext Context = new(SerializerOptions);

    public static JsonWriterOptions WriterOptions { get; } = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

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
        };
        JsonSerializer.Serialize(writer, dto, Context.EntryDto);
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

    public static bool TryReadEntry(ReadOnlySpan<byte> utf8Line, out HistoryEntry? entry)
    {
        entry = null;
        try
        {
            EntryDto? dto = JsonSerializer.Deserialize(utf8Line, Context.EntryDto);
            if (dto is null || !string.Equals(dto.Type, EntryRecordType, StringComparison.Ordinal) || dto.SourceText is null)
            {
                return false;
            }

            entry = new HistoryEntry(
                StartOffset: dto.StartOffset,
                EndOffset: dto.EndOffset,
                RecordedAt: dto.RecordedAt,
                SourceText: dto.SourceText,
                SourceLanguage: dto.SourceLanguage,
                TranslationText: dto.TranslationText,
                TargetLanguage: dto.TargetLanguage);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or NotSupportedException or DecoderFallbackException)
        {
            return false;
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
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(HistoryJson.SessionHeaderDto))]
[JsonSerializable(typeof(HistoryJson.EntryDto))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
