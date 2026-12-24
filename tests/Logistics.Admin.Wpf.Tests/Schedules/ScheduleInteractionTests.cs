using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Schedules;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class ScheduleInteractionTests
{
    private static DriverListItemResponse Driver(long id,string account="ACTIVE",string employment="ACTIVE") =>
        new(id,$"DRV{id:D6}","Tài xế "+id,"0901234567","driver@example.invalid","123456789012",DateOnly.MaxValue,employment,1,"TRUCK","Tải nhẹ","driver@example.invalid",account,false,null,false);
    private static readonly DriverListItemResponse[] Drivers=[Driver(1),Driver(2,"LOCKED"),Driver(3,"ACTIVE","TERMINATED"),Driver(4,"ACTIVE","ON_LEAVE")];
    private sealed class DriverClient : IDriverApiClient
    {
        public Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<DriverListItemResponse>>(Drivers);
        public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypesAsync(CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<DriverDetailResponse> GetDriverAsync(long id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<DriverCreatedResponse> CreateAsync(CreateDriverRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<DriverDetailResponse> UpdateAsync(long id,UpdateDriverRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<DriverAccountActionResponse> LockAsync(long id,LockDriverAccountRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<DriverAccountActionResponse> UnlockAsync(long id,UnlockDriverAccountRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
    }
    private sealed class ScheduleClient : IWorkScheduleApiClient
    {
        public Task<WorkScheduleWeekResponse> GetWeekAsync(DateOnly date,CancellationToken ct=default)
        {
            var start=new DateTimeOffset(date.ToDateTime(new TimeOnly(6,0)),TimeSpan.FromHours(7));
            return Task.FromResult(new WorkScheduleWeekResponse(date,date.AddDays(6),new(1,"SCH1","DRAFT",null,1),
                Drivers.Take(2).Select(d=>new WorkScheduleEntryResponse(d.Id,d.Id,d.DriverCode,d.FullName,"SHIFT","MORNING",start,start.AddHours(8),null,1)).ToArray()));
        }
        public Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<WorkScheduleWeekResponse> AddEntryAsync(long id,AddWorkScheduleEntryRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<WorkScheduleWeekResponse> UpdateEntryAsync(long id,long entry,UpdateWorkScheduleEntryRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<WorkScheduleWeekResponse> DeleteEntryAsync(long id,long entry,DeleteWorkScheduleEntryRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<WorkScheduleWeekResponse> PublishAsync(long id,long rv,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
    }
    private static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    private static string[] Labels(ComboBox box)=>box.Items.Cast<object>().Select(x=>x.ToString()!).ToArray();
    private static bool? Modal(Window window,Action fill)
    {
        Exception? failure=null;window.Opacity=0;window.ShowInTaskbar=false;window.ShowActivated=false;
        window.Loaded+=(_,_)=>window.Dispatcher.BeginInvoke(new Action(()=>
        {
            try{fill();}catch(Exception ex){failure=ex;}finally{if(window.IsVisible)window.Close();}
        }),DispatcherPriority.ApplicationIdle);
        var result=window.ShowDialog();if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();return result;
    }
    [Fact]public void Search_button_enter_and_clear_filter_both_week_and_details()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var view=new ScheduleView(new ScheduleClient(),new DriverClient());
        var window=new Window{Content=view,Width=1500,Height=900,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();
            var grid=(DataGrid)view.FindName("EntryGrid");var search=(FluentSearchBox)view.FindName("SearchBox");var find=(Button)view.FindName("SearchScheduleButton");
            Assert.Equal(36, find.ActualHeight);
            Assert.Equal(search.ActualHeight, find.ActualHeight);
            Assert.Equal(36, ((Button)view.FindName("SearchDetailButton")).Height);
            Assert.Equal(2,grid.Items.Count);Assert.False(find.IsEnabled);
            search.Text="DRV000002";Assert.True(find.IsEnabled);Assert.Equal(2,grid.Items.Count);Click(find);Assert.Single(grid.Items.Cast<object>());
            // A locked driver's existing entry remains searchable.
            Assert.Contains("DRV000002",grid.Items[0].ToString());
            search.Text="không tồn tại";search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,0,Key.Enter){RoutedEvent=Keyboard.KeyDownEvent});
            Assert.Empty(grid.Items.Cast<object>());Assert.Contains("Không tìm thấy",((TextBlock)view.FindName("InfoText")).Text);
            search.Text="";Assert.Equal(2,grid.Items.Count);Assert.False(find.IsEnabled);
            var detail=(FluentSearchBox)view.FindName("DetailSearchBox");detail.Text="Tài xế 1";Click((Button)view.FindName("SearchDetailButton"));Assert.Single(grid.Items.Cast<object>());
            detail.Text="";Assert.Equal(2,grid.Items.Count);
            var filter=(ComboBox)view.FindName("DriverFilterBox");filter.SelectedIndex=2;Assert.Single(grid.Items.Cast<object>());
        }
        finally{window.Close();}
    });

    [Fact]
    public void Schedule_forwards_wheel_to_page_and_keeps_horizontal_week_navigation() =>
        TripPlanningWorkflowTests.Sta(async () =>
        {
            var view = new ScheduleView(new ScheduleClient(), new DriverClient());
            var window = new Window
            {
                Content = view, Width = 950, Height = 540,
                Opacity = 0, ShowInTaskbar = false, ShowActivated = false
            };
            try
            {
                window.Show();
                await Idle();
                var page = (ScrollViewer)view.FindName("PageScroll");
                var week = (ScrollViewer)view.FindName("WeekScroll");
                var grid = (DataGrid)view.FindName("EntryGrid");
                Assert.True(page.ScrollableHeight > 0);
                Assert.True(week.ScrollableWidth > 0);
                Assert.Equal(260, grid.Height);
                Assert.True(NestedScrollBehavior.GetForwardWheel(grid));
                week.ScrollToHorizontalOffset(60);
                await Idle();
                var horizontalOffset = week.HorizontalOffset;
                Assert.True(horizontalOffset > 0);

                foreach (var inner in new UIElement[] { week, grid })
                {
                    page.ScrollToTop();
                    await Idle();
                    var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    {
                        RoutedEvent = Mouse.PreviewMouseWheelEvent
                    };
                    inner.RaiseEvent(wheel);
                    await Idle();
                    Assert.True(wheel.Handled);
                    Assert.True(page.VerticalOffset > 0);
                    Assert.Equal(horizontalOffset, week.HorizontalOffset);
                }
            }
            finally { window.Close(); }
        });

    [Fact]public void Shift_picker_excludes_locked_accounts_but_leave_preserves_them()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var dialog=new ScheduleEntryDialog(Drivers,new DateOnly(2099,1,5));
        var picker=(ComboBox)dialog.FindName("ScheduleDriverBox");var kind=(ComboBox)dialog.FindName("EntryKindBox");
        Assert.Single(Labels(picker));Assert.Contains("DRV000001",Labels(picker)[0]);
        kind.SelectedIndex=1;Assert.Equal(3,picker.Items.Count);Assert.Contains(Labels(picker),x=>x.Contains("DRV000002")&&x.Contains("Đã khóa"));
        picker.SelectedItem=picker.Items.Cast<object>().Single(x=>x.ToString()!.Contains("DRV000002"));
        kind.SelectedIndex=0;Assert.Null(picker.SelectedItem);Assert.Single(Labels(picker));
        Assert.Same(dialog.FindResource("QuoteStatusSelector"),picker.Style);
        dialog.Close();await Task.CompletedTask;
    });

    [Fact]public void Holiday_requires_letters_and_has_consistent_controls()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var dialog=new HolidayDayOffDialog(Drivers,new DateOnly(2099,1,5));
        try
        {
            var input=(TextBox)dialog.FindName("HolidayNameBox");var save=(Button)dialog.FindName("SaveScheduleButton");
            input.Text="123123";Click(save);Assert.Null(dialog.Result);Assert.Contains("chữ cái",((TextBlock)dialog.FindName("FormError")).Text);
            input.Text="Nghỉ lễ 30/4";Assert.Equal(Visibility.Collapsed,((TextBlock)dialog.FindName("FormError")).Visibility);
            Assert.Equal("vi-VN",dialog.Language.IetfLanguageTag,ignoreCase:true);Assert.Equal(SizeToContent.Height,dialog.SizeToContent);
            Assert.Same(dialog.FindResource("WorkspacePrimaryButton"),save.Style);
            var picker=(ComboBox)dialog.FindName("HolidayDriverBox");Assert.Equal(3,picker.Items.Count);Assert.Contains(Labels(picker),x=>x.Contains("Đã khóa"));
            ((CheckBox)dialog.FindName("AllDriversBox")).IsChecked=true;Assert.False(picker.IsEnabled);
        }
        finally{dialog.Close();}await Task.CompletedTask;
    });

    [Fact]public void Holiday_and_leave_save_valid_payloads_for_locked_driver_without_creating_shift()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var holiday=new HolidayDayOffDialog(Drivers,new DateOnly(2099,1,5));
        Assert.True(Modal(holiday,()=>
        {
            ((TextBox)holiday.FindName("HolidayNameBox")).Text="Nghỉ lễ 30/4";
            var picker=(ComboBox)holiday.FindName("HolidayDriverBox");picker.SelectedItem=picker.Items.Cast<object>().Single(x=>x.ToString()!.Contains("DRV000002"));
            Click((Button)holiday.FindName("SaveScheduleButton"));
        }));
        Assert.Equal(2,holiday.Result!.DriverId);Assert.Equal("Nghỉ lễ 30/4",holiday.Result.HolidayName);
        var leave=new ScheduleEntryDialog(Drivers,new DateOnly(2099,1,5));
        Assert.True(Modal(leave,()=>
        {
            ((ComboBox)leave.FindName("EntryKindBox")).SelectedIndex=1;
            var picker=(ComboBox)leave.FindName("ScheduleDriverBox");picker.SelectedItem=picker.Items.Cast<object>().Single(x=>x.ToString()!.Contains("DRV000002"));
            Click((Button)leave.FindName("SaveScheduleButton"));
        }));
        Assert.Equal(2,leave.Result!.DriverId);Assert.Equal("LEAVE",leave.Result.EntryType);await Task.CompletedTask;
    });
}

