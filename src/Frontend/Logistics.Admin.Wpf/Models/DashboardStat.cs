using Wpf.Ui.Controls;

namespace Logistics.Admin.Wpf.Models;

public class DashboardStat
{
    public string Title { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public string SubValue { get; set; } = string.Empty;

    public string Icon { get; set; } = string.Empty;

    public SymbolRegular Symbol { get; set; } = SymbolRegular.DataBarVertical24;

    public string AccentHex { get; set; } = "#2563EB";

    public string BadgeBackgroundHex { get; set; } = "#EFF6FF";
}