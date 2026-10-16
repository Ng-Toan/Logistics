using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Tests;

public sealed class WorkScheduleApiClientTests
{
    [Fact]
    public async Task GetWeekSendsAdminTokenAndReadsSchedule()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/work-schedules/week", request.RequestUri!.AbsolutePath);
            Assert.Equal("?date=2099-01-01", request.RequestUri.Query);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-only-access", request.Headers.Authorization?.Parameter);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new WorkScheduleWeekResponse(
                    new DateOnly(2098, 12, 29), new DateOnly(2099, 1, 4),
                    new WorkScheduleHeaderResponse(1, "TEST", "DRAFT", null, 0), []))
            };
        })) { BaseAddress = new Uri("https://api.example.invalid/") };
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "test-admin", "Admin", "test-only-access",
            DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        var client = (IWorkScheduleApiClient)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.WorkScheduleApiClient", true)!,
            http, session)!;

        var week = await client.GetWeekAsync(new DateOnly(2099, 1, 1));

        Assert.Equal("DRAFT", week.Schedule?.Status);
        Assert.Empty(week.Entries);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