public sealed class ScheduleOperationStateTests
{
    [Fact]
    public async Task PendingDriverLookupExcludesSecondOperationAndRejectsResultAfterNavigationAway()
    {
        var state = new ScheduleOperationState();
        var drivers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        Assert.True(state.TryBegin(out var operation));
        async Task OpenDialogAsync()
        {
            await drivers.Task;
            if (state.IsCurrent(operation)) opened = true;
        }
        var pending = OpenDialogAsync();
        Assert.False(state.TryBegin(out _));
        state.Invalidate(); // Unloaded while driver request is in flight.
        drivers.SetResult();
        await pending;
        Assert.False(opened);
        Assert.True(state.IsBusy); // Still excludes writes until the pending operation completes.
        state.End();
        Assert.True(state.TryBegin(out var next));
        Assert.True(state.IsCurrent(next));
        Assert.False(state.IsCurrent(operation));
    }

    [Fact]
    public async Task EarlierLoadCannotOverwriteWriteAndLateWriteCannotOverwriteNewContext()
    {
        var state = new ScheduleOperationState();
        var load = state.Invalidate();
        Assert.True(state.TryBegin(out var write));
        Assert.False(state.IsCurrent(load));
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visible = "week B";
        async Task ApplyAsync()
        {
            var result = await reply.Task;
            if (state.IsCurrent(write)) visible = result;
        }
        var pending = ApplyAsync();
        state.Invalidate();
        reply.SetResult("week A");
        await pending;
        state.End();
        Assert.Equal("week B", visible);
        Assert.False(state.IsBusy);
    }
}
