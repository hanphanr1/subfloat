namespace SubFloat.Core.Catalog;

/// <summary>
/// Immutable metadata for one downloadable model weight file from the pinned catalog (SPEC §4.5).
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
    bool IsDefault = false);
