using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Leaflet.App.Files;

/// <summary>True hides the element (the name while it is being edited in place).</summary>
public sealed class CollapsedWhenTrue : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
