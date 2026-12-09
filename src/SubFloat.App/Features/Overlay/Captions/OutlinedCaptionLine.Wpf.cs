using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// How one caption track draws: typeface and size, fill, thin crisp outline pen, and feathered multi-pass soft drop shadow.
/// All brushes, pens, and shadow transforms are frozen and built once with the style (zero per-frame allocations).
/// </summary>
public sealed record CaptionTextStyle(
    Typeface Typeface,
    double FontSize,
    Brush Fill,
    Pen? Outline,
    Pen? Shadow,
    Transform ShadowTransform,
    Brush? ShadowFill = null,
    Pen? ShadowMid = null,
    Transform? ShadowMidTransform = null,
    Pen? ShadowOuter = null,
    Transform? ShadowOuterTransform = null);

/// <summary>
/// One centered caption line slot (SPEC §5.2 / P0-G): glyph outlines drawn with a thin crisp stroke and soft feathered
/// downward drop shadow behind the fill, committed text at full opacity and the unstable tail at constant 75 %,
/// centered inside the shrink-to-content rounded pill and scaled down only if a single unbreakable token exceeds the
/// available slot width.
/// </summary>
/// <remarks>
/// <para>
/// Append-only rendering: when new words append to an active line, already-rendered prefix runs remain rock-steady
/// in their cached geometry with zero opacity/offset motion, while only the newly appended suffix animates in via
/// <see cref="AppendLayer"/> and <see cref="AppendOffset"/>. Provisional-to-final translation refinements crossfade
/// in place using <see cref="OutgoingLayer"/> and <see cref="IncomingLayer"/> with zero height jump.
/// </para>
/// <para>
/// Geometry is built only when text, typeface, size or DPI changes, and is looked up in the shared
/// <see cref="CaptionGeometryCache"/> first; an unchanged line rebuilds nothing and <see cref="OnRender"/> only replays
/// cached frozen outlines. Zero per-frame loops or bitmap shader passes.
/// </para>
/// </remarks>
public sealed class OutlinedCaptionLine : FrameworkElement
{
    private readonly CaptionGeometryCache _cache;
    private readonly DrawingGroup _tailLayer = new();
    private readonly DrawingGroup _appendLayer = new();
    private readonly DrawingGroup _outgoingLayer = new();
    private readonly DrawingGroup _incomingLayer = new();
    private readonly TranslateTransform _offset = new();
    private readonly TranslateTransform _appendOffset = new();

    // Placement of the drawn runs, reused for every paint and updated only when runs or render size change.
    private readonly TranslateTransform _origin = new();
    private readonly ScaleTransform _fit = new();
    private readonly TranslateTransform _tailShift = new();
    private readonly TranslateTransform _appendShift = new();
    private readonly TranslateTransform _appendedTailShift = new();

    private CaptionTextStyle? _style;
    private string _text = string.Empty;
    private int _tailStart;
    private int _appendStart;
    private CaptionGlyphRun? _committed;
    private CaptionGlyphRun? _tail;
    private CaptionGlyphRun? _appendedCommitted;
    private CaptionGlyphRun? _appendedTail;
    private bool _isCrossfading;
    private double _pixelsPerDip;
    private double _lastDesiredWidth;

    public OutlinedCaptionLine(CaptionGeometryCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _tailLayer.Opacity = CaptionMotion.TailOpacity;
        _appendLayer.Transform = _appendOffset;
        RenderTransform = _offset;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
    }

    /// <summary>The slide/rise transform (<c>RenderTransform</c>).</summary>
    public TranslateTransform Offset => _offset;

    /// <summary>The unstable tail's layer; its opacity stays constant at 0.75.</summary>
    public DrawingGroup TailLayer => _tailLayer;

    /// <summary>Layer holding only the newly appended word/tail during append-only entrance.</summary>
    public DrawingGroup AppendLayer => _appendLayer;

    /// <summary>Subtle vertical slide transform for <see cref="AppendLayer"/> only (prefix never moves).</summary>
    public TranslateTransform AppendOffset => _appendOffset;

    /// <summary>Previous line drawing fading out in place during a translation crossfade.</summary>
    public DrawingGroup OutgoingLayer => _outgoingLayer;

    /// <summary>New line drawing fading in during a translation crossfade.</summary>
    public DrawingGroup IncomingLayer => _incomingLayer;

    public string Text => _text;

