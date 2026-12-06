using SubFloat.Core.Catalog;

namespace SubFloat.App.Features.About;

public enum NoticeCategory
{
    Package,
    ToolingPackage,
    NativeLibrary,
    Font,
    Model,
    Dataset,
}

public enum NoticesLoadState
{
    Idle,
    Loaded,
    Missing,
    Error,
}

public sealed record ThirdPartyNoticeEntry(
    string Name,
    string Version,
    string Licence,
    string Attribution,
    string? Url,
    NoticeCategory Category)
{
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
}

public sealed record ThirdPartyNoticesDocument(
    IReadOnlyList<ThirdPartyNoticeEntry> Packages,
    IReadOnlyList<ThirdPartyNoticeEntry> ToolingPackages,
    IReadOnlyList<ThirdPartyNoticeEntry> NativeLibraries,
    IReadOnlyList<ThirdPartyNoticeEntry> Fonts,
    IReadOnlyList<ThirdPartyNoticeEntry> Datasets,
    string FullLicenceTexts,
    string RawText);

public sealed record NoticesLoadResult(
    NoticesLoadState State,
    ThirdPartyNoticesDocument? Document,
    string? FilePath,
    string? ErrorMessage)
{
    public static NoticesLoadResult Loaded(ThirdPartyNoticesDocument document, string? filePath) =>
        new(NoticesLoadState.Loaded, document, filePath, null);

    public static NoticesLoadResult Missing() =>
        new(NoticesLoadState.Missing, null, null, null);

    public static NoticesLoadResult Error(string message) =>
        new(NoticesLoadState.Error, null, null, message);
}

public sealed record AboutLinkViewItem(
    string Id,
    string Label,
    string Url);

public sealed record AboutModelViewItem(
    string Id,
    ModelRole Role,
    string RoleLabel,
    string Licence,
    string LicenceUrl,
    string Attribution,
    bool IsDefault,
    string SizeLabel)
{
    public bool HasLicenceUrl => !string.IsNullOrWhiteSpace(LicenceUrl);
}
