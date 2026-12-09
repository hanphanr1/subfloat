using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Controller;

/// <summary>The rows of the SPEC §5.3 state table, plus <see cref="Off"/> (subtitles switched off, models present).</summary>
public enum AppStatus
{
    /// <summary>Subtitles are off. No model is loaded and nothing is captured.</summary>
    Off,

    /// <summary>The speech model is missing: the setup window leads the way.</summary>
    SetupRequired,

    /// <summary>The speech model is downloading; captions start when it is verified.</summary>
    Downloading,

    /// <summary>Models are loading into memory.</summary>
    Loading,

    /// <summary>Speech is being captioned.</summary>
    Listening,

    /// <summary>Captions are on and the audio is quiet.</summary>
    Silence,

    /// <summary>Capture and decoding are paused; the session resumes where it was.</summary>
    Paused,

    /// <summary>Captions continue, but decoding is slower than real time: a smaller model is suggested.</summary>
    Slow,

    /// <summary>Something stopped captions; <see cref="AppState.Issue"/> says what and how to fix it.</summary>
    Error,
}

/// <summary>
/// Why a state needs attention. Every code has vi + en copy in the <c>States</c> resource area and exactly one
/// <see cref="AppFixAction"/> (see <see cref="AppIssue.For"/>).
/// </summary>
public enum AppIssueCode
{
    /// <summary>The speech model is not on this PC yet.</summary>
    ModelMissing,

    /// <summary>The model file failed its size or load check.</summary>
    ModelCorrupt,

    /// <summary>The model could not be loaded for another reason (runtime missing, out of memory).</summary>
    ModelLoadFailed,

    /// <summary>A model download stopped (network, server, verification).</summary>
    DownloadFailed,

    /// <summary>The disk is too full for the model download.</summary>
    DiskFull,

    /// <summary>The audio device is gone or there is none.</summary>
    AudioDeviceLost,

    /// <summary>Windows privacy settings block microphone access.</summary>
    AudioAccessDenied,

    /// <summary>Capturing a single app needs a newer Windows build.</summary>
    AppCaptureUnsupported,

    /// <summary>The chosen app runs as administrator, so its audio cannot be captured.</summary>
    AppCaptureBlocked,

    /// <summary>The audio source finished (the app closed, or the file ended).</summary>
    SourceEnded,

    /// <summary>The audio file is missing, unreadable or not a supported WAVE file.</summary>
    FileUnreadable,

    /// <summary>A decode failed; the next caption clears it.</summary>
    TranscriptionFailed,

    /// <summary>History could not be written; captions continue.</summary>
    HistoryUnavailable,

    /// <summary>Decoding is slower than real time.</summary>
    SlowDecoding,

    /// <summary>The translation model for this language pair is not downloaded.</summary>
    TranslationModelMissing,

    /// <summary>The on-device translator failed or stalled.</summary>
    TranslationFailed,

    /// <summary>A translation was rejected by the output checks; that line shows the source only.</summary>
    TranslationRejected,

    /// <summary>The translation endpoint refused, timed out or is unreachable.</summary>
    EndpointUnreachable,
}

/// <summary>
/// The one primary fix of an issue. The controller runs the ones it owns through
/// <see cref="AppController.ExecuteFixAsync"/>; the others are navigation handled by the window that shows the issue.
/// </summary>
public enum AppFixAction
{
    OpenSetup,
    DownloadModel,
    RedownloadModel,
    RetryDownload,
    FreeDiskSpace,
    Retry,
    ChooseAudioSource,
    OpenPrivacySettings,
    OpenHistorySettings,
    OpenTranslationSettings,
    TestConnection,
    UseSmallerModel,
}

/// <summary>An issue and its fix. Carries ids only: never transcript text, paths or exception messages.</summary>
/// <param name="ModelId">Catalog id the fix acts on (the model to download or switch to), when there is one.</param>
public sealed record AppIssue(AppIssueCode Code, AppFixAction Fix, string? ModelId = null)
{
    /// <summary>The issue with its canonical fix.</summary>
    public static AppIssue For(AppIssueCode code, string? modelId = null) => new(code, FixFor(code), modelId);

