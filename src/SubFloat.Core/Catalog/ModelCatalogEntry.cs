namespace SubFloat.Core.Catalog;

/// <summary>
/// Immutable metadata for one downloadable model weight file from the pinned catalog (SPEC §4.5).
/// <para>
/// Limitation: the schema describes exactly one file per entry. Multi-file packs (e.g. a CTranslate2 Opus-MT model:
/// <c>model.bin</c> plus vocabulary and SentencePiece files) cannot be expressed yet, which is why the default
/// translation entry is absent; multi-file or archive entries are a follow-up for the translation engine item.
/// </para>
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
