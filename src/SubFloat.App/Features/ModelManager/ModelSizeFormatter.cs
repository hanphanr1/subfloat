using System.Globalization;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.ModelManager;

/// <summary>
/// Culture-aware tabular formatters for model byte sizes, transfer speeds, percentages, and ETAs.
/// Designed to render inside fixed-width containers with <c>Typography.NumeralAlignment="Tabular"</c>
/// so live download updates cause zero horizontal layout shift in both Vietnamese and English.
/// </summary>
public static class ModelSizeFormatter
{
    public const string ResourceArea = "ModelManager";

    private static readonly TimeSpan MaxDisplayEta = TimeSpan.FromHours(99);

    public static string FormatBytes(long bytes, CultureInfo? culture = null)
    {
        CultureInfo fmt = culture ?? CultureInfo.InvariantCulture;
        double clamped = Math.Max(0, bytes);

        if (clamped >= 1_000_000_000.0)
        {
            return string.Format(fmt, "{0:0.00} GB", clamped / 1_000_000_000.0);
        }

        if (clamped >= 1_000_000.0)
        {
            return string.Format(fmt, "{0:0.0} MB", clamped / 1_000_000.0);
        }

        if (clamped >= 1_000.0)
        {
            return string.Format(fmt, "{0:0} KB", clamped / 1_000.0);
        }

        return string.Format(fmt, "{0:0} B", clamped);
    }

    public static string FormatSizeOrUnavailable(ModelCatalogEntry entry, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localizer);

        if (!entry.IsPublished || entry.TotalBytes <= 0)
        {
            return localizer[ResourceArea, "Size_Unavailable"];
        }

