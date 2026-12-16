extern alias DriverWeb;

using DriverAuthApiClient = DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient;
using DriverWebMarker = DriverWeb::Logistics.Driver.Web.DriverWebMarker;
using Logistics.Contracts.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Net;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Authentication;

public sealed partial class DriverWebAuthTests
{
    [Fact]
    public async Task DriverLoginAndAuthenticatedApiCallsUseDirectHttpsWithBearer()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/driver-data/profile")).StatusCode);
        Assert.Contains(backend.RequestUris, uri => uri.AbsolutePath == "/api/auth/driver/login");
        Assert.Contains(backend.RequestUris, uri => uri.AbsolutePath == "/api/auth/me");
        Assert.All(backend.RequestUris, uri => { Assert.Equal("https", uri.Scheme); Assert.Equal(7202, uri.Port); });
    }

    [Fact]
    public async Task LoginAndTemporarySessionKeepNavigationAndDriverDataScriptsHidden()
    {
        var backend = new FakeBackend { TemporaryLogin = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        var loginHtml = await client.GetStringAsync("/account/login");
        AssertAuthShell(loginHtml);
        Assert.Contains("jquery.validate.unobtrusive.min.js", loginHtml);
        await LoginFullAsync(client); // This backend deliberately issues a restricted ticket.
        var changeHtml = await client.GetStringAsync("/account/change-temporary-password");
        AssertAuthShell(changeHtml);
        Assert.Contains("data-driver-password-input", changeHtml);
        Assert.Contains("jquery.validate.unobtrusive.min.js", changeHtml);
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/driver-data/profile")));
        var token = Regex.Match(changeHtml, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/driver-data/schedule/week")
        { Content = JsonContent.Create(new { status = "READY" }) };
        request.Headers.Add("RequestVerificationToken", token);
        using var blocked = await client.SendAsync(request);
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(blocked));
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(0, backend.ReadinessCalls);
    }

    [Theory]
    [InlineData("/Home/Overview", "/Home/Overview", false)]
    [InlineData("/Home/Profile", "/Home/Profile", true)]
    [InlineData("/", "/Home/Overview", false)]
    public async Task FullSessionKeepsResponsiveShellRoutesAndPageAssets(string path, string activePath, bool hasProfileScript)
    {
        using var factory = CreateFactory(new FakeBackend());
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        var html = await client.GetStringAsync(path);
        Assert.Contains("offcanvas-lg offcanvas-start driver-sidebar", html);
        Assert.Contains("data-bs-target=\"#driverNavigation\"", html);
        Assert.Contains("class=\"driver-skip-link\"", html);
        Assert.Contains("id=\"main-content\"", html);
        Assert.Contains("class=\"driver-footer\"", html);
        var active = Assert.Single(Regex.Matches(html, "<a\\b[^>]*class=\"driver-nav-link is-active\"[^>]*>").Cast<Match>());
        Assert.Contains($"href=\"{activePath}\"", active.Value);
        Assert.Contains("aria-current=\"page\"", active.Value);
        Assert.Contains("href=\"/Home/Profile\"", html);
        Assert.Contains("href=\"/Home/Schedule\"", html);
        var scripts = Regex.Matches(html, "<script\\b[^>]*src=\"([^\"]+)\"")
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToArray();
        Assert.Equal(scripts.Length, scripts.Select(s => s.Split('?')[0]).Distinct().Count());
        Assert.Single(scripts, s => s.Contains("bootstrap.bundle.min.js"));
        Assert.Single(scripts, s => s.Contains("jquery.min.js"));
        Assert.Single(scripts, s => s.Contains("driver-auth.js"));
        Assert.Equal(hasProfileScript ? 1 : 0, scripts.Count(s => s.Contains("driver-profile.js")));
        Assert.DoesNotContain(scripts, s => s.Contains("driver-gps-sharing.js"));
        if (path is "/" or "/Home/Overview")
        {
            Assert.Contains("data-execution", html);
            Assert.Single(scripts, s => s.Contains("driver-execution.js"));
            Assert.Single(scripts, s => s.Contains("driver-execution-gps.js"));
            Assert.Contains("executionDetail", html);
            Assert.DoesNotContain("id=\"realtimeApp\"", html);
            Assert.DoesNotContain("driver-realtime.js", html);
        }
        var styles = Regex.Matches(html, "<link\\b[^>]*href=\"([^\"]+)\"")
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value));
        foreach (var asset in scripts.Concat(styles))
        {
            using var response = await client.GetAsync(asset);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task LogoutRequiresPostAndAntiforgeryAndDisplaysNoticeOnlyOnce()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        using var get = await client.GetAsync("/account/logout");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        using var missingToken = await client.PostAsync("/account/logout", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        Assert.Equal(0, backend.LogoutCalls);
        using var logout = await PostFormAsync(client, "/account/logout", new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal(1, backend.LogoutCalls);
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/account/login"));
        Assert.Single(Regex.Matches(html, "Đã đăng xuất\\.").Cast<Match>());
        AssertAuthShell(html);
    }

    private static void AssertAuthShell(string html)
    {
        Assert.Contains("driver-auth-page", html);
        Assert.Contains("id=\"main-content\"", html);
        Assert.Contains("class=\"driver-footer\"", html);
        Assert.DoesNotContain("id=\"driverNavigation\"", html);
        Assert.DoesNotContain("class=\"driver-nav\"", html);
        Assert.DoesNotContain("driver-profile.js", html);
        Assert.DoesNotContain("driver-realtime.js", html);
        Assert.DoesNotContain("data-driver-page=", html);
        Assert.Single(Regex.Matches(html, "src=\"[^\"]*/js/driver-auth\\.js").Cast<Match>());
    }

    [Fact]
    public async Task AnonymousDriverPageRedirectsToLogin()
    {
        using var factory = CreateFactory(new FakeBackend());
        using var client = CreateClient(factory);
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/account/login", RedirectPath(response));
    }

    [Fact]
    public async Task FullLoginOpensDriverPageAndLogoutRevokesRefreshToken()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        var login = await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/Home/Overview", RedirectPath(login));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        var logout = await PostFormAsync(client, "/account/logout", new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal(1, backend.LogoutCalls);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task TemporaryPasswordOnlyAllowsChangeScreenUntilChanged()
    {
        var backend = new FakeBackend { TemporaryLogin = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        var login = await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.Equal("/account/change-temporary-password", RedirectPath(login));
        var blocked = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(blocked));
        var changed = await PostFormAsync(client, "/account/change-temporary-password", new Dictionary<string, string>
        {
            ["CurrentPassword"] = "password123", ["NewPassword"] = "Newpassword123!",
            ["ConfirmNewPassword"] = "Newpassword123!"
        });
        Assert.Equal("/Home/Overview", RedirectPath(changed));
        Assert.Equal(1, backend.ChangeCalls);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task WeakTemporaryPasswordIsRejectedBeforeCallingBackend()
    {
        var backend = new FakeBackend { TemporaryLogin = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });

        var response = await PostFormAsync(client, "/account/change-temporary-password", new Dictionary<string, string>
        {
            ["CurrentPassword"] = "password123", ["NewPassword"] = "simple123",
            ["ConfirmNewPassword"] = "simple123"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("chữ hoa", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.Equal(0, backend.ChangeCalls);
    }

    [Fact]
    public async Task InvalidCredentialsShowErrorAndDoNotCreateSession()
    {
        var backend = new FakeBackend { RejectLogin = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        var response = await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Tên đăng nhập hoặc mật khẩu không đúng", WebUtility.HtmlDecode(body));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task LockedAccountShowsBackendMessage()
    {
        using var factory = CreateFactory(new FakeBackend { LockedLogin = true });
        using var client = CreateClient(factory);
        var response = await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Tài khoản đã bị quản trị viên khóa", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task ExpiringAccessTokenIsRefreshedBeforeOpeningDriverPage()
    {
        var backend = new FakeBackend { ExpireAccessSoon = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(1, backend.RefreshCalls);
    }

    [Fact]
    public async Task LoginPostWithoutAntiforgeryTokenIsRejected()
    {
        using var factory = CreateFactory(new FakeBackend());
        using var client = CreateClient(factory);
        var response = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ProfileAndOverviewRequireFullDriverSession()
    {
        var backend = new FakeBackend { TemporaryLogin = true };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/Home/Profile")));
        Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/Home/Overview")));
        Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/Home/Schedule")));
        await PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/Home/Profile")));
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/Home/Overview")));
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/Home/Schedule")));
        Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/driver-data/schedule/week")));
        Assert.Equal(0, backend.ProfileCalls);
        Assert.Equal(0, backend.ScheduleCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchedulePageReadsOnlyTheCurrentDriverWeek(bool published)
    {
        var backend = new FakeBackend { PublishSchedule = published };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);

        var html = await client.GetStringAsync("/Home/Schedule");
        Assert.Contains("driver-schedule.js", html);
        Assert.Contains("href=\"/Home/Schedule\"", html);
        using var response = await client.GetAsync("/driver-data/schedule/week?date=2030-01-07");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var week = await response.Content.ReadFromJsonAsync<Logistics.Contracts.Schedules.WorkScheduleWeekResponse>();
        Assert.Equal(new DateOnly(2030, 1, 7), week?.WeekStart);
        Assert.Equal(published, week?.Schedule is not null);
        Assert.Equal(published ? 1 : 0, week?.Entries.Count);
        Assert.Equal(1, backend.ScheduleCalls);
        Assert.Equal("?date=2030-01-07", backend.ScheduleQuery);
    }

    [Fact]
    public async Task ProfileProxyReadsOwnProfileAndOverviewHasBackendReadiness()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        var profilePage = await client.GetStringAsync("/Home/Profile");
        Assert.Contains("Đang tải hồ sơ", profilePage);
        var overviewPage = await client.GetStringAsync("/Home/Overview");
        Assert.DoesNotContain("data-readiness", overviewPage);
        var response = await client.GetAsync("/driver-data/profile");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var profile = await response.Content.ReadFromJsonAsync<Logistics.Contracts.Drivers.MyDriverProfileResponse>();
        Assert.Equal("DRV000001", profile?.DriverCode);

        Assert.Equal(1, backend.ProfileCalls);
    }

    [Fact]
    public async Task RetiredReadinessCannotChangeDriverState()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginFullAsync(client);
        var html = await client.GetStringAsync("/Home/Overview");
        Assert.DoesNotContain("data-readiness", html);
        using var result = await client.PostAsJsonAsync("/driver-data/readiness", new { status = "READY" });
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(0, backend.ReadinessCalls);
    }
    private static Task<HttpResponseMessage> LoginFullAsync(HttpClient client) =>
        PostFormAsync(client, "/account/login", new Dictionary<string, string>
        {
            ["Username"] = "driver.test", ["Password"] = "password123"
        });

    private static WebApplicationFactory<DriverWebMarker> CreateFactory(FakeBackend backend) =>
        new WebApplicationFactory<DriverWebMarker>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing").UseStaticWebAssets().UseSetting("ReloadStaticAssetsAtRuntime", "false")
            .ConfigureAppConfiguration((_,config) => { config.Sources.Clear(); config.AddInMemoryCollection(new Dictionary<string,string?> { ["Api:BaseUrl"]="https://localhost:7202/" }); })
            .ConfigureTestServices(services =>
        {
            services.RemoveAll<DriverAuthApiClient>();
            services.AddTransient(_ => new DriverAuthApiClient(new HttpClient(backend)
            {
                BaseAddress = new Uri("https://localhost:7202/")
            }));
            services.RemoveAll<DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient>();
            services.AddTransient(_ => new DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient(new HttpClient(backend) { BaseAddress=new Uri("https://localhost:7202/") }));
        }));

    private static HttpClient CreateClient(WebApplicationFactory<DriverWebMarker> factory) => factory.CreateClient(
        new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private static string? RedirectPath(HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        return location?.IsAbsoluteUri == true ? location.PathAndQuery : location?.OriginalString;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        var html = await client.GetStringAsync(path == "/account/logout" ? "/" : path);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        fields["__RequestVerificationToken"] = token;
        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    private sealed class FakeBackend : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = [];
        public string? TimeoutPath { get; set; }
        public string? RejectedPath { get; set; }
        public HttpStatusCode RejectionStatus { get; set; } = HttpStatusCode.Unauthorized;
        public string ErrorBody { get; set; } = "{}";
        public Dictionary<string, int> Calls { get; } = [];
        public bool TemporaryLogin { get; init; }
        public bool RejectLogin { get; init; }
        public bool LockedLogin { get; init; }
        public bool ExpireAccessSoon { get; init; }
        public bool PublishSchedule { get; init; }
        public int LogoutCalls { get; private set; }
        public int ChangeCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int ProfileCalls { get; private set; }
        public int ReadinessCalls { get; private set; }
        public int ScheduleCalls { get; private set; }
        public string? ScheduleQuery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            Calls[path] = Calls.GetValueOrDefault(path) + 1;
            if (path.StartsWith("/api/trip-execution",StringComparison.Ordinal))
            {
                Assert.NotNull(request.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new {tripId=31,status="InProgress"})});
            }
            if (path == TimeoutPath)
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException(
                    "Synthetic upstream timeout", new TimeoutException()));
            if (path == RejectedPath)
                return Task.FromResult(new HttpResponseMessage(RejectionStatus)
                {
                    Content = new StringContent(ErrorBody)
                });
            if (path == "/api/auth/driver/login" && RejectLogin)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = JsonContent.Create(new { detail = "Tên đăng nhập hoặc mật khẩu không đúng." })
                });
            if (path == "/api/auth/driver/login" && LockedLogin)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = JsonContent.Create(new { detail = "Tài khoản đã bị quản trị viên khóa." })
                });
            if (path == "/api/auth/driver/login") return Task.FromResult(Session(TemporaryLogin, ExpireAccessSoon));
            if (path == "/api/auth/refresh")
            {
                RefreshCalls++;
                return Task.FromResult(Session(false));
            }
            if (path == "/api/auth/change-temporary-password")
            {
                ChangeCalls++;
                return Task.FromResult(Session(false));
            }
            if (path == "/api/auth/me")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("access-token", request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new CurrentUserResponse(1, "driver.test", "Driver", false)) });
            }
            if (path == "/api/driver/me/profile")
            {
                ProfileCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new Logistics.Contracts.Drivers.MyDriverProfileResponse(
                        "DRV000001", "driver.test", "Test Driver", "0123456789", null,
                        "LICENSE-1", new DateOnly(2030, 1, 1), "ACTIVE", null, null))
                });
            }
            if (path == "/api/driver/me/work-schedules/week")
            {
                ScheduleCalls++;
                ScheduleQuery = request.RequestUri.Query;
                var schedule = PublishSchedule
                    ? new Logistics.Contracts.Schedules.WorkScheduleHeaderResponse(1, "SCH20300107", "PUBLISHED",
                        DateTimeOffset.Parse("2030-01-06T01:00:00Z"), 1)
                    : null;
                var entries = PublishSchedule
                    ? new[] { new Logistics.Contracts.Schedules.WorkScheduleEntryResponse(2, 3, "DRV000001",
                        "Test Driver", "SHIFT", "MORNING", DateTimeOffset.Parse("2030-01-06T23:00:00Z"),
                        DateTimeOffset.Parse("2030-01-07T07:00:00Z"), null, 0) }
                    : [];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new Logistics.Contracts.Schedules.WorkScheduleWeekResponse(
                        new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 13), schedule, entries))
                });
            }
            if (path == "/api/driver/me/readiness")
            {
                ReadinessCalls++;
                var json = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
                if (json.Contains("\"isReady\":true"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = JsonContent.Create(new { detail = "Driver chưa được cấp loại xe." })
                    });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { readiness = "NOT_READY" })
                });
            }
            if (path == "/api/auth/logout")
            {
                LogoutCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            throw new InvalidOperationException($"Unexpected backend call: {path}");
        }

        private static HttpResponseMessage Session(bool temporary, bool expiresSoon = false) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new LoginResponse(1, "driver.test", "Driver", "access-token",
                DateTimeOffset.UtcNow.AddMinutes(expiresSoon ? 0.5 : 10), temporary ? null : "refresh-token",
                temporary ? null : DateTimeOffset.UtcNow.AddDays(1), temporary))
        };
    }
}

