using System.Text.Json;
using System.Text.Json.Nodes;

namespace SubFloat.Core.Settings;

/// <summary>One schema step: rewrites a document of <see cref="FromVersion"/> into the shape of <c>FromVersion + 1</c>.</summary>
public interface ISettingsMigration
{
    int FromVersion { get; }

    /// <summary>Edits the document in place. The migrator writes the new <c>schemaVersion</c>.</summary>
    void Apply(JsonObject root);
}

/// <param name="FromVersion">Schema version the document had.</param>
/// <param name="ToVersion">Schema version it has now.</param>
/// <param name="IsFromNewerVersion">Written by a newer build; read as-is, never downgraded.</param>
public readonly record struct SettingsMigration(int FromVersion, int ToVersion, bool IsFromNewerVersion)
{
    public bool Changed => ToVersion != FromVersion;
}

/// <summary>
/// Upgrades a settings document step by step, keyed by its <c>schemaVersion</c> (missing = 0).
/// Steps run on the raw JSON before binding, so renamed or moved members are not lost.
/// </summary>
public sealed class SettingsMigrator
{
    private const string VersionProperty = "schemaVersion";
    private readonly ISettingsMigration[] _steps;

    /// <param name="currentVersion">Version the chain ends at.</param>
    /// <param name="migrations">Exactly one step for each version from 0 to <paramref name="currentVersion"/> − 1.</param>
    public SettingsMigrator(int currentVersion, IEnumerable<ISettingsMigration> migrations)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentVersion);
        ArgumentNullException.ThrowIfNull(migrations);

        _steps = new ISettingsMigration[currentVersion];
        foreach (ISettingsMigration migration in migrations)
        {
            int from = migration.FromVersion;
            if (from < 0 || from >= currentVersion)
            {
                throw new ArgumentException($"Migration from version {from} is outside 0..{currentVersion - 1}.", nameof(migrations));
            }

            if (_steps[from] is not null)
            {
                throw new ArgumentException($"Two migrations start at version {from}.", nameof(migrations));
            }

            _steps[from] = migration;
        }

        int missing = Array.IndexOf(_steps, null);
        if (missing >= 0)
        {
            throw new ArgumentException($"No migration starts at version {missing}.", nameof(migrations));
        }

        CurrentVersion = currentVersion;
    }

    /// <summary>The chain this build ships.</summary>
    public static SettingsMigrator Default { get; } = new(AppSettings.CurrentSchemaVersion, [new SettingsV0ToV1Migration()]);

    public int CurrentVersion { get; }

    /// <summary>Upgrades <paramref name="root"/> in place to <see cref="CurrentVersion"/>.</summary>
    /// <exception cref="SettingsFormatException">The schema version is unreadable or a step met an impossible shape.</exception>
    public SettingsMigration Migrate(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        int from = ReadVersion(root);
        if (from >= CurrentVersion)
        {
            return new SettingsMigration(from, from, from > CurrentVersion);
        }

        for (int version = from; version < CurrentVersion; version++)
        {
            _steps[version].Apply(root);
            SetVersion(root, version + 1);
        }

        return new SettingsMigration(from, CurrentVersion, false);
    }

    private static int ReadVersion(JsonObject root)
    {
        if (!TryFindPropertyIgnoreCase(root, VersionProperty, out _, out JsonNode? node))
        {
            return 0;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out int version) && version >= 0)
        {
            return version;
        }

        throw new SettingsFormatException("Settings schemaVersion is not a non-negative integer.");
    }

    private static void SetVersion(JsonObject root, int version)
    {
        while (TryFindPropertyIgnoreCase(root, VersionProperty, out string? existingKey, out _))
        {
            root.Remove(existingKey!);
        }

        root[VersionProperty] = version;
    }

    private static bool TryFindPropertyIgnoreCase(JsonObject obj, string name, out string? actualKey, out JsonNode? value)
    {
        foreach (KeyValuePair<string, JsonNode?> pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = pair.Key;
                value = pair.Value;
                return true;
            }
        }

        actualKey = null;
        value = null;
        return false;
    }
}
