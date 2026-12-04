using System.Collections;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SubFloat.Core.Settings;

/// <summary>
/// JSON form of <see cref="AppSettings"/>: camelCase, enum names, invariant numbers, LF line ends.
/// Writing is an allowlist: only the typed members of <see cref="AppSettings"/> are ever emitted, never a member
/// the file had that this build does not know.
/// </summary>
public static class SettingsJson
{
    private const string VersionProperty = "schemaVersion";

    // The file is local data read by this app and by people editing it, never embedded in HTML, so only the
    // characters JSON itself requires are escaped: "Ctrl+Alt+C" and Vietnamese text stay readable.
    private static readonly JsonSerializerOptions WriteOptions = new(SettingsJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly SettingsJsonContext Context = new(WriteOptions);

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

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
    /// Serialises the typed members of <paramref name="settings"/> as an indented document at
    /// <see cref="AppSettings.CurrentSchemaVersion"/>. Nothing outside the schema is written.
    /// </summary>
    /// <exception cref="ArgumentException">A URL field is not an allowed URL (see <see cref="SettingsUrl"/>).</exception>
    public static string Serialize(AppSettings settings) => Serialize(settings, indented: true);

    /// <inheritdoc cref="Serialize(AppSettings)"/>
    /// <param name="settings">The settings to write.</param>
    /// <param name="indented"><c>false</c> writes the compact form, used when the indented one is too large.</param>
    internal static string Serialize(AppSettings settings, bool indented)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RejectDisallowedUrls(settings);

        // Through a node so the version written is always this build's: a document read from a newer schema is
        // bound only to the members this build knows, so it must not claim that newer version when written.
        JsonNode node = JsonSerializer.SerializeToNode(settings, Context.AppSettings)
            ?? throw new InvalidOperationException("Settings serialised to null.");
        node[VersionProperty] = AppSettings.CurrentSchemaVersion;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = indented,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            node.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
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
        catch (Exception exception) when (IsContentError(exception))
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
        }

