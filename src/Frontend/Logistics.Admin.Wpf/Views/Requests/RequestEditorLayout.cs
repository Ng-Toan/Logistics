using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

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

// Layout only: switch between two columns and a vertical stack without changing input state.
public sealed class RequestEditorColumnsPanel : Panel
{
    private const double Gap=20;
    public static readonly DependencyProperty FirstColumnRatioProperty = DependencyProperty.Register(
        nameof(FirstColumnRatio), typeof(double), typeof(RequestEditorColumnsPanel),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => value is double ratio && ratio > 0 && ratio < 1);
    public double FirstColumnRatio { get => (double)GetValue(FirstColumnRatioProperty); set => SetValue(FirstColumnRatioProperty, value); }
    public static readonly DependencyProperty TwoColumnMinWidthProperty = DependencyProperty.Register(
        nameof(TwoColumnMinWidth), typeof(double), typeof(RequestEditorColumnsPanel),
        new FrameworkPropertyMetadata(1040d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double TwoColumnMinWidth { get => (double)GetValue(TwoColumnMinWidthProperty); set => SetValue(TwoColumnMinWidthProperty, value); }
    public static readonly DependencyProperty ShowColumnSeparatorProperty = DependencyProperty.Register(
        nameof(ShowColumnSeparator), typeof(bool), typeof(RequestEditorColumnsPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool ShowColumnSeparator { get => (bool)GetValue(ShowColumnSeparatorProperty); set => SetValue(ShowColumnSeparatorProperty, value); }
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (!ShowColumnSeparator || ActualWidth < TwoColumnMinWidth) return;
        var x = (ActualWidth - Gap) * FirstColumnRatio + Gap / 2;
        drawingContext.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(220, 229, 240)), 1), new Point(x, 0), new Point(x, ActualHeight));
    }
    protected override Size MeasureOverride(Size available)
    {
        var width=double.IsInfinity(available.Width)?1600:available.Width;var wide=width>=TwoColumnMinWidth;
        for(var i=0;i<InternalChildren.Count;i++)
            InternalChildren[i].Measure(new Size(wide?(width-Gap)*(i==0?FirstColumnRatio:1-FirstColumnRatio):width,double.PositiveInfinity));
        var height=wide?InternalChildren.Cast<UIElement>().Select(c=>c.DesiredSize.Height).DefaultIfEmpty().Max()
            :InternalChildren.Cast<UIElement>().Sum(c=>c.DesiredSize.Height)+Math.Max(0,InternalChildren.Count-1)*Gap;
        return new Size(width,height);
    }
    protected override Size ArrangeOverride(Size final)
    {
        var wide=final.Width>=TwoColumnMinWidth;double y=0;
        for(var i=0;i<InternalChildren.Count;i++)
        {
            var child=InternalChildren[i];
            if(wide)
            {
                var firstWidth=(final.Width-Gap)*FirstColumnRatio;
                child.Arrange(new Rect(i==0?0:firstWidth+Gap,0,i==0?firstWidth:final.Width-Gap-firstWidth,final.Height));
            }
            else {child.Arrange(new Rect(0,y,final.Width,child.DesiredSize.Height));y+=child.DesiredSize.Height+Gap;}
        }
        return final;
    }
}
