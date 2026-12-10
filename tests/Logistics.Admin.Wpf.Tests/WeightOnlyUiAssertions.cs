using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Tests;

internal static class WeightOnlyUiAssertions
{
    // Exercise instantiated controls, including column bindings that need not have a visible row.
    internal static void NoVolumeFields(DependencyObject root)
    {
        foreach (var element in Descendants(root))
        {
            if (element is TextBlock text) CheckText(text.Text);
            if (element is TextBox input)
                CheckBinding(input.GetBindingExpression(TextBox.TextProperty)?.ParentBinding);
            if (element is DataGrid grid)
                foreach (var column in grid.Columns)
                {
                    CheckText(column.Header?.ToString());
                    if (column is DataGridBoundColumn bound) CheckBinding(bound.Binding as Binding);
                }
        }
    }

    private static void CheckText(string? text)
    {
        Assert.False(text?.Contains("m³", StringComparison.OrdinalIgnoreCase) == true, text);
        Assert.False(text?.Contains("thể tích", StringComparison.OrdinalIgnoreCase) == true, text);
    }
    private static void CheckBinding(Binding? binding) =>
        Assert.False(binding?.Path?.Path.Contains("VolumeM3", StringComparison.OrdinalIgnoreCase) == true, binding?.Path?.Path);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
