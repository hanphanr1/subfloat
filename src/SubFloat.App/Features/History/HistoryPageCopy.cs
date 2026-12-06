using SubFloat.Core.Localization;

namespace SubFloat.App.Features.History;

/// <summary>
/// Immutable snapshot of fixed History page labels for the active UI culture.
/// Replaced atomically on culture switch so one property-changed notification updates every label binding.
/// </summary>
public sealed record HistoryPageCopy
{
    public const string Area = "History";

    public required string NavTitle { get; init; }

    public required string PageHeading { get; init; }

    public required string PageDescription { get; init; }

    public required string ToggleSaveHistory { get; init; }

    public required string RetentionLabel { get; init; }

    public required string ActionRefresh { get; init; }

    public required string ActionDeleteAll { get; init; }

    public required string ActionExport { get; init; }

    public required string ActionDeleteSession { get; init; }

    public required string ActionEnableHistory { get; init; }

    public required string ActionOpenOverview { get; init; }

    public required string ActionClearSearch { get; init; }

    public required string ActionDismiss { get; init; }

    public required string SessionsHeading { get; init; }

    public required string SessionsLoading { get; init; }

    public required string SessionsLoadErrorTitle { get; init; }

    public required string ErrorLoadSessions { get; init; }

    public required string SessionUntitled { get; init; }

    public required string EntriesEmpty { get; init; }

    public required string EntriesLoading { get; init; }

    public required string SearchLabel { get; init; }

    public required string SearchPlaceholder { get; init; }

    public required string EmptyTitle { get; init; }

    public required string EmptyDescription { get; init; }

    public required string HistoryOffTitle { get; init; }

    public required string HistoryOffDescription { get; init; }

    public required string HistoryOffBanner { get; init; }

    public required string ExportTitle { get; init; }

    public required string ExportDescription { get; init; }

    public required string ExportFormatLabel { get; init; }

    public required string ExportFormatSrt { get; init; }

    public required string ExportFormatVtt { get; init; }

    public required string ExportFormatTxt { get; init; }

    public required string ExportContentLabel { get; init; }

    public required string ExportContentBilingual { get; init; }

    public required string ExportContentTranslation { get; init; }

    public required string ExportContentSource { get; init; }

    public required string ExportFileNameLabel { get; init; }

    public required string ExportConfirm { get; init; }

    public required string ExportCancel { get; init; }

    public required string ExportExporting { get; init; }

    public required string ConfirmCancel { get; init; }

    public static HistoryPageCopy Create(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string T(string key) => localizer[Area, key];

        return new HistoryPageCopy
        {
            NavTitle = T("Nav_Title"),
            PageHeading = T("Page_Heading"),
            PageDescription = T("Page_Description"),
            ToggleSaveHistory = T("Toggle_SaveHistory"),
            RetentionLabel = T("Retention_Label"),
            ActionRefresh = T("Action_Refresh"),
            ActionDeleteAll = T("Action_DeleteAll"),
            ActionExport = T("Action_Export"),
            ActionDeleteSession = T("Action_DeleteSession"),
            ActionEnableHistory = T("Action_EnableHistory"),
            ActionOpenOverview = T("Action_OpenOverview"),
            ActionClearSearch = T("Action_ClearSearch"),
            ActionDismiss = T("Action_Dismiss"),
            SessionsHeading = T("Sessions_Heading"),
            SessionsLoading = T("Sessions_Loading"),
            SessionsLoadErrorTitle = T("Sessions_LoadErrorTitle"),
            ErrorLoadSessions = T("Error_LoadSessions"),
            SessionUntitled = T("Session_Untitled"),
            EntriesEmpty = T("Entries_Empty"),
            EntriesLoading = T("Entries_Loading"),
            SearchLabel = T("Search_Label"),
            SearchPlaceholder = T("Search_Placeholder"),
            EmptyTitle = T("Empty_Title"),
            EmptyDescription = T("Empty_Description"),
            HistoryOffTitle = T("HistoryOff_Title"),
            HistoryOffDescription = T("HistoryOff_Description"),
            HistoryOffBanner = T("HistoryOff_Banner"),
            ExportTitle = T("Export_Title"),
            ExportDescription = T("Export_Description"),
            ExportFormatLabel = T("Export_FormatLabel"),
            ExportFormatSrt = T("Export_FormatSrt"),
            ExportFormatVtt = T("Export_FormatVtt"),
            ExportFormatTxt = T("Export_FormatTxt"),
            ExportContentLabel = T("Export_ContentLabel"),
            ExportContentBilingual = T("Export_ContentBilingual"),
            ExportContentTranslation = T("Export_ContentTranslation"),
            ExportContentSource = T("Export_ContentSource"),
            ExportFileNameLabel = T("Export_FileNameLabel"),
            ExportConfirm = T("Export_Confirm"),
            ExportCancel = T("Export_Cancel"),
            ExportExporting = T("Export_Exporting"),
            ConfirmCancel = T("Confirm_Cancel"),
        };
    }
}
