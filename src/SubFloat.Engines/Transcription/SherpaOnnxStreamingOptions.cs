namespace SubFloat.Engines.Transcription;

/// <summary>Configuration for <see cref="SherpaOnnxStreamingRecognizer"/>.</summary>
public sealed record SherpaOnnxStreamingOptions
{
    /// <summary>One thread keeps a 320 ms chunk well under real time (bench RTF 0.14) and leaves the other cores idle.</summary>
    public const int DefaultThreads = 1;

    public const int MaxThreads = 8;

    /// <summary>The installed pack directory holding <c>encoder*.onnx</c>, <c>decoder*.onnx</c>, <c>joiner*.onnx</c> and <c>tokens.txt</c>.</summary>
    public required string ModelDirectory { get; init; }

    /// <summary>ONNX Runtime intra-op threads.</summary>
    public int Threads { get; init; } = DefaultThreads;

    /// <summary>The language the model recognizes.</summary>
    public string Language { get; init; } = "en";

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ModelDirectory))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.InvalidConfiguration, "A model directory is required.");
        }

        if (Threads is < 1 or > MaxThreads)
        {
            throw new StreamingRecognizerException(
                StreamingRecognizerErrorKind.InvalidConfiguration, $"Threads must be between 1 and {MaxThreads}.");
        }

        if (string.IsNullOrWhiteSpace(Language))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.InvalidConfiguration, "A language is required.");
        }
    }
}

/// <summary>Categorised failure modes for <see cref="SherpaOnnxStreamingRecognizer"/>.</summary>
public enum StreamingRecognizerErrorKind
{
    InvalidConfiguration,
    ModelNotFound,
    ModelLoadFailed,
    NativeLibraryUnavailable,
    ModelNotLoaded,
}

/// <summary>Typed failure raised by <see cref="SherpaOnnxStreamingRecognizer"/>. Messages never include transcript text.</summary>
public sealed class StreamingRecognizerException(
    StreamingRecognizerErrorKind errorKind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public StreamingRecognizerErrorKind ErrorKind { get; } = errorKind;

    public override string ToString() => $"StreamingRecognizerException(ErrorKind={ErrorKind}): {Message}";
}
