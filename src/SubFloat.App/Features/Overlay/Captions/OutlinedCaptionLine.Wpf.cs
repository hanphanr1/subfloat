using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// How one caption track draws: typeface and size, fill, and the outline and shadow pens (null when the outline is off).
/// <paramref name="ShadowTransform"/> is frozen and built once with the style.
/// </summary>
public sealed record CaptionTextStyle(Typeface Typeface, double FontSize, Brush Fill, Pen? Outline, Pen? Shadow, Transform ShadowTransform);

/// <summary>
/// One caption line slot (SPEC §5.2): glyph outlines drawn with a near-black outline and a soft shadow under the fill,
/// committed text at full opacity and the unstable tail at 60 %, centred, scaled down only if a line is wider than the
/// slot so it never clips.
/// </summary>
/// <remarks>
/// <para>
/// Geometry is built only when the text, typeface, size or DPI changes, and is looked up in the shared
/// <see cref="CaptionGeometryCache"/> first; an unchanged line rebuilds nothing and <see cref="OnRender"/> only replays
/// the cached outlines. Nothing here runs per frame: motion is the element's <c>Opacity</c>, its
/// <see cref="Offset"/> transform and the tail layer's opacity, all animated by the compositor-facing property system.
/// </para>
/// <para>The measured size never depends on the text: width stretches to the slot, height is the slot height.</para>
/// </remarks>
public sealed class OutlinedCaptionLine : FrameworkElement
{
    private readonly CaptionGeometryCache _cache;
    private readonly DrawingGroup _tailLayer = new();
    private readonly TranslateTransform _offset = new();

    // Placement of the drawn runs, reused for every paint and updated only when the runs or the render size change.
    private readonly TranslateTransform _origin = new();
    private readonly ScaleTransform _fit = new();
    private readonly TranslateTransform _tailShift = new();

    private CaptionTextStyle? _style;
    private string _text = string.Empty;
    private int _tailStart;
    private CaptionGlyphRun? _committed;
    private CaptionGlyphRun? _tail;
    private double _pixelsPerDip;

