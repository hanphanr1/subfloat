using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SubFloat.App.Features.Overlay.Captions;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>
/// High-contrast caption line element shared by the settings live preview (LC-34) and overlay (LC-31).
/// Splits committed and unstable-tail <see cref="Geometry"/> caches so streaming tail updates never rebuild
/// the committed prefix geometry (RULES-LIGHT.md / SPEC §5.2).
/// </summary>
public sealed class OutlinedCaptionText : FrameworkElement
{
    public static readonly DependencyProperty CommittedTextProperty = DependencyProperty.Register(
        nameof(CommittedText),
        typeof(string),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnCommittedPropertyChanged));

    public static readonly DependencyProperty TailTextProperty = DependencyProperty.Register(
        nameof(TailText),
        typeof(string),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnTailPropertyChanged));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily),
        typeof(FontFamily),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(new FontFamily("Segoe UI"), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight),
        typeof(FontWeight),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(FontWeights.SemiBold, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(28.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushPropertyChanged));

    public static readonly DependencyProperty OutlineBrushProperty = DependencyProperty.Register(
        nameof(OutlineBrush),
        typeof(Brush),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushPropertyChanged));

    public static readonly DependencyProperty OutlineEnabledProperty = DependencyProperty.Register(
        nameof(OutlineEnabled),
        typeof(bool),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty OutlineThicknessProperty = DependencyProperty.Register(
        nameof(OutlineThickness),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(1.25, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty TailOpacityProperty = DependencyProperty.Register(
        nameof(TailOpacity),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(0.60, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushPropertyChanged));

    public static readonly DependencyProperty DropShadowEnabledProperty = DependencyProperty.Register(
        nameof(DropShadowEnabled),
        typeof(bool),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnAllVisualPropertiesChanged));

    public static readonly DependencyProperty DropShadowBrushProperty = DependencyProperty.Register(
        nameof(DropShadowBrush),
        typeof(Brush),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushPropertyChanged));

    public static readonly DependencyProperty DropShadowIntensityProperty = DependencyProperty.Register(
        nameof(DropShadowIntensity),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(CaptionVisualStyleProfile.DefaultDropShadowIntensity, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushPropertyChanged));

    private const double ReferenceFontSize = 28.0;

    private Geometry? _committedGeometry;
    private double _committedAdvanceWidth;
    private double _committedHeight;
    private Geometry? _tailGeometry;
    private double _tailAdvanceWidth;
    private double _tailHeight;
    private Pen? _outlinePen;
    private Pen? _shadowPen;
    private Pen? _shadowMidPen;
    private Pen? _shadowOuterPen;
    private Brush? _shadowBrush;
    private Transform? _shadowCoreTransform;
    private Transform? _shadowMidTransform;
    private Transform? _shadowOuterTransform;
    private Brush? _tailBrush;
    private Size _measuredSize;
    private double _cachedDpi;
    private bool _committedDirty = true;
    private bool _tailDirty = true;
    private bool _brushesDirty = true;

    public OutlinedCaptionText()
    {
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
    }

    public string CommittedText
    {
        get => (string)GetValue(CommittedTextProperty);
        set => SetValue(CommittedTextProperty, value);
    }

    public string TailText
    {
        get => (string)GetValue(TailTextProperty);
        set => SetValue(TailTextProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Brush? OutlineBrush
    {
        get => (Brush?)GetValue(OutlineBrushProperty);
        set => SetValue(OutlineBrushProperty, value);
    }

    public bool OutlineEnabled
    {
        get => (bool)GetValue(OutlineEnabledProperty);
        set => SetValue(OutlineEnabledProperty, value);
    }

    public double OutlineThickness
    {
        get => (double)GetValue(OutlineThicknessProperty);
        set => SetValue(OutlineThicknessProperty, value);
    }

    public double TailOpacity
    {
        get => (double)GetValue(TailOpacityProperty);
        set => SetValue(TailOpacityProperty, value);
    }

    public bool DropShadowEnabled
    {
        get => (bool)GetValue(DropShadowEnabledProperty);
        set => SetValue(DropShadowEnabledProperty, value);
    }

    public Brush? DropShadowBrush
    {
        get => (Brush?)GetValue(DropShadowBrushProperty);
        set => SetValue(DropShadowBrushProperty, value);
    }

    /// <summary>
    /// Scales the cached shadow alphas. 1.0 matches Variant B, C, and Custom. Variant A passes a stronger value.
    /// Brush rebuilds stay inside <c>_brushesDirty</c>; the three shadow passes do not grow.
    /// </summary>
    public double DropShadowIntensity
    {
        get => (double)GetValue(DropShadowIntensityProperty);
        set => SetValue(DropShadowIntensityProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureGeometryCache();
        return _measuredSize;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        EnsureGeometryCache();

        Brush? fill = Foreground;
        if (fill is null)
        {
            return;
        }

        Brush? shadowFill = DropShadowEnabled ? _shadowBrush : null;

        if (_committedGeometry is not null)
        {
            DrawShadowPasses(drawingContext, shadowFill, _committedGeometry);

            if (OutlineEnabled && _outlinePen is not null)
            {
                drawingContext.DrawGeometry(null, _outlinePen, _committedGeometry);
            }

            drawingContext.DrawGeometry(fill, null, _committedGeometry);
        }

        if (_tailGeometry is not null)
        {
            DrawShadowPasses(drawingContext, shadowFill, _tailGeometry);

            if (OutlineEnabled && _outlinePen is not null)
            {
                drawingContext.DrawGeometry(null, _outlinePen, _tailGeometry);
            }

            drawingContext.DrawGeometry(_tailBrush ?? fill, null, _tailGeometry);
        }
    }

    private void DrawShadowPasses(DrawingContext drawingContext, Brush? shadowFill, Geometry geometry)
    {
        if (shadowFill is null)
        {
            return;
        }

        if (_shadowOuterPen is not null && _shadowOuterTransform is not null)
        {
            drawingContext.PushTransform(_shadowOuterTransform);
            drawingContext.DrawGeometry(null, _shadowOuterPen, geometry);
            drawingContext.Pop();
        }

        if (_shadowMidPen is not null && _shadowMidTransform is not null)
        {
            drawingContext.PushTransform(_shadowMidTransform);
            drawingContext.DrawGeometry(null, _shadowMidPen, geometry);
            drawingContext.Pop();
        }

        if (_shadowCoreTransform is not null)
        {
            drawingContext.PushTransform(_shadowCoreTransform);
            drawingContext.DrawGeometry(shadowFill, _shadowPen, geometry);
            drawingContext.Pop();
        }
    }

    private static void OnCommittedPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OutlinedCaptionText text)
        {
            text._committedDirty = true;
            text._tailDirty = true; // Tail X origin depends on committed advance width.
        }
    }

    private static void OnTailPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OutlinedCaptionText text)
        {
            text._tailDirty = true;
        }
    }

    private static void OnBrushPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OutlinedCaptionText text)
        {
            text._brushesDirty = true;
        }
    }

    private static void OnAllVisualPropertiesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OutlinedCaptionText text)
        {
            text._committedDirty = true;
            text._tailDirty = true;
            text._brushesDirty = true;
        }
    }

    private void EnsureGeometryCache()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0)
        {
            dpi = 1.0;
        }

        if (Math.Abs(_cachedDpi - dpi) >= 1e-4)
        {
            _cachedDpi = dpi;
            _committedDirty = true;
            _tailDirty = true;
            _brushesDirty = true;
        }

        if (!_committedDirty && !_tailDirty && !_brushesDirty)
        {
            return;
        }

        double fontSize = Math.Max(8.0, FontSize);
        double stroke = OutlineEnabled ? Math.Max(0.75, OutlineThickness) : 0.0;
        double lineHeight = Math.Ceiling(fontSize * CaptionMetrics.MinLineSpacingEm);
        Brush fill = Foreground ?? Brushes.White;
        Typeface? typeface = null;

        if (_committedDirty)
        {
            _committedDirty = false;
            _committedGeometry = null;
            _committedAdvanceWidth = 0;
            _committedHeight = lineHeight;

            string committed = CommittedText ?? string.Empty;
            if (committed.Length > 0)
            {
                typeface = new Typeface(FontFamily ?? new FontFamily("Segoe UI"), FontStyles.Normal, FontWeight, FontStretches.Normal);
                var formatted = new FormattedText(
                    committed,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    fontSize,
                    fill,
                    dpi);
                Geometry g = formatted.BuildGeometry(new Point(stroke, stroke));
                g.Freeze();
                _committedGeometry = g;
                _committedAdvanceWidth = formatted.WidthIncludingTrailingWhitespace;
                _committedHeight = Math.Max(lineHeight, formatted.Height);
            }
        }

        if (_tailDirty)
        {
            _tailDirty = false;
            _tailGeometry = null;
            _tailAdvanceWidth = 0;
            _tailHeight = lineHeight;

            string tail = TailText ?? string.Empty;
            if (tail.Length > 0)
            {
                typeface ??= new Typeface(FontFamily ?? new FontFamily("Segoe UI"), FontStyles.Normal, FontWeight, FontStretches.Normal);
                var formattedTail = new FormattedText(
                    tail,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    fontSize,
                    fill,
                    dpi);
                Geometry g = formattedTail.BuildGeometry(new Point(stroke + _committedAdvanceWidth, stroke));
                g.Freeze();
                _tailGeometry = g;
                _tailAdvanceWidth = formattedTail.WidthIncludingTrailingWhitespace;
                _tailHeight = Math.Max(lineHeight, formattedTail.Height);
            }
        }

        if (_brushesDirty)
        {
            _brushesDirty = false;
            _outlinePen = null;
            _shadowPen = null;
            _shadowMidPen = null;
            _shadowOuterPen = null;
            _shadowBrush = null;
            _shadowCoreTransform = null;
            _shadowMidTransform = null;
            _shadowOuterTransform = null;
            _tailBrush = null;

            Brush clone = fill.CloneCurrentValue();
            clone.Opacity = Math.Clamp(TailOpacity, 0.0, 1.0);
            if (clone.CanFreeze)
            {
                clone.Freeze();
            }

            _tailBrush = clone;

            if (OutlineEnabled && OutlineBrush is not null)
            {
                var pen = new Pen(OutlineBrush, stroke * 2.0)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                };
                if (pen.CanFreeze)
                {
                    pen.Freeze();
                }

                _outlinePen = pen;
            }

            if (DropShadowEnabled && DropShadowBrush is not null)
            {
                Color shadowBase = DropShadowBrush is SolidColorBrush scb
                    ? Color.FromRgb(scb.Color.R, scb.Color.G, scb.Color.B)
                    : Colors.Black;
                double blurScale = fontSize / ReferenceFontSize;
                double baseStroke = stroke * 2.0;
                var shadow = new CaptionDropShadowProfile(DropShadowIntensity);

                var coreFill = new SolidColorBrush(shadowBase) { Opacity = shadow.CoreFillAlpha };
                coreFill.Freeze();
                _shadowBrush = coreFill;

                _shadowPen = CreateFrozenShadowPen(shadowBase, shadow.CorePenAlpha, baseStroke + (1.4 * blurScale));
                _shadowMidPen = CreateFrozenShadowPen(shadowBase, shadow.MidPenAlpha, baseStroke + (3.5 * blurScale));
                _shadowOuterPen = CreateFrozenShadowPen(shadowBase, shadow.OuterPenAlpha, baseStroke + (6.5 * blurScale));

                _shadowCoreTransform = CreateFrozenShadowTransform(1.3 * blurScale);
                _shadowMidTransform = CreateFrozenShadowTransform(1.7 * blurScale);
                _shadowOuterTransform = CreateFrozenShadowTransform(2.2 * blurScale);
            }
        }

        double totalWidth = _committedAdvanceWidth + _tailAdvanceWidth;
        double maxHeight = Math.Max(_committedHeight, _tailHeight);
        double shadowPad = DropShadowEnabled ? Math.Ceiling(2.2 * (fontSize / ReferenceFontSize)) : 0.0;
        _measuredSize = totalWidth > 0
            ? new Size(Math.Ceiling(totalWidth + (stroke * 2.0)), Math.Ceiling(maxHeight + (stroke * 2.0) + shadowPad))
            : new Size(0, lineHeight);
    }

    private static Pen CreateFrozenShadowPen(Color baseColor, double opacity, double thickness)
    {
        var brush = new SolidColorBrush(baseColor) { Opacity = opacity };
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        return pen;
    }

    private static TranslateTransform CreateFrozenShadowTransform(double offsetY)
    {
        var transform = new TranslateTransform(0.0, offsetY);
        transform.Freeze();
        return transform;
    }
}
