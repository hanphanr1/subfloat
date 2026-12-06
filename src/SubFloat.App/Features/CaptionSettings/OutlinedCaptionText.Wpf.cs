using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SubFloat.App.Features.CaptionSettings;

/// <summary>
/// High-contrast caption line element shared by the settings live preview (LC-34) and overlay (LC-31).
/// Caches vector text <see cref="Geometry"/> per line and rebuilds only when text, font, or outline changes,
/// avoiding per-frame allocations (RULES-LIGHT.md / SPEC §5.2).
/// </summary>
public sealed class OutlinedCaptionText : FrameworkElement
{
    public static readonly DependencyProperty CommittedTextProperty = DependencyProperty.Register(
        nameof(CommittedText),
        typeof(string),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty TailTextProperty = DependencyProperty.Register(
        nameof(TailText),
        typeof(string),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily),
        typeof(FontFamily),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(new FontFamily("Segoe UI"), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight),
        typeof(FontWeight),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(FontWeights.SemiBold, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(28.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty OutlineBrushProperty = DependencyProperty.Register(
        nameof(OutlineBrush),
        typeof(Brush),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty OutlineEnabledProperty = DependencyProperty.Register(
        nameof(OutlineEnabled),
        typeof(bool),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty OutlineThicknessProperty = DependencyProperty.Register(
        nameof(OutlineThickness),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty TailOpacityProperty = DependencyProperty.Register(
        nameof(TailOpacity),
        typeof(double),
        typeof(OutlinedCaptionText),
        new FrameworkPropertyMetadata(0.60, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    private Geometry? _committedGeometry;
    private Geometry? _tailGeometry;
    private Pen? _outlinePen;
    private Brush? _tailBrush;
    private Size _measuredSize;
    private double _cachedDpi;
    private bool _geometryDirty = true;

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

        if (_committedGeometry is not null)
        {
            if (OutlineEnabled && _outlinePen is not null)
            {
                drawingContext.DrawGeometry(null, _outlinePen, _committedGeometry);
            }

            drawingContext.DrawGeometry(fill, null, _committedGeometry);
        }

        if (_tailGeometry is not null)
        {
            if (OutlineEnabled && _outlinePen is not null)
            {
                drawingContext.DrawGeometry(null, _outlinePen, _tailGeometry);
            }

            drawingContext.DrawGeometry(_tailBrush ?? fill, null, _tailGeometry);
        }
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OutlinedCaptionText text)
        {
            text._geometryDirty = true;
        }
    }

    private void EnsureGeometryCache()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0)
        {
            dpi = 1.0;
        }

        if (!_geometryDirty && Math.Abs(_cachedDpi - dpi) < 1e-4)
        {
            return;
        }

        _cachedDpi = dpi;
        _geometryDirty = false;
        _committedGeometry = null;
        _tailGeometry = null;
        _outlinePen = null;
        _tailBrush = null;

        double fontSize = Math.Max(8.0, FontSize);
        double stroke = OutlineEnabled ? Math.Max(1.0, OutlineThickness) : 0.0;
        var typeface = new Typeface(FontFamily ?? new FontFamily("Segoe UI"), FontStyles.Normal, FontWeight, FontStretches.Normal);
        Brush fill = Foreground ?? Brushes.White;

        double lineHeight = Math.Ceiling(fontSize * 1.38);
        string committed = CommittedText ?? string.Empty;
        string tail = TailText ?? string.Empty;

        if (committed.Length == 0 && tail.Length == 0)
        {
            _measuredSize = new Size(0, lineHeight);
            return;
        }

        double x = stroke;
        double maxHeight = lineHeight;

        if (committed.Length > 0)
        {
            var formatted = new FormattedText(
                committed,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                fill,
                dpi);
            Geometry g = formatted.BuildGeometry(new Point(x, stroke));
            g.Freeze();
            _committedGeometry = g;
            x += formatted.WidthIncludingTrailingWhitespace;
            maxHeight = Math.Max(maxHeight, formatted.Height);
        }

        if (tail.Length > 0)
        {
            var formattedTail = new FormattedText(
                tail,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                fill,
                dpi);
            Geometry g = formattedTail.BuildGeometry(new Point(x, stroke));
            g.Freeze();
            _tailGeometry = g;
            x += formattedTail.WidthIncludingTrailingWhitespace;
            maxHeight = Math.Max(maxHeight, formattedTail.Height);

            Brush clone = fill.CloneCurrentValue();
            clone.Opacity = Math.Clamp(TailOpacity, 0.0, 1.0);
            if (clone.CanFreeze)
            {
                clone.Freeze();
            }

            _tailBrush = clone;
        }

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

        _measuredSize = new Size(Math.Ceiling(x + stroke), Math.Ceiling(maxHeight + (stroke * 2.0)));
    }
}
