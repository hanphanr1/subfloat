using System.Runtime.InteropServices;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Mirror of <c>sf_ct2_load_options</c> in <c>native/subfloat-ct2/include/subfloat_ct2.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OpusMtNativeLoadOptions
{
    public int StructSize;
    public int IntraThreads;
    public int InterThreads;
}

/// <summary>Mirror of <c>sf_ct2_translate_options</c> in <c>native/subfloat-ct2/include/subfloat_ct2.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OpusMtNativeTranslateOptions
{
    public int StructSize;
    public int BeamSize;
    public int NoRepeatNgramSize;
    public float RepetitionPenalty;
    public int MaxInputTokens;
    public int MaxDecodingLength;

    /// <summary>
    /// ABI 2: NUL-terminated UTF-8 token prepended to every source line to pick the output language of a multilingual
    /// pack (for example <c>&gt;&gt;vie&lt;&lt;</c>), or zero for none.
    /// </summary>
    public IntPtr TargetLangToken;
}

/// <summary>Status codes of the native shim (<c>sf_ct2_status</c>).</summary>
internal static class OpusMtNativeStatus
{
    public const int Ok = 0;
    public const int InvalidArgument = 1;
    public const int LoadFailed = 2;
    public const int TranslateFailed = 3;
    public const int BufferTooSmall = 4;
    public const int Cancelled = 5;
    public const int OutOfMemory = 6;
    public const int Internal = 7;

    public static OpusMtErrorKind ToErrorKind(int status) => status switch
    {
        InvalidArgument => OpusMtErrorKind.InvalidArgument,
        LoadFailed => OpusMtErrorKind.LoadFailed,
        TranslateFailed => OpusMtErrorKind.TranslateFailed,
        OutOfMemory => OpusMtErrorKind.OutOfMemory,
        _ => OpusMtErrorKind.Internal,
    };
}

/// <summary>The C ABI of the native shim. Buffers are UTF-8; string batches are NUL-terminated and packed back to back.</summary>
internal interface IOpusMtNative
{
    int AbiVersion();

    int Load(byte[] modelDirectoryUtf8, ref OpusMtNativeLoadOptions options, out IntPtr model, byte[] error, int errorCapacity);

    int TranslateBatch(
        IntPtr model,
        byte[] input,
        int inputLength,
        int count,
        ref OpusMtNativeTranslateOptions options,
        IntPtr cancelFlag,
        byte[] output,
        int outputCapacity,
        out int outputLength,
        byte[] error,
        int errorCapacity);

    void Unload(IntPtr model);
}

/// <summary>Binds <see cref="IOpusMtNative"/> to the exports of <c>libsubfloat_ct2.so</c> / <c>subfloat_ct2.dll</c>.</summary>
internal sealed class OpusMtNative : IOpusMtNative
{
    /// <summary>ABI of the library built from this source tree.</summary>
    public const int ExpectedAbiVersion = 2;

    /// <summary>Oldest ABI still accepted: version 1 libraries work, but cannot run packs that need a language token.</summary>
    public const int MinimumAbiVersion = 1;

    /// <summary>First ABI that reads <see cref="OpusMtNativeTranslateOptions.TargetLangToken"/>.</summary>
    public const int TargetLanguageTokenAbiVersion = 2;

    /// <summary>Optional absolute path of the native library, checked before the application folders.</summary>
    public const string LibraryPathEnvironmentVariable = "SUBFLOAT_CT2_NATIVE";

    private readonly AbiVersionFn _abiVersion;
    private readonly LoadFn _load;
    private readonly TranslateBatchFn _translateBatch;
    private readonly UnloadFn _unload;

    private OpusMtNative(IntPtr library)
    {
        _abiVersion = Export<AbiVersionFn>(library, "sf_ct2_abi_version");
        _load = Export<LoadFn>(library, "sf_ct2_load");
        _translateBatch = Export<TranslateBatchFn>(library, "sf_ct2_translate_batch");
        _unload = Export<UnloadFn>(library, "sf_ct2_unload");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AbiVersionFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int LoadFn(
        byte[] modelDirectory,
        ref OpusMtNativeLoadOptions options,
        out IntPtr model,
        [Out] byte[] error,
        int errorCapacity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TranslateBatchFn(
        IntPtr model,
        byte[] input,
        int inputLength,
        int count,
        ref OpusMtNativeTranslateOptions options,
        IntPtr cancelFlag,
        [Out] byte[] output,
        int outputCapacity,
        out int outputLength,
        [Out] byte[] error,
        int errorCapacity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UnloadFn(IntPtr model);

    public static string LibraryFileName =>
        OperatingSystem.IsWindows() ? "subfloat_ct2.dll" : "libsubfloat_ct2.so";

    /// <summary>
    /// Loads the native library from <paramref name="explicitPath"/>, <see cref="LibraryPathEnvironmentVariable"/>,
    /// <c>runtimes/&lt;rid&gt;/native/</c> or the application folder. The library stays loaded for the process lifetime.
    /// </summary>
    public static OpusMtNative Load(string? explicitPath)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64
            || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
        {
            throw new OpusMtException(
                OpusMtErrorKind.NativeLibraryUnavailable,
                "The local translation engine supports Windows x64 and Linux x64 only.");
        }

        bool foundUnloadable = false;
        foreach ((string candidate, bool isExplicit) in Candidates(explicitPath))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (!NativeLibrary.TryLoad(candidate, out IntPtr library))
            {
                // A configured path that exists but does not load is a broken install, not a missing one.
                if (isExplicit)
                {
                    throw new OpusMtException(
                        OpusMtErrorKind.NativeLibraryUnavailable,
                        $"The local translation engine ({LibraryFileName}) at the configured path could not be loaded.");
                }

                foundUnloadable = true;
                continue;
            }

            try
            {
                return new OpusMtNative(library);
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(library);
                throw new OpusMtException(
                    OpusMtErrorKind.IncompatibleNativeLibrary,
                    "The local translation engine library is missing required exports.");
            }
        }

        throw new OpusMtException(
            OpusMtErrorKind.NativeLibraryUnavailable,
            foundUnloadable
                ? $"The local translation engine ({LibraryFileName}) was found but could not be loaded."
                : $"The local translation engine ({LibraryFileName}) is not installed.");
    }

    public int AbiVersion() => _abiVersion();

    public int Load(byte[] modelDirectoryUtf8, ref OpusMtNativeLoadOptions options, out IntPtr model, byte[] error, int errorCapacity) =>
        _load(modelDirectoryUtf8, ref options, out model, error, errorCapacity);

    public int TranslateBatch(
        IntPtr model,
        byte[] input,
        int inputLength,
        int count,
        ref OpusMtNativeTranslateOptions options,
        IntPtr cancelFlag,
        byte[] output,
        int outputCapacity,
        out int outputLength,
        byte[] error,
        int errorCapacity) =>
        _translateBatch(model, input, inputLength, count, ref options, cancelFlag, output, outputCapacity, out outputLength, error, errorCapacity);

    public void Unload(IntPtr model) => _unload(model);

    private static IEnumerable<(string Path, bool IsExplicit)> Candidates(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            yield return (Path.GetFullPath(explicitPath), true);
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable(LibraryPathEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            yield return (Path.GetFullPath(fromEnvironment), false);
        }

        string rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        yield return (Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", LibraryFileName), false);
        yield return (Path.Combine(AppContext.BaseDirectory, LibraryFileName), false);
    }

    private static T Export<T>(IntPtr library, string name)
        where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
}
