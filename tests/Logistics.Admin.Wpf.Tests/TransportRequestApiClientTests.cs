using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestApiClientTests
{
    private sealed class Session(bool signedIn = true) : IAuthenticationSession
    {
        public long? AccountId => 1; public string? Username => "fixture"; public string? Role => "ADMIN";
        public string? AccessToken => signedIn ? "fixture-access-token" : null;
        public DateTimeOffset? AccessTokenExpiresAt => null; public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null; public bool IsAuthenticated => signedIn;
        public void Set(LoginResponse response) => throw new NotSupportedException();
        public void Update(CurrentUserResponse user) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return action(request); }
    }
    private static ITransportRequestApiClient Client(Handler handler, bool signedIn = true)
    {
        var type = typeof(ITransportRequestApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TransportRequestApiClient", true)!;
        return (ITransportRequestApiClient)Activator.CreateInstance(type,
            new HttpClient(handler) { BaseAddress = new Uri("https://fixture.example.invalid/") }, new Session(signedIn))!;
    }
    [Fact]
    public async Task Pagination_EncodesSearchAndUsesBearer()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("fixture-access-token", request.Headers.Authorization!.Parameter);
            Assert.Contains("page=2", request.RequestUri!.Query);
            Assert.Contains("A%26B", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new TransportRequestPageResponse([], 40, 2, 25)) });
        });
        Assert.Equal(40, (await Client(handler).GetPageAsync(new() { Page = 2, Search = "A&B" })).TotalCount);
    }
    [Fact]
    public async Task Validation_PreservesAllFieldMessages()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        { Content = JsonContent.Create(new { errors = new Dictionary<string, string[]> { ["Stops[0].Address"] = ["Địa chỉ thiếu", "Địa chỉ quá ngắn"] } }) }));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).CreateDraftAsync(new()));
        Assert.Equal(2, error.ValidationErrors!["Stops[0].Address"].Length);
    }
    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(404)] [InlineData(409)] [InlineData(500)]
    public async Task ApiErrors_KeepStatusAndDoNotRetry(int status)
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = JsonContent.Create(new { detail = "Thông báo an toàn từ API" }) }));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).SubmitAsync(1, new() { RowVersion = 1 }));
        Assert.Equal((HttpStatusCode)status, error.StatusCode); Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task LostConnection_DoesNotAutomaticallyCreateAgain()
    {
        var handler = new Handler(_ => throw new HttpRequestException("transport fixture"));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).CreateDraftAsync(new()));
        Assert.Null(error.StatusCode); Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task UnsignedSession_DoesNotSendRequest()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("Must not send"));
        await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler, false).GetPageAsync(new()));
        Assert.Equal(0, handler.Calls);
    }
}
