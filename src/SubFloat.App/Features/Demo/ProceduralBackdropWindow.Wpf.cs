using System.Windows;
using System.Windows.Media;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Borderless, non-activating synthetic backdrop window drawn procedurally in C# (zero XAML raw literals, zero timers,
/// zero third-party media/brands). Used by UI smoke tests to verify overlay readability across Dark, White, and Busy
/// scenes (PLAN LC-40, SPEC §5.2 &amp; §7).
/// </summary>
public sealed class ProceduralBackdropWindow : Window
{
    private readonly BackdropCanvas _canvas;

    public ProceduralBackdropWindow(DemoBackdropKind kind = DemoBackdropKind.Dark, double width = 1280, double height = 720)
    {
        Title = "SubFloat Procedural Backdrop";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Width = width;
        Height = height;

        _canvas = new BackdropCanvas(kind);
        Content = _canvas;
    }

    public DemoBackdropKind BackdropKind
    {
        get => _canvas.Kind;
        set => _canvas.Kind = value;
    }

    private sealed class BackdropCanvas(DemoBackdropKind kind) : FrameworkElement
    {
        private DemoBackdropKind _kind = kind;

        public DemoBackdropKind Kind
        {
            get => _kind;
            set
            {
                if (_kind != value)
                {
                    _kind = value;
                    InvalidateVisual();
                }
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            ProceduralBackdropRenderer.Draw(drawingContext, RenderSize, _kind);
        }
    }
}
