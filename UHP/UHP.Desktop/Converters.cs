using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace UHP.Desktop;

/// <summary>The inverse of WPF's own BooleanToVisibilityConverter (true ->
/// Collapsed, false -> Visible) - used for "show this only while the VM
/// is NOT running" (the detail page's own stopped-VM config summary),
/// where binding {Binding IsRunning} directly with the stock converter
/// would show it backwards.</summary>
public class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Recent Tasks' own Started/Completed columns - time-only
/// ("HH:mm:ss") for a timestamp from today, with today's own date
/// prepended for anything older (user-reported 2026-12-18: a time-only
/// column made yesterday's 21:15 look like it belonged under today's own
/// 17:14, since nothing on screen said which day either one was from).
/// Handles a null DateTime? (Completed, while a task is still running)
/// the same way the StringFormat binding this replaces already did -
/// empty text, not "null" or a thrown exception.</summary>
public class TaskTimestampConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTime dt) return "";
        return dt.Date == DateTime.Today ? dt.ToString("HH:mm:ss") : dt.ToString("d.M. HH:mm:ss");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
