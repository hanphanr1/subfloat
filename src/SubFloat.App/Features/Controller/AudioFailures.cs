using System.IO;
using SubFloat.Core.Audio;

namespace SubFloat.App.Features.Controller;

/// <summary>Platform-neutral mapping of capture failures to designed states (files and typed controller failures).</summary>
public static class AudioFailures
{
    public static AppIssueCode Classify(Exception failure) => failure switch
    {
        ControllerIssueException typed => typed.Code,
        WavFormatException or FileNotFoundException or DirectoryNotFoundException => AppIssueCode.FileUnreadable,
        UnauthorizedAccessException => AppIssueCode.FileUnreadable,
        _ => AppIssueCode.AudioDeviceLost,
    };
}
