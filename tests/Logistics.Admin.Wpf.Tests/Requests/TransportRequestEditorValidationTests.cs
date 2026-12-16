using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Customers;
using Logistics.Contracts.TransportRequests;
using System.Globalization;
using System.Net;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Request Map WPF window")]
public sealed partial class TransportRequestEditorValidationTests
{
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { failure = e; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Task OnStaAsync(Func<Task> action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Exception? failure = null;
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.InvokeAsync(async () =>
                {
                    try { await action(); }
                    catch (Exception error) { failure = error; }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                });
                Dispatcher.Run();
                if (failure is null) completed.SetResult();
                else completed.SetException(failure);
            }
            catch (Exception error) { completed.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task;
    }

    private static async Task WaitForIdleAsync(BaseViewModel vm, Func<bool> isBusy)
    {
        if (!isBusy()) return;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == "IsBusy" && !isBusy()) idle.TrySetResult();
        }
        vm.PropertyChanged += Changed;
        // Keep the original three-second guard on the STA Dispatcher too: neither
        // progress nor the timeout should require an available ThreadPool worker.
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timeout.Tick += (_, _) => idle.TrySetException(new TimeoutException("ViewModel did not leave its busy state."));
        timeout.Start();
        try { await idle.Task; }
        finally { timeout.Stop(); vm.PropertyChanged -= Changed; }
    }
    private sealed class Customers : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<CustomerResponse>>(
            [new(1, "CUS000001", "Fixture", "INDIVIDUAL", null, "0901234567", "fixture@example.invalid", DateTimeOffset.UtcNow, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken token = default) => throw new NotSupportedException();
    }
    private sealed class Requests : ITransportRequestApiClient
    {
        public Func<CreateTransportRequestDraftRequest, Task<TransportRequestDetailResponse>>? CreateResponse;
        public Func<long, UpdateTransportRequestDraftRequest, Task<TransportRequestDetailResponse>>? UpdateResponse;
        public Func<long, SubmitTransportRequestRequest, Task<TransportRequestDetailResponse>>? SubmitResponse;
        public Func<TransportRequestListQuery, Task<TransportRequestPageResponse>>? PageResponse;
        public Func<long, Task<TransportRequestDetailResponse>>? DetailResponse;
        public Func<CancellationToken, Task<TransportRequestImportResult>>? ImportResponse;
        public Task<TransportRequestImportResult> ImportExcelAsync(string path, CancellationToken token = default)
            => ImportResponse?.Invoke(token) ?? throw new NotSupportedException();
        public int Calls;
        public TaskCompletionSource<TransportRequestDetailResponse>? PendingCreate;
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query, CancellationToken token = default) => PageResponse?.Invoke(query) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken token = default) => DetailResponse?.Invoke(id) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest request, CancellationToken token = default)
        {
            Calls++;
            if (CreateResponse is not null) return CreateResponse(request);
            if (PendingCreate is not null) return PendingCreate.Task;
            throw new AuthenticationApiException("Fixture validation rejected", HttpStatusCode.BadRequest);
        }
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id, UpdateTransportRequestDraftRequest request, CancellationToken token = default) => UpdateResponse?.Invoke(id, request) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest request, CancellationToken token = default) => SubmitResponse?.Invoke(id, request) ?? throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest request, CancellationToken token = default) => throw new NotSupportedException();
    }
    private static TransportRequestEditorViewModel Editor(Requests requests)
    {
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(null, default).GetAwaiter().GetResult(); vm.SelectedCustomerId = 1; return vm;
    }
    [Fact] public void VeryLongFraction_IsNotSilentlyRounded() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.AddCargoCommand.Execute(null);
        vm.CargoLots[0].WeightKgText = "1.0000000000000000000000000000000000001";
        vm.SaveCommand.Execute(null);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("thập phân"));
        Assert.Equal(0, requests.Calls);
    });
    [Theory]
    [InlineData("1,5")]
    [InlineData("1.000,50")]
    [InlineData("99999999999999999999999999999999999")]
    public void AmbiguousOrOverflowNumbers_ReportErrorAndDoNotSend(string text) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.AddCargoCommand.Execute(null); vm.CargoLots[0].WeightKgText = text;
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("nhập số hợp lệ"));
        Assert.Equal(text, vm.CargoLots[0].WeightKgText);
    });
    [Fact] public void TimezoneUnderflow_IsReportedInsteadOfCrashing() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = "0001-01-01 00:00";
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("múi giờ"));
    });
    [Fact] public void KnownApiFailure_PreservesInputAndClearsBusyState() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = "2026-10-20 08:30";
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, requests.Calls); Assert.False(vm.IsBusy);
        Assert.Equal("2026-10-20 08:30", vm.RequestedPickupText);
        Assert.True(vm.SaveCommand.CanExecute(null));
    });
    [Fact] public Task SaveAndSubmitWhileBusy_DoNotSendDuplicateOperations() => OnStaAsync(async () =>
    {
        var requests = new Requests { PendingCreate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = Editor(requests);
        vm.SaveCommand.Execute(null);
        Assert.True(vm.IsBusy);
        vm.SaveCommand.Execute(null); vm.SubmitCommand.Execute(null);
        Assert.Equal(1, requests.Calls);
        var idle = WaitForIdleAsync(vm, () => vm.IsBusy);
        requests.PendingCreate.SetException(new AuthenticationApiException("Known failure", HttpStatusCode.BadRequest));
        await idle;
        Assert.False(vm.IsBusy);
    });
}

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

