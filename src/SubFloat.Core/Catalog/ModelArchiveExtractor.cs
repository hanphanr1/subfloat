using System.Buffers;
using System.Formats.Tar;
using System.Security.Cryptography;
using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.BZip2;

namespace SubFloat.Core.Catalog;

/// <summary>
/// Securely verifies and extracts pinned <c>.tar.bz2</c> model archives into an isolated staging directory.
/// <para>
/// Security invariants:
/// <list type="bullet">
/// <item>Exact archive byte size and SHA-256 are verified BEFORE decompressing a single byte.</item>
/// <item>Every tar entry path is validated against traversal, rooted paths, backslashes, drive prefixes, and control characters.</item>
/// <item>Symlinks, hardlinks, device nodes, FIFOs, and other non-regular entries are rejected immediately.</item>
/// <item>Only declared expected files are extracted; every extracted path is verified to remain strictly under the staging root.</item>
/// <item>Both total extracted bytes and total decompressed bzip2 stream bytes are strictly bounded to prevent archive bombs.</item>
/// <item>Every extracted file's exact byte length and SHA-256 digest are verified in constant time using a fixed 80 KiB pooled buffer.</item>
/// </list>
/// </para>
/// </summary>
internal static class ModelArchiveExtractor
{
    /// <summary>Default hard ceiling on total decompressed tar bytes read from a bzip2 stream (256 MiB).</summary>
    public const long DefaultMaxDecompressedStreamBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Verifies <paramref name="archivePath"/> against <see cref="ModelCatalogArchive.Bytes"/> and
    /// <see cref="ModelCatalogArchive.Sha256"/>, then extracts only the expected files of <paramref name="entry"/>
    /// into <paramref name="stagingDirectory"/>, verifying every extracted file's byte length and SHA-256.
    /// </summary>
    public static async Task ExtractTarBz2Async(
        ModelCatalogEntry entry,
        string archivePath,
        string stagingDirectory,
        long maxDecompressedStreamBytes = DefaultMaxDecompressedStreamBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);

        ModelCatalogArchive archive = entry.Archive
            ?? throw new ModelDownloadException(
                ModelDownloadErrorKind.ArchiveError,
                entry.Id,
                $"Model '{entry.Id}' does not declare archive metadata.");

