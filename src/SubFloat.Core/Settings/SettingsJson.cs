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

    /// <summary>
    /// Parses the text into a case-insensitive JSON object. Repeated overlay placement ids keep the last entry.
    /// </summary>
    /// <exception cref="SettingsFormatException">The text is not a valid settings object.</exception>
    public static JsonObject Parse(string json) => ParseDocument(json, buildRoot: true).Root!;

    // Save-side inspection checks syntax and schema without building an object to bind.
    internal static (JsonObject? Root, int? Version, bool PlacementsNormalized) ParseDocument(string json, bool buildRoot)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            (int? version, Range? duplicatePlacements) = InspectDocument(utf8);
            if (!buildRoot)
            {
                return (null, version, false);
            }

            var root = (JsonObject)JsonNode.Parse(utf8, nodeOptions: NodeOptions, documentOptions: DocumentOptions)!;
            if (duplicatePlacements is { } range)
            {
                var placements = new JsonObject(NodeOptions);
                using JsonDocument map = JsonDocument.Parse(utf8.AsMemory(range), DocumentOptions);
                foreach (JsonProperty entry in map.RootElement.EnumerateObject())
                {
                    placements[entry.Name] = JsonNode.Parse(entry.Value.GetRawText(), NodeOptions, DocumentOptions);
                }

                ((JsonObject)root["overlay"]!)["placements"] = placements;
            }

            return (root, version, duplicatePlacements.HasValue);
        }
        catch (Exception exception) when (IsContentError(exception) && exception is not SettingsFormatException)
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
        }
    }

    /// <summary>Binds the typed members strictly: a member of the wrong JSON type fails the whole document.</summary>
    /// <exception cref="SettingsFormatException">A member has the wrong JSON type or unreadable text.</exception>
    public static AppSettings Bind(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            AppSettings bound = root.Deserialize(Context.AppSettings)
                ?? throw new SettingsFormatException("Settings file is empty.");
            ApplyLegacyCaptionBackgroundDefault(root, bound);
            return bound;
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
            if (TryRead(root, Context.AppSettings, out object? value) && value is AppSettings settings)
            {
                ApplyLegacyCaptionBackgroundDefault(root, settings);
                return settings;
            }

            return new AppSettings();
        }
        catch (Exception exception) when (IsContentError(exception))
        {
            return new AppSettings();
        }
    }

    private static void ApplyLegacyCaptionBackgroundDefault(JsonObject root, AppSettings settings)
    {
        if (settings.Captions is null
            || !TryGetMember(root, "captions", out JsonNode? captionsNode)
            || captionsNode is not JsonObject captionsObj
            || TryGetMember(captionsObj, "backgroundMode", out _))
        {
            return;
        }

        if (TryGetMember(captionsObj, "plateOpacity", out _) && settings.Captions.PlateOpacity == 0.0)
        {
            settings.Captions.BackgroundMode = OverlayBackgroundMode.None;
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

    private static (int? Version, Range? DuplicatePlacements) InspectDocument(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, ReaderOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new SettingsFormatException("Settings file is not a JSON object.");
        }

        var scopes = new Stack<HashSet<string>>();
        string? member = null;
        int? version = 0; // Versionless legacy object.
        bool inOverlay = false;
        bool inPlacements = false;
        int placementsStart = 0;
        bool duplicatePlacements = false;
        Range? placementsRange = null;
        do
        {
            if (reader.CurrentDepth == 1 && string.Equals(member, VersionProperty, StringComparison.OrdinalIgnoreCase))
            {
                version = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) && number >= 0
                    ? number
                    : null;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    scopes.Push(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    if (reader.CurrentDepth == 1)
                    {
                        inOverlay = string.Equals(member, "overlay", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (inOverlay && reader.CurrentDepth == 2
                        && string.Equals(member, "placements", StringComparison.OrdinalIgnoreCase))
                    {
                        inPlacements = true;
                        placementsStart = (int)reader.TokenStartIndex;
                    }

                    break;
                case JsonTokenType.EndObject:
                    scopes.Pop();
                    if (reader.CurrentDepth == 1)
                    {
                        inOverlay = false;
                    }
                    else if (inPlacements && reader.CurrentDepth == 2)
                    {
                        inPlacements = false;
                        if (duplicatePlacements)
                        {
                            placementsRange = placementsStart..(int)reader.BytesConsumed;
                        }
                    }

                    break;
                case JsonTokenType.PropertyName:
                    // GetString rejects malformed surrogate escapes. Property names stay out of error messages.
                    member = reader.GetString()!;
                    if (!scopes.Peek().Add(member))
                    {
                        if (!inPlacements || reader.CurrentDepth != 3)
                        {
                            throw new SettingsFormatException("Settings file contains a duplicate property.");
                        }

                        duplicatePlacements = true;
                    }

                    continue;
                case JsonTokenType.String when reader.ValueIsEscaped:
                    // Validate these even if binding would later ignore the member.
                    _ = reader.GetString();
                    break;
            }

            member = null;
        }
        while (reader.Read());

        return (version, placementsRange);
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
