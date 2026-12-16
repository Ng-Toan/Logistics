using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Quotations;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;

namespace Logistics.Admin.Wpf.Tests;

public sealed class QuotationApiClientDispatchTests
{
    [Fact] public async Task Revision_write_preserves_key_and_source_versions_without_auth_replay()
    {
        var client = Client(new Handler(async request => {
            Assert.Equal("/api/quotations/7/revisions", request.RequestUri!.AbsolutePath);
            Assert.Equal("revision-key-123", request.Headers.GetValues("Idempotency-Key").Single());
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Logistics.Auth.NoReplay"), out var noReplay) && noReplay);
            var input = await request.Content!.ReadFromJsonAsync<CreateQuotationRevisionRequest>();
            Assert.Equal(9, input!.SourceRowVersion); Assert.Equal(31, input.PendingContractId); Assert.Equal(5, input.ContractRowVersion);
            return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { detail = "Source changed" }) };
        }));
        await Assert.ThrowsAsync<AuthenticationApiException>(() => client.CreateRevisionAsync(7,
            new() { RequestId = 1, SourceRowVersion = 9, PendingContractId = 31, ContractRowVersion = 5 }, "revision-key-123"));
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request); }
    private static IQuotationApiClient Client(HttpMessageHandler handler)
    {
        var session = (IAuthenticationSession)Activator.CreateInstance(typeof(IQuotationApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "test-admin", "Admin", "test-access", DateTimeOffset.MaxValue, null, null, false));
        return (IQuotationApiClient)Activator.CreateInstance(typeof(IQuotationApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.QuotationApiClient", true)!,
            new HttpClient(handler) { BaseAddress = new("https://test.example.invalid/") }, session)!;
    }
    [Theory]
    [InlineData(false, "send")]
    [InlineData(true, "resend")]
    public async Task Dispatch_preserves_command_key_version_and_disables_automatic_http_replay(bool resend, string action)
    {
        var key = Guid.NewGuid().ToString("N");
        var client = Client(new Handler(async request =>
        {
            Assert.Equal("/api/quotations/7/" + action, request.RequestUri!.AbsolutePath);
            Assert.Equal(key, request.Headers.GetValues("Idempotency-Key").Single());
            Assert.Equal("test-access", request.Headers.Authorization!.Parameter);
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Logistics.Auth.NoReplay"), out var noReplay) && noReplay);
            var body = await request.Content!.ReadFromJsonAsync<QuotationDispatchRequest>();
            Assert.Equal(5, body!.RowVersion); Assert.True(body.ConfirmPossibleDuplicate);
            return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { detail = "Test stale version" }) };
        }));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.DispatchAsync(7, new() { RowVersion = 5, ConfirmPossibleDuplicate = true }, key, resend));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode); Assert.Contains("stale", error.Message);
    }
    [Fact]
    public async Task Missing_setup_detail_survives_service_unavailable_response()
    {
        var client = Client(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = JsonContent.Create(new { detail = "Cần keyring bền vững và HTTPS URL." }) })));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.DispatchAsync(1, new() { RowVersion = 1 }, "test-key-123", false));
        Assert.Contains("keyring", error.Message);
        error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.GetDeliveryAsync(1));
        Assert.Contains("keyring", error.Message);
    }
}

