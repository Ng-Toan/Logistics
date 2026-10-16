using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Requests;

/// <summary>Row details can be opened/closed without clearing selection or editing data.</summary>
public static class RequestRowDetails
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(RequestRowDetails), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not DataGrid grid) return;
            if ((bool)e.NewValue) grid.PreviewMouseLeftButtonDown += RowClicked;
            else grid.PreviewMouseLeftButtonDown -= RowClicked;
        }));
    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject d, bool value) => d.SetValue(EnabledProperty, value);

    private static DependencyObject? Parent(DependencyObject d) =>
        d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
    private static void Toggle(DataGridRow row)
    {
        row.IsSelected = true;
        row.DetailsVisibility = row.DetailsVisibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
    }
    private static void RowClicked(object sender, MouseButtonEventArgs e)
    {
        // A grid without a details template must never display the model's ToString().
        if (sender is not DataGrid { RowDetailsTemplate: not null }) return;
        // Keep clicks within editors/details/buttons available to those controls.
        for (var current = e.OriginalSource as DependencyObject; current is not null; current = Parent(current))
        {
            if (current is ButtonBase or TextBoxBase or ComboBox or DatePicker or DataGridDetailsPresenter) return;
            if (current is DataGridCell { IsEditing: true }) return;
            if (current is DataGridRow row)
            {
                Toggle(row);
                return;
            }
            if (ReferenceEquals(current, sender)) return;
        }
    }
}
