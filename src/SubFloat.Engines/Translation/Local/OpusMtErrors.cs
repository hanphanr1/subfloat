using System.Globalization;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Typed failure categories of the local Opus-MT translator.</summary>
public enum OpusMtErrorKind
{
    NativeLibraryUnavailable,
    IncompatibleNativeLibrary,
    UnsupportedLanguagePair,
    PackMissing,
    InputTooLong,
    InvalidArgument,
    LoadFailed,
    TranslateFailed,
    OutOfMemory,
    Internal,
}

/// <summary>
/// Error raised by the local translator. Messages name packs, codes and limits only; they never contain transcript text.
/// </summary>
public sealed class OpusMtException : Exception
{
    public OpusMtException(OpusMtErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    public OpusMtException()
        : this(OpusMtErrorKind.Internal, "Local translator error.")
    {
    }

    public OpusMtException(string message)
        : this(OpusMtErrorKind.Internal, message)
    {
    }

    public OpusMtException(string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = OpusMtErrorKind.Internal;
    }

    public OpusMtErrorKind Kind { get; }

    internal string ToReason() =>
        string.Create(CultureInfo.InvariantCulture, $"Local translator unavailable ({Kind}): {Message}");
}

/// <summary>Severity for local translator diagnostic log entries.</summary>
public enum OpusMtLogLevel
{
    Debug,
    Information,
    Warning,
    Error,
}

/// <summary>Safe structured log entry emitted by <see cref="OpusMtTranslator"/>. Never contains transcript text.</summary>
public readonly record struct OpusMtLogEntry(OpusMtLogLevel Level, string EventName, string Message)
{
    public override string ToString() => $"[{Level}] {EventName}: {Message}";
}
