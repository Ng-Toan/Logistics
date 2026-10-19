using System.Net;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RequestLocationSelectionFlowTests
{
    private static TransportRequestStopEditorItem Stop(int sequence = 1) => new()
    { Id = sequence, SequenceNumber = sequence, Address = "Địa chỉ cũ", LatitudeText = "10", LongitudeText = "106",
        ContactName = "Liên hệ", WindowStartText = "2030-01-01 10:00", Note = "Giữ ghi chú" };
    private static RequestLocationsSelection Selection(RequestLocationSelectionFlow flow) => new(flow.Request.ContextVersion,
        flow.Request.Stops.Select(s => new RequestStopLocationSelection(s.ClientKey, "Địa chỉ được chọn", 10.1m, 106.1m,
            AdminConfirmed: true, IsInServiceArea: true)).ToArray());
    private static Task<RequestLocationConfirmationResponse> Confirm(ConfirmRequestLocationRequest request, CancellationToken _) =>
        Task.FromResult(new RequestLocationConfirmationResponse(request.ClientKey.ToString(), false));

    [Fact] public async Task ReversedResponseAndCoincidentStops_ApplyByKeyAndPreserveGraphAndOtherFields()
    {
        var a = Stop(); var b = Stop(2); b.StopType = "DELIVERY";
        var lot = new TransportRequestCargoEditorItem { PickupStopKey = a.ClientKey, DeliveryStopKey = b.ClientKey, QuantityText = "12" };
        var flow = new RequestLocationSelectionFlow(() => [a,b], () => [lot]);
        var input = Selection(flow);
        var rows = input.Stops.Reverse().Select((s,i) => s with { Address = "Địa chỉ " + i }).ToArray();
        var result = await flow.ConfirmAndApplyAsync(input with { Stops = rows }, Confirm);
        Assert.Equal(LocationSelectionStatus.Applied, result.Status); Assert.False(result.IsInServiceArea);
        Assert.Equal(rows.Single(s => s.ClientKey == a.ClientKey).Address, a.Address);
        Assert.Equal(rows.Single(s => s.ClientKey == b.ClientKey).Address, b.Address);
        Assert.Equal("Liên hệ", a.ContactName); Assert.Equal("Giữ ghi chú", a.Note);
        Assert.Equal("2030-01-01 10:00", a.WindowStartText);
        Assert.Equal(1, a.SequenceNumber); Assert.Equal("DELIVERY", b.StopType); Assert.Equal(2, b.Id);
        Assert.Equal(a.ClientKey, lot.PickupStopKey); Assert.Equal(b.ClientKey, lot.DeliveryStopKey); Assert.Equal("12", lot.QuantityText);
        Assert.Equal(a.ClientKey.ToString(), a.LocationConfirmationToken);
    }
    [Theory] [InlineData(400)] [InlineData(401)] [InlineData(403)] [InlineData(503)] [InlineData(0)]
    public async Task FirstReceiptSuccessSecondFailure_DoesNotMutateAnyRow_AndCanRetry(int status)
    {
        var a = Stop(); var b = Stop(2); var flow = new RequestLocationSelectionFlow(() => [a,b], () => []);
        var calls = 0;
        await Assert.ThrowsAsync<AuthenticationApiException>(() => flow.ConfirmAndApplyAsync(Selection(flow), (r,t) =>
        {
            if (++calls == 2) throw new AuthenticationApiException("API error", status == 0 ? null : (HttpStatusCode)status);
            return Confirm(r,t);
        }));
        Assert.Equal(2, calls); Assert.Equal("Địa chỉ cũ", a.Address); Assert.Equal("10", b.LatitudeText);
        Assert.Null(a.LocationConfirmationToken); Assert.Null(b.LocationConfirmationToken);
        Assert.Equal(LocationSelectionStatus.Applied, (await flow.ConfirmAndApplyAsync(Selection(flow), Confirm)).Status);
    }
    [Theory] [InlineData("missing")] [InlineData("duplicate")] [InlineData("foreign")] [InlineData("precision")]
    [InlineData("unconfirmed")] [InlineData("unknown")] [InlineData("context")]
    public async Task InvalidLastRowOrKeySet_IsRejectedBeforeAnyHttp(string kind)
    {
        var a = Stop(); var b = Stop(2); var flow = new RequestLocationSelectionFlow(() => [a,b], () => []);
        var result = Selection(flow); var rows = result.Stops.ToArray();
        result = kind switch
        {
            "missing" => result with { Stops = [rows[0]] },
            "duplicate" => result with { Stops = [rows[0], rows[0]] },
            "foreign" => result with { Stops = [rows[0], rows[1] with { ClientKey = Guid.NewGuid() }] },
            "precision" => result with { Stops = [rows[0], rows[1] with { Latitude = 10.1234567m }] },
            "unconfirmed" => result with { Stops = [rows[0], rows[1] with { AdminConfirmed = false }] },
            "unknown" => result with { Stops = [rows[0], rows[1] with { IsInServiceArea = null }] },
            _ => result with { ContextVersion = "wrong" }
        };
        var calls = 0;
        var outcome = await flow.ConfirmAndApplyAsync(result, (r,t) => { calls++; return Confirm(r,t); });
        Assert.Equal(LocationSelectionStatus.Stale, outcome.Status); Assert.Equal(0,calls);
        Assert.Equal("Địa chỉ cũ", a.Address); Assert.Null(a.LocationConfirmationToken);
    }
    [Theory] [InlineData("address")] [InlineData("membership")] [InlineData("graph")] [InlineData("order")]
    public async Task ContextChangesWhileApiPending_RejectAllResults(string kind)
    {
        var a = Stop(); var b = Stop(2); var stops = new List<TransportRequestStopEditorItem>{a,b};
        var lot = new TransportRequestCargoEditorItem { PickupStopKey = a.ClientKey };
        var flow = new RequestLocationSelectionFlow(() => stops, () => [lot]);
        var calls = 0;
        var result = await flow.ConfirmAndApplyAsync(Selection(flow), (r,t) =>
        {
            calls++;
            if (kind == "address") b.Address = "Địa chỉ mới do form sửa";
            if (kind == "membership") stops.Remove(b);
            if (kind == "graph") lot.PickupStopKey = b.ClientKey;
            if (kind == "order") a.SequenceNumber = 7;
            return Confirm(r,t);
        });
        Assert.Equal(LocationSelectionStatus.Stale, result.Status); Assert.Equal(1,calls);
        Assert.Equal("Địa chỉ cũ", a.Address); Assert.Null(a.LocationConfirmationToken);
    }
    [Fact] public async Task CancellationWithIgnoringApi_RejectsLateReceiptAndNeverApplies()
    {
        var a = Stop(); var flow = new RequestLocationSelectionFlow(() => [a], () => []);
        using var cancel = new CancellationTokenSource();
        var pending = new TaskCompletionSource<RequestLocationConfirmationResponse>();
        var running = flow.ConfirmAndApplyAsync(Selection(flow), (_,_) => pending.Task, cancel.Token);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        pending.SetResult(new("late",true));
        Assert.Equal("Địa chỉ cũ", a.Address); Assert.Null(a.LocationConfirmationToken);
    }
    [Fact] public async Task UnchangedBaselineTokenAndTimestamp_AreKeptWithoutNewReceipt()
    {
        var a = Stop(); a.SetLocationReceipt("existing");
        var b = Stop(2); var at = DateTimeOffset.UtcNow; b.ApplySavedConfirmation(at);
        var flow = new RequestLocationSelectionFlow(() => [a,b], () => []);
        var result = new RequestLocationsSelection(flow.Request.ContextVersion, flow.Request.Stops.Select(s =>
            new RequestStopLocationSelection(s.ClientKey,s.Address,10m,106m,IsInServiceArea:true)).ToArray());
        var outcome = await flow.ConfirmAndApplyAsync(result, (_,_) => throw new Exception("No API expected"));
        Assert.Equal(LocationSelectionStatus.Applied,outcome.Status);
        Assert.Equal("existing",a.LocationConfirmationToken); Assert.Equal(at,b.LocationConfirmedAt);
    }
    [Fact] public async Task NotificationFailure_RestoresEveryLocationAndReceipt()
    {
        var a = Stop(); var b = Stop(2); a.SetLocationReceipt("old");
        var flow = new RequestLocationSelectionFlow(() => [a,b], () => []);
        b.PropertyChanged += (_,_) => throw new InvalidOperationException("observer");
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.ConfirmAndApplyAsync(Selection(flow),Confirm));
        Assert.Equal("Địa chỉ cũ",a.Address); Assert.Equal("old",a.LocationConfirmationToken);
        Assert.Equal("Địa chỉ cũ",b.Address); Assert.Null(b.LocationConfirmationToken);
    }
    [Fact] public async Task ConcurrentConfirm_IsRejectedWithoutSecondHttp()
    {
        var a=Stop(); var flow=new RequestLocationSelectionFlow(()=>[a],()=>[]);
        var pending=new TaskCompletionSource<RequestLocationConfirmationResponse>();
        var first=flow.ConfirmAndApplyAsync(Selection(flow),(_,_)=>pending.Task);
        Assert.Equal(LocationSelectionStatus.Stale,(await flow.ConfirmAndApplyAsync(Selection(flow),(_,_)=>throw new Exception())).Status);
        pending.SetResult(new("receipt",true)); await first;
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task LastAwaitFailureOrExternalContextChange_DiscardsEarlierReceipt(bool contextChange)
    {
        var a = Stop(); var b = Stop(2); var customer = 1;
        var flow = new RequestLocationSelectionFlow(() => [a,b], () => [], context: () => customer);
        var pending = new TaskCompletionSource<RequestLocationConfirmationResponse>(); var calls = 0;
        var running = flow.ConfirmAndApplyAsync(Selection(flow), (r,t) => ++calls == 1 ? Confirm(r,t) : pending.Task);
        Assert.Equal(2,calls); Assert.Null(a.LocationConfirmationToken); Assert.Equal("Địa chỉ cũ", a.Address);
        if (contextChange)
        {
            customer = 2; pending.SetResult(new("last",true));
            Assert.Equal(LocationSelectionStatus.Stale,(await running).Status);
        }
        else { pending.SetException(new TimeoutException()); await Assert.ThrowsAsync<TimeoutException>(() => running); }
        Assert.Null(a.LocationConfirmationToken); Assert.Null(b.LocationConfirmationToken); Assert.Equal("Địa chỉ cũ",b.Address);
    }
}
