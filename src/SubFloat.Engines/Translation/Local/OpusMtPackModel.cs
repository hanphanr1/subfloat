using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Engines.Memory;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Owns one native model; release happens exactly once, and never while a native call holds a reference.</summary>
internal sealed class OpusMtModelHandle : SafeHandle
{
    private readonly IOpusMtNative _native;

    public OpusMtModelHandle(IOpusMtNative native, IntPtr model)
        : base(IntPtr.Zero, ownsHandle: true)
    {
        _native = native;
        SetHandle(model);
    }

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        _native.Unload(handle);
        return true;
    }
}

/// <summary>One loaded Opus-MT pack (a single language direction) behind the native shim.</summary>
internal sealed class OpusMtPackModel : IDisposable
{
    private const int ErrorCapacity = 512;
    private const int OutputBytesPerToken = 16;
    private const int MaxOutputBytes = 4 * 1024 * 1024;

    private readonly IOpusMtNative _native;
    private readonly OpusMtModelHandle _handle;

    // Pinned for the model's lifetime so every call passes the same address without marshalling.
    private readonly byte[]? _languageToken;
    private readonly IntPtr _languageTokenAddress;
    private int _trimmedAfterFirstTranslate;

    private OpusMtPackModel(OpusMtPackSpec spec, string routePackId, IOpusMtNative native, OpusMtModelHandle handle)
    {
        Spec = spec;
        RoutePackId = routePackId;
        _native = native;
        _handle = handle;
        if (spec.TargetLanguageToken is { } token)
        {
            int length = Encoding.UTF8.GetByteCount(token);
            _languageToken = GC.AllocateArray<byte>(length + 1, pinned: true);
            Encoding.UTF8.GetBytes(token, _languageToken);
            _languageTokenAddress = Marshal.UnsafeAddrOfPinnedArrayElement(_languageToken, 0);
        }
    }

    public OpusMtPackSpec Spec { get; }

    /// <summary>Catalog id of the pack in memory.</summary>
    public string PackId => Spec.PackId;

    /// <summary>The route's light pack id this model serves (equals <see cref="PackId"/> unless an enhanced pack replaced it).</summary>
    public string RoutePackId { get; }

    public static OpusMtPackModel Load(IOpusMtNative native, string packId, string directory, int intraThreads) =>
        Load(native, new OpusMtPackSpec(packId, null), packId, directory, intraThreads);

    public static OpusMtPackModel Load(IOpusMtNative native, OpusMtPackSpec spec, string routePackId, string directory, int intraThreads)
    {
        string packId = spec.PackId;
        byte[] path = Encoding.UTF8.GetBytes(directory + "\0");
        var options = new OpusMtNativeLoadOptions
        {
            StructSize = Marshal.SizeOf<OpusMtNativeLoadOptions>(),
            IntraThreads = intraThreads,
            InterThreads = OpusMtTranslatorOptions.InterThreads,
        };
        byte[] error = new byte[ErrorCapacity];
        NativeHeap.ConfigureForModels();
        int status = native.Load(path, ref options, out IntPtr model, error, error.Length);
        NativeHeap.Trim();
        if (status != OpusMtNativeStatus.Ok || model == IntPtr.Zero)
        {
            if (model != IntPtr.Zero)
            {
                native.Unload(model);
            }

            throw FromNative(status == OpusMtNativeStatus.Ok ? OpusMtNativeStatus.Internal : status, error, $"Could not load pack '{packId}'");
        }

        return new OpusMtPackModel(spec, routePackId, native, new OpusMtModelHandle(native, model));
    }

    /// <summary>Translates up to <see cref="OpusMtTranslatorOptions.MaxBatchSize"/> lines; blocks until the native call returns.</summary>
    public string[] Translate(IReadOnlyList<string> lines, OpusMtNativeTranslateOptions options, CancellationToken cancellationToken)
    {
        if (lines.Count == 0)
        {
            return [];
        }

        byte[] input = OpusMtText.PackUtf8(lines, out int inputLength);
        options.TargetLangToken = _languageTokenAddress;

        // Pinned so the native side can poll it by address; written with a volatile store that the shim reads atomically.
        int[] cancelState = GC.AllocateArray<int>(1, pinned: true);
        IntPtr cancelFlag = Marshal.UnsafeAddrOfPinnedArrayElement(cancelState, 0);
        try
        {
            // Dispose waits for a running callback, so no write can land after this call returns.
            using CancellationTokenRegistration registration = cancellationToken.Register(
                static state => Volatile.Write(ref ((int[])state!)[0], 1),
                cancelState);

            byte[] error = new byte[ErrorCapacity];
            int capacity = lines.Count * ((options.MaxDecodingLength * OutputBytesPerToken) + 1);
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] output = ArrayPool<byte>.Shared.Rent(capacity);
                try
                {
                    int status = Invoke(input, inputLength, lines.Count, ref options, cancelFlag, output, error, out int outputLength);
                    if (status == OpusMtNativeStatus.Ok)
                    {
                        if (Interlocked.Exchange(ref _trimmedAfterFirstTranslate, 1) == 0)
                        {
                            NativeHeap.Trim();
                        }

                        return OpusMtText.UnpackUtf8(output, outputLength, lines.Count);
                    }

                    if (status == OpusMtNativeStatus.Cancelled)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new OpusMtException(OpusMtErrorKind.Internal, "The local translation engine stopped without a cancellation request.");
                    }

                    if (status == OpusMtNativeStatus.BufferTooSmall && attempt == 0 && outputLength <= MaxOutputBytes)
                    {
                        capacity = Math.Max(capacity, outputLength);
                        continue;
                    }

                    throw FromNative(status, error, "Translation failed");
                }
                finally
                {
                    // Cleared: pooled buffers must not keep transcript bytes around.
                    ArrayPool<byte>.Shared.Return(output, clearArray: true);
                }
            }
        }
        finally
        {
            GC.KeepAlive(cancelState);
            GC.KeepAlive(_languageToken);
            ArrayPool<byte>.Shared.Return(input, clearArray: true);
        }
    }

    public void Dispose() => _handle.Dispose();

    private int Invoke(
        byte[] input,
        int inputLength,
        int count,
        ref OpusMtNativeTranslateOptions options,
        IntPtr cancelFlag,
        byte[] output,
        byte[] error,
        out int outputLength)
    {
        bool added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
            return _native.TranslateBatch(
                _handle.DangerousGetHandle(),
                input,
                inputLength,
                count,
                ref options,
                cancelFlag,
                output,
                output.Length,
                out outputLength,
                error,
                error.Length);
        }
        catch (ObjectDisposedException)
        {
            outputLength = 0;
            throw new OpusMtException(OpusMtErrorKind.Internal, "The translation pack was unloaded.");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    private static OpusMtException FromNative(int status, byte[] error, string context)
    {
        OpusMtErrorKind kind = OpusMtNativeStatus.ToErrorKind(status);
        int length = Array.IndexOf(error, (byte)0);
        string detail = OpusMtText.Normalize(Encoding.UTF8.GetString(error, 0, length < 0 ? error.Length : length));
        return new OpusMtException(
            kind,
            detail.Length == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{context} (native status {status}).")
                : $"{context}: {detail}");
    }
}