        if (!string.Equals(archive.Format, "tar.bz2", StringComparison.OrdinalIgnoreCase))
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.ArchiveError,
                entry.Id,
                $"Unsupported archive format '{archive.Format}' for model '{entry.Id}'.");
        }

        // 1. Verify archive byte size and SHA-256 BEFORE decompressing or extracting a single byte.
        byte[] expectedArchiveHash = Convert.FromHexString(archive.Sha256);
        bool archiveValid = await ModelStore.VerifyFileHashAsync(
            archivePath,
            archive.Bytes,
            expectedArchiveHash,
            onBytesHashed: null,
            cancellationToken).ConfigureAwait(false);
        if (!archiveValid)
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.HashMismatch,
                entry.Id,
                $"Archive SHA-256 or byte-size verification failed for model '{entry.Id}' before extraction.");
        }

        IReadOnlyList<ModelCatalogFile> expectedFiles = entry.GetFiles();
        var expectedByEntryPath = new Dictionary<string, (ModelCatalogFile File, int Index)>(expectedFiles.Count, StringComparer.Ordinal);
        long declaredTotalBytes = 0;
        for (int i = 0; i < expectedFiles.Count; i++)
        {
            ModelCatalogFile file = expectedFiles[i];
            if (!ModelCatalogValidator.IsValidFileName(file.Name)
                || !ModelCatalogValidator.IsValidArchiveEntryPath(file.ArchiveEntryPath, out string normalizedExpectedPath))
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.ArchiveError,
                    entry.Id,
                    $"Model '{entry.Id}' declares an unsafe archive extraction target '{file.Name}'.");
            }

            expectedByEntryPath[normalizedExpectedPath] = (file, i);
            declaredTotalBytes = declaredTotalBytes > long.MaxValue - file.Bytes
                ? long.MaxValue
                : declaredTotalBytes + file.Bytes;
        }

        long maxExtractedBytes = archive.MaxExtractedBytes > 0 ? archive.MaxExtractedBytes : declaredTotalBytes;
        string fullStagingDir = Path.GetFullPath(stagingDirectory);
        string stagingRootWithSep = EnsureTrailingSeparator(fullStagingDir);
        Directory.CreateDirectory(fullStagingDir);

        var extractedFlags = new bool[expectedFiles.Count];
        var writtenPaths = new List<string>(expectedFiles.Count);
        long totalExtractedBytes = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ModelDownloader.CopyBufferSizeBytes);
        byte[] actualFileHash = new byte[SHA256.HashSizeInBytes];

        try
        {
            await using var fileStream = new FileStream(
                archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: ModelDownloader.CopyBufferSizeBytes,
                useAsync: true);

            using var bzipStream = new BZip2InputStream(fileStream);
            using var boundedTarStream = new BoundedReadStream(bzipStream, maxDecompressedStreamBytes, entry.Id);
            await using var tarReader = new TarReader(boundedTarStream, leaveOpen: true);

            while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } tarEntry)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Reject all non-regular, non-directory entry types (symlinks, hardlinks, devices, FIFOs, etc.).
                if (tarEntry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                {
                    continue;
                }

                if (tarEntry.EntryType == TarEntryType.Directory)
                {
                    ValidateDirectoryEntryName(tarEntry.Name, entry.Id);
                    continue;
                }

                if (tarEntry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive for model '{entry.Id}' contains forbidden entry type '{tarEntry.EntryType}'.");
                }

                if (!ModelCatalogValidator.IsValidArchiveEntryPath(tarEntry.Name, out string normalizedEntryPath))
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive for model '{entry.Id}' contains an unsafe entry path.");
                }

                if (!expectedByEntryPath.TryGetValue(normalizedEntryPath, out (ModelCatalogFile File, int Index) expected))
                {
                    // Skip undeclared regular files (e.g. README.md or fp32 weights in upstream archives) without writing to disk.
                    continue;
                }

                if (extractedFlags[expected.Index])
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive for model '{entry.Id}' contains duplicate entry for '{expected.File.Name}'.");
                }

                if (tarEntry.Length < 0 || tarEntry.Length > expected.File.Bytes)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive entry '{expected.File.Name}' for model '{entry.Id}' exceeds expected size ({expected.File.Bytes} bytes).");
                }

                if (totalExtractedBytes > maxExtractedBytes - expected.File.Bytes)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive extraction for model '{entry.Id}' exceeds the {maxExtractedBytes} byte extraction limit.");
                }

                string destinationPath = Path.GetFullPath(Path.Combine(fullStagingDir, expected.File.Name));
                StringComparison pathComparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!destinationPath.StartsWith(stagingRootWithSep, pathComparison))
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive extraction target for '{expected.File.Name}' escapes staging directory.");
                }

                if (ModelStore.IsSymbolicLinkOrReparsePoint(destinationPath))
                {
                    ModelStore.TryUnlinkPath(destinationPath);
                }

                Stream? dataStream = tarEntry.DataStream;
                if (dataStream is null && expected.File.Bytes > 0)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive entry '{expected.File.Name}' for model '{entry.Id}' has no data stream.");
                }

                writtenPaths.Add(destinationPath);
                long entryBytesWritten = 0;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                await using (var destStream = new FileStream(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: ModelDownloader.CopyBufferSizeBytes,
                    useAsync: true))
                {
                    if (dataStream is not null)
                    {
                        Memory<byte> slice = buffer.AsMemory(0, ModelDownloader.CopyBufferSizeBytes);
                        while (true)
                        {
                            int read = await dataStream.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            entryBytesWritten += read;
                            totalExtractedBytes += read;

                            if (entryBytesWritten > expected.File.Bytes || totalExtractedBytes > maxExtractedBytes)
                            {
                                throw new ModelDownloadException(
                                    ModelDownloadErrorKind.ArchiveError,
                                    entry.Id,
                                    $"Archive extraction for model '{entry.Id}' exceeded declared byte limits.");
                            }

                            hasher.AppendData(buffer.AsSpan(0, read));
                            await destStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        }
                    }

                    await destStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    destStream.Flush(flushToDisk: true);
                }

                if (entryBytesWritten != expected.File.Bytes)
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.SizeMismatch,
                        entry.Id,
                        $"Extracted file '{expected.File.Name}' in model '{entry.Id}' had {entryBytesWritten} bytes (expected {expected.File.Bytes}).",
                        expectedBytes: expected.File.Bytes,
                        actualBytes: entryBytesWritten);
                }

                byte[] expectedFileHash = Convert.FromHexString(expected.File.Sha256);
                hasher.GetHashAndReset(actualFileHash);
                if (!CryptographicOperations.FixedTimeEquals(actualFileHash, expectedFileHash))
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.HashMismatch,
                        entry.Id,
                        $"Extracted file '{expected.File.Name}' in model '{entry.Id}' failed SHA-256 verification.");
                }

                extractedFlags[expected.Index] = true;
            }

            for (int i = 0; i < extractedFlags.Length; i++)
            {
                if (!extractedFlags[i])
                {
                    throw new ModelDownloadException(
                        ModelDownloadErrorKind.ArchiveError,
                        entry.Id,
                        $"Archive for model '{entry.Id}' is missing expected file '{expectedFiles[i].Name}'.");
                }
            }
        }
        catch (Exception ex) when (ex is SharpZipBaseException or InvalidDataException or EndOfStreamException or FormatException or ArgumentException)
        {
            CleanupWrittenFiles(writtenPaths);
            throw new ModelDownloadException(
                ModelDownloadErrorKind.ArchiveError,
                entry.Id,
                $"Archive for model '{entry.Id}' is corrupt or truncated.",
                innerException: ex);
        }
        catch
        {
            CleanupWrittenFiles(writtenPaths);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidateDirectoryEntryName(string? name, string modelId)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.ArchiveError,
                modelId,
                $"Archive for model '{modelId}' contains an empty directory entry path.");
        }

        string trimmed = name.TrimEnd('/');
        if (trimmed.Length == 0 || string.Equals(trimmed, ".", StringComparison.Ordinal))
        {
            return;
        }

        if (!ModelCatalogValidator.IsValidArchiveEntryPath(trimmed, out _))
        {
            throw new ModelDownloadException(
                ModelDownloadErrorKind.ArchiveError,
                modelId,
                $"Archive for model '{modelId}' contains an unsafe directory entry path.");
        }
    }

    private static void CleanupWrittenFiles(List<string> paths)
    {
        for (int i = 0; i < paths.Count; i++)
        {
            ModelStore.TryDeleteFile(paths[i]);
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    /// <summary>Wraps a decompressed stream with a hard upper bound on total bytes read to stop archive bombs.</summary>
    private sealed class BoundedReadStream(Stream inner, long maxBytes, string modelId) : Stream
    {
        private long _bytesRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            Account(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            Account(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Account(read);
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void Account(int read)
        {
            if (read <= 0)
            {
                return;
            }

            _bytesRead += read;
            if (_bytesRead > maxBytes)
            {
                throw new ModelDownloadException(
                    ModelDownloadErrorKind.ArchiveError,
                    modelId,
                    $"Archive decompression stream for model '{modelId}' exceeded the {maxBytes} byte safety limit.");
            }
        }
    }
}