public sealed partial class DriverWebAuthTests
{
    [Theory][InlineData("start")][InlineData("depot-return-start")][InlineData("depot-return-confirm")]
    public async Task ExecutionProxyRequiresCookieAndCsrfAndKeepsBackendTokenOnServer(string operation)
    {
        var backend=new FakeBackend();using var f=CreateFactory(backend);using var client=CreateClient(f);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/driver-data/execution")).StatusCode);
        await LoginFullAsync(client);
        var page=await client.GetStringAsync("/Home/Overview");
        Assert.DoesNotContain("accessToken",page);Assert.DoesNotContain("refreshToken",page);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/driver-data/execution")).StatusCode);
        var input=new {rowVersion=1,commandId=Guid.NewGuid()};
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync($"/driver-data/execution/31/{operation}",input)).StatusCode);
        Assert.False(backend.Calls.ContainsKey($"/api/trip-execution/31/{operation}"));
        var token=Regex.Match(page,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var request=new HttpRequestMessage(HttpMethod.Post,$"/driver-data/execution/31/{operation}"){Content=JsonContent.Create(input)};
        request.Headers.Add("RequestVerificationToken",token);
        Assert.Equal(HttpStatusCode.OK,(await client.SendAsync(request)).StatusCode);
        Assert.Equal(1,backend.Calls[$"/api/trip-execution/31/{operation}"]);
    }
}
