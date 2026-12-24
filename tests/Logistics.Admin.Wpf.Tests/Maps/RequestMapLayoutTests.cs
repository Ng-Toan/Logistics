using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Maps;
using Logistics.Contracts.Geospatial;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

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
            var browser = Assert.IsType<WebView2CompositionControl>(window.FindName("Browser"));
            Assert.Equal(1d, browser.MinWidth);
            Assert.Equal(1d, browser.MinHeight);
            Assert.False(model.CanApply);Assert.True(model.Points[0].IsConfirmed);Assert.True(model.Points[2].AreaCheckFailed);
            Snapshot(root,$"map-offscreen-{width}x{height}");
            model.SelectedPoint=model.Points[1];Layout(root,width,height);
            var results=(ListBox)window.FindName("AddressCandidates");Assert.Equal(7,results.Items.Count);Assert.InRange(results.ActualHeight,1,180);
            Assert.True(NestedScrollBehavior.GetForwardWheel(results));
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

public sealed class NativeMapFactAttribute : FactAttribute
{
    public NativeMapFactAttribute()
    {
        if(Environment.GetEnvironmentVariable("LOGISTICS_MAP_LAYOUT_NATIVE")!="1")
            Skip="Requires LOGISTICS_MAP_LAYOUT_NATIVE=1 and an interactive Windows desktop with WebView2 Runtime; synthetic tiles only.";
    }
}

