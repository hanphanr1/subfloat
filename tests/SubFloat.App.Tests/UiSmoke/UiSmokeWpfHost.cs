using System.Globalization;
using System.IO;
using System.IO.Packaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.App.Features.Demo;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.UiSmoke;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UiSmokeCollection : ICollectionFixture<UiSmokeWpfHost>
{
    public const string Name = "UiSmoke";
}

/// <summary>Result of capturing an overlay over a procedural backdrop, including whether desktop BitBlt succeeded or fell back.</summary>
public sealed record OverlayCaptureResult(
    byte[] BgraPixels,
    int Width,
    int Height,
    PixelRegion OverlayBounds,
    PixelRegion PlateBounds,
    IReadOnlyList<CaptionLineRegion> LineBounds,
    bool UsedDesktopCapture,
    string CaptureMethodSummary);

/// <summary>
/// Shared single-STA WPF dispatcher and <see cref="Application"/> host for all LC-40 UI smoke tests.
/// Loads the exact production Design resource dictionaries from <c>App.xaml</c> once so every real production
/// Window and UserControl (<c>MainWindow</c>, <c>SetupWindow</c>, <c>OverlayWindow</c>, tray menu) resolves
/// <c>{StaticResource ...}</c> and <c>{DynamicResource ...}</c> identically to the shipped app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiSmokeWpfHost : IDisposable
{
    private const int Srccopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const int DibRgbColors = 0;

    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(60);

    private readonly Thread _staThread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly List<Window> _trackedWindows = [];
    private UiScreenshotGenerator? _screenshots;
    private Dispatcher? _dispatcher;
    private Exception? _startupError;
    private bool _disposed;

    public UiSmokeWpfHost()
    {
        _staThread = new Thread(RunStaLoop)
        {
            Name = "SubFloat.UiSmoke.STA",
            IsBackground = true,
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException("Timed out starting UiSmoke WPF STA host.");
        }

        if (_startupError is not null)
        {
            ExceptionDispatchInfo.Capture(_startupError).Throw();
        }
    }

    public Dispatcher Dispatcher => _dispatcher ?? throw new InvalidOperationException("UiSmoke STA dispatcher is not initialized.");

    internal UiScreenshotGenerator Screenshots => _screenshots ??= new UiScreenshotGenerator(this);

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Exception? error = null;
        DispatcherOperation op = Dispatcher.BeginInvoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });

        DispatcherOperationStatus status = op.Wait(InvokeTimeout);
        if (status != DispatcherOperationStatus.Completed)
        {
            throw new TimeoutException($"UiSmoke STA operation timed out ({status}).");
        }

        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    public T Invoke<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        T result = default!;
        // Statement lambda forces binding to Invoke(Action) rather than recursing into Invoke<T>(Func<T>).
        Invoke(() =>
        {
            result = func();
        });
        return result;
    }

    public void Track(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _trackedWindows.Add(window);
    }

    public void CloseTrackedWindows()
    {
        for (int i = _trackedWindows.Count - 1; i >= 0; i--)
        {
            Window win = _trackedWindows[i];
            try
            {
                if (win.IsLoaded)
                {
                    win.Close();
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        _trackedWindows.Clear();
    }

    public void Pump()
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => { }));
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    public void ApplyTheme(ResolvedTheme theme) => ApplyTheme(theme, isLightHighContrast: false);

    /// <summary>Applies a theme with an explicit High-Contrast polarity (never reads the runner's OS colours).</summary>
    public void ApplyTheme(ResolvedTheme theme, bool isLightHighContrast)
    {
        ResourceDictionary? root = Application.Current?.Resources;
        if (root is not null)
        {
            ThemeManager.ApplyTo(root, theme, isLightHighContrast);
        }
    }

    /// <summary>
    /// Creates a <see cref="SystemColors"/> override <see cref="ResourceDictionary"/> simulating Windows High Contrast
    /// Black or White without mutating OS settings. Merge it into <see cref="Application.Resources"/> (not a window):
    /// <c>Tokens.HighContrast.xaml</c> brushes live at application level and resolve their dynamic
    /// <c>SystemColors</c> keys there.
    /// </summary>
    public static ResourceDictionary CreateHighContrastSystemColorOverrides(bool darkScheme)
    {
        var dict = new ResourceDictionary();
        Color window = darkScheme ? Color.FromRgb(0x00, 0x00, 0x00) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        Color control = darkScheme ? Color.FromRgb(0x14, 0x14, 0x14) : Color.FromRgb(0xF2, 0xF2, 0xF2);
        Color text = darkScheme ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x00, 0x00, 0x00);
        Color muted = darkScheme ? Color.FromRgb(0xD4, 0xD4, 0xD8) : Color.FromRgb(0x27, 0x27, 0x2A);
        Color highlight = darkScheme ? Color.FromRgb(0xF2, 0xB8, 0x4B) : Color.FromRgb(0x00, 0x00, 0x9F);
        Color highlightText = darkScheme ? Color.FromRgb(0x00, 0x00, 0x00) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        Color hotTrack = darkScheme ? Color.FromRgb(0xFF, 0xAA, 0x44) : Color.FromRgb(0x99, 0x00, 0x00);

        dict[SystemColors.WindowColorKey] = window;
        dict[SystemColors.ControlColorKey] = control;
        dict[SystemColors.WindowTextColorKey] = text;
        dict[SystemColors.GrayTextColorKey] = muted;
        dict[SystemColors.HighlightColorKey] = highlight;
        dict[SystemColors.HighlightTextColorKey] = highlightText;
        dict[SystemColors.HotTrackColorKey] = hotTrack;
        return dict;
    }

    public static byte[] RenderVisualToPng(FrameworkElement element, double dpi, string outputPath, out int pixelWidth, out int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(element);
        double widthDip = element.ActualWidth > 0 ? element.ActualWidth : element.DesiredSize.Width;
        double heightDip = element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height;
        if (widthDip <= 0 || heightDip <= 0)
        {
            throw new InvalidOperationException($"Visual '{element.GetType().Name}' has empty render size ({widthDip}x{heightDip}).");
        }

        double scale = dpi / 96.0;
        pixelWidth = Math.Max(1, (int)Math.Round(widthDip * scale));
        pixelHeight = Math.Max(1, (int)Math.Round(heightDip * scale));

        var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(element);
        rtb.Freeze();

        SavePng(rtb, outputPath);
        return CopyBgraPixels(rtb);
    }

    /// <summary>
    /// Captures a live <see cref="OverlayWindow"/> over a <see cref="ProceduralBackdropWindow"/>.
    /// Attempts real desktop GDI capture (<c>SRCCOPY | CAPTUREBLT</c>) first; verifies both that the layered overlay
    /// appeared AND that pixels outside the overlay match our procedural backdrop (zero foreign-window contamination).
    /// Falls back to <see cref="RenderTargetBitmap"/> composition over <see cref="ProceduralBackdropRenderer"/> ONLY
    /// when desktop capture fails, is occluded, or is explicitly skipped (high-DPI / animation frames), and records the
    /// exact reason (PLAN R7 / SPEC §8 #10).
    /// </summary>
    public OverlayCaptureResult CaptureOverlayOverBackdrop(
        ProceduralBackdropWindow backdropWindow,
        OverlayWindow overlayWindow,
        DemoBackdropKind backdropKind,
        string outputPath,
        double dpi = 96.0,
        bool preferComposedOnly = false,
        string? composedReason = null)
    {
        double scale = dpi / 96.0;
        int width = Math.Max(1, (int)Math.Round(backdropWindow.ActualWidth * scale));
        int height = Math.Max(1, (int)Math.Round(backdropWindow.ActualHeight * scale));

        int overlayW = Math.Max(1, (int)Math.Round(overlayWindow.ActualWidth * scale));
        int overlayH = Math.Max(1, (int)Math.Round(overlayWindow.ActualHeight * scale));
        int overlayX = Math.Clamp((width - overlayW) / 2, 0, Math.Max(0, width - overlayW));
        int overlayY = Math.Clamp(height - overlayH - (int)Math.Round(44 * scale), 0, Math.Max(0, height - overlayH));
        var overlayRegion = new PixelRegion(overlayX, overlayY, overlayW, overlayH);
        PixelRegion plateRegion = ComputePlateBounds(overlayWindow, overlayX, overlayY, overlayW, overlayH, scale);
        IReadOnlyList<CaptionLineRegion> lineRegions = ComputeLineBounds(overlayWindow, overlayX, overlayY, scale);

        string fallbackReason = preferComposedOnly
            ? (composedReason ?? "intentional-composed-capture")
            : string.Empty;

        if (!preferComposedOnly && Math.Abs(dpi - 96.0) < 0.1)
        {
            Point screenOrigin = backdropWindow.PointToScreen(new Point(0, 0));
            int screenLeft = (int)Math.Round(screenOrigin.X);
            int screenTop = (int)Math.Round(screenOrigin.Y);
            overlayWindow.Left = backdropWindow.Left + overlayX;
            overlayWindow.Top = backdropWindow.Top + overlayY;
            Pump();
            Thread.Sleep(50);

            if (TryCaptureDesktopBitBlt(screenLeft, screenTop, width, height, out byte[]? desktopBgra, out string error))
            {
                byte[] pureBackdrop = CopyBgraPixels(ProceduralBackdropRenderer.RenderToBitmap(width, height, backdropKind, dpi));
                bool hasVisibleContent = UiSmokeManifest.HasNonSolidPixels(desktopBgra!, width, height);
                bool overlayDiffersFromBackdrop = RegionDiffersSignificantly(desktopBgra!, pureBackdrop, width, height, plateRegion);
                bool backdropClean = OutsideRegionMatchesBackdrop(
                    desktopBgra!, pureBackdrop, width, height, overlayRegion, out double outsideMatchRatio);

                if (hasVisibleContent && overlayDiffersFromBackdrop && backdropClean)
                {
                    var desktopBitmap = BitmapSource.Create(
                        width, height, dpi, dpi, PixelFormats.Bgra32, null, desktopBgra!, width * 4);
                    desktopBitmap.Freeze();
                    SavePng(desktopBitmap, outputPath);
                    return new OverlayCaptureResult(
                        desktopBgra!,
                        width,
                        height,
                        overlayRegion,
                        plateRegion,
                        lineRegions,
                        UsedDesktopCapture: true,
                        CaptureMethodSummary: string.Create(CultureInfo.InvariantCulture, $"desktop-bitblt-captureblt (backdropMatch={outsideMatchRatio:P1})"));
                }

                fallbackReason = !hasVisibleContent
                    ? "desktop BitBlt returned a uniform/blank frame on headless session"
                    : !backdropClean
                        ? string.Create(CultureInfo.InvariantCulture, $"desktop BitBlt was occluded outside overlay bounds (backdropMatch={outsideMatchRatio:P1})")
                        : "desktop BitBlt missed the WS_EX_LAYERED overlay pixels";
            }
            else
            {
                fallbackReason = error;
            }
        }

        // Composed rendering: RenderTargetBitmap of OverlayWindow.Content composited over ProceduralBackdropRenderer.
        RenderTargetBitmap composed = ComposeOverlayOverBackdropBitmap(
            backdropWindow,
            overlayWindow,
            backdropKind,
            dpi,
            out int ovPxW,
            out int ovPxH);

        SavePng(composed, outputPath);
        byte[] composedPixels = CopyBgraPixels(composed);
        var actualRegion = new PixelRegion(overlayX, overlayY, ovPxW, ovPxH);
        string prefix = preferComposedOnly ? "composed-rendertargetbitmap-intentional" : "composed-rendertargetbitmap-fallback";
        return new OverlayCaptureResult(
            composedPixels,
            width,
            height,
            actualRegion,
            plateRegion,
            lineRegions,
            UsedDesktopCapture: false,
            CaptureMethodSummary: $"{prefix} ({fallbackReason})");
    }

    /// <summary>Composes the overlay visual cleanly over a procedural backdrop into a frozen bitmap (used for PNG and GIF frames).</summary>
    public RenderTargetBitmap ComposeOverlayOverBackdropBitmap(
        ProceduralBackdropWindow backdropWindow,
        OverlayWindow overlayWindow,
        DemoBackdropKind backdropKind,
        double dpi,
        out int overlayPixelWidth,
        out int overlayPixelHeight)
    {
        double scale = dpi / 96.0;
        int width = Math.Max(1, (int)Math.Round(backdropWindow.ActualWidth * scale));
        int height = Math.Max(1, (int)Math.Round(backdropWindow.ActualHeight * scale));

        int overlayW = Math.Max(1, (int)Math.Round(overlayWindow.ActualWidth * scale));
        int overlayH = Math.Max(1, (int)Math.Round(overlayWindow.ActualHeight * scale));
        int overlayX = Math.Clamp((width - overlayW) / 2, 0, Math.Max(0, width - overlayW));
        int overlayY = Math.Clamp(height - overlayH - (int)Math.Round(44 * scale), 0, Math.Max(0, height - overlayH));

        RenderTargetBitmap backdropBmp = ProceduralBackdropRenderer.RenderToBitmap(width, height, backdropKind, dpi);
        return ComposeOverlayOverBackdropBitmap(
            backdropBmp,
            overlayWindow,
            dpi,
            out overlayPixelWidth,
            out overlayPixelHeight);
    }

    /// <summary>Captures an overlay composed over a custom procedural backdrop bitmap (e.g., cinematic bright+dark showcase).</summary>
    public OverlayCaptureResult CaptureOverlayOverCustomBackdrop(
        RenderTargetBitmap backdropBmp,
        OverlayWindow overlayWindow,
        string outputPath,
        string composedReason,
        double dpi = 96.0)
    {
        ArgumentNullException.ThrowIfNull(backdropBmp);
        ArgumentNullException.ThrowIfNull(overlayWindow);

        double scale = dpi / 96.0;
        int width = backdropBmp.PixelWidth;
        int height = backdropBmp.PixelHeight;
        int overlayW = Math.Max(1, (int)Math.Round(overlayWindow.ActualWidth * scale));
        int overlayH = Math.Max(1, (int)Math.Round(overlayWindow.ActualHeight * scale));
        int overlayX = Math.Clamp((width - overlayW) / 2, 0, Math.Max(0, width - overlayW));
        int overlayY = Math.Clamp(height - overlayH - (int)Math.Round(44 * scale), 0, Math.Max(0, height - overlayH));

        PixelRegion plateRegion = ComputePlateBounds(overlayWindow, overlayX, overlayY, overlayW, overlayH, scale);
        IReadOnlyList<CaptionLineRegion> lineRegions = ComputeLineBounds(overlayWindow, overlayX, overlayY, scale);

        RenderTargetBitmap composed = ComposeOverlayOverBackdropBitmap(
            backdropBmp,
            overlayWindow,
            dpi,
            out int ovPxW,
            out int ovPxH);

        SavePng(composed, outputPath);
        byte[] composedPixels = CopyBgraPixels(composed);
        var actualRegion = new PixelRegion(overlayX, overlayY, ovPxW, ovPxH);
        return new OverlayCaptureResult(
            composedPixels,
            width,
            height,
            actualRegion,
            plateRegion,
            lineRegions,
            UsedDesktopCapture: false,
            CaptureMethodSummary: $"composed-rendertargetbitmap-intentional ({composedReason})");
    }

    /// <summary>Composes the overlay visual cleanly over an already-rendered backdrop bitmap.</summary>
    public RenderTargetBitmap ComposeOverlayOverBackdropBitmap(
        RenderTargetBitmap backdropBmp,
        OverlayWindow overlayWindow,
        double dpi,
        out int overlayPixelWidth,
        out int overlayPixelHeight)
    {
        ArgumentNullException.ThrowIfNull(backdropBmp);
        ArgumentNullException.ThrowIfNull(overlayWindow);

        double scale = dpi / 96.0;
        int width = backdropBmp.PixelWidth;
        int height = backdropBmp.PixelHeight;

        int overlayW = Math.Max(1, (int)Math.Round(overlayWindow.ActualWidth * scale));
        int overlayH = Math.Max(1, (int)Math.Round(overlayWindow.ActualHeight * scale));
        int overlayX = Math.Clamp((width - overlayW) / 2, 0, Math.Max(0, width - overlayW));
        int overlayY = Math.Clamp(height - overlayH - (int)Math.Round(44 * scale), 0, Math.Max(0, height - overlayH));

        var overlayVisual = (FrameworkElement)overlayWindow.Content;
        overlayPixelWidth = Math.Max(1, (int)Math.Round(overlayVisual.ActualWidth * scale));
        overlayPixelHeight = Math.Max(1, (int)Math.Round(overlayVisual.ActualHeight * scale));
        var overlayBmp = new RenderTargetBitmap(overlayPixelWidth, overlayPixelHeight, dpi, dpi, PixelFormats.Pbgra32);
        overlayBmp.Render(overlayVisual);
        overlayBmp.Freeze();

        var composedVisual = new DrawingVisual();
        using (DrawingContext dc = composedVisual.RenderOpen())
        {
            dc.DrawImage(backdropBmp, new Rect(0, 0, width / scale, height / scale));
            dc.DrawImage(overlayBmp, new Rect(overlayX / scale, overlayY / scale, overlayPixelWidth / scale, overlayPixelHeight / scale));
        }

        var composed = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        composed.Render(composedVisual);
        composed.Freeze();
        return composed;
    }

    private static PixelRegion ComputePlateBounds(
        OverlayWindow overlayWindow,
        int overlayX,
        int overlayY,
        int overlayW,
        int overlayH,
        double scale)
    {
        if (overlayWindow.Content is FrameworkElement root
            && overlayWindow.CaptionContent is FrameworkElement captionView
            && captionView.FindName("Plate") is FrameworkElement plate
            && plate.ActualWidth > 0
            && plate.ActualHeight > 0)
        {
            try
            {
                Rect bounds = plate.TransformToAncestor(root).TransformBounds(new Rect(0, 0, plate.ActualWidth, plate.ActualHeight));
                int inset = (int)Math.Round(6 * scale);
                int pxW = Math.Max(16, (int)Math.Round(bounds.Width * scale) - (inset * 2));
                int pxH = Math.Max(16, (int)Math.Round(bounds.Height * scale) - (inset * 2));
                return new PixelRegion(
                    overlayX + (int)Math.Round(bounds.X * scale) + inset,
                    overlayY + (int)Math.Round(bounds.Y * scale) + inset,
                    pxW,
                    pxH);
            }
            catch (InvalidOperationException)
            {
            }
        }

        return new PixelRegion(
            overlayX + 8,
            overlayY + (int)(overlayH * 0.25),
            Math.Max(16, overlayW - 16),
            Math.Max(16, (int)(overlayH * 0.55)));
    }

    private static IReadOnlyList<CaptionLineRegion> ComputeLineBounds(
        OverlayWindow overlayWindow,
        int overlayX,
        int overlayY,
        double scale)
    {
        List<CaptionLineRegion> lines = [];
        if (overlayWindow.Content is not FrameworkElement root
            || overlayWindow.CaptionContent is not CaptionOverlayView captionView)
        {
            return lines;
        }

        for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
        {
            TryAddLineRegion(lines, root, captionView.SourceLineElement(slot), "Source", slot, overlayX, overlayY, scale);
            TryAddLineRegion(lines, root, captionView.TranslationLineElement(slot), "Translation", slot, overlayX, overlayY, scale);
        }

        return lines;
    }

    private static void TryAddLineRegion(
        List<CaptionLineRegion> target,
        FrameworkElement root,
        OutlinedCaptionLine line,
        string track,
        int slot,
        int overlayX,
        int overlayY,
        double scale)
    {
        if (line.Visibility != Visibility.Visible
            || string.IsNullOrWhiteSpace(line.Text)
            || line.ActualWidth <= 0
            || line.ActualHeight <= 0)
        {
            return;
        }

        try
        {
            Rect bounds = line.TransformToAncestor(root).TransformBounds(new Rect(0, 0, line.ActualWidth, line.ActualHeight));
            var region = new PixelRegion(
                overlayX + (int)Math.Round(bounds.X * scale),
                overlayY + (int)Math.Round(bounds.Y * scale),
                Math.Max(8, (int)Math.Round(bounds.Width * scale)),
                Math.Max(8, (int)Math.Round(bounds.Height * scale)));
            target.Add(new CaptionLineRegion(track, slot, region));
        }
        catch (InvalidOperationException)
        {
        }
    }

    public static void SavePng(BitmapSource source, string outputPath)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    public static byte[] CopyBgraPixels(BitmapSource source)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bgra.PixelWidth * 4;
        byte[] pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    public static byte[] LoadPngAsBgra(string path, out int width, out int height)
    {
        using var stream = File.OpenRead(path);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        width = frame.PixelWidth;
        height = frame.PixelHeight;
        return CopyBgraPixels(frame);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false })
            {
                _dispatcher.Invoke(CloseTrackedWindows);
                _dispatcher.InvokeShutdown();
            }
        }
        catch (Exception)
        {
        }

        _staThread.Join(TimeSpan.FromSeconds(10));
        _ready.Dispose();
    }

    private void RunStaLoop()
    {
        try
        {
            if (!UriParser.IsKnownScheme("pack"))
            {
                _ = PackUriHelper.UriSchemePack;
            }

            if (Application.ResourceAssembly is null)
            {
                try
                {
                    Application.ResourceAssembly = typeof(App).Assembly;
                }
                catch (InvalidOperationException)
                {
                }
            }

            if (Application.Current is null)
            {
                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                };
                LoadDesignDictionaries(app.Resources);
            }
            else if (!Application.Current.Resources.MergedDictionaries.Any(d => ThemeResolver.IsTokenDictionaryPath(d.Source?.OriginalString)))
            {
                LoadDesignDictionaries(Application.Current.Resources);
            }

            _dispatcher = Dispatcher.CurrentDispatcher;
        }
        catch (Exception ex)
        {
            _startupError = ex;
        }
        finally
        {
            _ready.Set();
        }

        if (_startupError is null)
        {
            Dispatcher.Run();
        }
    }

    private static void LoadDesignDictionaries(ResourceDictionary target)
    {
        target.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        target.MergedDictionaries.Add(new ControlsDictionary());
        foreach (string path in new[] { "Tokens.Dark", "Typography", "Layout", "Motion", "Icons", "Controls" })
        {
            target.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri($"Design/{path}.xaml") });
        }
    }

    private static bool RegionDiffersSignificantly(
        ReadOnlySpan<byte> actual,
        ReadOnlySpan<byte> baseline,
        int width,
        int height,
        PixelRegion region)
    {
        int x0 = Math.Clamp(region.X, 0, width - 1);
        int y0 = Math.Clamp(region.Y, 0, height - 1);
        int x1 = Math.Clamp(region.X + region.Width, x0 + 1, width);
        int y1 = Math.Clamp(region.Y + region.Height, y0 + 1, height);

        int changedPixels = 0;
        int totalSampled = 0;

        for (int y = y0; y < y1; y += 2)
        {
            for (int x = x0; x < x1; x += 2)
            {
                int idx = ((y * width) + x) * 4;
                int diff = Math.Abs(actual[idx] - baseline[idx])
                    + Math.Abs(actual[idx + 1] - baseline[idx + 1])
                    + Math.Abs(actual[idx + 2] - baseline[idx + 2]);
                if (diff > 36)
                {
                    changedPixels++;
                }

                totalSampled++;
            }
        }

        return totalSampled > 0 && changedPixels > Math.Max(40, totalSampled / 20);
    }

    private static bool OutsideRegionMatchesBackdrop(
        ReadOnlySpan<byte> actual,
        ReadOnlySpan<byte> expectedBackdrop,
        int width,
        int height,
        PixelRegion excludedOverlay,
        out double matchRatio)
    {
        const int margin = 6;
        int ex0 = excludedOverlay.X - margin;
        int ey0 = excludedOverlay.Y - margin;
        int ex1 = excludedOverlay.X + excludedOverlay.Width + margin;
        int ey1 = excludedOverlay.Y + excludedOverlay.Height + margin;

        int matched = 0;
        int sampled = 0;
        long totalChannelDiff = 0;

        for (int y = 4; y < height - 4; y += 8)
        {
            for (int x = 4; x < width - 4; x += 8)
            {
                if (x >= ex0 && x < ex1 && y >= ey0 && y < ey1)
                {
                    continue;
                }

                int idx = ((y * width) + x) * 4;
                int db = Math.Abs(actual[idx] - expectedBackdrop[idx]);
                int dg = Math.Abs(actual[idx + 1] - expectedBackdrop[idx + 1]);
                int dr = Math.Abs(actual[idx + 2] - expectedBackdrop[idx + 2]);
                totalChannelDiff += db + dg + dr;
                if (db <= 12 && dg <= 12 && dr <= 12)
                {
                    matched++;
                }

                sampled++;
            }
        }

        matchRatio = sampled > 0 ? (double)matched / sampled : 0.0;
        double meanPerChannel = sampled > 0 ? (double)totalChannelDiff / (sampled * 3.0) : 255.0;
        return sampled > 0 && matchRatio >= 0.95 && meanPerChannel <= 4.0;
    }

    private static bool TryCaptureDesktopBitBlt(int left, int top, int width, int height, out byte[]? bgra, out string error)
    {
        bgra = null;
        error = string.Empty;

        nint screenDc = GetDC(0);
        if (screenDc == 0)
        {
            error = "GetDC(0) returned null";
            return false;
        }

        nint memDc = 0;
        nint bmp = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
            {
                error = "CreateCompatibleDC failed";
                return false;
            }

            var bmi = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    BiWidth = width,
                    BiHeight = -height, // top-down DIB
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = 0, // BI_RGB
                },
            };

            bmp = CreateDIBSection(memDc, ref bmi, DibRgbColors, out nint bitsPtr, 0, 0);
            if (bmp == 0 || bitsPtr == 0)
            {
                error = "CreateDIBSection failed";
                return false;
            }

            oldObj = SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, Srccopy | CaptureBlt))
            {
                error = $"BitBlt failed (Win32 error {Marshal.GetLastWin32Error()})";
                return false;
            }

            int byteCount = width * height * 4;
            byte[] buffer = new byte[byteCount];
            Marshal.Copy(bitsPtr, buffer, 0, byteCount);

            // GDI BitBlt leaves alpha undefined (0x00) on opaque desktop surfaces; normalize to opaque 0xFF.
            for (int i = 3; i < byteCount; i += 4)
            {
                buffer[i] = 255;
            }

            bgra = buffer;
            return true;
        }
        finally
        {
            if (oldObj != 0 && memDc != 0)
            {
                _ = SelectObject(memDc, oldObj);
            }

            if (bmp != 0)
            {
                _ = DeleteObject(bmp);
            }

            if (memDc != 0)
            {
                _ = DeleteDC(memDc);
            }

            _ = ReleaseDC(0, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint RgbQuad;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateDIBSection(nint hdc, ref BitmapInfo pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int w, int h, nint hdcSrc, int xSrc, int ySrc, int rop);
}
