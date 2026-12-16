using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Trips;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Text.Json;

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
                        null, null, 1, 1, [], [])) };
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
                    null, null, [], [], true))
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

public sealed class TripPlanningApiClientTests
{
    [Fact]
    public async Task PlanningCandidatesHistoryAndVersionedAssignmentUseExactRoutesAndPayloads()
    {
        var fixture=new TripWorkflowFixtureApi();var calls=new List<string>();
        using var http=new HttpClient(new Handler(request=>
        {
            string path=request.RequestUri!.AbsolutePath;calls.Add($"{request.Method} {path}");
            Assert.Equal("test-access",request.Headers.Authorization?.Parameter);
            object body;
            if(path.EndsWith("planning-preview"))body=fixture.Plan(1);
            else if(path.EndsWith("assignment-candidates"))body=Array.Empty<DriverPlanningResult>();
            else if(path.EndsWith("assignments") && request.Method==HttpMethod.Post)
            {
                using var json=JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(42,json.RootElement.GetProperty("driverId").GetInt64());
                Assert.Equal(8,json.RootElement.GetProperty("rowVersion").GetInt64());
                Assert.Equal("basis-1",json.RootElement.GetProperty("planningBasis").GetString());
                body=new {assignmentId=80,tripId=1,driverId=42,status="ASSIGNED"};
            }
            else if(path.EndsWith("assignments"))body=Array.Empty<TripAssignmentHistory>();
            else if(request.Method==HttpMethod.Put)
            {
                using var json=JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(7,json.RootElement.GetProperty("rowVersion").GetInt64());Assert.Equal("basis-1",json.RootElement.GetProperty("basis").GetString());
                Assert.True(json.RootElement.TryGetProperty("startAt",out _));body=fixture.Plan(1);
            }
            else body=new TripPlanningReadResponse(8,fixture.Plan(1),true,[]);
            return new(HttpStatusCode.OK){Content=JsonContent.Create(body,body.GetType())};
        })){BaseAddress=new("https://fixture.example.invalid/")};
        var client=Client(http); await client.PlanningPreviewAsync(1);await client.ApplyPlanningAsync(1,new(7,"basis-1",TripWorkflowFixtureApi.Start));
        var saved=await client.PlanningAsync(1);Assert.Equal(8,saved.RowVersion);await client.CandidatesAsync(1);await client.AssignAsync(1,42,saved.RowVersion,saved.Plan!.Basis);await client.AssignmentHistoryAsync(1);
        Assert.Equal(new[]{"POST /api/trips/1/planning-preview","PUT /api/trips/1/planning","GET /api/trips/1/planning","GET /api/trips/1/assignment-candidates","POST /api/trips/1/assignments","GET /api/trips/1/assignments"},calls);
    }

    [Theory][InlineData("network")][InlineData("timeout")][InlineData("json")][InlineData("server")]
    public async Task WriteFailuresAreUnknownAndNeverAutomaticallyRetried(string failure)
    {
        int count=0;
        using var http=new HttpClient(new Handler(_=>
        {
            count++;
            return failure switch
            {
                "network"=>throw new HttpRequestException("private transport failure"),
                "timeout"=>throw new TaskCanceledException("private timeout"),
                "server"=>new(HttpStatusCode.InternalServerError){Content=JsonContent.Create(new{detail="Npgsql SQLSTATE INSERT secret"})},
                _=>new(HttpStatusCode.OK){Content=new StringContent("not json")}
            };
        })){BaseAddress=new("https://fixture.example.invalid/")};
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(http).ApplyPlanningAsync(1,new(7,"basis",TripWorkflowFixtureApi.Start)));
        Assert.True(error.OutcomeUnknown);Assert.Equal(1,count);Assert.DoesNotContain("SQLSTATE",error.Message);Assert.DoesNotContain("private",error.Message);
    }

    [Fact]
    public async Task PreviewNetworkFailureIsReadOnlyAndMalformedAssignmentAckIsUnknown()
    {
        using var failed=new HttpClient(new Handler(_=>throw new HttpRequestException())){BaseAddress=new("https://fixture.example.invalid/")};
        Assert.False((await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(failed).PlanningPreviewAsync(1))).OutcomeUnknown);
        using var malformed=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=JsonContent.Create(new{assignmentId=1,tripId=999,driverId=42,status="ASSIGNED"})})){BaseAddress=new("https://fixture.example.invalid/")};
        Assert.True((await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(malformed).AssignAsync(1,42,7,"basis"))).OutcomeUnknown);
        using var wrongType=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=JsonContent.Create(new{assignmentId="1",tripId=1,driverId=42,status="ASSIGNED"})})){BaseAddress=new("https://fixture.example.invalid/")};
        Assert.True((await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(wrongType).AssignAsync(1,42,7,"basis"))).OutcomeUnknown);
    }
    private static TripApiClient Client(HttpClient http)
    {
        var session=new AuthenticationSession();session.Set(new(1,"fixture","Admin","test-access",DateTimeOffset.UtcNow.AddHours(1),null,null,false));
        return new(http,session);
    }
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> send):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(send(request));}
}
