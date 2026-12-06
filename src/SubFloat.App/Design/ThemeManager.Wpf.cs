using System.Windows;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace SubFloat.App.Design;

/// <summary>
/// Applies Dark, Light or High-Contrast token dictionaries to a WPF <see cref="ResourceDictionary"/>
/// in place (zero timer/polling overhead, zero duplicate dictionaries).
/// </summary>
public static class ThemeManager
{
    public const string PackPrefix = "pack://application:,,,/SubFloat;component/";

    public static Uri GetPackUri(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return new Uri(PackPrefix + relativePath.TrimStart('/'), UriKind.Absolute);
    }

    public static ResolvedTheme ResolveCurrent(ThemePreference preference)
    {
        bool highContrast = SystemParameters.HighContrast;
        bool systemLight = !highContrast && ApplicationThemeManager.GetSystemTheme() is SystemTheme.Light or SystemTheme.Glow or SystemTheme.CapturedMotion or SystemTheme.Sunrise or SystemTheme.Flow;
        return ThemeResolver.Resolve(preference, highContrast, systemLight);
    }

    public static void ApplyTo(ResourceDictionary rootResources, ResolvedTheme theme)
    {
        ArgumentNullException.ThrowIfNull(rootResources);

        Uri wpfUiThemeUri = new(ThemeResolver.GetWpfUiThemePackUriString(theme), UriKind.Absolute);
        Uri targetUri = GetPackUri(ThemeResolver.GetDictionaryPath(theme));
        int themesIndex = -1;
        int tokenIndex = -1;

        for (int i = 0; i < rootResources.MergedDictionaries.Count; i++)
        {
            ResourceDictionary dict = rootResources.MergedDictionaries[i];
            if (dict is ThemesDictionary || ThemeResolver.IsWpfUiThemeDictionaryPath(dict.Source?.OriginalString))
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
            // Replace by index with the verified WPF-UI theme BAML URI (Dark/Light/HCBlack).
            // Avoids ThemesDictionary.Theme = HighContrast which references a non-existent highcontrast.xaml in WPF-UI 4.3.0.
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
    }
}
