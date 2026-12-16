using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;
using System.ComponentModel;
using System.Net.Http;
using System.Net;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripLifecycleRegressionTests
{
    private static Task Idle()=>RedeliveryWorkflowTests.Idle();
    private static string Text(DependencyObject root)=>string.Join("\n",RedeliveryWorkflowTests.All<TextBlock>(root).Select(t=>t.Text));
    private static void Click(DependencyObject root,string label)=>RedeliveryWorkflowTests.Click(root,label);
    private static Button Button(DependencyObject root,string label)=>RedeliveryWorkflowTests.Button(root,label);
    private static TaskCompletionSource<T> Gate<T>()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> predicate)
    {
        var deadline=DateTime.UtcNow.AddSeconds(5);
        while(!predicate()&&DateTime.UtcNow<deadline)await Task.Delay(10);
        Assert.True(predicate(),"UI condition did not become true within five seconds.");
    }

    [Fact]
    public void CompletionRepeatedUnloadAndReloadRejectsOldResponse()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var old=Gate<TripCompletionCheck>();api.ReadCompletion=_=>old.Task;
        var panel=new TripCompletionPanel(api,30,()=>true);var owner=new Window{Content=panel};owner.Show();await Idle();
        try
        {
            Assert.Equal(1,api.CompletionReads);var oldToken=api.CompletionTokens[0];
            owner.Content=null;await Idle();panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));panel.Dispose();panel.Dispose();
            Assert.True(oldToken.IsCancellationRequested);
            api.ReadCompletion=_=>Task.FromResult(api.Check with{PerformedDriverName="Vòng đời mới",RowVersion=99});owner.Content=panel;await Idle();
            Assert.Equal(2,api.CompletionReads);Assert.NotEqual(oldToken,api.CompletionTokens[1]);
            old.SetResult(api.Check with{PerformedDriverName="Phản hồi cũ không được hiển thị"});await Until(()=>api.CompletionReads==2);await Task.Delay(20);await Idle();
            Assert.Contains("Vòng đời mới",Text(panel));Assert.DoesNotContain("Phản hồi cũ",Text(panel));
            panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));Assert.Equal(2,api.CompletionReads);
            for(var i=0;i<4;i++){owner.Content=null;await Idle();owner.Content=panel;await Idle();}
            Assert.Equal(6,api.CompletionReads);Assert.Equal(5,api.ExecutionReads);
        }
        finally{owner.Close();panel.Dispose();}
    });
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void ClosingDuringCompleteCancelsAndIgnoresLateSuccessOrFailure(bool fail)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=Gate<TripCompletionCheck>();api.WriteCompletion=_=>pending.Task;
        var panel=new TripCompletionPanel(api,30,()=>true);var owner=new Window{Content=panel};owner.Show();await Idle();
        var complete=Button(panel,"Hoàn tất chuyến");Click(panel,"Hoàn tất chuyến");complete.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Assert.Equal(1,api.CompletionWrites);Assert.Equal(7,api.LastCompletion!.RowVersion);Assert.NotEqual(Guid.Empty,api.LastCompletion.CommandId);
        var before=Text(panel);owner.Close();panel.Dispose();panel.Dispose();Assert.True(api.LastWriteToken.IsCancellationRequested);
        if(fail)pending.SetException(new AuthenticationApiException("Mất phản hồi",isTimeout:true){OutcomeUnknown=true});else pending.SetResult(api.Check with{CompletedAt=TripWorkflowFixtureApi.Start});
        await Task.Delay(20);await Idle();Assert.Equal(before,Text(panel));Assert.False(complete.IsEnabled);Assert.Equal(1,api.CompletionReads);
    });
    [Fact]
    public void ReloadWhileOldWriteIsPendingCannotResubmitComplete()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=Gate<TripCompletionCheck>();api.WriteCompletion=_=>pending.Task;
        var panel=new TripCompletionPanel(api,30,()=>true);var owner=new Window{Content=panel};owner.Show();await Idle();
        try
        {
            Click(panel,"Hoàn tất chuyến");owner.Content=null;await Idle();owner.Content=panel;await Idle();
            Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Hoàn tất chuyến"));
            pending.SetException(new AuthenticationApiException("Đã đóng lúc ghi",isTimeout:true){OutcomeUnknown=true});await Task.Delay(20);await Idle();
            Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Hoàn tất chuyến"));Assert.Equal(1,api.CompletionWrites);
            api.ReadCompletion=_=>Task.FromResult(api.Check with{CompletedAt=TripWorkflowFixtureApi.Start});Click(panel,"Tải lại kiểm tra");await Idle();Assert.Contains("Đã hoàn thành:",Text(panel));Assert.Equal(1,api.CompletionWrites);
        }
        finally{owner.Close();}
    });
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void TripDetailClosesWithCompletionTabSelectedOrUnselected(bool selected)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=new List<TaskCompletionSource<TripCompletionCheck>>();
        api.ReadCompletion=_=>{var gate=Gate<TripCompletionCheck>();pending.Add(gate);return gate.Task;};
        for(var i=0;i<3;i++)
        {
            var owner=new TripDetailWindow(api,30,true);
            var tab=RedeliveryWorkflowTests.All<TabItem>(owner).Single(t=>t.Content is TripCompletionPanel);
            if(selected)tab.IsSelected=true;else ((TabControl)tab.Parent).SelectedIndex=0;
            owner.Show();await Idle();Assert.Equal(selected,tab.IsSelected);owner.Close();
            foreach(var request in pending.Where(p=>!p.Task.IsCompleted))request.SetResult(api.Check);
            await Task.Delay(10);await Idle();
        }
        Assert.InRange(api.CompletionReads,selected?3:0,3);
        Assert.All(api.CompletionTokens,t=>Assert.True(t.IsCancellationRequested));
    });
    [Fact]
    public void CanceledWriteDoesNotBecomeRetryableJustBecauseNewReadStillShowsIncomplete()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=Gate<TripCompletionCheck>();api.WriteCompletion=_=>pending.Task;
        var panel=new TripCompletionPanel(api,30,()=>true);var owner=new Window{Content=panel};owner.Show();await Idle();
        try
        {
            Click(panel,"Hoàn tất chuyến");owner.Content=null;await Idle();pending.SetCanceled();await Task.Delay(20);
            owner.Content=panel;await Idle();Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Hoàn tất chuyến"));
            Assert.Contains("cần được xác minh",Text(panel));Click(panel,"Tải lại kiểm tra");await Idle();Assert.Equal(1,api.CompletionWrites);
            api.ReadCompletion=_=>Task.FromResult(api.Check with{CompletedAt=TripWorkflowFixtureApi.Start});Click(panel,"Tải lại kiểm tra");await Idle();Assert.Contains("Đã hoàn thành:",Text(panel));
        }
        finally{owner.Close();}
    });
    [Fact]
    public void ExecutionAndListStopAreIdempotentAndLateLoadsCannotRender()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=Gate<ExecutionProgress>();api.ReadExecution=_=>pending.Task;
        var panel=new TripExecutionPanel(api,30,true);var owner=new Window{Content=panel};owner.Show();await Idle();
        var before=Text(panel);owner.Close();panel.Dispose();panel.Dispose();
        pending.SetResult(await new TripWorkflowFixtureApi().ExecutionAsync(30));await Task.Delay(20);await Idle();Assert.Equal(before,Text(panel));
        var list=new Logistics.Admin.Wpf.ViewModels.TripListViewModel(api,true);await list.ReloadAsync();list.Dispose();list.Dispose();list.CancelLoading();
    });

    private static async Task Prepare(TripEditorWindow editor)
    {
        await Until(()=>editor.IsLoaded&&((ComboBox)editor.FindName("RequestPicker")).Items.Count>0);
        var picker=(ComboBox)editor.FindName("RequestPicker");if(picker.SelectedItem==null)picker.SelectedIndex=0;
        // The selection starts an async preview which can replace the entered dates.
        await Until(()=>((Button)editor.FindName("SaveButton")).IsEnabled);
        ((DatePicker)editor.FindName("StartDate")).SelectedDate=new DateTime(2030,1,7);
        ((DatePicker)editor.FindName("EndDate")).SelectedDate=new DateTime(2030,1,7);
        foreach(var (name,value) in new[]{("StartHour","08"),("StartMinute","00"),("EndHour","09"),("EndMinute","00")})((ComboBox)editor.FindName(name)).Text=value;
    }
    private static void Save(TripEditorWindow editor)=>((Button)editor.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    [Fact]
    public void ModelessSaveAlsoClosesWithoutDialogResultAndDeclinedConfirmationDoesNotWrite()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var editor=new TripEditorWindow(api,null);editor.ConfirmCreate=(_,_)=>false;editor.Show();await Prepare(editor);
        Save(editor);Assert.Equal(0,api.TripCreates);Assert.Null(editor.ResultTrip);Assert.False(editor.CreationOutcomeUnknown);Assert.True(editor.IsVisible);
        editor.ConfirmCreate=(_,_)=>true;Save(editor);await Idle();Assert.Equal(1,api.TripCreates);Assert.NotNull(editor.ResultTrip);Assert.False(editor.IsVisible);
    });
    private sealed class Driver : IDisposable
    {
        private readonly TaskCompletionSource<bool> completed=Gate<bool>();
        private readonly DispatcherTimer watchdog=new(){Interval=TimeSpan.FromSeconds(10)};
        private TripEditorWindow? attached;
        private RoutedEventHandler? loaded;
        internal Task Completion=>completed.Task;
        internal TripEditorWindow Attach(TripEditorWindow editor,Func<TripEditorWindow,Task> work)
        {
            Assert.Null(attached);attached=editor;
            editor.ConfirmCreate=(_,_)=>true;
            watchdog.Tick+=(_,_)=>
            {
                watchdog.Stop();completed.TrySetException(new TimeoutException("Editor driver did not finish within ten seconds."));editor.Close();
            };
            loaded=(_,_)=>
            {
                editor.Loaded-=loaded;
                editor.Dispatcher.BeginInvoke(new Action(async()=>
                {
                    try{await Prepare(editor);await work(editor);completed.TrySetResult(true);}
                    catch(OperationCanceledException e){completed.TrySetCanceled(e.CancellationToken);editor.Close();}
                    catch(Exception e){completed.TrySetException(e);editor.Close();}
                    finally{watchdog.Stop();}
                }),DispatcherPriority.Background);
            };
            editor.Loaded+=loaded;watchdog.Start();
            return editor;
        }
        internal async Task OpenAsync(Button trigger)
        {
            await Until(()=>trigger.IsLoaded&&trigger.IsEnabled);
            trigger.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await AssertPassedAsync();
        }
        internal Task AssertPassedAsync()=>completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Dispose()
        {
            watchdog.Stop();
            if(attached!=null){attached.Loaded-=loaded;if(attached.IsVisible)attached.Close();}
            completed.TrySetCanceled();
        }
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void EditorDriverWaitsForCallbackAndPropagatesFailureOrCancellation(bool canceled)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var work=Gate<bool>();var callbackEntered=Gate<bool>();using var driver=new Driver();
        var editor=driver.Attach(new TripEditorWindow(api,null),async e=>{callbackEntered.SetResult(true);await work.Task;e.Close();});
        async Task FinishWork()
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1,api.PreviewReads);Assert.False(driver.Completion.IsCompleted);
            if(canceled)work.SetCanceled();else work.SetException(new InvalidOperationException("Driver callback failure"));
        }
        var finish=FinishWork();
        try
        {
            editor.ShowDialog();await finish;
            if(canceled)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>driver.AssertPassedAsync());
            else Assert.Equal("Driver callback failure",(await Assert.ThrowsAsync<InvalidOperationException>(()=>driver.AssertPassedAsync())).Message);
            Assert.False(editor.IsVisible);Assert.Equal(0,api.TripCreates);
        }
        finally{work.TrySetCanceled();editor.Close();}
    });
    [Fact]
    public void CreateFromTripListClosesAndSelectsActualSavedTrip()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var view=new TripView(api,true);var owner=new Window{Content=view};owner.Show();using var driver=new Driver();TripEditorWindow? editor=null;
        view.EditorFactory=_=>editor=driver.Attach(new TripEditorWindow(api,null),e=>{Save(e);return Task.CompletedTask;});
        try
        {
            await driver.OpenAsync((Button)view.FindName("CreateTripButton"));
            await Until(()=>view.Model.Selected?.Source.Id==30&&!editor!.IsVisible);
            Assert.Equal(1,api.TripCreates);Assert.NotNull(editor!.ResultTrip);Assert.False(editor.IsVisible);Assert.Equal(30,view.Model.Selected!.Source.Id);Assert.Single(view.Model.Trips);
        }
        finally{owner.Close();}
    });
    [Fact]
    public void RedeliveryCallerActuallyOpensModalSavesClosesAndShowsExistingTrip()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();api.Saved=api.Saved with{Status="ReadyForDispatch"};var changed=0;using var driver=new Driver();TripEditorWindow? editor=null;
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>{changed++;return Task.CompletedTask;});record.Show();await Idle();
        record.TripEditorFactory=()=>editor=driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),e=>{Assert.Equal(record,e.Owner);Save(e);return Task.CompletedTask;});
        try
        {
            await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));
            await Until(()=>Button(record,"Mở chuyến đã có").IsEnabled&&changed==1);
            Assert.Equal(1,api.TripCreates);Assert.NotNull(editor!.ResultTrip);Assert.False(editor.IsVisible);
            Assert.Contains("TRIP-000030",Text(record));Assert.True(Button(record,"Mở chuyến đã có").IsEnabled);Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);Assert.Equal(1,changed);
            Click(record,"Tạo chuyến / lập kế hoạch");await Idle();Assert.Equal(1,api.TripCreates);
            Click(record,"Mở chuyến đã có");await Idle();Assert.Single(record.OwnedWindows.OfType<TripDetailWindow>());
        }
        finally{record.Close();}
    });
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void CancelOrXFromRedeliveryDoesNotCreateOrReturnSuccess(bool cancelButton)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();api.Saved=api.Saved with{Status="ReadyForDispatch"};using var driver=new Driver();TripEditorWindow? editor=null;
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);record.Show();await Idle();
        record.TripEditorFactory=()=>editor=driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),e=>{if(cancelButton)Click(e,"Hủy");else e.Close();return Task.CompletedTask;});
        try{await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));await Until(()=>Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);Assert.Equal(0,api.TripCreates);Assert.Null(editor!.ResultTrip);Assert.True(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);}
        finally{record.Close();}
    });
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)] [InlineData(HttpStatusCode.Conflict)]
    public void ServerRefusalKeepsEditorOpenAndDoesNotReturnSuccess(HttpStatusCode status)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi{TripCreate=(_,_)=>throw new AuthenticationApiException("Fixture từ chối",status)};using var driver=new Driver();var owner=new Window();owner.Show();
        var editor=driver.Attach(new TripEditorWindow(api,null){Owner=owner},async e=>
        {
            Save(e);await Until(()=>((TextBlock)e.FindName("ErrorText")).Text.Contains("Fixture từ chối"));Assert.True(e.IsVisible);Assert.Null(e.ResultTrip);Assert.Equal(1,api.TripCreates);Assert.Contains("Fixture từ chối",((TextBlock)e.FindName("ErrorText")).Text);Assert.Equal(new DateTime(2030,1,7),((DatePicker)e.FindName("StartDate")).SelectedDate);e.Close();
        });
        try{editor.ShowDialog();await driver.AssertPassedAsync();Assert.Null(editor.ResultTrip);}
        finally{owner.Close();}
    });
    [Fact]
    public void LostResponseAfterCommitReadsBackByRequestWithoutSecondCreate()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();api.Saved=api.Saved with{Status="ReadyForDispatch"};
        var recordReady=Gate<RedeliverySaved>();var eligible=Gate<IReadOnlyList<EligibleTripRequestResponse>>();var preview=Gate<TripCreatePreviewResponse>();
        var create=Gate<TripDetailResponse>();var readback=Gate<IReadOnlyList<TripSummaryResponse>>();
        api.ReadRecord=token=>recordReady.Task.WaitAsync(token);api.ReadEligible=token=>eligible.Task.WaitAsync(token);api.ReadPreview=(_,token)=>preview.Task.WaitAsync(token);
        api.TripCreate=(_,_)=>{api.HasTrip=true;return create.Task;};api.Trips=token=>api.HasTrip?readback.Task.WaitAsync(token):Task.FromResult<IReadOnlyList<TripSummaryResponse>>([]);
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);record.Show();using var driver=new Driver();TripEditorWindow? editor=null;
        record.TripEditorFactory=()=>editor=driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),async e=>
        {
            Save(e);await Until(()=>e.CreationOutcomeUnknown&&((Button)e.FindName("ReloadDetailButton")).IsEnabled);
            Assert.True(e.CreationOutcomeUnknown);Assert.False(((Button)e.FindName("SaveButton")).IsEnabled);Save(e);Assert.Equal(1,api.TripCreates);
            ((Button)e.FindName("ReloadDetailButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(()=>e.ResultTrip!=null&&!e.IsVisible);Assert.NotNull(e.ResultTrip);Assert.Equal(api.Saved.RequestId,e.ResultTrip.RequestId);Assert.Equal(30,e.ResultTrip.Id);Assert.False(e.IsVisible);
        });
        async Task ReleaseResponses()
        {
            await Until(()=>api.EligibleReads==1);await Idle();Assert.False(driver.Completion.IsCompleted);Assert.Equal(0,api.TripCreates);
            eligible.SetResult([new(api.Saved.RequestId,api.Saved.RequestCode,"An Bình",null,null,40,1.5m)]);
            await Until(()=>api.PreviewReads==1);await Idle();Assert.False(((Button)editor!.FindName("SaveButton")).IsEnabled);Assert.Equal(0,api.TripCreates);
            preview.SetResult(new(api.Saved.RequestId,api.Saved.RequestCode,"An Bình",null,null,40,1.5m,[],[]));
            await Until(()=>api.TripCreates==1);await Idle();Assert.False(driver.Completion.IsCompleted);
            create.SetException(new AuthenticationApiException("Timeout sau commit",isTimeout:true){OutcomeUnknown=true});
            await Until(()=>api.TripListReads==2);await Idle();Assert.False(driver.Completion.IsCompleted);Assert.Null(editor.ResultTrip);
            readback.SetResult([api.Trip with{Id=99,RequestId=999,TripCode="OTHER-REQUEST"},api.Trip]);
        }
        try
        {
            await Until(()=>api.RecordReads==1);await Idle();Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);
            // Reproduce the old ordering: Idle + RaiseEvent while disabled never opens the editor.
            Click(record,"Tạo chuyến / lập kế hoạch");await Idle();Assert.Null(editor);Assert.Equal(0,api.TripCreates);Assert.False(driver.Completion.IsCompleted);
            recordReady.SetResult(api.Saved);
            var responses=ReleaseResponses();
            await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));await responses;
            await Until(()=>Button(record,"Mở chuyến đã có").IsEnabled);
            Assert.Equal(1,api.TripCreates);Assert.Contains("TRIP-000030",Text(record));Assert.True(Button(record,"Mở chuyến đã có").IsEnabled);
            Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);
            Click(record,"Mở chuyến đã có");await Until(()=>record.OwnedWindows.OfType<TripDetailWindow>().Any(w=>w.IsLoaded));
            Assert.Single(record.OwnedWindows.OfType<TripDetailWindow>());
        }
        finally{record.Close();recordReady.TrySetCanceled();eligible.TrySetCanceled();preview.TrySetCanceled();create.TrySetCanceled();readback.TrySetCanceled();}
    });
    [Fact]
    public void UnknownCreationNotYetVisibleStaysBlockedInEditorAndRecord()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi{TripCreate=(_,_)=>throw new AuthenticationApiException("Mất phản hồi",isTimeout:true){OutcomeUnknown=true}};api.Saved=api.Saved with{Status="ReadyForDispatch"};using var driver=new Driver();
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);record.Show();await Idle();
        record.TripEditorFactory=()=>driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),async e=>
        {
            Save(e);await Until(()=>e.CreationOutcomeUnknown&&((Button)e.FindName("ReloadDetailButton")).IsEnabled);
            ((Button)e.FindName("ReloadDetailButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(()=>((TextBlock)e.FindName("ErrorText")).Text.Contains("Chưa thấy chuyến"));Assert.True(e.CreationOutcomeUnknown);Assert.True(e.IsVisible);Assert.Null(e.ResultTrip);Save(e);Assert.Equal(1,api.TripCreates);e.Close();
        });
        try
        {
            await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));await Until(()=>Button(record,"Tải lại hồ sơ").IsEnabled);Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);
            Click(record,"Tải lại hồ sơ");await Idle();Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);
            api.HasTrip=true;Click(record,"Tải lại hồ sơ");await Until(()=>Button(record,"Mở chuyến đã có").IsEnabled);Assert.True(Button(record,"Mở chuyến đã có").IsEnabled);Assert.Equal(1,api.TripCreates);
        }
        finally{record.Close();}
    });
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void DoubleSaveAndClosingEditorOrOwnerDuringWriteIsSafe(bool closeOwner)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();api.Saved=api.Saved with{Status="ReadyForDispatch"};var pending=Gate<TripDetailResponse>();api.TripCreate=(_,_)=>pending.Task;using var driver=new Driver();
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);record.Show();await Idle();TripEditorWindow? editor=null;
        record.TripEditorFactory=()=>editor=driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),e=>
        {Save(e);Save(e);Assert.Equal(1,api.TripCreates);if(closeOwner)record.Close();else e.Close();return Task.CompletedTask;});
        try
        {
            await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));Assert.True(api.LastTripWriteToken.IsCancellationRequested);Assert.True(editor!.CreationOutcomeUnknown);
            api.HasTrip=true;pending.SetResult(new(api.Trip,null,null,[],[]));await Until(()=>editor.ResultTrip!=null);Assert.NotNull(editor.ResultTrip);Assert.False(editor.IsVisible);Assert.Equal(1,api.TripCreates);
            if(!closeOwner){await Until(()=>Button(record,"Tải lại hồ sơ").IsEnabled);Click(record,"Tải lại hồ sơ");await Until(()=>Button(record,"Mở chuyến đã có").IsEnabled);Assert.True(Button(record,"Mở chuyến đã có").IsEnabled);}
        }
        finally{record.Close();}
    });
    [Fact]
    public void SavedTripSurvivesUiCloseFailureAndParentReadbackFailure()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();api.Saved=api.Saved with{Status="ReadyForDispatch"};api.Trips=_=>api.HasTrip?throw new AuthenticationApiException("Đọc lại tạm lỗi"):Task.FromResult<IReadOnlyList<TripSummaryResponse>>([]);using var driver=new Driver();
        var record=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);record.Show();await Idle();
        record.TripEditorFactory=()=>driver.Attach(new TripEditorWindow(api,null,api.Saved.RequestId),async e=>
        {
            System.ComponentModel.CancelEventHandler failure=(_,args)=>args.Cancel=true;e.Closing+=failure;
            try{Save(e);await Until(()=>e.ResultTrip!=null&&((TextBlock)e.FindName("ErrorText")).Text.Contains("đã được xác nhận"));Assert.NotNull(e.ResultTrip);Assert.True(e.IsVisible);Assert.Contains("đã được xác nhận",((TextBlock)e.FindName("ErrorText")).Text);Save(e);Assert.Equal(1,api.TripCreates);}
            finally{e.Closing-=failure;e.Close();}
        });
        try{await driver.OpenAsync(Button(record,"Tạo chuyến / lập kế hoạch"));await Until(()=>Button(record,"Mở chuyến đã có").IsEnabled);Assert.Contains("TRIP-000030",Text(record));Assert.True(Button(record,"Mở chuyến đã có").IsEnabled);Assert.False(Button(record,"Tạo chuyến / lập kế hoạch").IsEnabled);Assert.Equal(1,api.TripCreates);}
        finally{record.Close();}
    });
}

