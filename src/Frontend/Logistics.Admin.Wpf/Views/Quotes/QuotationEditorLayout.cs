using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Quotes;

/// <summary>Measures the compact form and keeps its actions visible when screen height is reached.</summary>
public sealed class QuotationEditorLayout : Panel
{
    public double NaturalHeight => ((ScrollViewer)InternalChildren[0]).ExtentHeight + InternalChildren[1].DesiredSize.Height;

    protected override Size MeasureOverride(Size constraint)
    {
        var form = InternalChildren[0];
        var actions = InternalChildren[1];
        actions.Measure(new Size(constraint.Width, double.PositiveInfinity));
        form.Measure(new Size(constraint.Width, Math.Max(0, constraint.Height - actions.DesiredSize.Height)));
        return new Size(Math.Max(form.DesiredSize.Width, actions.DesiredSize.Width),
            form.DesiredSize.Height + actions.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var form = InternalChildren[0];
        var actions = InternalChildren[1];
        var formHeight = Math.Max(0, finalSize.Height - actions.DesiredSize.Height);
        form.Arrange(new Rect(0, 0, finalSize.Width, formHeight));
        actions.Arrange(new Rect(0, formHeight, finalSize.Width, actions.DesiredSize.Height));
        return finalSize;
    }
}