        return node as JsonObject ?? throw new SettingsFormatException("Settings file is not a JSON object.");
    }

    /// <summary>Binds the typed members strictly: a member of the wrong JSON type fails the whole document.</summary>
    /// <exception cref="SettingsFormatException">A member has the wrong JSON type or unreadable text.</exception>
    public static AppSettings Bind(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            return root.Deserialize(Context.AppSettings)
                ?? throw new SettingsFormatException("Settings file is empty.");
        }
        catch (Exception exception) when (IsContentError(exception) && exception is not SettingsFormatException)
        {
            throw new SettingsFormatException("Settings file has a member of the wrong type.", exception);
        }
    }

    /// <summary>
    /// Binds every typed member that can be read and leaves the default for any member that cannot (wrong JSON type,
    /// unreadable text). Used for documents of a newer schema and to salvage a corrupt document. Never throws on content.
    /// </summary>
    internal static AppSettings BindTolerant(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            return TryRead(root, Context.AppSettings, out object? value) && value is AppSettings settings ? settings : new AppSettings();
        }
        catch (Exception exception) when (IsContentError(exception))
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// JSON paths of members in <paramref name="root"/> that <paramref name="bound"/> does not carry, i.e. what an
    /// allowlist write drops. Paths hold member names only, never values.
    /// </summary>
    internal static List<string> FindUnknownMembers(JsonObject root, AppSettings bound)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(bound);
        JsonNode? known = JsonSerializer.SerializeToNode(bound, Context.AppSettings);
        var paths = new List<string>();
        CollectUnknown(root, known, "", paths);
        return paths;
    }

    /// <summary>
    /// Finds the root-level <c>schemaVersion</c> (any letter case) without requiring the rest of the document to be valid,
    /// so a damaged file can still be recognised as written by a newer build. With several, the highest wins.
    /// </summary>
    /// <param name="utf8">The file bytes, or a prefix of them.</param>
    /// <param name="isFinalBlock"><c>false</c> when <paramref name="utf8"/> is only a prefix of the file.</param>
    /// <param name="version">The version found.</param>
    internal static bool TryReadSchemaVersion(ReadOnlySpan<byte> utf8, bool isFinalBlock, out int version)
    {
        version = -1;
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock, new JsonReaderState(ReaderOptions));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                bool isVersion = string.Equals(reader.GetString(), VersionProperty, StringComparison.OrdinalIgnoreCase);
                if (!reader.Read())
                {
                    break;
                }

                if (isVersion && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int found) && found > version)
                {
                    version = found;
                }
            }
        }
        catch (Exception exception) when (IsContentError(exception))
        {
            // Damage after the version is expected here; what was found so far stands.
        }

        return version >= 0;
    }

    /// <summary>Errors that mean "this text is not a usable settings document" rather than a bug or an I/O failure.</summary>
    internal static bool IsContentError(Exception exception) =>
        exception is JsonException
            or FormatException
            or ArgumentException
            or NotSupportedException
            or OverflowException
            or KeyNotFoundException
            or InvalidOperationException
            or DecoderFallbackException;

    private static void RejectDisallowedUrls(AppSettings settings)
    {
        if (!SettingsUrl.IsAllowed(settings.Translation?.Endpoint?.BaseUrl))
        {
            throw new ArgumentException(
                "translation.endpoint.baseUrl must be an http(s) URL without user-info, query or fragment.", nameof(settings));
        }

        foreach (LicenceAcceptance? licence in settings.LicenceAcceptances ?? [])
        {
            if (licence is not null && !SettingsUrl.IsAllowed(licence.LicenceUrl))
            {
                throw new ArgumentException(
                    "licenceAcceptances[].licenceUrl must be an http(s) URL without user-info, query or fragment.", nameof(settings));
            }
        }
    }

    private static bool TryRead(JsonNode? node, JsonTypeInfo info, out object? value)
    {
        try
        {
            value = JsonSerializer.Deserialize(node, info);
            return true;
        }
        catch (Exception exception) when (IsContentError(exception))
        {
            value = null;
        }

        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object when node is JsonObject obj && info.CreateObject is not null:
                object target = info.CreateObject();
                foreach (JsonPropertyInfo property in info.Properties)
                {
                    if (property.Set is not null
                        && TryGetMember(obj, property.Name, out JsonNode? child)
                        && Context.GetTypeInfo(property.PropertyType) is { } memberInfo
                        && TryRead(child, memberInfo, out object? member))
                    {
                        property.Set(target, member);
                    }
                }

                value = target;
                return true;

            case JsonTypeInfoKind.Enumerable when node is JsonArray array
                && info.CreateObject?.Invoke() is IList list
                && info.ElementType is not null
                && Context.GetTypeInfo(info.ElementType) is { } elementInfo:
                foreach (JsonNode? item in array)
                {
                    if (TryRead(item, elementInfo, out object? element))
                    {
                        list.Add(element);
                    }
                }

                value = list;
                return true;

            case JsonTypeInfoKind.Dictionary when node is JsonObject map
                && info.CreateObject?.Invoke() is IDictionary dictionary
                && info.ElementType is not null
                && Context.GetTypeInfo(info.ElementType) is { } entryInfo:
                foreach ((string key, JsonNode? item) in map)
                {
                    if (TryRead(item, entryInfo, out object? entry))
                    {
                        dictionary[key] = entry;
                    }
                }

                value = dictionary;
                return true;

            default:
                return false;
        }
    }

    private static void CollectUnknown(JsonNode? raw, JsonNode? known, string path, List<string> paths)
    {
        switch (raw)
        {
            case JsonObject rawObject when known is JsonObject knownObject:
                foreach ((string name, JsonNode? child) in rawObject)
                {
                    string childPath = path.Length == 0 ? name : $"{path}.{name}";
                    if (TryGetMember(knownObject, name, out JsonNode? knownChild))
                    {
                        CollectUnknown(child, knownChild, childPath, paths);
                    }
                    else
                    {
                        paths.Add(childPath);
                    }
                }

                break;

            case JsonArray rawArray when known is JsonArray knownArray:
                for (int i = 0; i < rawArray.Count && i < knownArray.Count; i++)
                {
                    CollectUnknown(rawArray[i], knownArray[i], $"{path}[{i}]", paths);
                }

                break;
        }
    }

    private static bool TryGetMember(JsonObject obj, string name, out JsonNode? value)
    {
        if (obj.TryGetPropertyValue(name, out value))
        {
            return true;
        }

        foreach ((string key, JsonNode? candidate) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static void RejectDuplicateProperties(string json)
    {
        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(utf8, ReaderOptions);
            var scopes = new Stack<HashSet<string>>();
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
                        // GetString throws on malformed text such as an unpaired UTF-16 surrogate escape.
                        string name = reader.GetString()!;
                        if (scopes.Count > 0 && !scopes.Peek().Add(name))
                        {
                            // The name is file content: keep it out of the message, which may be logged or backed up.
                            throw new SettingsFormatException("Settings file contains a duplicate property.");
                        }

                        break;
                }
            }
        }
        catch (Exception exception) when (IsContentError(exception) && exception is not SettingsFormatException)
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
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
