namespace SubFloat.Core.Settings;

/// <summary>A settings document that is not valid JSON or does not have the settings shape.</summary>
public sealed class SettingsFormatException(string message, Exception? innerException = null)
    : FormatException(message, innerException);
