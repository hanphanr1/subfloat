using System.Runtime.InteropServices;
using System.Text;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>
/// Exercises the real native library without model packs: ABI version and typed error returns across the C boundary.
/// Skipped unless <c>SUBFLOAT_CT2_NATIVE</c> names the built library.
/// </summary>
[Trait("Category", "LocalMt")]
[Collection(LocalMtCollection.Name)]
public sealed class OpusMtNativeSmokeTests
{
    [Fact]
    public void Library_reports_the_expected_abi_version()
    {
        OpusMtNative native = LoadOrSkip();
        Assert.Equal(OpusMtNative.ExpectedAbiVersion, native.AbiVersion());
    }

    [Fact]
    public void Missing_pack_directory_with_non_ascii_name_returns_load_failed()
    {
        OpusMtNative native = LoadOrSkip();
        string directory = Path.Combine(Path.GetTempPath(), "subfloat-thư-mục-日本-" + Guid.NewGuid().ToString("N"));

        (int status, IntPtr model, string message) = Load(native, directory);

        Assert.Equal(OpusMtNativeStatus.LoadFailed, status);
        Assert.Equal(IntPtr.Zero, model);
        Assert.Contains("source.spm", message);
    }

    [Fact]
    public void Corrupt_pack_files_return_load_failed_without_crashing()
    {
        OpusMtNative native = LoadOrSkip();
        string directory = Path.Combine(Path.GetTempPath(), "subfloat-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string file in new[] { "source.spm", "target.spm", "model.bin", "config.json" })
            {
                File.WriteAllBytes(Path.Combine(directory, file), [0x00, 0xFF, 0x13, 0x37]);
            }

            (int status, IntPtr model, string message) = Load(native, directory);

            Assert.Equal(OpusMtNativeStatus.LoadFailed, status);
            Assert.Equal(IntPtr.Zero, model);
            Assert.NotEmpty(message);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Invalid_arguments_return_typed_errors()
    {
        OpusMtNative native = LoadOrSkip();
        var loadOptions = new OpusMtNativeLoadOptions { StructSize = Marshal.SizeOf<OpusMtNativeLoadOptions>(), IntraThreads = 0, InterThreads = 1 };
        byte[] error = new byte[256];
        int loadStatus = native.Load(Encoding.UTF8.GetBytes("x\0"), ref loadOptions, out IntPtr model, error, error.Length);

        var options = new OpusMtNativeTranslateOptions
        {
            StructSize = Marshal.SizeOf<OpusMtNativeTranslateOptions>(),
            BeamSize = 1,
            NoRepeatNgramSize = 3,
            RepetitionPenalty = 1.2f,
            MaxInputTokens = 256,
            MaxDecodingLength = 256,
        };
        byte[] input = Encoding.UTF8.GetBytes("hello\0");
        byte[] output = new byte[64];
        int translateStatus = native.TranslateBatch(
            IntPtr.Zero, input, input.Length, 1, ref options, IntPtr.Zero, output, output.Length, out int outputLength, error, error.Length);

        Assert.Equal(OpusMtNativeStatus.InvalidArgument, loadStatus);
        Assert.Equal(IntPtr.Zero, model);
        Assert.Equal(OpusMtNativeStatus.InvalidArgument, translateStatus);
        Assert.Equal(0, outputLength);
        native.Unload(IntPtr.Zero);
    }

    private static (int Status, IntPtr Model, string Message) Load(OpusMtNative native, string directory)
    {
        var options = new OpusMtNativeLoadOptions { StructSize = Marshal.SizeOf<OpusMtNativeLoadOptions>(), IntraThreads = 1, InterThreads = 1 };
        byte[] error = new byte[512];
        int status = native.Load(Encoding.UTF8.GetBytes(directory + "\0"), ref options, out IntPtr model, error, error.Length);
        int length = Array.IndexOf(error, (byte)0);
        return (status, model, Encoding.UTF8.GetString(error, 0, length < 0 ? error.Length : length));
    }

    private static OpusMtNative LoadOrSkip()
    {
        string? path = Environment.GetEnvironmentVariable(OpusMtNative.LibraryPathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Assert.Skip($"{OpusMtNative.LibraryPathEnvironmentVariable} does not name the native library.");
        }

        return OpusMtNative.Load(path);
    }
}
