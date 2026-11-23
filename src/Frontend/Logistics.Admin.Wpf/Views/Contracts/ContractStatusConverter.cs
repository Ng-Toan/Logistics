using System.Globalization;
using System.Windows.Data;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Contracts;

public sealed class ContractStatusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ContractListViewModel.StatusOptions.FirstOrDefault(x => x.Code == value as string)?.Label ?? value ?? "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
