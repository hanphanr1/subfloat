using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SubFloat.App.Design;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>
/// Reusable caption renderer consuming <see cref="CaptionPresentationSnapshot"/> and <see cref="CaptionRenderStyle"/>.
/// Shared contract between the Captions settings live preview (LC-34) and the overlay (LC-31).
/// Caches resolved composite <see cref="FontFamily"/> instances across updates to avoid per-update allocations.
/// </summary>
public partial class CaptionPreviewRenderer : UserControl
{
    public static readonly DependencyProperty SnapshotProperty = DependencyProperty.Register(
        nameof(Snapshot),
        typeof(CaptionPresentationSnapshot),
        typeof(CaptionPreviewRenderer),
        new PropertyMetadata(null, OnRenderInputsChanged));

    public static readonly DependencyProperty RenderStyleProperty = DependencyProperty.Register(
        nameof(RenderStyle),
        typeof(CaptionRenderStyle),
        typeof(CaptionPreviewRenderer),
        new PropertyMetadata(null, OnRenderInputsChanged));

    private readonly OutlinedCaptionText[] _sourceLines = new OutlinedCaptionText[2];
    private readonly OutlinedCaptionText[] _translationLines = new OutlinedCaptionText[2];

    private string? _cachedFontFamilyName;
    private FontFamily? _cachedFontFamily;

    public CaptionPreviewRenderer()
    {
        InitializeComponent();

        for (int i = 0; i < 2; i++)
        {
            _sourceLines[i] = CreateLineElement(DesignTokenKeys.Brushes.OverlaySource, FontWeights.Medium);
            SourceSlotHost.Children.Add(_sourceLines[i]);

            _translationLines[i] = CreateLineElement(DesignTokenKeys.Brushes.OverlayTranslation, FontWeights.SemiBold);
            TranslationSlotHost.Children.Add(_translationLines[i]);
        }

        UpdateVisuals();
    }

    public CaptionPresentationSnapshot? Snapshot
    {
        get => (CaptionPresentationSnapshot?)GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public CaptionRenderStyle? RenderStyle
    {
        get => (CaptionRenderStyle?)GetValue(RenderStyleProperty);
        set => SetValue(RenderStyleProperty, value);
    }

    private static void OnRenderInputsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CaptionPreviewRenderer renderer)
        {
            renderer.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        CaptionRenderStyle style = RenderStyle ?? CaptionRenderStyle.FromSettings(new Core.Settings.CaptionSettings());
        ApplyPlateMode(style);

        FontFamily resolvedFont = ResolveFontFamilyCached(style.FontFamily);

        ImmutableArray<CaptionLine> sourceLines = Snapshot?.SourceLines ?? ImmutableArray<CaptionLine>.Empty;
        ImmutableArray<CaptionLine> translationLines = Snapshot?.TranslationLines ?? ImmutableArray<CaptionLine>.Empty;

        bool showSource = style.SourceSlotCount > 0;
        bool showTranslation = style.TranslationSlotCount > 0;

        SourceSlotHost.Visibility = showSource ? Visibility.Visible : Visibility.Collapsed;
        TranslationSlotHost.Visibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;
        TranslationSlotHost.Margin = showSource && showTranslation
            ? (TryFindResource("Margin.Top.8") as Thickness? ?? default)
            : (TryFindResource("Margin.None") as Thickness? ?? default);

        ApplyTrack(_sourceLines, sourceLines, style.SourceSlotCount, resolvedFont, style.SourceFontSize, style);
        ApplyTrack(_translationLines, translationLines, style.TranslationSlotCount, resolvedFont, style.TranslationFontSize, style);
    }