public sealed partial class RequestMapLayoutTests
{
    private static void WaitNative(Func<bool> ready)
    {
        var limit=DateTime.UtcNow.AddSeconds(20);
        while(!ready()&&DateTime.UtcNow<limit){Pump();Thread.Sleep(20);}
        Assert.True(ready(),"Native WebView2/Leaflet fixture did not become ready.");
    }
    private static string NativeScript(WebView2CompositionControl browser,string script)
    {
        var task=browser.CoreWebView2.ExecuteScriptAsync(script);WaitNative(()=>task.IsCompleted);return task.GetAwaiter().GetResult();
    }
    [NativeMapFact][Trait("Category","NativeWebView2")]
    public void MapLayout_OptInNativeLeafletResizeFixture()=>Sta(()=>
    {
        using var model=Model();var window=new RequestMapWindow(model,Options){ShowInTaskbar=false};
        var streams=new List<System.IO.Stream>();var measurements=new List<object>();
        // Real WebView2 + bundled Leaflet, synthetic tiles only. No external providers, keys or API writes.
        var tile=new RenderTargetBitmap(256,256,96,96,PixelFormats.Pbgra32);var visual=new DrawingVisual();
        using(var dc=visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(237,242,247)),new Pen(Brushes.SlateGray,1),new Rect(0,0,256,256));
            dc.DrawText(new FormattedText("TILE FIXTURE",CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface("Segoe UI"),14,Brushes.SlateGray,1),new Point(65,115));
        }
        tile.Render(visual);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(tile));using var tileBytes=new System.IO.MemoryStream();png.Save(tileBytes);var bytes=tileBytes.ToArray();
        void Attach(WebView2CompositionControl browser)
        {
            void CoreReady()
            {
                var core=browser.CoreWebView2 ?? throw new InvalidOperationException("Browser core not ready");core.AddWebResourceRequestedFilter("https://example.invalid/*",CoreWebView2WebResourceContext.Image);
                core.WebResourceRequested+=(_,e)=>{var stream=new System.IO.MemoryStream(bytes);streams.Add(stream);e.Response=core.Environment.CreateWebResourceResponse(stream,200,"OK","Content-Type: image/png\r\nCache-Control: no-store");};
            }
            if(browser.CoreWebView2 is not null)CoreReady();else browser.CoreWebView2InitializationCompleted+=(_,e)=>{if(e.IsSuccess)CoreReady();};
        }
        WebView2CompositionControl Current() =>
            ((Grid)window.FindName("BrowserContainer")).Children.OfType<WebView2CompositionControl>().Single();
        void Ready()
        {
            WaitNative(()=>Current().CoreWebView2 is not null);
            WaitNative(()=>NativeScript(Current(),"document.querySelectorAll('.leaflet-tile-loaded').length > 0")=="true");
        }
        try
        {
            Attach(Current());window.Show();Ready();
            NativeScript(Current(),"{ const original=L.Map.prototype.invalidateSize; L.Map.prototype.invalidateSize=function(o){const r=original.call(this,o);window.__layoutSize={w:this.getSize().x,h:this.getSize().y};return r;}; }");
            foreach(var size in new[]{(1000,700),(1320,800),(0,0)})
            {
                window.WindowState=WindowState.Normal;if(size.Item1==0)window.WindowState=WindowState.Maximized;else{window.Width=size.Item1;window.Height=size.Item2;}Pump();window.UpdateLayout();
                const string coverage="(()=>{const c=document.getElementById('map').getBoundingClientRect();const loaded=[...document.querySelectorAll('.leaflet-tile-loaded')].map(t=>t.getBoundingClientRect());return !!window.__layoutSize && Math.abs(window.__layoutSize.w-c.width)<2 && Math.abs(window.__layoutSize.h-c.height)<2 && [0.1,0.5,0.9].every(x=>[0.1,0.5,0.9].every(y=>loaded.some(t=>c.left+x*c.width>=t.left&&c.left+x*c.width<=t.right&&c.top+y*c.height>=t.top&&c.top+y*c.height<=t.bottom)));})()";
                WaitNative(()=>NativeScript(Current(),coverage)=="true");
                var root=(FrameworkElement)window.Content;var bounds=CheckBounds(window);measurements.Add(new{State=window.WindowState.ToString(),Bounds=bounds,NineViewportSamplesCovered=true});
                if(!string.IsNullOrWhiteSpace(DirectoryPath))
                {
                    using var preview=new System.IO.MemoryStream();var task=Current().CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,preview);WaitNative(()=>task.IsCompleted);task.GetAwaiter().GetResult();
                    var mode=size.Item1==0?"max":size.Item1+"x"+size.Item2;System.IO.File.WriteAllBytes(System.IO.Path.Combine(DirectoryPath,$"native-browser-{mode}.png"),preview.ToArray());
                    preview.Position=0;var mapImage=new BitmapImage();mapImage.BeginInit();mapImage.CacheOption=BitmapCacheOption.OnLoad;mapImage.StreamSource=preview;mapImage.EndInit();mapImage.Freeze();
                    var composed=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);composed.Render(root);
                    var overlay=new DrawingVisual();using(var dc=overlay.RenderOpen())dc.DrawImage(mapImage,Bounds(Current(),root));composed.Render(overlay);
                    var outPng=new PngBitmapEncoder();outPng.Frames.Add(BitmapFrame.Create(composed));using var file=System.IO.File.Create(System.IO.Path.Combine(DirectoryPath,$"map-native-window-{mode}.png"));outPng.Save(file);
                }
            }
            window.WindowState=WindowState.Normal;window.Width=1320;window.Height=800;Pump();window.UpdateLayout();
            model.PinCommand.Execute(null);
            NativeScript(Current(),"window.chrome.webview.postMessage({type:'map-click',latitude:10.7654325,longitude:106.1234565})");
            WaitNative(()=>model.SelectedPoint!.CanUsePinAddress);
            Assert.Equal(10.765433m,model.SelectedPoint!.Latitude);Assert.False(model.ConfirmPointCommand.CanExecute(null));
            void CaptureDecision(string name)
            {
                if(string.IsNullOrWhiteSpace(DirectoryPath))return;
                Pump();window.UpdateLayout();var root=(FrameworkElement)window.Content;CheckBounds(window);
                using var preview=new System.IO.MemoryStream();var task=Current().CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,preview);WaitNative(()=>task.IsCompleted);task.GetAwaiter().GetResult();
                preview.Position=0;var mapImage=new BitmapImage();mapImage.BeginInit();mapImage.CacheOption=BitmapCacheOption.OnLoad;mapImage.StreamSource=preview;mapImage.EndInit();mapImage.Freeze();
                var composed=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);composed.Render(root);
                var overlay=new DrawingVisual();using(var dc=overlay.RenderOpen())dc.DrawImage(mapImage,Bounds(Current(),root));composed.Render(overlay);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(composed));using var file=System.IO.File.Create(System.IO.Path.Combine(DirectoryPath,name+".png"));encoder.Save(file);
            }
            CaptureDecision("phase2-native-pin-suggestion-1320x800");
            var ids=model.Points.Select(p=>p.ClientKey).ToArray();var suggestion=model.SelectedPoint.PinAddress;
            for(var recovery=0;recovery<3;recovery++)
            {
                var old=Current();var oldHost=typeof(RequestMapWindow).GetField("_host",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
                // Dispatch the actual button event so async initialization captures the UI context.
                window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Normal,new Action(()=>
                    ((System.Windows.Controls.Grid)window.FindName("MapToolbar")).Children.OfType<System.Windows.Controls.Button>().Single()
                        .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent))));
                Assert.NotSame(old,Current());Attach(Current());Ready();Assert.Equal(ids,model.Points.Select(p=>p.ClientKey));
                Assert.True((bool)oldHost.GetType().GetField("_closed",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(oldHost)!);
                Assert.Empty((System.Collections.IEnumerable)oldHost.GetType().GetField("_detach",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(oldHost)!);
                Assert.Equal(suggestion,model.SelectedPoint.PinAddress);Assert.True(model.SelectedPoint.AddressDecisionRequired);
            }
            model.UsePinAddressCommand.Execute(null);model.ConfirmPointCommand.Execute(null);Assert.True(model.SelectedPoint.IsConfirmed);
            WaitNative(()=>NativeScript(Current(),"document.body.textContent.includes('Gợi ý tại ghim')")=="true");
            CaptureDecision("phase2-native-pin-used-1320x800");
            if(!string.IsNullOrWhiteSpace(DirectoryPath))System.IO.File.WriteAllText(System.IO.Path.Combine(DirectoryPath,"native-resize-evidence.json"),JsonSerializer.Serialize(new{Measurements=measurements,RecoveryRecreatedBrowserAndKeptPointIds=true,RecoveryCount=3,RetiredHostHandlersDetached=true,PinMessageThroughWebViewAndAddressDecision=true,Provider="Synthetic intercepted tiles and Geo API; no CARTO/network provider tested here"},new JsonSerializerOptions{WriteIndented=true}));
        }
        finally{window.Close();foreach(var stream in streams)stream.Dispose();}
    });
}

