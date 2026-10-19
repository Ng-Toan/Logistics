using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.UnitTests.Schedules;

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