public sealed class QuotationDispatchViewModelTests
{
    private static QuotationDetailResponse Detail(string status = "Draft", long version = 5) => new(
        new(1, "QUO-000001", 2, "REQ-test", "Test", 1, status, 10, 0, 10,
            DateTimeOffset.MaxValue, null, version), null, null, "test@example.invalid", "0901234567", true, true,
        DateTimeOffset.MinValue, DateTimeOffset.MinValue, [new(1, "Adjustment", "Phí", 1, 10, 10, 1)], null);
    private sealed class Client : IQuotationApiClient
    {
        public QuotationDetailResponse Current = Detail();
        public Func<object, Task<QuotationDetailResponse>> Review = _ => throw new NotSupportedException();
        public Task<QuotationDetailResponse> ReviewAsync(long id, string action, object input, string key) => Review(input);
        public int Calls; public List<string> Keys = []; public QuotationDispatchRequest? LastInput;
        public Func<Task<QuotationDispatchResponse>> Send = () => Task.FromResult(new QuotationDispatchResponse(Detail("Sent"), new(1, "PENDING", null, null, null, false)));
        public Task<QuotationDetailResponse> GetByIdAsync(long id) => Task.FromResult(Current);
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query) => Task.FromResult(new QuotationPageResponse([Current.Quotation], 1, 1, 25));
        public Task<QuotationDeliveryResponse> GetDeliveryAsync(long id) => Task.FromResult(new QuotationDeliveryResponse(id, "UNKNOWN", "SMTP_OUTCOME_UNKNOWN", null, null, true));
        public Task<QuotationDispatchResponse> DispatchAsync(long id, QuotationDispatchRequest input, string key, bool resend)
        { Calls++; Keys.Add(key); LastInput = input; return Send(); }
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => throw new NotSupportedException();
    }
    private static async Task<QuotationListViewModel> Loaded(Client api, IAuthenticationSession? session = null)
    {
        var vm = new QuotationListViewModel(api, session); await vm.LoadAsync(); vm.Selected = vm.Items[0]; vm.DetailCommand.Execute(null);
        Assert.NotNull(vm.Detail); return vm;
    }
    [Theory]
    [InlineData("Staff", true, 1, "NOT_SUBMITTED", true, true, false, false)]
    [InlineData("Staff", true, 2, "NOT_SUBMITTED", false, false, false, false)]
    [InlineData("Staff", true, 1, "PENDING_REVIEW", false, false, false, false)]
    [InlineData("Admin", true, 2, "PENDING_REVIEW", false, false, true, false)]
    [InlineData("Admin", true, 2, "APPROVED", true, false, false, true)]
    [InlineData("Admin", false, 2, "NOT_SUBMITTED", true, false, false, true)]
    [InlineData("Staff", true, 1, "RETURNED", true, false, false, false)]
    [InlineData("Admin", true, 2, "RETURNED", true, false, false, false)]
    public async Task Review_actions_follow_role_ownership_and_server_flag(string role, bool enabled,
        long author, string status, bool edit, bool submit, bool decide, bool publish)
    {
        var detail = Detail();
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(QuotationListViewModel).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", throwOnError: true)!)!;
        session.Update(new(1, "fixture", role, false) { StaffWorkflowEnabled = enabled });
        var api = new Client { Current = detail with
        {
            Quotation = detail.Quotation with
            {
                InternalReview = new(status, author, null, null, null, null, null, false)
            }
        } };
        var vm = await Loaded(api, session);
        Assert.Equal(edit, vm.CanEditDetail);
        Assert.Equal(submit, vm.CanSubmitReview);
        Assert.Equal(decide, vm.CanDecideReview);
        Assert.Equal(publish, vm.SendCommand.CanExecute(null));
        if (!publish)
        {
            await vm.DispatchAsync(false);
            Assert.Equal(0, api.Calls);
        }
    }
    [Fact]
    public async Task Return_conflict_retains_reason_and_sends_the_loaded_row_version()
    {
        var detail = Detail(version: 8);
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(QuotationListViewModel).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", throwOnError: true)!)!;
        session.Update(new(1, "fixture", "Admin", false) { StaffWorkflowEnabled = true });
        var api = new Client { Current = detail with { Quotation = detail.Quotation with
        {
            InternalReview = new("PENDING_REVIEW", 2, 2, null, null, null, null, false)
        } }, Review = input =>
        {
            var command = Assert.IsType<Logistics.Contracts.Staff.ReturnInternalReviewRequest>(input);
            Assert.Equal(8, command.RowVersion);
            Assert.Equal("Xem lại giá", command.Reason);
            throw new AuthenticationApiException("Phiên bản đã thay đổi.", HttpStatusCode.Conflict);
        } };
        var vm = await Loaded(api, session);
        Assert.True(vm.BeginReturnReview());
        vm.ReviewReason = "  Xem lại giá  ";
        await vm.ReviewAsync("return");
        Assert.Equal("  Xem lại giá  ", vm.ReviewReason);
        Assert.Contains("tải lại", vm.Message);
        Assert.False(vm.IsBusy);
    }
    [Fact]
    public async Task Ambiguous_network_result_retains_detail_and_reuses_command_key()
    {
        var api = new Client { Send = () => throw new HttpRequestException("test network") }; var vm = await Loaded(api); var detail = vm.Detail;
        await vm.DispatchAsync(false); Assert.Same(detail, vm.Detail); Assert.False(vm.IsBusy);
        api.Send = () => Task.FromResult(new QuotationDispatchResponse(Detail("Sent"), new(1, "PENDING", null, null, null, false)));
        await vm.DispatchAsync(false);
        Assert.Equal(2, api.Calls); Assert.Equal(api.Keys[0], api.Keys[1]);
        Assert.Equal("Sent", vm.Detail!.Quotation.Status); Assert.Contains("Chờ gửi", vm.DeliveryLabel);
        Assert.Equal("Sent", vm.Items[0].Status);
        Assert.DoesNotContain("đã gửi thành công", vm.Message, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task Busy_dispatch_ignores_double_click_and_freezes_row_selection()
    {
        var pending = new TaskCompletionSource<QuotationDispatchResponse>(); var api = new Client { Send = () => pending.Task }; var vm = await Loaded(api);
        var first = vm.DispatchAsync(false); await vm.DispatchAsync(false);
        Assert.Equal(1, api.Calls); Assert.False(vm.CanSelect); Assert.False(vm.SendCommand.CanExecute(null));
        pending.SetResult(new(Detail("Sent"), new(1, "PENDING", null, null, null, false))); await first;
        Assert.True(vm.CanSelect); Assert.False(vm.SendCommand.CanExecute(null));
    }
    [Fact]
    public async Task Missing_setup_is_explicit_and_does_not_clear_detail()
    {
        var api = new Client { Send = () => throw new AuthenticationApiException("Cần keyring và HTTPS URL.", HttpStatusCode.ServiceUnavailable) };
        var vm = await Loaded(api); var detail = vm.Detail; await vm.DispatchAsync(false);
        Assert.Same(detail, vm.Detail); Assert.Contains("keyring", vm.Message); Assert.True(vm.CanEditDetail);
    }
    [Fact]
    public async Task Delivery_refreshes_rowversion_before_resend_and_does_not_auto_retry_unknown()
    {
        var api = new Client { Current = Detail("Sent", 5) }; var vm = await Loaded(api);
        api.Current = Detail("Sent", 6); vm.DeliveryCommand.Execute(null);
        Assert.Equal(6, vm.Detail!.Quotation.RowVersion); Assert.Equal(0, api.Calls); Assert.True(vm.CanResend);
        await vm.DispatchAsync(true, true);
        Assert.Equal(6, api.LastInput!.RowVersion); Assert.True(api.LastInput.ConfirmPossibleDuplicate); Assert.Equal(1, api.Calls);
    }
}
