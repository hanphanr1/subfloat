using System.Diagnostics;
using System.Text;

namespace SubFloat.Engines;

/// <summary>
/// Writes and resolves the 2-line ONNX Runtime session config file passed to sherpa-onnx via
/// <c>Provider = "cpu:&lt;asciiSafeConfigPath&gt;"</c> to disable ORT thread-pool busy-spinning.
/// </summary>
/// <remarks>
/// ONNX Runtime defaults <c>session.intra_op.allow_spinning=1</c>, causing idle pool threads to busy-wait after
/// every op (3× CPU cost at 2 threads). Passing <c>cpu:&lt;configPath&gt;</c> forwards <c>SessionConfig.*</c> keys
/// into ORT session options. On Windows, sherpa-onnx opens the config path via narrow-char <c>std::ifstream</c>, so
/// the path is resolved through <see cref="SherpaOnnxNativePath.ResolveAsciiSafePath"/> and falls back cleanly to
/// plain <c>"cpu"</c> (never native <c>exit(-1)</c>) if no ASCII-safe path exists or the directory is not writable.
/// </remarks>
internal static class SherpaOnnxSessionConfig
{
    public const string DefaultCpuProvider = "cpu";
    public const string CpuConfigPrefix = "cpu:";
    public const string NoSpinFileName = "subfloat-ort-nospin.cfg";

    public const string NoSpinContent =
        "SessionConfig.session.intra_op.allow_spinning=0\n" +
        "SessionConfig.session.inter_op.allow_spinning=0\n";

    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] NoSpinBytes = StrictUtf8NoBom.GetBytes(NoSpinContent);

    /// <summary>
    /// Ensures the 2-line spin-off config file exists beside the model in <paramref name="modelDirectory"/>
    /// with exact LF UTF-8 bytes, writing it atomically once and reusing it on subsequent calls.
    /// </summary>
    public static string EnsureNoSpinConfigFile(string modelDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        string fullDirectory = Path.GetFullPath(modelDirectory);
        string configPath = Path.Combine(fullDirectory, NoSpinFileName);

        if (HasExactNoSpinContent(configPath))
        {
            return configPath;
        }

        string tempPath = Path.Combine(fullDirectory, $".{NoSpinFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(NoSpinBytes, 0, NoSpinBytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, configPath, overwrite: true);
            return configPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Resolves the sherpa-onnx provider string: <c>"cpu:&lt;asciiSafeConfigPath&gt;"</c> when
    /// <paramref name="disableSpinning"/> is enabled and an ASCII-safe config path is available,
    /// otherwise <c>"cpu"</c> with a <see cref="Trace"/> warning on fallback.
    /// </summary>
    public static string ResolveProvider(
        string? modelDirectory,
        bool disableSpinning,
        Func<string, string?>? resolveNativePath = null)
    {
        if (!disableSpinning || string.IsNullOrWhiteSpace(modelDirectory))
        {
            return DefaultCpuProvider;
        }

        string configPath;
        try
        {
            configPath = EnsureNoSpinConfigFile(modelDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.TraceWarning(
                "SubFloat: could not write ORT spin-off config file beside model ({0}); falling back to default cpu provider.",
                ex.GetType().Name);
            return DefaultCpuProvider;
        }

        string? safePath = (resolveNativePath ?? SherpaOnnxNativePath.ResolveAsciiSafePath)(configPath);
        if (string.IsNullOrEmpty(safePath))
        {
            Trace.TraceWarning(
                "SubFloat: ORT spin-off config path is not ASCII-safe for native narrow open; falling back to default cpu provider.");
            return DefaultCpuProvider;
        }

        return string.Concat(CpuConfigPrefix, safePath);
    }

    /// <summary>
    /// Defense-in-depth sanitization immediately before passing a provider string to native code:
    /// verifies any <c>cpu:&lt;path&gt;</c> config path is ASCII-safe, otherwise degrades to <c>"cpu"</c>.
    /// </summary>
    public static string SanitizeProviderForNative(string? provider, Func<string, string?>? resolveNativePath = null)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return DefaultCpuProvider;
        }

        if (!provider.StartsWith(CpuConfigPrefix, StringComparison.Ordinal))
        {
            return provider;
        }

        string rawPath = provider[CpuConfigPrefix.Length..];
        string? safePath = (resolveNativePath ?? SherpaOnnxNativePath.ResolveAsciiSafePath)(rawPath);
        if (string.IsNullOrEmpty(safePath))
        {
            Trace.TraceWarning(
                "SubFloat: ORT spin-off config path failed native ASCII safety check; falling back to default cpu provider.");
            return DefaultCpuProvider;
        }

        return string.Equals(safePath, rawPath, StringComparison.Ordinal)
            ? provider
            : string.Concat(CpuConfigPrefix, safePath);
    }

    public static bool IsSpinningDisabled(string? provider) =>
        provider is not null && provider.StartsWith(CpuConfigPrefix, StringComparison.Ordinal) && provider.Length > CpuConfigPrefix.Length;

    private static bool HasExactNoSpinContent(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length != NoSpinBytes.Length)
            {
                return false;
            }

            byte[] existing = File.ReadAllBytes(path);
            return existing.AsSpan().SequenceEqual(NoSpinBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
