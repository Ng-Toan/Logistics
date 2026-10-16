using System.Net;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RequestLocationSelectionFlowTests
{
    private static TransportRequestStopEditorItem Stop() => new() { Address = "Địa chỉ cũ", LatitudeText = "10", LongitudeText = "106" };
    private static Task<RequestStopLocationSelection?> Select(RequestStopLocationRequest request, CancellationToken token) =>
        Task.FromResult<RequestStopLocationSelection?>(new(request.ClientKey, "Địa chỉ được chọn", 10.1m, 106.1m, request.ContextVersion));

    [Fact] public async Task OutsideArea_PropagatesServerWarningAndAppliesOnlyTarget()
    {
        var target = Stop(); var other = Stop();
        var outcome = await RequestLocationSelectionFlow.RunAsync(target, () => [target, other], () => [], Select,
            (_, _) => Task.FromResult(new RequestLocationConfirmationResponse("mock-only", false)));
        Assert.Equal(LocationSelectionStatus.Applied, outcome.Status); Assert.False(outcome.IsInServiceArea);
        Assert.Equal("Địa chỉ được chọn", target.Address); Assert.Equal("Địa chỉ cũ", other.Address);
    }
    [Theory] [InlineData(401)] [InlineData(403)] [InlineData(503)]
    public async Task ApiError_IsPreservedAndDoesNotChangeInput(int status)
    {
        var target = Stop();
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => RequestLocationSelectionFlow.RunAsync(target,
            () => [target], () => [], Select, (_, _) => throw new AuthenticationApiException("Typed error", (HttpStatusCode)status)));
        Assert.Equal((HttpStatusCode)status, error.StatusCode); Assert.Equal("Địa chỉ cũ", target.Address);
    }
    [Fact] public async Task OtherPointChangedWhileApiPending_RejectsLateResult()
    {
        var target = Stop(); var other = Stop();
        var outcome = await RequestLocationSelectionFlow.RunAsync(target, () => [target, other], () => [], Select,
            (_, _) => { other.Address = "Địa chỉ vừa thay đổi"; return Task.FromResult(new RequestLocationConfirmationResponse("mock-only", true)); });
        Assert.Equal(LocationSelectionStatus.Stale, outcome.Status); Assert.Equal("Địa chỉ cũ", target.Address);
    }
    [Fact] public async Task CancelledPickerThatIgnoresCancellation_DoesNotKeepFlowBlocked()
    {
        var target = Stop(); using var cancel = new CancellationTokenSource();
        var pending = new TaskCompletionSource<RequestStopLocationSelection?>();
        var flow = RequestLocationSelectionFlow.RunAsync(target, () => [target], () => [],
            (_, token) => { Assert.True(token.CanBeCanceled); return pending.Task; },
            (_, _) => throw new InvalidOperationException("Must not confirm"), cancel.Token);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flow);
        pending.SetResult(new(target.ClientKey, "Late result", 10m, 106m));
        Assert.Equal("Địa chỉ cũ", target.Address);
    }
    [Fact] public async Task WrongContextOrClosedPicker_DoesNotCallApi()
    {
        var target = Stop(); var calls = 0;
        Task<RequestLocationConfirmationResponse> Confirm(ConfirmRequestLocationRequest _, CancellationToken __)
        { calls++; throw new InvalidOperationException(); }
        var wrong = await RequestLocationSelectionFlow.RunAsync(target, () => [target], () => [],
            (request, _) => Task.FromResult<RequestStopLocationSelection?>(new(request.ClientKey, "New address", 10m, 106m, "wrong")), Confirm);
        Assert.Equal(LocationSelectionStatus.Stale, wrong.Status);
        var cancelled = await RequestLocationSelectionFlow.RunAsync(target, () => [target], () => [],
            (_, _) => Task.FromResult<RequestStopLocationSelection?>(null), Confirm);
        Assert.Equal(LocationSelectionStatus.Cancelled, cancelled.Status); Assert.Equal(0, calls);
    }
}