public sealed partial class TransportRequestEditorValidationTests
{
    [Theory]
    [InlineData("", "", true)]
    [InlineData("2026-10-20 08:00", "", true)]
    [InlineData("", "2026-10-20 06:00", true)]
    [InlineData("2026-10-20 08:00", "2026-10-20 06:00", false)]
    [InlineData("2026-10-20 08:00", "2026-10-20 08:00", false)]
    [InlineData("2026-10-20 08:00", "2026-10-20 09:00", true)]
    [InlineData("2026-10-20 23:00", "2026-10-21 01:00", true)]
    public void RequestedTimes_BlockInvalidOrderAtDeliveryField(string pickup, string delivery, bool valid) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = pickup;
        vm.RequestedDeliveryText = delivery;
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, requests.Calls);
        Assert.Equal(valid ? "" : "Giờ giao dự kiến phải sau giờ lấy dự kiến.", vm.RequestedDeliveryError);
        Assert.Equal(delivery, vm.RequestedDeliveryText);
        Assert.False(vm.IsBusy);
        if (!valid)
        {
            Assert.Equal(0, vm.SelectedTabIndex);
            vm.RequestedDeliveryText = "2026-10-21 09:00";
            Assert.Empty(vm.RequestedDeliveryError);
            vm.SaveCommand.Execute(null);
            Assert.Equal(1, requests.Calls);
        }
    });
}

