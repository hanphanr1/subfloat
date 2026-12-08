namespace SubFloat.Core.Catalog;

/// <summary>Publication status of a catalog entry.</summary>
public enum ModelPublicationState
{
    /// <summary>Entry has pinned download URLs, byte sizes, and SHA-256 hashes and can be downloaded.</summary>
    Published,

    /// <summary>
    /// Entry is cataloged with upstream source provenance and conversion notes, but is not yet hosted for download.
    /// <see cref="ModelDownloader"/> refuses to download it with <see cref="ModelDownloadErrorKind.NotPublished"/>.
    /// </summary>
    Unpublished,
}

/// <summary>Archive download metadata for a pack whose files are extracted from a pinned archive.</summary>
public sealed record ModelCatalogArchive(
    string Format,
    string DownloadUrl,
    long Bytes,
    string Sha256,
    long MaxExtractedBytes = 0);

/// <summary>Immutable metadata for a single file within a multi-file model pack.</summary>
public sealed record ModelCatalogFile(
    string Name,
    string DownloadUrl,
    long Bytes,
    string Sha256,
    string? ArchiveEntryPath = null);

/// <summary>
/// Immutable metadata for a downloadable model from the pinned catalog (SPEC §4.5).
/// Supports legacy single-file entries (<see cref="Files"/> is <c>null</c>), multi-file packs installed atomically
/// as one directory (<see cref="Files"/> non-empty), and explicitly <see cref="ModelPublicationState.Unpublished"/>
/// placeholder entries awaiting hosted URLs and hashes.
/// </summary>
public sealed record ModelCatalogEntry(
    string Id,
    ModelRole Role,
    string FileName,
    string DownloadUrl,
    long Bytes,
    string Sha256,
    string Licence,
    string LicenceUrl,
    string Attribution,
    bool IsDefault = false)
{
    /// <summary>
    /// Explicit file list for a multi-file pack, or <c>null</c> for legacy single-file entries.
    /// Unpublished entries carry an empty list (or <c>null</c>) with <see cref="PublicationState"/> set to
    /// <see cref="ModelPublicationState.Unpublished"/>.
    /// </summary>
    public IReadOnlyList<ModelCatalogFile>? Files { get; init; }

    /// <summary>Archive source metadata when this pack is downloaded as a single compressed archive and verified before extraction.</summary>
    public ModelCatalogArchive? Archive { get; init; }

    /// <summary>Whether this entry is published for download or awaiting hosting.</summary>
    public ModelPublicationState PublicationState { get; init; } = ModelPublicationState.Published;

    /// <summary>Documented upstream repository and pinned revision for unpublished packs awaiting conversion/hosting.</summary>
    public string? UpstreamSource { get; init; }

    /// <summary>Conversion and packaging note explaining how an unpublished pack is produced from <see cref="UpstreamSource"/>.</summary>
    public string? ConversionNote { get; init; }

    /// <summary><c>true</c> when the entry is published and ready to download.</summary>
    public bool IsPublished => PublicationState == ModelPublicationState.Published;

    /// <summary><c>true</c> when the entry is a published multi-file pack installed atomically as a directory.</summary>
    public bool IsMultiFile => Files is not null && PublicationState == ModelPublicationState.Published;

    /// <summary><c>true</c> when the entry is downloaded as a pinned archive and extracted into a verified pack directory.</summary>
    public bool IsArchivePack => Archive is not null && Files is not null && PublicationState == ModelPublicationState.Published;

    /// <summary>
    /// Total expected download byte size (saturates at <see cref="long.MaxValue"/> on overflow).
    /// Returns <see cref="ModelCatalogArchive.Bytes"/> for archive packs, the sum of <see cref="Files"/> for
    /// multi-file packs, <see cref="Bytes"/> for legacy single-file entries, and <c>0</c> for unpublished entries.
    /// </summary>
    public long TotalBytes
    {
        get
        {
            if (PublicationState == ModelPublicationState.Unpublished)
            {
                return 0L;
            }

            if (Archive is not null)
            {
                return Archive.Bytes;
            }

            return InstalledBytes;
        }
    }

    /// <summary>
    /// Total expected installed byte size on disk across all files in the entry (saturates at <see cref="long.MaxValue"/> on overflow).
    /// </summary>
    public long InstalledBytes
    {
        get
        {
            if (PublicationState == ModelPublicationState.Unpublished)
            {
                return 0L;
            }

            if (Files is null)
            {
                return Bytes;
            }

            long total = 0;
            for (int i = 0; i < Files.Count; i++)
            {
                ModelCatalogFile? file = Files[i];
                if (file is null || file.Bytes <= 0)
                {
                    continue;
                }

                total = total > long.MaxValue - file.Bytes ? long.MaxValue : total + file.Bytes;
            }

            return total;
        }
    }

    /// <summary>
    /// Returns the files belonging to this entry: <see cref="Files"/> for multi-file packs, an empty list for
    /// unpublished entries, or a one-element view wrapping the legacy single-file fields.
    /// </summary>
    public IReadOnlyList<ModelCatalogFile> GetFiles()
    {
        if (PublicationState == ModelPublicationState.Unpublished)
        {
            return [];
        }

        if (Files is not null)
        {
            return Files;
        }

        return [new ModelCatalogFile(FileName, DownloadUrl, Bytes, Sha256)];
    }

    /// <summary>Creates a published multi-file model pack entry.</summary>
    public static ModelCatalogEntry CreatePack(
        string id,
        ModelRole role,
        IReadOnlyList<ModelCatalogFile> files,
        string licence,
        string licenceUrl,
        string attribution,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        return new ModelCatalogEntry(
            Id: id,
            Role: role,
            FileName: string.Empty,
            DownloadUrl: string.Empty,
            Bytes: 0,
            Sha256: string.Empty,
            Licence: licence,
            LicenceUrl: licenceUrl,
            Attribution: attribution,
            IsDefault: isDefault)
        {
            Files = [.. files],
            PublicationState = ModelPublicationState.Published,
        };
    }

    /// <summary>Creates a published archive-backed multi-file model pack entry.</summary>
    public static ModelCatalogEntry CreateArchivePack(
        string id,
        ModelRole role,
        ModelCatalogArchive archive,
        IReadOnlyList<ModelCatalogFile> files,
        string licence,
        string licenceUrl,
        string attribution,
        bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(files);
        return new ModelCatalogEntry(
            Id: id,
            Role: role,
            FileName: string.Empty,
            DownloadUrl: string.Empty,
            Bytes: 0,
            Sha256: string.Empty,
            Licence: licence,
            LicenceUrl: licenceUrl,
            Attribution: attribution,
            IsDefault: isDefault)
        {
            Archive = archive,
            Files = [.. files],
            PublicationState = ModelPublicationState.Published,
        };
    }

    /// <summary>Creates an explicitly unpublished catalog entry with documented upstream provenance.</summary>
    public static ModelCatalogEntry CreateUnpublished(
        string id,
        ModelRole role,
        string upstreamSource,
        string conversionNote,
        string licence,
        string licenceUrl,
        string attribution,
        bool isDefault = false) => new(
            Id: id,
            Role: role,
            FileName: string.Empty,
            DownloadUrl: string.Empty,
            Bytes: 0,
            Sha256: string.Empty,
            Licence: licence,
            LicenceUrl: licenceUrl,
            Attribution: attribution,
            IsDefault: isDefault)
        {
            Files = [],
            PublicationState = ModelPublicationState.Unpublished,
            UpstreamSource = upstreamSource,
            ConversionNote = conversionNote,
        };

    public bool Equals(ModelCatalogEntry? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        if (!string.Equals(Id, other.Id, StringComparison.Ordinal)
            || Role != other.Role
            || !string.Equals(FileName, other.FileName, StringComparison.Ordinal)
            || !string.Equals(DownloadUrl, other.DownloadUrl, StringComparison.Ordinal)
            || Bytes != other.Bytes
            || !string.Equals(Sha256, other.Sha256, StringComparison.Ordinal)
            || !string.Equals(Licence, other.Licence, StringComparison.Ordinal)
            || !string.Equals(LicenceUrl, other.LicenceUrl, StringComparison.Ordinal)
            || !string.Equals(Attribution, other.Attribution, StringComparison.Ordinal)
            || IsDefault != other.IsDefault
            || PublicationState != other.PublicationState
            || Archive != other.Archive
            || !string.Equals(UpstreamSource, other.UpstreamSource, StringComparison.Ordinal)
            || !string.Equals(ConversionNote, other.ConversionNote, StringComparison.Ordinal))
        {
            return false;
        }

        if (Files is null)
        {
            return other.Files is null;
        }

        if (other.Files is null || Files.Count != other.Files.Count)
        {
            return false;
        }

        for (int i = 0; i < Files.Count; i++)
        {
            if (Files[i] != other.Files[i])
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id, StringComparer.Ordinal);
        hash.Add(Role);
        hash.Add(FileName, StringComparer.Ordinal);
        hash.Add(DownloadUrl, StringComparer.Ordinal);
        hash.Add(Bytes);
        hash.Add(Sha256, StringComparer.Ordinal);
        hash.Add(Licence, StringComparer.Ordinal);
        hash.Add(LicenceUrl, StringComparer.Ordinal);
        hash.Add(Attribution, StringComparer.Ordinal);
        hash.Add(IsDefault);
        hash.Add(PublicationState);
        hash.Add(Archive);
        hash.Add(UpstreamSource, StringComparer.Ordinal);
        hash.Add(ConversionNote, StringComparer.Ordinal);
        if (Files is not null)
        {
            hash.Add(Files.Count);
            for (int i = 0; i < Files.Count; i++)
            {
                hash.Add(Files[i]);
            }
        }

        return hash.ToHashCode();
    }
}
