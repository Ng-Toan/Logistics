using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Tests;

public sealed class WorkScheduleApiClientTests
{
    [Fact]
    public async Task CreateAndPublishSendAuthenticatedRequests()
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-only-access", request.Headers.Authorization?.Parameter);
            calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new WorkScheduleWeekResponse(
                    new DateOnly(2099, 1, 5), new DateOnly(2099, 1, 11),
                    new WorkScheduleHeaderResponse(10, "SCH20990105",
                        calls.Count == 1 ? "DRAFT" : "PUBLISHED", DateTimeOffset.UtcNow, 1), []))
            };
        })) { BaseAddress = new Uri("https://api.example.invalid/") };
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "test-admin", "Admin", "test-only-access",
            DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        var client = (IWorkScheduleApiClient)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.WorkScheduleApiClient", true)!,
            http, session)!;

        var start = new DateTimeOffset(2099, 1, 5, 6, 0, 0, TimeSpan.FromHours(7));
        var created = await client.CreateAsync(new CreateWorkScheduleRequest(
            new DateOnly(2099, 1, 5),
            [new WorkScheduleEntryInput(12, "SHIFT", "MORNING", start, start.AddHours(8), null)]));
        var published = await client.PublishAsync(created.Schedule!.Id, created.Schedule.RowVersion);

        Assert.Equal("PUBLISHED", published.Schedule?.Status);
        Assert.Equal(["POST /api/work-schedules", "POST /api/work-schedules/10/publish"], calls);
    }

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

    [Fact]
    public async Task HolidayDayOffSendsBatchRequestWithAdminToken()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/work-schedules/day-offs", request.RequestUri!.AbsolutePath);
            Assert.Equal("test-only-access", request.Headers.Authorization?.Parameter);
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.True(body.RootElement.GetProperty("allDrivers").GetBoolean());
            Assert.Equal("2030-01-13", body.RootElement.GetProperty("startDate").GetString());
            Assert.Equal("Ngày lễ", body.RootElement.GetProperty("reason").GetString());
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new CreateScheduleDayOffResponse(4,
                    [new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 14)]))
            };
        })) { BaseAddress = new Uri("https://api.example.invalid/") };
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "test-admin", "Admin", "test-only-access",
            DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        var client = (IWorkScheduleApiClient)Activator.CreateInstance(
            typeof(IWorkScheduleApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.WorkScheduleApiClient", true)!,
            http, session)!;

        var result = await client.CreateDayOffAsync(new CreateScheduleDayOffRequest(
            new DateOnly(2030, 1, 13), new DateOnly(2030, 1, 15), null, true, "Ngày lễ", "Ngày lễ"));

        Assert.Equal(4, result.CreatedEntries);
        Assert.Equal(2, result.WeekStarts.Count);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
