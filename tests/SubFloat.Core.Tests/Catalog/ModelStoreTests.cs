using System.Security.Cryptography;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class ModelStoreTests
{
    [Fact]
    public void ResolveRootDirectory_prefers_SUBFLOAT_MODEL_DIR_over_default_path()
    {
        using var envDir = new TempDirectory();
        using var defaultDir = new TempDirectory();

        string resolved = ModelStore.ResolveRootDirectory(
            defaultDir.Path,
            name => name == ModelStore.ModelDirEnvironmentVariable ? envDir.Path : null);

        Assert.Equal(Path.GetFullPath(envDir.Path), resolved);

        string fallback = ModelStore.ResolveRootDirectory(
            defaultDir.Path,
            _ => "   ");

        Assert.Equal(Path.GetFullPath(defaultDir.Path), fallback);
    }

    [Fact]
    public void FromPaths_uses_AppPaths_ModelsDirectory_when_env_var_absent()
    {
        using var dataDir = new TempDirectory();
        AppPaths paths = AppPaths.Resolve(dataDir.Path, dataDirOverride: dataDir.Path);

        ModelStore store = ModelStore.FromPaths(paths, _ => null);

        Assert.Equal(Path.GetFullPath(paths.ModelsDirectory), store.RootDirectory);
    }

    [Theory]
    [InlineData("../escape", "model.bin")]
    [InlineData("a..b", "model.bin")]
    [InlineData("a/b", "model.bin")]
    [InlineData("valid-id", "../escape.bin")]
    [InlineData("valid-id", "sub/model.bin")]
    [InlineData("valid-id", "model.bin.part")]
    public void ModelStore_blocks_path_traversal_for_unvalidated_entries(string id, string fileName)
    {
        using var root = new TempDirectory();
        var store = new ModelStore(root.Path);
        ModelCatalogEntry unsafeEntry = CreateEntry(id, fileName, [1, 2, 3]);

        Assert.Throws<ModelCatalogValidationException>(() => store.GetModelPath(unsafeEntry));
        Assert.Throws<ModelCatalogValidationException>(() => store.GetPartialPath(unsafeEntry));
    }

    [Fact(Timeout = 15_000)]
    public async Task Partial_file_is_never_reported_as_installed()
    {
        using var root = new TempDirectory();
        var store = new ModelStore(root.Path);
        byte[] data = CreateBytes(4096);
        ModelCatalogEntry entry = CreateEntry("test-model", "test.bin", data);

        string partPath = store.GetPartialPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, data, TestContext.Current.CancellationToken);

        ModelInstallInfo info = store.GetInstallInfo(entry);
        Assert.Equal(ModelInstallState.Partial, info.State);
        Assert.False(info.IsInstalled);
        Assert.Equal(data.Length, info.PartialBytes);

        ModelInstallInfo verified = await store.VerifyAsync(entry, TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Partial, verified.State);
        Assert.False(verified.IsInstalled);
    }

    [Fact(Timeout = 15_000)]
    public async Task VerifyAsync_distinguishes_verified_corrupt_size_and_corrupt_hash()
    {
        using var root = new TempDirectory();
        var store = new ModelStore(root.Path);
        byte[] data = CreateBytes(120_000);
        ModelCatalogEntry entry = CreateEntry("verify-model", "verify.bin", data);

        string finalPath = store.GetModelPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        // 1. Valid file
        await File.WriteAllBytesAsync(finalPath, data, TestContext.Current.CancellationToken);
        Assert.True(store.GetInstallInfo(entry).IsInstalled);
        Assert.Equal(ModelInstallState.Installed, store.GetInstallInfo(entry).State);

        ModelInstallInfo verified = await store.VerifyAsync(entry, TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Verified, verified.State);
        Assert.True(verified.IsInstalled);

        // 2. Single flipped bit in final file (same size, wrong hash)
        byte[] corrupted = (byte[])data.Clone();
        corrupted[^1] ^= 0x01;
        await File.WriteAllBytesAsync(finalPath, corrupted, TestContext.Current.CancellationToken);

        ModelInstallInfo badHash = await store.VerifyAsync(entry, TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Corrupt, badHash.State);
        Assert.False(badHash.IsInstalled);

        // 3. Wrong size final file
        await File.WriteAllBytesAsync(finalPath, data[..100], TestContext.Current.CancellationToken);
        ModelInstallInfo badSize = store.GetInstallInfo(entry);
        Assert.Equal(ModelInstallState.Corrupt, badSize.State);
        Assert.False(badSize.IsInstalled);

        // 4. Delete cleans everything
        Assert.True(store.Delete(entry));
        Assert.Equal(ModelInstallState.NotInstalled, store.GetInstallInfo(entry).State);
    }

    private static byte[] CreateBytes(int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        return bytes;
    }

    private static ModelCatalogEntry CreateEntry(string id, string fileName, byte[] content) => new(
        Id: id,
        Role: ModelRole.Asr,
        FileName: fileName,
        DownloadUrl: "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/" + fileName,
        Bytes: content.Length,
        Sha256: Convert.ToHexStringLower(SHA256.HashData(content)),
        Licence: "MIT",
        LicenceUrl: "https://spdx.org/licenses/MIT.html",
        Attribution: "Test Authors");
}
