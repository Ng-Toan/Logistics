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

    [Fact]
    public void Chip_selection_reconciles_conflicting_detail_filters_and_selects_existing_row() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new ScheduleView(new ScheduleClient(), new DriverClient());
        var window = new Window { Content = view, Width = 1400, Height = 860, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await Idle();

            var detailSearch = (FluentSearchBox)view.FindName("DetailSearchBox");
            detailSearch.Text = "Tài xế 1";
            Click((Button)view.FindName("SearchDetailButton"));

            var grid = (DataGrid)view.FindName("EntryGrid");
            Assert.Single(grid.Items.Cast<object>());

            var weekGrid = (Grid)view.FindName("WeekGrid");
            var chipForDriver2 = FindChipButtons(weekGrid)
                .Single(b => b.Tag is WorkScheduleEntryResponse entry && entry.Id == 2);
            Click(chipForDriver2);
            await Idle();

            Assert.Equal(string.Empty, detailSearch.Text);
            Assert.Equal(2, grid.Items.Count);
            Assert.NotNull(grid.SelectedItem);
            Assert.Contains("DRV000002", grid.SelectedItem!.ToString());
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Heavy_vehicle_dialog_auto_selects_night_blocks_morning_allows_leave_and_clears_on_light_switch() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var light = Driver(10) with { VehicleTypeMaxWeightKg = 1500m };
        var heavy = new DriverListItemResponse(
            11, "DRV000011", "Tài xế Xe Nặng", "0901234568", "heavy@example.invalid",
            "999888777666", DateOnly.MaxValue, "ACTIVE", 2, "TRUCK_2_5T", "Xe tải 2.5 tấn",
            "heavy@example.invalid", "ACTIVE", false, null, false)
        {
            VehicleTypeMaxWeightKg = 2500m
        };

        var dialog = new ScheduleEntryDialog(
            [light, heavy],
            new DateOnly(2099, 1, 5),
            existing: null,
            requireShift: false,
            prefillDate: new DateOnly(2099, 1, 7),
            prefillShift: "MORNING");
        Assert.True(Modal(dialog, () =>
        {
            var picker = (ComboBox)dialog.FindName("ScheduleDriverBox");
            var shift = (ComboBox)dialog.FindName("ShiftBox");
            var startDate = (DatePicker)dialog.FindName("StartDateBox");
            var kind = (ComboBox)dialog.FindName("EntryKindBox");
            var notice = (Border)dialog.FindName("HeavyVehicleNotice");
            var error = (TextBlock)dialog.FindName("FormError");

            // Prefill applies on new entry, picking the compatible light driver first.
            Assert.Equal(new DateTime(2099, 1, 7), startDate.SelectedDate);
            Assert.Contains("DRV000010", picker.SelectedItem!.ToString());
            Assert.Contains("Ca sáng", shift.SelectedItem!.ToString());
            Assert.Equal(Visibility.Collapsed, notice.Visibility);

            // Selecting heavy driver auto-selects NIGHT and shows guidance.
            picker.SelectedItem = picker.Items.Cast<object>().Single(x => x.ToString()!.Contains("DRV000011"));
            Assert.Contains("Ca tối", shift.SelectedItem!.ToString());
            Assert.Equal(Visibility.Visible, notice.Visibility);

            // Explicitly choosing MORNING blocks Save.
            shift.SelectedIndex = 0;
            Click((Button)dialog.FindName("SaveScheduleButton"));
            Assert.Null(dialog.Result);
            Assert.Contains("2,5 tấn", error.Text);

            // Switching heavy -> light clears warning and allows morning shift.
            picker.SelectedItem = picker.Items.Cast<object>().Single(x => x.ToString()!.Contains("DRV000010"));
            Assert.Equal(Visibility.Collapsed, notice.Visibility);

            // Switching back to heavy + LEAVE hides warning and allows saving LEAVE.
            picker.SelectedItem = picker.Items.Cast<object>().Single(x => x.ToString()!.Contains("DRV000011"));
            kind.SelectedIndex = 1; // LEAVE
            Assert.Equal(Visibility.Collapsed, notice.Visibility);
            Click((Button)dialog.FindName("SaveScheduleButton"));
        }));
        Assert.NotNull(dialog.Result);
        Assert.Equal("LEAVE", dialog.Result!.EntryType);

        await Task.CompletedTask;
    });

    [Fact]
    public void Legacy_invalid_heavy_entry_ignores_prefill_preserves_initial_shift_and_blocks_save_until_fixed() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var heavy = new DriverListItemResponse(
            11, "DRV000011", "Tài xế Xe Nặng", "0901234568", "heavy@example.invalid",
            "999888777666", DateOnly.MaxValue, "ACTIVE", 2, "TRUCK_2_5T", "Xe tải 2.5 tấn",
            "heavy@example.invalid", "ACTIVE", false, null, false)
        {
            VehicleTypeMaxWeightKg = 2500m
        };
        var start = new DateTimeOffset(new DateOnly(2099, 1, 6).ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
        var legacyMorning = new WorkScheduleEntryResponse(
            55, 11, "DRV000011", "Tài xế Xe Nặng", "SHIFT", "MORNING", start, start.AddHours(8), "Legacy", 1)
        {
            VehicleTypeCode = "TRUCK_2_5T",
            VehicleTypeName = "Xe tải 2.5 tấn",
            VehicleTypeMaxWeightKg = 2500m
        };

        var dialog = new ScheduleEntryDialog(
            [heavy],
            new DateOnly(2099, 1, 5),
            existing: legacyMorning,
            requireShift: false,
            prefillDate: new DateOnly(2099, 1, 9),
            prefillShift: "NIGHT");
        Assert.True(Modal(dialog, () =>
        {
            var startDate = (DatePicker)dialog.FindName("StartDateBox");
            var shift = (ComboBox)dialog.FindName("ShiftBox");
            var notice = (Border)dialog.FindName("HeavyVehicleNotice");

            // Existing entry ignores prefill and preserves legacy MORNING so user can inspect & fix it.
            Assert.Equal(new DateTime(2099, 1, 6), startDate.SelectedDate);
            Assert.Contains("Ca sáng", shift.SelectedItem!.ToString());
            Assert.Equal(Visibility.Visible, notice.Visibility);

            Click((Button)dialog.FindName("SaveScheduleButton"));
            Assert.Null(dialog.Result);

            // Fixing to NIGHT allows saving.
            shift.SelectedIndex = 2;
            Click((Button)dialog.FindName("SaveScheduleButton"));
        }));
        Assert.NotNull(dialog.Result);
        Assert.Equal("NIGHT", dialog.Result!.ShiftType);

        await Task.CompletedTask;
    });

    private sealed class GatedScheduleClient(Func<DateOnly, Task<WorkScheduleWeekResponse>> getWeek) : IWorkScheduleApiClient
    {
        public int Writes;
        public Task<WorkScheduleWeekResponse> GetWeekAsync(DateOnly date, CancellationToken ct = default) => getWeek(date);
        public Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest r, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<WorkScheduleWeekResponse> AddEntryAsync(long id, AddWorkScheduleEntryRequest r, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<WorkScheduleWeekResponse> UpdateEntryAsync(long id, long entry, UpdateWorkScheduleEntryRequest r, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<WorkScheduleWeekResponse> DeleteEntryAsync(long id, long entry, DeleteWorkScheduleEntryRequest r, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<WorkScheduleWeekResponse> PublishAsync(long id, long rv, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
        public Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest r, CancellationToken ct = default) { Writes++; throw new NotSupportedException(); }
    }

    private sealed class GatedDriverClient(TaskCompletionSource<IReadOnlyList<DriverListItemResponse>> gate) : IDriverApiClient
    {
        public int Calls;
        public Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(CancellationToken ct = default)
        {
            Calls++;
            return gate.Task;
        }
        public Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverDetailResponse> GetDriverAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverCreatedResponse> CreateAsync(CreateDriverRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverDetailResponse> UpdateAsync(long id, UpdateDriverRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverAccountActionResponse> LockAsync(long id, LockDriverAccountRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverAccountActionResponse> UnlockAsync(long id, UnlockDriverAccountRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public void Unloaded_or_busy_schedule_ignores_quick_add_and_duplicate_chip_double_click() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var loadTcs = new TaskCompletionSource<WorkScheduleWeekResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduleClient = new GatedScheduleClient(_ => loadTcs.Task);
        var driverGate = new TaskCompletionSource<IReadOnlyList<DriverListItemResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var driverClient = new GatedDriverClient(driverGate);

        var view = new ScheduleView(scheduleClient, driverClient);
        var window = new Window { Content = view, Width = 1400, Height = 860, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await Idle();

            // While week is still loading, quick-add buttons must not appear and Add/Edit stay disabled.
            var weekGrid = (Grid)view.FindName("WeekGrid");
            Assert.Empty(FindQuickAddButtons(weekGrid));
            Assert.False(((Button)view.FindName("AddButton")).IsEnabled);

            // Use the view's own active weekStart (Saturday morning is future on Mon-Fri; advance via NextWeek if run on weekend).
            var weekField = typeof(ScheduleView).GetField("_weekStart", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var currentWeekStart = (DateOnly)weekField.GetValue(view)!;
            var futureEntryStart = new DateTimeOffset(currentWeekStart.AddDays(5).ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
            if (futureEntryStart <= DateTimeOffset.UtcNow)
            {
                // Complete initial load with empty week, then switch to next week cleanly.
                var nextWeekTcs = new TaskCompletionSource<WorkScheduleWeekResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                loadTcs.SetResult(new WorkScheduleWeekResponse(currentWeekStart, currentWeekStart.AddDays(6), null, []));
                await Idle();
                currentWeekStart = currentWeekStart.AddDays(7);
                futureEntryStart = new DateTimeOffset(currentWeekStart.AddDays(1).ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
                loadTcs = nextWeekTcs;
                Click((Button)view.FindName("NextWeekButton"));
                await Idle();
            }

            var entry = new WorkScheduleEntryResponse(1, 1, "DRV000001", "Tài xế 1", "SHIFT", "MORNING", futureEntryStart, futureEntryStart.AddHours(8), null, 1);

            // Calling double-click before load finishes must do nothing.
            await view.HandleChipDoubleClickAsync(entry);
            Assert.Equal(0, driverClient.Calls);

            // Complete load: chip & quick-add buttons appear on open future cells.
            loadTcs.SetResult(new WorkScheduleWeekResponse(
                currentWeekStart,
                currentWeekStart.AddDays(6),
                new(1, "SCH-FUT", "DRAFT", null, 1),
                [entry]));
            await Idle();

            Assert.NotEmpty(FindQuickAddButtons(weekGrid));
            Assert.Single(FindChipButtons(weekGrid));

            // Fire two back-to-back double-clicks while the first driver lookup is still pending.
            var firstEdit = view.HandleChipDoubleClickAsync(entry);
            var secondEdit = view.HandleChipDoubleClickAsync(entry);
            await Idle();

            // Busy guard guarantees only 1 driver lookup starts and 0 writes happen.
            Assert.Equal(1, driverClient.Calls);
            Assert.Equal(0, scheduleClient.Writes);

            // Unload before releasing pending lookup; allow Unloaded to run so stale result cannot open dialog.
            window.Close();
            await Idle();
            driverGate.TrySetResult(Drivers);
            await Task.WhenAll(firstEdit, secondEdit);
            Assert.Equal(0, scheduleClient.Writes);
        }
        finally
        {
            if (window.IsVisible)
            {
                window.Close();
            }
        }
    });

    [Fact]
    public void Quick_add_buttons_reappear_immediately_after_successful_write_operation() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var weekField = typeof(ScheduleView).GetField("_weekStart", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var runOp = typeof(ScheduleView).GetMethod("RunOperationAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var writeAsync = typeof(ScheduleView).GetMethod("WriteAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var view = new ScheduleView(new ScheduleClient(), new DriverClient());
        var window = new Window { Content = view, Width = 1400, Height = 860, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await Idle();

            var weekStart = (DateOnly)weekField.GetValue(view)!;
            var futureStart = new DateTimeOffset(weekStart.AddDays(5).ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
            if (futureStart <= DateTimeOffset.UtcNow)
            {
                weekStart = weekStart.AddDays(7);
                futureStart = new DateTimeOffset(weekStart.AddDays(1).ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
                Click((Button)view.FindName("NextWeekButton"));
                await Idle();
            }

            var updated = new WorkScheduleWeekResponse(
                weekStart,
                weekStart.AddDays(6),
                new(1, "SCH1", "DRAFT", null, 2),
                [new WorkScheduleEntryResponse(10, 1, "DRV000001", "Tài xế 1", "SHIFT", "MORNING", futureStart, futureStart.AddHours(8), null, 1)]);

            Func<Func<bool>, Task> mutation = current =>
                (Task)writeAsync.Invoke(view, [new Func<Task<WorkScheduleWeekResponse>>(() => Task.FromResult(updated)), current])!;
            await (Task)runOp.Invoke(view, [mutation])!;
            await Idle();

            var weekGrid = (Grid)view.FindName("WeekGrid");
            Assert.NotEmpty(FindQuickAddButtons(weekGrid));
            Assert.Single(FindChipButtons(weekGrid));
        }
        finally
        {
            window.Close();
        }
    });

    private static IEnumerable<Button> FindQuickAddButtons(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button button && button.Content?.ToString() == "+ Thêm")
            {
                yield return button;
            }

            foreach (var nested in FindQuickAddButtons(child))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<Button> FindChipButtons(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button button && button.Tag is WorkScheduleEntryResponse)
            {
                yield return button;
            }

            foreach (var nested in FindChipButtons(child))
            {
                yield return nested;
            }
        }
    }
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
