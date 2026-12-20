using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests.RegularCustomers;

public sealed class FastTrackApprovalAndFinalPaymentWpfTests
{
    private sealed class TestSession : IAuthenticationSession
    {
        public long? AccountId => 7;
        public string? Username => "admin";
        public string? Role => "Admin";
        public string? AccessToken => "admin-token";
        public DateTimeOffset? AccessTokenExpiresAt => DateTimeOffset.UtcNow.AddHours(1);
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => true;
        public void Set(LoginResponse response) { }
        public void Update(CurrentUserResponse user) { }
        public void Clear() { }
    }

    private sealed class FakeRequestApi : ITransportRequestApiClient
    {
        public ApproveTransportRequestRequest? LastApprove { get; private set; }
        public bool FailApproveUnknown { get; set; }

        public Task<FastTrackPricingPreviewResponse> GetFastTrackPricingPreviewAsync(long requestId, long? vehicleTypeId = null, CancellationToken ct = default)
        {
            var vt = vehicleTypeId ?? 1;
            var total = vt == 2 ? 420_000m : 250_000m;
            return Task.FromResult(new FastTrackPricingPreviewResponse(
                requestId, 10, "FWA000010", vt, vt == 2 ? "Xe 2.5T" : "Xe 1T", total,
                new QuotationRouteBasis(1, vt, vt == 2 ? "Xe 2.5T" : "Xe 1T", 12m, total - 50_000m, 0, 30_000m, [])
                {
                    Handling = new HandlingPriceBasis(1, DateTimeOffset.UtcNow, [new HandlingPointBasis(1, 1, "PICKUP", "123 St", "COMPANY", 100m, 0m, 500m, 50_000m)])
                },
                $"receipt-vt-{vt}",
                DateTimeOffset.UtcNow.AddMinutes(30)));
        }

        public Task<TransportRequestDetailResponse> ApproveAsync(long id, ApproveTransportRequestRequest input, CancellationToken ct = default)
        {
            LastApprove = input;
            if (FailApproveUnknown)
            {
                throw new AuthenticationApiException("Timeout") { OutcomeUnknown = true };
            }

            return Task.FromResult(new TransportRequestDetailResponse(
                new TransportRequestSummaryResponse(
                    id, "REQ-FT", 1, "Khách quen", "ReadyForDispatch", "FixedForm", "Normal",
                    100m, 0m, 1, 1, 1, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
                { FrameworkAgreementId = 10, FrameworkAgreementNumber = "FWA000010", AgreedTotalAmount = 420_000m },
                "a@example.invalid", true, true, null, "InArea", null, null, null, [], []));
        }

        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery q, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id, UpdateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> serve) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => serve(request, token);
    }

    [Fact]
    public void RequestReviewDialog_loads_fast_track_preview_updates_receipt_on_vehicle_change_and_locks_on_OutcomeUnknown() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new FakeRequestApi();
        var coordinator = new RequestReviewCoordinator(api, new TestSession());
        var target = new RequestReviewTarget(88, "REQ-FT", 1, "PendingReview", "Normal", IsFastTrack: true);
        var vehicles = new[]
        {
            new RoutePricingVehicle(1, "Xe 1T", 1000m),
            new RoutePricingVehicle(2, "Xe 2.5T", 2500m)
        };
        var vm = new RequestReviewDialogViewModel(coordinator, target, RequestReviewAction.Approve, [], vehicles, 1);
        Assert.False(vm.CanConfirm);

        await vm.LoadFastTrackPreviewAsync();
        Assert.True(vm.CanConfirm);
        Assert.Equal("receipt-vt-1", vm.PricingPreview?.RoutePricingReceipt);

        vm.SelectedVehicleTypeId = 2;
        for (var i = 0; i < 30 && vm.PricingPreview?.RoutePricingReceipt != "receipt-vt-2"; i++)
        {
            await Idle();
            await Task.Delay(10);
        }
        Assert.Equal("receipt-vt-2", vm.PricingPreview?.RoutePricingReceipt);

        api.FailApproveUnknown = true;
        await vm.ConfirmAsync();
        Assert.False(vm.CanConfirm);
        Assert.Equal("receipt-vt-2", api.LastApprove?.RoutePricingReceipt);
        Assert.Contains("Chưa xác định", vm.Error);

