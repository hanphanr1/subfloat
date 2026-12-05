namespace SubFloat.Engines.Transcription;

/// <summary>Categorised failure modes for <see cref="WhisperTranscriber"/>.</summary>
public enum WhisperTranscriptionErrorKind
{
    None = 0,
    InvalidConfiguration,
    ModelNotFound,
    ModelLoadFailed,
    ModelNotLoaded,
    UnsupportedAudio,
    RuntimeUnavailable,
    ProcessingFailed,
}

/// <summary>
/// Typed failure raised by <see cref="WhisperTranscriber"/>.
/// Messages and <see cref="ToString"/> never include transcript text.
/// </summary>
public sealed class WhisperTranscriptionException : Exception
{
    public WhisperTranscriptionException(
        WhisperTranscriptionErrorKind errorKind,
        string message,
        string? modelPath = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ErrorKind = errorKind;
        ModelPath = modelPath;
    }

    public WhisperTranscriptionErrorKind ErrorKind { get; }

    public string? ModelPath { get; }

    public override string ToString()
        => $"WhisperTranscriptionException(ErrorKind={ErrorKind}): {Message}";
}
