using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Controller;

/// <summary>Which audio settings a source kind actually uses.</summary>
internal static class AudioRouting
{
    /// <summary>
    /// The capture device to open: the chosen microphone for <see cref="AudioSourceKind.Microphone"/>; otherwise
    /// <see langword="null"/>. System audio always follows the Windows default output (the stored device id is a
    /// microphone id and must never be opened as a render endpoint), and app capture has no device.
    /// </summary>
    public static string? DeviceIdFor(AudioSettings audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        return audio.Source == AudioSourceKind.Microphone && !string.IsNullOrWhiteSpace(audio.DeviceId)
            ? audio.DeviceId
            : null;
    }
}
