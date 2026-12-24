using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Logistics.Admin.Wpf.Controls;

public static class NestedScrollBehavior
{
    public static readonly DependencyProperty ForwardWheelProperty = DependencyProperty.RegisterAttached(
        "ForwardWheel", typeof(bool), typeof(NestedScrollBehavior), new PropertyMetadata(false, OnForwardWheelChanged));

    public static bool GetForwardWheel(DependencyObject element) => (bool)element.GetValue(ForwardWheelProperty);

    public static void SetForwardWheel(DependencyObject element, bool value) => element.SetValue(ForwardWheelProperty, value);

    private static void OnForwardWheelChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not UIElement host)
            return;

        if ((bool)e.NewValue)
            host.PreviewMouseWheel += ForwardWheelAtEdge;
        else
            host.PreviewMouseWheel -= ForwardWheelAtEdge;
    }

    private static void ForwardWheelAtEdge(object sender, MouseWheelEventArgs e)
    {
        if (sender is not UIElement host || e.Delta == 0)
            return;

        // Let any viewer under the pointer scroll normally while it can move in this direction.
        for (var current = e.OriginalSource as DependencyObject; current is not null; current = Parent(current))
        {
            if (current is ScrollViewer viewer && CanScroll(viewer, e.Delta))
                return;
            if (current == host)
                break;
        }

        for (var current = Parent(host); current is not null; current = Parent(current))
        {
            if (current is not ScrollViewer viewer || !CanScroll(viewer, e.Delta))
                continue;

            e.Handled = true;
            viewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent
            });
            return;
        }
    }

    private static bool CanScroll(ScrollViewer viewer, int delta) =>
        viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
        (delta > 0 ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight);

    private static DependencyObject? Parent(DependencyObject element) =>
        element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
}
