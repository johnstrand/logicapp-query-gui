using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace LogicAppQueryGui.Converters;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : DependencyProperty.UnsetValue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : DependencyProperty.UnsetValue;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is string s ? !string.IsNullOrWhiteSpace(s) : value is not null;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SucceededBrush = Freeze(Colors.Green);
    private static readonly SolidColorBrush FailedBrush = Freeze(Colors.Firebrick);
    private static readonly SolidColorBrush RunningBrush = Freeze(Colors.RoyalBlue);
    private static readonly SolidColorBrush WaitingBrush = Freeze(Colors.SteelBlue);
    private static readonly SolidColorBrush WarningBrush = Freeze(Colors.DarkOrange);
    private static readonly SolidColorBrush MutedBrush = Freeze(Colors.Gray);

    private static SolidColorBrush Freeze(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return (value as string)?.ToLowerInvariant() switch
        {
            "succeeded" => SucceededBrush,
            "failed" => FailedBrush,
            "running" => RunningBrush,
            "waiting" => WaitingBrush,
            "timedout" or "aborted" => WarningBrush,
            _ => MutedBrush
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class StatusToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return (value as string)?.ToLowerInvariant() switch
        {
            "succeeded" => "✓",
            "failed" => "✕",
            "running" => "●",
            "waiting" => "◷",
            "timedout" => "!",
            "cancelled" or "skipped" or "aborted" => "−",
            _ => "•"
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
