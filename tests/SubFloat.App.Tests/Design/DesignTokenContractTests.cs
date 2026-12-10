using System.Globalization;
using System.IO;
using System.Xml.Linq;
using SubFloat.App.Design;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Recomputes SPEC §5.1 / §5.2 token values, WCAG contrast ratios, single-accent-hue constraint,
/// radii, spacing, freeze discipline and App.xaml dictionary wiring directly from the XAML files.
/// </summary>
public sealed class DesignTokenContractTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Options = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";

    [Fact]
    public void Dark_tokens_match_spec_5_1_verbatim()
    {
        Dictionary<string, SrgbColor> colors = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.Dark.xaml"));

        Assert.Equal(ColorContrast.ParseHex("#121214"), colors[DesignTokenKeys.Colors.Background]);
        Assert.Equal(ColorContrast.ParseHex("#18181B"), colors[DesignTokenKeys.Colors.Surface]);
        Assert.Equal(ColorContrast.ParseHex("#1F1F23"), colors[DesignTokenKeys.Colors.Elevated]);
        Assert.Equal(ColorContrast.ParseHex("#27272A"), colors[DesignTokenKeys.Colors.Popover]);
        Assert.Equal(ColorContrast.ParseHex("#ECECEF"), colors[DesignTokenKeys.Colors.Foreground]);
        Assert.Equal(ColorContrast.ParseHex("#A1A1AA"), colors[DesignTokenKeys.Colors.MutedForeground]);
        Assert.Equal(ColorContrast.ParseHex("#14FFFFFF"), colors[DesignTokenKeys.Colors.Border]);
        Assert.Equal(ColorContrast.ParseHex("#1FFFFFFF"), colors[DesignTokenKeys.Colors.Input]);
        Assert.Equal(ColorContrast.ParseHex("#F2B84B"), colors[DesignTokenKeys.Colors.Accent]);
        Assert.Equal(ColorContrast.ParseHex("#1A1303"), colors[DesignTokenKeys.Colors.AccentForeground]);
        Assert.Equal(ColorContrast.ParseHex("#5CC79A"), colors[DesignTokenKeys.Colors.Success]);
        Assert.Equal(ColorContrast.ParseHex("#E8956A"), colors[DesignTokenKeys.Colors.Warning]);
        Assert.Equal(ColorContrast.ParseHex("#EF8A80"), colors[DesignTokenKeys.Colors.Destructive]);
    }

    [Fact]
    public void Light_tokens_match_spec_5_1_verbatim()
    {
        Dictionary<string, SrgbColor> colors = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.Light.xaml"));

        Assert.Equal(ColorContrast.ParseHex("#FAFAFA"), colors[DesignTokenKeys.Colors.Background]);
        Assert.Equal(ColorContrast.ParseHex("#FFFFFF"), colors[DesignTokenKeys.Colors.Surface]);
        Assert.Equal(ColorContrast.ParseHex("#FFFFFF"), colors[DesignTokenKeys.Colors.Elevated]);
        Assert.Equal(ColorContrast.ParseHex("#FFFFFF"), colors[DesignTokenKeys.Colors.Popover]);
        Assert.Equal(ColorContrast.ParseHex("#18181B"), colors[DesignTokenKeys.Colors.Foreground]);
        Assert.Equal(ColorContrast.ParseHex("#5B5B64"), colors[DesignTokenKeys.Colors.MutedForeground]);
        Assert.Equal(ColorContrast.ParseHex("#E4E4E7"), colors[DesignTokenKeys.Colors.Border]);
        Assert.Equal(ColorContrast.ParseHex("#D4D4D8"), colors[DesignTokenKeys.Colors.Input]);
        Assert.Equal(ColorContrast.ParseHex("#8A5A00"), colors[DesignTokenKeys.Colors.Accent]);
        Assert.Equal(ColorContrast.ParseHex("#FFFFFF"), colors[DesignTokenKeys.Colors.AccentForeground]);
        Assert.Equal(ColorContrast.ParseHex("#0F7B53"), colors[DesignTokenKeys.Colors.Success]);
        Assert.Equal(ColorContrast.ParseHex("#B4530F"), colors[DesignTokenKeys.Colors.Warning]);
        Assert.Equal(ColorContrast.ParseHex("#C0362C"), colors[DesignTokenKeys.Colors.Destructive]);
    }

    [Fact]
    public void Dark_light_and_high_contrast_dictionaries_define_all_core_semantic_keys()
    {
        foreach (string file in new[] { "Tokens.Dark.xaml", "Tokens.Light.xaml", "Tokens.HighContrast.xaml" })
        {
            XDocument doc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, file));
            HashSet<string> keys = doc.Root!
                .Elements()
                .Select(e => e.Attribute(Xaml + "Key")?.Value)
                .Where(k => k is not null)
                .ToHashSet(StringComparer.Ordinal)!;

            foreach (string colorKey in DesignTokenKeys.Colors.CoreSemanticKeys)
            {
                Assert.True(keys.Contains(colorKey), $"{file} is missing colour token '{colorKey}'.");
            }

            foreach (string brushKey in DesignTokenKeys.Brushes.CoreSemanticKeys)
            {
                Assert.True(keys.Contains(brushKey), $"{file} is missing brush token '{brushKey}'.");
            }
        }
    }

    [Fact]
    public void Dark_and_light_contrast_ratios_satisfy_spec_5_1_thresholds()
    {
        Dictionary<string, SrgbColor> dark = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.Dark.xaml"));
        Dictionary<string, SrgbColor> light = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.Light.xaml"));

        // Dark theme primary, secondary, accent and status pairs against background, surface, elevated and popover.
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Foreground], dark[DesignTokenKeys.Colors.Surface]) >= 14.9);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Foreground], dark[DesignTokenKeys.Colors.Background]) >= 14.9);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Foreground], dark[DesignTokenKeys.Colors.Elevated]) >= 12.0);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Foreground], dark[DesignTokenKeys.Colors.Popover]) >= 10.0);

        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.MutedForeground], dark[DesignTokenKeys.Colors.Surface]) >= 6.8);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.MutedForeground], dark[DesignTokenKeys.Colors.Popover]) >= ColorContrast.MinimumTextContrast);

        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Accent], dark[DesignTokenKeys.Colors.Surface]) >= 9.8);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.AccentForeground], dark[DesignTokenKeys.Colors.Accent]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.AccentForeground], dark[DesignTokenKeys.Colors.AccentHover]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.AccentForeground], dark[DesignTokenKeys.Colors.AccentPressed]) >= ColorContrast.MinimumTextContrast);

        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Success], dark[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Warning], dark[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(dark[DesignTokenKeys.Colors.Destructive], dark[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);

        // Light theme primary, secondary, accent and status pairs.
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Foreground], light[DesignTokenKeys.Colors.Surface]) >= 15.0);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Foreground], light[DesignTokenKeys.Colors.Background]) >= 15.0);

        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.MutedForeground], light[DesignTokenKeys.Colors.Background]) >= 6.3);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.MutedForeground], light[DesignTokenKeys.Colors.Surface]) >= 6.3);

        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Accent], light[DesignTokenKeys.Colors.Background]) >= 5.6);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Accent], light[DesignTokenKeys.Colors.Surface]) >= 5.6);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.AccentForeground], light[DesignTokenKeys.Colors.Accent]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.AccentForeground], light[DesignTokenKeys.Colors.AccentHover]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.AccentForeground], light[DesignTokenKeys.Colors.AccentPressed]) >= ColorContrast.MinimumTextContrast);

        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Success], light[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Warning], light[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);
        Assert.True(ColorContrast.ContrastRatio(light[DesignTokenKeys.Colors.Destructive], light[DesignTokenKeys.Colors.Surface]) >= ColorContrast.MinimumTextContrast);

        // High-contrast fallback palette satisfies WCAG AAA (>= 7:1) on black background.
        Dictionary<string, SrgbColor> hc = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.HighContrast.xaml"));
        Assert.True(ColorContrast.ContrastRatio(hc[DesignTokenKeys.Colors.Foreground], hc[DesignTokenKeys.Colors.Surface]) >= 7.0);
        Assert.True(ColorContrast.ContrastRatio(hc[DesignTokenKeys.Colors.Accent], hc[DesignTokenKeys.Colors.Surface]) >= 7.0);
        Assert.True(ColorContrast.ContrastRatio(hc[DesignTokenKeys.Colors.AccentForeground], hc[DesignTokenKeys.Colors.Accent]) >= 7.0);
    }

    [Fact]
    public void Overlay_plate_worst_case_contrast_over_pure_white_matches_spec_5_2()
    {
        Dictionary<string, SrgbColor> dark = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, "Tokens.Dark.xaml"));
        SrgbColor plate = dark[DesignTokenKeys.Colors.OverlayPlate];
        SrgbColor translation = dark[DesignTokenKeys.Colors.OverlayTranslation];
        SrgbColor source = dark[DesignTokenKeys.Colors.OverlaySource];

        XDocument layout = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Layout.xaml"));
        double defaultOpacity = ReadDoubleToken(layout, "Overlay.PlateOpacity.Default");
        Assert.Equal(0.72, defaultOpacity, precision: 4);

        SrgbColor pureWhite = ColorContrast.ParseHex("#FFFFFF");
        SrgbColor compositedPlate = ColorContrast.CompositeOver(plate, pureWhite, defaultOpacity);

        double translationContrast = ColorContrast.ContrastRatio(translation, compositedPlate);
        double sourceContrast = ColorContrast.ContrastRatio(source, compositedPlate);

        Assert.True(translationContrast >= 7.0, $"Expected >= 7.0:1 (SPEC 7.2:1), got {translationContrast:F2}:1");
        Assert.True(sourceContrast >= 5.0, $"Expected >= 5.0:1 (SPEC 5.1:1), got {sourceContrast:F2}:1");
    }

    [Fact]
    public void Overlay_aesthetic_variants_satisfy_wcag_aa_contrast_on_both_light_and_dark_scenes_and_freeze_all_brushes()
    {
        SrgbColor pureWhite = ColorContrast.ParseHex("#FFFFFF");
        SrgbColor darkScene = ColorContrast.ParseHex("#0D1017");

        string[] variantBrushKeys =
        [
            DesignTokenKeys.Brushes.OverlayMinimalTranslation,
            DesignTokenKeys.Brushes.OverlayMinimalSource,
            DesignTokenKeys.Brushes.OverlayMinimalOutline,
            DesignTokenKeys.Brushes.OverlayFrostedProFill,
            DesignTokenKeys.Brushes.OverlayFrostedProBorder,
            DesignTokenKeys.Brushes.OverlayFrostedProTranslation,
            DesignTokenKeys.Brushes.OverlayFrostedProSource,
            DesignTokenKeys.Brushes.OverlayFrostedProOutline,
            DesignTokenKeys.Brushes.OverlayCinematicPlate,
            DesignTokenKeys.Brushes.OverlayCinematicPlateBorder,
            DesignTokenKeys.Brushes.OverlayCinematicTranslation,
            DesignTokenKeys.Brushes.OverlayCinematicSource,
            DesignTokenKeys.Brushes.OverlayCinematicOutline,
        ];

        foreach (string file in new[] { "Tokens.Dark.xaml", "Tokens.Light.xaml", "Tokens.HighContrast.xaml" })
        {
            XDocument doc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, file));
            HashSet<string> keys = doc.Root!
                .Elements()
                .Select(e => e.Attribute(Xaml + "Key")?.Value)
                .Where(k => k is not null)
                .ToHashSet(StringComparer.Ordinal)!;

            foreach (string brushKey in variantBrushKeys)
            {
                Assert.True(keys.Contains(brushKey), $"{file} is missing variant brush token '{brushKey}'.");
            }

            if (file != "Tokens.HighContrast.xaml")
            {
                foreach (XElement gradient in doc.Root!.Elements(Wpf + "LinearGradientBrush"))
                {
                    string? freeze = gradient.Attribute(Options + "Freeze")?.Value;
                    string? key = gradient.Attribute(Xaml + "Key")?.Value;
                    Assert.True(
                        string.Equals(freeze, "True", StringComparison.OrdinalIgnoreCase),
                        $"{file}: LinearGradientBrush '{key}' must set PresentationOptions:Freeze=\"True\".");
                }
            }
        }

        foreach (string file in new[] { "Tokens.Dark.xaml", "Tokens.Light.xaml" })
        {
            Dictionary<string, SrgbColor> c = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, file));

            // Variant A (Minimal): white VI and cool EN sit on a near-opaque ink halo over pure white, and on dark scenes.
            // The halo itself must clear WCAG AA against #FFFFFF (no plate). B and C tokens below are unchanged.
            SrgbColor minOutline = c[DesignTokenKeys.Colors.OverlayMinimalOutline];
            Assert.True(minOutline.A >= 250, $"{file} Minimal outline alpha {minOutline.A} is too thin on white.");
            SrgbColor minOutlineOnWhite = ColorContrast.CompositeOver(minOutline, pureWhite);
            Assert.True(ColorContrast.ContrastRatio(minOutlineOnWhite, pureWhite) >= ColorContrast.MinimumTextContrast);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayMinimalTranslation], minOutlineOnWhite) >= ColorContrast.MinimumTextContrast);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayMinimalSource], minOutlineOnWhite) >= ColorContrast.MinimumTextContrast);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayMinimalTranslation], darkScene) >= ColorContrast.MinimumTextContrast);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayMinimalSource], darkScene) >= ColorContrast.MinimumTextContrast);

            // Variant B (FrostedGlassPro): both gradient stops over pure white AND dark must exceed WCAG AA (>= 4.5:1).
            foreach (string stopKey in new[] { DesignTokenKeys.Colors.OverlayFrostedProTop, DesignTokenKeys.Colors.OverlayFrostedProBottom })
            {
                SrgbColor onWhite = ColorContrast.CompositeOver(c[stopKey], pureWhite);
                SrgbColor onDark = ColorContrast.CompositeOver(c[stopKey], darkScene);
                Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayFrostedProTranslation], onWhite) >= ColorContrast.MinimumTextContrast);
                Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayFrostedProSource], onWhite) >= ColorContrast.MinimumTextContrast);
                Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayFrostedProTranslation], onDark) >= ColorContrast.MinimumTextContrast);
                Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayFrostedProSource], onDark) >= ColorContrast.MinimumTextContrast);
            }

            // Variant C (Cinematic): high-contrast solid dark bar over pure white AND dark; warm ivory VI stays inside amber hue family.
            SrgbColor cinemaOnWhite = ColorContrast.CompositeOver(c[DesignTokenKeys.Colors.OverlayCinematicPlate], pureWhite);
            SrgbColor cinemaOnDark = ColorContrast.CompositeOver(c[DesignTokenKeys.Colors.OverlayCinematicPlate], darkScene);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayCinematicTranslation], cinemaOnWhite) >= 7.0);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayCinematicSource], cinemaOnWhite) >= ColorContrast.MinimumTextContrast);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayCinematicTranslation], cinemaOnDark) >= 7.0);
            Assert.True(ColorContrast.ContrastRatio(c[DesignTokenKeys.Colors.OverlayCinematicSource], cinemaOnDark) >= ColorContrast.MinimumTextContrast);

            (double cinemaViHue, _) = ColorContrast.ToHslHueAndSaturation(c[DesignTokenKeys.Colors.OverlayCinematicTranslation]);
            Assert.InRange(cinemaViHue, 35.0, 50.0);
        }
    }

    [Fact]
    public void Palette_uses_exactly_one_amber_accent_hue_and_distinct_warning_orange()
    {
        foreach (string file in new[] { "Tokens.Dark.xaml", "Tokens.Light.xaml" })
        {
            Dictionary<string, SrgbColor> colors = LoadColorTokens(Path.Combine(DesignTestPaths.DesignDir, file));

            (double accentHue, double accentSat) = ColorContrast.ToHslHueAndSaturation(colors[DesignTokenKeys.Colors.Accent]);
            (double warningHue, _) = ColorContrast.ToHslHueAndSaturation(colors[DesignTokenKeys.Colors.Warning]);

            Assert.InRange(accentHue, 35.0, 45.0);
            Assert.True(accentSat >= 0.65, $"{file} accent saturation should be vivid amber, got {accentSat:F2}.");
            (double hoverHue, _) = ColorContrast.ToHslHueAndSaturation(colors[DesignTokenKeys.Colors.AccentHover]);
            (double pressedHue, _) = ColorContrast.ToHslHueAndSaturation(colors[DesignTokenKeys.Colors.AccentPressed]);
            Assert.InRange(hoverHue, 35.0, 45.0);
            Assert.InRange(pressedHue, 35.0, 45.0);
            Assert.True(Math.Abs(accentHue - warningHue) >= 12.0, $"{file} warning hue ({warningHue:F1}) must stay distinct from accent amber ({accentHue:F1}).");

            // All surface/text/border tokens must stay neutral (low saturation).
            string[] neutralKeys =
            [
                DesignTokenKeys.Colors.Background,
                DesignTokenKeys.Colors.Surface,
                DesignTokenKeys.Colors.Elevated,
                DesignTokenKeys.Colors.Popover,
                DesignTokenKeys.Colors.Foreground,
                DesignTokenKeys.Colors.MutedForeground,
                DesignTokenKeys.Colors.Border,
                DesignTokenKeys.Colors.Input,
            ];

            foreach (string key in neutralKeys)
            {
                (_, double sat) = ColorContrast.ToHslHueAndSaturation(colors[key]);
                Assert.True(sat <= 0.15, $"{file} neutral token '{key}' has unexpected saturation {sat:F2}.");
            }
        }
    }

    [Fact]
    public void Static_brushes_in_dark_and_light_are_frozen_and_high_contrast_uses_system_colors()
    {
        foreach (string file in new[] { "Tokens.Dark.xaml", "Tokens.Light.xaml" })
        {
            XDocument doc = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, file));
            List<XElement> brushes = doc.Root!.Elements(Wpf + "SolidColorBrush").ToList();
            Assert.NotEmpty(brushes);
            foreach (XElement brush in brushes)
            {
                string? freeze = brush.Attribute(Options + "Freeze")?.Value;
                string? key = brush.Attribute(Xaml + "Key")?.Value;
                Assert.True(
                    string.Equals(freeze, "True", StringComparison.OrdinalIgnoreCase),
                    $"{file}: SolidColorBrush '{key}' must set PresentationOptions:Freeze=\"True\" for RAM/CPU efficiency.");
            }
        }

        string hcXaml = File.ReadAllText(Path.Combine(DesignTestPaths.DesignDir, "Tokens.HighContrast.xaml"));
        Assert.Contains("SystemColors.WindowColorKey", hcXaml, StringComparison.Ordinal);
        Assert.Contains("SystemColors.WindowTextColorKey", hcXaml, StringComparison.Ordinal);
        Assert.Contains("SystemColors.HighlightColorKey", hcXaml, StringComparison.Ordinal);
        Assert.Contains("SystemColors.HighlightTextColorKey", hcXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Layout_tokens_define_spec_radii_and_4px_spacing_scale()
    {
        XDocument layout = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Layout.xaml"));

        Assert.Equal("6", ReadElementText(layout, DesignTokenKeys.Radii.Chip));
        Assert.Equal("8", ReadElementText(layout, DesignTokenKeys.Radii.Control));
        Assert.Equal("10", ReadElementText(layout, DesignTokenKeys.Radii.Card));
        Assert.Equal("12", ReadElementText(layout, DesignTokenKeys.Radii.OverlayPlate));
        Assert.Equal("16", ReadElementText(layout, DesignTokenKeys.Radii.Dialog));

        double[] expectedSpaceScale = [0, 4, 8, 12, 16, 20, 24, 32, 40, 48, 64];
        foreach (double px in expectedSpaceScale)
        {
            Assert.Equal(px, ReadDoubleToken(layout, $"Space.{(int)px}"));
        }

        Assert.Equal(40.0, ReadDoubleToken(layout, "Layout.RowHeight"));
        Assert.Equal(240.0, ReadDoubleToken(layout, "Layout.NavWidth"));
        Assert.Equal(24.0, ReadDoubleToken(layout, "Layout.MinHitTarget"));
        Assert.Equal(2.0, ReadDoubleToken(layout, "Layout.FocusRingThickness"));
        Assert.True(ReadDoubleToken(layout, "Layout.GroupGap") >= 2.0 * ReadDoubleToken(layout, "Layout.ItemGap"));
    }

    [Fact]
    public void App_xaml_preserves_explicit_shutdown_merges_lightweight_design_dictionaries_without_duplicates_and_defers_wpf_ui()
    {
        XDocument app = XDocument.Load(DesignTestPaths.AppXamlPath);
        Assert.Equal("SubFloat.App.App", app.Root!.Attribute(Xaml + "Class")?.Value);
        Assert.Equal("OnExplicitShutdown", app.Root!.Attribute("ShutdownMode")?.Value);

        // RAM-light startup (SPEC §4.9): heavy WPF-UI dictionaries are merged lazily by ThemeManager.EnsureWpfUiResourcesLoaded
        // before MainWindow or SetupWindow opens, never eagerly at tray-idle startup.
        string raw = File.ReadAllText(DesignTestPaths.AppXamlPath);
        Assert.DoesNotContain("ThemesDictionary", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("ControlsDictionary", raw, StringComparison.Ordinal);

        string[] requiredSources =
        [
            "Design/Tokens.Dark.xaml",
            "Design/Motion.xaml",
            "Design/Icons.xaml",
            "Design/Controls.xaml",
        ];

        List<string> mergedSources = app.Descendants(Wpf + "ResourceDictionary")
            .Select(e => e.Attribute("Source")?.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Replace('\\', '/'))
            .ToList();

        Assert.Equal(mergedSources.Count, mergedSources.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (string required in requiredSources)
        {
            Assert.True(
                mergedSources.Any(s => s.EndsWith(required, StringComparison.OrdinalIgnoreCase)),
                $"App.xaml must merge '{required}'.");
        }

        // Design/Controls.xaml already merges Typography.xaml and Layout.xaml; App.xaml must not duplicate them.
        Assert.DoesNotContain(mergedSources, s => s.EndsWith("Design/Typography.xaml", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(mergedSources, s => s.EndsWith("Design/Layout.xaml", StringComparison.OrdinalIgnoreCase));

        XDocument controls = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Controls.xaml"));
        HashSet<string> controlsMerged = controls.Descendants(Wpf + "ResourceDictionary")
            .Select(e => e.Attribute("Source")?.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Typography.xaml", controlsMerged);
        Assert.Contains("Layout.xaml", controlsMerged);
    }

    [Fact]
    public void Focus_ring_renders_outside_control_bounds_and_textbox_focus_has_zero_layout_shift()
    {
        XDocument layout = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Layout.xaml"));
        string focusMargin = ReadElementText(layout, "Margin.FocusOuter");
        double[] marginSides = focusMargin.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture))
            .ToArray();
        Assert.NotEmpty(marginSides);
        Assert.All(marginSides, side => Assert.True(side < 0, $"Margin.FocusOuter must be negative so the primary-button focus ring renders outside the accent fill, got '{focusMargin}'."));

        XDocument controls = XDocument.Load(Path.Combine(DesignTestPaths.DesignDir, "Controls.xaml"));

        XElement? focusStyle = controls.Root!.Elements(Wpf + "Style")
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, "FocusVisual.Accent", StringComparison.Ordinal));
        Assert.NotNull(focusStyle);
        XElement focusBorder = Assert.Single(focusStyle!.Descendants(Wpf + "Border"));
        Assert.Equal("{StaticResource Margin.FocusOuter}", focusBorder.Attribute("Margin")?.Value);
        Assert.Equal("{StaticResource Border.Thickness.Focus}", focusBorder.Attribute("BorderThickness")?.Value);
        Assert.Equal("{DynamicResource Brush.Accent}", focusBorder.Attribute("BorderBrush")?.Value);

        // Full-width list/nav rows must use the inset focus visual so ScrollContentPresenter does not clip it (MINOR-2).
        XElement? insetFocusStyle = controls.Root!.Elements(Wpf + "Style")
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, "FocusVisual.Accent.Inset", StringComparison.Ordinal));
        Assert.NotNull(insetFocusStyle);
        XElement insetBorder = Assert.Single(insetFocusStyle!.Descendants(Wpf + "Border"));
        Assert.Equal("{StaticResource Margin.None}", insetBorder.Attribute("Margin")?.Value);
        Assert.Equal("{StaticResource Border.Thickness.Focus}", insetBorder.Attribute("BorderThickness")?.Value);
        Assert.Equal("{DynamicResource Brush.Accent}", insetBorder.Attribute("BorderBrush")?.Value);

        XElement? rowStyle = controls.Root!.Elements(Wpf + "Style")
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, "SubFloat.ListBoxItem.Row", StringComparison.Ordinal));
        Assert.NotNull(rowStyle);
        Assert.Contains(
            rowStyle!.Elements(Wpf + "Setter"),
            s => s.Attribute("Property")?.Value == "FocusVisualStyle"
                 && s.Attribute("Value")?.Value == "{StaticResource FocusVisual.Accent.Inset}");

        // TextBox focus must not mutate BorderThickness (which would shift text layout by 1 px).
        XElement? textBoxStyle = controls.Root!.Elements(Wpf + "Style")
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, "SubFloat.TextBox", StringComparison.Ordinal));
        Assert.NotNull(textBoxStyle);
        foreach (XElement trigger in textBoxStyle!.Descendants(Wpf + "Trigger"))
        {
            foreach (XElement setter in trigger.Elements(Wpf + "Setter"))
            {
                Assert.NotEqual("BorderThickness", setter.Attribute("Property")?.Value);
            }
        }
    }

    [Fact]
    public void Frosted_highlight_is_never_nested_inside_padded_caption_plate()
    {
        string overlayXamlPath = Path.Combine(
            DesignTestPaths.AppRoot, "Features", "Overlay", "Captions", "CaptionOverlayView.xaml");
        XDocument overlayDoc = XDocument.Load(overlayXamlPath);

        XElement? plate = overlayDoc.Descendants()
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Name")?.Value, "Plate", StringComparison.Ordinal));
        XElement? highlight = overlayDoc.Descendants()
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Name")?.Value, "FrostedHighlight", StringComparison.Ordinal));

        Assert.NotNull(plate);
        Assert.NotNull(highlight);
        Assert.DoesNotContain(highlight!, plate!.Descendants());
    }

    private static Dictionary<string, SrgbColor> LoadColorTokens(string path)
    {
        XDocument doc = XDocument.Load(path);
        var map = new Dictionary<string, SrgbColor>(StringComparer.Ordinal);
        foreach (XElement el in doc.Root!.Elements(Wpf + "Color"))
        {
            string? key = el.Attribute(Xaml + "Key")?.Value;
            if (key is not null)
            {
                map[key] = ColorContrast.ParseHex(el.Value.Trim());
            }
        }

        return map;
    }

    private static string ReadElementText(XDocument doc, string key)
    {
        XElement? element = doc.Root!.Elements()
            .FirstOrDefault(e => string.Equals(e.Attribute(Xaml + "Key")?.Value, key, StringComparison.Ordinal));
        Assert.NotNull(element);
        return element!.Value.Trim();
    }

    private static double ReadDoubleToken(XDocument doc, string key) =>
        double.Parse(ReadElementText(doc, key), NumberStyles.Float, CultureInfo.InvariantCulture);
}
