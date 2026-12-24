using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.RegularCustomers;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests.RegularCustomers;

public sealed class RegularCustomerViewModelTests
{
    [Theory]
    [InlineData("25:00")]
    [InlineData("24:00")]
    [InlineData("10:60")]
    [InlineData("")]
    public void Template_schedule_rejects_invalid_clock_times(string time)
    {
        Assert.Null(CreateFromTemplateWindow.Combine(new DateTime(2026, 12, 19), time));
    }

    [Fact]
    public void Template_schedule_allows_omitted_date_and_last_minute()
    {
        Assert.Null(CreateFromTemplateWindow.Combine(null, "25:00"));
        var date = new DateTime(2026, 12, 19);
        Assert.Equal(date.AddHours(23).AddMinutes(59),
            CreateFromTemplateWindow.Combine(date, "23:59")?.LocalDateTime);
    }

    private sealed class TestSession(string role) : IAuthenticationSession
    {
        public long? AccountId => 1;
        public string? Username => "tester";
        public string? Role => role;
        public string? AccessToken => "tok";
        public DateTimeOffset? AccessTokenExpiresAt => DateTimeOffset.UtcNow.AddHours(1);
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => true;
        public void Set(LoginResponse response) { }
        public void Update(CurrentUserResponse user) { }
        public void Clear() { }
    }

