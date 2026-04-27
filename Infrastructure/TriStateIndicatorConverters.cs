using Avalonia.Data.Converters;
using Avalonia.Media;
using System;
using System.Globalization;

namespace RaspberryPhoto.Infrastructure;

// 0 = GPS, 1 = GSM GNSS, 2 = CELL
public sealed class SourceToSlideXConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // ширина пилюли 300, внутренний бегунок ~1/3 => шаг ~100
        return value switch
        {
            bool b when b => 0.0, // если вдруг подадут bool
            _ => 0.0
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Кидаем сюда CurrentSource (enum LocationSource) и получаем X-сдвиг: 0 / 100 / 200.
/// </summary>
public sealed class LocationSourceToSlideXConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // ожидаем enum RaspberryPhoto.ViewModels.LocationSource
        var name = value?.ToString();

        return name switch
        {
            "PrimaryGps" => 0.0,
            "Sim868Gnss" => 100.0,
            "Sim868Cell" => 200.0,
            _ => 0.0
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToTextColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value is bool b && b) ? Brushes.Black : Brushes.White;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
