using System.Text.Json.Nodes;

namespace SubFloat.Core.Settings;

/// <summary>
/// v0 is the flat, unversioned layout of the pre-release prototype (for example <c>"fontSize": 28</c> at the root).
/// v1 groups members into sections. A member already present in its v1 section wins over the flat one.
/// Flat members this step does not know stay at the root as unknown members, which binding then drops (see <see cref="SettingsJson"/>).
/// </summary>
public sealed class SettingsV0ToV1Migration : ISettingsMigration
{
    private static readonly (string Flat, string Section, string Member)[] Moves =
    [
        ("uiLanguage", "ui", "language"),
        ("theme", "ui", "theme"),
        ("captionMode", "captions", "mode"),
        ("fontSize", "captions", "fontSize"),
        ("plateOpacity", "captions", "plateOpacity"),
        ("overlayLocked", "overlay", "locked"),
        ("sourceLanguage", "languages", "source"),
        ("targetLanguage", "languages", "target"),
        ("asrModel", "asr", "modelId"),
        ("historyDays", "history", "retentionDays"),
    ];

    public int FromVersion => 0;

    public void Apply(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        foreach ((string flat, string sectionName, string member) in Moves)
        {
            if (!root.TryGetPropertyValue(flat, out JsonNode? value))
            {
                continue;
            }

            root.Remove(flat);
            JsonObject section = GetOrAddSection(root, sectionName);
            if (!section.ContainsKey(member))
            {
                section[member] = value;
            }
        }
    }

    private static JsonObject GetOrAddSection(JsonObject root, string name)
    {
        switch (root[name])
        {
            case JsonObject section:
                return section;
            case null:
                var created = new JsonObject(SettingsJson.NodeOptions);
                root[name] = created;
                return created;
            default:
                throw new SettingsFormatException($"Settings section '{name}' is not an object.");
        }
    }
}
