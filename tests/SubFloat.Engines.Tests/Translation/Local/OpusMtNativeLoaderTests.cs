using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>Native library discovery failures, without the real translator library.</summary>
public sealed class OpusMtNativeLoaderTests
{
    [Fact]
    public void Explicit_path_that_is_not_a_library_reports_that_it_could_not_be_loaded()
    {
        string directory = Path.Combine(Path.GetTempPath(), "subfloat-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, OpusMtNative.LibraryFileName);
        File.WriteAllBytes(path, [0x00, 0xFF, 0x13, 0x37, 0x42]);
        try
        {
            var ex = Assert.Throws<OpusMtException>(() => OpusMtNative.Load(path));

            Assert.Equal(OpusMtErrorKind.NativeLibraryUnavailable, ex.Kind);
            Assert.Contains("could not be loaded", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not installed", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(directory, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Library_without_the_shim_exports_is_incompatible()
    {
        string? system = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "kernel32.dll")
            : new[] { "/lib/x86_64-linux-gnu/libm.so.6", "/usr/lib/x86_64-linux-gnu/libm.so.6", "/lib64/libm.so.6" }.FirstOrDefault(File.Exists);
        if (system is null || !File.Exists(system))
        {
            Assert.Skip("No system library to probe.");
        }

        var ex = Assert.Throws<OpusMtException>(() => OpusMtNative.Load(system));

        Assert.Equal(OpusMtErrorKind.IncompatibleNativeLibrary, ex.Kind);
    }
}
