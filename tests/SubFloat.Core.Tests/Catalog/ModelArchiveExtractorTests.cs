using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.BZip2;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class ModelArchiveExtractorTests : IDisposable
{
    private readonly string _tempRoot;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ModelArchiveExtractorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "subfloat-archive-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Valid_tar_bz2_extracts_only_expected_files_and_verifies_hashes()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("onnx-int8-model-payload-0123456789");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("<unk>\t0\nthe\t-1.2\n");
        byte[] extraBytes = Encoding.UTF8.GetBytes("ignored-fp32-or-readme-file");

        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./pkg/"));
            WriteRegularFile(writer, "./pkg/README.md", extraBytes);
            WriteRegularFile(writer, "./pkg/model.int8.onnx", modelBytes);
            WriteRegularFile(writer, "./pkg/model.onnx", extraBytes);
            WriteRegularFile(writer, "./pkg/bpe.vocab", vocabBytes);
        });

        string archivePath = WriteTempFile("valid.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "staging-valid");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, modelBytes, vocabBytes);

        await ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(Path.Combine(stagingDir, "model.int8.onnx"), Ct));
        Assert.Equal(vocabBytes, await File.ReadAllBytesAsync(Path.Combine(stagingDir, "bpe.vocab"), Ct));
        Assert.False(File.Exists(Path.Combine(stagingDir, "README.md")));
        Assert.False(File.Exists(Path.Combine(stagingDir, "model.onnx")));
    }

    [Fact]
    public async Task Archive_sha_mismatch_is_rejected_before_decompression()
    {
        // Not even valid bzip2 data: pre-extract SHA check must reject with HashMismatch, never ArchiveError.
        byte[] garbage = Encoding.UTF8.GetBytes("this-is-not-bzip2-at-all");
        string archivePath = WriteTempFile("bad-sha.tar.bz2", garbage);
        string stagingDir = Path.Combine(_tempRoot, "staging-bad-sha");

        ModelCatalogEntry entry = CreateArchiveEntry(
            archiveBytes: garbage,
            modelBytes: Encoding.UTF8.GetBytes("m"),
            vocabBytes: Encoding.UTF8.GetBytes("v"),
            overrideArchiveSha: new string('a', 64));

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.HashMismatch, ex.Kind);
        Assert.False(Directory.Exists(stagingDir));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("pkg/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/windows/system.ini")]
    [InlineData(@"pkg\evil.txt")]
    public async Task Path_traversal_or_rooted_entry_is_rejected(string maliciousPath)
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("ok-model");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("ok-vocab");

        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            WriteRegularFile(writer, "pkg/model.int8.onnx", modelBytes);
            WriteRegularFile(writer, maliciousPath, Encoding.UTF8.GetBytes("pwn"));
            WriteRegularFile(writer, "pkg/bpe.vocab", vocabBytes);
        });

        string archivePath = WriteTempFile("traversal.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "staging-traversal");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, modelBytes, vocabBytes);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.ArchiveError, ex.Kind);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(stagingDir, "model.int8.onnx")));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    public async Task Symlink_and_hardlink_entries_are_rejected(TarEntryType linkType)
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("ok-model");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("ok-vocab");

        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            WriteRegularFile(writer, "pkg/model.int8.onnx", modelBytes);
            var link = new PaxTarEntry(linkType, "pkg/link-entry") { LinkName = "/etc/passwd" };
            writer.WriteEntry(link);
            WriteRegularFile(writer, "pkg/bpe.vocab", vocabBytes);
        });

        string archivePath = WriteTempFile("link.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "staging-link");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, modelBytes, vocabBytes);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.ArchiveError, ex.Kind);
        Assert.False(File.Exists(Path.Combine(stagingDir, "model.int8.onnx")));
    }

    [Fact]
    public async Task Corrupt_or_truncated_bz2_archive_is_rejected()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("ok-model");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("ok-vocab");
        byte[] full = BuildTarBz2(writer =>
        {
            WriteRegularFile(writer, "pkg/model.int8.onnx", modelBytes);
            WriteRegularFile(writer, "pkg/bpe.vocab", vocabBytes);
        });

        // Truncate the archive in half, then pin the truncated archive's SHA so the corruption test hits bzip2/tar decode.
        byte[] truncated = full[..(full.Length / 2)];
        string archivePath = WriteTempFile("truncated.tar.bz2", truncated);
        string stagingDir = Path.Combine(_tempRoot, "staging-truncated");
        ModelCatalogEntry entry = CreateArchiveEntry(truncated, modelBytes, vocabBytes);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.ArchiveError, ex.Kind);
    }

    [Fact]
    public async Task Extracted_file_sha_mismatch_is_rejected_and_cleaned_up()
    {
        byte[] actualModel = Encoding.UTF8.GetBytes("tampered-model-bytes");
        byte[] expectedModel = Encoding.UTF8.GetBytes("expected-model-bytes"); // same length, different SHA
        byte[] vocabBytes = Encoding.UTF8.GetBytes("ok-vocab");

        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            WriteRegularFile(writer, "pkg/model.int8.onnx", actualModel);
            WriteRegularFile(writer, "pkg/bpe.vocab", vocabBytes);
        });

        string archivePath = WriteTempFile("bad-extracted-sha.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "staging-bad-extracted-sha");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, expectedModel, vocabBytes);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.HashMismatch, ex.Kind);
        Assert.False(File.Exists(Path.Combine(stagingDir, "model.int8.onnx")));
    }

    [Fact]
    public async Task Decompression_bomb_exceeding_byte_limit_is_rejected()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("small-model");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("small-vocab");
        byte[] hugeSkipped = new byte[256 * 1024]; // 256 KiB of zeroes compresses to < 100 bytes in bzip2

        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            WriteRegularFile(writer, "pkg/bomb.bin", hugeSkipped);
            WriteRegularFile(writer, "pkg/model.int8.onnx", modelBytes);
            WriteRegularFile(writer, "pkg/bpe.vocab", vocabBytes);
        });

        string archivePath = WriteTempFile("bomb.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "staging-bomb");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, modelBytes, vocabBytes);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            ModelArchiveExtractor.ExtractTarBz2Async(
                entry,
                archivePath,
                stagingDir,
                maxDecompressedStreamBytes: 64 * 1024,
                cancellationToken: Ct));

        Assert.Equal(ModelDownloadErrorKind.ArchiveError, ex.Kind);
    }

    [Fact]
    public async Task Downloader_downloads_verifies_extracts_and_atomically_installs_archive_pack()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("punct-model-int8-onnx-content");
        byte[] vocabBytes = Encoding.UTF8.GetBytes("<unk>\t0\nhello\t-2.5\n");
        byte[] archiveBytes = BuildTarBz2(writer =>
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./pkg/"));
            WriteRegularFile(writer, "./pkg/model.int8.onnx", modelBytes);
            WriteRegularFile(writer, "./pkg/bpe.vocab", vocabBytes);
            WriteRegularFile(writer, "./pkg/README.md", Encoding.UTF8.GetBytes("extra"));
        });

        var store = new ModelStore(Path.Combine(_tempRoot, "store"));
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, modelBytes, vocabBytes);

        using var handler = new StubArchiveHttpHandler(archiveBytes);
        using var downloader = new ModelDownloader(store, handler, disposeHandler: false);

        string installedDir = await downloader.DownloadAsync(entry, cancellationToken: Ct);

        Assert.Equal(store.GetModelDirectory(entry), installedDir);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(Path.Combine(installedDir, "model.int8.onnx"), Ct));
        Assert.Equal(vocabBytes, await File.ReadAllBytesAsync(Path.Combine(installedDir, "bpe.vocab"), Ct));
        Assert.False(File.Exists(Path.Combine(installedDir, "README.md")));
        Assert.False(File.Exists(Path.Combine(installedDir, ModelStore.StagedArchiveFileName + ModelStore.PartialFileSuffix)));
        Assert.False(Directory.Exists(store.GetStagingDirectory(entry)));

        ModelInstallInfo verified = await store.VerifyAsync(entry, Ct);
        Assert.Equal(ModelInstallState.Verified, verified.State);
    }

    [Fact]
    public async Task Malformed_tar_header_maps_to_typed_archive_error_and_cleans_up()
    {
        // Construct a valid bzip2 stream whose inner 512-byte tar header has a valid checksum over garbage octal size/mode fields
        // or malformed PAX header that causes System.Formats.Tar.TarReader to throw FormatException / InvalidDataException.
        byte[] rawTar = new byte[1024];
        Encoding.ASCII.GetBytes("pkg/model.int8.onnx").CopyTo(rawTar, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(rawTar, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(rawTar, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(rawTar, 116);
        Encoding.ASCII.GetBytes("ZZZZZZZZZZZ\0").CopyTo(rawTar, 124); // invalid octal size
        Encoding.ASCII.GetBytes("00000000000\0").CopyTo(rawTar, 136);
        rawTar[156] = (byte)'0';
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(rawTar, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(rawTar, 263);

        // Compute valid tar header checksum so TarReader proceeds to parse the malformed octal fields.
        for (int i = 148; i < 156; i++)
        {
            rawTar[i] = (byte)' ';
        }

        int checksum = 0;
        for (int i = 0; i < 512; i++)
        {
            checksum += rawTar[i];
        }

        string octal = Convert.ToString(checksum, 8).PadLeft(6, '0');
        Encoding.ASCII.GetBytes(octal).CopyTo(rawTar, 148);
        rawTar[154] = 0;
        rawTar[155] = (byte)' ';

        byte[] archiveBytes;
        using (var bz2Out = new MemoryStream())
        {
            using (var bz2 = new BZip2OutputStream(bz2Out) { IsStreamOwner = false })
            {
                bz2.Write(rawTar, 0, rawTar.Length);
            }

            archiveBytes = bz2Out.ToArray();
        }

        byte[] dummyModel = Encoding.UTF8.GetBytes("model");
        byte[] dummyVocab = Encoding.UTF8.GetBytes("vocab");
        ModelCatalogEntry entry = CreateArchiveEntry(archiveBytes, dummyModel, dummyVocab);
        string archivePath = WriteTempFile("malformed-header.tar.bz2", archiveBytes);
        string stagingDir = Path.Combine(_tempRoot, "malformed-staging");
        Directory.CreateDirectory(stagingDir);

        ModelDownloadException ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => ModelArchiveExtractor.ExtractTarBz2Async(entry, archivePath, stagingDir, cancellationToken: Ct));
        Assert.Equal(ModelDownloadErrorKind.ArchiveError, ex.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stagingDir));
    }

    private string WriteTempFile(string name, byte[] bytes)
    {
        string path = Path.Combine(_tempRoot, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] BuildTarBz2(Action<TarWriter> populate)
    {
        using var tarStream = new MemoryStream();
        using (var writer = new TarWriter(tarStream, TarEntryFormat.Pax, leaveOpen: true))
        {
            populate(writer);
        }

        tarStream.Position = 0;
        using var bz2Out = new MemoryStream();
        using (var bz2 = new BZip2OutputStream(bz2Out) { IsStreamOwner = false })
        {
            tarStream.CopyTo(bz2);
        }

        return bz2Out.ToArray();
    }

    private static void WriteRegularFile(TarWriter writer, string name, byte[] content)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(content, writable: false),
        };
        writer.WriteEntry(entry);
    }

    private static ModelCatalogEntry CreateArchiveEntry(
        byte[] archiveBytes,
        byte[] modelBytes,
        byte[] vocabBytes,
        string? overrideArchiveSha = null)
    {
        var archive = new ModelCatalogArchive(
            Format: "tar.bz2",
            DownloadUrl: "https://example.invalid/releases/download/v1/punct.tar.bz2",
            Bytes: archiveBytes.Length,
            Sha256: overrideArchiveSha ?? Sha256Hex(archiveBytes),
            MaxExtractedBytes: Math.Max(1024L, modelBytes.Length + vocabBytes.Length));

        return ModelCatalogEntry.CreateArchivePack(
            id: "test-punct-pack",
            role: ModelRole.Punctuation,
            archive: archive,
            files:
            [
                new ModelCatalogFile("model.int8.onnx", string.Empty, modelBytes.Length, Sha256Hex(modelBytes), "pkg/model.int8.onnx"),
                new ModelCatalogFile("bpe.vocab", string.Empty, vocabBytes.Length, Sha256Hex(vocabBytes), "pkg/bpe.vocab"),
            ],
            licence: "Apache-2.0",
            licenceUrl: "https://spdx.org/licenses/Apache-2.0.html",
            attribution: "Test Punctuation Pack");
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class StubArchiveHttpHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        }
    }
}
