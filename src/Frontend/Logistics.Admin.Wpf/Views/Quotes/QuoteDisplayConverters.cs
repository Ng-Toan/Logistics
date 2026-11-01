using System.Globalization;
using System.Windows.Data;
namespace Logistics.Admin.Wpf.Views.Quotes;
public sealed class QuoteStatusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        "" => "Tất cả trạng thái", "Draft" => "Bản nháp", "Sent" => "Đã gửi", "Accepted" => "Đã chấp nhận",
        "Rejected" => "Đã từ chối", "RevisionRequested" => "Yêu cầu chỉnh sửa", "Superseded" => "Đã thay thế", _ => value ?? "—"
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
public sealed class QuoteTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset date) return "—";
        try { return date.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture); }
        catch (ArgumentException) { return "Ngoài phạm vi hiển thị"; }
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
