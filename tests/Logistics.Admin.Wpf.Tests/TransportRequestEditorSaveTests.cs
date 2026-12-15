using System.Net;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    private static TransportRequestSummaryResponse Summary(long id = 1) => new(id, $"REQ{id:D6}", 1,
        "Fixture", "Draft", "Manual", "Normal", 20, 0, 1, 1, 2, 7, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    private static TransportRequestDetailResponse Reply(TransportRequestDraftInput input)
    {
        var ids = input.Stops.Select((s, i) => (s.ClientKey, Id: 100L + i)).ToDictionary(s => s.ClientKey, s => s.Id);
        var at = DateTimeOffset.UtcNow;
        return new(Summary(), "fixture@example.invalid", true, true, null, "InArea", null, input.RequestedPickupAt, input.RequestedDeliveryAt,
            input.Stops.Select(s => new RequestStopResponse(ids[s.ClientKey], null,
                s.StopType == "PICKUP" ? "Pickup" : "Delivery", s.SequenceNumber, s.ContactName,
                s.ContactPhone, s.Address, s.Latitude!.Value, s.Longitude!.Value, s.WindowStartAt, s.WindowEndAt, s.Note, at, s.ClientKey, s.HandlingProvider)).Reverse().ToArray(),
            input.CargoLots.Select((l, i) => new CargoLotResponse(500L + i, $"LOT{500+i:D6}", l.CargoName,
                ids[l.PickupStopKey], ids[l.DeliveryStopKey], l.Quantity!.Value, l.Unit, l.WeightKg!.Value,
                l.VolumeM3, l.DeclaredValue, l.HandlingNote, l.ClientKey)).Reverse().ToArray());
    }
    private static void Fill(TransportRequestEditorViewModel vm)
    {
        vm.AddPickupCommand.Execute(null); vm.AddDeliveryCommand.Execute(null);
        foreach (var stop in vm.Stops)
        {
            stop.HandlingProvider = "CUSTOMER"; stop.ContactName = "Liên hệ"; stop.ContactPhone = "0901234567";
            stop.Address = "Địa chỉ fixture"; stop.LatitudeText = "10"; stop.LongitudeText = "106";
            stop.SetLocationReceipt("fixture-confirmed");
        }
        for (var i = 0; i < 2; i++)
        {
            vm.AddCargoCommand.Execute(null);
            var lot = vm.CargoLots.Last(); lot.CargoName = "Tên trùng"; lot.Unit = "kiện";
            lot.QuantityText = "1"; lot.WeightKgText = "10";
            lot.PickupStopKey = vm.Stops[0].ClientKey; lot.DeliveryStopKey = vm.Stops[1].ClientKey;
        }
    }

    [Fact] public void ReversedResponse_CorrelatesRowsByKeysAndSyncsConfirmation() => OnSta(() =>
    {
        var requests = new Requests { CreateResponse = input => Task.FromResult(Reply(input)),
            SubmitResponse = (_, _) => throw new AuthenticationApiException("Thiếu dữ liệu gửi duyệt", HttpStatusCode.BadRequest) };
        var vm = Editor(requests); Fill(vm);
        vm.SubmitCommand.Execute(null);
        Assert.Equal(100, vm.Stops[0].Id); Assert.Equal(101, vm.Stops[1].Id);
        Assert.Equal(500, vm.CargoLots[0].Id); Assert.Equal(501, vm.CargoLots[1].Id);
        Assert.All(vm.Stops, s => { Assert.NotNull(s.LocationConfirmedAt); Assert.Null(s.LocationConfirmationToken); });
        Assert.Contains("REQ000001", vm.Heading);
        Assert.NotNull(vm.LastPersistedResult); Assert.Null(vm.SavedResult);
        Assert.Contains("Đã lưu nháp", vm.StatusMessage);
        Assert.True(vm.CanEdit);
        requests.UpdateResponse = (id, input) =>
        {
            Assert.Equal(1, id);
            Assert.Equal(500, input.CargoLots[0].Id); Assert.Equal(501, input.CargoLots[1].Id);
            return Task.FromResult(Reply(input));
        };
        vm.SaveCommand.Execute(null);
        Assert.NotNull(vm.SavedResult);
    });

    [Fact] public void SubmitError_ByPersistedId_SelectsCorrectLotDespiteResponseOrder() => OnSta(() =>
    {
        var requests = new Requests { CreateResponse = input => Task.FromResult(Reply(input)),
            SubmitResponse = (_, _) => throw new AuthenticationApiException("Sai liên kết", HttpStatusCode.BadRequest)
            { ValidationErrors = new Dictionary<string, string[]> { ["CargoLotsById[501].Stops"] = ["Sai điểm"] } } };
        var vm = Editor(requests); Fill(vm); vm.SubmitCommand.Execute(null);
        Assert.Same(vm.CargoLots[1], vm.SelectedLot); Assert.Equal(2, vm.SelectedTabIndex);
        Assert.Contains(vm.ValidationMessages, m => m.StartsWith("Lô 2"));
    });

    [Theory] [InlineData("$.stops[0].latitude")] [InlineData("request.Stops[0].Latitude")]
    public void JsonOrDtoFieldError_SelectsCorrectStopAndTab(string path) => OnSta(() =>
    {
        var requests = new Requests { CreateResponse = _ => throw new AuthenticationApiException("Invalid input", HttpStatusCode.BadRequest)
            { ValidationErrors = new Dictionary<string, string[]> { [path] = ["Sai tọa độ"] } } };
        var vm = Editor(requests); Fill(vm); vm.SaveCommand.Execute(null);
        Assert.Same(vm.Stops[0], vm.SelectedStop); Assert.Equal(1, vm.SelectedTabIndex);
    });

    [Fact] public void MissingCorrelation_FailsSafelyWithoutAssigningWrongIds() => OnSta(() =>
    {
        var requests = new Requests { CreateResponse = input => Task.FromResult(Reply(input) with
            { CargoLots = Reply(input).CargoLots.Select(l => l with { ClientKey = null }).ToArray() }) };
        var vm = Editor(requests); Fill(vm); vm.SaveCommand.Execute(null);
        Assert.All(vm.CargoLots, l => Assert.Null(l.Id)); Assert.False(vm.CanEdit);
        Assert.NotNull(vm.LastPersistedResult);
    });

    [Fact] public void PagingFailure_KeepsCommittedMetadataAndRows() => OnSta(() =>
    {
        var requests = new Requests { PageResponse = q => Task.FromResult(new TransportRequestPageResponse([Summary()], 60, q.Page, 25)) };
        var vm = new TransportRequestListViewModel(requests);
        vm.LoadAsync().GetAwaiter().GetResult(); var original = vm.RequestItems.Single(); var label = vm.PageText;
        requests.PageResponse = _ => throw new AuthenticationApiException("Fixture unavailable", HttpStatusCode.ServiceUnavailable);
        vm.NextPageCommand.Execute(null);
        Assert.Same(original, vm.RequestItems.Single()); Assert.Equal(label, vm.PageText);
        vm.SearchText = "new filter"; vm.RefreshCommand.Execute(null);
        Assert.Equal(label, vm.PageText); Assert.Same(original, vm.RequestItems.Single());
        Assert.False(vm.NextPageCommand.CanExecute(null));
        requests.PageResponse = q => Task.FromResult(new TransportRequestPageResponse([], 0, q.Page, 25));
        vm.RefreshCommand.Execute(null); Assert.Empty(vm.RequestItems); Assert.Contains("Tổng 0", vm.PageText);
    });

    [Fact] public Task ChangedFilterWhilePageIsPending_DoesNotApplyStaleResult() => OnStaAsync(async () =>
    {
        var requests = new Requests { PageResponse = q => Task.FromResult(new TransportRequestPageResponse([Summary()], 60, q.Page, 25)) };
        var vm = new TransportRequestListViewModel(requests);
        await vm.LoadAsync(); var row = vm.RequestItems.Single(); var label = vm.PageText;
        var pending = new TaskCompletionSource<TransportRequestPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests.PageResponse = _ => pending.Task;
        vm.NextPageCommand.Execute(null);
        Assert.True(vm.IsBusy);
        vm.SearchText = "new criteria";
        var idle = WaitForIdleAsync(vm, () => vm.IsBusy);
        pending.SetResult(new([Summary(2)], 999, 2, 25));
        await idle;
        Assert.False(vm.IsBusy);
        Assert.Same(row, vm.RequestItems.Single()); Assert.Equal(label, vm.PageText);
        Assert.Contains("Tiêu chí đã thay đổi", vm.StatusMessage);
    });

    [Fact] public void SavedHandlingChoiceCannotBeClearedInEditorWhileHistoricalNullRemainsEditable() => OnSta(() =>
    {
        var at = DateTimeOffset.UtcNow;
        var existing = new TransportRequestDetailResponse(
            Summary(), "fixture@example.invalid", true, true, null, "InArea", null, null, null,
            [
                new(100, null, "Pickup", 1, "Liên hệ lấy", "0901234567", "Địa chỉ lấy mẫu", 10m, 106m, null, null, null, at, null, "COMPANY"),
                new(101, null, "Delivery", 2, "Liên hệ giao", "0901234567", "Địa chỉ giao mẫu", 10.1m, 106.1m, null, null, null, at, null, null)
            ],
            [new(500, "LOT000500", "Hàng mẫu", 100, 101, 1m, "kiện", 10m, null, null, null, null)]);
        var updated = 0;
        var requests = new Requests
        {
            DetailResponse = _ => Task.FromResult(existing),
            UpdateResponse = (_, input) => { updated++; return Task.FromResult(Reply(input)); }
        };
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(1, default).GetAwaiter().GetResult();
        vm.Stops[0].HandlingProvider = null;
        vm.ValidateField(vm.Stops[0], nameof(TransportRequestStopEditorItem.HandlingProvider));
        Assert.True(vm.Stops[0].HasErrors);
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, updated);
        Assert.Contains(vm.ValidationIssues, i => ReferenceEquals(i.Row, vm.Stops[0]) && i.Field == nameof(TransportRequestStopEditorItem.HandlingProvider));
        vm.Stops[0].HandlingProvider = "COMPANY";
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, updated);
        Assert.NotNull(vm.SavedResult);
    });
}
