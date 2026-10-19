using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Requests;

public sealed class RequestEditorBoolVisibilityConverter : IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>value is true?Visibility.Visible:Visibility.Collapsed;
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}
public sealed class RequestEditorNullVisibilityConverter : IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>value is null?Visibility.Collapsed:Visibility.Visible;
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}
public sealed class RequestEditorStringVisibilityConverter : IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>string.IsNullOrWhiteSpace(value as string)?Visibility.Collapsed:Visibility.Visible;
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}

// General tab alone changes between two balanced columns and a vertical stack.
public sealed class RequestEditorColumnsPanel : Panel
{
    private const double Gap=20;
    protected override Size MeasureOverride(Size available)
    {
        var width=Math.Min(1120,double.IsInfinity(available.Width)?1120:available.Width);var wide=width>=1040;
        foreach(UIElement child in InternalChildren)child.Measure(new Size(wide?(width-Gap)/2:width,double.PositiveInfinity));
        var height=wide?InternalChildren.Cast<UIElement>().Select(c=>c.DesiredSize.Height).DefaultIfEmpty().Max()
            :InternalChildren.Cast<UIElement>().Sum(c=>c.DesiredSize.Height)+Math.Max(0,InternalChildren.Count-1)*Gap;
        return new Size(width,height);
    }
    protected override Size ArrangeOverride(Size final)
    {
        var wide=final.Width>=1040;double y=0;
        for(var i=0;i<InternalChildren.Count;i++)
        {
            var child=InternalChildren[i];
            if(wide)child.Arrange(new Rect(i*(final.Width+Gap)/2,0,(final.Width-Gap)/2,final.Height));
            else {child.Arrange(new Rect(0,y,final.Width,child.DesiredSize.Height));y+=child.DesiredSize.Height+Gap;}
        }
        return final;
    }
}
