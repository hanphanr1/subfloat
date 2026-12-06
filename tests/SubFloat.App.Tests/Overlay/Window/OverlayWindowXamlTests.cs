using System.Globalization;
using System.IO;
using System.Xml.Linq;
using SubFloat.App.Tests.Design;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>
/// The overlay markup that the layered-window hit test depends on (SPEC §5.2): pixels with alpha 0 let clicks through,
/// so everything the user drags while unlocked needs a fill with non-zero opacity, and the corner grips must be seen.
/// </summary>
public sealed class OverlayWindowXamlTests
{
    private const string OverlayXamlPath = "Features/Overlay/Window/OverlayWindow.xaml";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] GripNames = ["GripTopLeft", "GripTopRight", "GripBottomLeft", "GripBottomRight"];

    [Fact]
    public void Unlocked_hit_backing_fills_the_caption_area_behind_the_caption_and_starts_collapsed()
    {
        XElement captionArea = Named(Load(), "CaptionArea");
        XElement backing = Named(captionArea, "UnlockedHitBacking");

        Assert.Equal(Presentation + "Rectangle", backing.Name);
        Assert.Same(captionArea, backing.Parent);
        Assert.Equal("Collapsed", backing.Attribute("Visibility")?.Value);
        Assert.Equal("{DynamicResource Brush.Background}", backing.Attribute("Fill")?.Value);
        AssertHitOpacity(backing);
        Assert.Null(backing.Attribute("IsHitTestVisible"));
        Assert.True(
            backing.ElementsBeforeSelf().All(e => e.Attribute(Xaml + "Name")?.Value != "CaptionHost"),
            "the backing must sit behind the caption, not over it");
    }

    [Fact]
    public void Unlocked_bar_row_has_no_backing_so_it_stays_click_through_around_the_bar()
    {
        XElement root = Named(Load(), "Root");

        Assert.Equal("{DynamicResource Brush.Transparent}", root.Attribute("Background")?.Value);
        Assert.DoesNotContain(
            Named(root, "UnlockedBar").DescendantsAndSelf(),
            e => e.Attribute(Xaml + "Name")?.Value == "UnlockedHitBacking");
    }

    [Fact]
    public void Corner_grips_are_full_size_hit_targets_with_a_visible_accent_mark()
    {
        XDocument doc = Load();
        foreach (string name in GripNames)
        {
            XElement grip = Named(doc.Root!, name);
            Assert.Equal("{DynamicResource Layout.MinHitTarget}", grip.Attribute("Width")?.Value);
            Assert.Equal("{DynamicResource Layout.MinHitTarget}", grip.Attribute("Height")?.Value);
            Assert.Equal("Hidden", grip.Attribute("Visibility")?.Value);

            XElement backing = Assert.Single(grip.Elements(Presentation + "Rectangle"));
            Assert.Equal("{DynamicResource Brush.Background}", backing.Attribute("Fill")?.Value);
            Assert.Null(backing.Attribute("Width")); // stretches over the whole 24 x 24 target
            Assert.Null(backing.Attribute("Height"));
            AssertHitOpacity(backing);

            XElement mark = Assert.Single(grip.Elements(Presentation + "Path"));
            Assert.Equal("{DynamicResource Brush.Accent}", mark.Attribute("Stroke")?.Value);
            Assert.Equal("{DynamicResource Layout.FocusRingThickness}", mark.Attribute("StrokeThickness")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(mark.Attribute("Data")?.Value), name);
            Assert.Null(mark.Attribute("Opacity"));
        }
    }

    [Fact]
    public void Overlay_window_markup_passes_the_token_lint()
    {
        string path = Path.Combine(DesignTestPaths.AppRoot, OverlayXamlPath);

        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(File.ReadAllText(path), OverlayXamlPath, isDesignFile: false);

        Assert.Empty(violations);
    }

    private static void AssertHitOpacity(XElement element)
    {
        double opacity = double.Parse(element.Attribute("Opacity")!.Value, CultureInfo.InvariantCulture);

        // At least alpha 1 of 255 (hit-testable), and invisible to the eye.
        Assert.InRange(opacity, 1.0 / 255, 0.02);
    }

    private static XDocument Load() =>
        XDocument.Load(Path.Combine(DesignTestPaths.AppRoot, OverlayXamlPath));

    private static XElement Named(XContainer scope, string name) =>
        Assert.Single(scope.Descendants(), e => e.Attribute(Xaml + "Name")?.Value == name);
}
