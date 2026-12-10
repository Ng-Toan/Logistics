using System.Net;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls.Primitives;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Admin.Wpf;
using Logistics.Admin.Wpf.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripLiveUiFactAttribute : FactAttribute
{
    public TripLiveUiFactAttribute()
    { if(Environment.GetEnvironmentVariable("LOGISTICS_TRIP_UI_PREVIEW")!="1")Skip="Opt-in WPF render review using synthetic services only."; }
}

public sealed class TripLiveUiPreviewTests
{
    [TripLiveUiFact]
    public void OpenActualShellAndTripWindowsWithSyntheticServices()
    {
        TripPlanningWorkflowTests.Sta(async()=>
        {
            var app=new PreviewApp(); app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            var directory=new DirectoryInfo(AppContext.BaseDirectory);
            while(directory is not null && !File.Exists(Path.Combine(directory.FullName,"Logistics.sln")))directory=directory.Parent;
            if(directory is null)throw new InvalidOperationException("Missing UI source for isolated preview.");
            var document=XDocument.Load(Path.Combine(directory.FullName,"src/Frontend/Logistics.Admin.Wpf/App.xaml"));
            XNamespace presentation="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources=new XElement(document.Root!.Element(presentation+"Application.Resources")!.Element(presentation+"ResourceDictionary")!);
            resources.SetAttributeValue(XNamespace.Xmlns+"x","http://schemas.microsoft.com/winfx/2006/xaml");
            resources.SetAttributeValue(XNamespace.Xmlns+"ui","http://schemas.lepo.co/wpfui/2022/xaml");
            app.Resources=(ResourceDictionary)XamlReader.Parse(resources.ToString(),new ParserContext
                {BaseUri=new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/App.xaml")});
            var fixture=new TripWorkflowFixtureApi {SavedPlan=false};
            fixture.GetOverride=async id=>{await Task.Delay(1400);return fixture.Detail(id);};
            var session=new AuthenticationSession();session.Set(new(1,"Admin kiểm thử","Admin","synthetic-ui-only",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
            using var http=new HttpClient(new NoNetworkHandler()){BaseAddress=new("https://fixture.example.invalid/")};
            var auth=new AuthenticationApiClient(http,session);
            await using var services=new ServiceCollection().AddSingleton<ITripApiClient>(fixture).AddSingleton<IAuthenticationSession>(session)
                .AddSingleton<IAuthenticationApiClient>(auth).BuildServiceProvider();
            typeof(App).GetField("_serviceProvider",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(app,services);
            var main=new MainWindow(auth,session){Title="LOG-30 · WPF · Dữ liệu kiểm thử",Width=Math.Min(1500,SystemParameters.WorkArea.Width-36),Height=Math.Min(900,SystemParameters.WorkArea.Height-36)};
            var output=Environment.GetEnvironmentVariable("LOGISTICS_TRIP_UI_OUTPUT_DIRECTORY") ?? Path.Combine(AppContext.BaseDirectory,"trip-ui-renders");
            Directory.CreateDirectory(output);
            async Task Capture(Window window,string name)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var content=(FrameworkElement)window.Content;
                WeightOnlyUiAssertions.NoVolumeFields(content);
                var dpi=VisualTreeHelper.GetDpi(content);
                var bitmap=new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth*dpi.DpiScaleX),(int)Math.Ceiling(content.ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
                var visual=new DrawingVisual();
                using(var drawing=visual.RenderOpen())
                { drawing.DrawRectangle(Brushes.White,null,new Rect(content.RenderSize)); }
                bitmap.Render(visual);bitmap.Render(content); var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream=File.Create(Path.Combine(output,name+".png"));encoder.Save(stream);
            }
            async Task Ready(Func<bool> condition)
            { for(int i=0;i<100 && !condition();i++)await Task.Delay(50);Assert.True(condition()); }
            main.Show();
            ((Button)main.FindName("TripButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list=Assert.IsType<TripView>(((ContentControl)main.FindName("MainContent")).Content);
            await Ready(()=>!list.Model.IsBusy);await Capture(main,"01-list");
            Assert.True((bool)((Button)main.FindName("TripButton")).GetValue(Selector.IsSelectedProperty));
            Assert.False((bool)((Button)main.FindName("DashboardButton")).GetValue(Selector.IsSelectedProperty));
            list.Model.Search="khong-co-ket-qua";await Capture(main,"02-empty");list.Model.Search="";
            fixture.ListError=true;await list.Model.ReloadAsync();await Capture(main,"03-error");fixture.ListError=false;await list.Model.ReloadAsync();
            var assignment=new TripAssignmentWindow(fixture,1,true){Owner=main,Width=1080,Height=740};assignment.Show();
            await Capture(assignment,"04-loading");await Ready(()=>!assignment.Model.IsBusy);
            fixture.GetOverride=null;await Capture(assignment,"05-no-plan");
            assignment.Width=820;assignment.Height=560;await Capture(assignment,"17-small-window");assignment.Width=1080;assignment.Height=740;
            await assignment.Model.PreviewAsync();await Capture(assignment,"06-preview");
            await assignment.Model.SavePlanAsync();assignment.Model.SelectedCandidate=assignment.Model.Candidates[0];await Capture(assignment,"07-saved");
            var workspace=(TripAssignmentPanel)assignment.FindName("Workspace");var scroll=(ScrollViewer)workspace.FindName("WorkspaceScroll");
            scroll.ScrollToVerticalOffset(450);await Capture(assignment,"08-eligible-transfer");
            assignment.Model.SelectedCandidate=assignment.Model.Candidates[1];await Capture(assignment,"09-rejected");
            scroll.ScrollToVerticalOffset(710);await Capture(assignment,"18-mixed-groups-link");
            var validCandidate=assignment.Model.Candidates[0];
            assignment.Model.SelectedCandidate=new(validCandidate.Source with {Outcome="Unknown"});await Capture(assignment,"19-invalid-response");
            assignment.Model.SelectedCandidate=assignment.Model.Candidates[0];
            fixture.AssignOverride=()=>throw new AuthenticationApiException("Chuyến đã thay đổi.",HttpStatusCode.Conflict);
            await assignment.Model.AssignAsync();await Capture(assignment,"10-conflict");
            await assignment.Model.ReloadAsync();assignment.Model.SelectedCandidate=assignment.Model.Candidates[0];
            fixture.AssignOverride=()=>{fixture.Assigned=true;fixture.Version++;throw new AuthenticationApiException("Chưa xác định kết quả ghi.",isTimeout:true){OutcomeUnknown=true};};
            await assignment.Model.AssignAsync();await Capture(assignment,"11-unknown");
            fixture.AssignOverride=null;await assignment.Model.ReloadAsync();scroll.ScrollToEnd();await Capture(assignment,"12-readback-history");
            assignment.Close();await list.Model.ReloadAsync();await Capture(main,"13-assigned-list");
            var detail=new TripDetailWindow(fixture,1,true){Owner=main,Width=1050,Height=740};detail.Show();
            await Ready(()=>detail.DataContext is not null);await Capture(detail,"14-detail");
            ((TabItem)detail.FindName("OperationsTab")).IsSelected=true;await Capture(detail,"15-detail-plan-history");detail.Close();
            var closeDetail=new TripDetailWindow(fixture,5,true){Owner=main,Width=1080,Height=740};closeDetail.Show();
            var tabs=(TabControl)((TabItem)closeDetail.FindName("OperationsTab")).Parent;
            tabs.Items.OfType<TabItem>().Single(t=>t.Content is TripCompletionPanel).IsSelected=true;
            await Task.Delay(200);await Capture(closeDetail,"LOG33-trip-completion");closeDetail.Close();
            var redelivery=new RedeliveryView(fixture);var sourceWindow=new Window{Title="LOG-33 · Quản lý giao bổ sung · Fixture",Owner=main,Width=1280,Height=800,Content=redelivery};sourceWindow.Show();await Task.Delay(200);
            var sourceGrid=RedeliveryWorkflowTests.All<DataGrid>(redelivery).Single();sourceGrid.SelectedIndex=0;
            await Capture(sourceWindow,"LOG33-redelivery");sourceWindow.Close();
            var legacy=new TripDetailWindow(fixture,2,true){Owner=main,Width=1050,Height=740};legacy.Show();
            await Ready(()=>legacy.DataContext is not null);await Capture(legacy,"16-legacy");legacy.Close();main.Close();
        },90);
    }
    // WPF can dispatch Startup even when the test drives Dispatcher directly. Never run the production config/auth startup.
    private sealed class PreviewApp : App
    { protected override void OnStartup(StartupEventArgs e) { } }
    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            =>Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }
}
