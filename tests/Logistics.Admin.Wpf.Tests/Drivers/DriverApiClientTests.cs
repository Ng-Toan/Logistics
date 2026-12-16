using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;

namespace Logistics.Admin.Wpf.Tests;

// Runs the actual WPF client with a controlled transport, not a desktop UI.
public sealed class DriverApiClientTests
{
    private static IDriverApiClient Client(HttpMessageHandler handler, bool authenticated = true)
    {
        var session = (IAuthenticationSession)Activator.CreateInstance(typeof(IDriverApiClient).Assembly
            .GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        if (authenticated) session.Set(new LoginResponse(1, "test-admin", "Admin", "test-only-access", DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        return (IDriverApiClient)Activator.CreateInstance(typeof(IDriverApiClient).Assembly
            .GetType("Logistics.Admin.Wpf.Services.DriverApiClient", true)!,
            new HttpClient(handler) { BaseAddress = new Uri("https://api.example.invalid/") }, session)!;
    }

    [Fact]
    public async Task ListUsesBearerAndReadsAnEmptyCollection()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method); Assert.Equal("/api/drivers", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-only-access", request.Headers.Authorization.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        });
        Assert.Empty(await Client(handler).GetDriversAsync()); Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task LockActionSendsCorrectDriverIdAndBoolean(bool ready)
    {
        var handler = new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/api/drivers/42/lock", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<Logistics.Contracts.Drivers.LockDriverAccountRequest>(cancellationToken: token);
            Assert.Equal(ready.ToString(), body!.Reason);
            return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { detail = "Test rule rejected" }) };
        });
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).LockAsync(42, new Logistics.Contracts.Drivers.LockDriverAccountRequest { Reason = ready.ToString() }));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode); Assert.Equal("Test rule rejected", error.Message);
    }

    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(409)] [InlineData(500)]
    public async Task NonJsonHttpErrorsPreserveStatusWithoutParsingCrash(int status)
    {
        var client = Client(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("not-json") })));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.GetDriversAsync());
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
    }

    [Fact]
    public async Task MissingSessionNeverSendsHttp()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send"));
        await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler, false).GetDriversAsync());
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task NetworkFailureBecomesUserFacingAuthenticationApiError()
    {
        var client = Client(new Handler((_, _) => throw new HttpRequestException("transport failure")));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.GetDriversAsync());
        Assert.Contains("kết nối", error.Message); Assert.DoesNotContain("transport failure", error.Message);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsServerTimeout()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); });
        var task = Client(handler).GetDriversAsync(cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; return send(request, cancellationToken); }
    }
}
