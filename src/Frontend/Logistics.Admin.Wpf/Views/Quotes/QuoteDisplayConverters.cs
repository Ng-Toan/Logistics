using System.Globalization;
using System.Windows.Data;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Staff;
namespace Logistics.Admin.Wpf.Views.Quotes;
public sealed class QuoteReviewStatusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        WorkspaceAccess.ReviewLabel(value as InternalReviewInfo);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class QuoteStatusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Label(value as string);

    public static string Label(string? value) => value switch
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
