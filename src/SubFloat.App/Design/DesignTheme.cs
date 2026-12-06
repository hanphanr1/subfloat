using SubFloat.Core.Settings;

namespace SubFloat.App.Design;

/// <summary>Concrete palette applied to the WPF resource tree.</summary>
public enum ResolvedTheme
{
    Dark,
    Light,
    HighContrast,
}

/// <summary>
/// Resolves the concrete theme from the persisted preference and Windows system state.
/// Windows high-contrast mode always overrides Dark, Light and System (SPEC §5.1).
/// </summary>
public static class ThemeResolver
{
    public const string DarkDictionaryPath = "Design/Tokens.Dark.xaml";
    public const string LightDictionaryPath = "Design/Tokens.Light.xaml";
    public const string HighContrastDictionaryPath = "Design/Tokens.HighContrast.xaml";

    public const string WpfUiThemePackPrefix = "pack://application:,,,/Wpf.Ui;component/Resources/Theme/";
    public const string WpfUiControlsPackUriString = "pack://application:,,,/Wpf.Ui;component/Resources/Wpf.Ui.xaml";

    public static ResolvedTheme Resolve(ThemePreference preference, bool isSystemHighContrast, bool isSystemLight)
    {
        if (isSystemHighContrast)
        {
            return ResolvedTheme.HighContrast;
        }

        return preference switch
        {
            ThemePreference.Light => ResolvedTheme.Light,
            ThemePreference.System => isSystemLight ? ResolvedTheme.Light : ResolvedTheme.Dark,
            _ => ResolvedTheme.Dark,
        };
    }

    public static string GetDictionaryPath(ResolvedTheme theme) => theme switch
    {
        ResolvedTheme.Light => LightDictionaryPath,
        ResolvedTheme.HighContrast => HighContrastDictionaryPath,
        _ => DarkDictionaryPath,
    };

    /// <summary>
    /// Returns the actual theme resource filename shipped in WPF-UI 4.x (<c>Dark</c>, <c>Light</c>, <c>HCBlack</c> or
    /// <c>HCWhite</c>). WPF-UI 4.3.0 ships <c>hc1/hc2/hcblack/hcwhite.baml</c> rather than <c>highcontrast.baml</c>, so
    /// setting <c>ThemesDictionary.Theme = ApplicationTheme.HighContrast</c> throws <see cref="System.IO.IOException"/>.
    /// High Contrast picks the WPF-UI polarity that matches the active scheme (light window colour = <c>HCWhite</c>) so
    /// WPF-UI controls never render dark on a light High-Contrast window (or the reverse). SubFloat's
    /// <c>Design/Tokens.HighContrast.xaml</c> overrides all chrome brushes with dynamic <c>SystemColors</c>.
    /// </summary>
    public static string GetWpfUiThemeResourceName(ResolvedTheme theme, bool isLightHighContrast = false) => theme switch
    {
        ResolvedTheme.Light => "Light",
        ResolvedTheme.HighContrast => isLightHighContrast ? "HCWhite" : "HCBlack",
        _ => "Dark",
    };

    public static string GetWpfUiThemePackUriString(ResolvedTheme theme, bool isLightHighContrast = false) =>
        $"{WpfUiThemePackPrefix}{GetWpfUiThemeResourceName(theme, isLightHighContrast)}.xaml";

    /// <summary>
    /// True when a High-Contrast scheme's window background is light (e.g. "Desert" / High Contrast White), using
    /// WCAG relative luminance so custom schemes are classified by what the user actually sees.
    /// </summary>
    public static bool IsLightHighContrastBackground(byte red, byte green, byte blue) =>
        ColorContrast.RelativeLuminance(new SrgbColor(byte.MaxValue, red, green, blue)) > 0.5;

    public static bool IsWpfUiThemeDictionaryPath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string normalized = source.Replace('\\', '/');
        return normalized.Contains("Wpf.Ui;component/Resources/Theme/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWpfUiControlsDictionaryPath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string normalized = source.Replace('\\', '/');
        return normalized.Contains("Wpf.Ui;component/Resources/Wpf.Ui.xaml", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTokenDictionaryPath(string? source) =>
        TryGetThemeFromTokenDictionaryPath(source, out _);

    public static bool TryGetThemeFromTokenDictionaryPath(string? source, out ResolvedTheme theme)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            theme = ResolvedTheme.Dark;
            return false;
        }

        string normalized = source.Replace('\\', '/');
        if (normalized.EndsWith(DarkDictionaryPath, StringComparison.OrdinalIgnoreCase))
        {
            theme = ResolvedTheme.Dark;
            return true;
        }

        if (normalized.EndsWith(LightDictionaryPath, StringComparison.OrdinalIgnoreCase))
        {
            theme = ResolvedTheme.Light;
            return true;
        }

        if (normalized.EndsWith(HighContrastDictionaryPath, StringComparison.OrdinalIgnoreCase))
        {
            theme = ResolvedTheme.HighContrast;
            return true;
        }

        theme = ResolvedTheme.Dark;
        return false;
    }
}
