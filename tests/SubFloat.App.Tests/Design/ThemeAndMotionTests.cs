using System.IO;
using System.Text;
using SubFloat.App.Design;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>Verifies theme resolution, WCAG contrast maths, and motion policy / reduced-motion rules.</summary>
public sealed class ThemeAndMotionTests
{
    [Theory]
    [InlineData(ResolvedTheme.Dark, false, "Dark")]
    [InlineData(ResolvedTheme.Dark, true, "Dark")]
    [InlineData(ResolvedTheme.Light, false, "Light")]
    [InlineData(ResolvedTheme.Light, true, "Light")]
    [InlineData(ResolvedTheme.HighContrast, false, "HCBlack")]
    [InlineData(ResolvedTheme.HighContrast, true, "HCWhite")]
    public void Wpf_ui_theme_uri_maps_to_a_real_baml_resource_inside_wpf_ui_assembly(
        ResolvedTheme theme,
        bool isLightHighContrast,
        string expectedName)
    {
        Assert.Equal(expectedName, ThemeResolver.GetWpfUiThemeResourceName(theme, isLightHighContrast));
        string uri = ThemeResolver.GetWpfUiThemePackUriString(theme, isLightHighContrast);
        Assert.EndsWith($"/{expectedName}.xaml", uri, StringComparison.Ordinal);
        Assert.True(ThemeResolver.IsWpfUiThemeDictionaryPath(uri));

        string wpfUiDll = LocateWpfUiDll();
        byte[] dllBytes = File.ReadAllBytes(wpfUiDll);
        string expectedBaml = $"resources/theme/{expectedName.ToLowerInvariant()}.baml";
        Assert.True(
            ContainsUtf16LeAscii(dllBytes, expectedBaml),
            $"Expected WPF-UI BAML resource '{expectedBaml}' inside '{wpfUiDll}'.");
    }

    [Theory]
    [InlineData(ThemePreference.Dark, false, false, ResolvedTheme.Dark)]
    [InlineData(ThemePreference.Dark, false, true, ResolvedTheme.Dark)]
    [InlineData(ThemePreference.Light, false, false, ResolvedTheme.Light)]
    [InlineData(ThemePreference.System, false, false, ResolvedTheme.Dark)]
    [InlineData(ThemePreference.System, false, true, ResolvedTheme.Light)]
    [InlineData(ThemePreference.Dark, true, false, ResolvedTheme.HighContrast)]
    [InlineData(ThemePreference.Light, true, true, ResolvedTheme.HighContrast)]
    [InlineData(ThemePreference.System, true, true, ResolvedTheme.HighContrast)]
    public void Theme_resolver_honours_preference_and_high_contrast_override(
        ThemePreference preference,
        bool systemHighContrast,
        bool systemLight,
        ResolvedTheme expected)
    {
        Assert.Equal(expected, ThemeResolver.Resolve(preference, systemHighContrast, systemLight));
    }

    [Theory]
    [InlineData("Design/Tokens.Dark.xaml", true, ResolvedTheme.Dark)]
    [InlineData("pack://application:,,,/SubFloat;component/Design/Tokens.Light.xaml", true, ResolvedTheme.Light)]
    [InlineData("Design\\Tokens.HighContrast.xaml", true, ResolvedTheme.HighContrast)]
    [InlineData("Design/Controls.xaml", false, ResolvedTheme.Dark)]
    [InlineData("", false, ResolvedTheme.Dark)]
    [InlineData(null, false, ResolvedTheme.Dark)]
    public void Theme_resolver_detects_token_and_wpf_ui_controls_dictionary_paths(
        string? source,
        bool expectedMatched,
        ResolvedTheme expectedTheme)
    {
        bool matched = ThemeResolver.TryGetThemeFromTokenDictionaryPath(source, out ResolvedTheme actual);
        Assert.Equal(expectedMatched, matched);
        Assert.Equal(expectedTheme, actual);
        Assert.Equal(expectedMatched, ThemeResolver.IsTokenDictionaryPath(source));
    }

    [Fact]
    public void Wpf_ui_controls_dictionary_path_detection_matches_canonical_uri()
    {
        Assert.True(ThemeResolver.IsWpfUiControlsDictionaryPath(ThemeResolver.WpfUiControlsPackUriString));
        Assert.True(ThemeResolver.IsWpfUiControlsDictionaryPath("pack://application:,,,/Wpf.Ui;component/Resources/Wpf.Ui.xaml"));
        Assert.False(ThemeResolver.IsWpfUiControlsDictionaryPath(ThemeResolver.GetWpfUiThemePackUriString(ResolvedTheme.Dark)));
        Assert.False(ThemeResolver.IsWpfUiControlsDictionaryPath(null));
    }

    [Theory]
    [InlineData(0x00, 0x00, 0x00, false)] // High Contrast Black / Aquatic
    [InlineData(0x20, 0x20, 0x20, false)] // Dusk-style dark custom scheme
    [InlineData(0xFF, 0xFF, 0xFF, true)] // High Contrast White
    [InlineData(0xFF, 0xFA, 0xEF, true)] // Desert
    public void High_contrast_polarity_follows_window_background_luminance(byte red, byte green, byte blue, bool expectedLight)
    {
        Assert.Equal(expectedLight, ThemeResolver.IsLightHighContrastBackground(red, green, blue));
    }

