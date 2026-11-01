using System.Net;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;

namespace Logistics.UnitTests.Authentication;

public sealed class HttpsClientTransportTests
{
    private sealed class Backend : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            Assert.Equal("https", request.RequestUri!.Scheme);
            if (request.RequestUri.AbsolutePath == "/api/auth/admin/login")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new LoginResponse(
                    1, "synthetic-admin", "Admin", "synthetic-access", DateTimeOffset.UtcNow.AddMinutes(10), "synthetic-refresh", DateTimeOffset.UtcNow.AddDays(1), false)) });
            Assert.Equal("/api/auth/me", request.RequestUri.AbsolutePath);
            Assert.Equal("synthetic-access", request.Headers.Authorization!.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new CurrentUserResponse(1, "synthetic-admin", "Admin", false)) });
        }
    }
    [Fact]
    public async Task Wpf_login_and_auth_me_use_the_same_direct_https_endpoint_with_bearer()
    {
        var backend = new Backend();
        using var http = new HttpClient(backend) { BaseAddress = new Uri("https://localhost:7202/") };
        var session = new AuthenticationSession(); var client = new AuthenticationApiClient(http, session);
        session.Set(await client.LoginAdminAsync(new() { Username = "synthetic-admin", Password = "synthetic-password" }));
        Assert.Equal("Admin", (await client.GetCurrentUserAsync()).Role);
        Assert.Equal(2, backend.Requests.Count);
        Assert.All(backend.Requests, uri => Assert.Equal(7202, uri.Port));
    }
}
