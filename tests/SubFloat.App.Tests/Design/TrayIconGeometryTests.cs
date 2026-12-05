using System.Buffers.Binary;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SubFloat.App.Design;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Verifies original vector app icon, multi-size ICO asset, and that every tray state icon
/// differs by geometric silhouette (never colour alone; SPEC §5.3).
/// </summary>
public sealed partial class TrayIconGeometryTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void All_tray_state_icons_in_xaml_exist_and_have_pairwise_distinct_geometry()
    {
        XDocument iconsDoc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Icons.xaml"));
        var darkSignatures = new Dictionary<TrayIconKind, string>();
        var lightSignatures = new Dictionary<TrayIconKind, string>();

        foreach (TrayIconKind kind in TrayIconCatalog.All)
        {
            string darkKey = TrayIconCatalog.GetResourceKey(kind, lightTaskbar: false);
            XElement? darkResource = iconsDoc.Root!.Elements()
                .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, darkKey, StringComparison.Ordinal));
            Assert.True(darkResource is not null, $"Icons.xaml is missing dark-taskbar tray icon resource '{darkKey}'.");

            string darkSignature = ExtractXamlGeometrySignature(darkResource!);
            Assert.False(string.IsNullOrWhiteSpace(darkSignature), $"Tray icon '{darkKey}' has empty vector geometry.");
            darkSignatures[kind] = darkSignature;

            string lightKey = TrayIconCatalog.GetResourceKey(kind, lightTaskbar: true);
            XElement? lightResource = iconsDoc.Root!.Elements()
                .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, lightKey, StringComparison.Ordinal));
            Assert.True(lightResource is not null, $"Icons.xaml is missing light-taskbar tray icon resource '{lightKey}'.");

            string lightSignature = ExtractXamlGeometrySignature(lightResource!);
            Assert.Equal(darkSignature, lightSignature);
            lightSignatures[kind] = lightSignature;
        }

        // Every pair of tray states must differ in geometry alone (stripping all brushes/colours).
        TrayIconKind[] kinds = TrayIconCatalog.All;
        for (int i = 0; i < kinds.Length; i++)
        {
            for (int j = i + 1; j < kinds.Length; j++)
            {
                Assert.NotEqual(darkSignatures[kinds[i]], darkSignatures[kinds[j]]);
                Assert.NotEqual(lightSignatures[kinds[i]], lightSignatures[kinds[j]]);
            }
        }
    }

    [Fact]
    public void All_tray_state_svg_assets_exist_and_have_pairwise_distinct_geometry()
    {
        var signatures = new Dictionary<TrayIconKind, string>();

        foreach (TrayIconKind kind in TrayIconCatalog.All)
        {
            string file = Path.Combine(DesignTestPaths.IconsDir, TrayIconCatalog.GetSvgAssetName(kind));
            Assert.True(File.Exists(file), $"Missing tray SVG asset '{file}'.");

            XDocument svg = XDocument.Load(file);
            string sig = ExtractSvgGeometrySignature(svg);
            Assert.False(string.IsNullOrWhiteSpace(sig), $"SVG '{file}' has empty geometry.");
            signatures[kind] = sig;
        }

        TrayIconKind[] kinds = TrayIconCatalog.All;
        for (int i = 0; i < kinds.Length; i++)
        {
            for (int j = i + 1; j < kinds.Length; j++)
            {
                Assert.NotEqual(signatures[kinds[i]], signatures[kinds[j]]);
            }
        }
    }

    [Fact]
    public void App_icon_exists_as_xaml_svg_and_valid_multisize_ico()
    {
        XDocument iconsDoc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Icons.xaml"));
        XElement? appIcon = iconsDoc.Root!.Elements()
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, DesignTokenKeys.Icons.App, StringComparison.Ordinal));
        Assert.NotNull(appIcon);
        Assert.False(string.IsNullOrWhiteSpace(ExtractXamlGeometrySignature(appIcon!)));

        string svgPath = Path.Combine(DesignTestPaths.IconsDir, "subfloat-app.svg");
        Assert.True(File.Exists(svgPath), "Missing subfloat-app.svg.");
        Assert.False(string.IsNullOrWhiteSpace(ExtractSvgGeometrySignature(XDocument.Load(svgPath))));

        string icoPath = Path.Combine(DesignTestPaths.IconsDir, "subfloat-app.ico");
        Assert.True(File.Exists(icoPath), "Missing subfloat-app.ico.");

        byte[] ico = File.ReadAllBytes(icoPath);
        Assert.True(ico.Length >= 22 && ico.Length < 250_000, $"Unexpected ICO size: {ico.Length} bytes.");
        // ICONDIR header: reserved = 0, type = 1 (icon), count >= 4 sizes.
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2, 2)));
        ushort imageCount = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4, 2));
        Assert.True(imageCount >= 4, $"Expected multi-size ICO (>= 4 sizes), got {imageCount}.");
    }

    private static string ExtractXamlGeometrySignature(XElement resource)
    {
        List<string> parts = [];
        foreach (XElement el in resource.DescendantsAndSelf())
        {
            string? geometry = el.Attribute("Geometry")?.Value
                ?? el.Attribute("Data")?.Value;
            if (!string.IsNullOrWhiteSpace(geometry))
            {
                parts.Add("G:" + NormalizeWhitespace(geometry));
            }

            if (el.Name.LocalName == "EllipseGeometry")
            {
                parts.Add($"E:{el.Attribute("Center")?.Value}|{el.Attribute("RadiusX")?.Value}|{el.Attribute("RadiusY")?.Value}");
            }
            else if (el.Name.LocalName == "RectangleGeometry")
            {
                parts.Add($"R:{el.Attribute("Rect")?.Value}|{el.Attribute("RadiusX")?.Value}|{el.Attribute("RadiusY")?.Value}");
            }
        }

        return string.Join(";", parts);
    }

    private static string ExtractSvgGeometrySignature(XDocument svg)
    {
        List<string> parts = [];
        foreach (XElement el in svg.Descendants())
        {
            switch (el.Name.LocalName)
            {
                case "path":
                    parts.Add("P:" + NormalizeWhitespace(el.Attribute("d")?.Value ?? ""));
                    break;
                case "rect":
                    parts.Add($"R:{el.Attribute("x")?.Value},{el.Attribute("y")?.Value},{el.Attribute("width")?.Value},{el.Attribute("height")?.Value},{el.Attribute("rx")?.Value}");
                    break;
                case "circle":
                    parts.Add($"C:{el.Attribute("cx")?.Value},{el.Attribute("cy")?.Value},{el.Attribute("r")?.Value}");
                    break;
                case "line":
                    parts.Add($"L:{el.Attribute("x1")?.Value},{el.Attribute("y1")?.Value},{el.Attribute("x2")?.Value},{el.Attribute("y2")?.Value}");
                    break;
                case "polygon":
                case "polyline":
                    parts.Add($"G:{NormalizeWhitespace(el.Attribute("points")?.Value ?? "")}");
                    break;
            }
        }

        return string.Join(";", parts);
    }

    private static string NormalizeWhitespace(string s) => WhitespaceRegex().Replace(s.Trim(), " ");

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
