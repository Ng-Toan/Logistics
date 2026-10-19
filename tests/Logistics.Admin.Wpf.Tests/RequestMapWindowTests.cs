using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Tests;

[CollectionDefinition("Request Map WPF window", DisableParallelization = true)]
public sealed class RequestMapWindowCollection;

[Collection("Request Map WPF window")]
public sealed class RequestMapWindowTests
{
    [Theory][InlineData(1000,620)][InlineData(1320,820)][InlineData(1800,1000)]
    public void ActualWindowBindsWholeRequestWithoutSelectedInput_AndApplyRequiresEveryPoint(double width,double height)
    {
        Exception? error = null;
        var stage = "starting STA";
        var thread = new Thread(() =>
        {
            try
            {
                var a = new RequestMapStop(Guid.NewGuid(),null,"PICKUP",1,"Địa chỉ lấy","10","106",true);
                var b = a with { ClientKey = Guid.NewGuid(), StopType = "DELIVERY", SequenceNumber = 2 };
                using var model = new RequestMapViewModel(new([a,b],[],"context"),new Geo(),
                    (_,_) => Task.FromResult(new LocationSelectionOutcome(LocationSelectionStatus.Applied)));
                stage = "constructing window";
                var window = new RequestMapWindow(model,new MapTileOptions("https://example.invalid/{z}/{x}/{y}.png",
                    "Logistics test", "Fixture", "https://example.invalid",19));
                try
                {
                    // Exercise compiled WPF markup and binding without showing a window or starting WebView2/network.
                    var root = (FrameworkElement)window.Content;
                    stage = "measuring markup";
                    root.Measure(new Size(width,height)); root.Arrange(new Rect(0,0,width,height)); root.UpdateLayout();
                    stage = "binding controls";
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.DataBind,new Action(() => { }));
                    var apply = Visuals<Button>(root).Single(b => Equals(b.Content,"Xác nhận và áp dụng"));
                    var stops = Visuals<ListBox>(root).Single(l => ReferenceEquals(l.ItemsSource,model.Points));
                    Assert.Equal(2,stops.Items.Count); Assert.Same(model.Points[0],stops.SelectedItem);
                    Assert.Same(model.ApplyCommand,apply.Command); Assert.False(apply.IsEnabled);
                    var bounds=apply.TransformToAncestor(root).TransformBounds(new Rect(apply.RenderSize));
                    Assert.True(bounds.Right<=root.ActualWidth && bounds.Bottom<=root.ActualHeight);
                    Assert.True(((FrameworkElement)window.FindName("BrowserContainer")).ActualWidth>=300);
                    model.Start(); Assert.True(model.CanApply);
                    model.Points[1].Address += " sửa";
                    Assert.False(apply.Command.CanExecute(null)); Assert.False(model.CanApply);
                    Assert.Equal(a.Address, model.Points[0].Input.Address);
                }
                finally { stage = "closing window"; window.Close(); }
            }
            catch (Exception e) { error = e; }
        });
        thread.IsBackground = true; thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)),"WPF binding test did not complete: " + stage);
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if(child is T match) yield return match;
            foreach(var descendant in Visuals<T>(child)) yield return descendant;
        }
    }
    private sealed class Geo : IGeoApiClient
    {
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request,CancellationToken token) => throw new Exception("Confirmed baseline must not search");
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point,CancellationToken token) => Task.FromResult(new ServiceAreaResponse(point,true,null,"v"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request,CancellationToken token) => throw new Exception("Request Map must not route");
    }
}
