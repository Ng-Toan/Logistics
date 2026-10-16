using System.Globalization;

namespace Logistics.Admin.Wpf.ViewModels;

public static class RequestNumberDisplay
{
    // Do not round unexpected higher-precision values when opening an editor.
    public static string Format(decimal value) => value.ToString(
        decimal.Round(value, 3) == value ? "0.###" : "G29", CultureInfo.InvariantCulture);
}
