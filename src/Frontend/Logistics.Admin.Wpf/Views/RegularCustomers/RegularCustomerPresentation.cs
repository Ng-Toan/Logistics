using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

public sealed class RegularCustomerDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        parameter switch
        {
            "Agreement" => value switch
            {
                "DRAFT" => "Nháp",
                "ACTIVE" => "Đang hiệu lực",
                "SUSPENDED" => "Tạm ngưng",
                "EXPIRED" => "Hết hạn",
                "TERMINATED" => "Đã chấm dứt",
                _ => "Chưa xác định"
            },
            "Handling" => HandlingProviderLabels.Describe(value as string),
            "Active" => value is true ? "Đang hoạt động" : "Ngừng dùng",
            _ => DependencyProperty.UnsetValue
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal static class RegularCustomerDialogStyle
{
    internal sealed record StopChoice(string Code, string Label);

    public static IReadOnlyList<StopChoice> StopTypes { get; } =
        [new("PICKUP", "Điểm lấy hàng"), new("DELIVERY", "Điểm giao hàng")];

    public static string StopLabel(string code) =>
        StopTypes.FirstOrDefault(choice => choice.Code == code)?.Label ?? "Chưa xác định";

    public static void Apply(Window window, params ComboBox[] selectors)
    {
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Logistics.Admin.Wpf;component/Resources/FluentWorkspace.xaml", UriKind.Relative)
        });
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Logistics.Admin.Wpf;component/Views/Requests/RequestStyles.xaml", UriKind.Relative)
        });
        window.FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        window.FontSize = 14;
        window.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 247, 251));
        foreach (var selector in selectors)
            selector.SetResourceReference(FrameworkElement.StyleProperty, "WorkspaceChoiceFilter");
    }

    public static void Button(Button button, string icon, bool primary = false)
    {
        button.Tag = Enum.Parse<global::Wpf.Ui.Controls.SymbolRegular>(icon);
        button.SetResourceReference(FrameworkElement.StyleProperty, primary ? "WorkspacePrimaryButton" : "WorkspaceToolbarButton");
    }
}