    /// <summary>Presenter id of the line shown (0 when empty).</summary>
    public long LineId { get; private set; }

    /// <summary>The line is fading out after expiry and keeps its old words until a new line arrives.</summary>
    public bool IsExpiring { get; set; }

    public int TailStart => _tailStart;

    /// <summary>Character offset where the newly appended slice begins (<see cref="Text"/> length when no append slice).</summary>
    public int AppendStart => _appendStart;

    public bool IsOutlineDrawn => _style?.Outline is not null;

    public bool IsDropShadowDrawn => _style is not null && (_style.Shadow is not null || _style.ShadowFill is not null);

    public CaptionTextStyle? TextStyle => _style;

    /// <summary>Horizontal scale applied because the line was wider than the slot (1 when it fits).</summary>
    public double FitScale { get; private set; } = 1;

    /// <summary>Horizontal draw origin inside the line element (centered horizontally).</summary>
    public double OriginX => _origin.X;

    /// <summary>Measured text advance width (plus outline headroom) reported to the shrink-to-content pill.</summary>
    public double ContentWidth => ComputeDesiredWidth();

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
            RedrawLayeredGroups();
            NotifyDesiredWidthChanged();
            UpdatePlacement(RenderSize);
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Shows <paramref name="line"/>. When <paramref name="appendOffset"/> is in <c>(0, text.Length)</c>,
    /// characters before <paramref name="appendOffset"/> remain static while only the appended suffix is placed
    /// in <see cref="AppendLayer"/>.
    /// </summary>
    public void SetLine(in CaptionLine line, bool keepSplitForSettle = false, int appendOffset = -1)
    {
        string text = line.Text ?? string.Empty;
        int tailStart = line.TailSpan.IsEmpty ? text.Length : Math.Clamp(line.TailSpan.Start, 0, text.Length);
        int normalizedAppend = appendOffset > 0 && appendOffset < text.Length ? appendOffset : text.Length;
        LineId = line.IsEmpty ? 0 : line.LineId;
        if (keepSplitForSettle && string.Equals(text, _text, StringComparison.Ordinal))
        {
            return;
        }

        if (!_isCrossfading
            && string.Equals(text, _text, StringComparison.Ordinal)
            && tailStart == _tailStart
            && (appendOffset < 0 || normalizedAppend == _appendStart))
        {
            return;
        }

        ClearCrossfadeLayers();
        _text = text;
        _tailStart = tailStart;
        _appendStart = normalizedAppend;
        RebuildRuns();
        InvalidateVisual();
    }

    /// <summary>
    /// Snapshots the currently displayed text into <see cref="OutgoingLayer"/> and prepares <see cref="IncomingLayer"/>
    /// with <paramref name="line"/> so <see cref="CaptionAnimator"/> can crossfade them in place without re-layout.
    /// </summary>
    public void SetLineWithCrossfade(in CaptionLine line)
    {
        string text = line.Text ?? string.Empty;
        int tailStart = line.TailSpan.IsEmpty ? text.Length : Math.Clamp(line.TailSpan.Start, 0, text.Length);
        LineId = line.IsEmpty ? 0 : line.LineId;

        if (_style is null || _text.Length == 0 || string.Equals(text, _text, StringComparison.Ordinal))
        {
            SetLine(line);
            return;
        }

        // Snapshot current static visual into _outgoingLayer before replacing runs.
        using (DrawingContext outCtx = _outgoingLayer.Open())
        {
            DrawCurrentRuns(outCtx, includeAppendInline: true);
        }

        _isCrossfading = true;
        _text = text;
        _tailStart = tailStart;
        _appendStart = text.Length;
        RebuildRuns();
        RedrawIncomingLayer();
        InvalidateVisual();
    }