public sealed partial class TransportRequestEditorValidationTests
{
    private sealed class EditorClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 16, 3, 0, 0, TimeSpan.Zero); // 10:00 Vietnam
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Calendar_PastDayButtonsAreDisabledIncludingOldDraftDate() => OnSta(() =>
    {
        var clock = new EditorClock(); // Vietnam 16/10/2026 10:00
        var picker = new RequestDateTimePicker { Clock = clock, Text = "2026-10-15 08:00" };
        var style = (System.Windows.Style)picker.Resources["RequestCalendarDayStyle"];
        var yesterday = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 15), Style = style };
        var today = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 16), Style = style };
        var tomorrow = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 17), Style = style };
        Assert.False(yesterday.IsEnabled);
        Assert.True(today.IsEnabled); Assert.True(tomorrow.IsEnabled);
        Assert.Equal("2026-10-15 08:00", picker.Text);
        clock.Now = clock.Now.AddDays(1);
        picker.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
        Assert.False(today.IsEnabled);
        Assert.True(tomorrow.IsEnabled);
        Assert.Equal("2026-10-15 08:00", picker.Text);
    });

    [Theory]
    [InlineData("2026-10-15 23:59", false)]
    [InlineData("2026-10-16 09:59", false)]
    [InlineData("2026-10-16 10:01", true)]
    [InlineData("2026-10-17 00:00", true)]
    [InlineData("", true)]
    public void Save_RechecksVietnamTime(string text, bool valid) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = text;
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, requests.Calls);
        Assert.Equal(text, vm.RequestedPickupText);
        Assert.Equal(valid, string.IsNullOrEmpty(vm.RequestedPickupError));
    });

    [Fact]
    public void TimePassingAfterOpening_IsRecheckedForSaveAndSubmit() => OnSta(() =>
    {
        var clock = new EditorClock(); var requests = new Requests();
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), clock);
        vm.InitializeAsync(null, default).GetAwaiter().GetResult(); vm.SelectedCustomerId = 1;
        vm.RequestedDeliveryText = "2026-10-16 10:01";
        clock.Now = clock.Now.AddMinutes(2);
        vm.SaveCommand.Execute(null); vm.SubmitCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains("đã qua", vm.RequestedDeliveryError);
    });

    [Fact]
    public void OldDraft_IsNotChangedOnOpenButMustBeCorrectedToSave() => OnSta(() =>
    {
        var at = DateTimeOffset.Parse("2026-10-15T01:00:00Z");
        var detail = Reply(new CreateTransportRequestDraftRequest { CustomerId = 1 })
            with { RequestedPickupAt = at };
        var requests = new Requests { DetailResponse = _ => Task.FromResult(detail) };
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(1, default).GetAwaiter().GetResult();
        Assert.Equal("2026-10-15 08:00", vm.RequestedPickupText);
        Assert.Contains("đã qua", vm.StatusMessage);
        vm.SaveCommand.Execute(null);
        Assert.Contains("đã qua", vm.RequestedPickupError);
        Assert.Equal("2026-10-15 08:00", vm.RequestedPickupText);
        Assert.Null(vm.LastPersistedResult);
    });

    [Fact]
    public void Picker_DoesNotInventTime_AndPreservesOldDraft() => OnSta(() =>
    {
        var picker = new RequestDateTimePicker { Clock = new EditorClock() };
        var date = (DatePicker)picker.FindName("DatePart");
        var hour = (ComboBox)picker.FindName("HourPart");
        var minute = (ComboBox)picker.FindName("MinutePart");
        Assert.Empty(picker.Text); Assert.Null(date.SelectedDate);
        Assert.Null(hour.SelectedItem); Assert.Null(minute.SelectedItem);
        picker.Text = "2026-10-15 08:12";
        Assert.Equal("2026-10-15 08:12", picker.Text);
        Assert.Equal(new DateTime(2026, 10, 15), date.SelectedDate);
        Assert.Equal("15/10/2026", date.Text);
        Assert.Equal("08", hour.SelectedItem); Assert.Equal("12", minute.SelectedItem);
        date.SelectedDate = new DateTime(2026, 10, 17);
        Assert.Equal("2026-10-17 08:12", picker.Text);
        Assert.True(date.BlackoutDates.Contains(new DateTime(2026, 10, 15)));
        picker.Text = "";
        date.SelectedDate = new DateTime(2026, 10, 17);
        Assert.Contains("--:--", picker.Text); // date alone is not silently midnight
        hour.SelectedItem = "23"; minute.SelectedItem = "05";
        Assert.Equal("2026-10-17 23:05", picker.Text);
        picker.Measure(new System.Windows.Size(320, double.PositiveInfinity));
        picker.Arrange(new System.Windows.Rect(0, 0, 320, picker.DesiredSize.Height));
        Assert.True(picker.DesiredSize.Width <= 320);
    });

    [Theory]
    [InlineData("100.000", "100")]
    [InlineData("50.500", "50.5")]
    [InlineData("0.025", "0.025")]
    [InlineData("0.02501", "0.02501")]
    public void NumberFormatting_PreservesExactValue(string input, string expected)
    {
        var number = decimal.Parse(input, CultureInfo.InvariantCulture);
        Assert.Equal(expected, RequestNumberDisplay.Format(number));
        Assert.Equal(number, decimal.Parse(RequestNumberDisplay.Format(number), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ReopenAndSave_KeepsQuantityWeightAndMoneyWithoutCollectingVolume() => OnSta(() =>
    {
        TransportRequestDetailResponse? persisted = null;
        var requests = new Requests { CreateResponse = input =>
        {
            persisted = Reply(input); return Task.FromResult(persisted);
        } };
        var vm = Editor(requests); Fill(vm);
        var lot = vm.CargoLots[0];
        lot.QuantityText = "50.500"; lot.WeightKgText = "100.000";
        lot.VolumeM3Text = "0.025"; lot.DeclaredValueText = "123456.78";
        vm.SaveCommand.Execute(null);
        Assert.NotNull(persisted);
        requests.DetailResponse = _ => Task.FromResult(persisted);
        UpdateTransportRequestDraftRequest? captured = null;
        requests.UpdateResponse = (_, input) => { captured = input; return Task.FromResult(Reply(input)); };
        var reopened = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        reopened.InitializeAsync(1, default).GetAwaiter().GetResult();
        var opened = reopened.CargoLots.Single(l => l.WeightKgText == "100");
        Assert.Equal("50.5", opened.QuantityText); Assert.Empty(opened.VolumeM3Text);
        reopened.SaveCommand.Execute(null);
        Assert.NotNull(captured);
        var saved = captured.CargoLots.Single(l => l.WeightKg == 100m);
        Assert.Equal(50.500m, saved.Quantity);
        Assert.Null(saved.VolumeM3);
        Assert.Equal(123456.78m, saved.DeclaredValue);
    });

    [Fact]
    public void UnchangedTimeDisplay_DoesNotTruncateStoredSeconds() => OnSta(() =>
    {
        var at = DateTimeOffset.Parse("2026-10-20T01:00:59.123Z");
        var detail = Reply(new CreateTransportRequestDraftRequest { CustomerId = 1 })
            with { RequestedPickupAt = at, RequestedDeliveryAt = at.AddHours(1) };
        UpdateTransportRequestDraftRequest? captured = null;
        var requests = new Requests
        {
            DetailResponse = _ => Task.FromResult(detail),
            UpdateResponse = (_, input) => { captured = input; return Task.FromResult(Reply(input)); }
        };
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(1, default).GetAwaiter().GetResult();
        Assert.Equal("2026-10-20 08:00", vm.RequestedPickupText);
        vm.SaveCommand.Execute(null);
        Assert.NotNull(captured);
        Assert.Equal(at, captured.RequestedPickupAt);
        Assert.Equal(at.AddHours(1), captured.RequestedDeliveryAt);
    });
}

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact]
    public Task AiProposalEditorPreservesMissingRowsIdentityReceiptsAndTimestampPrecision() => OnStaAsync(async () =>
    {
        var requests = new Requests();
        var vm = new TransportRequestEditorViewModel(requests, new Customers());
        var pickup = Guid.NewGuid(); var delivery = Guid.NewGuid(); var lot = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow.AddDays(30).AddTicks(1234);
        await vm.InitializeProposalAsync(new() { CustomerId = 1, RequestedPickupAt = time,
            Stops = [new() { ClientKey = pickup, StopType = "PICKUP", SequenceNumber = 1, Address = "Địa chỉ lấy fixture",
                ContactName = "Fixture", ContactPhone = "0901234567", Latitude = 10.77m, Longitude = 106.69m, LocationConfirmationToken = "fixture-receipt" },
                new() { ClientKey = delivery, StopType = "DELIVERY", SequenceNumber = 2, Address = "Địa chỉ giao fixture" }],
            CargoLots = [new() { ClientKey = lot, CargoName = "Hàng còn thiếu kg", Unit = "Thùng", Quantity = 2,
                PickupStopKey = pickup, DeliveryStopKey = delivery }] }, CancellationToken.None);
        var captured = vm.CaptureProposal(); Assert.NotNull(captured); Assert.Equal(time.ToUniversalTime(), captured.RequestedPickupAt);
        Assert.Equal(new[] { pickup, delivery }, captured.Stops.Select(s => s.ClientKey));
        Assert.Equal("fixture-receipt", captured.Stops[0].LocationConfirmationToken);
        var cargo = Assert.Single(captured.CargoLots); Assert.Equal(lot, cargo.ClientKey); Assert.Null(cargo.WeightKg);
        Assert.Equal(pickup, cargo.PickupStopKey); Assert.Equal(delivery, cargo.DeliveryStopKey); Assert.Equal(0, requests.Calls);
        vm.CargoLots[0].WeightKgText = "không phải số";
        Assert.Null(vm.CaptureProposal()); Assert.Equal("không phải số", vm.CargoLots[0].WeightKgText); Assert.Equal(0, requests.Calls);
    });
}
