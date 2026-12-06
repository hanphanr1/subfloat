using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SubFloat.App.Design;

namespace SubFloat.App.Features.Tray;

/// <summary>
/// Renders frozen <see cref="DrawingImage"/> tray vectors from LC-29 (<c>Design/Icons.xaml</c>) to 32×32 PNG-in-ICO
/// <see cref="Icon"/> instances and keeps a bounded 12-entry cache (6 states × 2 taskbar themes).
/// Disposed cleanly on shutdown so zero GDI icon handles leak.
/// </summary>
internal sealed class TrayIconRenderer : IDisposable
{
    public const int IconPixelSize = 32;

    private readonly Dictionary<(TrayIconKind Kind, bool LightTaskbar), Icon> cache = [];
    private ResourceDictionary? fallbackIcons;
    private bool disposed;

    public Icon? GetIcon(TrayIconKind kind, bool lightTaskbar)
    {
        if (disposed)
        {
            return null;
        }

        (TrayIconKind, bool) cacheKey = (kind, lightTaskbar);
        if (cache.TryGetValue(cacheKey, out Icon? cached))
        {
            return cached;
        }

        string resourceKey = TrayIconCatalog.GetResourceKey(kind, lightTaskbar);
        DrawingImage? drawing = ResolveDrawingImage(resourceKey);
        if (drawing is null)
        {
            return null;
        }

        byte[] icoBytes = RenderToIcoBytes(drawing, IconPixelSize);
        using var stream = new MemoryStream(icoBytes, writable: false);
        var icon = new Icon(stream);
        cache[cacheKey] = icon;
        return icon;
    }

    public static byte[] RenderToIcoBytes(DrawingImage image, int pixelSize = IconPixelSize)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pixelSize, 0);

        var visual = new DrawingVisual();
        using (DrawingContext ctx = visual.RenderOpen())
        {
            ctx.DrawImage(image, new Rect(0, 0, pixelSize, pixelSize));
        }

        var bitmap = new RenderTargetBitmap(pixelSize, pixelSize, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var pngStream = new MemoryStream();
        encoder.Save(pngStream);
        byte[] png = pngStream.ToArray();

        // Standard Windows Vista+ PNG-in-ICO container: 6-byte ICONDIR + 16-byte ICONDIRENTRY + PNG payload.
        byte[] ico = new byte[22 + png.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(0, 2), 0); // reserved
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2, 2), 1); // type = icon
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4, 2), 1); // count = 1

        byte dim = pixelSize >= 256 ? (byte)0 : (byte)pixelSize;
        ico[6] = dim;  // width
        ico[7] = dim;  // height
        ico[8] = 0;    // palette colours
        ico[9] = 0;    // reserved
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10, 2), 1);  // colour planes
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12, 2), 32); // bits per pixel
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(14, 4), (uint)png.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18, 4), 22u); // offset to PNG payload
        png.CopyTo(ico, 22);

        return ico;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (Icon icon in cache.Values)
        {
            icon.Dispose();
        }

        cache.Clear();
    }

    private DrawingImage? ResolveDrawingImage(string resourceKey)
    {
        if (Application.Current?.TryFindResource(resourceKey) is DrawingImage appDrawing)
        {
            return appDrawing;
        }

        fallbackIcons ??= new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") };
        return fallbackIcons[resourceKey] as DrawingImage;
    }
}