    /// <summary>The canonical fix action of each code (SPEC §5.3: one primary fix per state).</summary>
    public static AppFixAction FixFor(AppIssueCode code) => code switch
    {
        AppIssueCode.ModelMissing => AppFixAction.OpenSetup,
        AppIssueCode.ModelCorrupt => AppFixAction.RedownloadModel,
        AppIssueCode.ModelLoadFailed => AppFixAction.Retry,
        AppIssueCode.DownloadFailed => AppFixAction.RetryDownload,
        AppIssueCode.DiskFull => AppFixAction.FreeDiskSpace,
        AppIssueCode.AudioDeviceLost => AppFixAction.ChooseAudioSource,
        AppIssueCode.AudioAccessDenied => AppFixAction.OpenPrivacySettings,
        AppIssueCode.AppCaptureUnsupported => AppFixAction.ChooseAudioSource,
        AppIssueCode.AppCaptureBlocked => AppFixAction.ChooseAudioSource,
        AppIssueCode.SourceEnded => AppFixAction.ChooseAudioSource,
        AppIssueCode.FileUnreadable => AppFixAction.ChooseAudioSource,
        AppIssueCode.TranscriptionFailed => AppFixAction.Retry,
        AppIssueCode.HistoryUnavailable => AppFixAction.OpenHistorySettings,
        AppIssueCode.SlowDecoding => AppFixAction.UseSmallerModel,
        AppIssueCode.TranslationModelMissing => AppFixAction.DownloadModel,
        AppIssueCode.TranslationFailed => AppFixAction.Retry,
        AppIssueCode.TranslationRejected => AppFixAction.OpenTranslationSettings,
        AppIssueCode.EndpointUnreachable => AppFixAction.TestConnection,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}

/// <summary>Progress of the model download the controller runs (SPEC §5.3 Downloading row).</summary>
/// <param name="ModelId">Catalog id of the model being downloaded now.</param>
/// <param name="Index">1-based position of <paramref name="ModelId"/> in this download batch.</param>
/// <param name="Count">Number of models in the batch.</param>
public sealed record DownloadStatus(
    string ModelId,
    int Index,
    int Count,
    ModelDownloadPhase Phase,
    long BytesDownloaded,
    long TotalBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedRemaining)
{
    public bool IsVerifying => Phase == ModelDownloadPhase.Verifying;

    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesDownloaded / TotalBytes, 0.0, 1.0) : 0.0;
}

/// <summary>
/// One immutable snapshot of the app state. <see cref="Version"/> increases with every published snapshot, so a
/// subscriber that receives snapshots on another thread (or out of order) keeps the highest one.
/// </summary>
/// <param name="Issue">What needs attention: the error (<see cref="AppStatus.Error"/>), the setup reason, the slow hint, or a notice such as a finished source.</param>
/// <param name="TranslationIssue">The "translation unavailable" badge: captions show the source line only.</param>
/// <param name="Download">The download in progress, also while captions run (translation packs download in the background).</param>
/// <param name="OfflineTranslation">The current captions session translates with the offline model and no online key is saved.</param>
public sealed record AppState(
    long Version,
    AppStatus Status,
    AppIssue? Issue,
    AppIssue? TranslationIssue,
    DownloadStatus? Download,
    CaptionMode Mode,
    bool OverlayVisible,
    bool OverlayLocked,
    bool OfflineTranslation = false)
{
    /// <summary>True while captions run (listening, silent, slow) or are paused.</summary>
    public bool IsActive => Status is AppStatus.Listening or AppStatus.Silence or AppStatus.Slow or AppStatus.Paused;

    /// <summary>Suggest an online key: captions translate offline right now and the mode shows the translation.</summary>
    public bool ShowsOfflineHint => OfflineTranslation && IsActive && Mode != CaptionMode.Source;

    /// <summary>Overlay visibility per SPEC §5.3: hidden without captions, shown for loading, captions and errors.</summary>
    public bool OverlayShown => OverlayVisible && Status is not (AppStatus.Off or AppStatus.SetupRequired or AppStatus.Downloading);
}
