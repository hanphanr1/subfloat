using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SubFloat.App.Design;

namespace SubFloat.App.Features.Overview;

/// <summary>Maps <see cref="TrayIconKind"/> to the matching frozen vector geometry from <c>Design/Icons.xaml</c>.</summary>
public sealed class StatusIconGeometryConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string key = value is TrayIconKind kind
            ? kind switch
            {
                TrayIconKind.Listening => "Geometry.State.Listening",
                TrayIconKind.Paused => "Geometry.State.Paused",
                TrayIconKind.Loading => "Geometry.State.Loading",
                TrayIconKind.Warning => "Geometry.State.Warning",
                TrayIconKind.Error => "Geometry.State.Error",
                _ => "Geometry.State.Idle",
            }
            : "Geometry.State.Idle";

        return Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
