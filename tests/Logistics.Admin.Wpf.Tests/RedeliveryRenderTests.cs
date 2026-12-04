using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RedeliveryRenderFactAttribute : FactAttribute
{public RedeliveryRenderFactAttribute(){if(Environment.GetEnvironmentVariable("LOGISTICS_REDELIVERY_UI_PREVIEW")!="1")Skip="Opt-in actual WPF render with in-memory fixture and blocked HTTP.";}}

public sealed class RedeliveryRenderTests
{
    [RedeliveryRenderFact]
    public void RenderActualShellAndRedeliveryWindowsWithFixture()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        // Override production startup: never read application settings, secrets, or credential environment.
        var app=new FixtureApp{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var directory=new DirectoryInfo(AppContext.BaseDirectory);while(directory!=null&&!File.Exists(Path.Combine(directory.FullName,"Logistics.sln")))directory=directory.Parent;
        Assert.NotNull(directory);
        var doc=XDocument.Load(Path.Combine(directory.FullName,"src/Frontend/Logistics.Admin.Wpf/App.xaml"));
        XNamespace ns="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources=new XElement(doc.Root!.Element(ns+"Application.Resources")!.Element(ns+"ResourceDictionary")!);
        resources.SetAttributeValue(XNamespace.Xmlns+"x","http://schemas.microsoft.com/winfx/2006/xaml");resources.SetAttributeValue(XNamespace.Xmlns+"ui","http://schemas.lepo.co/wpfui/2022/xaml");
        app.Resources=(ResourceDictionary)XamlReader.Parse(resources.ToString(),new ParserContext{BaseUri=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/App.xaml")});
        var api=new RedeliveryFixtureApi();var session=new AuthenticationSession();session.Set(new(1,"Admin fixture","Admin","fixture-only",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        using var http=new HttpClient(new BlockHttp()){BaseAddress=new("https://fixture.example.invalid/")};var auth=new AuthenticationApiClient(http,session);
        await using var services=new ServiceCollection().AddSingleton<ITripApiClient>(api).AddSingleton<IAuthenticationSession>(session).AddSingleton<IAuthenticationApiClient>(auth).BuildServiceProvider();
        typeof(App).GetField("_serviceProvider",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(app,services);
        var output=Path.Combine(directory.FullName,".artifacts/redelivery-ui");Directory.CreateDirectory(output);
        var main=new MainWindow(auth,session){Title="Giao bổ sung · WPF fixture",Width=1280,Height=800,Left=0,Top=0};main.Show();
        try
        {
            ((Button)main.FindName("RedeliveryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await RedeliveryWorkflowTests.Idle();
            var view=Assert.IsType<RedeliveryView>(((ContentControl)main.FindName("MainContent")).Content);
            async Task Capture(Window w,string name)
            {
                await RedeliveryWorkflowTests.Idle();w.UpdateLayout();
                var element=(FrameworkElement)w.Content;
                var bitmap=new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth),(int)Math.Ceiling(element.ActualHeight),96,96,PixelFormats.Pbgra32);
                var background=new DrawingVisual();using(var drawing=background.RenderOpen())drawing.DrawRectangle(w.Background??Brushes.White,null,new Rect(element.RenderSize));bitmap.Render(background);bitmap.Render(element);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var stream=File.Create(Path.Combine(output,name+".png"));encoder.Save(stream);
                foreach(var button in RedeliveryWorkflowTests.All<Button>(w).Where(b=>b.IsVisible&&b.Content is string))
                {
                    // Actions may scroll inside the body, but footer actions must remain within the rendered window.
                    if(button.Parent is WrapPanel p && p.Parent is StackPanel s && s.Parent is Grid g && Grid.GetRow(s)==2)
                    {var point=button.TranslatePoint(new Point(0,0),element);Assert.InRange(point.Y,0,element.ActualHeight);Assert.True(point.Y+button.ActualHeight<=element.ActualHeight+1);Assert.True(point.X+button.ActualWidth<=element.ActualWidth+1);}
                }
            }
            foreach(var (width,height) in new[]{(1280,800),(1920,1080)})
            {
                main.Width=width;main.Height=height;await Capture(main,$"01-list-{width}-expanded");
                ((Button)main.FindName("ToggleNavigation")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Capture(main,$"01-list-{width}-collapsed");
                ((Button)main.FindName("ToggleNavigation")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            var source=new RedeliverySourceWindow(api,api.Sources[1],view.ReloadAsync,_=>{}){Owner=main};source.Show();await Capture(source,"02-exhausted-source-summary");RedeliveryWorkflowTests.All<ScrollViewer>(source).First().ScrollToBottom();await Capture(source,"02-exhausted-source-history");source.Close();
            var legacy=new RedeliverySourceWindow(api,api.Sources[2],view.ReloadAsync,_=>{}){Owner=main};legacy.Show();await Capture(legacy,"05-legacy-missing-kg");
            RedeliveryWorkflowTests.Click(legacy,"Bổ sung khối lượng nguồn");await RedeliveryWorkflowTests.Idle();var measurement=app.Windows.OfType<RedeliveryMeasurementWindow>().Single();await Capture(measurement,"06-legacy-measurement");measurement.Close();legacy.Close();
            var create=new RedeliveryCreateWindow(api,[api.Sources[0],api.Sources[4]],_=>Task.CompletedTask){Owner=main};create.Show();
            RedeliveryWorkflowTests.Field(create,"Người liên hệ tại Kho *").Text="Nguyễn Văn Kho";RedeliveryWorkflowTests.Field(create,"Điện thoại tại Kho *").Text="0901234567";
            foreach(var field in RedeliveryWorkflowTests.All<StackPanel>(create).Where(p=>p.Children.OfType<TextBlock>().Any(t=>t.Text=="Thể tích (m³)")).SelectMany(p=>p.Children.OfType<TextBox>()))field.Text="1,5";
            RedeliveryWorkflowTests.All<DatePicker>(create).Single().SelectedDate=new DateTime(2030,1,7);
            await Capture(create,"03-create-multiple-sources");RedeliveryWorkflowTests.All<ScrollViewer>(create).First().ScrollToBottom();await Capture(create,"03-create-contacts-time-footer");
            create.Width=600;create.Height=620;await Capture(create,"09-create-small-window");create.Width=860;create.Height=780;
            RedeliveryWorkflowTests.Click(create,"Tạo yêu cầu giao bổ sung");await RedeliveryWorkflowTests.Idle();Assert.Equal(1,api.CreateCalls);
            var record=new RedeliveryRecordWindow(api,api.Saved,view.ReloadAsync,true){Owner=main};record.Show();await RedeliveryWorkflowTests.Idle();await Capture(record,"04-created-draft-next-step");
            record.Width=600;record.Height=620;await Capture(record,"10-record-small-window");record.Width=860;record.Height=780;
            RedeliveryWorkflowTests.Click(record,"Kiểm tra và xác nhận sẵn sàng");await RedeliveryWorkflowTests.Idle();await Capture(record,"07-ready-next-step");
            api.HasTrip=true;RedeliveryWorkflowTests.Click(record,"Tải lại hồ sơ");await RedeliveryWorkflowTests.Idle();await Capture(record,"08-existing-trip-next-step");record.Close();
        }
        finally {foreach(var w in app.Windows.Cast<Window>().Where(w=>w!=main).ToArray())w.Close();main.Close();}
    },90);
    private sealed class FixtureApp : App {protected override void OnStartup(StartupEventArgs e) { }}
    private sealed class BlockHttp : HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>throw new InvalidOperationException("No HTTP permitted in fixture render.");}
}
