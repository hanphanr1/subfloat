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
    /// Returns the actual theme resource filename shipped in WPF-UI 4.x (<c>Dark</c>, <c>Light</c>, or <c>HCBlack</c>).
    /// WPF-UI 4.3.0 ships <c>hc1/hc2/hcblack/hcwhite.baml</c> rather than <c>highcontrast.baml</c>, so setting
    /// <c>ThemesDictionary.Theme = ApplicationTheme.HighContrast</c> throws <see cref="System.IO.IOException"/>.
    /// SubFloat's <c>Design/Tokens.HighContrast.xaml</c> overrides all chrome brushes with dynamic <c>SystemColors</c>.
    /// </summary>
    public static string GetWpfUiThemeResourceName(ResolvedTheme theme) => theme switch
    {
        ResolvedTheme.Light => "Light",
        ResolvedTheme.HighContrast => "HCBlack",
        _ => "Dark",
    };

    public static string GetWpfUiThemePackUriString(ResolvedTheme theme) =>
        $"{WpfUiThemePackPrefix}{GetWpfUiThemeResourceName(theme)}.xaml";

    public static bool IsWpfUiThemeDictionaryPath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string normalized = source.Replace('\\', '/');
        return normalized.Contains("Wpf.Ui;component/Resources/Theme/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTokenDictionaryPath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string normalized = source.Replace('\\', '/');
        return normalized.EndsWith(DarkDictionaryPath, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(LightDictionaryPath, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(HighContrastDictionaryPath, StringComparison.OrdinalIgnoreCase);
    }
}
