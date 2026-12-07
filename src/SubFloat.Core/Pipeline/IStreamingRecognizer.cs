namespace SubFloat.Core.Pipeline;

/// <summary>
/// A loaded speech model that recognizes audio incrementally: each session keeps the model state of one stream, so
/// new audio is decoded once and earlier audio is never decoded again.
/// </summary>
/// <remarks>
/// A <see cref="CaptionPipeline"/> given a transcriber that also implements this interface decodes runs whose source
/// language is <see cref="Language"/> through a session per run instead of re-decoding growing windows. Runs in any
/// other language still use the transcriber's <see cref="Transcription.ITranscriber"/> path.
/// </remarks>
public interface IStreamingRecognizer
{
    /// <summary>The language code the model recognizes, for example <c>en</c>.</summary>
    string Language { get; }

    /// <summary>
    /// Opens a session. The caller disposes it before the model is released. Throws when the model is not loaded.
    /// </summary>
    IStreamingRecognizerSession CreateSession();
}

/// <summary>
/// One recognition stream. Not thread-safe: a session is driven by one caller at a time. Text only grows between
/// <see cref="Reset"/> calls, so everything up to its last word is final.
/// </summary>
public interface IStreamingRecognizerSession : IDisposable
{
    /// <summary>
    /// Appends 16 kHz mono samples and decodes every model chunk they complete. Returns <see langword="true"/> when a
    /// chunk was decoded, so <see cref="ReadText"/> may have changed.
    /// </summary>
    bool Accept(ReadOnlySpan<float> samples);

    /// <summary>Feeds the model's look-ahead with silence and decodes what is left, so the last word is complete.</summary>
    void Flush();

    /// <summary>The model's text since the last <see cref="Reset"/>, exactly as decoded (it may be upper case).</summary>
    string ReadText();

    /// <summary>Starts a new utterance: the text restarts empty.</summary>
    void Reset();
}
