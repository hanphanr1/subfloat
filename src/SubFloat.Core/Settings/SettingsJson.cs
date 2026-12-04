using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SubFloat.Core.Settings;

/// <summary>
/// JSON form of <see cref="AppSettings"/>: camelCase, enum names, invariant numbers, LF line ends.
/// Only the types registered on <see cref="SettingsJsonContext"/> can be written.
/// </summary>
public static class SettingsJson
{
    // The file is local data read by this app and by people editing it, never embedded in HTML, so only the
    // characters JSON itself requires are escaped: "Ctrl+Alt+C" and Vietnamese text stay readable.
    private static readonly JsonSerializerOptions WriteOptions = new(SettingsJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly SettingsJsonContext Context = new(WriteOptions);

    /// <summary>Case-insensitive node options shared across parsing, version detection, and migration.</summary>
    public static JsonNodeOptions NodeOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Parser options: hand-edited files may contain comments and trailing commas.</summary>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Serialises <paramref name="settings"/>, stripping any secret-like extension members and rejecting
    /// endpoint URLs with embedded user-info or credential query parameters.
    /// </summary>
    /// <exception cref="ArgumentException">The endpoint base URL embeds credentials.</exception>
    public static string Serialize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (SecretNames.UrlContainsEmbeddedCredentials(settings.Translation?.Endpoint?.BaseUrl))
        {
            throw new ArgumentException("Endpoint baseUrl must not contain embedded user-info or credential query parameters.", nameof(settings));
        }

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(settings, Context.AppSettings);
        JsonNode? root = JsonNode.Parse(utf8, NodeOptions);
        if (root is not JsonObject obj)
        {
            throw new InvalidOperationException("Serialized settings did not produce a JSON object.");
        }

        if (StripSecretMembers(obj, redactUrlCredentials: false))
        {
            return obj.ToJsonString(WriteOptions);
        }

        return Encoding.UTF8.GetString(utf8);
    }

    /// <summary>Parses and binds a document as-is (no migration, no validation).</summary>
    /// <exception cref="SettingsFormatException">The text is not a settings object.</exception>
    public static AppSettings Deserialize(string json) => Bind(Parse(json));

    /// <summary>Parses the text into a case-insensitive JSON object, rejecting duplicate property names.</summary>
    /// <exception cref="SettingsFormatException">The text is not valid JSON, contains duplicate properties, or is not an object.</exception>
    public static JsonObject Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        RejectDuplicateProperties(json);

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, nodeOptions: NodeOptions, documentOptions: DocumentOptions);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
        }

        return node as JsonObject ?? throw new SettingsFormatException("Settings file is not a JSON object.");
    }

    /// <summary>
    /// Attempts to parse <paramref name="json"/> leniently (even if it is not an object or has duplicate keys)
    /// and returns a sanitized JSON string with all secret-looking members and URL credentials removed.
    /// Returns <c>null</c> when the input is not valid JSON syntax.
    /// </summary>
    internal static string? TrySanitizeRawJson(string json)
    {
        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            var readerOptions = new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Indented = true,
                NewLine = "\n",
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                var reader = new Utf8JsonReader(utf8, readerOptions);
                WriteSanitizedTokenStream(ref reader, writer);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <exception cref="SettingsFormatException">A member has the wrong JSON type.</exception>
    public static AppSettings Bind(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            return root.Deserialize(Context.AppSettings)
                ?? throw new SettingsFormatException("Settings file is empty.");
        }
        catch (JsonException exception)
        {
            throw new SettingsFormatException("Settings file has a member of the wrong type.", exception);
        }
    }

    internal static bool StripSecretMembers(JsonNode node, bool redactUrlCredentials)
    {
        bool changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (string name in obj.Select(pair => pair.Key).ToArray())
                {
                    if (SecretNames.LooksLikeSecretName(name))
                    {
                        obj.Remove(name);
                        changed = true;
                        continue;
                    }

                    JsonNode? child = obj[name];
                    if (child is null)
                    {
                        continue;
                    }

                    if (redactUrlCredentials && child is JsonValue value && value.TryGetValue(out string? text) && SecretNames.UrlContainsEmbeddedCredentials(text))
                    {
                        obj[name] = SecretNames.StripUrlCredentials(text, out _);
                        changed = true;
                    }
                    else if (StripSecretMembers(child, redactUrlCredentials))
                    {
                        changed = true;
                    }
                }

                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    JsonNode? item = array[i];
                    if (item is null)
                    {
                        continue;
                    }

                    if (redactUrlCredentials && item is JsonValue value && value.TryGetValue(out string? text) && SecretNames.UrlContainsEmbeddedCredentials(text))
                    {
                        array[i] = SecretNames.StripUrlCredentials(text, out _);
                        changed = true;
                    }
                    else if (StripSecretMembers(item, redactUrlCredentials))
                    {
                        changed = true;
                    }
                }

                break;
        }

        return changed;
    }

    private static void RejectDuplicateProperties(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        var options = new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        var reader = new Utf8JsonReader(utf8, options);
        var scopes = new Stack<HashSet<string>>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        scopes.Push(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        break;
                    case JsonTokenType.EndObject:
                        if (scopes.Count > 0)
                        {
                            scopes.Pop();
                        }

                        break;
                    case JsonTokenType.PropertyName:
                        string name = reader.GetString()!;
                        if (scopes.Count > 0 && !scopes.Peek().Add(name))
                        {
                            throw new SettingsFormatException($"Settings file contains duplicate property '{name}'.");
                        }

                        break;
                }
            }
        }
        catch (JsonException exception)
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
        }
    }

    private static void WriteSanitizedTokenStream(ref Utf8JsonReader reader, Utf8JsonWriter writer)
    {
        if (!reader.Read())
        {
            throw new JsonException("Empty JSON input.");
        }

        WriteSanitizedValue(ref reader, writer);
        if (reader.Read())
        {
            throw new JsonException("Trailing tokens after JSON value.");
        }
    }

    private static void WriteSanitizedValue(ref Utf8JsonReader reader, Utf8JsonWriter writer)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                writer.WriteStartObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new JsonException("Expected property name.");
                    }

                    string name = reader.GetString()!;
                    if (!reader.Read())
                    {
                        throw new JsonException("Unexpected end of JSON object.");
                    }

                    if (SecretNames.LooksLikeSecretName(name))
                    {
                        reader.Skip();
                        continue;
                    }

                    writer.WritePropertyName(name);
                    WriteSanitizedValue(ref reader, writer);
                }

                writer.WriteEndObject();
                break;

            case JsonTokenType.StartArray:
                writer.WriteStartArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    WriteSanitizedValue(ref reader, writer);
                }

                writer.WriteEndArray();
                break;

            case JsonTokenType.String:
                string text = reader.GetString()!;
                if (SecretNames.UrlContainsEmbeddedCredentials(text))
                {
                    text = SecretNames.StripUrlCredentials(text, out _);
                }

                writer.WriteStringValue(text);
                break;

            case JsonTokenType.Number:
                writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                break;

            case JsonTokenType.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonTokenType.False:
                writer.WriteBooleanValue(false);
                break;

            case JsonTokenType.Null:
                writer.WriteNullValue();
                break;

            default:
                throw new JsonException($"Unexpected JSON token {reader.TokenType}.");
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    NewLine = "\n",
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
