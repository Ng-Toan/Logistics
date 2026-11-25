using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripPlanningLayoutTests
{
    [Theory][InlineData(1000,700,1.0)][InlineData(820,560,1.25)][InlineData(1280,800,1.5)]
    public void AssignmentFooterAndContentRemainReachableAcrossSizesAndRenderScales(int width,int height,double scale)
        =>TripPlanningWorkflowTests.Sta(async()=>
        {
            using var model=new TripAssignmentViewModel(new TripWorkflowFixtureApi(),true);await model.SelectTripAsync(1);model.SelectedCandidate=model.Candidates[0];
            var panel=new TripAssignmentPanel{DataContext=model};Layout(panel,width,height);
            var button=(Button)panel.FindName("ConfirmAssignmentButton");
            var rect=button.TransformToAncestor(panel).TransformBounds(new Rect(button.RenderSize));
            Assert.True(rect.Left>=0 && rect.Top>=0 && rect.Right<=width+1 && rect.Bottom<=height+1,$"Footer outside viewport: {rect}");
            Assert.True(button.IsEnabled);
            var scroll=(ScrollViewer)panel.FindName("WorkspaceScroll");Assert.True(scroll.ViewportHeight>100);Assert.True(scroll.ExtentHeight>scroll.ViewportHeight);
            var render=new RenderTargetBitmap((int)Math.Ceiling(width*scale),(int)Math.Ceiling(height*scale),96*scale,96*scale,PixelFormats.Pbgra32);
            render.Render(panel);Assert.Equal((int)Math.Ceiling(width*scale),render.PixelWidth);
        });

    [Fact]
    public void LongLegacyCodeAndSevenDigitCodeKeepSingleLineCells()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var view=new TripView(new TripWorkflowFixtureApi(),true);await view.Model.ReloadAsync();Layout(view,1280,760);
        var grid=(DataGrid)view.FindName("TripGrid");
        foreach(var row in view.Model.Trips.Take(3))
        {
            grid.ScrollIntoView(row);grid.UpdateLayout();
            var text=Assert.IsType<TextBlock>(grid.Columns[0].GetCellContent(row));
            Assert.Equal(TextWrapping.NoWrap,text.TextWrapping);Assert.Equal(row.TripCode,text.ToolTip);Assert.True(text.ActualHeight<28);
        }
    });
    private static void Layout(FrameworkElement element,double width,double height)
    {element.Measure(new(width,height));element.Arrange(new Rect(0,0,width,height));element.UpdateLayout();}
}
