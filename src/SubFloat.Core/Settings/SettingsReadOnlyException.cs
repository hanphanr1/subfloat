namespace SubFloat.Core.Settings;

/// <summary>
/// The settings file on disk was written by a newer build (its <c>schemaVersion</c> is above this build's), so this
/// build only reads it and refuses to replace it. It is an <see cref="IOException"/>: a scheduled save that meets it is
/// reported through <see cref="SettingsStore.SaveFailed"/> and stays pending.
/// </summary>
public sealed class SettingsReadOnlyException(int fileSchemaVersion, int currentSchemaVersion)
    : IOException($"settings.json has schema {fileSchemaVersion}, newer than this build's {currentSchemaVersion}; it is read-only.")
{
    public int FileSchemaVersion { get; } = fileSchemaVersion;

    public int CurrentSchemaVersion { get; } = currentSchemaVersion;
}
