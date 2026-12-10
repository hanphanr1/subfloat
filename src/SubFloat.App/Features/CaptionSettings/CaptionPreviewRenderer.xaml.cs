using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SubFloat.App.Design;
using SubFloat.App.Features.Overlay.Captions;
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
    private CaptionVisualStyle? _appliedBrushStyle;
    private OverlayBackgroundMode? _appliedBrushMode;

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

        FontWeight translationWeight = style.UsesBoldTranslationWeight ? FontWeights.Bold : FontWeights.SemiBold;
        ApplyTrack(_sourceLines, sourceLines, style.SourceSlotCount, resolvedFont, FontWeights.Medium, style.SourceFontSize, style);
        ApplyTrack(_translationLines, translationLines, style.TranslationSlotCount, resolvedFont, translationWeight, style.TranslationFontSize, style);
    }

    private static void ApplyTrack(
        OutlinedCaptionText[] elements,
        ImmutableArray<CaptionLine> lines,
        int slotCount,
        FontFamily fontFamily,
        FontWeight fontWeight,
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
            el.FontWeight = fontWeight;
            el.FontSize = fontSize;
            el.OutlineEnabled = style.EffectiveOutline;
            el.OutlineThickness = style.OutlineThickness;
            el.DropShadowEnabled = style.EffectiveDropShadow;
            el.DropShadowIntensity = CaptionVisualStyleProfile.DropShadowIntensity(style.VisualStyle);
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
        CaptionVisualStyleBrushes brushes = CaptionVisualStyleProfile.ResolveBrushes(style.VisualStyle, style.BackgroundMode);
        if (_appliedBrushStyle != style.VisualStyle || _appliedBrushMode != style.BackgroundMode)
        {
            _appliedBrushStyle = style.VisualStyle;
            _appliedBrushMode = style.BackgroundMode;

            PlateBackground.SetResourceReference(Border.BackgroundProperty, brushes.PlateBackgroundBrushKey);
            PlateBackground.SetResourceReference(Border.BorderBrushProperty, brushes.PlateBorderBrushKey);
            FrostedHighlight.SetResourceReference(Border.BorderBrushProperty, brushes.FrostedHighlightBrushKey);

            for (int i = 0; i < _sourceLines.Length; i++)
            {
                _sourceLines[i].SetResourceReference(OutlinedCaptionText.ForegroundProperty, brushes.SourceBrushKey);
                _sourceLines[i].SetResourceReference(OutlinedCaptionText.OutlineBrushProperty, brushes.OutlineBrushKey);
                _sourceLines[i].SetResourceReference(OutlinedCaptionText.DropShadowBrushProperty, brushes.OutlineBrushKey);
            }

            for (int i = 0; i < _translationLines.Length; i++)
            {
                _translationLines[i].SetResourceReference(OutlinedCaptionText.ForegroundProperty, brushes.TranslationBrushKey);
                _translationLines[i].SetResourceReference(OutlinedCaptionText.OutlineBrushProperty, brushes.OutlineBrushKey);
                _translationLines[i].SetResourceReference(OutlinedCaptionText.DropShadowBrushProperty, brushes.OutlineBrushKey);
            }
        }

        PlateBackground.Opacity = style.EffectivePlateOpacity;
        FrostedHighlight.Opacity = brushes.FrostedHighlightOpacity;
        FrostedHighlight.Visibility = brushes.ShowFrostedHighlight ? Visibility.Visible : Visibility.Collapsed;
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
                : new FontFamily(new Uri("pack://application:,,,/"), "/SubFloat;component/Assets/Fonts/#Be Vietnam Pro, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI");
        }
        else if (string.Equals(familyName, CaptionRenderStyle.BundledInterFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            resolved = TryFindResource(DesignTokenKeys.Fonts.CaptionBundledInter) is FontFamily bundledInter
                ? bundledInter
                : new FontFamily(new Uri("pack://application:,,,/"), "/SubFloat;component/Assets/Fonts/#Inter, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI");
        }
        else if (string.Equals(familyName, CaptionRenderStyle.BundledNunitoSansFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            resolved = TryFindResource(DesignTokenKeys.Fonts.CaptionBundledNunitoSans) is FontFamily bundledNunito
                ? bundledNunito
                : new FontFamily(new Uri("pack://application:,,,/"), "/SubFloat;component/Assets/Fonts/#Nunito Sans, Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI");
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
