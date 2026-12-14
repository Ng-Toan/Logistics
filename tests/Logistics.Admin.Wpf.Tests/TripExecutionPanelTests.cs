using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripExecutionPanelTests
{
    [Fact]
    public void HistoricalDepotSourcePanelDisplaysBackendReasonWithoutReturnActions()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        const string reason="Chuyến cũ này không còn là nguồn bắt đầu về Kho. Hãy tải lại công việc hiện hành.";
        var api=new Client {DepotView=true,ReturnBlock=reason};
        var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
        var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,false,(Func<bool>)(()=>false)],null)!;
        var window=new Window {Content=panel,Width=900,Height=650};window.Show();
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Contains(reason,string.Join("\n",Descendants<TextBlock>(panel).Select(x=>x.Text)));
            Assert.DoesNotContain(Descendants<Button>(panel),x=>Equals(x.Content,"Bắt đầu về Kho")||Equals(x.Content,"Đã về Kho"));
        }
        finally {window.Close();((IDisposable)panel).Dispose();}
    });
    [Fact]
    public void DepotReturnPanelSeparatesEstimatedAndActualTimesAndRendersRealControls()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client { DepotView=true };
        var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
        var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,false,(Func<bool>)(()=>false)],null)!;
        var window=new Window { Content=panel,Width=1000,Height=650,Background=Brushes.White,Title="LOG-31 · Depot return · Synthetic fixture" };
        window.Show();
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var text=string.Join("\n",Descendants<TextBlock>(panel).Select(t=>t.Text));
            Assert.Contains("Về Kho",text);
            string Value(string label)
            {
                var caption=Descendants<TextBlock>(panel).Single(t=>t.Text==label);var row=Grid.GetRow(caption);var grid=Assert.IsType<Grid>(caption.Parent);
                return grid.Children.OfType<TextBlock>().Single(t=>Grid.GetRow(t)==row&&Grid.GetColumn(t)==1).Text;
            }
            Assert.Equal("27/11/2026 09:40:00",Value("Dự kiến tới"));Assert.Equal("—",Value("Đã về thực tế"));
            Assert.DoesNotContain(Descendants<Button>(panel),b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
            var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(1000,650,96,96,PixelFormats.Pbgra32);
            var background=new DrawingVisual();using(var drawing=background.RenderOpen())drawing.DrawRectangle(Brushes.White,null,new Rect(0,0,1000,650));
            bitmap.Render(background);bitmap.Render(panel);
            var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var directory=System.IO.Path.Combine(AppContext.BaseDirectory,"log31-depot-ui");System.IO.Directory.CreateDirectory(directory);
            using var stream=System.IO.File.Create(System.IO.Path.Combine(directory,"wpf-depot-return-fixture.png"));encoder.Save(stream);
        }
        finally {window.Close();((IDisposable)panel).Dispose();}
    });
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarehouseConfirmationUsesActualQuantityAndKeepsStaffReadOnly(bool admin)
    {
        Exception? error=null;
        var thread=new Thread(()=>
        {
            try
            {
                var api=new Client();
                var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
                var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,admin,(Func<bool>)(()=>true)],null)!;
                var window=new Window{Content=panel};window.Show();
                try
                {
                    Assert.Equal(1,api.Reads);
                    var confirm=Descendants<Button>(panel).SingleOrDefault(b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
                    if(!admin){Assert.Null(confirm);Assert.Equal(0,api.Confirms);return;}
                    Assert.NotNull(confirm);
                    var input=Descendants<TextBox>(panel).Single();input.Text="19";confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(0,api.Confirms);
                    input.Text="20";confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(1,api.Confirms);
                    Assert.Equal(20,api.Input!.Items.Single().Quantity);Assert.NotEqual(Guid.Empty,api.Input.CommandId);
                    Assert.DoesNotContain(Descendants<Button>(panel),b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
                }
                finally{window.Close();((IDisposable)panel).Dispose();}
            }
            catch(Exception ex){error=ex;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if(error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T item)yield return item;foreach(var sub in Descendants<T>(child))yield return sub;}
    }
    private sealed class Client:ITripApiClient
    {
        public bool DepotView;
        public string? ReturnBlock;
        public int Reads,Confirms;public HandoverInput? Input;
        private static ExecutionProgress Progress(bool confirmed=false)=>new(31,"TRIP-000031","Fixture","AwaitingReconciliation",3,null,null,
            DateTimeOffset.UtcNow.AddHours(-2),DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow,[],
            new(1,confirmed?"Confirmed":"HandedOver","Synthetic company",10,106,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,confirmed?DateTimeOffset.UtcNow:null,[new(1,20,0,"undelivered")],[]),"Synthetic company",10,106,"fixture",false,false,null);
        public Task<ExecutionProgress> ExecutionAsync(long id,CancellationToken token=default){Reads++;return Task.FromResult(DepotView ? Progress() with {
            DepartedAt=DateTimeOffset.Parse("2026-11-27T08:00:00+07:00"),CustomerCompletedAt=DateTimeOffset.Parse("2026-11-27T08:40:00+07:00"),WorkCompletedAt=DateTimeOffset.Parse("2026-11-27T08:50:00+07:00"),
            Handover=null,DepotReturn=ReturnBlock is not null ? new("Synthetic depot",null,null,null,false,false,ReturnBlock) : new("502 Đ. Tô Ngọc Vân, Tam Bình, Hồ Chí Minh, Việt Nam.",
                DateTimeOffset.Parse("2026-11-27T09:00:00+07:00"),DateTimeOffset.Parse("2026-11-27T09:40:00+07:00"),null,false,true,null)
        } : Progress());}
        public Task<ExecutionProgress> ConfirmHandoverAsync(long id,HandoverInput input,CancellationToken token=default){Confirms++;Input=input;return Task.FromResult(Progress(true));}
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    }
}
