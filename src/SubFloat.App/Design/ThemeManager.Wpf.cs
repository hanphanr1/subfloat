using System.Runtime.CompilerServices;
using System.Windows;
using Microsoft.Win32;
using SubFloat.Core.Settings;

namespace SubFloat.App.Design;

/// <summary>
/// Applies Dark, Light or High-Contrast token dictionaries to a WPF <see cref="ResourceDictionary"/>
/// in place (zero timer/polling overhead, zero duplicate dictionaries) and lazily merges the heavy
/// WPF-UI theme/control dictionaries only when the first chrome window (<c>MainWindow</c> or
/// <c>SetupWindow</c>) opens, keeping tray-only idle RAM free of WPF-UI's 53 control BAML dictionaries
/// and 6.3 MB assembly (SPEC §4.9).
/// </summary>
public static class ThemeManager
{
    public const string PackPrefix = "pack://application:,,,/SubFloat;component/";

    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const string WpfUiThemesDictionaryTypeName = "Wpf.Ui.Markup.ThemesDictionary";
    private const string WpfUiControlsDictionaryTypeName = "Wpf.Ui.Markup.ControlsDictionary";

    private static readonly ConditionalWeakTable<ResourceDictionary, AppliedThemeState> AppliedThemes = new();

    public static Uri GetPackUri(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return new Uri(PackPrefix + relativePath.TrimStart('/'), UriKind.Absolute);
    }

    public static ResolvedTheme ResolveCurrent(ThemePreference preference)
    {
        bool highContrast = SystemParameters.HighContrast;
        if (highContrast)
        {
            return ResolvedTheme.HighContrast;
        }

        // Only query the Windows AppsUseLightTheme registry value when ThemePreference.System is selected;
        // avoids loading Wpf.Ui.dll at idle startup just to probe system theme.
        bool systemLight = preference == ThemePreference.System && ReadSystemAppsUseLightTheme();
        return ThemeResolver.Resolve(preference, isSystemHighContrast: false, isSystemLight: systemLight);
    }

    /// <summary>True when Windows High Contrast is using a light scheme (light <see cref="SystemColors.WindowColor"/>).</summary>
    public static bool IsSystemHighContrastLight()
    {
        System.Windows.Media.Color window = System.Windows.SystemColors.WindowColor;
        return ThemeResolver.IsLightHighContrastBackground(window.R, window.G, window.B);
    }

