extern alias DriverWeb;

using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using DriverAuthApiClient = DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient;
using DriverWebMarker = DriverWeb::Logistics.Driver.Web.DriverWebMarker;

namespace Logistics.IntegrationTests.Notifications;

public sealed class DriverWebNotificationsBffTests
{
    private static readonly DateTimeOffset BaseNow = DateTimeOffset.Parse("2026-12-24T10:00:00Z");

    [Fact]
    public async Task AnonymousAndTemporarySessionsCannotAccessNotificationsOrProxyEndpoints()
    {
        var anonymousBackend = new FakeBackend();
        using (var factory = CreateFactory(anonymousBackend))
        using (var client = CreateClient(factory))
        {
            Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/Home/Notifications")));
            Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/driver-data/notifications")));
            Assert.StartsWith("/account/login", RedirectPath(await client.GetAsync("/driver-data/notifications/unread-count")));
            Assert.StartsWith("/account/login", RedirectPath(await client.PostAsync("/driver-data/notifications/1/read", null)));
            Assert.StartsWith("/account/login", RedirectPath(await client.PostAsync("/driver-data/notifications/read-all", null)));
            Assert.Equal(0, anonymousBackend.NotificationCalls);
        }

        var tempBackend = new FakeBackend { TemporaryLogin = true };
        using (var factory = CreateFactory(tempBackend))
        using (var client = CreateClient(factory))
        {
            await LoginAsync(client);
            Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/Home/Notifications")));
            Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/driver-data/notifications")));
            Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.GetAsync("/driver-data/notifications/unread-count")));
            Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.PostAsync("/driver-data/notifications/1/read", null)));
            Assert.StartsWith("/account/change-temporary-password", RedirectPath(await client.PostAsync("/driver-data/notifications/read-all", null)));
            Assert.Equal(0, tempBackend.NotificationCalls);
        }
    }

    [Fact]
    public async Task FullDriverSessionServesSafePageUniqueScriptsNoStoreAndAntiforgeryOnPosts()
    {
        var backend = new FakeBackend();
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginAsync(client);

        var html = await client.GetStringAsync("/Home/Notifications");
        Assert.Contains("data-driver-page=\"notifications\"", html);
        Assert.Contains("id=\"notificationsAntiForgeryForm\"", html);
        Assert.Contains("id=\"driverNotificationBadge\"", html);
        Assert.DoesNotContain("accessToken", html);
        Assert.DoesNotContain("refreshToken", html);

        var scripts = Regex.Matches(html, "<script\\b[^>]*src=\"([^\"]+)\"")
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .ToArray();
        Assert.Equal(scripts.Length, scripts.Select(s => s.Split('?')[0]).Distinct().Count());
        Assert.Single(scripts, s => s.Contains("driver-notifications-badge.js"));
        Assert.Single(scripts, s => s.Contains("driver-notifications.js"));

        // GET endpoints proxy with Bearer token and Cache-Control: no-store.
        using (var inboxResponse = await client.GetAsync("/driver-data/notifications?unreadOnly=true&page=2&pageSize=10"))
        {
            Assert.Equal(HttpStatusCode.OK, inboxResponse.StatusCode);
            Assert.True(inboxResponse.Headers.CacheControl?.NoStore);
            var payload = await inboxResponse.Content.ReadFromJsonAsync<NotificationInboxResponse>();
            Assert.NotNull(payload);
            Assert.Equal(2, payload!.UnreadCount);
            Assert.Contains("unreadOnly=true", backend.LastInboxQuery);
            Assert.Contains("page=2", backend.LastInboxQuery);
            Assert.Contains("pageSize=10", backend.LastInboxQuery);
        }

        using (var countResponse = await client.GetAsync("/driver-data/notifications/unread-count"))
        {
            Assert.Equal(HttpStatusCode.OK, countResponse.StatusCode);
            Assert.True(countResponse.Headers.CacheControl?.NoStore);
            var count = await countResponse.Content.ReadFromJsonAsync<NotificationUnreadCountResponse>();
            Assert.Equal(2, count!.UnreadCount);
        }

        // POST endpoints reject missing antiforgery token without calling backend.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/driver-data/notifications/42/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/driver-data/notifications/read-all", null)).StatusCode);
        Assert.Equal(0, backend.MarkReadCalls);
        Assert.Equal(0, backend.MarkAllCalls);

        // POST endpoints succeed with valid RequestVerificationToken header and NoStore.
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);

        using (var markReadReq = new HttpRequestMessage(HttpMethod.Post, "/driver-data/notifications/42/read"))
        {
            markReadReq.Headers.Add("RequestVerificationToken", token);
            using var markReadRes = await client.SendAsync(markReadReq);
            Assert.Equal(HttpStatusCode.OK, markReadRes.StatusCode);
            Assert.True(markReadRes.Headers.CacheControl?.NoStore);
            var markReadBody = await markReadRes.Content.ReadFromJsonAsync<NotificationMarkReadResponse>();
            Assert.Equal(42, markReadBody!.NotificationId);
            Assert.Equal(1, markReadBody.UnreadCount);
        }

        using (var markAllReq = new HttpRequestMessage(HttpMethod.Post, "/driver-data/notifications/read-all"))
        {
            markAllReq.Headers.Add("RequestVerificationToken", token);
            using var markAllRes = await client.SendAsync(markAllReq);
            Assert.Equal(HttpStatusCode.OK, markAllRes.StatusCode);
            Assert.True(markAllRes.Headers.CacheControl?.NoStore);
            var markAllBody = await markAllRes.Content.ReadFromJsonAsync<NotificationMarkAllReadResponse>();
            Assert.Equal(1, markAllBody!.MarkedCount);
            Assert.Equal(0, markAllBody.UnreadCount);
        }

        Assert.Equal(1, backend.MarkReadCalls);
        Assert.Equal(1, backend.MarkAllCalls);
    }

    [Fact]
    public async Task BackendTimeoutOnPostReturnsServiceUnavailable()
    {
        var backend = new FakeBackend { TimeoutPath = "/api/notifications/inbox/42/read" };
        using var factory = CreateFactory(backend);
        using var client = CreateClient(factory);
        await LoginAsync(client);

        var html = await client.GetStringAsync("/Home/Notifications");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/driver-data/notifications/42/read");
        request.Headers.Add("RequestVerificationToken", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static WebApplicationFactory<DriverWebMarker> CreateFactory(FakeBackend backend) =>
        new WebApplicationFactory<DriverWebMarker>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing")
                .UseStaticWebAssets()
                .UseSetting("ReloadStaticAssetsAtRuntime", "false")
                .ConfigureAppConfiguration((_, config) =>
                {
                    config.Sources.Clear();
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Api:BaseUrl"] = "https://localhost:7202/"
                    });
                })
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<DriverAuthApiClient>();
                    services.AddTransient(_ => new DriverAuthApiClient(new HttpClient(backend)
                    {
                        BaseAddress = new Uri("https://localhost:7202/")
                    }));
                }));

    private static HttpClient CreateClient(WebApplicationFactory<DriverWebMarker> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

    private static async Task LoginAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/account/login");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        using var response = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Username"] = "driver.test",
            ["Password"] = "password123",
            ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private static string? RedirectPath(HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        return location?.IsAbsoluteUri == true ? location.PathAndQuery : location?.OriginalString;
    }

    private sealed class FakeBackend : HttpMessageHandler
    {
        public bool TemporaryLogin { get; init; }
        public string? TimeoutPath { get; set; }
        public int NotificationCalls { get; private set; }
        public int MarkReadCalls { get; private set; }
        public int MarkAllCalls { get; private set; }
        public string? LastInboxQuery { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == TimeoutPath)
            {
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout", new TimeoutException()));
            }

            if (path == "/api/auth/driver/login")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new LoginResponse(
                        1,
                        "driver.test",
                        "Driver",
                        "access-token",
                        DateTimeOffset.UtcNow.AddMinutes(10),
                        TemporaryLogin ? null : "refresh-token",
                        TemporaryLogin ? null : DateTimeOffset.UtcNow.AddDays(1),
                        TemporaryLogin))
                });
            }

            if (path == "/api/auth/me")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("access-token", request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new CurrentUserResponse(1, "driver.test", "Driver", TemporaryLogin))
                });
            }

            if (path.StartsWith("/api/notifications/inbox", StringComparison.Ordinal))
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("access-token", request.Headers.Authorization?.Parameter);
                NotificationCalls++;

                if (path == "/api/notifications/inbox")
                {
                    LastInboxQuery = request.RequestUri.Query;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new NotificationInboxResponse(
                            BaseNow,
                            UnreadCount: 2,
                            Page: 2,
                            PageSize: 10,
                            Total: 12,
                            Type: NotificationInboxTypes.All,
                            UnreadOnly: true,
                            Search: string.Empty,
                            Items:
                            [
                                new NotificationInboxItem(42, "Assignment", "Phân công mới", "Chuyến T-42", "TRIP", 42, false, null, BaseNow)
                            ]))
                    });
                }

                if (path == "/api/notifications/inbox/unread-count")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new NotificationUnreadCountResponse(2, BaseNow))
                    });
                }

                if (path == "/api/notifications/inbox/42/read")
                {
                    MarkReadCalls++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new NotificationMarkReadResponse(42, true, BaseNow, 1))
                    });
                }

                if (path == "/api/notifications/inbox/read-all")
                {
                    MarkAllCalls++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new NotificationMarkAllReadResponse(1, 0))
                    });
                }
            }

            throw new InvalidOperationException($"Unexpected backend call: {path}");
        }
    }
}
