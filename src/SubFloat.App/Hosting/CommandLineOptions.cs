using System.IO;

namespace SubFloat.App.Hosting;

/// <summary>What the process does after argument parsing. Only <see cref="Run"/> starts the UI.</summary>
public enum ShellCommand
{
    /// <summary>Start the tray app (single instance).</summary>
    Run,

    /// <summary><c>--version</c>: print the version and exit 0.</summary>
    Version,

    /// <summary><c>--self-test</c>: run the headless checks and exit 0 when they pass.</summary>
    SelfTest,

    /// <summary><c>--probe-gpu</c>: run the GPU probe in this (child) process and print its result.</summary>
    ProbeGpu,
}

/// <param name="Command">Selected command.</param>
/// <param name="DataDir">Value of <c>--data-dir</c>, or <c>null</c>.</param>
/// <param name="Demo"><c>--demo</c> was given: captions come from a file instead of the PC's audio.</param>
/// <param name="DemoSource">Optional file after <c>--demo</c>; <c>null</c> means the built-in demo clip.</param>
/// <param name="Unrecognized">Arguments the shell does not own (installer hooks, OS extras). Not an error.</param>
/// <param name="DumpAsrWav">Opt-in diagnostic WAV dump file path from <c>--dump-asr-wav</c>, or <c>null</c>.</param>
/// <param name="DumpTranscript">Opt-in diagnostic JSONL transcript dump file path from <c>--dump-transcript</c>, or <c>null</c>.</param>
public sealed record CommandLineOptions(
    ShellCommand Command,
    string? DataDir,
    bool Demo,
    string? DemoSource,
    IReadOnlyList<string> Unrecognized,
    string? DumpAsrWav = null,
    string? DumpTranscript = null)
{
    public static CommandLineOptions Default { get; } = new(ShellCommand.Run, null, false, null, [], null, null);

    /// <summary>Names the options without their values (folders and file names stay out of logs).</summary>
    public override string ToString() =>
        $"Command={Command}, DataDir={(DataDir is null ? "default" : "set")}, Demo={Demo}, " +
        $"DemoSource={(DemoSource is null ? "built-in" : "set")}, " +
        $"DumpAsrWav={(DumpAsrWav is null ? "off" : "set")}, " +
        $"DumpTranscript={(DumpTranscript is null ? "off" : "set")}, Unrecognized={Unrecognized.Count}";
}

/// <param name="Options">Parsed options when <see cref="Error"/> is <c>null</c>.</param>
/// <param name="Error">One-line reason the arguments were rejected.</param>
public sealed record CommandLineParseResult(CommandLineOptions? Options, string? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Parses the shell's own options. Names compare ignoring case; valued options accept <c>--name value</c> and
/// <c>--name=value</c>, and the last occurrence wins (the same rules as <c>AppPaths.FindDataDirArgument</c>).
/// Unknown arguments are collected, not rejected, because installer hooks and the OS may add their own.
/// </summary>
public static class CommandLineParser
{
    public const string DataDir = "--data-dir";
    public const string Demo = "--demo";
    public const string DumpAsrWav = "--dump-asr-wav";
    public const string DumpTranscript = "--dump-transcript";
    public const string ProbeGpu = "--probe-gpu";
    public const string SelfTest = "--self-test";
    public const string Version = "--version";

    public static CommandLineParseResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? dataDir = null;
        bool demo = false;
        string? demoSource = null;
        string? dumpAsrWav = null;
        string? dumpTranscript = null;
        string? commandFlag = null;
        ShellCommand command = ShellCommand.Run;
        List<string> unrecognized = [];

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? string.Empty;
            (string name, string? inlineValue) = Split(arg);

            if (Is(name, DataDir))
            {
                string? value = inlineValue ?? (i + 1 < args.Count ? args[++i] : null);
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                {
                    return Fail($"{DataDir} needs a folder path.");
                }

                dataDir = value;
            }
            else if (Is(name, DumpAsrWav))
            {
                string? value = inlineValue ?? (i + 1 < args.Count ? args[++i] : null);
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                {
                    return Fail($"{DumpAsrWav} needs a file path.");
                }

                if (!TryValidateDumpPath(value, DumpAsrWav, out string? pathError))
                {
                    return Fail(pathError!);
                }

                dumpAsrWav = value;
            }
            else if (Is(name, DumpTranscript))
            {
                string? value = inlineValue ?? (i + 1 < args.Count ? args[++i] : null);
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                {
                    return Fail($"{DumpTranscript} needs a file path.");
                }

                if (!TryValidateDumpPath(value, DumpTranscript, out string? pathError))
                {
                    return Fail(pathError!);
                }

                dumpTranscript = value;
            }
            else if (Is(name, Demo))
            {
                demo = true;
                if (inlineValue is not null)
                {
                    if (string.IsNullOrWhiteSpace(inlineValue))
                    {
                        return Fail($"{Demo}= needs a file path, or leave out '=' to use the built-in clip.");
                    }

                    demoSource = inlineValue;
                }
                else if (i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-'))
                {
                    demoSource = args[++i];
                }
            }
            else if (TryCommand(name, out ShellCommand selected, out string canonical))
            {
                if (inlineValue is not null)
                {
                    return Fail($"{canonical} does not take a value.");
                }

                if (commandFlag is not null && commandFlag != canonical)
                {
                    return Fail($"Use one of {commandFlag} and {canonical}, not both.");
                }

                commandFlag = canonical;
                command = selected;
            }
            else
            {
                unrecognized.Add(arg);
            }
        }

        return new CommandLineParseResult(
            new CommandLineOptions(command, dataDir, demo, demoSource, unrecognized, dumpAsrWav, dumpTranscript),
            null);
    }

    internal static bool TryValidateDumpPath(string value, out string? error) =>
        TryValidateDumpPath(value, DumpAsrWav, out error);

    internal static bool TryValidateDumpPath(string value, string optionName, out string? error)
    {
        if (value.IndexOf('\0') >= 0
            || value.EndsWith('/')
            || value.EndsWith('\\')
            || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = $"{optionName} must be a valid file path.";
            return false;
        }

        try
        {
            string rawFileName = Path.GetFileName(value);
            if (string.IsNullOrWhiteSpace(rawFileName) || rawFileName is "." or "..")
            {
                error = $"{optionName} must name a valid output file.";
                return false;
            }

            string fullPath = Path.GetFullPath(value);
            string fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrWhiteSpace(fileName)
                || fileName is "." or ".."
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                error = $"{optionName} must name a valid output file.";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"{optionName} is not a valid file path.";
            return false;
        }
    }

    private static CommandLineParseResult Fail(string error) => new(null, error);

    private static (string Name, string? Value) Split(string arg)
    {
        if (!arg.StartsWith("--", StringComparison.Ordinal))
        {
            return (arg, null);
        }

        int equals = arg.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? (arg, null) : (arg[..equals], arg[(equals + 1)..]);
    }

    private static bool Is(string name, string option) => string.Equals(name, option, StringComparison.OrdinalIgnoreCase);

    private static bool TryCommand(string name, out ShellCommand command, out string canonical)
    {
        (command, canonical) = name.ToLowerInvariant() switch
        {
            Version => (ShellCommand.Version, Version),
            SelfTest => (ShellCommand.SelfTest, SelfTest),
            ProbeGpu => (ShellCommand.ProbeGpu, ProbeGpu),
            _ => (ShellCommand.Run, string.Empty),
        };
        return canonical.Length > 0;
    }
}
