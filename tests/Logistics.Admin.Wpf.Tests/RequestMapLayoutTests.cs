using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Request Map WPF window")]
public sealed partial class RequestMapLayoutTests
{
    private static readonly MapTileOptions Options=new("https://example.invalid/{z}/{x}/{y}.png","Logistics-Layout-Fixture","Fixture","https://example.invalid",19);
    private sealed class Geo : IGeoApiClient, IReverseGeoApiClient
    {
        public Task<GeocodeResponse> ReverseAsync(CoordinateDto point,CancellationToken token)=>Task.FromResult(new GeocodeResponse([new("Gợi ý tại ghim: cổng 8, đường Tổng Hợp, khu tiếp nhận hàng hóa Thành phố Hồ Chí Minh",point,null,null)]));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request,CancellationToken token)=>Task.FromResult(new GeocodeResponse(Enumerable.Range(1,7).Select(i=>new GeocodingCandidateDto($"Gợi ý địa chỉ tổng hợp {i}, đường Giả Lập, khu tiếp nhận hàng hóa, Thành phố Hồ Chí Minh",new CoordinateDto{Latitude=10,Longitude=106},null,null)).ToArray()));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point,CancellationToken token)=>point.Latitude==12
            ? Task.FromException<ServiceAreaResponse>(new Exception("Fixture connection failure"))
            : Task.FromResult(new ServiceAreaResponse(point,point.Latitude==13?null:point.Latitude==10,null,"fixture"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request,CancellationToken token)=>throw new InvalidOperationException("Must not route");
    }
    private static RequestMapViewModel Model()=>new(new(Enumerable.Range(0,4).Select(i=>new RequestMapStop(Guid.NewGuid(),null,i<2?"PICKUP":"DELIVERY",i+1,$"Địa chỉ tổng hợp MẪU {i+1}, đường Giả Lập, khu vực tiếp nhận và phân phối hàng hóa, Thành phố Hồ Chí Minh — địa chỉ dài để kiểm tra xuống dòng.",(10+i).ToString(),"106",i==0)).ToArray(),[],"fixture"),new Geo(),(_,_)=>throw new InvalidOperationException("Captures must not apply"));
    private static void Sta(Action action)
    {
        Exception? failure=null;var thread=new Thread(()=>{try{action();}catch(Exception e){failure=e;}});thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
        if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static void Pump()=>Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
    private static void Layout(FrameworkElement root,int width,int height){root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();Pump();root.UpdateLayout();}
    private static Rect Bounds(FrameworkElement e,FrameworkElement root)=>e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
    private static string? DirectoryPath=>Environment.GetEnvironmentVariable("LOGISTICS_MAP_LAYOUT_RENDER_DIR");
    private static void Snapshot(FrameworkElement root,string name)
    {
        if(string.IsNullOrWhiteSpace(DirectoryPath))return;System.IO.Directory.CreateDirectory(DirectoryPath);
        var bitmap=new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),(int)Math.Ceiling(root.ActualHeight),96,96,PixelFormats.Pbgra32);bitmap.Render(root);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using var file=System.IO.File.Create(System.IO.Path.Combine(DirectoryPath,name+".png"));png.Save(file);
    }
    private static object CheckBounds(RequestMapWindow window)
    {
        var root=(FrameworkElement)window.Content;var browser=(FrameworkElement)window.FindName("BrowserContainer");var list=(FrameworkElement)window.FindName("MapPointList");var detail=(FrameworkElement)window.FindName("PointDetailScroll");
        var b=Bounds(browser,root);var l=Bounds(list,root);var d=Bounds(detail,root);Assert.InRange(Math.Abs(b.Top-l.Top),0,1);Assert.InRange(Math.Abs(b.Top-d.Top),0,1);
        Assert.InRange(l.Width,220,280);Assert.InRange(d.Width,300,360);Assert.True(b.Width>=300);Assert.True(b.Height>250);
        foreach(var name in new[]{"CancelMapButton","ApplyMapButton"})
        {var r=Bounds((FrameworkElement)window.FindName(name),root);Assert.InRange(r.Right,0,root.ActualWidth-17);Assert.InRange(r.Bottom,0,root.ActualHeight-12);}
        var toolbar=(FrameworkElement)window.FindName("MapToolbar");Assert.InRange(toolbar.ActualHeight,30,40);
        return new{Width=root.ActualWidth,Height=root.ActualHeight,ListWidth=l.Width,DetailWidth=d.Width,Map=new{b.X,b.Y,b.Width,b.Height},ToolbarHeight=toolbar.ActualHeight};
    }
    [Theory][InlineData(1000,700)][InlineData(1320,800)][InlineData(1920,1080)]
    public void MapLayout_ColumnsMapTopAndFooterRemainAligned(int width,int height)=>Sta(()=>
    {
        using var model=Model();model.Start();var window=new RequestMapWindow(model,Options);
        try
        {
            var root=(FrameworkElement)window.Content;Layout(root,width,height);CheckBounds(window);
            Assert.False(model.CanApply);Assert.True(model.Points[0].IsConfirmed);Assert.True(model.Points[2].AreaCheckFailed);
            Snapshot(root,$"map-offscreen-{width}x{height}");
            model.SelectedPoint=model.Points[1];Layout(root,width,height);
            var results=(ListBox)window.FindName("AddressCandidates");Assert.Equal(7,results.Items.Count);Assert.InRange(results.ActualHeight,1,180);
        }
        finally{window.Close();}
    });
    [Fact]public void MapBadges_FollowActualInsideOutsideUnknownAndFailureWithoutChangingApply()=>Sta(()=>
    {
        using var model=Model();var window=new RequestMapWindow(model,Options);var root=(FrameworkElement)window.Content;
        try
        {
            Layout(root,1320,800);Assert.Equal("#FFF1F5F9",((Border)window.FindName("SelectedAreaBadge")).Background.ToString());
            model.Start();Layout(root,1320,800);Assert.Equal("#FFDBEAFE",((Border)window.FindName("SelectedAreaBadge")).Background.ToString());Assert.Equal("#FFDCFCE7",((Border)window.FindName("SelectedConfirmationBadge")).Background.ToString());
            model.SelectedPoint=model.Points[1];Layout(root,1320,800);Assert.Equal("#FFFEF3C7",((Border)window.FindName("SelectedAreaBadge")).Background.ToString());Assert.False(model.SelectedPoint.AreaCheckFailed);Assert.False(model.SelectedPoint.IsConfirmed);
            model.ConfirmPointCommand.Execute(null);Assert.True(model.SelectedPoint.IsConfirmed);Assert.False(model.CanApply);
            model.SelectedPoint=model.Points[2];Layout(root,1320,800);Assert.Equal("#FFFEE2E2",((Border)window.FindName("SelectedAreaBadge")).Background.ToString());Assert.Null(model.SelectedPoint.IsInServiceArea);Assert.False(model.ConfirmPointCommand.CanExecute(null));Snapshot(root,"map-offscreen-error-1320x800");
            model.SelectedPoint=model.Points[3];Layout(root,1320,800);Assert.True(model.SelectedPoint.AreaCheckFailed);Assert.False(model.CanApply);
            var status=typeof(RequestMapWindow).GetMethod("SetMapStatus",BindingFlags.Instance|BindingFlags.NonPublic)!;status.Invoke(window,["Đã hiển thị nền bản đồ.",false]);Assert.Equal("#FF475569",((TextBlock)window.FindName("MapStatus")).Foreground.ToString());status.Invoke(window,["Không kết nối được nền bản đồ",true]);Assert.Equal("#FFB42318",((TextBlock)window.FindName("MapStatus")).Foreground.ToString());
        }
        finally{window.Close();}
    });
    [Fact]public void MapLayout_FixtureWindowsHaveSafeBounds()=>Sta(()=>
    {
        var records=new List<object>();
        foreach(var size in new[]{(1000,700),(1320,800),(0,0)})
        {
            using var model=Model();model.Start();var window=new RequestMapWindow(model,Options){Width=size.Item1==0?1320:size.Item1,Height=size.Item2==0?800:size.Item2,ShowInTaskbar=false};
            var loaded=(RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler),window,typeof(RequestMapWindow).GetMethod("Window_Loaded",BindingFlags.Instance|BindingFlags.NonPublic)!);window.Loaded-=loaded;
            var box=(Grid)window.FindName("BrowserContainer");foreach(var browser in box.Children.OfType<IDisposable>())browser.Dispose();box.Children.Clear();box.Children.Add(new Border{Background=new SolidColorBrush(Color.FromRgb(226,232,240)),Child=new TextBlock{Text="Vùng WebView2 · fixture bố cục\nKhông tải nền bản đồ trong ảnh này",Foreground=Brushes.SlateGray,TextAlignment=TextAlignment.Center,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap}});
            try
            {
                window.Show();if(size.Item1==0)window.WindowState=WindowState.Maximized;Pump();window.UpdateLayout();
                var root=(FrameworkElement)window.Content;var bounds=CheckBounds(window);records.Add(new{State=window.WindowState.ToString(),Dpi=VisualTreeHelper.GetDpi(window).DpiScaleX,Bounds=bounds});
                Snapshot(root,$"map-live-fixture-{(size.Item1==0?"max":size.Item1+"x"+size.Item2)}-{(int)root.ActualWidth}x{(int)root.ActualHeight}");
            }
            finally{window.Close();}
        }
        if(!string.IsNullOrWhiteSpace(DirectoryPath))System.IO.File.WriteAllText(System.IO.Path.Combine(DirectoryPath,"map-live-bounds.json"),JsonSerializer.Serialize(records,new JsonSerializerOptions{WriteIndented=true}));
    });
}