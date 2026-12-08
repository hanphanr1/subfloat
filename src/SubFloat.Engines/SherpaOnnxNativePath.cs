using System.Runtime.InteropServices;
using System.Text;

namespace SubFloat.Engines;

/// <summary>
/// Resolves file paths passed to sherpa-onnx native C++ loaders that open files via narrow-char <c>std::ifstream</c>
/// (notably SentencePiece <c>bpe.vocab</c> in both streaming ASR beam search and online punctuation).
/// </summary>
/// <remarks>
/// On Windows, narrow <c>std::ifstream</c> interprets the path using the legacy ANSI code page (not UTF-8) and
/// sherpa-onnx calls <c>exit(-1)</c> on open failure, terminating the host process without a managed exception.
/// On non-Windows platforms UTF-8 paths work directly. On Windows, pure-ASCII paths work directly; non-ASCII paths
/// first attempt to resolve a pure-ASCII 8.3 short path via <c>GetShortPathNameW</c>, returning <see langword="null"/>
/// if no ASCII-safe path exists so callers degrade gracefully instead of crashing.
/// </remarks>
internal static class SherpaOnnxNativePath
{
    private const int MaxShortPathChars = 32_768;

    /// <summary>Returns <see langword="true"/> when <paramref name="value"/> is non-empty and every character is 7-bit ASCII.</summary>
    public static bool IsPureAscii(ReadOnlySpan<char> value) => !value.IsEmpty && Ascii.IsValid(value);

    /// <summary>
    /// Returns a path safe to pass to narrow-char <c>std::ifstream</c> on the current OS, or <see langword="null"/>
    /// when on Windows and no pure-ASCII path (direct or 8.3 short path) exists.
    /// </summary>
    public static string? ResolveAsciiSafePath(string path) =>
        ResolveAsciiSafePath(path, OperatingSystem.IsWindows(), TryGetWindowsShortPath, File.Exists);

    internal static string? ResolveAsciiSafePath(
        string path,
        bool isWindows,
        Func<string, string?> tryGetShortPath,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!isWindows || IsPureAscii(path))
        {
            return path;
        }

        string? shortPath = tryGetShortPath(path);
        if (!string.IsNullOrEmpty(shortPath) && IsPureAscii(shortPath) && fileExists(shortPath))
        {
            return shortPath;
        }

        return null;
    }

    internal static string? TryGetWindowsShortPath(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            char[] buffer = new char[Math.Clamp(path.Length + 64, 260, MaxShortPathChars)];
            uint length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
            if (length == 0)
            {
                return null;
            }

            if (length >= buffer.Length)
            {
                if (length > MaxShortPathChars)
                {
                    return null;
                }

                buffer = new char[length + 1];
                length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
                if (length == 0 || length >= buffer.Length)
                {
                    return null;
                }
            }

            return new string(buffer, 0, (int)length);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetShortPathNameW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszLongPath,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] lpszShortPath,
        uint cchBuffer);
}
