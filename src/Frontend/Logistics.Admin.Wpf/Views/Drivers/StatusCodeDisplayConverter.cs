using System.Globalization;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Drivers;

public sealed class StatusCodeDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string code)
            return value ?? string.Empty;

        var status = code.Trim().ToUpperInvariant();
        return parameter?.ToString() switch
        {
            "Employment" => status switch
            {
                "ACTIVE" => "Đang làm",
                "ON_LEAVE" => "Tạm nghỉ",
                "TERMINATED" => "Đã nghỉ việc",
                _ => code.Replace('_', ' ')
            },
            "Readiness" => status switch
            {
                "READY" => "Sẵn sàng",
                "NOT_READY" or "NOTREADY" => "Chưa sẵn sàng",
                _ => code.Replace('_', ' ')
            },
            "Account" => status switch
            {
                "ACTIVE" => "Đang hoạt động",
                "LOCKED" => "Đã khóa",
                _ => code.Replace('_', ' ')
            },
            _ => code.Replace('_', ' ')
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
