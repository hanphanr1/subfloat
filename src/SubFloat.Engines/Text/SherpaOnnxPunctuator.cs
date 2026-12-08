using System.Runtime.InteropServices;
using SherpaOnnx;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Memory;

namespace SubFloat.Engines.Text;

/// <summary>Model file pair for the sherpa-onnx CNN-BiLSTM online English punctuation model.</summary>
internal sealed record SherpaOnnxPunctuationFiles(string CnnBiLstmModel, string BpeVocab);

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
        using var config = new PunctuationConfig(files, threads);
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
            config.Model.Provider = "cpu";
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
        }

        public static int CnnBiLstmOffset { get; } = ModelOffset + Offset<OnlinePunctuationModelConfig>(nameof(OnlinePunctuationModelConfig.CnnBiLstm));

        public static int BpeVocabOffset { get; } = ModelOffset + Offset<OnlinePunctuationModelConfig>(nameof(OnlinePunctuationModelConfig.BpeVocab));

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
    private readonly ISherpaOnnxPunctuationNative _native;
    private readonly Lock _gate = new();

    private IntPtr _handle;
    private bool _loadAttempted;
    private bool _hasFailed;
    private bool _disposed;

    public SherpaOnnxPunctuator(string modelDirectory, int threads = DefaultThreads)
        : this(modelDirectory, threads, SherpaOnnxPunctuationNative.Instance)
    {
    }

    internal SherpaOnnxPunctuator(string modelDirectory, int threads, ISherpaOnnxPunctuationNative native)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        ArgumentNullException.ThrowIfNull(native);

        _modelDirectory = modelDirectory;
        _threads = Math.Min(threads, 4);
        _native = native;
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
            SherpaOnnxPunctuationFiles? files = TryResolveFiles(_modelDirectory);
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
        int contextWordCount = PunctuationGuard.CountWords(boundedContext);

        // Feed lowercase input so CNN-BiLSTM restores true casing uniformly even when ASR emits ALL CAPS.
        string loweredInput = committedText.Trim().ToLowerInvariant();
        string modelInput = contextWordCount > 0
            ? string.Concat(boundedContext.ToLowerInvariant(), " ", loweredInput)
            : loweredInput;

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
            committedText,
            rawOutput,
            contextWordCount,
            boundedContext,
            sentenceStart);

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

    internal static SherpaOnnxPunctuationFiles? TryResolveFiles(string directory)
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

        return new SherpaOnnxPunctuationFiles(Path.GetFullPath(modelPath), Path.GetFullPath(vocabPath));
    }
}
