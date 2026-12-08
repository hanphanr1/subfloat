using System.Diagnostics;
using System.Runtime.InteropServices;
using SherpaOnnx;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Memory;

namespace SubFloat.Engines.Text;

/// <summary>Model file pair and native provider string for the sherpa-onnx CNN-BiLSTM online English punctuation model.</summary>
internal sealed record SherpaOnnxPunctuationFiles(
    string CnnBiLstmModel,
    string BpeVocab,
    string Provider = SherpaOnnxSessionConfig.DefaultCpuProvider);

/// <summary>Thin seam over the sherpa-onnx online punctuation C API for deterministic unit testing.</summary>
internal interface ISherpaOnnxPunctuationNative
{
    IntPtr Create(SherpaOnnxPunctuationFiles files, int threads);

    string? AddPunct(IntPtr handle, string text);

    void Destroy(IntPtr handle);
}

/// <summary>
/// Binds <see cref="ISherpaOnnxPunctuationNative"/> to <c>sherpa-onnx-c-api</c> using UTF-8 path swaps
/// (so non-ASCII Windows profile folders work reliably) and 1 ONNX Runtime CPU thread.
/// </summary>
internal sealed class SherpaOnnxPunctuationNative : ISherpaOnnxPunctuationNative
{
    private const string Library = "sherpa-onnx-c-api";

    public static SherpaOnnxPunctuationNative Instance { get; } = new();

    private SherpaOnnxPunctuationNative()
    {
    }

    public IntPtr Create(SherpaOnnxPunctuationFiles files, int threads)
    {
        // Defense in depth: never pass a non-ASCII model or bpe.vocab path to sherpa-onnx's narrow-char
        // std::ifstream on Windows, which calls exit(-1) on open failure.
        string? safeModel = SherpaOnnxNativePath.ResolveAsciiSafePath(files.CnnBiLstmModel);
        string? safeVocab = SherpaOnnxNativePath.ResolveAsciiSafePath(files.BpeVocab);
        if (safeModel is null || safeVocab is null)
        {
            return IntPtr.Zero;
        }

        string safeProvider = SherpaOnnxSessionConfig.SanitizeProviderForNative(files.Provider);
        SherpaOnnxPunctuationFiles safeFiles =
            string.Equals(safeModel, files.CnnBiLstmModel, StringComparison.Ordinal)
            && string.Equals(safeVocab, files.BpeVocab, StringComparison.Ordinal)
            && string.Equals(safeProvider, files.Provider, StringComparison.Ordinal)
                ? files
                : new SherpaOnnxPunctuationFiles(safeModel, safeVocab, safeProvider);

        using var config = new PunctuationConfig(safeFiles, threads);
        return SherpaOnnxCreateOnlinePunctuation(config.Pointer);
    }