public sealed class TripWindowValidationTests
{
    [Fact]
    public void Review_ChangingRequestMustClearContactConfirmation()
        => OnStaAsync(async () =>
        {
            var api = new StubClient { Eligible = [new(1,"REQ-1","Khách 1",null,null,1,1), new(2,"REQ-2","Khách 2",null,null,1,1)] };
            var window = Editor(api, null);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEligibleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,null)!;
            var picker = Field<ComboBox>(window,"RequestPicker");
            picker.SelectedIndex=0;
            api.ResolvePreview(1);
            await Task.Delay(20);
            Field<CheckBox>(window,"CustomerContactConfirmed").IsChecked=true;
            Field<TextBox>(window,"ContactNote").Text="Đã liên hệ riêng khách 1";
            picker.SelectedIndex=1;
            api.ResolvePreview(2);
            await Task.Delay(20);
            try
            {
                Assert.False(Field<CheckBox>(window,"CustomerContactConfirmed").IsChecked);
                Assert.Empty(Field<TextBox>(window,"ContactNote").Text);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("2026-12-15T16:30:00Z")]
    [InlineData("2026-12-15T17:30:00Z")]
    public void Review_EditMustLoadCurrentTimesAndVersionTogether(string utc)
        => OnStaAsync(async () =>
        {
            var old = Summary("WaitingAssignment") with { PlannedStartAt=DateTimeOffset.Parse(utc), PlannedEndAt=DateTimeOffset.Parse(utc).AddHours(2) };
            var fresh = old with { RowVersion=2, PlannedStartAt=old.PlannedStartAt.AddDays(1), PlannedEndAt=old.PlannedEndAt.AddDays(1) };
            var window=Editor(new StubClient { Rows=[fresh] }, old);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,null)!;
            try
            {
                Assert.Equal(fresh.PlannedStartAt.ToOffset(TimeSpan.FromHours(7)).Date, Field<DatePicker>(window,"StartDate").SelectedDate);
                Assert.Equal(fresh.RowVersion, Field<TripSummaryResponse>(window,"_editing").RowVersion);
            }
            finally { window.Close(); }
        });

