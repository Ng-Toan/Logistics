using System.Net;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Customers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    private static TransportRequestImportResult ExcelInput()
    {
        var pickup = Guid.NewGuid(); var other = Guid.NewGuid(); var delivery = Guid.NewGuid();
        return new()
        {
            TemplateVersion = 1, CustomerCode = "CUS000001", Customer = new(1, "CUS000001", "Fixture"),
            Stops = [new() { ClientKey = pickup, Code = "L1", Row = 2, StopType = "PICKUP", SequenceNumber = 1,
                HandlingProvider = "CUSTOMER", ContactName = "Người lấy", ContactPhone = "0901234567", Address = "Địa chỉ lấy" },
                new() { ClientKey = other, Code = "L2", Row = 3, StopType = "PICKUP", SequenceNumber = 2,
                    HandlingProvider = "CUSTOMER", ContactName = "Người lấy khác", ContactPhone = "0901234567", Address = "Địa chỉ lấy khác" },
                new() { ClientKey = delivery, Code = "G1", Row = 4, StopType = "DELIVERY", SequenceNumber = 3,
                    HandlingProvider = "CUSTOMER", ContactName = "Người nhận", ContactPhone = "0912345678", Address = "Địa chỉ giao" }],
            CargoLots = [new() { Code = "LO1", Row = 2, CargoName = "Hàng thứ nhất", Unit = "kiện", Quantity = 10, WeightKg = 100,
                PickupStopKey = pickup, DeliveryStopKey = delivery, PickupStopCode = "L1", DeliveryStopCode = "G1" },
                new() { Code = "LO2", Row = 3, CargoName = "Hàng thứ hai", Unit = "kiện", Quantity = 2, WeightKg = 20,
                    PickupStopKey = pickup, DeliveryStopKey = delivery, PickupStopCode = "L1", DeliveryStopCode = "G1" }]
        };
    }
    private static TransportRequestEditorViewModel ExcelEditor(TransportRequestImportResult input, Requests? api = null)
    {
        var vm = new TransportRequestEditorViewModel(api ?? new Requests(), new Customers(), new EditorClock());
        Assert.True(vm.InitializeFromExcelAsync(input).GetAwaiter().GetResult()); return vm;
    }
    private static TransportRequestDetailResponse ExcelReply(TransportRequestDraftInput input)
        => Reply(input) with { Request = Summary() with { SourceType = "Excel" } };

    [Fact] public void ExcelApply_PreservesGraphSourcePhoneAndUnsavedStateWithoutAnyWrites() => OnSta(() =>
    {
        var input = ExcelInput(); var api = new Requests(); var vm = ExcelEditor(input, api);
        Assert.Equal("Excel", vm.SourceType); Assert.True(vm.HasUnsavedChanges); Assert.True(vm.CanChooseCustomer);
        Assert.Equal(input.Stops.Select(s => s.ClientKey), vm.Stops.Select(s => s.ClientKey));
        Assert.Equal(input.CargoLots.Select(l => l.ClientKey), vm.CargoLots.Select(l => l.ClientKey));
        Assert.All(vm.CargoLots, l => Assert.Equal(vm.Stops[0].ClientKey, l.PickupStopKey));
        Assert.All(vm.Stops, s => { Assert.Null(s.Id); Assert.Empty(s.LatitudeText); Assert.Empty(s.LongitudeText); Assert.Null(s.LocationConfirmedAt); Assert.Null(s.LocationConfirmationToken); });
        Assert.Equal("0901234567", vm.Stops[0].ContactPhone); Assert.Equal(0, api.Calls);
        Assert.Empty(vm.ValidationMessages); Assert.Contains(vm.ValidationIssues, i => i.Severity == "Warning");
        vm.InitializeAsync().GetAwaiter().GetResult(); Assert.Equal(3, vm.Stops.Count); Assert.True(vm.HasUnsavedChanges);
    });

    [Fact] public void ExcelRawErrorsAndUnresolvedLinks_AreKeptAndRevalidatedAfterEditing() => OnSta(() =>
    {
        var input = ExcelInput(); input.Customer = null; input.CustomerCode = "UNKNOWN";
        input.RequestedPickupAt = null; input.RawValues["Thời gian lấy dự kiến"] = "ngày sai";
        input.CargoLots[0].Quantity = null; input.CargoLots[0].RawValues["Số lượng"] = "=1+2";
        input.CargoLots[0].DeliveryStopKey = null; input.CargoLots[0].DeliveryStopCode = "G99";
        input.Issues.Add(new("FormulaNotAllowed", "Error", "Sheet Lô hàng, dòng 2, cột Số lượng: không nhận công thức.", "Lô hàng", 2, "Số lượng", "CargoLots[0].Quantity"));
        var vm = ExcelEditor(input);
        Assert.Null(vm.SelectedCustomerId); Assert.Null(vm.CargoLots[0].DeliveryStopKey);
        Assert.Equal("=1+2", vm.CargoLots[0].QuantityText); Assert.Equal("ngày sai", vm.RequestedPickupText);
        Assert.Contains("G99", vm.CargoLots[0].ImportReferenceText);
        vm.CargoLots[0].CargoName = "Đổi trường không liên quan";
        Assert.Contains(vm.ValidationIssues, i => i.Field == "QuantityText" && i.Message.Contains("công thức"));
        vm.CargoLots[0].QuantityText = "2.5"; vm.CargoLots[0].DeliveryStopKey = vm.Stops[2].ClientKey;
        vm.RequestedPickupText = ""; vm.SelectedCustomerId = 1;
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
        Assert.All(vm.Stops, s => { s.LatitudeText = "10"; s.LongitudeText = "106"; });
        Assert.Contains(vm.ValidationIssues, i => i.Severity == "Warning" && i.Message.Contains("bản đồ"));
        foreach (var s in vm.Stops) s.SetLocationReceipt("test-receipt");
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Message.Contains("Chọn và xác nhận"));
    });

    [Fact] public void ExcelInvalidOrderTypeCodesAndNumbersHaveEditableFields() => OnSta(() =>
    {
        var input = ExcelInput(); input.Stops[0].SequenceNumber = null; input.Stops[0].RawValues["Thứ tự"] = "một";
        input.Stops[0].StopType = null; input.Stops[0].RawValues["Loại điểm"] = "sai loại";
        input.Stops[0].Code = "bad code"; input.CargoLots[0].DeclaredValue = null;
        input.CargoLots[0].RawValues["Giá trị khai báo"] = "1.001";
        var vm = ExcelEditor(input); var stop = vm.Stops[0];
        Assert.Equal("một", stop.SequenceText); Assert.Equal("sai loại", stop.StopTypeText);
        Assert.Contains(vm.ValidationIssues, i => ReferenceEquals(i.Row, stop) && i.Field == "SequenceText");
        stop.SequenceText = "1"; stop.StopTypeText = "Lấy"; stop.ImportCode = "L1";
        vm.CargoLots[0].DeclaredValueText = "9999999999999999.99";
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
        Assert.Equal("9999999999999999.99", vm.CargoLots[0].DeclaredValueText);
    });

    [Fact] public void ExcelSave_UsesExcelSource_AndWarningDoesNotBlockDraft() => OnSta(() =>
    {
        var api = new Requests { CreateResponse = input =>
        { Assert.Equal("Excel", input.SourceType); Assert.Null(input.Stops[0].LocationConfirmationToken); return Task.FromResult(ExcelReply(input)); } };
        var vm = ExcelEditor(ExcelInput(), api);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; }
        vm.CargoLots[0].CargoName = "Sửa bằng tay vẫn nguồn Excel";
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, api.Calls); Assert.NotNull(vm.SavedResult); Assert.Equal("Excel", vm.SourceType);
    });

    [Fact] public void ExcelSuccessfulCreateThenSubmitError_RetriesUpdateWithSavedIdsAndVersion() => OnSta(() =>
    {
        var updates = 0;
        var api = new Requests { CreateResponse = input => Task.FromResult(ExcelReply(input)),
            SubmitResponse = (_, _) => throw new AuthenticationApiException("Dữ liệu cần sửa", HttpStatusCode.BadRequest),
            UpdateResponse = (id, input) => { updates++; Assert.Equal(1, id); Assert.Equal(7, input.RowVersion);
                Assert.All(input.Stops, s => Assert.NotNull(s.Id)); return Task.FromResult(ExcelReply(input)); } };
        var vm = ExcelEditor(ExcelInput(), api);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; stop.SetLocationReceipt("fixture"); }
        vm.SubmitCommand.Execute(null);
        Assert.NotNull(vm.LastPersistedResult); Assert.Null(vm.SavedResult); Assert.True(vm.CanEdit);
        vm.SaveCommand.Execute(null); Assert.Equal(1, api.Calls); Assert.Equal(1, updates);
    });

    [Theory][InlineData("Manual", "Normal", true)][InlineData("Excel", "Normal", true)]
    [InlineData("FixedForm", "Normal", false)][InlineData("Excel", "Redelivery", false)]
    public void DraftEditingOnlyAddsExcelNormal(string source, string type, bool editable) => OnSta(() =>
    {
        var summary = Summary() with { SourceType = source, RequestType = type };
        Assert.Equal(editable, new TransportRequestListItem(summary).CanEditDraft);
        var api = new Requests { DetailResponse = _ => Task.FromResult(new TransportRequestDetailResponse(summary,
            "fixture@example.invalid", true, true, null, "InArea", null, null, null, [], [])) };
        var vm = new TransportRequestEditorViewModel(api, new Customers(), new EditorClock());
        vm.InitializeAsync(1).GetAwaiter().GetResult(); Assert.Equal(editable, vm.CanEdit);
        if (editable) { Assert.Equal(source, vm.SourceType); Assert.False(vm.HasUnsavedChanges); }
    });

    private sealed class PendingExcelCustomers(Task<IReadOnlyList<CustomerResponse>> pending) : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => pending;
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void ExcelWaitsForBackgroundData_AndRechecksCustomerEligibility(bool eligible) => OnSta(() =>
    {
        var pending = new TaskCompletionSource<IReadOnlyList<CustomerResponse>>();
        var vm = new TransportRequestEditorViewModel(new Requests(), new PendingExcelCustomers(pending.Task), new EditorClock());
        var input = ExcelInput(); var initializing = vm.InitializeFromExcelAsync(input);
        Assert.Empty(vm.Stops); Assert.False(initializing.IsCompleted);
        var customer = new Customers().GetListAsync().Result.Single();
        pending.SetResult([customer with { IsActive = eligible }]);
        Assert.True(initializing.GetAwaiter().GetResult()); Assert.Equal(3, vm.Stops.Count);
        Assert.Equal(eligible ? 1L : null, vm.SelectedCustomerId);
        if (!eligible) Assert.Contains(vm.ValidationIssues, i => i.Field == "CustomerId");
    });

    [Fact] public void ExcelRawDateIsVisibleEditableInActualPickerAndCloseIsDirty() => OnSta(() =>
    {
        var input = ExcelInput(); input.RawValues["Thời gian lấy dự kiến"] = "99/10/2026 08:00";
        var vm = ExcelEditor(input); using var window = new WindowScope(new TransportRequestEditorWindow(vm, confirmDiscard: () => true));
        var root = (FrameworkElement)window.Window.Content;
        Layout(root, 1100, 760);
        var picker = Visuals<RequestDateTimePicker>(root).First(p => p.Text == "99/10/2026 08:00");
        Assert.True(picker.AllowRawText);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)picker.FindName("RawTextPanel")).Visibility);
        Assert.Equal(picker.Text, ((TextBox)picker.FindName("RawDateInput")).Text);
        Assert.True(vm.HasUnsavedChanges);
        vm.RequestedPickupText = ""; Layout(root, 1100, 760);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)picker.FindName("RawTextPanel")).Visibility);
    });
    private sealed class WindowScope(Window window) : IDisposable
    { public Window Window { get; } = window; public void Dispose() => Window.Close(); }

    [Fact] public void ExcelUnresolvedCustomerAndStopsNeverSelectFirstItemInActualControls() => OnSta(() =>
    {
        var input = ExcelInput(); input.Customer = null; input.CustomerCode = "UNKNOWN";
        input.CargoLots[0].PickupStopKey = input.CargoLots[0].DeliveryStopKey = null;
        var vm = ExcelEditor(input);
        using var scope = new WindowScope(new TransportRequestEditorWindow(vm, confirmDiscard: () => true));
        var root = (FrameworkElement)scope.Window.Content; Layout(root, 1100, 760);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CustomerInput")).SelectedIndex);
        Assert.Null(vm.SelectedCustomerId);
        vm.SelectedTabIndex = 2; Layout(root, 1100, 760);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CargoPickup")).SelectedIndex);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CargoDelivery")).SelectedIndex);
        Assert.Null(vm.CargoLots[0].PickupStopKey); Assert.Null(vm.CargoLots[0].DeliveryStopKey);
    });

    [Fact] public void ExcelLiveErrorsStayAtTheirFieldUntilActuallyFixed() => OnSta(() =>
    {
        var input = ExcelInput(); var vm = ExcelEditor(input);
        vm.RequestedPickupText = "ngày sai";
        Assert.NotEmpty(vm.RequestedPickupError);
        vm.SelectedCustomerId = 999;
        Assert.NotEmpty(vm.CustomerError);
        vm.Stops[1].SequenceText = "1";
        Assert.Contains(vm.ValidationIssues, i => i.Row == vm.Stops[1] && i.Field == "SequenceText");
        vm.CargoLots[0].CargoName = "Đổi tên hàng không xóa lỗi ngày hay khách";
        Assert.NotEmpty(vm.RequestedPickupError); Assert.NotEmpty(vm.CustomerError);
        vm.RequestedPickupText = ""; vm.SelectedCustomerId = 1; vm.Stops[1].SequenceText = "2";
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
    });

    [Fact] public void ExcelTimesUseVietnamWallTimeAndPreserveOriginalSecondsWhenSaving() => OnSta(() =>
    {
        var input = ExcelInput(); var instant = DateTimeOffset.Parse("2030-10-27T01:30:45.123Z");
        input.RequestedPickupAt = instant; input.Stops[0].WindowStartAt = instant; input.Stops[0].WindowEndAt = instant.AddHours(1);
        var api = new Requests { CreateResponse = request =>
        {
            Assert.Equal(instant, request.RequestedPickupAt); Assert.Null(request.Stops[0].WindowStartAt);
            return Task.FromResult(ExcelReply(request));
        } };
        var vm = ExcelEditor(input, api); Assert.Equal("2030-10-27 08:30", vm.RequestedPickupText);
        Assert.Equal("2030-10-27 08:30", vm.Stops[0].WindowStartText);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; }
        vm.SaveCommand.Execute(null); Assert.Equal(1, api.Calls);
    });

    [Fact] public void ExcelMenuAndBusyCancelUseActualViewAndPackagedTemplate() => OnSta(() =>
    {
        var pending = new TaskCompletionSource<TransportRequestImportResult>();
        var api = new Requests { ImportResponse = _ => pending.Task, PageResponse = _ => Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25)) };
        var list = new TransportRequestListViewModel(api); var opened = 0;
        var run = list.ExcelImport.RunAsync(() => "fixture.xlsx", _ => { opened++; return Task.CompletedTask; });
        var view = new RequestView(list); Layout(view, 1000, 700);
        var create = (Button)view.FindName("CreateRequestButton");
        var cancel = (Button)view.FindName("CancelExcelImportButton");
        Assert.False(create.IsEnabled); Assert.True(cancel.IsEnabled);
        Assert.Equal(new[] { "Nhập thủ công", "Nhập từ Excel", "Tải mẫu Excel" }, create.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header));
        Assert.True(System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "Templates", "TransportRequest_Excel_V1.xlsx")));
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); pending.SetResult(new()); run.GetAwaiter().GetResult();
        Layout(view, 1000, 700); Assert.Equal(0, opened); Assert.True(create.IsEnabled);
    });
}
