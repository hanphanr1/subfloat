using System.Buffers;
using System.Text.RegularExpressions;
using SubFloat.Core.Settings;

namespace SubFloat.Core.Catalog;

/// <summary>
/// Validates <see cref="ModelCatalogEntry"/> instances and whole model catalogs against security,
/// integrity, path-safety, and commercial-permissive licence policies (SPEC §4.5, §7).
/// </summary>
public static partial class ModelCatalogValidator
{
    /// <summary>Maximum allowed length of a catalog model id or file name (128 characters).</summary>
    public const int MaxIdentifierLength = 128;

    /// <summary>Exact required length of a SHA-256 hex digest (64 ASCII hex characters).</summary>
    public const int Sha256HexLength = 64;

    /// <summary>Maximum number of files permitted in a single multi-file model pack (64).</summary>
    public const int MaxFilesPerPack = 64;

    /// <summary>Maximum permitted byte size for a single model file (16 GiB).</summary>
    public const long MaxFileBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>Maximum permitted aggregate byte size for a multi-file model pack (32 GiB).</summary>
    public const long MaxPackBytes = 32L * 1024 * 1024 * 1024;

    private static readonly SearchValues<char> DisallowedUrlChars = SearchValues.Create("\\\r\n#");

    private static readonly HashSet<string> ApprovedSpdxLicences = new(StringComparer.Ordinal)
    {
        "MIT",
        "Apache-2.0",
        "BSD-2-Clause",
        "BSD-3-Clause",
        "ISC",
        "CC-BY-4.0",
        "CC0-1.0",
        "Unlicense",
        "0BSD",
        "OFL-1.1",
        "Zlib",
        "BSL-1.0",
        "MPL-2.0",
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly string[] FloatingRevisionMarkers =
    [
        "/resolve/main/",
        "/resolve/master/",
        "/raw/main/",
        "/raw/master/",
        "/blob/main/",
        "/blob/master/",
        "/releases/latest/",
    ];

    /// <summary>Validates a single catalog entry and returns all rule violations (empty when valid).</summary>
    public static IReadOnlyList<string> ValidateEntry(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var errors = new List<string>();
        ValidateEntryCore(entry, errors);
        return errors;
    }

    /// <summary>Validates a single catalog entry and throws <see cref="ModelCatalogValidationException"/> on any violation.</summary>
    public static void ValidateEntryAndThrow(ModelCatalogEntry entry)
    {
        IReadOnlyList<string> errors = ValidateEntry(entry);
        if (errors.Count > 0)
        {
            throw new ModelCatalogValidationException(errors);
        }
    }

    /// <summary>Validates a full catalog entry collection, including uniqueness and default-per-role constraints.</summary>
    public static IReadOnlyList<string> ValidateCatalog(IReadOnlyList<ModelCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var errors = new List<string>();

        if (entries.Count == 0)
        {
            errors.Add("Catalog must contain at least one entry.");
            return errors;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultByRole = new Dictionary<ModelRole, string>();

        for (int i = 0; i < entries.Count; i++)
        {
            ModelCatalogEntry? entry = entries[i];
            if (entry is null)
            {
                errors.Add($"Catalog entry at index {i} is null.");
                continue;
            }

            ValidateEntryCore(entry, errors);

            if (!string.IsNullOrEmpty(entry.Id) && !seenIds.Add(entry.Id))
            {
                errors.Add($"Duplicate model id '{entry.Id}'.");
            }

            if (entry.IsDefault && Enum.IsDefined(entry.Role))
            {
                if (defaultByRole.TryGetValue(entry.Role, out string? existingDefault))
                {
                    errors.Add($"Multiple default models declared for role '{entry.Role}': '{existingDefault}' and '{entry.Id}'.");
                }
                else
                {
                    defaultByRole[entry.Role] = entry.Id;
                }
            }
        }

        return errors;
    }

    /// <summary>Validates a full catalog and throws <see cref="ModelCatalogValidationException"/> on any violation.</summary>
    public static void ValidateCatalogAndThrow(IReadOnlyList<ModelCatalogEntry> entries)
    {
        IReadOnlyList<string> errors = ValidateCatalog(entries);
        if (errors.Count > 0)
        {
            throw new ModelCatalogValidationException(errors);
        }
    }

    /// <summary>Returns <c>true</c> if <paramref name="id"/> is a safe single path segment (<c>[a-z0-9._-]</c>, no <c>..</c>).</summary>
    public static bool IsValidModelId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdentifierLength)
        {
            return false;
        }

        if (!ModelIdRegex().IsMatch(id))
        {
            return false;
        }

        if (id.Contains("..", StringComparison.Ordinal) || id.EndsWith('.'))
        {
            return false;
        }

        return !IsWindowsReservedName(id);
    }

