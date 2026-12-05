using System.Runtime.InteropServices;

namespace SubFloat.Audio.Windows;

/// <summary>Typed failure categories surfaced by Windows audio capture and enumeration.</summary>
public enum WindowsAudioErrorKind
{
    NoDevice,
    AccessDenied,
    DeviceRemoved,
    UnsupportedFormat,
    DeviceFailure,
}

/// <summary>Base exception for Windows WASAPI audio failures.</summary>
public class WindowsAudioException : Exception
{
    public WindowsAudioException(
        WindowsAudioErrorKind errorKind,
        string message,
        Exception? innerException = null,
        int? hResult = null)
        : base(message, innerException)
    {
        ErrorKind = errorKind;
        if (hResult.HasValue)
        {
            HResult = hResult.Value;
        }
        else if (innerException is not null)
        {
            HResult = innerException.HResult;
        }
    }

    public WindowsAudioErrorKind ErrorKind { get; }
}

/// <summary>No active Windows audio endpoint matched the requested flow or device identifier.</summary>
public sealed class AudioNoDeviceException(string message, Exception? innerException = null, int? hResult = null)
    : WindowsAudioException(WindowsAudioErrorKind.NoDevice, message, innerException, hResult);

/// <summary>Windows denied access to the audio endpoint (for example microphone privacy permissions).</summary>
public sealed class AudioAccessDeniedException(string message, Exception? innerException = null, int? hResult = null)
    : WindowsAudioException(WindowsAudioErrorKind.AccessDenied, message, innerException, hResult);

/// <summary>The active audio endpoint was unplugged, disabled, or invalidated during capture.</summary>
public sealed class AudioDeviceRemovedException(string message, Exception? innerException = null, int? hResult = null)
    : WindowsAudioException(WindowsAudioErrorKind.DeviceRemoved, message, innerException, hResult);

/// <summary>The audio endpoint reported a mix format that cannot be converted into 16 kHz mono float samples.</summary>
public sealed class AudioFormatNotSupportedException(string message, Exception? innerException = null, int? hResult = null)
    : WindowsAudioException(WindowsAudioErrorKind.UnsupportedFormat, message, innerException, hResult);

/// <summary>Maps Windows Core Audio COM HRESULTs and exceptions to typed <see cref="WindowsAudioException"/> errors.</summary>
internal static class WindowsAudioErrorMapper
{
    internal const int EAccessDenied = unchecked((int)0x80070005);
    internal const int ENotFound = unchecked((int)0x80070490);
    internal const int EInvalidArg = unchecked((int)0x80070057);
    internal const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    internal const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    internal const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
    internal const int AudclntEEndpointCreateFailed = unchecked((int)0x8889000F);
    internal const int AudclntEServiceNotRunning = unchecked((int)0x88890010);

    public static bool IsDeviceInvalidated(Exception exception) =>
        exception is AudioDeviceRemovedException
        || (exception is COMException com && com.HResult is AudclntEDeviceInvalidated or AudclntEEndpointCreateFailed);

    public static bool IsAccessDenied(Exception exception) =>
        exception is AudioAccessDeniedException or UnauthorizedAccessException
        || (exception is COMException com && com.HResult == EAccessDenied);

    public static bool IsNotFound(Exception exception) =>
        exception is AudioNoDeviceException
        || (exception is COMException com && com.HResult == ENotFound);

    public static WindowsAudioException Map(Exception exception, string context)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is WindowsAudioException existing)
        {
            return existing;
        }

        if (exception is UnauthorizedAccessException)
        {
            return new AudioAccessDeniedException(
                $"{context}: audio endpoint access was denied.",
                exception,
                EAccessDenied);
        }

        if (exception is COMException com)
        {
            return com.HResult switch
            {
                EAccessDenied => new AudioAccessDeniedException(
                    $"{context}: audio endpoint access was denied.",
                    com,
                    com.HResult),
                ENotFound => new AudioNoDeviceException(
                    $"{context}: no matching active audio endpoint was found.",
                    com,
                    com.HResult),
                AudclntEDeviceInvalidated or AudclntEEndpointCreateFailed => new AudioDeviceRemovedException(
                    $"{context}: the audio endpoint was removed or invalidated.",
                    com,
                    com.HResult),
                AudclntEUnsupportedFormat => new AudioFormatNotSupportedException(
                    $"{context}: the audio endpoint format is not supported.",
                    com,
                    com.HResult),
                AudclntEServiceNotRunning => new WindowsAudioException(
                    WindowsAudioErrorKind.DeviceFailure,
                    $"{context}: the Windows Audio service is not running.",
                    com,
                    com.HResult),
                AudclntEDeviceInUse => new WindowsAudioException(
                    WindowsAudioErrorKind.DeviceFailure,
                    $"{context}: the audio endpoint is in exclusive use by another application.",
                    com,
                    com.HResult),
                _ => new WindowsAudioException(
                    WindowsAudioErrorKind.DeviceFailure,
                    $"{context}: Windows audio failed (HRESULT 0x{com.HResult:X8}).",
                    com,
                    com.HResult),
            };
        }

        return new WindowsAudioException(
            WindowsAudioErrorKind.DeviceFailure,
            $"{context}: unexpected audio capture failure.",
            exception);
    }
}
