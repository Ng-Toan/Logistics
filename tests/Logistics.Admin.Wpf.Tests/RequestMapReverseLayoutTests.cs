using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Views.Maps;

namespace Logistics.Admin.Wpf.Tests;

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