    /// <summary>Clears any active crossfade snapshot (e.g. when reduced motion snaps immediately).</summary>
    public void ClearCrossfade()
    {
        if (!_isCrossfading)
        {
            return;
        }

        ClearCrossfadeLayers();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double desiredWidth = ComputeDesiredWidth();
        if (desiredWidth <= 0)
        {
            return default;
        }

        double width = double.IsFinite(availableSize.Width)
            ? Math.Min(desiredWidth, availableSize.Width)
            : desiredWidth;
        double height = double.IsFinite(availableSize.Height)
            ? availableSize.Height
            : Math.Ceiling(MaxRunHeight());
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _pixelsPerDip = newDpi.PixelsPerDip;
        ClearCrossfadeLayers();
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

        if (_style is null || (!_isCrossfading && _committed is null && _tail is null && _appendedCommitted is null && _appendedTail is null))
        {
            return;
        }

        drawingContext.PushTransform(_origin);
        if (FitScale < 1)
        {
            drawingContext.PushTransform(_fit);
        }

        if (_isCrossfading)
        {
            drawingContext.DrawDrawing(_outgoingLayer);
            drawingContext.DrawDrawing(_incomingLayer);
        }
        else
        {
            DrawCurrentRuns(drawingContext, includeAppendInline: false);
        }

        if (FitScale < 1)
        {
            drawingContext.Pop();
        }

        drawingContext.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LineAutomationPeer(this);

    private void DrawCurrentRuns(DrawingContext drawingContext, bool includeAppendInline)
    {
        if (_style is null)
        {
            return;
        }

        if (_committed is not null)
        {
            DrawRun(drawingContext, _style, _committed.Geometry);
        }

        if (_tail is not null)
        {
            drawingContext.PushTransform(_tailShift);
            if (includeAppendInline)
            {
                drawingContext.PushOpacity(CaptionMotion.TailOpacity);
                DrawRun(drawingContext, _style, _tail.Geometry);
                drawingContext.Pop();
            }
            else
            {
                drawingContext.DrawDrawing(_tailLayer);
            }

            drawingContext.Pop();
        }

        if (_appendedCommitted is not null || _appendedTail is not null)
        {
            drawingContext.PushTransform(_appendShift);
            if (includeAppendInline)
            {
                DrawAppendedRuns(drawingContext);
            }
            else
            {
                drawingContext.DrawDrawing(_appendLayer);
            }

            drawingContext.Pop();
        }
    }

    private void DrawAppendedRuns(DrawingContext context)
    {
        if (_style is null)
        {
            return;
        }

        double x = 0;
        if (_appendedCommitted is not null)
        {
            DrawRun(context, _style, _appendedCommitted.Geometry);
            x += _appendedCommitted.Advance;
        }

        if (_appendedTail is not null)
        {
            if (x > 0)
            {
                if (_appendedTailShift.X != x)
                {
                    _appendedTailShift.X = x;
                }

                context.PushTransform(_appendedTailShift);
            }

            context.PushOpacity(CaptionMotion.TailOpacity);
            DrawRun(context, _style, _appendedTail.Geometry);
            context.Pop();

            if (x > 0)
            {
                context.Pop();
            }
        }
    }

    private static void DrawRun(DrawingContext context, CaptionTextStyle style, Geometry geometry)
    {
        if (style.ShadowOuter is not null && style.ShadowOuterTransform is not null)
        {
            context.PushTransform(style.ShadowOuterTransform);
            context.DrawGeometry(null, style.ShadowOuter, geometry);
            context.Pop();
        }

        if (style.ShadowMid is not null && style.ShadowMidTransform is not null)
        {
            context.PushTransform(style.ShadowMidTransform);
            context.DrawGeometry(null, style.ShadowMid, geometry);
            context.Pop();
        }

        if (style.Shadow is not null || style.ShadowFill is not null)
        {
            context.PushTransform(style.ShadowTransform);
            context.DrawGeometry(style.ShadowFill, style.Shadow, geometry);
            context.Pop();
        }

        if (style.Outline is not null)
        {
            // Thin crisp stroke drawn strictly BEHIND the fill so the glyph interior stays sharp.
            context.DrawGeometry(null, style.Outline, geometry);
        }

        context.DrawGeometry(style.Fill, null, geometry);
    }

    private double ComputeDesiredWidth()
    {
        double width = TotalAdvance();
        if (width <= 0)
        {
            return 0;
        }

        double strokePad = _style?.Outline is { } pen ? pen.Thickness : 0;
        return Math.Ceiling(width + strokePad);
    }

    private void NotifyDesiredWidthChanged()
    {
        double nextDesiredWidth = ComputeDesiredWidth();
        if (Math.Abs(nextDesiredWidth - _lastDesiredWidth) > 0.5)
        {
            _lastDesiredWidth = nextDesiredWidth;
            InvalidateMeasure();
        }
    }

    private double TotalAdvance() =>
        (_committed?.Advance ?? 0)
        + (_tail?.Advance ?? 0)
        + (_appendedCommitted?.Advance ?? 0)
        + (_appendedTail?.Advance ?? 0);

    private double MaxRunHeight()
    {
        double height = _committed?.Height ?? 0;
        if (_tail is not null && _tail.Height > height)
        {
            height = _tail.Height;
        }

        if (_appendedCommitted is not null && _appendedCommitted.Height > height)
        {
            height = _appendedCommitted.Height;
        }

        if (_appendedTail is not null && _appendedTail.Height > height)
        {
            height = _appendedTail.Height;
        }

        return height;
    }

    private void RebuildRuns()
    {
        if (_style is null || _text.Length == 0)
        {
            _committed = null;
            _tail = null;
            _appendedCommitted = null;
            _appendedTail = null;
            RedrawLayeredGroups();
            NotifyDesiredWidthChanged();
            UpdatePlacement(RenderSize);
            return;
        }

        if (_pixelsPerDip <= 0)
        {
            _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        }

        int split = Math.Clamp(_appendStart, 0, _text.Length);
        int staticCommittedEnd = Math.Min(_tailStart, split);
        int staticTailStart = staticCommittedEnd;
        int staticTailEnd = split;

        _committed = staticCommittedEnd > 0
            ? _cache.Get(Key(staticCommittedEnd == _text.Length ? _text : _text[..staticCommittedEnd]))
            : null;
        _tail = staticTailEnd > staticTailStart
            ? _cache.Get(Key(_text[staticTailStart..staticTailEnd]))
            : null;

        if (split < _text.Length)
        {
            int appendedCommittedEnd = Math.Max(split, _tailStart);
            _appendedCommitted = appendedCommittedEnd > split
                ? _cache.Get(Key(_text[split..appendedCommittedEnd]))
                : null;
            _appendedTail = appendedCommittedEnd < _text.Length
                ? _cache.Get(Key(_text[appendedCommittedEnd..]))
                : null;
        }
        else
        {
            _appendedCommitted = null;
            _appendedTail = null;
        }

        RedrawLayeredGroups();
        NotifyDesiredWidthChanged();
        UpdatePlacement(RenderSize);
    }

    private CaptionGeometryKey Key(string text) => new(text, _style!.Typeface, _style.FontSize, _pixelsPerDip);

    private void RedrawLayeredGroups()
    {
        using (DrawingContext tailContext = _tailLayer.Open())
        {
            if (_style is not null && _tail is not null)
            {
                DrawRun(tailContext, _style, _tail.Geometry);
            }
        }

        using (DrawingContext appendContext = _appendLayer.Open())
        {
            if (_style is not null && (_appendedCommitted is not null || _appendedTail is not null))
            {
                DrawAppendedRuns(appendContext);
            }
        }

        if (_isCrossfading)
        {
            RedrawIncomingLayer();
        }
    }

    private void RedrawIncomingLayer()
    {
        using DrawingContext inCtx = _incomingLayer.Open();
        DrawCurrentRuns(inCtx, includeAppendInline: true);
    }

    private void ClearCrossfadeLayers()
    {
        if (!_isCrossfading)
        {
            return;
        }

        _isCrossfading = false;
        using (_outgoingLayer.Open())
        {
        }

        using (_incomingLayer.Open())
        {
        }
    }

    private void UpdatePlacement(Size size)
    {
        double width = TotalAdvance();
        double strokePad = _style?.Outline is { } pen ? pen.Thickness : 0;
        double availableTextWidth = Math.Max(0, size.Width - strokePad);
        FitScale = width > 0 && availableTextWidth > 0 && width > availableTextWidth
            ? availableTextWidth / width
            : 1;
        double height = MaxRunHeight();
        double drawnWidth = width * FitScale;
        // Center runs horizontally inside the line element (paired with HorizontalAlignment=Center in the pill).
        double x = Math.Max(0, Math.Round((size.Width - drawnWidth) / 2.0));
        double y = Math.Round((size.Height - height) / 2.0);
        double tailX = _committed?.Advance ?? 0;
        double appendX = tailX + (_tail?.Advance ?? 0);

        if (_origin.X != x)
        {
            _origin.X = x;
        }

        if (_origin.Y != y)
        {
            _origin.Y = y;
        }

        if (_fit.ScaleX != FitScale)
        {
            _fit.ScaleX = FitScale;
        }

        if (_tailShift.X != tailX)
        {
            _tailShift.X = tailX;
        }

        if (_appendShift.X != appendX)
        {
            _appendShift.X = appendX;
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