    public string? AddPunct(IntPtr handle, string text)
    {
        IntPtr utf8Input = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            IntPtr resultPtr = SherpaOnnxOnlinePunctuationAddPunct(handle, utf8Input);
            if (resultPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8(resultPtr);
            }
            finally
            {
                SherpaOnnxOnlinePunctuationFreeText(resultPtr);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8Input);
        }
    }

    public void Destroy(IntPtr handle) => SherpaOnnxDestroyOnlinePunctuation(handle);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOnlinePunctuation(IntPtr config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlinePunctuation(IntPtr punctuation);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxOnlinePunctuationAddPunct(IntPtr punctuation, IntPtr text);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxOnlinePunctuationFreeText(IntPtr text);

    internal sealed class PunctuationConfig : IDisposable
    {
        private static readonly int ModelOffset = Offset<OnlinePunctuationConfig>(nameof(OnlinePunctuationConfig.Model));

        private bool _disposed;

        public PunctuationConfig(SherpaOnnxPunctuationFiles files, int threads)
        {
            ArgumentNullException.ThrowIfNull(files);
            var config = new OnlinePunctuationConfig();
            config.Model.NumThreads = threads;
            config.Model.Provider = SherpaOnnxSessionConfig.DefaultCpuProvider;
            config.Model.Debug = 0;

            Pointer = Marshal.AllocHGlobal(Marshal.SizeOf<OnlinePunctuationConfig>());
            try
            {
                Marshal.StructureToPtr(config, Pointer, fDeleteOld: false);
            }
            catch
            {
                Marshal.FreeHGlobal(Pointer);
                throw;
            }

            SetUtf8(CnnBiLstmOffset, files.CnnBiLstmModel);
            SetUtf8(BpeVocabOffset, files.BpeVocab);
            SetUtf8(ProviderOffset, string.IsNullOrWhiteSpace(files.Provider) ? SherpaOnnxSessionConfig.DefaultCpuProvider : files.Provider);
        }

        public static int CnnBiLstmOffset { get; } = ModelOffset + Offset<OnlinePunctuationModelConfig>(nameof(OnlinePunctuationModelConfig.CnnBiLstm));

        public static int BpeVocabOffset { get; } = ModelOffset + Offset<OnlinePunctuationModelConfig>(nameof(OnlinePunctuationModelConfig.BpeVocab));

        public static int ProviderOffset { get; } = ModelOffset + Offset<OnlinePunctuationModelConfig>(nameof(OnlinePunctuationModelConfig.Provider));

        public IntPtr Pointer { get; }

        public string? ReadUtf8(int offset) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(Pointer, offset));

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Marshal.DestroyStructure<OnlinePunctuationConfig>(Pointer);
            Marshal.FreeHGlobal(Pointer);
        }

        private static int Offset<T>(string field) => checked((int)Marshal.OffsetOf<T>(field));

        private void SetUtf8(int offset, string value)
        {
            IntPtr previous = Marshal.ReadIntPtr(Pointer, offset);
            Marshal.WriteIntPtr(Pointer, offset, Marshal.StringToCoTaskMemUTF8(value));
            Marshal.FreeCoTaskMem(previous);
        }
    }
}

/// <summary>
/// Online English punctuation and true-casing engine backed by <c>sherpa-onnx-online-punct-en</c> (CNN-BiLSTM int8,
/// +8 MB RSS, ~15 ms per 12 s utterance on 1 CPU thread).
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle: lazy-loaded on first <see cref="TryLoad"/> or <see cref="Restore"/> call (never at app startup), and
/// fully released on <see cref="Dispose"/> along with native heap trim.
/// </para>
/// <para>
/// Stability: if the model files are missing, fail to load, fail at runtime, or violate the word-sequence invariant
/// (<see cref="PunctuationGuard"/>), the punctuator records <see cref="HasFailed"/> and degrades gracefully to
/// rule-based casing so live captions never stop.
/// </para>
/// </remarks>
public sealed class SherpaOnnxPunctuator : IOnlinePunctuator
{
    /// <summary>One thread keeps punctuation calls around 15 ms with minimal CPU contention.</summary>
    public const int DefaultThreads = 1;

    private readonly string _modelDirectory;
    private readonly int _threads;
    private readonly bool _disableSpinning;
    private readonly ISherpaOnnxPunctuationNative _native;
    private readonly Func<string, string?> _resolveNativePath;
    private readonly Lock _gate = new();

    private IntPtr _handle;
    private bool _loadAttempted;
    private bool _hasFailed;
    private bool _disposed;

    public SherpaOnnxPunctuator(string modelDirectory, int threads = DefaultThreads, bool disableSpinning = true)
        : this(modelDirectory, threads, SherpaOnnxPunctuationNative.Instance, SherpaOnnxNativePath.ResolveAsciiSafePath, disableSpinning)
    {
    }

