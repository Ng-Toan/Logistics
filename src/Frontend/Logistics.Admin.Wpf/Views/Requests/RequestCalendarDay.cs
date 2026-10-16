using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Requests;

// Each picker owns its calendar day so opening after midnight re-evaluates all day buttons.
public sealed class RequestCalendarDay : DependencyObject
{
    public static readonly DependencyProperty TodayProperty = DependencyProperty.Register(
        nameof(Today), typeof(DateTime), typeof(RequestCalendarDay), new PropertyMetadata(DateTime.MinValue));
    public DateTime Today { get => (DateTime)GetValue(TodayProperty); set => SetValue(TodayProperty, value.Date); }
}

public sealed class RequestCalendarDayEnabledConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0] is DateTime date && values[1] is DateTime today && date.Date >= today.Date;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
