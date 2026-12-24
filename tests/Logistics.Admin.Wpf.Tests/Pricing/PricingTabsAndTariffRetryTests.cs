using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Contracts.Quotations;
using System.IO;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed class PricingTabsLayoutTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2030-01-01T01:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Prices : HttpMessageHandler
    {
        public bool Empty, Fail; public int Reads; public TaskCompletionSource? VehiclesGate;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method); Reads++;
            var route = request.RequestUri!.AbsolutePath;
            if (route.EndsWith("/vehicles"))
            {
                if (VehiclesGate is { } gate) await gate.Task;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new RoutePricingVehicle(1,"Van mẫu",900) }) };
            }
            var day = DateTimeOffset.Parse("2030-01-01T01:00:00Z");
            if (route.EndsWith("/handling-tariffs"))
            {
                if (Fail) throw new HttpRequestException("Không tải được bảng Bốc/dỡ thử nghiệm.");
                HandlingTariffBand[] Bands(decimal extra) => [new(500,150000+extra),new(1000,250000+extra),new(1500,350000+extra),new(2000,450000+extra),new(2500,550000+extra)];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(Empty ? Array.Empty<HandlingTariffResponse>() : new[]
                { new HandlingTariffResponse(1,day.AddDays(-2),Bands(20000)),new(2,day.AddHours(-1),Bands(0)),new(3,day.AddDays(1),Bands(10000)) }) };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] {
                new RouteTariffResponse(1,1,"Van mẫu",day.AddDays(-2),[new(100,850000)],20000),
                new RouteTariffResponse(2,1,"Van mẫu",day.AddHours(-1),[new(100,900000)],30000),
                new RouteTariffResponse(3,1,"Van mẫu",day.AddDays(1),[new(100,950000)],40000) }) };
        }
    }
    private static (PricingView View, HttpClient Http, Prices Handler, Clock Clock) Create()
    {
        var clock = new Clock(); var handler = new Prices(); var http = new HttpClient(handler) { BaseAddress = new("https://pricing.invalid/") };
        var session = new AuthenticationSession(); session.Set(new(1,"fixture","Admin","synthetic-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        return (new PricingView(new Log37ApiClient(http,session),clock),http,handler,clock);
    }
    private static T Find<T>(PricingView view,string name) where T:class => Assert.IsType<T>(view.FindName(name));
    private static object? Value(object row,string property) => row.GetType().GetProperty(property)!.GetValue(row);
    private static void Layout(FrameworkElement element,double width,double height)
    {
        element.Measure(new(width,height));element.Arrange(new Rect(0,0,width,height));element.UpdateLayout();
    }
    private static async Task Handling(PricingView view)
    {
        Find<TabItem>(view,"HandlingTab").IsSelected=true;
        var until=DateTime.UtcNow.AddSeconds(5);
        while(!Find<Button>(view,"ReloadButton").IsEnabled&&DateTime.UtcNow<until)await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(Find<Button>(view,"ReloadButton").IsEnabled);
    }
    [Fact] public void TabsHaveIndependentCurrentTablesAndCollapsedFuturePrices()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;await f.View.RefreshAsync();
        var route=Find<DataGrid>(f.View,"TariffGrid");Assert.Single(route.Items);Assert.Equal(30000m,Value(route.Items[0],"ExtraStopVnd"));
        var tabs=Find<TabControl>(f.View,"PriceTabs");
        Assert.Same(f.View.FindResource("WorkspaceTabControl"),tabs.Style);
        Assert.Same(f.View.FindResource("WorkspaceChoiceFilter"),Find<ComboBox>(f.View,"VehicleFilter").Style);
        await Handling(f.View);Layout(f.View,1280,760);
        Assert.Same(Find<ScrollViewer>(f.View,"HandlingContent"),tabs.SelectedContent);
        var grid=Find<DataGrid>(f.View,"HandlingBandGrid");Assert.Equal(5,grid.Items.Count);Assert.Equal(150000m,Value(grid.Items[0],"FareVnd"));
        Assert.True(NestedScrollBehavior.GetForwardWheel(grid));
        Assert.Equal("Trên 500 đến 1.000 kg",Value(grid.Items[1],"Range"));
        var future=Find<Expander>(f.View,"FuturePanel");Assert.Equal("Sắp áp dụng (1)",future.Header);Assert.False(future.IsExpanded);
        var reads=f.Handler.Reads;Find<TabItem>(f.View,"RouteTab").IsSelected=true;
        Assert.Same(Find<Grid>(f.View,"RouteContent"),tabs.SelectedContent);Assert.Equal(reads,f.Handler.Reads);Assert.Single(route.Items);
    });
    [Theory][InlineData(1280,false)][InlineData(720,true)]
    public void HandlingCardsRemainReadableAtWideAndNarrowWidths(double width,bool stacked)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;await Handling(f.View);Layout(f.View,width,760);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Layout(f.View,width,760);
        var info=Find<Border>(f.View,"HandlingInfoCard");var price=Find<Border>(f.View,"HandlingPriceCard");
        Assert.Equal(stacked?1:0,Grid.GetRow(info));Assert.True(info.ActualWidth>240);Assert.True(price.ActualWidth>300);
        Assert.Equal(Visibility.Visible,Find<ScrollViewer>(f.View,"HandlingContent").Visibility);
        var output=Environment.GetEnvironmentVariable("LOGISTICS_PRICING_LAYOUT_PREVIEW");
        if(!string.IsNullOrWhiteSpace(output))
        {
            Assert.True(Path.IsPathFullyQualified(output));Directory.CreateDirectory(output);
            var bitmap=new RenderTargetBitmap((int)width,760,96,96,PixelFormats.Pbgra32);bitmap.Render(f.View);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using var stream=File.Create(Path.Combine(output,$"handling-{width:0}.png"));png.Save(stream);
        }
    });
    [Fact] public void StyledHandlingEditorRendersTheEditableBandsAndPrimarySaveButton()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;
        var session=new AuthenticationSession();session.Set(new(1,"fixture","Admin","synthetic-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        var editor=new HandlingTariffWindow(new Log37ApiClient(http,session),[new(1,DateTimeOffset.Parse("2020-01-01T00:00:00Z"),[new(500,150000),new(1000,250000),new(1500,350000),new(2000,450000),new(2500,550000)])]);
        try
        {
            editor.ShowInTaskbar=false;editor.ShowActivated=false;editor.Opacity=0;editor.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);editor.UpdateLayout();
            var root=(FrameworkElement)editor.Content;root.UpdateLayout();
            var grid=Assert.IsType<DataGrid>(editor.FindName("_grid"));Assert.Equal(5,grid.Items.Count);Assert.True(grid.ActualHeight>=200);Assert.All(grid.Columns,c=>Assert.True(c.ActualWidth>150));
            var save=Assert.IsType<Button>(editor.FindName("_save"));Assert.Equal(Color.FromRgb(37,99,235),Assert.IsType<SolidColorBrush>(save.Background).Color);
            var output=Environment.GetEnvironmentVariable("LOGISTICS_PRICING_LAYOUT_PREVIEW");
            if(!string.IsNullOrWhiteSpace(output))
            {
                Assert.True(Path.IsPathFullyQualified(output));Directory.CreateDirectory(output);var bitmap=new RenderTargetBitmap(720,650,96,96,PixelFormats.Pbgra32);
                var drawing=new DrawingVisual();using(var context=drawing.RenderOpen()){context.DrawRectangle(editor.Background,null,new Rect(0,0,720,650));context.DrawRectangle(new VisualBrush(root){Stretch=Stretch.None,AlignmentX=AlignmentX.Left,AlignmentY=AlignmentY.Top},null,new Rect(22,22,root.ActualWidth,root.ActualHeight));}bitmap.Render(drawing);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using var stream=File.Create(Path.Combine(output,"editor-handling.png"));png.Save(stream);
            }
        }
        finally{editor.Close();}
    });
    [Fact] public void EmptyAndFailedReadsDoNotInventPricesOrEraseTheLastSuccessfulTable()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;f.Handler.Empty=true;await Handling(f.View);
        Assert.Empty(Find<DataGrid>(f.View,"HandlingBandGrid").Items);Assert.Equal("Chưa có bảng đang áp dụng",Find<TextBlock>(f.View,"HandlingStateText").Text);
        Assert.Equal(Visibility.Collapsed,Find<Expander>(f.View,"FuturePanel").Visibility);
        f.Handler.Empty=false;await f.View.RefreshAsync();f.Handler.Fail=true;await f.View.RefreshAsync();
        Assert.Equal(5,Find<DataGrid>(f.View,"HandlingBandGrid").Items.Count);Assert.Contains("Không tải được",Find<TextBlock>(f.View,"StatusText").Text);
    });
    [Fact] public void FutureHandlingPriceBecomesCurrentAtItsEffectiveInstant()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;await Handling(f.View);Assert.Equal(150000m,Value(Find<DataGrid>(f.View,"HandlingBandGrid").Items[0],"FareVnd"));
        f.Clock.Now=f.Clock.Now.AddDays(1);await f.View.RefreshAsync();Assert.Equal(160000m,Value(Find<DataGrid>(f.View,"HandlingBandGrid").Items[0],"FareVnd"));
        Assert.Equal(Visibility.Collapsed,Find<Expander>(f.View,"FuturePanel").Visibility);
    });
    [Fact] public void SwitchingTabsDuringAnInFlightReadLoadsTheSelectedTab()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var f=Create();using var http=f.Http;f.Handler.VehiclesGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading=f.View.RefreshAsync();Find<TabItem>(f.View,"HandlingTab").IsSelected=true;f.Handler.VehiclesGate.SetResult();await loading;
        Assert.Equal(5,Find<DataGrid>(f.View,"HandlingBandGrid").Items.Count);Assert.True(Find<Button>(f.View,"UpdatePriceButton").IsEnabled);
    });
}

