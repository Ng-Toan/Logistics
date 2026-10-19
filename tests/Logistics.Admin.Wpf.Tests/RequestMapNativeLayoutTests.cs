using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Logistics.Admin.Wpf.Views.Maps;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Tests;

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
    private static string NativeScript(WebView2 browser,string script)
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
        void Attach(WebView2 browser)
        {
            void CoreReady()
            {
                var core=browser.CoreWebView2 ?? throw new InvalidOperationException("Browser core not ready");core.AddWebResourceRequestedFilter("https://example.invalid/*",CoreWebView2WebResourceContext.Image);
                core.WebResourceRequested+=(_,e)=>{var stream=new System.IO.MemoryStream(bytes);streams.Add(stream);e.Response=core.Environment.CreateWebResourceResponse(stream,200,"OK","Content-Type: image/png\r\nCache-Control: no-store");};
            }
            if(browser.CoreWebView2 is not null)CoreReady();else browser.CoreWebView2InitializationCompleted+=(_,e)=>{if(e.IsSuccess)CoreReady();};
        }
        WebView2 Current()=>((System.Windows.Controls.Grid)window.FindName("BrowserContainer")).Children.OfType<WebView2>().Single();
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
