using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Remote;

internal readonly record struct ChatCompletionPayload(
    string Content,
    int ResponseBytes,
    string? FinishReason);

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
        string userMessage,
        double temperature = 0.0,
        bool stream = false,
        int? maxTokens = null,
        string? reasoningEffort = null,
        bool useMaxCompletionTokens = false)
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
            if (temperature == 0.0)
            {
                writer.WriteNumber("temperature", 0);
            }
            else
            {
                writer.WriteNumber("temperature", temperature);
            }

            if (maxTokens is int maxTok)
            {
                writer.WriteNumber(useMaxCompletionTokens ? "max_completion_tokens" : "max_tokens", maxTok);
            }

            if (!string.IsNullOrWhiteSpace(reasoningEffort))
            {
                writer.WriteString("reasoning_effort", reasoningEffort);
            }

            if (useMaxCompletionTokens)
            {
                writer.WriteBoolean("reasoning_split", true);
            }

            writer.WriteBoolean("stream", stream);
            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.WrittenMemory.ToArray();
    }

    public static async ValueTask<ChatCompletionPayload> ReadStreamingAssistantContentAsync(
        HttpContent content,
        int maxResponseBytes,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken)
    {
        string? mediaType = content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            ChatCompletionPayload nonStream = await ReadAssistantPayloadAsync(
                content,
                maxResponseBytes,
                cancellationToken).ConfigureAwait(false);
            string filtered = StreamingReasoningFilter.Strip(nonStream.Content);
            if (onDelta is not null)
            {
                if (filtered.Length > 0)
                {
                    onDelta(new TranslationStreamChunk(filtered, filtered, IsCompleted: false));
                }

                onDelta(new TranslationStreamChunk(string.Empty, filtered, IsCompleted: true));
            }

            return new ChatCompletionPayload(filtered, nonStream.ResponseBytes, nonStream.FinishReason);
        }

        if (content.Headers.ContentLength is long declaredLength && declaredLength > maxResponseBytes)
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.ResponseTooLarge,
                $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
        }

        byte[] readBuffer = ArrayPool<byte>.Shared.Rent(InitialResponseBufferBytes);
        byte[] lineBuffer = ArrayPool<byte>.Shared.Rent(Math.Min(InitialResponseBufferBytes, maxResponseBytes + 1));
        int lineLen = 0;
        int totalRead = 0;
        bool sawChunk = false;
        bool sawDone = false;
        string? finishReason = null;
        var filter = new StreamingReasoningFilter();
        var accumulated = new StringBuilder(256);

        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (!sawDone)
            {
                int remainingAllowed = (maxResponseBytes + 1) - totalRead;
                if (remainingAllowed <= 0)
                {
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.ResponseTooLarge,
                        $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
                }

                int toRead = Math.Min(readBuffer.Length, remainingAllowed);
                int bytesRead = await stream
                    .ReadAsync(readBuffer.AsMemory(0, toRead), cancellationToken)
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

                int cursor = 0;
                while (cursor < bytesRead)
                {
                    int newline = Array.IndexOf(readBuffer, (byte)'\n', cursor, bytesRead - cursor);
                    if (newline < 0)
                    {
                        AppendLineBytes(ref lineBuffer, ref lineLen, readBuffer.AsSpan(cursor, bytesRead - cursor), maxResponseBytes);
                        break;
                    }

                    AppendLineBytes(ref lineBuffer, ref lineLen, readBuffer.AsSpan(cursor, newline - cursor), maxResponseBytes);
                    cursor = newline + 1;

                    if (ProcessSseLine(lineBuffer.AsSpan(0, lineLen), filter, accumulated, onDelta, ref sawChunk, ref finishReason))
                    {
                        sawDone = true;
                        lineLen = 0;
                        break;
                    }

                    lineLen = 0;
                }
            }

            if (!sawDone && lineLen > 0)
            {
                if (ProcessSseLine(lineBuffer.AsSpan(0, lineLen), filter, accumulated, onDelta, ref sawChunk, ref finishReason))
                {
                    sawDone = true;
                }
            }

            if (!sawChunk && !sawDone)
            {
                throw Malformed();
            }

            int beforeFlush = accumulated.Length;
            filter.Flush(accumulated);
            string finalText = accumulated.ToString();
            if (onDelta is not null)
            {
                string tail = accumulated.Length > beforeFlush
                    ? finalText.Substring(beforeFlush)
                    : string.Empty;
                onDelta(new TranslationStreamChunk(tail, finalText, IsCompleted: true));
            }

            return new ChatCompletionPayload(finalText, totalRead, finishReason);
        }
        finally
        {
            Array.Clear(readBuffer, 0, readBuffer.Length);
            ArrayPool<byte>.Shared.Return(readBuffer);
            Array.Clear(lineBuffer, 0, lineBuffer.Length);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private static void AppendLineBytes(ref byte[] lineBuffer, ref int lineLen, ReadOnlySpan<byte> chunk, int maxResponseBytes)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        int needed = lineLen + chunk.Length;
        if (needed > maxResponseBytes)
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.ResponseTooLarge,
                $"Translation endpoint response exceeded the {maxResponseBytes}-byte limit.");
        }

        if (needed > lineBuffer.Length)
        {
            int nextSize = Math.Min(maxResponseBytes, Math.Max(needed, lineBuffer.Length * 2));
            byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(lineBuffer, 0, grown, 0, lineLen);
            Array.Clear(lineBuffer, 0, lineLen);
            ArrayPool<byte>.Shared.Return(lineBuffer);
            lineBuffer = grown;
        }

        chunk.CopyTo(lineBuffer.AsSpan(lineLen));
        lineLen = needed;
    }

    private static bool ProcessSseLine(
        ReadOnlySpan<byte> rawLine,
        StreamingReasoningFilter filter,
        StringBuilder accumulated,
        Action<TranslationStreamChunk>? onDelta,
        ref bool sawChunk,
        ref string? finishReason)
    {
        if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
        {
            rawLine = rawLine[..^1];
        }

        if (rawLine.Length >= 3 && rawLine[0] == 0xEF && rawLine[1] == 0xBB && rawLine[2] == 0xBF)
        {
            rawLine = rawLine[3..];
        }

        if (rawLine.IsEmpty || rawLine[0] == (byte)':')
        {
            return false;
        }

        if (!rawLine.StartsWith("data:"u8))
        {
            // MiniMax gateways may emit a bare JSON error body (e.g. {"base_resp":{"status_code":2049,...}})
            // even with a text/event-stream Content-Type. Surface typed API errors instead of MalformedResponse.
            if (!sawChunk && rawLine[0] == (byte)'{'
                && TryClassifyApiError(rawLine, HttpStatusCode.OK) is { } bareError)
            {
                throw bareError;
            }

            return false;
        }

        ReadOnlySpan<byte> payload = rawLine[5..];
        if (!payload.IsEmpty && payload[0] == (byte)' ')
        {
            payload = payload[1..];
        }

        payload = TrimAsciiWhitespace(payload);
        if (payload.IsEmpty)
        {
            return false;
        }

        if (payload.SequenceEqual("[DONE]"u8))
        {
            return true;
        }

        (string? deltaContent, string? chunkFinishReason) = ExtractStreamDelta(payload);
        sawChunk = true;
        if (!string.IsNullOrWhiteSpace(chunkFinishReason))
        {
            finishReason = chunkFinishReason;
        }

        if (!string.IsNullOrEmpty(deltaContent))
        {
            int beforeLen = accumulated.Length;
            filter.Append(deltaContent.AsSpan(), accumulated, out bool retracted);
            if (onDelta is not null)
            {
                if (retracted)
                {
                    string current = accumulated.ToString();
                    onDelta(new TranslationStreamChunk(current, current, IsCompleted: false, IsRetraction: true));
                }
                else if (accumulated.Length > beforeLen)
                {
                    string visibleDelta = accumulated.ToString(beforeLen, accumulated.Length - beforeLen);
                    string current = accumulated.ToString();
                    onDelta(new TranslationStreamChunk(visibleDelta, current, IsCompleted: false));
                }
            }
        }

        return false;
    }

    internal static string? ExtractStreamDeltaContent(ReadOnlySpan<byte> utf8Payload) =>
        ExtractStreamDelta(utf8Payload).Content;

    internal static (string? Content, string? FinishReason) ExtractStreamDelta(ReadOnlySpan<byte> utf8Payload)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Payload, ReaderOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw Malformed();
            }

            string? deltaContent = null;
            string? finishReason = null;
            bool foundChoices = false;
            RemoteTranslationException? apiError = null;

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
                bool isBaseResp = !isChoices && reader.ValueTextEquals("base_resp"u8);
                bool isError = !isChoices && !isBaseResp && reader.ValueTextEquals("error"u8);
                if (!reader.Read())
                {
                    throw Malformed();
                }

                if (isChoices)
                {
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        // MiniMax error envelopes often emit "choices": null before "base_resp"; keep reading.
                    }
                    else
                    {
                        foundChoices = true;
                        (deltaContent, finishReason) = ReadFirstChoiceDelta(ref reader);
                    }
                }
                else if (isBaseResp && reader.TokenType == JsonTokenType.StartObject)
                {
                    apiError ??= ReadBaseRespError(ref reader, HttpStatusCode.OK);
                }
                else if (isError && reader.TokenType == JsonTokenType.StartObject)
                {
                    apiError ??= ReadOpenAiError(ref reader, HttpStatusCode.OK);
                }
                else
                {
                    reader.Skip();
                }
            }

            if (reader.Read())
            {
                throw Malformed();
            }

            if (apiError is not null)
            {
                throw apiError;
            }

            // Some OpenAI-compatible streams emit a final usage-only chunk with choices: [].
            return foundChoices ? (deltaContent, finishReason) : (null, null);
        }
        catch (RemoteTranslationException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Malformed();
        }
    }

    private static (string? Content, string? FinishReason) ReadFirstChoiceDelta(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw Malformed();
        }

        string? content = null;
        string? finishReason = null;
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
                (content, finishReason) = ReadChoiceDeltaObject(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return (content, finishReason);
    }

    private static (string? Content, string? FinishReason) ReadChoiceDeltaObject(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw Malformed();
        }

        string? content = null;
        string? finishReason = null;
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

            bool isDelta = reader.ValueTextEquals("delta"u8);
            bool isFinishReason = !isDelta && reader.ValueTextEquals("finish_reason"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isDelta && reader.TokenType == JsonTokenType.StartObject)
            {
                content = ReadDeltaContent(ref reader);
            }
            else if (isFinishReason && reader.TokenType == JsonTokenType.String)
            {
                finishReason = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return (content, finishReason);
    }

    private static string? ReadDeltaContent(ref Utf8JsonReader reader)
    {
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

            // Explicitly read only "content"; ignore "reasoning_content", "reasoning", "role", etc.
            bool isContent = reader.ValueTextEquals("content"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isContent && reader.TokenType == JsonTokenType.String)
            {
                content = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return content;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }

        int end = span.Length;
        while (end > start && span[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end--;
        }

        return span.Slice(start, end - start);
    }

    public static async ValueTask<(string Content, int ResponseBytes)> ReadAssistantContentAsync(
        HttpContent content,
        int maxResponseBytes,
        CancellationToken cancellationToken)
    {
        ChatCompletionPayload payload = await ReadAssistantPayloadAsync(content, maxResponseBytes, cancellationToken).ConfigureAwait(false);
        return (payload.Content, payload.ResponseBytes);
    }

    public static async ValueTask<ChatCompletionPayload> ReadAssistantPayloadAsync(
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

            (string parsed, string? finishReason) = ExtractAssistantPayload(buffer.AsSpan(0, totalRead));
            completedNormally = true;
            return new ChatCompletionPayload(parsed, totalRead, finishReason);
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

    internal static string ExtractAssistantContent(ReadOnlySpan<byte> utf8Payload) =>
        ExtractAssistantPayload(utf8Payload).Content;

    internal static (string Content, string? FinishReason) ExtractAssistantPayload(ReadOnlySpan<byte> utf8Payload)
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
            string? finishReason = null;
            bool foundChoices = false;
            RemoteTranslationException? apiError = null;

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
                bool isBaseResp = !isChoices && reader.ValueTextEquals("base_resp"u8);
                bool isError = !isChoices && !isBaseResp && reader.ValueTextEquals("error"u8);
                if (!reader.Read())
                {
                    throw Malformed();
                }

                if (isChoices)
                {
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        // MiniMax error envelopes often emit "choices": null before "base_resp"; keep reading.
                    }
                    else
                    {
                        foundChoices = true;
                        (assistantContent, finishReason) = ReadFirstChoicePayload(ref reader);
                    }
                }
                else if (isBaseResp && reader.TokenType == JsonTokenType.StartObject)
                {
                    apiError ??= ReadBaseRespError(ref reader, HttpStatusCode.OK);
                }
                else if (isError && reader.TokenType == JsonTokenType.StartObject)
                {
                    apiError ??= ReadOpenAiError(ref reader, HttpStatusCode.OK);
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

            if (apiError is not null)
            {
                throw apiError;
            }

            if (!foundChoices || assistantContent is null)
            {
                throw Malformed();
            }

            return (assistantContent, finishReason);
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

    private static (string? Content, string? FinishReason) ReadFirstChoicePayload(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw Malformed();
        }

        string? content = null;
        string? finishReason = null;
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
                (content, finishReason) = ReadChoiceMessagePayload(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return (content, finishReason);
    }

    private static (string? Content, string? FinishReason) ReadChoiceMessagePayload(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw Malformed();
        }

        string? content = null;
        string? finishReason = null;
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
            bool isFinishReason = !isMessage && reader.ValueTextEquals("finish_reason"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isMessage)
            {
                content = ReadMessageContent(ref reader);
            }
            else if (isFinishReason && reader.TokenType == JsonTokenType.String)
            {
                finishReason = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return (content, finishReason);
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
    /// Reads a bounded error response body (never more than <paramref name="maxErrorBytes"/>) and classifies
    /// MiniMax <c>base_resp</c> or OpenAI-style <c>error</c> JSON payloads into a typed
    /// <see cref="RemoteTranslationException"/>. Never copies raw server text into exceptions.
    /// </summary>
    public static async ValueTask<RemoteTranslationException?> TryReadAndClassifyErrorAsync(
        HttpContent content,
        HttpStatusCode statusCode,
        int maxErrorBytes,
        CancellationToken cancellationToken)
    {
        int cap = Math.Clamp(maxErrorBytes, 512, 16_384);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(cap);
        int totalRead = 0;
        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (totalRead < cap)
            {
                int read = await stream
                    .ReadAsync(buffer.AsMemory(totalRead, cap - totalRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            return totalRead > 0 ? TryClassifyApiError(buffer.AsSpan(0, totalRead), statusCode) : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Non-JSON or unreadable error bodies simply fall back to the HTTP status classification.
            return null;
        }
        finally
        {
            Array.Clear(buffer, 0, Math.Min(buffer.Length, cap));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static RemoteTranslationException? TryClassifyApiError(ReadOnlySpan<byte> utf8Payload, HttpStatusCode statusCode)
    {
        if (utf8Payload.Length >= 3 && utf8Payload[0] == 0xEF && utf8Payload[1] == 0xBB && utf8Payload[2] == 0xBF)
        {
            utf8Payload = utf8Payload[3..];
        }

        if (utf8Payload.IsEmpty)
        {
            return null;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Payload, ReaderOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            RemoteTranslationException? detected = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return null;
                }

                bool isBaseResp = reader.ValueTextEquals("base_resp"u8);
                bool isError = !isBaseResp && reader.ValueTextEquals("error"u8);
                if (!reader.Read())
                {
                    return null;
                }

                if (isBaseResp && reader.TokenType == JsonTokenType.StartObject)
                {
                    detected ??= ReadBaseRespError(ref reader, statusCode);
                }
                else if (isError && reader.TokenType == JsonTokenType.StartObject)
                {
                    detected ??= ReadOpenAiError(ref reader, statusCode);
                }
                else
                {
                    reader.Skip();
                }
            }

            return detected;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static RemoteTranslationException? ReadBaseRespError(ref Utf8JsonReader reader, HttpStatusCode httpStatus)
    {
        int? statusCode = null;
        string? statusMsg = null;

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

            bool isCode = reader.ValueTextEquals("status_code"u8);
            bool isMsg = !isCode && reader.ValueTextEquals("status_msg"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isCode && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numeric))
            {
                statusCode = numeric;
            }
            else if (isMsg && reader.TokenType == JsonTokenType.String)
            {
                statusMsg = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        if (statusCode is null or 0)
        {
            return null;
        }

        // Documented MiniMax base_resp status codes (mapped BEFORE inspecting status_msg text):
        // 1004 (login fail / missing auth), 2049 (invalid api key) -> KeyRejected.
        // 1008 (insufficient balance) -> InsufficientBalance (must NOT trigger cross-region fallback).
        // 1002 / 1039 -> RateLimited.
        // 2022 (unknown model), 2061 / 2068 (plan does not support model), 2069 (retired model) -> ModelNotFound.
        if (statusCode is 1004 or 2049)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.KeyRejected,
                "API key was rejected by MiniMax.",
                httpStatus);
        }

        if (statusCode is 1008)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.InsufficientBalance,
                "The MiniMax account has insufficient balance.",
                httpStatus);
        }

        if (statusCode is 1002 or 1039)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.RateLimited,
                "The translation endpoint rate-limited the request.",
                httpStatus);
        }

        if (statusCode is 2022 or 2061 or 2068 or 2069)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.ModelNotFound,
                "The requested translation model is not supported by this endpoint.",
                httpStatus);
        }

        if (IsAuthErrorMessage(statusMsg))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.KeyRejected,
                "API key was rejected by MiniMax.",
                httpStatus);
        }

        if (IsInsufficientBalanceMessage(statusMsg))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.InsufficientBalance,
                "The MiniMax account has insufficient balance.",
                httpStatus);
        }

        if (IsModelNotFoundMessage(statusMsg))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.ModelNotFound,
                "The requested translation model is not supported by this endpoint.",
                httpStatus);
        }

        return new RemoteTranslationException(
            RemoteTranslationErrorKind.ClientError,
            "The translation endpoint returned an API error.",
            httpStatus);
    }

    private static RemoteTranslationException? ReadOpenAiError(ref Utf8JsonReader reader, HttpStatusCode httpStatus)
    {
        string? code = null;
        string? type = null;
        string? message = null;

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

            bool isCode = reader.ValueTextEquals("code"u8);
            bool isType = !isCode && reader.ValueTextEquals("type"u8);
            bool isMessage = !isCode && !isType && reader.ValueTextEquals("message"u8);
            if (!reader.Read())
            {
                throw Malformed();
            }

            if (isCode && reader.TokenType == JsonTokenType.String)
            {
                code = reader.GetString();
            }
            else if (isCode && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numCode))
            {
                code = numCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (isType && reader.TokenType == JsonTokenType.String)
            {
                type = reader.GetString();
            }
            else if (isMessage && reader.TokenType == JsonTokenType.String)
            {
                message = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        if (string.Equals(code, "1008", StringComparison.Ordinal)
            || string.Equals(code, "insufficient_balance", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "insufficient_quota", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "insufficient_balance", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "insufficient_quota", StringComparison.OrdinalIgnoreCase)
            || IsInsufficientBalanceMessage(message))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.InsufficientBalance,
                "The translation endpoint account has insufficient balance or quota.",
                httpStatus);
        }

        if (string.Equals(code, "invalid_api_key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "authentication_error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "unauthorized", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "1004", StringComparison.Ordinal)
            || string.Equals(code, "2049", StringComparison.Ordinal)
            || string.Equals(type, "authentication_error", StringComparison.OrdinalIgnoreCase)
            || IsAuthErrorMessage(message))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.KeyRejected,
                "API key was rejected by the translation endpoint.",
                httpStatus);
        }

        if (string.Equals(code, "model_not_found", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "invalid_model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "model_deprecated", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "unsupported_model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "2022", StringComparison.Ordinal)
            || string.Equals(code, "2061", StringComparison.Ordinal)
            || string.Equals(code, "2068", StringComparison.Ordinal)
            || string.Equals(code, "2069", StringComparison.Ordinal)
            || IsModelNotFoundMessage(message))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.ModelNotFound,
                "The requested translation model is not supported by this endpoint.",
                httpStatus);
        }

        if (string.Equals(code, "rate_limit_exceeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "1002", StringComparison.Ordinal)
            || string.Equals(code, "1039", StringComparison.Ordinal)
            || string.Equals(type, "rate_limit_error", StringComparison.OrdinalIgnoreCase))
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.RateLimited,
                "The translation endpoint rate-limited the request.",
                httpStatus);
        }

        if (code is not null || type is not null || message is not null)
        {
            return new RemoteTranslationException(
                RemoteTranslationErrorKind.ClientError,
                "The translation endpoint rejected the request.",
                httpStatus);
        }

        return null;
    }

    private static bool IsInsufficientBalanceMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("insufficient balance", StringComparison.OrdinalIgnoreCase)
            || message.Contains("insufficient_balance", StringComparison.OrdinalIgnoreCase)
            || message.Contains("insufficient quota", StringComparison.OrdinalIgnoreCase)
            || message.Contains("余额不足", StringComparison.Ordinal);
    }

    private static bool IsAuthErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("incorrect api key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("login fail", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || message.Contains("authentication fail", StringComparison.OrdinalIgnoreCase)
            || message.Contains("api secret key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("invalid key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsModelNotFoundMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        bool mentionsModel = message.Contains("model", StringComparison.OrdinalIgnoreCase)
            || message.Contains("模型", StringComparison.Ordinal);
        if (!mentionsModel)
        {
            return false;
        }

        return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no such", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || message.Contains("invalid", StringComparison.OrdinalIgnoreCase)
            || message.Contains("retired", StringComparison.OrdinalIgnoreCase)
            || message.Contains("deprecated", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not available", StringComparison.OrdinalIgnoreCase)
            || message.Contains("不存在", StringComparison.Ordinal)
            || message.Contains("不支持", StringComparison.Ordinal)
            || message.Contains("无效", StringComparison.Ordinal);
    }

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