public sealed partial class RequestMapLayoutTests
{
    [Theory][InlineData(1000,700)][InlineData(1320,800)][InlineData(0,0)]
    public void PinAddressDecisionFitsDetailWithoutMovingMapOrFooter(int width,int height)=>Sta(()=>
    {
        using var model=Model();model.Start();var window=new RequestMapWindow(model,Options);
        var loaded=(RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler),window,typeof(RequestMapWindow).GetMethod("Window_Loaded",BindingFlags.Instance|BindingFlags.NonPublic)!);
        window.Loaded-=loaded;
        var box=(Grid)window.FindName("BrowserContainer");
        foreach(var browser in box.Children.OfType<IDisposable>())browser.Dispose();
        box.Children.Clear();box.Children.Add(new Border{Background=Brushes.LightSlateGray,Child=new TextBlock{Text="FIXTURE BỐ CỤC · KHÔNG TẢI MAP",Foreground=Brushes.White,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center}});
        try
        {
            // IsVisible requires a connected, shown visual tree. The browser/Loaded handler
            // were removed above, so this lifecycle never initializes WebView2 or loads tiles.
            window.ShowInTaskbar=false;window.Width=width==0?1320:width;window.Height=height==0?800:height;
            window.Show();if(width==0)window.WindowState=WindowState.Maximized;Pump();window.UpdateLayout();
            var root=(FrameworkElement)window.Content;
            void Arrange(){Pump();root.UpdateLayout();}
            Arrange();var before=Bounds(box,root);
            model.PinCommand.Execute(null);model.Pick(new(){Latitude=10.7654325,Longitude=106.1234565});Arrange();
            CheckBounds(window);Assert.Equal(before,Bounds(box,root));
            var panel=(Border)window.FindName("PinAddressDecision");Assert.True(panel.IsVisible);Assert.True(model.SelectedPoint!.CanUsePinAddress);
            Assert.False(((Button)window.FindName("ConfirmPointButton")).IsEnabled);
            Snapshot(root,$"phase2-pin-suggestion-{(width==0?"max":width+"x"+height)}");
            var scroll=(ScrollViewer)window.FindName("PointDetailScroll");scroll.ScrollToEnd();Arrange();
            var confirm=Bounds((Button)window.FindName("ConfirmPointButton"),root);var viewport=Bounds(scroll,root);
            Assert.True(confirm.Bottom<=viewport.Bottom+1);Assert.True(confirm.Top>=viewport.Top-1);
            Snapshot(root,$"phase2-pin-actions-{(width==0?"max":width+"x"+height)}");
            model.KeepAddressCommand.Execute(null);Arrange();Assert.False(panel.IsVisible);Assert.True(model.ConfirmPointCommand.CanExecute(null));
        }
        finally{window.Close();}
    });
}