    [Fact]
    public void EditorAndDetailWindowsInitializeWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient();
            var summary = Summary("WaitingAssignment");
            var create = Editor(api, null);
            var edit = Editor(api, summary);
            var detail = (TripDetailWindow)Activator.CreateInstance(typeof(TripDetailWindow),
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [new TripDetailResponse(summary, null, null, [], [], true)], null)!;
            Assert.Equal("Tạo chuyến", create.Title);
            Assert.Equal("Điều chỉnh giờ chuyến", edit.Title);
            Assert.Equal("TRP-TEST", ((TripDetailWindow.DetailViewModel)detail.DataContext).TripCode);
            create.Close(); edit.Close(); detail.Close();
        });

    [Fact]
    public void EmptyCreateFormUsesVietnameseMessageAndDateWatermarks()
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            window.Show();
            Assert.Equal("Hiện chưa có yêu cầu đủ điều kiện để tạo chuyến.",
                Field<System.Windows.Controls.TextBlock>(window, "PreviewText").Text);
            foreach (var name in new[] { "StartDate", "EndDate" })
            {
                var picker = Field<DatePicker>(window, name);
                picker.ApplyTemplate();
                var textBox = Assert.IsType<System.Windows.Controls.Primitives.DatePickerTextBox>(
                    picker.Template.FindName("PART_TextBox", picker));
                textBox.ApplyTemplate();
                var watermark = Assert.IsType<ContentControl>(textBox.Template.FindName("PART_Watermark", textBox));
                Assert.Equal("Chọn ngày", watermark.Content);
            }
            window.Close();
        });

    [Fact]
    public void TimeInputsRejectMissingInvalidAndReversedValues()
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            var date = Field<DatePicker>(window, "StartDate");
            var hour = Field<ComboBox>(window, "StartHour");
            var minute = Field<ComboBox>(window, "StartMinute");
            Assert.Equal(24, hour.Items.Count);
            Assert.Equal(60, minute.Items.Count);
            Assert.False(ReadTime(date, hour, minute, out _));
            date.SelectedDate = DateTime.Today.AddDays(2);
            foreach (var (h, m) in new[] { ("24", "00"), ("-1", "00"), ("12", "60"), ("abc", "30"), ("12", "") })
            {
                hour.Text = h; minute.Text = m;
                Assert.False(ReadTime(date, hour, minute, out _));
            }
            hour.Text = "23"; minute.Text = "59";
            Assert.True(ReadTime(date, hour, minute, out var valid));
            Assert.Equal(23, valid.Hour);
            Assert.Equal(59, valid.Minute);
            window.Close();
        });

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void TimeInputsPreserveWallTimeAndVietnamOffsetRegardlessOfDateKind(DateTimeKind kind)
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            try
            {
                var date = Field<DatePicker>(window, "StartDate");
                var hour = Field<ComboBox>(window, "StartHour");
                var minute = Field<ComboBox>(window, "StartMinute");
                date.SelectedDate = new DateTime(2026, 12, 2, 0, 0, 0, kind);
                Assert.Equal(kind, date.SelectedDate!.Value.Kind);

                foreach (var (h, m, utc) in new[]
                {
                    ("00", "15", new DateTime(2026, 12, 1, 17, 15, 0, DateTimeKind.Utc)),
                    ("23", "59", new DateTime(2026, 12, 2, 16, 59, 0, DateTimeKind.Utc))
                })
                {
                    hour.Text = h; minute.Text = m;
                    Assert.True(ReadTime(date, hour, minute, out var value));
                    Assert.Equal(new DateTime(2026, 12, 2, int.Parse(h), int.Parse(m), 0,
                        DateTimeKind.Unspecified), value.DateTime);
                    Assert.Equal(TimeSpan.FromHours(7), value.Offset);
                    Assert.Equal(utc, value.UtcDateTime);
                }

                foreach (var (h, m) in new[]
                {
                    ("24", "00"), ("-1", "00"), ("", "00"), ("abc", "30"),
                    ("12", "60"), ("12", "-1"), ("12", ""), ("12", "abc")
                })
                {
                    hour.Text = h; minute.Text = m;
                    Assert.False(ReadTime(date, hour, minute, out _));
                }
            }
            finally { window.Close(); }
        });

    [Fact]
    public void EarlierPreviewCannotReplaceNewlySelectedRequest()
        => OnStaAsync(async () =>
        {
            var api = new StubClient { Eligible = [
                new(1, "REQ-1", "Khách 1", null, null, 1, 1),
                new(2, "REQ-2", "Khách 2", null, null, 1, 1)] };
            var window = Editor(api, null);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEligibleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, null)!;
            var picker = Field<ComboBox>(window, "RequestPicker");
            picker.SelectedIndex = 0;
            picker.SelectedIndex = 1;
            api.ResolvePreview(2);
            await Task.Delay(20);
            api.ResolvePreview(1);
            await Task.Delay(20);
            Assert.Equal(2, Field<TripCreatePreviewResponse>(window, "_preview").RequestId);
            Assert.Contains("REQ-2", Field<System.Windows.Controls.TextBlock>(window, "PreviewText").Text);
            window.Close();
        });

    [Fact]
    public void ListSearchAndStatusFilterRefreshWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient { Rows = [Summary("WaitingAssignment"),
                Summary("InProgress") with { Id = 3, TripCode = "TRP-OTHER", CustomerName = "Khách khác" }] };
            var view = (TripView)Activator.CreateInstance(typeof(TripView),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [api], null)!;
            view.Model.ReloadAsync().GetAwaiter().GetResult();
            Assert.Equal(2,view.Model.Trips.Count);
            view.Model.Search="OTHER";
            Assert.Single(view.Model.View.Cast<object>());
            view.Model.Search=""; view.Model.Status="WaitingAssignment";
            Assert.Equal("TRP-TEST",((TripListRow)view.Model.View.Cast<object>().Single()).TripCode);
        });

    [Fact]
    public void CreateEditDetailAndRefreshHandlersOpenAndCloseWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient { Rows = [Summary("WaitingAssignment")] };
            var view = (TripView)Activator.CreateInstance(typeof(TripView),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [api], null)!;
            var active = true;
            RoutedEventHandler closeDialog = (sender, _) =>
            {
                if (active && sender is Window window)
                    window.Dispatcher.BeginInvoke(() => window.Close(), DispatcherPriority.Background);
            };
            EventManager.RegisterClassHandler(typeof(TripEditorWindow), FrameworkElement.LoadedEvent, closeDialog);
            EventManager.RegisterClassHandler(typeof(TripDetailWindow), FrameworkElement.LoadedEvent, closeDialog);
            try
            {
                view.Model.ReloadAsync().GetAwaiter().GetResult();
                Assert.Single(view.Model.Trips);
                InvokeHandler(view, "Create_Click", new Button());
                var row = view.Model.Trips.Single();
                view.Model.Selected=row; InvokeHandler(view, "Edit_Click", new Button { Tag = row });
                view.Model.Selected=view.Model.Trips.Single(); InvokeHandler(view, "Detail_Click", new Button { Tag = row });
                Assert.Single(view.Model.Trips);
            }
            finally { active = false; }
        });

    [Theory]
    [InlineData("WaitingAssignment", true, "Chờ phân công")]
    [InlineData("Assigned", false, "Đã phân công")]
    [InlineData("InProgress", false, "Đang thực hiện")]
    [InlineData("Completed", false, "Đã hoàn thành")]
    public void RowActionsRespectStatus(string status, bool canEdit, string label)
    {
        using var model=new TripListViewModel(new StubClient(),true); model.Selected=new(Summary(status));
        Assert.Equal(canEdit, model.CanEdit);
        Assert.Equal(label, model.Selected.Status);
    }

    [Fact]
    public void EditCannotSaveWhileDetailIsLoadingOrAfterFailure()
        => OnStaAsync(async () =>
        {
            var pending = new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var api = new StubClient { PendingDetail = pending };
            var window = Editor(api, Summary("WaitingAssignment"));
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            var loading = (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            InvokeSave(window);
            Assert.Null(api.Updated);
            pending.SetException(new HttpRequestException("Không tải được chi tiết."));
            await loading;
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            InvokeSave(window);
            Assert.Null(api.Updated);
            Assert.Contains("Không hoàn tất",Field<TextBlock>(window,"ErrorText").Text);
            window.Close();
        });

    [Theory]
    [InlineData("Assigned",false)]
    [InlineData("WaitingAssignment",false)]
    public void EditRejectsIneligibleDetail(string status,bool canEdit)
        => OnStaAsync(async () =>
        {
            var pending = new TaskCompletionSource<TripDetailResponse>();
            var api = new StubClient { PendingDetail=pending };
            var summary=Summary(status);
            pending.SetResult(new(summary,null,null,[],[],canEdit));
            var window=Editor(api,Summary("WaitingAssignment"));
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            InvokeSave(window);
            Assert.Null(api.Updated);
            window.Close();
        });

    [Fact]
    public void EditSendsFreshVersionAndConflictPreservesInputWithoutAutomaticRetry()
        => OnStaAsync(async () =>
        {
            var old=Summary("WaitingAssignment");
            var fresh=old with {RowVersion=7,PlannedStartAt=old.PlannedStartAt.AddDays(1),PlannedEndAt=old.PlannedEndAt.AddDays(1)};
            var api=new StubClient {Rows=[fresh]};
            var window=Editor(api,old);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            var day=Field<DatePicker>(window,"StartDate").SelectedDate;
            InvokeSave(window);
            Assert.Equal(7,api.Updated!.RowVersion);
            Assert.Equal(day,Field<DatePicker>(window,"StartDate").SelectedDate);
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            Assert.Contains("Tải lại chi tiết",Field<TextBlock>(window,"ErrorText").Text);
            Assert.Equal(7,Field<TripSummaryResponse>(window,"_editing").RowVersion);
            window.Close();
        });

    private static void InvokeSave(TripEditorWindow window)
        => typeof(TripEditorWindow).GetMethod("Save_Click",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[new Button(),new RoutedEventArgs()]);

    [Fact]
    public void EditReloadAfterUnknownOutcomeReopensSaveWithFreshVersion()
        => OnStaAsync(async () =>
        {
            var fresh = Summary("WaitingAssignment") with { RowVersion = 12 };
            var api = new StubClient { Rows = [fresh], UpdateError = new AuthenticationApiException("Timeout", isTimeout: true) };
            var window = Editor(api, fresh);
            async Task Reload() => await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
            await Reload();
            InvokeSave(window);
            Assert.True(Field<bool>(window, "_outcomeUnknown"));
            Assert.False(Field<Button>(window, "SaveButton").IsEnabled);
            Assert.True(Field<Button>(window, "ReloadDetailButton").IsEnabled);
            api.Rows = [fresh with { RowVersion = 13 }];
            await Reload();
            Assert.False(Field<bool>(window, "_outcomeUnknown"));
            Assert.True(Field<Button>(window, "SaveButton").IsEnabled);
            Assert.Equal(13, Field<TripSummaryResponse>(window, "_editing").RowVersion);
            window.Close();
        });

    private static TripSummaryResponse Summary(string status)
        => new(1, "TRP-TEST", 2, "REQ-TEST", "Khách test", status,
            DateTimeOffset.Parse("2030-01-09T00:30:00Z"), DateTimeOffset.Parse("2030-01-09T02:30:00Z"), 1, 1, 1);

    private static TripEditorWindow Editor(ITripApiClient api, TripSummaryResponse? editing)
        => (TripEditorWindow)Activator.CreateInstance(typeof(TripEditorWindow),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [api, editing], null)!;

    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(target)!;

    private static bool ReadTime(DatePicker date, ComboBox hour, ComboBox minute, out DateTimeOffset value)
    {
        var args = new object?[] { date, hour, minute, null };
        var result = (bool)typeof(TripEditorWindow).GetMethod("TryReadTime", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, args)!;
        value = (DateTimeOffset)args[3]!;
        return result;
    }

    private static void InvokeHandler(TripView view, string name, Button sender)
        => typeof(TripView).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(view, [sender, new RoutedEventArgs()]);

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { error = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static void OnStaAsync(Func<Task> action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); }
                catch (Exception e) { error = e; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private sealed class StubClient : ITripApiClient
    {
        public TaskCompletionSource<TripDetailResponse>? PendingDetail { get; init; }
        public Exception? DetailError { get; init; }
        public UpdateTripTimeRequest? Updated { get; private set; }
        public Exception UpdateError { get; init; } = new AuthenticationApiException("Chuyến đã thay đổi.", System.Net.HttpStatusCode.Conflict);
        public IReadOnlyList<TripSummaryResponse> Rows { get; set; } = [];
        public IReadOnlyList<EligibleTripRequestResponse> Eligible { get; init; } = [];
        private readonly Dictionary<long, TaskCompletionSource<TripCreatePreviewResponse>> _previews = new()
        {
            [1] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [2] = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default)
            => Task.FromResult(Eligible);
        public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default)
            => _previews[requestId].Task;
        public void ResolvePreview(long id) => _previews[id].SetResult(new(
            id, $"REQ-{id}", $"Khách {id}", null, null, 1, 1, [], []));
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default)
            => Task.FromResult(Rows);
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default)
            => DetailError is not null ? Task.FromException<TripDetailResponse>(DetailError)
                : PendingDetail?.Task ?? Task.FromResult(new TripDetailResponse(Rows.FirstOrDefault(r => r.Id == id)
                ?? TripWindowValidationTests.Summary("WaitingAssignment"),
                null, null, [], [], true));
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default)
        {
            Updated = input;
            return Task.FromException<TripDetailResponse>(UpdateError);
        }
    }
}