    private static void ApplyTrack(
        OutlinedCaptionText[] elements,
        ImmutableArray<CaptionLine> lines,
        int slotCount,
        FontFamily fontFamily,
        double fontSize,
        CaptionRenderStyle style)
    {
        for (int i = 0; i < elements.Length; i++)
        {
            OutlinedCaptionText el = elements[i];
            if (i >= slotCount)
            {
                el.Visibility = Visibility.Collapsed;
                el.CommittedText = string.Empty;
                el.TailText = string.Empty;
                continue;
            }

            el.Visibility = Visibility.Visible;
            el.FontFamily = fontFamily;
            el.FontSize = fontSize;
            el.OutlineEnabled = style.EffectiveOutline;
            el.OutlineThickness = style.OutlineThickness;
            el.DropShadowEnabled = style.EffectiveDropShadow;
            el.TailOpacity = style.UnstableTailOpacity;

            if (i < lines.Length && !lines[i].IsEmpty)
            {
                CaptionLine line = lines[i];
                el.Visibility = Visibility.Visible;
                el.CommittedText = line.CommittedText.ToString();
                el.TailText = line.TailText.ToString();
            }
            else
            {
                // Keep slot 0 visible when the track is empty so preview maintains a steady height,
                // while collapsing an unused slot 1 so the rounded pill wraps tightly around active lines.
                el.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
                el.CommittedText = string.Empty;
                el.TailText = string.Empty;
            }
        }
    }

    private OutlinedCaptionText CreateLineElement(string foregroundBrushKey, FontWeight weight)
    {
        var el = new OutlinedCaptionText
        {
            FontWeight = weight,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        el.SetResourceReference(OutlinedCaptionText.ForegroundProperty, foregroundBrushKey);
        el.SetResourceReference(OutlinedCaptionText.OutlineBrushProperty, DesignTokenKeys.Brushes.OverlayOutline);
        el.SetResourceReference(OutlinedCaptionText.DropShadowBrushProperty, DesignTokenKeys.Brushes.OverlayOutline);
        return el;
    }

    private void ApplyPlateMode(CaptionRenderStyle style)
    {
        switch (style.BackgroundMode)
        {
            case OverlayBackgroundMode.None:
                PlateBackground.Opacity = 0.0;
                FrostedHighlight.Visibility = Visibility.Collapsed;
                break;

            case OverlayBackgroundMode.FrostedGlass:
                PlateBackground.SetResourceReference(Border.BackgroundProperty, DesignTokenKeys.Brushes.OverlayFrostedTint);
                PlateBackground.SetResourceReference(Border.BorderBrushProperty, DesignTokenKeys.Brushes.OverlayFrostedHighlight);
                PlateBackground.Opacity = style.EffectivePlateOpacity;
                FrostedHighlight.Visibility = Visibility.Visible;
                break;

            default:
                PlateBackground.SetResourceReference(Border.BackgroundProperty, DesignTokenKeys.Brushes.OverlayPlate);
                PlateBackground.SetResourceReference(Border.BorderBrushProperty, DesignTokenKeys.Brushes.OverlayPlateBorder);
                PlateBackground.Opacity = style.EffectivePlateOpacity;
                FrostedHighlight.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private FontFamily ResolveFontFamilyCached(string familyName)
    {
        if (_cachedFontFamily is not null
            && string.Equals(_cachedFontFamilyName, familyName, StringComparison.OrdinalIgnoreCase))
        {
            return _cachedFontFamily;
        }

        FontFamily resolved;
        if (string.Equals(familyName, CaptionRenderStyle.DefaultFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            resolved = TryFindResource(DesignTokenKeys.Fonts.Caption) is FontFamily primary
                ? primary
                : new FontFamily("/SubFloat;component/Assets/Fonts/#Be Vietnam Pro, Segoe UI Variable Text, Segoe UI Variable, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI");
        }
        else if (string.Equals(familyName, CaptionRenderStyle.BundledFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            resolved = TryFindResource(DesignTokenKeys.Fonts.CaptionBundled) is FontFamily bundled
                ? bundled
                : new FontFamily("/SubFloat;component/Assets/Fonts/#Be Vietnam Pro, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI");
        }
        else
        {
            string fallback = TryFindResource(DesignTokenKeys.Fonts.CaptionFallback) is FontFamily fb
                ? fb.Source
                : "Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI";
            resolved = new FontFamily($"{familyName}, {fallback}");
        }

        _cachedFontFamilyName = familyName;
        _cachedFontFamily = resolved;
        return resolved;
    }
}