    internal SherpaOnnxPunctuator(
        string modelDirectory,
        int threads,
        ISherpaOnnxPunctuationNative native,
        Func<string, string?>? resolveNativePath = null,
        bool disableSpinning = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        ArgumentNullException.ThrowIfNull(native);

        _modelDirectory = modelDirectory;
        _threads = Math.Min(threads, 4);
        _disableSpinning = disableSpinning;
        _native = native;
        _resolveNativePath = resolveNativePath ?? SherpaOnnxNativePath.ResolveAsciiSafePath;
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _handle != IntPtr.Zero && !_hasFailed;
            }
        }
    }

    public bool HasFailed
    {
        get
        {
            lock (_gate)
            {
                return _hasFailed;
            }
        }
    }

    /// <summary>Attempts to load the punctuation model (idempotent). Returns <see langword="false"/> on any missing file or load error without throwing.</summary>
    public bool TryLoad()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_handle != IntPtr.Zero)
            {
                return true;
            }

            if (_loadAttempted)
            {
                return false;
            }

            _loadAttempted = true;
            SherpaOnnxPunctuationFiles? files = TryResolveFiles(_modelDirectory, _resolveNativePath, _disableSpinning);
            if (files is null)
            {
                _hasFailed = true;
                return false;
            }

            try
            {
                NativeHeap.ConfigureForModels();
                IntPtr created = _native.Create(files, _threads);
                if (created == IntPtr.Zero)
                {
                    _hasFailed = true;
                    return false;
                }

                _handle = created;
                _hasFailed = false;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _hasFailed = true;
                return false;
            }
        }
    }

    public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
    {
        if (string.IsNullOrWhiteSpace(committedText))
        {
            return string.Empty;
        }

        string boundedContext = PunctuationGuard.BoundLeftContext(leftContext);
        string bareContext = PunctuationGuard.SanitizeModelInput(boundedContext);
        int contextWordCount = PunctuationGuard.CountWords(bareContext);

        // Feed bare lowercase words (no attached punctuation) so repeated calls never stack punctuation (sure.. / ,,,,).
        string bareInput = PunctuationGuard.SanitizeModelInput(committedText);
        if (bareInput.Length == 0)
        {
            return committedText.Trim();
        }

        string modelInput = contextWordCount > 0
            ? string.Concat(bareContext, " ", bareInput)
            : bareInput;

        string? rawOutput = null;
        lock (_gate)
        {
            if (!_disposed && (_handle != IntPtr.Zero || (!_loadAttempted && TryLoad())))
            {
                try
                {
                    rawOutput = _native.AddPunct(_handle, modelInput);
                    if (rawOutput is null)
                    {
                        _hasFailed = true;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _hasFailed = true;
                    rawOutput = null;
                }
            }
        }

        string? validated = PunctuationGuard.ValidateAndExtract(
            bareInput,
            rawOutput,
            contextWordCount,
            boundedContext,
            sentenceStart,
            glossary);

        if (validated is null)
        {
            return PunctuationGuard.FallbackFormat(committedText, sentenceStart, glossary);
        }

        return StreamingCaptionText.ApplyCommittedRewrites(validated, glossary);
    }

    public void Dispose()
    {
        IntPtr handleToRelease;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handleToRelease = _handle;
            _handle = IntPtr.Zero;
        }

        if (handleToRelease != IntPtr.Zero)
        {
            _native.Destroy(handleToRelease);
            NativeHeap.Trim();
        }
    }

    internal static SherpaOnnxPunctuationFiles? TryResolveFiles(string directory, bool disableSpinning = true) =>
        TryResolveFiles(directory, SherpaOnnxNativePath.ResolveAsciiSafePath, disableSpinning);

    internal static SherpaOnnxPunctuationFiles? TryResolveFiles(
        string directory,
        Func<string, string?> resolveNativePath,
        bool disableSpinning = true)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        string modelPath = Path.Combine(directory, "model.int8.onnx");
        string vocabPath = Path.Combine(directory, "bpe.vocab");
        if (!File.Exists(modelPath) || !File.Exists(vocabPath))
        {
            return null;
        }

        try
        {
            if (new FileInfo(modelPath).Length <= 0 || new FileInfo(vocabPath).Length <= 0)
            {
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }

        string? safeModelPath = resolveNativePath(Path.GetFullPath(modelPath));
        string? safeVocabPath = resolveNativePath(Path.GetFullPath(vocabPath));
        if (string.IsNullOrEmpty(safeModelPath) || string.IsNullOrEmpty(safeVocabPath))
        {
            Trace.TraceWarning(
                "SubFloat: online punctuation model path is not ASCII-safe for native narrow open; degrading to rule-based casing fallback.");
            return null;
        }

        string provider = SherpaOnnxSessionConfig.ResolveProvider(directory, disableSpinning, resolveNativePath);
        return new SherpaOnnxPunctuationFiles(safeModelPath, safeVocabPath, provider);
    }
}
