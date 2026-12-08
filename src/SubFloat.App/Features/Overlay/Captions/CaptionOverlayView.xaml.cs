using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SubFloat.App.Design;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// The caption block inside the overlay window: plate, four fixed line slots (two per track), status pill and the
/// translation-unavailable badge. It renders a <see cref="CaptionOverlayViewModel"/> after each change and runs only the
/// motions the view model planned. UI thread only.
/// </summary>
public partial class CaptionOverlayView
{
    /// <summary>Latin and Vietnamese sample whose average advance sizes one display cell.</summary>
    private const string CellSample = "Phụ đề trực tiếp cho mọi video, the quick brown fox jumps over";

    private const double ShadowAlpha = 0.45;

    /// <summary>The bundled caption face inside the app assembly (Typography.xaml <c>Font.Caption</c>, first entry).</summary>
    internal const string BundledCaptionFontSource = "/SubFloat;component/Assets/Fonts/#Be Vietnam Pro";

    private const CaptionChanges AllChanges = CaptionChanges.Layout | CaptionChanges.Style | CaptionChanges.Text
        | CaptionChanges.Pill | CaptionChanges.Badge | CaptionChanges.Lines | CaptionChanges.Plate;

    // Theme brushes followed through resource references, so a theme or high-contrast switch restyles the captions.
    private static readonly DependencyProperty TranslationBrushProperty = RegisterThemeBrush("CaptionTranslationBrush");
    private static readonly DependencyProperty SourceBrushProperty = RegisterThemeBrush("CaptionSourceBrush");
    private static readonly DependencyProperty OutlineBrushProperty = RegisterThemeBrush("CaptionOutlineBrush");

    private readonly CaptionGeometryCache _cache = new();
    private readonly OutlinedCaptionLine[] _sourceLines;
    private readonly OutlinedCaptionLine[] _translationLines;
    private readonly RowDefinition[] _rows = new RowDefinition[5];
    private readonly CaptionAnimator _animator;
    private string? _measuredFamily;
    private double _measuredSize;
    private CaptionPillKind _pillIconKind = CaptionPillKind.None;
    private bool _initialized;

    public CaptionOverlayView(CaptionOverlayViewModel viewModel, ReducedMotionService? reducedMotion)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _animator = new CaptionAnimator(reducedMotion);
        InitializeComponent();

        for (int i = 0; i < _rows.Length; i++)
        {
            _rows[i] = new RowDefinition { Height = new GridLength(0) };
            Slots.RowDefinitions.Add(_rows[i]);
        }

