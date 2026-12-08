using System.Net;

namespace SubFloat.Core.Catalog;

/// <summary>Lifecycle phase reported during a model download.</summary>
public enum ModelDownloadPhase
{
    Starting,
    Downloading,
    Verifying,
    Completed,
}

/// <summary>
/// Allocation-free progress snapshot for an active model download.
/// Speed is exponentially smoothed and updates are throttled to avoid UI flooding.
/// During <see cref="ModelDownloadPhase.Verifying"/> of a file already on disk, <see cref="BytesDownloaded"/> counts the
/// bytes hashed so far (from 0 to <see cref="TotalBytes"/>) and <see cref="BytesPerSecond"/> is 0.
/// </summary>
public readonly record struct ModelDownloadProgress(
    string ModelId,
    ModelDownloadPhase Phase,
    long BytesDownloaded,
    long TotalBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedRemaining)
{
    public double Fraction => TotalBytes > 0
        ? Math.Clamp((double)BytesDownloaded / TotalBytes, 0.0, 1.0)
        : 0.0;
}

/// <summary>Categorized failure reason surfaced by <see cref="ModelDownloader"/>.</summary>
public enum ModelDownloadErrorKind
{
    LicenceNotAccepted,
    InsufficientDiskSpace,
    InsecureUrl,
    TooManyRedirects,
    HttpError,
    NetworkError,
    Timeout,
    SizeMismatch,
    HashMismatch,

    /// <summary>The volume ran out of space while writing the <c>.part</c> file; the partial file is kept for a later resume.</summary>
    DiskFull,

    /// <summary>
    /// The verified <c>.part</c> file could not be renamed to the final model path after bounded retries
    /// (typically another process holds the file). The verified <c>.part</c> file is kept, so a retry installs it without downloading.
    /// </summary>
    InstallFailed,

    /// <summary>A local file-system operation (create, read, write, delete) failed for a reason other than a full disk.</summary>
    FileSystemError,

    /// <summary>The catalog entry is explicitly marked unpublished and has no hosted files to download yet.</summary>
    NotPublished,

    /// <summary>The downloaded model archive was corrupt, violated extraction safety limits, or missed expected files.</summary>
    ArchiveError,
}

/// <summary>Typed exception describing why a model download could not complete.</summary>
public sealed class ModelDownloadException : Exception
{
    public ModelDownloadException(
        ModelDownloadErrorKind kind,
        string modelId,
        string message,
        HttpStatusCode? statusCode = null,
        long? expectedBytes = null,
        long? actualBytes = null,
        long? requiredBytes = null,
        long? availableBytes = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ModelId = modelId;
        StatusCode = statusCode;
        ExpectedBytes = expectedBytes;
        ActualBytes = actualBytes;
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }

    public ModelDownloadErrorKind Kind { get; }

    public string ModelId { get; }

    public HttpStatusCode? StatusCode { get; }

    public long? ExpectedBytes { get; }

    public long? ActualBytes { get; }

    public long? RequiredBytes { get; }

    public long? AvailableBytes { get; }
}

/// <summary>
/// Bounded configuration for <see cref="ModelDownloader"/>.
/// Bounds:
/// <list type="bullet">
/// <item>Copy buffer: fixed 80 KiB (<see cref="ModelDownloader.CopyBufferSizeBytes"/>) rented from <see cref="System.Buffers.ArrayPool{T}"/>.</item>
/// <item><see cref="MaxRedirects"/>: default 5, clamped to [0, 10].</item>
/// <item><see cref="MaxRetries"/>: default 3 consecutive failures without progress, clamped to [0, 10].</item>
/// <item><see cref="MaxTotalAttempts"/>: default 16 hard ceiling on total HTTP attempts per download call, clamped to [1, 32].</item>
/// <item><see cref="ProgressReportInterval"/>: default 100 ms throttle to prevent UI flooding.</item>
/// <item><see cref="DiskSpaceMarginBytes"/>: default 16 MiB headroom above remaining model bytes.</item>
/// </list>
/// </summary>
public sealed record ModelDownloaderOptions
{
    /// <summary>Maximum HTTPS redirects followed per HTTP attempt (default 5, range 0–10).</summary>
    public int MaxRedirects { get; init; } = 5;

    /// <summary>Maximum consecutive failed attempts without forward progress (default 3, range 0–10).</summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>Hard upper bound on total HTTP attempts for a single download call, even with partial progress (default 16, range 1–32).</summary>
    public int MaxTotalAttempts { get; init; } = 16;

    /// <summary>Base exponential backoff delay for retryable errors (default 1 s).</summary>
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Upper cap on exponential backoff and <c>Retry-After</c> waits (default 16 s).</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(16);

    /// <summary>Per-request header and per-chunk read inactivity timeout (default 30 s).</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Minimum elapsed time between consecutive <see cref="ModelDownloadPhase.Downloading"/> progress reports (default 100 ms).</summary>
    public TimeSpan ProgressReportInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Additional free disk space headroom required beyond the remaining bytes to write (default 16 MiB).</summary>
    public long DiskSpaceMarginBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Exponential moving average smoothing factor for transfer speed (default 0.3, range (0, 1]).</summary>
    public double SpeedSmoothingAlpha { get; init; } = 0.3;

    internal ModelDownloaderOptions Normalize()
    {
        int maxRedirects = Math.Clamp(MaxRedirects, 0, 10);
        int maxRetries = Math.Clamp(MaxRetries, 0, 10);
        int maxTotalAttempts = Math.Clamp(Math.Max(MaxTotalAttempts, maxRetries + 1), 1, 32);
        TimeSpan initialDelay = InitialRetryDelay < TimeSpan.Zero ? TimeSpan.Zero : InitialRetryDelay;
        TimeSpan maxDelay = MaxRetryDelay < initialDelay ? initialDelay : MaxRetryDelay;
        TimeSpan readTimeout = ReadTimeout <= TimeSpan.Zero && ReadTimeout != Timeout.InfiniteTimeSpan
            ? TimeSpan.FromSeconds(30)
            : ReadTimeout;
        TimeSpan reportInterval = ProgressReportInterval < TimeSpan.Zero ? TimeSpan.Zero : ProgressReportInterval;
        long margin = DiskSpaceMarginBytes < 0 ? 0 : DiskSpaceMarginBytes;
        double alpha = double.IsFinite(SpeedSmoothingAlpha) && SpeedSmoothingAlpha > 0 && SpeedSmoothingAlpha <= 1.0
            ? SpeedSmoothingAlpha
            : 0.3;

        return new ModelDownloaderOptions
        {
            MaxRedirects = maxRedirects,
            MaxRetries = maxRetries,
            MaxTotalAttempts = maxTotalAttempts,
            InitialRetryDelay = initialDelay,
            MaxRetryDelay = maxDelay,
            ReadTimeout = readTimeout,
            ProgressReportInterval = reportInterval,
            DiskSpaceMarginBytes = margin,
            SpeedSmoothingAlpha = alpha,
        };
    }
}
