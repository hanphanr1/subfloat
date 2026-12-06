using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SubFloat.App.Features.Shell;

/// <summary>Maps an <c>INavPage.Icon</c> token to a frozen vector <see cref="Geometry"/> (zero emoji).</summary>
public sealed class NavIconConverter : IValueConverter
{
    private static readonly Geometry OverviewGeometry = Freeze("M4,4 H11 V11 H4 Z M13,4 H20 V11 H13 Z M4,13 H11 V20 H4 Z M13,13 H20 V20 H13 Z");
    private static readonly Geometry CaptionsGeometry = Freeze("M3,5 H21 V19 H3 Z M6.5,11 H13.5 M6.5,14.5 H17.5");
    private static readonly Geometry AudioGeometry = Freeze("M4,10 H8 L13,5 V19 L8,14 H4 Z M16.5,8.5 C18,10 18,14 16.5,15.5 M19,6 C21.5,9 21.5,15 19,18");
    private static readonly Geometry TranslationGeometry = Freeze("M4,6 H14 M9,4 V6 M6,6 C6.5,10 9,13 13,15 M12,6 C11,10 8.5,13 5,15 M14,19 L17.5,10 L21,19 M15.3,16 H19.7");
    private static readonly Geometry ModelsGeometry = Freeze("M12,3 L20,7.5 V16.5 L12,21 L4,16.5 V7.5 Z M4,7.5 L12,12 L20,7.5 M12,12 V21");
    private static readonly Geometry HotkeysGeometry = Freeze("M3,7 H21 V17 H3 Z M6,10 H8 M10,10 H12 M14,10 H16 M18,10 H19 M7,14 H17");
    private static readonly Geometry HistoryGeometry = Freeze("M12,5 A7,7 0 1 1 6,8.5 M6,4 V8.5 H10.5 M12,8 V12 L15,14");
    private static readonly Geometry AboutGeometry = Freeze("M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 Z M12,11 V16 M12,8 V8.5");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string key = (value as string)?.Trim().ToLowerInvariant() ?? string.Empty;
        return key switch
        {
            "overview" => OverviewGeometry,
            "captions" => CaptionsGeometry,
            "audio" => AudioGeometry,
            "translation" => TranslationGeometry,
            "models" => ModelsGeometry,
            "hotkeys" => HotkeysGeometry,
            "history" => HistoryGeometry,
            "about" or "info" => AboutGeometry,
            _ => CaptionsGeometry,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static Geometry Freeze(string pathData)
    {
        Geometry geometry = Geometry.Parse(pathData);
        geometry.Freeze();
        return geometry;
    }
}

/// <summary>Converts a boolean to <see cref="Visibility.Visible"/> or <see cref="Visibility.Collapsed"/> (invertible).</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
