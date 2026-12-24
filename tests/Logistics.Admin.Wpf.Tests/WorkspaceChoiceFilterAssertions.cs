using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Tests;

internal static class WorkspaceChoiceFilterAssertions
{
    public static async Task OpensFromFullSurface(ComboBox box)
    {
        box.ApplyTemplate();
        box.UpdateLayout();
        var toggle = Assert.IsType<ToggleButton>(box.Template.FindName("DropDownToggle", box));
        var popup = Assert.IsType<Popup>(box.Template.FindName("PART_Popup", box));
        Assert.True(box.ActualWidth > 30);
        Assert.InRange(Math.Abs(box.ActualWidth - toggle.ActualWidth), 0, 1);
        Assert.InRange(Math.Abs(box.ActualHeight - toggle.ActualHeight), 0, 1);

        foreach (var x in new[] { 8, box.ActualWidth / 2, box.ActualWidth - 8 })
        {
            var hit = box.InputHitTest(new Point(x, box.ActualHeight / 2)) as DependencyObject;
            while (hit is Visual && hit != toggle)
                hit = VisualTreeHelper.GetParent(hit);
            Assert.Same(toggle, hit);
        }

        var peer = new ToggleButtonAutomationPeer(toggle);
        var provider = Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
        provider.Toggle();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(box.IsDropDownOpen);
        Assert.True(popup.IsOpen);
        Assert.True(popup.Child.RenderSize.Height > 20);
        popup.SetCurrentValue(Popup.IsOpenProperty, false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(box.IsDropDownOpen);
    }
}