    public OutlinedCaptionLine(CaptionGeometryCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _tailLayer.Opacity = CaptionMotion.TailOpacity;
        RenderTransform = _offset;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    /// <summary>The slide/rise transform (<c>RenderTransform</c>).</summary>
    public TranslateTransform Offset => _offset;

    /// <summary>The unstable tail's layer; its opacity is 0.6 and settles to 1.</summary>
    public DrawingGroup TailLayer => _tailLayer;

    public string Text => _text;

    /// <summary>Presenter id of the line shown (0 when empty).</summary>
    public long LineId { get; private set; }

    /// <summary>The line is fading out after expiry and keeps its old words until a new line arrives.</summary>
    public bool IsExpiring { get; set; }

    public int TailStart => _tailStart;

    public bool IsOutlineDrawn => _style?.Outline is not null;

    public CaptionTextStyle? TextStyle => _style;

    /// <summary>Horizontal scale applied because the line was wider than the slot (1 when it fits).</summary>
    public double FitScale { get; private set; } = 1;

    public void SetStyle(CaptionTextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (ReferenceEquals(style, _style))
        {
            return;
        }

        bool glyphsChanged = _style is null || !_style.Typeface.Equals(style.Typeface) || _style.FontSize != style.FontSize;
        _style = style;
        if (glyphsChanged)
        {
            RebuildRuns();
        }
        else
        {
            RedrawTail();
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Shows <paramref name="line"/>. Text changes are instant: the tail layer snaps back to 60 % and no animation starts.
    /// With <paramref name="keepSplitForSettle"/> the previous committed/tail split is kept so the old tail can settle.
    /// </summary>
    public void SetLine(in CaptionLine line, bool keepSplitForSettle = false)
    {
        string text = line.Text ?? string.Empty;
        int tailStart = line.TailSpan.IsEmpty ? text.Length : Math.Clamp(line.TailSpan.Start, 0, text.Length);
        LineId = line.IsEmpty ? 0 : line.LineId;
        bool sameText = string.Equals(text, _text, StringComparison.Ordinal);
        if (keepSplitForSettle && sameText)
        {
            return;
        }

        // A settle in flight (or finished) for these exact words: keep its split and animation, rebuild nothing.
        if (sameText && line.TailSpan.IsEmpty && _tailLayer.HasAnimatedProperties)
        {
            return;
        }

        if (_tailLayer.HasAnimatedProperties)
        {
            _tailLayer.BeginAnimation(DrawingGroup.OpacityProperty, null);
        }

        if (_tailLayer.Opacity != CaptionMotion.TailOpacity)
        {
            _tailLayer.Opacity = CaptionMotion.TailOpacity;
        }

        if (string.Equals(text, _text, StringComparison.Ordinal) && tailStart == _tailStart)
        {
            return;
        }

        _text = text;
        _tailStart = tailStart;
        RebuildRuns();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => default;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _pixelsPerDip = newDpi.PixelsPerDip;
        RebuildRuns();
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdatePlacement(sizeInfo.NewSize);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // Built before the line was in a window, the runs used the default DPI: rebuild once for the monitor it is on.
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (pixelsPerDip != _pixelsPerDip && _text.Length > 0)
        {
            _pixelsPerDip = pixelsPerDip;
            RebuildRuns();
        }

        if (_style is null || (_committed is null && _tail is null))
        {
            return;
        }

        drawingContext.PushTransform(_origin);
        if (FitScale < 1)
        {
            drawingContext.PushTransform(_fit);
        }

        if (_committed is not null)
        {
            DrawRun(drawingContext, _style, _committed.Geometry);
        }

        if (_tail is not null)
        {
            drawingContext.PushTransform(_tailShift);
            drawingContext.DrawDrawing(_tailLayer);
            drawingContext.Pop();
        }

        if (FitScale < 1)
        {
            drawingContext.Pop();
        }

        drawingContext.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LineAutomationPeer(this);

    private static void DrawRun(DrawingContext context, CaptionTextStyle style, Geometry geometry)
    {
        if (style.Outline is not null)
        {
            if (style.Shadow is not null)
            {
                context.PushTransform(style.ShadowTransform);
                context.DrawGeometry(null, style.Shadow, geometry);
                context.Pop();
            }

            // Stroke first, fill on top: the visible outline is the outer half of the pen.
            context.DrawGeometry(null, style.Outline, geometry);
        }

        context.DrawGeometry(style.Fill, null, geometry);
    }

    private double TotalAdvance() => (_committed?.Advance ?? 0) + (_tail?.Advance ?? 0);

    private void RebuildRuns()
    {
        if (_style is null || _text.Length == 0)
        {
            _committed = null;
            _tail = null;
            RedrawTail();
            return;
        }

        if (_pixelsPerDip <= 0)
        {
            _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        }

        _committed = _tailStart > 0 ? _cache.Get(Key(_tailStart == _text.Length ? _text : _text[.._tailStart])) : null;
        _tail = _tailStart < _text.Length ? _cache.Get(Key(_text[_tailStart..])) : null;
        RedrawTail();
        UpdatePlacement(RenderSize);
    }

    private CaptionGeometryKey Key(string text) => new(text, _style!.Typeface, _style.FontSize, _pixelsPerDip);

    private void RedrawTail()
    {
        using DrawingContext context = _tailLayer.Open();
        if (_style is not null && _tail is not null)
        {
            DrawRun(context, _style, _tail.Geometry);
        }
    }

    private void UpdatePlacement(Size size)
    {
        double width = TotalAdvance();
        FitScale = width > 0 && size.Width > 0 && width > size.Width ? size.Width / width : 1;
        double height = _committed?.Height ?? _tail?.Height ?? 0;
        SetIfChanged(_origin, TranslateTransform.XProperty, Math.Round((size.Width - (width * FitScale)) / 2));
        SetIfChanged(_origin, TranslateTransform.YProperty, Math.Round((size.Height - height) / 2));
        SetIfChanged(_fit, ScaleTransform.ScaleXProperty, FitScale);
        SetIfChanged(_tailShift, TranslateTransform.XProperty, _committed?.Advance ?? 0);
    }

    private static void SetIfChanged(DependencyObject target, DependencyProperty property, double value)
    {
        if ((double)target.GetValue(property) != value)
        {
            target.SetValue(property, value);
        }
    }

    private sealed class LineAutomationPeer(OutlinedCaptionLine owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(OutlinedCaptionLine);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        // A line fading out after expiry is gone for assistive technology at once.
        protected override string GetNameCore() => Line.IsExpiring ? string.Empty : Line.Text;

        protected override bool IsControlElementCore() => !Line.IsExpiring && !string.IsNullOrEmpty(Line.Text);

        protected override bool IsContentElementCore() => IsControlElementCore();

        private OutlinedCaptionLine Line => (OutlinedCaptionLine)Owner;
    }
}
