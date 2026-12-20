using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests.RegularCustomers;

public sealed class RegularCustomerApiClientTests
{
    private sealed class TestSession(string role = "Admin") : IAuthenticationSession
    {
        public long? AccountId => 1;
        public string? Username => "tester";
        public string? Role => role;
        public string? AccessToken => "test-token";
        public DateTimeOffset? AccessTokenExpiresAt => DateTimeOffset.UtcNow.AddHours(1);
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => true;
        public void Set(LoginResponse response) { }
        public void Update(CurrentUserResponse user) { }
        public void Clear() { }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<bool> NoReplayFlags { get; } = [];
        public List<string?> IdempotencyKeys { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay);
            NoReplayFlags.Add(noReplay);
            IdempotencyKeys.Add(request.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null);
            return await respond(request, cancellationToken);
        }
    }

    private static FrameworkAgreementResponse SampleAgreement() => new(
        10, "FWA000010", 5, "CUS005", "Khách quen A",
        "DRAFT", "DRAFT", false,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMonths(3),
        1, "Xe 1T", "Điều khoản", null, null, null, 1,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task RegularCustomerApiClient_sets_NoReplay_on_writes_handles_204_and_maps_5xx_to_OutcomeUnknown()
    {
        var handler = new RecordingHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.PathAndQuery.Contains("framework-agreements/active"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery.EndsWith("/activate"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = JsonContent.Create(new { detail = "Lỗi máy chủ nội bộ" })
                });
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery.EndsWith("api/framework-agreements"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = JsonContent.Create(SampleAgreement())
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
        var client = new RegularCustomerApiClient(http, new TestSession());

        var active = await client.GetActiveAgreementAsync(5);
        Assert.Null(active);
        Assert.False(handler.NoReplayFlags[0]);

        var created = await client.CreateAgreementAsync(new CreateFrameworkAgreementRequest
        {
            CustomerId = 5,
            EffectiveFrom = DateTimeOffset.UtcNow,
            EffectiveTo = DateTimeOffset.UtcNow.AddDays(30)
        });
        Assert.Equal("FWA000010", created.AgreementNumber);
        Assert.True(handler.NoReplayFlags[1]);

        var ex = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.ActivateAgreementAsync(10, 1));
        Assert.True(ex.OutcomeUnknown);
        Assert.True(handler.NoReplayFlags[2]);
    }

    [Fact]
    public async Task RegularCustomerApiClient_maps_network_failure_to_OutcomeUnknown()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException("connection dropped"));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
        var client = new RegularCustomerApiClient(http, new TestSession());

        var ex = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.MarkAgreementExpiredAsync(10, 2));
        Assert.True(ex.OutcomeUnknown);
        Assert.True(handler.NoReplayFlags[0]);
    }

    [Fact]
    public async Task TransportRequestApiClient_sends_idempotency_key_and_NoReplay_for_template_and_clone_and_preview()
    {
        var cmdId = Guid.NewGuid();
        var detail = new TransportRequestDetailResponse(
            new TransportRequestSummaryResponse(
                99, "REQ000099", 5, "Khách quen", "Draft", "FixedForm", "Normal",
                100m, 0m, 1, 1, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { FrameworkAgreementId = 10, FrameworkAgreementNumber = "FWA000010" },
            "a@example.invalid", true, true, null, "InArea", null, null, null, [], []);
        var preview = new FastTrackPricingPreviewResponse(
            99, 10, "FWA000010", 1, "Xe 1T", 250_000m,
            new QuotationRouteBasis(1, 1, "Xe 1T", 8.5m, 200_000m, 0, 30_000m, []),
            "signed-receipt", DateTimeOffset.UtcNow.AddMinutes(30));

        var handler = new RecordingHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.PathAndQuery.Contains("fast-track-pricing-preview"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(preview) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(detail) });
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") };
        var client = new TransportRequestApiClient(http, new TestSession());

        var created = await client.CreateFromTemplateAsync(new CreateTransportRequestFromTemplateRequest
        {
            CustomerId = 5,
            TemplateId = 3,
            CommandId = cmdId
        });
        Assert.Equal(99, created.Request.Id);
        Assert.True(handler.NoReplayFlags[0]);
        Assert.Equal(cmdId.ToString("N"), handler.IdempotencyKeys[0]);

        var cloneCmd = Guid.NewGuid();
        var cloned = await client.CloneAsync(99, new CloneTransportRequestRequest { CommandId = cloneCmd });
        Assert.Equal(99, cloned.Request.Id);
        Assert.True(handler.NoReplayFlags[1]);
        Assert.Equal(cloneCmd.ToString("N"), handler.IdempotencyKeys[1]);

        var gotPreview = await client.GetFastTrackPricingPreviewAsync(99, 1);
        Assert.Equal("signed-receipt", gotPreview.RoutePricingReceipt);
        Assert.Equal("?vehicleTypeId=1", handler.Requests[2].RequestUri!.Query);
    }
}
