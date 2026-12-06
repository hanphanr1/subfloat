using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Controller;

/// <summary>The words for one <see cref="AppState"/> in the current UI language (SPEC §5.3: copy, icon, way forward).</summary>
/// <param name="Status">Tray tooltip and main-window status line.</param>
/// <param name="Pill">Overlay pill text, when the state shows one (loading, silence, paused, error).</param>
/// <param name="IssueTitle">What happened, short (also the error pill's reason).</param>
/// <param name="IssueDetail">Why, and what the fix does.</param>
/// <param name="FixLabel">The primary fix button (a verb phrase).</param>
/// <param name="Badge">The "translation unavailable" badge label next to the source line.</param>
/// <param name="BadgeDetail">The badge's reason.</param>
/// <param name="BadgeFixLabel">The badge's fix button.</param>
public sealed record StateText(
    string Status,
    string? Pill,
    string? IssueTitle,
    string? IssueDetail,
    string? FixLabel,
    string? Badge,
    string? BadgeDetail,
    string? BadgeFixLabel);

/// <summary>Resource keys of the <c>States</c> area and the rendering of a state into words.</summary>
public static class StateCopy
{
    public const string Area = "States";

    public static string StatusKey(AppStatus status) => "Status_" + status;

    public static string TitleKey(AppIssueCode code) => $"Issue_{code}_Title";

    public static string DetailKey(AppIssueCode code) => $"Issue_{code}_Detail";

    public static string FixKey(AppFixAction fix) => "Fix_" + fix;

    public static StateText Render(AppState state, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(localizer);
        string? pill = state.Status switch
        {
            AppStatus.Loading => localizer[Area, "Pill_Loading"],
            AppStatus.Silence when state.Issue is null => localizer[Area, "Pill_Silence"],
            AppStatus.Paused => localizer[Area, "Pill_Paused"],
            AppStatus.Error when state.Issue is { } error => localizer[Area, TitleKey(error.Code)],
            _ => null,
        };

        AppIssue? issue = state.Issue;
        AppIssue? badge = state.TranslationIssue;
        return new StateText(
            Status: localizer[Area, StatusKey(state.Status)],
            Pill: pill,
            IssueTitle: issue is null ? null : localizer[Area, TitleKey(issue.Code)],
            IssueDetail: issue is null ? null : localizer[Area, DetailKey(issue.Code)],
            FixLabel: issue is null ? null : localizer[Area, FixKey(issue.Fix)],
            Badge: badge is null ? null : localizer[Area, "Badge_SourceOnly"],
            BadgeDetail: badge is null ? null : localizer[Area, DetailKey(badge.Code)],
            BadgeFixLabel: badge is null ? null : localizer[Area, FixKey(badge.Fix)]);
    }
}

/// <summary>
/// Keeps <see cref="StateText"/> current as the app state and the UI language change. Both inputs arrive on other
/// threads and possibly out of order, so each carries a version: a state at or below the last applied
/// <see cref="AppState.Version"/>, or a culture change at or below the last applied
/// <see cref="CultureChangedEventArgs.Version"/>, is ignored (PLAN Phase E rule). Rendering happens outside the lock;
/// <see cref="Changed"/> is raised outside it.
/// </summary>
public sealed class LocalizedAppState : IDisposable
{
    private readonly Localizer localizer;
    private readonly AppController? controller;
    private readonly Lock gate = new();
    private AppState state;
    private long appliedCulture;
    private StateText text;
    private long renderStamp;

    public LocalizedAppState(Localizer localizer, AppController? controller = null)
    {
        this.localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        this.controller = controller;
        state = new AppState(0, AppStatus.Off, null, null, null, Core.Settings.CaptionMode.Dual, true, true);
        text = StateCopy.Render(state, localizer);

        // Subscribe before reading the current state: a snapshot published in between is either delivered to Apply or
        // already part of the state read below, and the version check keeps whichever is newer.
        localizer.CultureChanged += OnCultureChanged;
        if (controller is not null)
        {
            controller.StateChanged += Apply;
            Apply(controller.State);
        }
    }

    /// <summary>
    /// Raised with the new words, outside the lock, on the thread that delivered the change. Two changes on different
    /// threads may be raised out of order: a UI subscriber that needs the latest words should dispatch, then read
    /// <see cref="Text"/> (always the newest render) instead of using the argument.
    /// </summary>
    public event Action<StateText>? Changed;

    public StateText Text
    {
        get
        {
            lock (gate)
            {
                return text;
            }
        }
    }

    /// <summary>The culture version last applied (0 before any change).</summary>
    public long AppliedCultureVersion
    {
        get
        {
            lock (gate)
            {
                return appliedCulture;
            }
        }
    }

    /// <summary>Applies a newer app state; older or equal versions are ignored.</summary>
    public void Apply(AppState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        long stamp;
        lock (gate)
        {
            if (next.Version <= state.Version)
            {
                return;
            }

            state = next;
            stamp = ++renderStamp;
        }

        Rerender(next, stamp);
    }

    public void Dispose()
    {
        localizer.CultureChanged -= OnCultureChanged;
        if (controller is not null)
        {
            controller.StateChanged -= Apply;
        }
    }

    internal void OnCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        AppState current;
        long stamp;
        lock (gate)
        {
            if (e.Version <= appliedCulture)
            {
                return;
            }

            appliedCulture = e.Version;
            current = state;
            stamp = ++renderStamp;
        }

        Rerender(current, stamp);
    }

    /// <summary>Renders outside the lock and keeps the result only if no newer render started meanwhile.</summary>
    private void Rerender(AppState source, long stamp)
    {
        StateText rendered = StateCopy.Render(source, localizer);
        lock (gate)
        {
            if (stamp != renderStamp)
            {
                return;
            }

            text = rendered;
        }

        Changed?.Invoke(rendered);
    }
}
