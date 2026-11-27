using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace CalendarGenerator.App.Converters;

/// <summary>
/// Order list row tint: yellow = in progress, green = design ready, red = dead.
/// </summary>
public sealed class OrderStatusBackgroundConverter : IValueConverter
{
    private static readonly SolidColorBrush Yellow = Freeze(0xFF, 0xF6, 0xE8);
    private static readonly SolidColorBrush Green = Freeze(0xE3, 0xF2, 0xE6);
    private static readonly SolidColorBrush Red = Freeze(0xFB, 0xE4, 0xE0);
    private static readonly SolidColorBrush Transparent = new(Colors.Transparent);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var status = (value?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
        return status switch
        {
            "DEAD" or "CANCELLED" => Red,
            "CLIENT_REVIEW" or "COMPLETED" => Green,
            "LEAD" or "NEW" or "IN_PROGRESS" or "WAITING_FOR_CUSTOMER" => Yellow,
            _ => Yellow
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
