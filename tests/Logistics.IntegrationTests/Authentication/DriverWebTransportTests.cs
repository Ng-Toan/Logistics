extern alias DriverWeb;

using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using DriverAuthApiClient = DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient;
using DriverApiException = DriverWeb::Logistics.Driver.Web.Services.DriverApiException;

namespace Logistics.IntegrationTests.Authentication;

public sealed partial class DriverWebAuthTests
{
    [Fact]
    public async Task LoginTimeoutShowsControlledErrorWithoutSession()
    {
        var backend = new FakeBackend { TimeoutPath = "/api/auth/driver/login" };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        using var response = await LoginFullAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Không kết nối được Backend", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(1, backend.Calls[backend.TimeoutPath]);
    }

    [Theory]
    [InlineData("/api/auth/me", false)]
    [InlineData("/api/auth/refresh", true)]
    public async Task ValidationTimeoutRejectsSessionWithoutRetry(string path, bool expiresSoon)
    {
        var backend = new FakeBackend { ExpireAccessSoon = expiresSoon };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        backend.TimeoutPath = path;
        using var response = await client.GetAsync("/driver-data/profile");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/account/login", RedirectPath(response));
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(1, backend.Calls[path]);
        backend.TimeoutPath = null;
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/driver-data/profile")).StatusCode);
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(1, backend.Calls[path]);
    }

    [Theory]
    [InlineData("/api/auth/me", HttpStatusCode.Unauthorized)]
    [InlineData("/api/auth/me", HttpStatusCode.Forbidden)]
    [InlineData("/api/auth/refresh", HttpStatusCode.Unauthorized)]
    [InlineData("/api/auth/refresh", HttpStatusCode.Forbidden)]
    public async Task BackendRejectionStillInvalidatesSession(string path, HttpStatusCode status)
    {
        var backend = new FakeBackend { ExpireAccessSoon = path.EndsWith("refresh") };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        backend.RejectedPath = path;
        backend.RejectionStatus = status;
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/driver-data/profile")).StatusCode);
        backend.RejectedPath = null;
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/driver-data/profile")).StatusCode);
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(1, backend.Calls[path]);
    }

    [Fact]
    public async Task PasswordChangeTimeoutKeepsRestrictedSessionAndDoesNotRetry()
    {
        var backend = new FakeBackend { TemporaryLogin = true, TimeoutPath = "/api/auth/change-temporary-password" };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        using var response = await PostFormAsync(client, "/account/change-temporary-password", new()
        {
            ["CurrentPassword"] = "password123", ["NewPassword"] = "Newpassword123!",
            ["ConfirmNewPassword"] = "Newpassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Không kết nối được Backend", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/driver-data/profile")));
        Assert.Equal(1, backend.Calls[backend.TimeoutPath]);
    }

    [Theory]
    [InlineData("/driver-data/profile", "/api/driver/me/profile")]
    [InlineData("/driver-data/schedule/week", "/api/driver/me/work-schedules/week")]
    [InlineData("/driver-data/gps/trips", "/api/realtime/trips")]
    [InlineData("/driver-data/readiness", "/api/driver/me/readiness")]
    public async Task ProxyTimeoutReturns503WithoutRetry(string route, string path)
    {
        var backend = new FakeBackend { TimeoutPath = path };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        var html = await client.GetStringAsync("/");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var request = new HttpRequestMessage(route.EndsWith("readiness") ? HttpMethod.Post : HttpMethod.Get, route);
        if (request.Method == HttpMethod.Post)
        {
            request.Content = JsonContent.Create(new { status = "READY" });
            request.Headers.Add("RequestVerificationToken", token);
        }
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("Synthetic", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, backend.Calls[path]);
    }

    [Fact]
    public async Task LogoutTimeoutClearsCookieAndServerSessionWithoutClaimingRevocation()
    {
        var backend = new FakeBackend { TimeoutPath = "/api/auth/logout" };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        using var login = await LoginFullAsync(client);
        var originalCookie = login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("Logistics.Driver.Session=")).Split(';')[0];
        using var response = await PostFormAsync(client, "/account/logout", new());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), x => x.StartsWith("Logistics.Driver.Session=;") && x.Contains("expires="));
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/account/login"));
        Assert.Contains("Backend chưa xác nhận thu hồi phiên", html);
        Assert.DoesNotContain("Đã đăng xuất.", html);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
        using var replay = factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
        replay.DefaultRequestHeaders.Add("Cookie", originalCookie);
        Assert.Equal(HttpStatusCode.Redirect, (await replay.GetAsync("/driver-data/profile")).StatusCode);
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(1, backend.Calls[backend.TimeoutPath]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingDetailUsesVietnameseFallback(string? detail)
    {
        var error = new DriverApiException(HttpStatusCode.Unauthorized, detail);
        Assert.Equal("Tên đăng nhập hoặc mật khẩu không đúng.", error.SafeMessage);
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"detail\":null}")]
    [InlineData("{\"detail\":\"\"}")]
    [InlineData("{\"detail\":\"   \"}")]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("{\"detail\":42}")]
    public async Task LoginInvalidProblemBodyUsesVietnameseFallback(string body)
    {
        var backend = new FakeBackend { RejectedPath = "/api/auth/driver/login", ErrorBody = body };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        using var response = await LoginFullAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Tên đăng nhập hoặc mật khẩu không đúng.", html);
        Assert.DoesNotContain("DriverApiException", html);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ProxyPreservesBusinessDetailAndStatus(HttpStatusCode status)
    {
        var backend = new FakeBackend { RejectedPath = "/api/driver/me/profile", RejectionStatus = status,
            ErrorBody = "{\"detail\":\"Thông báo nghiệp vụ hợp lệ.\"}" };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        using var response = await client.GetAsync("/driver-data/profile");
        Assert.Equal(status, response.StatusCode);
        Assert.Contains("Thông báo nghiệp vụ hợp lệ.", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("login")]
    [InlineData("validate")]
    [InlineData("refresh")]
    [InlineData("logout")]
    [InlineData("profile")]
    public async Task CallerCancellationRemainsCancellation(string operation)
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new HttpClient(new CallerCancellationBackend(cancellation)) { BaseAddress = new("http://backend.test/") };
        var api = new DriverAuthApiClient(http);
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            switch (operation)
            {
                case "login": await api.LoginAsync("test", "test", cancellation.Token); break;
                case "validate": await api.IsActiveDriverAsync("test", cancellation.Token); break;
                case "refresh": await api.RefreshAsync("test", cancellation.Token); break;
                case "logout": await api.LogoutAsync("test", "test", cancellation.Token); break;
                default: await api.GetMyProfileAsync("test", cancellation.Token); break;
            }
        });
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    private sealed class CallerCancellationBackend(CancellationTokenSource caller) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            caller.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(caller.Token);
        }
    }
}
