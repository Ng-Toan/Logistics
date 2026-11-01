using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Quotations;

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