        return FormatBytes(entry.TotalBytes, localizer.CurrentCulture);
    }

    public static string FormatBytesProgress(long downloaded, long total, CultureInfo? culture = null)
    {
        CultureInfo fmt = culture ?? CultureInfo.InvariantCulture;
        string done = FormatBytes(downloaded, fmt);
        if (total <= 0)
        {
            return done;
        }

        return $"{done} / {FormatBytes(total, fmt)}";
    }

    public static string FormatSpeed(double bytesPerSecond, CultureInfo? culture = null)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond <= 0)
        {
            return string.Empty;
        }

        return FormatBytes((long)Math.Round(bytesPerSecond), culture) + "/s";
    }

    public static string FormatPercent(double fraction, CultureInfo? culture = null)
    {
        CultureInfo fmt = culture ?? CultureInfo.InvariantCulture;
        double clamped = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        int whole = (int)Math.Round(clamped * 100.0, MidpointRounding.AwayFromZero);
        return string.Format(fmt, "{0}%", whole);
    }

    public static string FormatEta(TimeSpan? estimatedRemaining, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        if (estimatedRemaining is null || estimatedRemaining.Value <= TimeSpan.Zero || estimatedRemaining.Value > MaxDisplayEta)
        {
            return string.Empty;
        }

        TimeSpan eta = estimatedRemaining.Value;
        int totalSeconds = Math.Max(1, (int)Math.Ceiling(eta.TotalSeconds));
        if (totalSeconds < 60)
        {
            return localizer.Format(ResourceArea, "Progress_EtaSeconds", totalSeconds);
        }

        int totalMinutes = totalSeconds / 60;
        int remSeconds = totalSeconds % 60;
        if (totalMinutes < 60)
        {
            return localizer.Format(ResourceArea, "Progress_EtaMinutes", totalMinutes, remSeconds);
        }

        int hours = totalMinutes / 60;
        int remMinutes = totalMinutes % 60;
        return localizer.Format(ResourceArea, "Progress_EtaHours", hours, remMinutes);
    }

    public static string FormatSpeedAndEta(double bytesPerSecond, TimeSpan? estimatedRemaining, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string speed = FormatSpeed(bytesPerSecond, localizer.CurrentCulture);
        string eta = FormatEta(estimatedRemaining, localizer);

        if (speed.Length > 0 && eta.Length > 0)
        {
            return localizer.Format(ResourceArea, "Progress_SpeedAndEta", speed, eta);
        }

        return speed.Length > 0 ? speed : eta;
    }

    public static string FormatDownloadError(ModelDownloadException error, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(localizer);

        return error.Kind switch
        {
            ModelDownloadErrorKind.HashMismatch => localizer[ResourceArea, "Error_HashMismatch"],
            ModelDownloadErrorKind.ArchiveError => localizer[ResourceArea, "Error_Archive"],
            ModelDownloadErrorKind.SizeMismatch => localizer[ResourceArea, "Error_SizeMismatch"],
            ModelDownloadErrorKind.DiskFull or ModelDownloadErrorKind.InsufficientDiskSpace when
                error.RequiredBytes is > 0 && error.AvailableBytes is >= 0 =>
                    localizer.Format(
                        ResourceArea,
                        "Error_DiskFullWithSizes",
                        FormatBytes(error.RequiredBytes.Value, localizer.CurrentCulture),
                        FormatBytes(error.AvailableBytes.Value, localizer.CurrentCulture)),
            ModelDownloadErrorKind.DiskFull or ModelDownloadErrorKind.InsufficientDiskSpace =>
                localizer[ResourceArea, "Error_DiskFull"],
            ModelDownloadErrorKind.Timeout => localizer[ResourceArea, "Error_Timeout"],
            ModelDownloadErrorKind.HttpError or ModelDownloadErrorKind.TooManyRedirects or ModelDownloadErrorKind.InsecureUrl =>
                localizer[ResourceArea, "Error_Http"],
            ModelDownloadErrorKind.FileSystemError or ModelDownloadErrorKind.InstallFailed =>
                localizer[ResourceArea, "Error_FileSystem"],
            ModelDownloadErrorKind.LicenceNotAccepted => localizer[ResourceArea, "Error_LicenceRequired"],
            ModelDownloadErrorKind.NotPublished => localizer[ResourceArea, "Detail_NotPublished"],
            _ => localizer[ResourceArea, "Error_Network"],
        };
    }

    public static string GetModelDescription(ModelCatalogEntry entry, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localizer);

        string key = entry.Id.ToLowerInvariant() switch
        {
            "whisper-tiny" => "ModelDesc_WhisperTiny",
            "whisper-base" => "ModelDesc_WhisperBase",
            "whisper-small-q5_1" => "ModelDesc_WhisperSmallQ5",
            "whisper-small-q8_0" => "ModelDesc_WhisperSmallQ8",
            "whisper-small" => "ModelDesc_WhisperSmall",
            "whisper-large-v3-turbo-q5" => "ModelDesc_WhisperLargeTurbo",
            AsrModelAdvisor.StreamingEnglish => "ModelDesc_StreamingEnglish",
            AsrModelAdvisor.StreamingEnglishLight => "ModelDesc_StreamingEnglishLight",
            AsrModelAdvisor.OnlinePunctuationEnglish => "ModelDesc_PunctuationEnglish",
            "opus-mt-en-vi" => "ModelDesc_OpusEnVi",
            "opus-mt-vi-en" => "ModelDesc_OpusViEn",
            "opus-mt-ja-en" => "ModelDesc_OpusJaEn",
            "opus-mt-ko-en" => "ModelDesc_OpusKoEn",
            "opus-mt-zh-en" => "ModelDesc_OpusZhEn",
            "qwen2.5-1.5b-instruct-q4km" => "ModelDesc_Qwen15B",
            "qwen3-4b-q4km" => "ModelDesc_Qwen4B",
            _ => entry.Role switch
            {
                ModelRole.Asr => "ModelDesc_GenericAsr",
                ModelRole.Punctuation => "ModelDesc_GenericPunctuation",
                _ => "ModelDesc_GenericTranslation",
            },
        };

        return localizer[ResourceArea, key];
    }
}
