using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripApiClientTests
{
    [Fact]
    public async Task ReadButtonsCallExpectedEndpointsAndSurfaceApiValidation()
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (path == "/api/trips/eligible-requests")
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(Array.Empty<EligibleTripRequestResponse>()) };
            if (path == "/api/trips/eligible-requests/42")
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new TripCreatePreviewResponse(42, "REQ-42", "Test",
                        null, null, null, null, null, 1, 1, [], [])) };
            if (path == "/api/trips")
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(Array.Empty<TripSummaryResponse>()) };
            return new HttpResponseMessage(HttpStatusCode.Conflict)
                { Content = JsonContent.Create(new { detail = "Chuyến đã thay đổi. Hãy tải lại." }) };
        })) { BaseAddress = new Uri("https://api.example.invalid/") };
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "admin", "Admin", "test-token",
            DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        var client = (ITripApiClient)Activator.CreateInstance(
            typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TripApiClient", true)!,
            http, session)!;
        Assert.Empty(await client.EligibleRequestsAsync());
        Assert.Equal(42, (await client.PreviewAsync(42)).RequestId);
        Assert.Empty(await client.ListAsync());
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.GetAsync(7));
        Assert.Contains("Chuyến đã thay đổi", error.Message);
        Assert.Equal(["/api/trips/eligible-requests", "/api/trips/eligible-requests/42",
            "/api/trips", "/api/trips/7"], calls);
    }

    [Fact]
    public async Task CreateAndUpdateSendTokenAndExpectedPayload()
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("plannedEndAt", body);
            if (request.Method == HttpMethod.Post) Assert.Contains("\"requestId\":42", body);
            if (request.Method == HttpMethod.Put) Assert.Contains("\"rowVersion\":3", body);
            return new HttpResponseMessage(request.Method == HttpMethod.Post
                ? HttpStatusCode.Created : HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new TripDetailResponse(
                    new TripSummaryResponse(7, "TRP-7", 42, "REQ-42", "Test",
                        "WaitingAssignment", DateTimeOffset.UtcNow.AddDays(1),
                        DateTimeOffset.UtcNow.AddDays(2), 3, 1, 1),
                    null, null, null, null, null, [], []))
            };
        })) { BaseAddress = new Uri("https://api.example.invalid/") };
        var session = (IAuthenticationSession)Activator.CreateInstance(
            typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "admin", "Admin", "test-token",
            DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        var client = (ITripApiClient)Activator.CreateInstance(
            typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TripApiClient", true)!,
            http, session)!;
        var start = DateTimeOffset.UtcNow.AddDays(1);
        await client.CreateAsync(new CreateTripRequest(42, start, start.AddHours(3)));
        await client.UpdateTimeAsync(7, new UpdateTripTimeRequest(start, start.AddHours(4), 3));
        Assert.Equal(["POST /api/trips", "PUT /api/trips/7/planned-time"], calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
