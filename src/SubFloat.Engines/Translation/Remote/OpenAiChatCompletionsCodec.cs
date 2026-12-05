using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace SubFloat.Engines.Translation.Remote;

/// <summary>
/// Allocation-light, trim-safe JSON request writer and bounded response reader for OpenAI-compatible
/// <c>/chat/completions</c> payloads. Uses <see cref="ArrayPool{T}"/> buffers cleared before return so transcript
/// bytes do not linger in pooled memory.
/// </summary>
internal static class OpenAiChatCompletionsCodec
{
    private const int InitialRequestBufferBytes = 2_048;
    private const int MaxRequestBufferBytes = 262_144;
    private const int InitialResponseBufferBytes = 4_096;
    private const int MaxJsonDepth = 32;

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaxJsonDepth,
    };

    // Emit non-ASCII text as raw UTF-8 instead of \uXXXX escapes (about half the upload size for Vietnamese or CJK).
    // HTML-sensitive characters are still escaped; the payload is a JSON request body, never embedded in HTML.
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    public static byte[] SerializeChatCompletionRequest(
        string model,
        string systemMessage,
        string userMessage)
    {
        using var buffer = new PooledByteBuffer();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WriteStartArray("messages");

            writer.WriteStartObject();
            writer.WriteString("role", "system");
            writer.WriteString("content", systemMessage);
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", userMessage);
            writer.WriteEndObject();

            writer.WriteEndArray();
            writer.WriteNumber("temperature", 0);
            writer.WriteBoolean("stream", false);
            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.WrittenMemory.ToArray();
    }

    public static async ValueTask<(string Content, int ResponseBytes)> ReadAssistantContentAsync(
        HttpContent content,
        int maxResponseBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declaredLength && declaredLength > maxResponseBytes)
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.ResponseTooLarge,
                $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
        }

        int initialSize = Math.Min(InitialResponseBufferBytes, maxResponseBytes + 1);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(initialSize);
        int totalRead = 0;
        bool completedNormally = false;

        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (totalRead == buffer.Length)
                {
                    if (totalRead > maxResponseBytes)
                    {
                        throw new RemoteTranslationException(
                            RemoteTranslationErrorKind.ResponseTooLarge,
                            $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
                    }

                    int nextSize = Math.Min(maxResponseBytes + 1, buffer.Length * 2);
                    if (nextSize <= buffer.Length)
                    {
                        nextSize = maxResponseBytes + 1;
                    }

                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, grown, 0, totalRead);
                    Array.Clear(buffer, 0, totalRead);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                int maxToRead = Math.Min(buffer.Length - totalRead, (maxResponseBytes + 1) - totalRead);
                int bytesRead = await stream
                    .ReadAsync(buffer.AsMemory(totalRead, maxToRead), cancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxResponseBytes)
                {
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.ResponseTooLarge,
                        $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
                }
            }

            string parsed = ExtractAssistantContent(buffer.AsSpan(0, totalRead));
            completedNormally = true;
            return (parsed, totalRead);
        }
        finally
        {
            int clearLength = completedNormally
                ? totalRead
                : Math.Min(buffer.Length, maxResponseBytes + 1);
            Array.Clear(buffer, 0, clearLength);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string ExtractAssistantContent(ReadOnlySpan<byte> utf8Payload)
    {
        // Strip optional UTF-8 BOM.
        if (utf8Payload.Length >= 3 && utf8Payload[0] == 0xEF && utf8Payload[1] == 0xBB && utf8Payload[2] == 0xBF)
        {
            utf8Payload = utf8Payload[3..];
        }

        if (utf8Payload.IsEmpty)
        {
            throw Malformed();
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Payload, ReaderOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw Malformed();
            }

            string? assistantContent = null;
            bool foundChoices = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw Malformed();
                }

                bool isChoices = reader.ValueTextEquals("choices"u8);
                if (!reader.Read())
                {
                    throw Malformed();
                }

                if (isChoices)
                {
                    foundChoices = true;
                    assistantContent = ReadFirstChoiceContent(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }

            // Reject trailing non-whitespace tokens after the root object.
            if (reader.Read())
            {
                throw Malformed();
            }

            if (!foundChoices || assistantContent is null)
            {
                throw Malformed();
            }

            return assistantContent;
        }
        catch (RemoteTranslationException)
        {
            throw;
        }
        catch (Exception)
        {
            // Parsing an in-memory buffer can only fail because of the server's bytes: invalid JSON (JsonException),
            // lone surrogate escapes or invalid UTF-8 in strings (InvalidOperationException), and similar. All of it
            // is a malformed response, never an untyped exception for the caller.
            throw Malformed();
        }
    }

    private static string? ReadFirstChoiceContent(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw Malformed();
        }

        string? content = null;
        bool readFirst = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                break;
            }

            if (!readFirst)
            {
                readFirst = true;
                content = ReadChoiceMessageContent(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return content;
    }

    private static string? ReadChoiceMessageContent(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw Malformed();
        }

        string? content = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw Malformed();
            }

            bool isMessage = reader.ValueTextEquals("message"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isMessage)
            {
                content = ReadMessageContent(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return content;
    }

    private static string? ReadMessageContent(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw Malformed();
        }

        string? content = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw Malformed();
            }

            bool isContent = reader.ValueTextEquals("content"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isContent)
            {
                if (reader.TokenType != JsonTokenType.String)
                {
                    throw Malformed();
                }

                content = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return content;
    }

    private static RemoteTranslationException Malformed() =>
        new(RemoteTranslationErrorKind.MalformedResponse, "The translation endpoint returned malformed JSON.");

    /// <summary>
    /// Bounded <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}"/> that clears written bytes on disposal.
    /// Hard cap: <see cref="MaxRequestBufferBytes"/> (256 KiB).
    /// </summary>
    internal sealed class PooledByteBuffer : IBufferWriter<byte>, IDisposable
    {
        private byte[]? _buffer;
        private int _written;

        public PooledByteBuffer()
        {
            _buffer = ArrayPool<byte>.Shared.Rent(InitialRequestBufferBytes);
        }

        public ReadOnlyMemory<byte> WrittenMemory => _buffer is null ? ReadOnlyMemory<byte>.Empty : _buffer.AsMemory(0, _written);

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (_buffer is null || _written + count > _buffer.Length)
            {
                throw new InvalidOperationException("Cannot advance past the rented buffer length.");
            }

            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer!.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer!.AsSpan(_written);
        }

        public void Dispose()
        {
            byte[]? buffer = _buffer;
            if (buffer is null)
            {
                return;
            }

            _buffer = null;
            Array.Clear(buffer, 0, _written);
            _written = 0;
            ArrayPool<byte>.Shared.Return(buffer);
        }

        private void EnsureCapacity(int sizeHint)
        {
            ObjectDisposedException.ThrowIf(_buffer is null, this);
            int needed = Math.Max(1, sizeHint);
            if (_buffer.Length - _written >= needed)
            {
                return;
            }

            long requiredTotal = (long)_written + needed;
            if (requiredTotal > MaxRequestBufferBytes)
            {
                throw new InvalidOperationException($"Request payload exceeded the {MaxRequestBufferBytes}-byte ceiling.");
            }

            int nextSize = (int)Math.Min(MaxRequestBufferBytes, Math.Max(requiredTotal, (long)_buffer.Length * 2));
            byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(_buffer, 0, grown, 0, _written);
            Array.Clear(_buffer, 0, _written);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = grown;
        }
    }
}
