namespace SubFloat.Core.Audio;

/// <summary>A malformed or unsupported WAVE file.</summary>
public sealed class WavFormatException(string message, Exception? innerException = null)
    : IOException(message, innerException);