public sealed class HandlingTariffRetryTests
{
    private sealed class LostResponse:HttpMessageHandler
    {
        public List<HandlingTariffInput> Writes {get;}=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Writes.Add((await request.Content!.ReadFromJsonAsync<HandlingTariffInput>(cancellationToken:ct))!);
            if(Writes.Count==1)throw new HttpRequestException("Synthetic lost response");
            return new(HttpStatusCode.BadRequest){Content=JsonContent.Create(new{detail="Synthetic definite rejection"})};
        }
    }
    [Fact] public void HandlingEditorShowsTheCurrentSharedTableAndKeepsOperationOnUnknownOutcome()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var session=new AuthenticationSession();session.Set(new(1,"fixture","Admin","synthetic-access-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        var handler=new LostResponse();using var http=new HttpClient(handler){BaseAddress=new("https://fixture.invalid/")};
        var window=new HandlingTariffWindow(new(http,session),[new(1,DateTimeOffset.Parse("2020-01-01T00:00:00+07:00"),[new(500,150000),new(1000,250000)])]);
        try
        {
            var grid=(DataGrid)typeof(HandlingTariffWindow).GetField("_grid",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var save=(Button)typeof(HandlingTariffWindow).GetField("_save",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var root=(FrameworkElement)window.Content;root.Measure(new(610,570));root.Arrange(new Rect(0,0,610,570));root.UpdateLayout();
            Assert.True(grid.ActualHeight>=200);Assert.Equal(2,grid.Items.OfType<HandlingTariffWindow.BandRow>().Count());
            async Task Click(){save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var until=DateTime.UtcNow.AddSeconds(5);while(!save.IsEnabled&&DateTime.UtcNow<until)await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Assert.True(save.IsEnabled);}
            await Click();Assert.Single(handler.Writes);var row=grid.Items.OfType<HandlingTariffWindow.BandRow>().First();row.PriceVnd="160000";
            await Click();Assert.Single(handler.Writes);row.PriceVnd="150000";await Click();Assert.Equal(2,handler.Writes.Count);
            Assert.NotEqual(Guid.Empty,handler.Writes[0].OperationId);Assert.Equal(handler.Writes[0].OperationId,handler.Writes[1].OperationId);Assert.Equal(handler.Writes[0].Bands,handler.Writes[1].Bands);
        }
        finally{window.Close();}
    });
}

public sealed class RouteTariffRetryTests
{
    private sealed class LostResponse : HttpMessageHandler
    {
        public List<RouteTariffInput> Writes { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Writes.Add((await request.Content!.ReadFromJsonAsync<RouteTariffInput>(cancellationToken:ct))!);
            if (Writes.Count == 1) throw new HttpRequestException("Synthetic lost response after possible commit");
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { detail = "Synthetic definite rejection" }) };
        }
    }
    [Fact]
    public void UnknownOutcomeKeepsTheOperationAndPayloadForRetryAndRejectsAnAccidentalEdit() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = new AuthenticationSession(); session.Set(new(1,"fixture","Admin","synthetic-access-token",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        var handler = new LostResponse(); using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
        var window = new RouteTariffWindow(new(http, session), [new(1,"Fixture van",900)], [], null);
        try
        {
            var bands = (DataGrid)window.FindName("BandsGrid");
            foreach (var item in bands.Items) item.GetType().GetProperty("Fare")!.SetValue(item,"100000");
            var fee=(TextBox)window.FindName("StopFee");fee.Text="30000";
            var save=(Button)window.FindName("SaveButton");
            async Task Click()
            {
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var until=DateTime.UtcNow.AddSeconds(5);
                while(!save.IsEnabled&&DateTime.UtcNow<until) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(save.IsEnabled);
            }
            await Click(); Assert.Single(handler.Writes); Assert.NotEqual(Guid.Empty,handler.Writes[0].OperationId);
            fee.Text="31000"; await Click(); Assert.Single(handler.Writes);
            fee.Text="30000"; await Click(); Assert.Equal(2,handler.Writes.Count);
            Assert.Equal(handler.Writes[0].OperationId,handler.Writes[1].OperationId);
            Assert.Equal(handler.Writes[0].EffectiveFrom,handler.Writes[1].EffectiveFrom);
            Assert.Equal(handler.Writes[0].Bands,handler.Writes[1].Bands);
            fee.Text="31000";await Click();Assert.Equal(3,handler.Writes.Count);
            Assert.NotEqual(handler.Writes[1].OperationId,handler.Writes[2].OperationId);
        }
        finally { window.Close(); }
    });
}
