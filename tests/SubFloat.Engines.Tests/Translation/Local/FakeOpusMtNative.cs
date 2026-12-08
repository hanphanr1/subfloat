using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Engines.Translation.Local;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>Scriptable stand-in for the native shim that speaks the same packed UTF-8 protocol.</summary>
internal sealed class FakeOpusMtNative : IOpusMtNative
{
    private readonly ConcurrentDictionary<IntPtr, string> _models = new();
    private long _nextHandle = 0x1000;
    private int _active;
    private int _maxActive;
    private int _translateCalls;

    public int AbiVersionValue { get; set; } = OpusMtNative.ExpectedAbiVersion;

    /// <summary>Maps (pack directory name, source line) to the translated line.</summary>
    public Func<string, string, string> Transform { get; set; } = static (_, line) => Mangle(line);

    public Func<string, (int Status, string Error)?>? LoadFailure { get; set; }

    public Queue<(int Status, string Error)> TranslateFailures { get; } = new();

    public int BufferTooSmallOnce { get; set; }

    /// <summary>When set, translation waits until the native cancel flag is raised (or the timeout elapses).</summary>
    public bool BlockUntilCancelled { get; set; }

    public TimeSpan TranslateDelay { get; set; }

    /// <summary>Simulated cold-load time of one pack.</summary>
    public TimeSpan LoadDelay { get; set; }

    public ConcurrentQueue<string> LoadedDirectories { get; } = new();

    public ConcurrentQueue<string> UnloadedDirectories { get; } = new();

    public ConcurrentQueue<(string Pack, string[] Lines)> Batches { get; } = new();

    public OpusMtNativeLoadOptions? LastLoadOptions { get; private set; }

    public OpusMtNativeTranslateOptions? LastTranslateOptions { get; private set; }

    public ConcurrentQueue<OpusMtNativeTranslateOptions> TranslateOptionsHistory { get; } = new();

    /// <summary>Language token of every translate call, read through the native pointer ("" when none was passed).</summary>
    public ConcurrentQueue<(string Pack, string Token)> LanguageTokens { get; } = new();

    public Func<string, string, OpusMtNativeTranslateOptions, string>? TransformWithOptions { get; set; }

    public int LiveModels => _models.Count;

    public int MaxConcurrentTranslations => Volatile.Read(ref _maxActive);

    public int TranslateCalls => Volatile.Read(ref _translateCalls);

    public SemaphoreSlim? TranslateEntered { get; set; }

    /// <summary>
    /// Same-length, non-echo stand-in translation (text-element reversal, surrogate-safe) that passes the output
    /// sanitiser. Digit runs stay in reading order, so numbers survive like a faithful translation keeps them.
    /// </summary>
    public static string Mangle(string line)
    {
        var elements = new List<string>();
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(line);
        while (enumerator.MoveNext())
        {
            string element = enumerator.GetTextElement();
            if (elements.Count > 0 && element.Length == 1 && char.IsAsciiDigit(element[0]) && char.IsAsciiDigit(elements[^1][^1]))
            {
                elements[^1] += element;
                continue;
            }

            elements.Add(element);
        }

        elements.Reverse();
        return string.Concat(elements);
    }

    public int AbiVersion() => AbiVersionValue;

    public int Load(byte[] modelDirectoryUtf8, ref OpusMtNativeLoadOptions options, out IntPtr model, byte[] error, int errorCapacity)
    {
        model = IntPtr.Zero;
        LastLoadOptions = options;
        string directory = Encoding.UTF8.GetString(modelDirectoryUtf8, 0, Array.IndexOf(modelDirectoryUtf8, (byte)0));
        if (LoadFailure?.Invoke(directory) is { } failure)
        {
            WriteError(error, errorCapacity, failure.Error);
            return failure.Status;
        }

        if (LoadDelay > TimeSpan.Zero)
        {
            Thread.Sleep(LoadDelay);
        }

        model = new IntPtr(Interlocked.Increment(ref _nextHandle));
        _models[model] = Path.GetFileName(directory);
        LoadedDirectories.Enqueue(directory);
        return 0;
    }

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
        int errorCapacity)
    {
        outputLength = 0;
        Interlocked.Increment(ref _translateCalls);
        int active = Interlocked.Increment(ref _active);
        int seen;
        while (active > (seen = Volatile.Read(ref _maxActive)) && Interlocked.CompareExchange(ref _maxActive, active, seen) != seen)
        {
        }

        try
        {
            TranslateEntered?.Release();
            LastTranslateOptions = options;
            TranslateOptionsHistory.Enqueue(options);
            if (!_models.TryGetValue(model, out string? pack))
            {
                WriteError(error, errorCapacity, "invalid translate arguments");
                return 1;
            }

            string[] lines = ParsePacked(input, inputLength, count);
            Batches.Enqueue((pack, lines));
            LanguageTokens.Enqueue((pack, options.TargetLangToken == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(options.TargetLangToken) ?? string.Empty));

            if (TranslateDelay > TimeSpan.Zero)
            {
                Thread.Sleep(TranslateDelay);
            }

            if (BlockUntilCancelled)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (Marshal.ReadInt32(cancelFlag) == 0 && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(2);
                }
            }

            if (cancelFlag != IntPtr.Zero && Marshal.ReadInt32(cancelFlag) != 0)
            {
                return 5;
            }

            lock (TranslateFailures)
            {
                if (TranslateFailures.TryDequeue(out var failure))
                {
                    WriteError(error, errorCapacity, failure.Error);
                    return failure.Status;
                }
            }

            var packed = new List<byte>();
            foreach (string line in lines)
            {
                string translated = line.Length == 0
                    ? string.Empty
                    : TransformWithOptions is not null
                        ? TransformWithOptions(pack, line, options)
                        : Transform(pack, line);
                packed.AddRange(Encoding.UTF8.GetBytes(translated));
                packed.Add(0);
            }

            outputLength = packed.Count;
            if (BufferTooSmallOnce > 0 || packed.Count > outputCapacity)
            {
                BufferTooSmallOnce = Math.Max(0, BufferTooSmallOnce - 1);
                WriteError(error, errorCapacity, "output buffer too small");
                return 4;
            }

            packed.CopyTo(output);
            return 0;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public void Unload(IntPtr model)
    {
        if (_models.TryRemove(model, out string? pack))
        {
            UnloadedDirectories.Enqueue(pack);
        }
    }

    private static string[] ParsePacked(byte[] input, int length, int count)
    {
        var lines = new string[count];
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            int end = Array.IndexOf(input, (byte)0, start, length - start);
            lines[i] = Encoding.UTF8.GetString(input, start, end - start);
            start = end + 1;
        }

        if (start != length)
        {
            throw new InvalidOperationException("Packed input has trailing bytes.");
        }

        return lines;
    }

    private static void WriteError(byte[] error, int capacity, string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        int n = Math.Min(bytes.Length, capacity - 1);
        Array.Copy(bytes, error, n);
        error[n] = 0;
    }
}
