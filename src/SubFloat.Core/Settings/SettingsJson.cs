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
    private static readonly SettingsJsonContext Context = new(new JsonSerializerOptions(SettingsJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>Parser options: hand-edited files may contain comments and trailing commas.</summary>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string Serialize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(settings, Context.AppSettings);
    }

    /// <summary>Parses and binds a document as-is (no migration, no validation).</summary>
    /// <exception cref="SettingsFormatException">The text is not a settings object.</exception>
    public static AppSettings Deserialize(string json) => Bind(Parse(json));

    /// <summary>Parses the text into a JSON object (the shape migrations work on).</summary>
    /// <exception cref="SettingsFormatException">The text is not valid JSON or not an object.</exception>
    public static JsonObject Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, documentOptions: DocumentOptions);
        }
        catch (JsonException exception)
        {
            throw new SettingsFormatException("Settings file is not valid JSON.", exception);
        }

        return node as JsonObject ?? throw new SettingsFormatException("Settings file is not a JSON object.");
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