        _sourceLines = [AddLine(0), AddLine(1)];
        _translationLines = [AddLine(3), AddLine(4)];
        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
        Render(AllChanges);
        _initialized = true;
        SetResourceReference(TranslationBrushProperty, DesignTokenKeys.Brushes.OverlayTranslation);
        SetResourceReference(SourceBrushProperty, DesignTokenKeys.Brushes.OverlaySource);
        SetResourceReference(OutlineBrushProperty, DesignTokenKeys.Brushes.OverlayOutline);
    }

    /// <summary>Raised when the width or the font changed, so cells per line must be recomputed.</summary>
    public event EventHandler? CellInputsChanged;

    public CaptionOverlayViewModel ViewModel { get; }

    public CaptionAnimator Animator => _animator;

    public CaptionGeometryCache GeometryCache => _cache;

    /// <summary>The font family list the caption lines draw with (bundled face first, then system fallbacks).</summary>
    public string CaptionFontSource { get; private set; } = string.Empty;

    /// <summary>
    /// Whether the bundled caption face loads from its pack resource (no system install needed). When it does not,
    /// WPF draws with the next family in the list (Segoe UI and the CJK fallbacks), so captions never render empty.
    /// </summary>
    public static bool IsBundledCaptionFontLoadable()
    {
        try
        {
            var family = new FontFamily(new Uri("pack://application:,,,/"), BundledCaptionFontSource);
            return new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal).TryGetGlyphTypeface(out _);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Measured width of one display cell in em for the current caption font.</summary>
    public double CellEm { get; private set; } = CaptionMetrics.DefaultCellEm;

    public OutlinedCaptionLine SourceLineElement(int slot) => _sourceLines[slot];

    public OutlinedCaptionLine TranslationLineElement(int slot) => _translationLines[slot];

    /// <summary>Cells per line for the current width and font (SPEC §4.3), for <c>SetCellsPerLineAsync</c>.</summary>
    public int ComputeCellsPerLine() => ViewModel.CellsPerLine(ActualWidth, CellEm);

    /// <summary>Returns the current font/width inputs for the glyph-advance measurer without allocating a new measurer.</summary>
    public bool TryGetWidthMeasurerInputs(out string fontFamily, out double fontSize, out double maxLineWidth)
    {
        double slotWidth = ActualWidth - (2.0 * ReadPlatePadding().Horizontal);
        if (slotWidth <= 0 || !double.IsFinite(slotWidth))
        {
            fontFamily = string.Empty;
            fontSize = 0;
            maxLineWidth = 0;
            return false;
        }

        fontFamily = ViewModel.FontFamily;
        fontSize = ViewModel.FontSize;
        // Leave a small 4 px safety margin so measured lines never clip or invoke FitScale.
        maxLineWidth = Math.Max(16.0, slotWidth - 4.0);
        return true;
    }

    /// <summary>Builds a thread-safe cached glyph-advance width measurer for the active caption font and slot width.</summary>
    public bool TryCreateWidthMeasurer(out CaptionTextWidthMeasurer? measurer, out double maxLineWidth)
    {
        if (!TryGetWidthMeasurerInputs(out string fontFamily, out double fontSize, out maxLineWidth))
        {
            measurer = null;
            return false;
        }

        FontFamily family = ResolveFamily(fontFamily);
        var typeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var wordMeasurer = new CaptionWordWidthMeasurer(typeface, fontSize, CellEm);
        measurer = wordMeasurer.Measure;
        return true;
    }

    /// <summary>Draws what <paramref name="changes"/> says changed and starts the planned motions.</summary>
    public void Render(CaptionChanges changes)
    {
        if ((changes & (CaptionChanges.Layout | CaptionChanges.Style)) != 0)
        {
            ApplyLayoutAndStyle();
        }

        if ((changes & CaptionChanges.Lines) != 0)
        {
            ApplyTrack(_sourceLines, source: true);
            ApplyTrack(_translationLines, source: false);
        }

        if ((changes & (CaptionChanges.Plate | CaptionChanges.Style)) != 0)
        {
            ApplyFade(Plate, ViewModel.IsPlateVisible, ViewModel.PlateMotion, ViewModel.PlateOpacity);
        }

        if ((changes & CaptionChanges.Pill) != 0)
        {
            ApplyPill();
        }

        if ((changes & (CaptionChanges.Badge | CaptionChanges.Text)) != 0)
        {
            BadgeLabel.Text = ViewModel.BadgeText;
            ApplyFade(Badge, ViewModel.IsBadgeVisible, ViewModel.BadgeMotion, 1);
        }

        if ((changes & CaptionChanges.Text) != 0)
        {
            AutomationProperties.SetName(this, ViewModel.CaptionsName);
        }
    }

    /// <summary>Rebuilds timelines after reduced motion changed.</summary>
    public void OnReducedMotionChanged() => _animator.Invalidate();

    private OutlinedCaptionLine AddLine(int row)
    {
        var line = new OutlinedCaptionLine(_cache);
        Grid.SetRow(line, row);
        Slots.Children.Add(line);
        return line;
    }

    private void ApplyLayoutAndStyle()
    {
        CaptionOverlayViewModel vm = ViewModel;
        FontFamily family = ResolveFamily(vm.FontFamily);
        CaptionFontSource = family.Source;
        if (!string.Equals(_measuredFamily, vm.FontFamily, StringComparison.Ordinal) || _measuredSize != vm.FontSize)
        {
            _measuredFamily = vm.FontFamily;
            _measuredSize = vm.FontSize;
            CellEm = CaptionMetrics.CellEm(MeasureAverageAdvanceEm(family));
            vm.SetLayoutInputs(family.LineSpacing, ReadPlatePadding());
            CellInputsChanged?.Invoke(this, EventArgs.Empty);
        }

        CaptionBlockMetrics block = vm.Block;
        bool showSource = block.SourceSlots > 0;
        bool showTranslation = block.TranslationSlots > 0;
        _rows[0].Height = _rows[1].Height = new GridLength(showSource ? block.SourceLineHeight : 0);
        _rows[2].Height = new GridLength(showSource && showTranslation ? block.GroupGap : 0);
        _rows[3].Height = _rows[4].Height = new GridLength(showTranslation ? block.TranslationLineHeight : 0);
        Block.Height = block.Height;
        BadgeBand.Visibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;

        Visibility sourceVisibility = showSource ? Visibility.Visible : Visibility.Collapsed;
        Visibility translationVisibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;
        CaptionTextStyle sourceStyle = BuildStyle(family, FontWeights.Medium, CaptionMetrics.SourceFontSize(vm.FontSize), SourceBrushProperty);
        CaptionTextStyle translationStyle = BuildStyle(family, FontWeights.SemiBold, vm.FontSize, TranslationBrushProperty);
        for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
        {
            _sourceLines[slot].Visibility = sourceVisibility;
            _sourceLines[slot].SetStyle(sourceStyle);
            _translationLines[slot].Visibility = translationVisibility;
            _translationLines[slot].SetStyle(translationStyle);
        }
    }

    private void ApplyTrack(OutlinedCaptionLine[] elements, bool source)
    {
        // Where line 2 is now, captured before slot 2 changes: a promoted line starts there.
        double slotHeight = source ? ViewModel.Block.SourceLineHeight : ViewModel.Block.TranslationLineHeight;
        double promotedOffset = slotHeight + elements[1].Offset.Y;
        double promotedOpacity = elements[1].Opacity;

        for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
        {
            CaptionLine line = source ? ViewModel.SourceLine(slot) : ViewModel.TranslationLine(slot);
            CaptionMotionKind motion = source ? ViewModel.SourceMotion(slot) : ViewModel.TranslationMotion(slot);
            OutlinedCaptionLine element = elements[slot];
            switch (motion)
            {
                case CaptionMotionKind.Expire:
                    // Keep drawing the old words while they fade.
                    element.IsExpiring = true;
                    _animator.RunLine(element, motion);
                    break;
                case CaptionMotionKind.TailSettle:
                    element.SetLine(line, keepSplitForSettle: true);
                    _animator.RunLine(element, motion);
                    break;
                case CaptionMotionKind.Enter:
                    element.IsExpiring = false;
                    element.SetLine(line);
                    _animator.RunLine(element, motion);
                    break;
                case CaptionMotionKind.Promote:
                    element.IsExpiring = false;
                    element.SetLine(line);
                    _animator.RunLine(element, motion, promotedOffset, promotedOpacity);
                    break;
                default:
                    bool wasExpiring = element.IsExpiring;
                    if (line.IsEmpty && wasExpiring && !ViewModel.LinesReset)
                    {
                        break; // still fading out
                    }

                    // An expired line keeps its old id; a new session can reuse that id for a different line.
                    bool sameLine = !wasExpiring && !line.IsEmpty && element.LineId == line.LineId;
                    element.IsExpiring = false;
                    element.SetLine(line);
                    if (!sameLine)
                    {
                        CaptionAnimator.Snap(element, OpacityProperty, 1);
                        CaptionAnimator.Snap(element.Offset, TranslateTransform.YProperty, 0);
                    }

                    break;
            }
        }
    }

    private void ApplyPill()
    {
        CaptionOverlayViewModel vm = ViewModel;
        if (vm.IsPillVisible)
        {
            PillLabel.Text = vm.PillText;
            if (vm.PillKind != _pillIconKind)
            {
                _pillIconKind = vm.PillKind;
                (string geometry, string brush) = vm.PillKind switch
                {
                    CaptionPillKind.LoadingModel => ("Geometry.State.Loading", DesignTokenKeys.Brushes.Foreground),
                    CaptionPillKind.Listening => ("Geometry.State.Listening", DesignTokenKeys.Brushes.Accent),
                    CaptionPillKind.Paused => ("Geometry.State.Paused", DesignTokenKeys.Brushes.Foreground),
                    _ => ("Geometry.State.Error", DesignTokenKeys.Brushes.Destructive),
                };
                PillIcon.SetResourceReference(Path.DataProperty, geometry);
                PillIcon.SetResourceReference(Shape.StrokeProperty, brush);
            }
        }

        ApplyFade(Pill, vm.IsPillVisible, vm.PillMotion, 1);
    }

    private void ApplyFade(UIElement element, bool visible, CaptionMotionKind motion, double visibleOpacity)
    {
        if (motion != CaptionMotionKind.None)
        {
            _animator.Fade(element, motion, visibleOpacity);
        }
        else
        {
            CaptionAnimator.Snap(element, OpacityProperty, visible ? visibleOpacity : 0);
        }
    }

    /// <summary>In the window the app's design dictionaries apply: re-read fonts, brushes and padding from them.</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _measuredFamily = null;
        Render(CaptionChanges.Layout | CaptionChanges.Style);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            CellInputsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private FontFamily ResolveFamily(string name)
    {
        if (string.Equals(name, CaptionOverlayViewModel.DefaultFontFamily, StringComparison.OrdinalIgnoreCase)
            && TryFindResource(DesignTokenKeys.Fonts.Caption) is FontFamily bundled)
        {
            return bundled;
        }

        return TryFindResource(DesignTokenKeys.Fonts.CaptionFallback) is FontFamily fallback
            ? new FontFamily(name + ", " + fallback.Source)
            : new FontFamily(name);
    }

    private double MeasureAverageAdvanceEm(FontFamily family)
    {
        const double probeSize = 100;
        var text = new FormattedText(
            CellSample,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            probeSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return text.WidthIncludingTrailingWhitespace / (probeSize * CellSample.Length);
    }

    private CaptionPlatePadding ReadPlatePadding() =>
        TryFindResource("Padding.OverlayPlate") is Thickness padding
            ? new CaptionPlatePadding(padding.Left, padding.Top)
            : CaptionPlatePadding.Default;

    private static DependencyProperty RegisterThemeBrush(string name) =>
        DependencyProperty.Register(
            name,
            typeof(Brush),
            typeof(CaptionOverlayView),
            new PropertyMetadata(null, static (d, _) => ((CaptionOverlayView)d).OnThemeBrushChanged()));

    private void OnThemeBrushChanged()
    {
        if (_initialized)
        {
            ApplyLayoutAndStyle();
        }
    }

    private CaptionTextStyle BuildStyle(FontFamily family, FontWeight weight, double size, DependencyProperty fillProperty)
    {
        Brush fill = GetValue(fillProperty) as Brush ?? Brushes.White;
        var typeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
        if (!ViewModel.IsOutlineDrawn)
        {
            return new CaptionTextStyle(typeface, size, fill, null, null, Transform.Identity);
        }

        double outline = CaptionMetrics.OutlineThickness(size);
        Color outlineColor = (GetValue(OutlineBrushProperty) as SolidColorBrush)?.Color ?? Colors.Black;
        var outlineBrush = new SolidColorBrush(outlineColor);
        outlineBrush.Freeze();
        var shadowBrush = new SolidColorBrush(outlineColor) { Opacity = ShadowAlpha };
        shadowBrush.Freeze();

        // The pen is centred on the glyph edge and the fill covers its inner half: 2 x outline shows outline outside.
        var pen = new Pen(outlineBrush, 2 * outline) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var shadow = new Pen(shadowBrush, 3 * outline) { LineJoin = PenLineJoin.Round };
        shadow.Freeze();
        var shadowOffset = new TranslateTransform(0, outline);
        shadowOffset.Freeze();
        return new CaptionTextStyle(typeface, size, fill, pen, shadow, shadowOffset);
    }
}
