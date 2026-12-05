namespace SubFloat.Core.Settings;

/// <summary>
/// The existing settings file has a newer schema or could not be verified, so it must be preserved.
/// A refused scheduled save is reported once and dropped.
/// </summary>
public sealed class SettingsReadOnlyException : IOException
{
    public SettingsReadOnlyException(int fileSchemaVersion, int currentSchemaVersion)
        : this(fileSchemaVersion, currentSchemaVersion, reason: null)
    {
    }

    internal SettingsReadOnlyException(int? fileSchemaVersion, int currentSchemaVersion, Exception? reason)
        : base(fileSchemaVersion is int version
            ? $"settings.json has schema {version}, newer than this build's {currentSchemaVersion}; it is read-only."
            : "The settings.json schema could not be verified; the file is read-only.", reason)
    {
        FileSchemaVersion = fileSchemaVersion ?? -1;
        CurrentSchemaVersion = currentSchemaVersion;
    }

    /// <summary>The newer schema version, or -1 when the existing schema could not be verified.</summary>
    public int FileSchemaVersion { get; }

    public int CurrentSchemaVersion { get; }
}
