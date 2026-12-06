using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SubFloat.App.Features.ModelManager;

/// <summary>Maps <see cref="ModelRowState"/> to a frozen vector <see cref="Geometry"/> so status is never colour alone.</summary>
public sealed class ModelStateGeometryConverter : IValueConverter
{
    private static readonly Geometry CheckGeometry = Freeze("M4,12.5 L9.5,18 L20,6.5");
    private static readonly Geometry IdleGeometry = Freeze("M6,5 H18 A3,3 0 0 1 21,8 V16 A3,3 0 0 1 18,19 H6 A3,3 0 0 1 3,16 V8 A3,3 0 0 1 6,5 Z M12,8.5 V15.5 M9,12.5 L12,15.5 L15,12.5");
    private static readonly Geometry DownloadingGeometry = Freeze("M12,3 A9,9 0 1 1 4.21,16.5 M12,7.5 V15.5 M8.75,12.25 L12,15.5 L15.25,12.25");
    private static readonly Geometry PausedGeometry = Freeze("M7,5 H10 V19 H7 Z M14,5 H17 V19 H14 Z");
    private static readonly Geometry WarningGeometry = Freeze("M10.7,4.2 L2.6,18.2 C2.0,19.2 2.7,20.5 3.9,20.5 H20.1 C21.3,20.5 22.0,19.2 21.4,18.2 L13.3,4.2 C12.7,3.2 11.3,3.2 10.7,4.2 Z M12,9.2 V14.0 M12,16.5 A1,1 0 1 1 11.99,16.5 Z");
    private static readonly Geometry ErrorGeometry = Freeze("M8,3 H16 L21,8 V16 L16,21 H8 L3,16 V8 Z M9,9 L15,15 M15,9 L9,15");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            ModelRowState.Installed or ModelRowState.Verified => CheckGeometry,
            ModelRowState.Starting or ModelRowState.Downloading or ModelRowState.Verifying => DownloadingGeometry,
            ModelRowState.Paused or ModelRowState.Partial => PausedGeometry,
            ModelRowState.AwaitingLicence or ModelRowState.ConfirmDelete => WarningGeometry,
            ModelRowState.Corrupt or ModelRowState.Failed => ErrorGeometry,
            _ => IdleGeometry,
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

/// <summary>Converts non-empty strings to <see cref="Visibility.Visible"/> and empty strings to <see cref="Visibility.Collapsed"/>.</summary>
public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