    [Fact]
    public void Color_contrast_matches_wcag_reference_values()
    {
        SrgbColor black = ColorContrast.ParseHex("#000000");
        SrgbColor white = ColorContrast.ParseHex("#FFFFFF");

        Assert.Equal(21.0, ColorContrast.ContrastRatio(white, black), precision: 2);
        Assert.Equal(1.0, ColorContrast.ContrastRatio(white, white), precision: 2);
        Assert.Equal(ColorContrast.ParseHex("#FF8800"), ColorContrast.ParseHex("#F80"));
    }

    [Fact]
    public void Motion_policy_keeps_all_durations_under_300ms_and_exit_faster_than_enter()
    {
        TimeSpan[] allDurations =
        [
            MotionPolicy.Instant,
            MotionPolicy.ReducedFade,
            MotionPolicy.Press,
            MotionPolicy.PopoverEnter,
            MotionPolicy.PopoverExit,
            MotionPolicy.PageEnter,
            MotionPolicy.PageExit,
            MotionPolicy.DialogEnter,
            MotionPolicy.DialogExit,
            MotionPolicy.CaptionEnter,
            MotionPolicy.CaptionWordEnter,
            MotionPolicy.CaptionPromote,
            MotionPolicy.CaptionCrossfade,
            MotionPolicy.CaptionExit,
            MotionPolicy.CaptionTailSettle,
            MotionPolicy.OverlayAutoHide,
            MotionPolicy.OverlayWake,
            MotionPolicy.OverlayHoverEnter,
            MotionPolicy.OverlayHoverExit,
        ];

        Assert.All(allDurations, d => Assert.True(d <= MotionPolicy.MaxAllowedDuration, $"Duration {d} exceeds 300 ms."));

        Assert.True(MotionPolicy.PopoverExit < MotionPolicy.PopoverEnter);
        Assert.True(MotionPolicy.PageExit < MotionPolicy.PageEnter);
        Assert.True(MotionPolicy.DialogExit < MotionPolicy.DialogEnter);
        Assert.True(MotionPolicy.CaptionExit < MotionPolicy.CaptionEnter);
        Assert.True(MotionPolicy.OverlayHoverExit < MotionPolicy.OverlayHoverEnter);
        Assert.True(MotionPolicy.PageEnter <= TimeSpan.FromMilliseconds(280));
        Assert.True(MotionPolicy.DialogEnter <= TimeSpan.FromMilliseconds(280));
    }

    [Fact]
    public void Motion_policy_respects_reduced_motion_service()
    {
        var source = new ToggleAnimationSource { AnimationsEnabled = false };
        using var reduced = new ReducedMotionService(source, ReducedMotionPreference.System);

        Assert.Equal(TimeSpan.Zero, MotionPolicy.Resolve(MotionPolicy.CaptionEnter, MotionKind.Transform, reduced));
        Assert.Equal(TimeSpan.FromMilliseconds(80), MotionPolicy.Resolve(MotionPolicy.CaptionEnter, MotionKind.Opacity, reduced));
        Assert.Equal(TimeSpan.Zero, MotionPolicy.Resolve(MotionPolicy.Instant, MotionKind.Opacity, reduced));

        source.SetEnabled(true);
        Assert.Equal(MotionPolicy.CaptionEnter, MotionPolicy.Resolve(MotionPolicy.CaptionEnter, MotionKind.Transform, reduced));
        Assert.Equal(MotionPolicy.CaptionEnter, MotionPolicy.Resolve(MotionPolicy.CaptionEnter, MotionKind.Opacity, reduced));
    }

    private sealed class ToggleAnimationSource : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; set; }

        public event EventHandler? Changed;

        public void SetEnabled(bool enabled)
        {
            AnimationsEnabled = enabled;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string LocateWpfUiDll()
    {
        string repoRoot = DesignTestPaths.FindRepoRoot();
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Wpf.Ui.dll"),
            Path.Combine(repoRoot, "src", "SubFloat.App", "bin", "Debug", "net10.0-windows", "Wpf.Ui.dll"),
            Path.Combine(repoRoot, "src", "SubFloat.App", "bin", "Release", "net10.0-windows", "Wpf.Ui.dll"),
        ];

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        string? nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(nugetRoot))
        {
            string pkgDir = Path.Combine(nugetRoot, "wpf-ui");
            if (Directory.Exists(pkgDir))
            {
                string? found = Directory.EnumerateFiles(pkgDir, "Wpf.Ui.dll", SearchOption.AllDirectories)
                    .FirstOrDefault(p => p.Contains("net10.0-windows", StringComparison.OrdinalIgnoreCase))
                    ?? Directory.EnumerateFiles(pkgDir, "Wpf.Ui.dll", SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null)
                {
                    return found;
                }
            }
        }

        throw new FileNotFoundException("Could not locate Wpf.Ui.dll to verify embedded theme BAML resources.");
    }

    private static bool ContainsUtf16LeAscii(byte[] haystack, string needle)
    {
        byte[] pattern = Encoding.Unicode.GetBytes(needle);
        return haystack.AsSpan().IndexOf(pattern) >= 0;
    }
}