    private sealed class StubCustomerApi : ICustomerApiClient
    {
        public List<string?> Searches { get; } = [];
        public Task<IReadOnlyList<CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default)
        {
            Searches.Add(search);
            return Task.FromResult<IReadOnlyList<CustomerLookupItem>>(
            [
                new CustomerLookupItem(1, "CUS001", "Khách quen 1", true, "0901111111", "c1@example.invalid", true, 10, "FWA000010", DateTimeOffset.UtcNow.AddDays(5)),
                new CustomerLookupItem(2, "CUS002", "Khách quen 2", true, "0902222222", "c2@example.invalid", true, null, null, null)
            ]);
        }
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long v, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubRegularApi : IRegularCustomerApiClient
    {
        public Func<long, CancellationToken, Task<FrameworkAgreementResponse?>>? ActiveHandler { get; set; }
        public Task<IReadOnlyList<FrameworkAgreementResponse>> GetAgreementsAsync(long? customerId = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<FrameworkAgreementResponse>>(
            [
                new FrameworkAgreementResponse(10, "FWA000010", customerId ?? 1, "CUS001", "Khách quen 1",
                    "ACTIVE", "EXPIRED", false,
                    DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddMinutes(-5),
                    1, "Xe 1T", "Hết hạn", null, DateTimeOffset.UtcNow.AddDays(-10), 1, 2,
                    DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-1))
            ]);
        public Task<FrameworkAgreementResponse?> GetActiveAgreementAsync(long customerId, CancellationToken ct = default)
            => ActiveHandler is not null ? ActiveHandler(customerId, ct) : Task.FromResult<FrameworkAgreementResponse?>(null);
        public Task<FrameworkAgreementResponse> CreateAgreementAsync(CreateFrameworkAgreementRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> UpdateAgreementAsync(long id, UpdateFrameworkAgreementRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> ActivateAgreementAsync(long id, long v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> SuspendAgreementAsync(long id, long v, string reason, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> ResumeAgreementAsync(long id, long v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> TerminateAgreementAsync(long id, long v, string reason, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> MarkAgreementExpiredAsync(long id, long v, CancellationToken ct = default)
            => throw new AuthenticationApiException("Timeout", isTimeout: true) { OutcomeUnknown = true };
        public Task<IReadOnlyList<SavedAddressResponse>> GetSavedAddressesAsync(long customerId, bool inc = false, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SavedAddressResponse>>([]);
        public Task<SavedAddressResponse> CreateSavedAddressAsync(long c, UpsertSavedAddressRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SavedAddressResponse> UpdateSavedAddressAsync(long c, long a, UpsertSavedAddressRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateSavedAddressAsync(long c, long a, long v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> IssueSavedAddressLocationConfirmationAsync(long c, long a, Guid k, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetTemplatesAsync(long customerId, bool inc = false, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OrderTemplateSummaryResponse>>(
            [
                new OrderTemplateSummaryResponse(7, customerId, "TPL000007", "Mẫu tuyến Q1", 1, "Xe 1T", true, 2, 1, 100m, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            ]);
        public Task<OrderTemplateDetailResponse> GetTemplateByIdAsync(long c, long t, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OrderTemplateDetailResponse> CreateTemplateAsync(long c, UpsertOrderTemplateRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OrderTemplateDetailResponse> UpdateTemplateAsync(long c, long t, UpsertOrderTemplateRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateTemplateAsync(long c, long t, long v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RoutePricingVehicle>> GetRoutePricingVehiclesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RoutePricingVehicle>>([]);
    }

    private sealed class StubRequestApi : ITransportRequestApiClient
    {
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery q, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id, UpdateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPicker : IRequestStopLocationPicker
    {
        public Task<RequestLocationsSelection?> PickAsync(RequestStopLocationRequest r, Window owner, Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply, CancellationToken ct = default)
            => Task.FromResult<RequestLocationsSelection?>(null);
    }

    [Fact]
    public void ClearingCustomerSearchRestoresLookupWithoutRepeatedWhitespaceReads() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new StubCustomerApi();
        var vm = new RegularCustomerViewModel(new StubRegularApi(), api, new TestSession("Staff"));
        var view = new RegularCustomerView(vm, new StubRegularApi(), new StubRequestApi(), new StubPicker());
        var window = new Window { Content = view, Width = 1000, Height = 640, ShowInTaskbar = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();
            var search = (System.Windows.Controls.TextBox)view.FindName("CustomerSearchBox");
            search.Text = "Khách quen 1";
            await vm.LoadCustomersAsync();
            var before = api.Searches.Count;
            search.Clear();
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(before + 1, api.Searches.Count);
            Assert.Equal("", api.Searches[^1]);
            Assert.Equal(2, vm.Customers.Count);
            search.Text = " ";
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(before + 1, api.Searches.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_sees_read_only_workspace_and_can_create_order_from_template() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var vm = new RegularCustomerViewModel(new StubRegularApi(), new StubCustomerApi(), new TestSession("Staff"));
        await vm.LoadCustomersAsync();
        await vm.LoadCustomerDataAsync();

        Assert.False(vm.IsAdmin);
        Assert.Equal(Visibility.Collapsed, vm.AdminVisibility);
        Assert.False(vm.CanMutate);
        Assert.False(vm.CanMarkSelectedExpired);
        Assert.True(vm.CanCreateOrderFromTemplate);

        var view = new RegularCustomerView(vm, new StubRegularApi(), new StubRequestApi(), new StubPicker());
        var win = new Window { Content = view, Width = 1000, Height = 640, ShowInTaskbar = false };
        try
        {
            win.Show();
            await RedeliveryWorkflowTests.Idle();
            WeightOnlyUiAssertions.NoVolumeFields(view);
            var tabs = Assert.Single(RedeliveryWorkflowTests.All<System.Windows.Controls.TabControl>(view));
            Assert.Same(view.FindResource("WorkspaceTabControl"), tabs.Style);
            var picker = Assert.IsType<System.Windows.Controls.ComboBox>(view.FindName("CustomerPicker"));
            Assert.Same(view.FindResource("WorkspaceChoiceFilter"), picker.Style);
        }
        finally { win.Close(); }
    });

    [Theory]
    [InlineData("ACTIVE", "Agreement", "Đang hiệu lực")]
    [InlineData("SUSPENDED", "Agreement", "Tạm ngưng")]
    [InlineData("EXPIRED", "Agreement", "Hết hạn")]
    [InlineData("TERMINATED", "Agreement", "Đã chấm dứt")]
    [InlineData("COMPANY", "Handling", "Thuê công ty bốc/dỡ")]
    [InlineData("CUSTOMER", "Handling", "Khách tự bố trí bốc/dỡ")]
    public void Customer_grid_displays_localized_labels_for_backend_codes(string code, string field, string label)
    {
        var converter = new RegularCustomerDisplayConverter();
        Assert.Equal(label, converter.Convert(code, typeof(string), field, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Admin_can_mark_expired_locks_on_OutcomeUnknown_and_clears_lock_on_reload() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new StubRegularApi();
        var vm = new RegularCustomerViewModel(api, new StubCustomerApi(), new TestSession("Admin"));
        await vm.LoadCustomersAsync();
        await vm.LoadCustomerDataAsync();

        Assert.True(vm.CanMarkSelectedExpired);
        await vm.ExecuteAgreementActionAsync(
            () => api.MarkAgreementExpiredAsync(vm.SelectedAgreement!.Id, vm.SelectedAgreement.RowVersion),
            "Done");

        Assert.True(vm.OutcomeUnknownLock);
        Assert.False(vm.CanMutate);
        Assert.False(vm.CanMarkSelectedExpired);
        Assert.False(vm.CanCreateOrderFromTemplate);

        // Explicit reload/readback clears the OutcomeUnknown write lock.
        await vm.LoadCustomerDataAsync();
        Assert.False(vm.OutcomeUnknownLock);
        Assert.True(vm.CanMutate);
    });

    [Fact]
    public void Stale_async_load_is_cancelled_when_customer_switches() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTcs = new TaskCompletionSource<FrameworkAgreementResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken slowToken = default;

        var api = new StubRegularApi
        {
            ActiveHandler = (customerId, ct) =>
            {
                if (customerId == 1)
                {
                    slowToken = ct;
                    slowStarted.TrySetResult();
                    return slowTcs.Task;
                }
                return Task.FromResult<FrameworkAgreementResponse?>(new FrameworkAgreementResponse(
                    22, "FWA000022", 2, "CUS002", "Khách quen 2",
                    "ACTIVE", "ACTIVE", true,
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30),
                    1, "Xe 1T", null, null, DateTimeOffset.UtcNow.AddDays(-1), 1, 1,
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(-1)));
            }
        };

        var vm = new RegularCustomerViewModel(api, new StubCustomerApi(), new TestSession("Admin"));
        await vm.LoadCustomersAsync();
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        vm.SelectedCustomer = vm.Customers[1];
        await Task.Delay(50);
        Assert.True(slowToken.IsCancellationRequested);
        slowTcs.TrySetResult(null);
        await Task.Delay(50);
        Assert.Equal("FWA000022", vm.ActiveAgreement?.AgreementNumber);
    });
}
