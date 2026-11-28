using System.Reflection;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Tests;

public sealed class AssignedTripReplanTests
{
    [Fact]
    public void PanelRequiresPreviewAndPreservesConcurrencyBasisThroughSaveAndUnknownOutcome()
    {
        Exception? failure=null;
        var thread=new Thread(()=>{
            try {
                var api=new ReplanClient();
                var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.AssignedTripReplanPanel")!;
                var panel=(ScrollViewer)Activator.CreateInstance(type,BindingFlags.NonPublic|BindingFlags.Instance,null,[api,31L],null)!;
                T Field<T>(string name)=>(T)type.GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(panel)!;
                var day=Field<DatePicker>("day");var hour=Field<TextBox>("hour");
                var preview=Field<Button>("previewButton");var save=Field<Button>("saveButton");var message=Field<TextBlock>("feedback");
                Assert.False(save.IsEnabled);day.SelectedDate=new DateTime(2030,1,7);hour.Text="09";
                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.True(save.IsEnabled);
                hour.Text="10";Assert.False(save.IsEnabled);
                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1,api.Saves);Assert.Equal(7,api.Saved!.RowVersion);Assert.Equal(71,api.Saved.AssignmentId);
                Assert.Equal("manifest",api.Saved.Basis);Assert.Equal("fingerprint",api.Saved.PreviewBasis);Assert.NotEqual(Guid.Empty,api.Saved.CommandId);
                Assert.Equal(TimeSpan.FromHours(7),api.Saved.StartAt.Offset);Assert.Equal(10,api.Saved.StartAt.Hour);
                Assert.False(save.IsEnabled);Assert.Contains("Đã lưu",message.Text);
                api.Unknown=true;preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2,api.Saves);Assert.False(save.IsEnabled);Assert.Contains("đối chiếu backend",message.Text);
                api.Eligible=false;preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.False(save.IsEnabled);
                Assert.Contains("còn bàn giao",message.Text);
            }catch(Exception e){failure=e;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ReplanClient:ITripApiClient
    {
        public bool Unknown,Eligible=true;public int Saves;public AssignedReplanInput? Saved;
        private PlanningResult Plan(DateTimeOffset start)=>new("Calculated","manifest",[],[],[],"fixture",600,2400,1800,start,start.AddMinutes(50),start.AddMinutes(80),null,null);
        public Task<AssignedReplanPreview> PreviewAssignedPlanAsync(long id,PlanningInput input,CancellationToken token=default)
            =>Task.FromResult(new AssignedReplanPreview(7,71,Plan(input.StartAt!.Value),new(8,"DRV-8","Fixture",1,"Xe",Eligible?"Eligible":"InsufficientData",
                Eligible?[]:[new("CompanyWorkUnresolved","Chuyến trước còn bàn giao")],1,[]),"fingerprint"));
        public Task<PlanningResult> ReplanAssignedAsync(long id,AssignedReplanInput input,CancellationToken token=default)
        {Saved=input;Saves++;return Unknown?Task.FromException<PlanningResult>(new AuthenticationApiException("Mất phản hồi"){OutcomeUnknown=true}):Task.FromResult(Plan(input.StartAt));}
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    }
    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void ReplanInputKeepsVietnamWallTimeIndependentlyOfPickerKind(DateTimeKind kind)
    {
        var method=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.AssignedTripReplanPanel")!
            .GetMethod("TryReadStart",BindingFlags.NonPublic|BindingFlags.Static)!;
        object?[] args=[new DateTime(2030,1,7,0,0,0,kind),"11","15",null];
        Assert.Equal(true,method.Invoke(null,args));
        var result=Assert.IsType<DateTimeOffset>(args[3]);
        Assert.Equal(new DateTime(2030,1,7,11,15,0),result.DateTime);
        Assert.Equal(TimeSpan.FromHours(7),result.Offset);
        Assert.Equal(new DateTime(2030,1,7,4,15,0,DateTimeKind.Utc),result.UtcDateTime);
        foreach(var (h,m) in new[]{("24","00"),("11","60"),("-1","10"),("","00")})
            Assert.Equal(false,method.Invoke(null,[args[0],h,m,null]));
    }
}