    /// <summary>Returns <c>true</c> if <paramref name="fileName"/> is a safe single file name that cannot traverse paths or collide with <c>.part</c>.</summary>
    public static bool IsValidFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length > MaxIdentifierLength)
        {
            return false;
        }

        if (!FileNameRegex().IsMatch(fileName))
        {
            return false;
        }

        if (fileName.Contains("..", StringComparison.Ordinal)
            || fileName.EndsWith('.')
            || fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !IsWindowsReservedName(fileName);
    }

    /// <summary>Returns <c>true</c> if <paramref name="sha256"/> is exactly 64 ASCII hexadecimal characters.</summary>
    public static bool IsValidSha256(string? sha256)
    {
        if (string.IsNullOrEmpty(sha256) || sha256.Length != Sha256HexLength)
        {
            return false;
        }

        for (int i = 0; i < sha256.Length; i++)
        {
            if (!Uri.IsHexDigit(sha256[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns <c>true</c> if <paramref name="url"/> is an absolute HTTPS URL without user-info, fragment, or control characters.</summary>
    public static bool IsHttpsUrl(string? url, bool allowQuery, out Uri? parsedUri)
    {
        parsedUri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        string trimmed = url.Trim();
        if (!string.Equals(trimmed, url, StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.AsSpan().IndexOfAny(DisallowedUrlChars) >= 0)
        {
            return false;
        }

        if (!allowQuery && trimmed.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.Host.Length == 0
            || uri.UserInfo.Length > 0
            || uri.Fragment.Length > 0)
        {
            return false;
        }

        if (!allowQuery && uri.Query.Length > 0)
        {
            return false;
        }

        parsedUri = uri;
        return true;
    }

    private static void ValidateEntryCore(ModelCatalogEntry entry, List<string> errors)
    {
        string label = string.IsNullOrWhiteSpace(entry.Id) ? "<unknown>" : entry.Id;

        if (!IsValidModelId(entry.Id))
        {
            errors.Add($"Model '{label}': id must match [a-z0-9][a-z0-9._-]{{0,127}}, contain no '..', no trailing '.', and no reserved device name.");
        }

        if (!Enum.IsDefined(entry.Role))
        {
            errors.Add($"Model '{label}': role '{entry.Role}' is not defined.");
        }

        if (!Enum.IsDefined(entry.PublicationState))
        {
            errors.Add($"Model '{label}': publicationState '{entry.PublicationState}' is not defined.");
        }
        else if (entry.PublicationState == ModelPublicationState.Unpublished)
        {
            ValidateUnpublishedEntry(label, entry, errors);
        }
        else if (entry.Archive is not null)
        {
            ValidateArchivePack(label, entry, errors);
        }
        else if (entry.Files is not null)
        {
            ValidateMultiFilePack(label, entry, errors);
        }
        else
        {
            ValidateSingleFileEntry(label, entry, errors);
        }

        ValidateLicence(label, entry.Licence, errors);

        if (!IsHttpsUrl(entry.LicenceUrl, allowQuery: false, out _) || !SettingsUrl.IsAllowed(entry.LicenceUrl))
        {
            errors.Add($"Model '{label}': licenceUrl must be a plain https:// URL without user-info, query, or fragment.");
        }

        if (string.IsNullOrWhiteSpace(entry.Attribution))
        {
            errors.Add($"Model '{label}': attribution is required.");
        }
    }

    private static void ValidateSingleFileEntry(string label, ModelCatalogEntry entry, List<string> errors)
    {
        if (!IsValidFileName(entry.FileName))
        {
            errors.Add($"Model '{label}': fileName '{entry.FileName}' must be a safe single file name and must not end with '.part'.");
        }

        if (!IsHttpsUrl(entry.DownloadUrl, allowQuery: false, out Uri? downloadUri))
        {
            errors.Add($"Model '{label}': downloadUrl must be a plain https:// URL without user-info, query, or fragment.");
        }
        else if (HasFloatingRevision(downloadUri!.AbsolutePath))
        {
            errors.Add($"Model '{label}': downloadUrl must pin an immutable revision rather than a floating branch reference.");
        }

        if (entry.Bytes <= 0 || entry.Bytes > MaxFileBytes)
        {
            errors.Add($"Model '{label}': bytes must be between 1 and {MaxFileBytes}.");
        }

        if (!IsValidSha256(entry.Sha256))
        {
            errors.Add($"Model '{label}': sha256 must be exactly 64 hexadecimal characters.");
        }
    }

    private static void ValidateMultiFilePack(string label, ModelCatalogEntry entry, List<string> errors)
    {
        if (!string.IsNullOrEmpty(entry.FileName)
            || !string.IsNullOrEmpty(entry.DownloadUrl)
            || !string.IsNullOrEmpty(entry.Sha256)
            || entry.Bytes != 0)
        {
            errors.Add($"Model '{label}': multi-file pack entries must not mix legacy single-file fields with 'files'.");
        }

        IReadOnlyList<ModelCatalogFile> files = entry.Files!;
        if (files.Count == 0)
        {
            errors.Add($"Model '{label}': published multi-file pack must declare at least one file.");
            return;
        }

        if (files.Count > MaxFilesPerPack)
        {
            errors.Add($"Model '{label}': pack declares {files.Count} files, exceeding the limit of {MaxFilesPerPack}.");
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long packTotalBytes = 0;
        bool packCapReported = false;

        for (int i = 0; i < files.Count; i++)
        {
            ModelCatalogFile? file = files[i];
            if (file is null)
            {
                errors.Add($"Model '{label}': file at index {i} is null.");
                continue;
            }

            string fileLabel = string.IsNullOrWhiteSpace(file.Name) ? $"#{i}" : file.Name;

            if (!IsValidFileName(file.Name))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': name must be a safe single file name ([A-Za-z0-9][A-Za-z0-9._-], no '..', no '.part', no reserved names).");
            }
            else if (!seenNames.Add(file.Name))
            {
                errors.Add($"Model '{label}' file '{file.Name}': duplicate file name in pack.");
            }

            if (!IsHttpsUrl(file.DownloadUrl, allowQuery: false, out Uri? downloadUri))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': downloadUrl must be a plain https:// URL without user-info, query, or fragment.");
            }
            else if (HasFloatingRevision(downloadUri!.AbsolutePath))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': downloadUrl must pin an immutable revision rather than a floating branch reference.");
            }

            if (file.Bytes <= 0 || file.Bytes > MaxFileBytes)
            {
                errors.Add($"Model '{label}' file '{fileLabel}': bytes must be between 1 and {MaxFileBytes}.");
            }
            else if (!packCapReported)
            {
                if (packTotalBytes > MaxPackBytes - file.Bytes)
                {
                    errors.Add($"Model '{label}': aggregate pack size exceeds the {MaxPackBytes} byte limit.");
                    packCapReported = true;
                }
                else
                {
                    packTotalBytes += file.Bytes;
                }
            }

            if (!IsValidSha256(file.Sha256))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': sha256 must be exactly 64 hexadecimal characters.");
            }
        }
    }

    private static void ValidateArchivePack(string label, ModelCatalogEntry entry, List<string> errors)
    {
        if (!string.IsNullOrEmpty(entry.FileName)
            || !string.IsNullOrEmpty(entry.DownloadUrl)
            || !string.IsNullOrEmpty(entry.Sha256)
            || entry.Bytes != 0)
        {
            errors.Add($"Model '{label}': archive pack entries must not mix legacy single-file fields with 'archive'.");
        }

        ModelCatalogArchive archive = entry.Archive!;
        if (!string.Equals(archive.Format, "tar.bz2", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Model '{label}': archive format '{archive.Format}' is not supported (expected 'tar.bz2').");
        }

        if (!IsHttpsUrl(archive.DownloadUrl, allowQuery: false, out Uri? archiveUri))
        {
            errors.Add($"Model '{label}': archive downloadUrl must be a plain https:// URL without user-info, query, or fragment.");
        }
        else if (HasFloatingRevision(archiveUri!.AbsolutePath))
        {
            errors.Add($"Model '{label}': archive downloadUrl must pin an immutable revision rather than a floating branch reference.");
        }

        if (archive.Bytes <= 0 || archive.Bytes > MaxFileBytes)
        {
            errors.Add($"Model '{label}': archive bytes must be between 1 and {MaxFileBytes}.");
        }

        if (!IsValidSha256(archive.Sha256))
        {
            errors.Add($"Model '{label}': archive sha256 must be exactly 64 hexadecimal characters.");
        }

        if (archive.MaxExtractedBytes < 0 || archive.MaxExtractedBytes > MaxPackBytes)
        {
            errors.Add($"Model '{label}': archive maxExtractedBytes must be between 0 and {MaxPackBytes}.");
        }

        IReadOnlyList<ModelCatalogFile>? files = entry.Files;
        if (files is null || files.Count == 0)
        {
            errors.Add($"Model '{label}': archive pack must declare at least one extracted file.");
            return;
        }

        if (files.Count > MaxFilesPerPack)
        {
            errors.Add($"Model '{label}': pack declares {files.Count} files, exceeding the limit of {MaxFilesPerPack}.");
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEntryPaths = new HashSet<string>(StringComparer.Ordinal);
        long packTotalBytes = 0;
        bool packCapReported = false;

        for (int i = 0; i < files.Count; i++)
        {
            ModelCatalogFile? file = files[i];
            if (file is null)
            {
                errors.Add($"Model '{label}': file at index {i} is null.");
                continue;
            }

            string fileLabel = string.IsNullOrWhiteSpace(file.Name) ? $"#{i}" : file.Name;

            if (!IsValidFileName(file.Name))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': name must be a safe single file name ([A-Za-z0-9][A-Za-z0-9._-], no '..', no '.part', no reserved names).");
            }
            else if (!seenNames.Add(file.Name))
            {
                errors.Add($"Model '{label}' file '{file.Name}': duplicate file name in pack.");
            }

            if (!string.IsNullOrEmpty(file.DownloadUrl))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': archive pack files must not specify per-file downloadUrl.");
            }

            if (!IsValidArchiveEntryPath(file.ArchiveEntryPath, out string normalizedPath))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': archiveEntryPath must be a safe relative POSIX path with no traversal.");
            }
            else if (!seenEntryPaths.Add(normalizedPath))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': duplicate archiveEntryPath '{normalizedPath}'.");
            }

            if (file.Bytes <= 0 || file.Bytes > MaxFileBytes)
            {
                errors.Add($"Model '{label}' file '{fileLabel}': bytes must be between 1 and {MaxFileBytes}.");
            }
            else if (!packCapReported)
            {
                if (packTotalBytes > MaxPackBytes - file.Bytes)
                {
                    errors.Add($"Model '{label}': aggregate pack size exceeds the {MaxPackBytes} byte limit.");
                    packCapReported = true;
                }
                else
                {
                    packTotalBytes += file.Bytes;
                }
            }

            if (!IsValidSha256(file.Sha256))
            {
                errors.Add($"Model '{label}' file '{fileLabel}': sha256 must be exactly 64 hexadecimal characters.");
            }
        }

        if (archive.MaxExtractedBytes > 0 && packTotalBytes > archive.MaxExtractedBytes)
        {
            errors.Add($"Model '{label}': expected extracted file bytes ({packTotalBytes}) exceed archive maxExtractedBytes ({archive.MaxExtractedBytes}).");
        }
    }

    /// <summary>Validates and normalizes a relative POSIX archive entry path, rejecting rooted paths, backslashes, drive prefixes, and traversal.</summary>
    public static bool IsValidArchiveEntryPath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        ReadOnlySpan<char> span = path.AsSpan();
        while (span.StartsWith("./", StringComparison.Ordinal))
        {
            span = span[2..];
        }

        if (span.IsEmpty || span[0] == '/' || span[^1] == '/')
        {
            return false;
        }

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c < 0x20 || c == '\\' || c == ':')
            {
                return false;
            }
        }

        int start = 0;
        while (start < span.Length)
        {
            int slash = span[start..].IndexOf('/');
            ReadOnlySpan<char> segment = slash < 0 ? span[start..] : span.Slice(start, slash);
            if (segment.IsEmpty || segment.Equals(".", StringComparison.Ordinal) || segment.Equals("..", StringComparison.Ordinal))
            {
                return false;
            }

            if (slash < 0)
            {
                break;
            }

            start += slash + 1;
        }

        normalized = span.ToString();
        return true;
    }

    private static void ValidateUnpublishedEntry(string label, ModelCatalogEntry entry, List<string> errors)
    {
        if (entry.Archive is not null)
        {
            errors.Add($"Model '{label}': unpublished entries must not populate 'archive'.");
        }

        if (entry.Files is { Count: > 0 })
        {
            errors.Add($"Model '{label}': unpublished entries must have an empty file list.");
        }

        if (!string.IsNullOrEmpty(entry.FileName)
            || !string.IsNullOrEmpty(entry.DownloadUrl)
            || !string.IsNullOrEmpty(entry.Sha256)
            || entry.Bytes != 0)
        {
            errors.Add($"Model '{label}': unpublished entries must not populate single-file download fields.");
        }

        if (string.IsNullOrWhiteSpace(entry.UpstreamSource))
        {
            errors.Add($"Model '{label}': unpublished entries must document an upstreamSource revision.");
        }

        if (string.IsNullOrWhiteSpace(entry.ConversionNote))
        {
            errors.Add($"Model '{label}': unpublished entries must document a conversionNote.");
        }
    }

    private static void ValidateLicence(string label, string? licence, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(licence))
        {
            errors.Add($"Model '{label}': licence SPDX identifier is required.");
            return;
        }

        string trimmed = licence.Trim();
        if (!string.Equals(trimmed, licence, StringComparison.Ordinal))
        {
            errors.Add($"Model '{label}': licence must not contain leading or trailing whitespace.");
            return;
        }

        if (IsNonCommercialOrRestrictedLicence(trimmed))
        {
            errors.Add($"Model '{label}': non-commercial or restricted licence '{trimmed}' is prohibited.");
            return;
        }

        if (!ApprovedSpdxLicences.Contains(trimmed))
        {
            errors.Add($"Model '{label}': licence '{trimmed}' is not in the approved permissive SPDX list.");
        }
    }

    private static bool IsNonCommercialOrRestrictedLicence(string licence)
    {
        if (licence.Contains("-NC", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("NonCommercial", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("Non-Commercial", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("Research", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("Community", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("Gated", StringComparison.OrdinalIgnoreCase)
            || licence.Contains("Proprietary", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool HasFloatingRevision(string absolutePath)
    {
        for (int i = 0; i < FloatingRevisionMarkers.Length; i++)
        {
            if (absolutePath.Contains(FloatingRevisionMarkers[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWindowsReservedName(string identifier)
    {
        int dotIndex = identifier.IndexOf('.');
        string baseName = dotIndex >= 0 ? identifier[..dotIndex] : identifier;
        return WindowsReservedNames.Contains(baseName);
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelIdRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileNameRegex();
}

/// <summary>Thrown when a model catalog or catalog entry fails validation.</summary>
public sealed class ModelCatalogValidationException : Exception
{
    public ModelCatalogValidationException(IReadOnlyList<string> errors)
        : base(BuildMessage(errors))
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(IReadOnlyList<string> errors)
    {
        if (errors is null || errors.Count == 0)
        {
            return "Model catalog validation failed.";
        }

        return $"Model catalog validation failed ({errors.Count} error(s)): {string.Join("; ", errors)}";
    }
}