    /// <summary>
    /// True when <paramref name="rootResources"/> already carries the token dictionary (and, if loaded,
    /// the WPF-UI theme dictionary) matching <paramref name="theme"/> and <paramref name="isLightHighContrast"/>.
    /// Used at startup so <c>WpfThemeApplier</c> skips redundant BAML reloads when <c>App.xaml</c> already matches.
    /// </summary>
    public static bool HasMatchingTheme(ResourceDictionary rootResources, ResolvedTheme theme, bool isLightHighContrast = false)
    {
        ArgumentNullException.ThrowIfNull(rootResources);

        bool effectiveLightHc = theme == ResolvedTheme.HighContrast && isLightHighContrast;
        string expectedWpfUiUri = ThemeResolver.GetWpfUiThemePackUriString(theme, effectiveLightHc);
        bool foundToken = false;

        for (int i = 0; i < rootResources.MergedDictionaries.Count; i++)
        {
            ResourceDictionary dict = rootResources.MergedDictionaries[i];
            if (IsWpfUiThemeDictionary(dict))
            {
                if (!string.Equals(dict.Source?.OriginalString, expectedWpfUiUri, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                continue;
            }

            if (ThemeResolver.TryGetThemeFromTokenDictionaryPath(dict.Source?.OriginalString, out ResolvedTheme loadedTheme))
            {
                if (loadedTheme != theme)
                {
                    return false;
                }

                foundToken = true;
            }
        }

        if (!foundToken)
        {
            return false;
        }

        if (theme == ResolvedTheme.HighContrast
            && AppliedThemes.TryGetValue(rootResources, out AppliedThemeState? state)
            && state.IsLightHighContrast != effectiveLightHc)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Lazily inserts the WPF-UI theme and control dictionaries into <paramref name="rootResources"/> ahead of
    /// SubFloat's token and control dictionaries (so SubFloat's brushes and implicit amber CheckBox style keep
    /// higher precedence). Idempotent and safe to call before every <c>MainWindow</c> / <c>SetupWindow</c>
    /// <c>InitializeComponent()</c>; no-ops when <paramref name="rootResources"/> is <see langword="null"/> or
    /// already contains both dictionaries.
    /// </summary>
    public static void EnsureWpfUiResourcesLoaded(ResourceDictionary? rootResources)
    {
        if (rootResources is null)
        {
            return;
        }

        int existingThemeIndex = -1;
        bool hasControls = false;

        for (int i = 0; i < rootResources.MergedDictionaries.Count; i++)
        {
            ResourceDictionary dict = rootResources.MergedDictionaries[i];
            if (IsWpfUiThemeDictionary(dict))
            {
                existingThemeIndex = i;
            }
            else if (IsWpfUiControlsDictionary(dict))
            {
                hasControls = true;
            }
        }

        if (existingThemeIndex >= 0 && hasControls)
        {
            return;
        }

        (ResolvedTheme theme, bool isLightHighContrast) = ResolveEffectiveTheme(rootResources);
        int insertIndex = 0;
        if (existingThemeIndex < 0)
        {
            Uri wpfUiThemeUri = new(ThemeResolver.GetWpfUiThemePackUriString(theme, isLightHighContrast), UriKind.Absolute);
            rootResources.MergedDictionaries.Insert(insertIndex++, new ResourceDictionary { Source = wpfUiThemeUri });
        }
        else
        {
            insertIndex = existingThemeIndex + 1;
        }

        if (!hasControls)
        {
            rootResources.MergedDictionaries.Insert(insertIndex, WpfUiResourceLoader.CreateControlsDictionary());
        }
    }

    /// <summary>Applies <paramref name="theme"/>; High Contrast follows the polarity of the active Windows scheme.</summary>
    public static void ApplyTo(ResourceDictionary rootResources, ResolvedTheme theme) =>
        ApplyTo(rootResources, theme, theme == ResolvedTheme.HighContrast && IsSystemHighContrastLight());

    /// <summary>
    /// Applies <paramref name="theme"/> with an explicit High-Contrast polarity (deterministic for tests and screenshot
    /// capture without mutating OS settings). <paramref name="isLightHighContrast"/> is ignored for Dark and Light.
    /// </summary>
    public static void ApplyTo(ResourceDictionary rootResources, ResolvedTheme theme, bool isLightHighContrast)
    {
        ArgumentNullException.ThrowIfNull(rootResources);

        bool effectiveLightHc = theme == ResolvedTheme.HighContrast && isLightHighContrast;
        Uri targetUri = GetPackUri(ThemeResolver.GetDictionaryPath(theme));
        int themesIndex = -1;
        int tokenIndex = -1;

        for (int i = 0; i < rootResources.MergedDictionaries.Count; i++)
        {
            ResourceDictionary dict = rootResources.MergedDictionaries[i];
            if (IsWpfUiThemeDictionary(dict))
            {
                themesIndex = i;
                continue;
            }

            if (ThemeResolver.IsTokenDictionaryPath(dict.Source?.OriginalString))
            {
                tokenIndex = i;
            }
        }

        if (themesIndex >= 0)
        {
            // Replace by index with the verified WPF-UI theme BAML URI (Dark/Light/HCBlack/HCWhite).
            // Avoids ThemesDictionary.Theme = HighContrast which references a non-existent highcontrast.xaml in WPF-UI 4.3.0.
            Uri wpfUiThemeUri = new(ThemeResolver.GetWpfUiThemePackUriString(theme, effectiveLightHc), UriKind.Absolute);
            rootResources.MergedDictionaries[themesIndex] = new ResourceDictionary { Source = wpfUiThemeUri };
        }

        var replacement = new ResourceDictionary { Source = targetUri };
        if (tokenIndex >= 0)
        {
            rootResources.MergedDictionaries[tokenIndex] = replacement;
        }
        else
        {
            rootResources.MergedDictionaries.Add(replacement);
        }

        AppliedThemes.AddOrUpdate(rootResources, new AppliedThemeState(theme, effectiveLightHc));
    }

    private static (ResolvedTheme Theme, bool IsLightHighContrast) ResolveEffectiveTheme(ResourceDictionary rootResources)
    {
        if (AppliedThemes.TryGetValue(rootResources, out AppliedThemeState? recorded))
        {
            return (recorded.Theme, recorded.IsLightHighContrast);
        }

        for (int i = 0; i < rootResources.MergedDictionaries.Count; i++)
        {
            if (ThemeResolver.TryGetThemeFromTokenDictionaryPath(
                    rootResources.MergedDictionaries[i].Source?.OriginalString,
                    out ResolvedTheme detected))
            {
                bool lightHc = detected == ResolvedTheme.HighContrast && IsSystemHighContrastLight();
                return (detected, lightHc);
            }
        }

        return (ResolvedTheme.Dark, false);
    }

    private static bool IsWpfUiThemeDictionary(ResourceDictionary dict) =>
        ThemeResolver.IsWpfUiThemeDictionaryPath(dict.Source?.OriginalString)
        || string.Equals(dict.GetType().FullName, WpfUiThemesDictionaryTypeName, StringComparison.Ordinal);

    private static bool IsWpfUiControlsDictionary(ResourceDictionary dict) =>
        ThemeResolver.IsWpfUiControlsDictionaryPath(dict.Source?.OriginalString)
        || string.Equals(dict.GetType().FullName, WpfUiControlsDictionaryTypeName, StringComparison.Ordinal);

    private static bool ReadSystemAppsUseLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            object? value = key?.GetValue(AppsUseLightThemeValue);
            return value is int intValue && intValue != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed record AppliedThemeState(ResolvedTheme Theme, bool IsLightHighContrast);

    /// <summary>
    /// Isolated loader so JIT-compiling <see cref="ThemeManager"/> methods used at tray-only idle never resolves
    /// <c>Wpf.Ui.dll</c> until <see cref="EnsureWpfUiResourcesLoaded"/> actually needs to instantiate controls.
    /// </summary>
    private static class WpfUiResourceLoader
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ResourceDictionary CreateControlsDictionary() => new Wpf.Ui.Markup.ControlsDictionary();
    }
}