        var dialog = new RequestReviewDialog(vm);
        WeightOnlyUiAssertions.NoVolumeFields(dialog);
        dialog.Close();
    });

    [Fact]
    public void FinalPaymentView_handles_framework_order_with_null_contract_id_and_reuses_unconfirmedManual() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var manualBodies = new List<JsonElement>();
        var emailBodies = new List<JsonElement>();
        var manualCallCount = 0;
        var row = new
        {
            requestId = 91,
            requestCode = "REQ-91",
            contractNumber = "FWA000010",
            customerName = "Khách quen",
            totalAmount = 350_000m,
            state = "waiting",
            isFramework = true,
            frameworkAgreementId = 10,
            frameworkAgreementNumber = "FWA000010"
        };
        var detail = new
        {
            evidence = new
            {
                rootRequestId = 91,
                rootRequestCode = "REQ-91",
                rootStatus = "COMPLETED",
                rootStarted = true,
                rootObligationsComplete = true,
                rootTripsCompleted = true,
                currentContractActive = false,
                currentContractId = (long?)null,
                frameworkAgreementId = 10,
                frameworkAgreementNumber = "FWA000010",
                agreedTotalAmount = 350_000m,
                frameworkSettlementReady = true,
                rootRowVersion = 5,
                basis = "fw-basis-91"
            },
            contract = new
            {
                id = (long?)null,
                contractNumber = "FWA000010",
                customerName = "Khách quen",
                email = "fw@example.invalid",
                totalAmount = 350_000m,
                depositAmount = 0m,
                isFramework = true,
                frameworkAgreementId = 10,
                frameworkAgreementNumber = "FWA000010"
            },
            depositPaid = 0m,
            remaining = 350_000m,
            canRecordManual = true,
            outsidePaymentAttemptId = 301,
            canSendEmail = true,
            canCheckVnPay = false,
            emailBlockedReason = (string?)null,
            history = Array.Empty<object>(),
            emails = Array.Empty<object>(),
            providerEvents = Array.Empty<object>()
        };

        using var http = new HttpClient(new Handler(async (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/final-payments", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { row }) };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/91", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(detail) };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/91/manual", StringComparison.Ordinal))
            {
                manualBodies.Add(JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync()));
                manualCallCount++;
                return new HttpResponseMessage(manualCallCount == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.NoContent);
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/91/email", StringComparison.Ordinal))
            {
                emailBodies.Add(JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync()));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        { BaseAddress = new Uri("https://fixture.invalid/") };

        var prompts = new List<string>();
        var view = new FinalPaymentView(http, new TestSession(), prompt => { prompts.Add(prompt); return true; });
        var window = new Window { Content = view, Width = 1200, Height = 700, ShowInTaskbar = false };
        try
        {
            window.Show();
            for (var i = 0; i < 80; i++)
            {
                await Idle();
                if (((TextBlock)view.FindName("IdentityTitle")!).Text.Contains("HĐNT · FWA000010")) break;
                await Task.Delay(10);
            }

            Assert.Contains("HĐNT · FWA000010", ((TextBlock)view.FindName("IdentityTitle")!).Text);
            Assert.Equal(Visibility.Collapsed, ((Button)view.FindName("OpenContractButton")!).Visibility);
            Assert.Contains("Miễn cọc", ((TextBlock)view.FindName("DepositInfo")!).Text);

            // First Manual click gets 500 -> captures unconfirmedManual.
            ((System.Windows.Controls.Button)view.FindName("ManualButton")!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 80 && manualBodies.Count < 1; i++) { await Idle(); await Task.Delay(10); }
            await Idle();
            // Second Manual click must reuse the EXACT same CommandId and send contractId = null, frameworkAgreementId = 10.
            ((System.Windows.Controls.Button)view.FindName("ManualButton")!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 80 && manualBodies.Count < 2; i++) { await Idle(); await Task.Delay(10); }
            await Idle();

            Assert.Equal(2, manualBodies.Count);
            Assert.Equal(JsonValueKind.Null, manualBodies[0].GetProperty("contractId").ValueKind);
            Assert.Equal(10, manualBodies[0].GetProperty("frameworkAgreementId").GetInt64());
            Assert.Contains("ngoài kênh", prompts[0]);
            Assert.All(manualBodies, body => Assert.Equal(301, body.GetProperty("outsidePaymentAttemptId").GetInt64()));
            Assert.Equal(manualBodies[0].GetProperty("commandId").GetString(), manualBodies[1].GetProperty("commandId").GetString());

            // Email button sends contractId = null and frameworkAgreementId = 10.
            ((System.Windows.Controls.Button)view.FindName("EmailButton")!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 80 && emailBodies.Count < 1; i++) { await Idle(); await Task.Delay(10); }
            Assert.Single(emailBodies);
            Assert.Equal(JsonValueKind.Null, emailBodies[0].GetProperty("contractId").ValueKind);
            Assert.Equal(10, emailBodies[0].GetProperty("frameworkAgreementId").GetInt64());

            WeightOnlyUiAssertions.NoVolumeFields(view);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CreateFromTemplateWindow_FormatsCodeAndName_AndFiltersRegularSuggestions()
    {
        var items = Enumerable.Range(1, 12)
            .Select(i => new Logistics.Contracts.Staff.CustomerLookupItem(
                i,
                $"CUS{i:D6}",
                i == 1 ? "Tuấn Tess" : $"Khách {i}",
                EligibleForRequest: true,
                IsRegular: i != 2))
            .ToArray();

        var suggestions = Logistics.Admin.Wpf.Views.RegularCustomers.CreateFromTemplateWindow.BuildSuggestions(items);

        Assert.Equal(8, suggestions.Count);
        Assert.Equal("CUS000001 · Tuấn Tess", suggestions[0].DisplayText);
        Assert.DoesNotContain(suggestions, s => s.Customer.Id == 2);
        Assert.All(suggestions, s => Assert.True(s.Customer.IsRegular));
    }
}
