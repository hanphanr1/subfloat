namespace SubFloat.Core.Catalog;

/// <summary>Local file operations used by <see cref="ModelDownloader"/> to write and install a <c>.part</c> file.</summary>
internal interface IModelFileOperations
{
    /// <summary>
    /// Opens <paramref name="partPath"/> for writing, positioned at <paramref name="offset"/>.
    /// Offset 0 creates or truncates the file; a positive offset truncates the file to that length first.
    /// </summary>
    Stream OpenPartForWrite(string partPath, long offset);

    /// <summary>Forces the file contents to stable storage (<c>fsync</c> / <c>FlushFileBuffers</c>).</summary>
    void FlushToDisk(string path);

    /// <summary>Atomically renames <paramref name="sourcePath"/> over <paramref name="destinationPath"/>.</summary>
    void Move(string sourcePath, string destinationPath);

    /// <summary>Atomically publishes staged directory <paramref name="sourceDirectory"/> to <paramref name="destinationDirectory"/>.</summary>
    void MoveDirectory(string sourceDirectory, string destinationDirectory);
}

internal sealed class ModelFileOperations : IModelFileOperations
{
    public static ModelFileOperations Instance { get; } = new();

    public Stream OpenPartForWrite(string partPath, long offset)
    {
        // bufferSize 0: every write goes straight to the OS, so nothing is lost or re-thrown from Dispose
        // when a write fails (disk full) or the transfer is cancelled.
        var stream = new FileStream(
            partPath,
            offset == 0 ? FileMode.Create : FileMode.Open,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 0,
            useAsync: true);

        if (offset > 0)
        {
            try
            {
                stream.SetLength(offset);
                stream.Seek(offset, SeekOrigin.Begin);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        return stream;
    }

    public void FlushToDisk(string path)
    {
        // FlushFileBuffers on Windows needs a writable handle.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        stream.Flush(flushToDisk: true);
    }

    public void Move(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: true);

    public void MoveDirectory(string sourceDirectory, string destinationDirectory)
    {
        if (ModelStore.IsSymbolicLinkOrReparsePoint(destinationDirectory))
        {
            ModelStore.TryUnlinkPath(destinationDirectory);
            Directory.Move(sourceDirectory, destinationDirectory);
            return;
        }

        if (!Directory.Exists(destinationDirectory))
        {
            Directory.Move(sourceDirectory, destinationDirectory);
            return;
        }

        // Destination directory already exists (e.g. corrupt or half-installed leftovers): swap safely.
        string parent = Path.GetDirectoryName(destinationDirectory)!;
        string name = Path.GetFileName(destinationDirectory);
        string backupDir = Path.Combine(parent, $".{name}.replacing.{Guid.NewGuid():N}");

        Directory.Move(destinationDirectory, backupDir);
        try
        {
            Directory.Move(sourceDirectory, destinationDirectory);
        }
        catch
        {
            try
            {
                if (!Directory.Exists(destinationDirectory) && Directory.Exists(backupDir))
                {
                    Directory.Move(backupDir, destinationDirectory);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }

        ModelStore.SafeDeleteDirectoryNoFollow(backupDir, ModelStore.EnsureTrailingSeparator(parent));
    }
}
