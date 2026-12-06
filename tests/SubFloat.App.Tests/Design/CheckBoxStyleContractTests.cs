using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// SPEC §5.4 gates 1, 2 and 9 for check boxes: <c>Controls.xaml</c> must ship a token-only <c>SubFloat.CheckBox</c>
/// style and an implicit <c>CheckBox</c> style based on it, so no CheckBox ever falls back to WPF-UI's default blue
/// accent. Every brush is a <c>DynamicResource Brush.*</c> token (Dark/Light/High-Contrast), the focus ring is the
/// shared accent ring, and the hit target is at least 24 px.
/// </summary>
public sealed class CheckBoxStyleContractTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly HashSet<string> BrushProperties = new(StringComparer.Ordinal)
    {
        "Background",
        "Foreground",
        "BorderBrush",
        "Fill",
        "Stroke",
    };

    [Fact]
    public void Controls_xaml_defines_named_and_implicit_token_check_box_styles()
    {
        XDocument doc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Controls.xaml"));
        XElement[] styles = [.. doc.Root!.Elements(WpfNs + "Style")];

        XElement named = Assert.Single(styles, s => s.Attribute(XamlNs + "Key")?.Value == "SubFloat.CheckBox");
        Assert.Equal("CheckBox", named.Attribute("TargetType")?.Value);

        XElement implicitStyle = Assert.Single(
            styles,
            s => s.Attribute(XamlNs + "Key") is null && s.Attribute("TargetType")?.Value == "CheckBox");
        Assert.Equal("{StaticResource SubFloat.CheckBox}", implicitStyle.Attribute("BasedOn")?.Value);

        Assert.Equal("{StaticResource FocusVisual.Accent}", SetterValue(named, "FocusVisualStyle"));

        string? minHeight = SetterValue(named, "MinHeight");
        Assert.Equal("{StaticResource Layout.MinHitTarget}", minHeight);
        XDocument layout = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Layout.xaml"));
        XElement hitTarget = Assert.Single(
            layout.Root!.Elements(),
            e => e.Attribute(XamlNs + "Key")?.Value == "Layout.MinHitTarget");
        Assert.True(double.Parse(hitTarget.Value.Trim(), CultureInfo.InvariantCulture) >= 24.0);

        // Checked state uses the single accent hue with the accent-foreground glyph.
        string template = named.ToString();
        Assert.Contains("{DynamicResource Brush.Accent}", template, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource Brush.AccentForeground}", template, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource Brush.Input}", template, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_box_style_references_only_dynamic_brush_tokens()
    {
        XDocument doc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Controls.xaml"));
        XElement named = Assert.Single(
            doc.Root!.Elements(WpfNs + "Style"),
            s => s.Attribute(XamlNs + "Key")?.Value == "SubFloat.CheckBox");

        List<string> violations = [];
        foreach (XElement element in named.DescendantsAndSelf())
        {
            // Setter Property="Background" Value="..." (style and trigger setters).
            if (element.Name.LocalName == "Setter"
                && element.Attribute("Property")?.Value is { } property
                && BrushProperties.Contains(property)
                && element.Attribute("Value")?.Value is { } setterValue)
            {
                CheckBrushValue($"Setter {property}", setterValue, violations);
            }

            foreach (XAttribute attribute in element.Attributes())
            {
                if (BrushProperties.Contains(attribute.Name.LocalName))
                {
                    CheckBrushValue($"<{element.Name.LocalName} {attribute.Name.LocalName}>", attribute.Value, violations);
                }
            }
        }

        Assert.True(violations.Count == 0, "SubFloat.CheckBox uses non-token brushes:\n" + string.Join('\n', violations));
    }

    private static void CheckBrushValue(string where, string value, List<string> violations)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("{TemplateBinding ", StringComparison.Ordinal))
        {
            return;
        }

        if (!trimmed.StartsWith("{DynamicResource Brush.", StringComparison.Ordinal))
        {
            violations.Add($"{where} = '{trimmed}'");
        }
    }

    private static string? SetterValue(XElement style, string property) =>
        style.Elements(WpfNs + "Setter")
            .FirstOrDefault(s => s.Attribute("Property")?.Value == property)?
            .Attribute("Value")?.Value;
}
