using SubFloat.App.Design;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;
using CaptionSettingsModel = SubFloat.Core.Settings.CaptionSettings;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>Preview scene backdrops letting the user check caption readability (SPEC §5.2).</summary>
public enum CaptionPreviewBackdrop
{
    Dark,
    Light,
    Busy,
}

/// <summary>
/// Immutable visual contract shared between the live settings preview and the overlay renderer (LC-31).
/// Enforces SPEC §5.2 scaling (source = 0.8× translation, outline = 2 px at 28 px) and the forced-outline
/// safety rule whenever plate opacity is below 0.70.
/// </summary>
public sealed record CaptionRenderStyle(
    CaptionMode Mode,
    string FontFamily,
    double TranslationFontSize,
    double SourceFontSize,
    double PlateOpacity,
    bool OutlineRequested,
    bool EffectiveOutline,
    bool IsOutlineForced,
    double OutlineThickness,
    double UnstableTailOpacity,
    int SourceSlotCount,
    int TranslationSlotCount)
{
    public const string DefaultFontFamily = "Be Vietnam Pro";
    public const double SourceFontScale = 0.8;
    public const double ReferenceFontSize = 28.0;
    public const double ReferenceOutlineThickness = 2.0;

    public static CaptionRenderStyle FromSettings(CaptionSettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        double fontSize = Math.Clamp(settings.FontSize, SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize);
        double sourceSize = Math.Round(fontSize * SourceFontScale, 1, MidpointRounding.AwayFromZero);
        double plateOpacity = Math.Clamp(settings.PlateOpacity, SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
        int maxLines = Math.Clamp(settings.MaxLines, SettingsLimits.MinMaxLines, SettingsLimits.MaxMaxLines);

        bool forced = plateOpacity < SettingsLimits.ForcedOutlineBelowPlateOpacity;
        bool effectiveOutline = settings.Outline || forced;
        double outlineThickness = Math.Max(1.0, Math.Round(ReferenceOutlineThickness * (fontSize / ReferenceFontSize), 2, MidpointRounding.AwayFromZero));

        int sourceSlots = settings.Mode is CaptionMode.Source or CaptionMode.Dual ? maxLines : 0;
        int translationSlots = settings.Mode is CaptionMode.Translation or CaptionMode.Dual ? maxLines : 0;

        string fontFamily = string.IsNullOrWhiteSpace(settings.FontFamily)
            ? DefaultFontFamily
            : settings.FontFamily.Trim();

        return new CaptionRenderStyle(
            Mode: settings.Mode,
            FontFamily: fontFamily,
            TranslationFontSize: fontSize,
            SourceFontSize: sourceSize,
            PlateOpacity: plateOpacity,
            OutlineRequested: settings.Outline,
            EffectiveOutline: effectiveOutline,
            IsOutlineForced: forced,
            OutlineThickness: outlineThickness,
            UnstableTailOpacity: MotionPolicy.UnstableTailOpacity,
            SourceSlotCount: sourceSlots,
            TranslationSlotCount: translationSlots);
    }
}

/// <summary>
/// Drives a real <see cref="CaptionPresenter"/> with sample bilingual captions so the Captions settings
/// preview exercises the exact same line layout and reserved slot contract as the live overlay.
/// Uses a passive <see cref="TimeProvider"/> with no armed timers (zero idle CPU).
/// </summary>
public sealed class CaptionPreviewPresenter : IDisposable
{
    private readonly CaptionPresenter _presenter;
    private long _nextSegmentId = 1;
    private bool _disposed;

    public CaptionPreviewPresenter(CaptionMode initialMode = CaptionMode.Dual, int cellsPerLine = 42)
    {
        _presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = initialMode,
                CellsPerLine = cellsPerLine,
                TargetLanguage = "vi",
            },
            new StaticPreviewTimeProvider());
    }

    public CaptionPresentationSnapshot Snapshot => _presenter.CurrentSnapshot;

    public CaptionPresentationSnapshot RenderSample(
        CaptionMode mode,
        string sourceCommitted,
        string sourceTail,
        string translationCommitted,
        string translationTail)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _presenter.Reset();
        _presenter.SetMode(mode);
        _presenter.SetStatus(CaptionOverlayStatus.Listening);

        long segmentId = _nextSegmentId++;
        _presenter.UpdatePartial(new CaptionPartialUpdate(
            segmentId,
            sourceCommitted ?? string.Empty,
            sourceTail ?? string.Empty,
            Language: "en"));

        string fullTranslation = string.IsNullOrWhiteSpace(translationTail)
            ? translationCommitted ?? string.Empty
            : $"{translationCommitted} {translationTail}".Trim();

        _presenter.UpdateTranslation(new CaptionTranslationUpdate(
            segmentId,
            fullTranslation,
            IsFinal: true));

        return _presenter.CurrentSnapshot;
    }

    public CaptionPresentationSnapshot SetMode(CaptionMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _presenter.SetMode(mode);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _presenter.Dispose();
    }

    /// <summary>Passive time provider whose timers never fire, keeping the static preview zero-CPU.</summary>
    private sealed class StaticPreviewTimeProvider : TimeProvider
    {
        private static readonly DateTimeOffset FixedUtcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => FixedUtcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            NoOpTimer.Instance;

        private sealed class NoOpTimer : ITimer
        {
            public static readonly NoOpTimer Instance = new();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
