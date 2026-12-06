using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>What the overlay takes from the app state (SPEC §5.3): the pill without a presenter, and the source-only badge.</summary>
public readonly record struct CaptionAppStatus(CaptionPillKind Pill, bool TranslationUnavailable);

public static class CaptionAppStatusMap
{
    public static CaptionAppStatus From(AppState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CaptionPillKind pill = state.Status switch
        {
            AppStatus.Loading => CaptionPillKind.LoadingModel,
            AppStatus.Paused => CaptionPillKind.Paused,
            AppStatus.Error => CaptionPillKind.Error,
            _ => CaptionPillKind.None,
        };

        // Captions started without a translator (pack still downloading, missing or failed): the pipeline never
        // reports it, the controller does.
        return new CaptionAppStatus(pill, state.TranslationIssue is not null);
    }
}
