using System.IO;
using System.Xml.Linq;
using SubFloat.App.Tests.Design;
using Xunit;

namespace SubFloat.App.Tests.CaptionPreferences;

/// <summary>
/// Structural guard for SPEC §5.4 gate 11 (no clipping at 100/150/200% scaling and 16–64 px caption sizes): the live
/// preview renderer must sit inside a DownOnly uniform Viewbox inside the clipping preview stage, so it shrinks to fit
/// instead of being cut off, and is never upscaled. The pixel-level proof lives in
/// <c>CaptionPreviewFitUiSmokeTests</c> (UiSmoke STA host).
/// </summary>
public sealed class CaptionPreviewFitXamlTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Live_preview_renderer_is_wrapped_in_a_down_only_uniform_viewbox_inside_the_preview_stage()
    {
        string path = Path.Combine(DesignTestPaths.AppRoot, "Features", "CaptionSettings", "CaptionSettingsView.xaml");
        XDocument doc = XDocument.Load(path);

        XElement renderer = Assert.Single(
            doc.Descendants(),
            e => e.Name.LocalName == "CaptionPreviewRenderer" && e.Attribute(XamlNs + "Name")?.Value == "LiveCaptionPreview");
        Assert.Null(renderer.Attribute("Margin"));

        XElement viewbox = Assert.IsType<XElement>(renderer.Parent);
        Assert.Equal(WpfNs + "Viewbox", viewbox.Name);
        Assert.Equal("Uniform", viewbox.Attribute("Stretch")?.Value);
        Assert.Equal("DownOnly", viewbox.Attribute("StretchDirection")?.Value);
        Assert.Equal("{StaticResource Padding.16}", viewbox.Attribute("Margin")?.Value);

        XElement stage = Assert.Single(
            viewbox.Ancestors(WpfNs + "Border"),
            b => b.Attribute("Style")?.Value == "{StaticResource Captions.PreviewStage}");
        Assert.Equal("True", stage.Attribute("ClipToBounds")?.Value);
    }
}
