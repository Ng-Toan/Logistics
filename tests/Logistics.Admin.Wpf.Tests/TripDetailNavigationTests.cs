using System.Windows;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class TripDetailNavigationTests
{
    private static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    [Fact]public void Repeated_clicks_reuse_pending_trip_then_restore_and_allow_reopening()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();var pending=new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.GetOverride=_=>pending.Task;
        var created=new List<TripDetailWindow>();
        TripDetailWindow Create(long id)
        {
            var window=new TripDetailWindow(api,id,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TripDetailWindow.OpenOrActivate(71,null,Create);await Idle();
            Assert.Null(first.DataContext);var reads=api.Calls.Count(c=>c=="get:71");Assert.True(reads>0);
            for(var i=0;i<30;i++)Assert.Same(first,TripDetailWindow.OpenOrActivate(71,null,Create));
            await Idle();Assert.Single(created);Assert.Equal(reads,api.Calls.Count(c=>c=="get:71"));
            pending.SetResult(api.Detail(71));await Idle();Assert.NotNull(first.DataContext);
            first.WindowState=WindowState.Minimized;
            Assert.Same(first,TripDetailWindow.OpenOrActivate(71,null,Create));Assert.NotEqual(WindowState.Minimized,first.WindowState);
            first.Close();
            var reopened=TripDetailWindow.OpenOrActivate(71,null,Create);await Idle();
            Assert.NotSame(first,reopened);Assert.Equal(2,created.Count);
        }
        finally
        {
            pending.TrySetResult(api.Detail(71));foreach(var window in created)window.Close();await Idle();
        }
    });

    [Fact]public void Different_trip_ids_have_separate_windows_and_reuse_across_entry_points()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();var created=new List<TripDetailWindow>();
        TripDetailWindow Create(long id)
        {
            var window=new TripDetailWindow(api.Detail(id)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TripDetailWindow.OpenOrActivate(71,null,Create);
            var second=TripDetailWindow.OpenOrActivate(72,null,Create);
            Assert.NotSame(first,second);Assert.Equal(2,created.Count);
            // A second screen that links to the same trip reuses the registered window.
            Assert.Same(first,TripDetailWindow.OpenOrActivate(api,71,true));Assert.Equal(2,created.Count);
        }
        finally{foreach(var window in created)window.Close();}await Task.CompletedTask;
    });

    [Fact]public void Already_opened_legacy_trip_is_reused_and_duplicate_does_not_read_again()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();
        var first=new TripDetailWindow(api,73,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var duplicate=new TripDetailWindow(api,73,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var closed=false;duplicate.Closed+=(_,_)=>closed=true;
        try
        {
            first.Show();await Idle();var reads=api.Calls.Count(c=>c=="get:73");
            Assert.Same(first,TripDetailWindow.OpenOrActivate(api,73,false));
            duplicate.Show();await Idle();Assert.True(closed);
            Assert.Equal(reads,api.Calls.Count(c=>c=="get:73"));
        }
        finally{duplicate.Close();first.Close();await Idle();}
    });
}
