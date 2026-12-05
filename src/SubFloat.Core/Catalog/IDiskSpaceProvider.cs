namespace SubFloat.Core.Catalog;

/// <summary>Abstracts free-disk-space queries so downloads can fail fast before transfer and be tested deterministically.</summary>
public interface IDiskSpaceProvider
{
    /// <summary>
    /// Returns the available free space in bytes on the volume containing <paramref name="directoryPath"/>.
    /// Throws (<see cref="IOException"/>, <see cref="ArgumentException"/>, ...) when it cannot be determined;
    /// <see cref="ModelDownloader"/> then skips its pre-check.
    /// </summary>
    long GetAvailableFreeSpace(string directoryPath);
}

/// <summary>
/// Default <see cref="IDiskSpaceProvider"/> backed by <see cref="DriveInfo"/>.
/// Limits: on Windows it queries the drive root, so UNC paths (<c>\\server\share</c>) throw and a folder-mounted
/// volume reports its host drive's free space; the downloader treats both as best effort.
/// </summary>
public sealed class DriveInfoDiskSpaceProvider : IDiskSpaceProvider
{
    public static DriveInfoDiskSpaceProvider Instance { get; } = new();

    public long GetAvailableFreeSpace(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        string fullPath = Path.GetFullPath(directoryPath);

        if (OperatingSystem.IsWindows())
        {
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                throw new IOException($"Could not determine drive root for '{directoryPath}'.");
            }

            return new DriveInfo(root).AvailableFreeSpace;
        }

        // On Unix, resolve the nearest existing directory so DriveInfo queries the actual mount point via statvfs.
        string? probe = fullPath;
        while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
        {
            string? parent = Path.GetDirectoryName(probe);
            if (string.Equals(parent, probe, StringComparison.Ordinal))
            {
                break;
            }

            probe = parent;
        }

        string target = !string.IsNullOrEmpty(probe) && Directory.Exists(probe)
            ? probe
            : Path.GetPathRoot(fullPath) ?? "/";

        return new DriveInfo(target).AvailableFreeSpace;
    }
}
